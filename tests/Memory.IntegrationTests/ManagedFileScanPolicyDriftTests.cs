using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Memory.IntegrationTests;

public sealed class ManagedFileScanPolicyDriftTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Scan_policy_drift_blocks_old_versions_and_discards_stale_projections_until_a_current_scan()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        const string oldScanner = "fixture-scanner-v1";
        const string oldPolicy = "fixture-policy-v1";
        const string scanner = "fixture-scanner-v2";
        const string policy = "fixture-policy-v2";
        const string staleText = "synthetic projection from the previous scan";
        var project = $"scan-policy-drift-{Guid.NewGuid():N}";
        var lastScan = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddDays(-1);
        var policyOptions = new ManagedFileScanPolicyOptions
        {
            Enabled = true,
            ScannerSetVersion = scanner,
            SecurityPolicyVersion = policy,
            BatchSize = 1
        };
        var factory = environment.GetFactory();
        using var callerScope = factory.Services.CreateScope();
        var caller = callerScope.ServiceProvider;
        var db = caller.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin", ct);
        var actors = caller.GetRequiredService<IRequestActorAccessor>();
        actors.Current = new ContextHubRequestActor(owner.TenantId, owner.Id, owner.Username, owner.Role,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage], [project], IsAuthenticated: true);
        var foundation = caller.GetRequiredService<IPlatformFoundationStore>();
        var storage = new ManagedObject
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            State = ManagedObjectState.Ready,
            StorageId = Hash(project),
            PlaintextSha256 = Hash("synthetic file"),
            PlaintextLength = 14,
            ChunkSize = 64 * 1024,
            ChunkCount = 1,
            KeyId = "scan-policy-fixture",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            StagedUntil = lastScan.AddDays(2),
            CreatedAt = lastScan,
            UpdatedAt = lastScan
        };
        db.ManagedObjects.Add(storage);
        var content = Seed("scanner.txt", 2, FileVersionLifecycle.Ready, FileClassification.Normal, oldScanner, policy);
        var sensitive = Seed("policy.txt", 1, FileVersionLifecycle.Ready, FileClassification.Sensitive, scanner, oldPolicy);
        var current = Seed("current.txt", 1, FileVersionLifecycle.Ready, FileClassification.Normal, scanner, policy);
        var deleted = Seed("deleted.txt", 1, FileVersionLifecycle.LogicalDeleted, FileClassification.Normal, oldScanner, oldPolicy,
            content.FileAsset);
        var quarantined = Seed("quarantined.txt", 1, FileVersionLifecycle.Quarantined, FileClassification.Quarantined, oldScanner, oldPolicy);
        var staleVersions = new[] { content.Id, sensitive.Id };
        await db.SaveChangesAsync(ct);
        db.FileSearchProjections.AddRange(
            new FileSearchProjection
            {
                FileVersionId = content.Id,
                ProjectId = project,
                Classification = FileClassification.Normal,
                ClassificationRevision = 3,
                RedactedText = staleText,
                ContentSearchEnabled = true,
                EmbeddingEnabled = true,
                UpdatedAt = lastScan
            },
            new FileSearchProjection
            {
                FileVersionId = current.Id,
                ProjectId = project,
                Classification = FileClassification.Normal,
                ClassificationRevision = 3,
                RedactedText = "synthetic current projection",
                ContentSearchEnabled = true,
                EmbeddingEnabled = true,
                UpdatedAt = lastScan
            });
        var derived = CreateRepresentation(content, "active");
        var historicalDerived = CreateRepresentation(content, "already invalidated");
        historicalDerived.InvalidatedAt = lastScan;
        db.FileRepresentations.AddRange(derived, historicalDerived);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        foreach (var right in new[] { "searchindex", "download" })
            await foundation.UpsertExplicitGrantAsync(new(null, project, owner.Id.ToString("D"), right,
                AuthorizationEffect.Allow, "scan-policy fixture", 0, "File", content.FileAssetId.ToString("D")), ct);

        var downloads = caller.GetRequiredService<IManagedFileDownloadService>();
        var files = caller.GetRequiredService<IManagedFileService>();
        var downloadRequest = new CreateLogicalFileDownloadRequest(project, "scan policy fixture", "before-drift");
        (await files.SearchAsync(project, staleText, 10, ct)).Should().ContainSingle(result => result.FileVersionId == content.Id);
        var existingDownload = await downloads.CreateAsync(content.FileAssetId, content.Id, downloadRequest, ct);
        existingDownload.Should().NotBeNull();

        var disabledPolicy = Options.Create(new ManagedFileScanPolicyOptions
        {
            Enabled = false,
            ScannerSetVersion = scanner,
            SecurityPolicyVersion = policy,
            BatchSize = 1
        });
        (await RunAsync(disabledPolicy)).Should().Be(0);
        var orderedStale = await db.FileVersions.AsNoTracking().Where(version => staleVersions.Contains(version.Id))
            .OrderBy(version => version.Id).Select(version => version.Id).ToArrayAsync(ct);
        using (var lockedScope = factory.Services.CreateScope())
        {
            var lockedDb = lockedScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            await using var held = await lockedDb.Database.BeginTransactionAsync(ct);
            await lockedDb.AcquireTransactionLockAsync($"file-security:{orderedStale[0]}", ct);

            (await RunAsync(Options.Create(policyOptions))).Should().Be(1);
            var markedWhileLocked = await db.FileVersions.AsNoTracking()
                .Where(version => staleVersions.Contains(version.Id) && version.NeedsRescan)
                .Select(version => version.Id).ToArrayAsync(ct);
            markedWhileLocked.Should().Equal(orderedStale[1]);
        }

        var parallel = await Task.WhenAll(RunAsync(Options.Create(policyOptions)), RunAsync(Options.Create(policyOptions)));
        parallel.Should().BeEquivalentTo(new[] { 0, 1 });
        (await RunAsync(Options.Create(policyOptions))).Should().Be(0);

        var affected = await db.FileVersions.AsNoTracking().Where(version => staleVersions.Contains(version.Id)).ToArrayAsync(ct);
        affected.Should().HaveCount(2).And.OnlyContain(version => version.NeedsRescan &&
            version.Lifecycle == FileVersionLifecycle.NeedsRescan && version.ClassificationRevision == 4 &&
            version.LastScanAt == lastScan && !version.SearchProjectionAllowed && !version.EmbeddingAllowed);
        var scannerDrift = affected.Single(version => version.Id == content.Id);
        scannerDrift.Classification.Should().Be(FileClassification.Normal);
        scannerDrift.ScannerSetVersion.Should().Be(oldScanner);
        scannerDrift.SecurityPolicyVersion.Should().Be(policy);
        var policyDrift = affected.Single(version => version.Id == sensitive.Id);
        policyDrift.Classification.Should().Be(FileClassification.Sensitive);
        policyDrift.ScannerSetVersion.Should().Be(scanner);
        policyDrift.SecurityPolicyVersion.Should().Be(oldPolicy);
        var unaffected = await db.FileVersions.AsNoTracking()
            .Where(version => version.Id == current.Id || version.Id == deleted.Id || version.Id == quarantined.Id).ToArrayAsync(ct);
        unaffected.Should().HaveCount(3).And.OnlyContain(version => version.ClassificationRevision == 3 &&
            !version.NeedsRescan && version.UpdatedAt == lastScan);
        unaffected.Single(version => version.Id == current.Id).Lifecycle.Should().Be(FileVersionLifecycle.Ready);
        unaffected.Single(version => version.Id == deleted.Id).Lifecycle.Should().Be(FileVersionLifecycle.LogicalDeleted);
        unaffected.Single(version => version.Id == quarantined.Id).Lifecycle.Should().Be(FileVersionLifecycle.Quarantined);
        var driftEvents = await db.FileAccessEvents.AsNoTracking().Where(row => row.ProjectId == project &&
            row.Purpose == ManagedFileScanPolicyReconciler.AuditPurpose).ToArrayAsync(ct);
        driftEvents.Select(row => row.FileVersionId!.Value).Should().BeEquivalentTo(staleVersions);
        driftEvents.Should().OnlyContain(row => row.TenantId == owner.TenantId && row.OwnerUserId == owner.Id &&
            row.Operation == FileOperation.SecurityRescan && row.ReasonCode == ManagedFileScanPolicyReconciler.AuditReason);

        var projections = await db.FileSearchProjections.AsNoTracking()
            .Where(row => row.FileVersionId == content.Id || row.FileVersionId == current.Id).ToArrayAsync(ct);
        var retired = projections.Single(row => row.FileVersionId == content.Id);
        retired.ClassificationRevision.Should().Be(scannerDrift.ClassificationRevision);
        retired.ContentSearchEnabled.Should().BeFalse();
        retired.EmbeddingEnabled.Should().BeFalse();
        retired.RedactedText.Should().BeEmpty();
        retired.InvalidatedAt.Should().NotBeNull();
        var currentProjection = projections.Single(row => row.FileVersionId == current.Id);
        currentProjection.RedactedText.Should().Be("synthetic current projection");
        currentProjection.InvalidatedAt.Should().BeNull();
        var representations = await db.FileRepresentations.AsNoTracking()
            .Where(row => row.FileVersionId == content.Id).ToArrayAsync(ct);
        representations.Single(row => row.Id == derived.Id).InvalidatedAt.Should().NotBeNull();
        representations.Single(row => row.Id == historicalDerived.Id).InvalidatedAt.Should().Be(lastScan);

        (await files.SearchAsync(project, staleText, 10, ct)).Should().BeEmpty();
        (await downloads.CreateAsync(content.FileAssetId, content.Id, downloadRequest with { IdempotencyKey = "after-drift" }, ct)).Should().BeNull();
        var transfer = caller.GetRequiredService<IManagedTransferService>();
        using var rejectedOutput = new MemoryStream();
        var download = existingDownload!;
        var staleRange = () => transfer.CopyRangeAsync(new(download.SessionId, download.Capability, download.Revision,
            "range-after-drift", 0, 1), rejectedOutput, ct);
        await staleRange.Should().ThrowAsync<UnauthorizedAccessException>();
        rejectedOutput.Length.Should().Be(0);
        var session = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(row => row.Id == download.SessionId, ct);
        session.UsedBytes.Should().Be(0);
        session.Revision.Should().Be(download.Revision);

        db.ChangeTracker.Clear();
        var endpoint = new ManagedFileService(db, actors, caller.GetRequiredService<IClock>(), foundation,
            new DenyHighAssuranceApprovalVerifier(), Options.Create(policyOptions));
        var report = new FileSecurityAssessment(true, true, scanner, policy, [], scannerDrift.ClassificationRevision);
        var unversionedAssessment = () => endpoint.ApplySecurityAssessmentAsync(content.Id, report with { ExpectedClassificationRevision = null }, ct);
        await unversionedAssessment.Should().ThrowAsync<FileClassificationConflictException>();
        var staleAssessment = () => endpoint.ApplySecurityAssessmentAsync(content.Id, report with { ScannerSetVersion = oldScanner }, ct);
        await staleAssessment.Should().ThrowAsync<FileSecurityAssessmentConflictException>();
        (await db.FileVersions.AsNoTracking().SingleAsync(version => version.Id == content.Id, ct)).ClassificationRevision
            .Should().Be(scannerDrift.ClassificationRevision);
        var refreshed = await endpoint.ApplySecurityAssessmentAsync(content.Id, report, ct);
        refreshed.Lifecycle.Should().Be(FileVersionLifecycle.Ready);
        refreshed.NeedsRescan.Should().BeFalse();
        refreshed.ClassificationRevision.Should().Be(scannerDrift.ClassificationRevision + 1);
        refreshed.ScannerSetVersion.Should().Be(scanner);
        refreshed.SecurityPolicyVersion.Should().Be(policy);
        (await endpoint.SearchAsync(project, staleText, 10, ct)).Should().BeEmpty();
        (await endpoint.SearchAsync(project, "scanner.txt", 10, ct)).Should().ContainSingle(result => result.FileVersionId == content.Id);
        var afterRescan = await db.FileRepresentations.AsNoTracking().SingleAsync(row => row.Id == derived.Id, ct);
        afterRescan.InvalidatedAt.Should().NotBeNull();

        await AssertBoundedSweepAsync();

        async Task AssertBoundedSweepAsync()
        {
            var ids = Enumerable.Range(1, 3).Select(index =>
                Seed($"backlog-{index}.txt", 1, FileVersionLifecycle.Ready, FileClassification.Normal, oldScanner, oldPolicy).Id).ToArray();
            await db.SaveChangesAsync(ct);
            var ordered = await db.FileVersions.AsNoTracking().Where(version => ids.Contains(version.Id))
                .OrderBy(version => version.Id).Select(version => version.Id).ToArrayAsync(ct);

            Guid lateId;
            using (var lockScope = factory.Services.CreateScope())
            {
                var lockDb = lockScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
                await using var held = await lockDb.Database.BeginTransactionAsync(ct);
                await lockDb.AcquireTransactionLockAsync($"file-security:{ordered[0]}", ct);
                await lockDb.AcquireTransactionLockAsync($"file-security:{ordered[1]}", ct);

                var first = await RunBatchAsync(null);
                first.Should().Be(new ManagedFileScanPolicyBatchResult(0, new(ordered[2], ordered[1])));
                (await ReadMarkedAsync(ids)).Should().BeEmpty();

                lateId = Seed("late-sweep.txt", 1, FileVersionLifecycle.Ready, FileClassification.Normal, oldScanner, oldPolicy,
                    id: new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff")).Id;
                await db.SaveChangesAsync(ct);
                var second = await RunBatchAsync(first.Continuation);
                second.Should().Be(new ManagedFileScanPolicyBatchResult(1, null));
                (await ReadMarkedAsync([.. ids, lateId])).Should().Equal(ordered[2]);
            }

            Guid[] allIds = [.. ids, lateId];
            var resumed = await RunBatchAsync(null);
            resumed.Should().Be(new ManagedFileScanPolicyBatchResult(1, new(lateId, ordered[0])));
            var next = await RunBatchAsync(resumed.Continuation);
            next.Should().Be(new ManagedFileScanPolicyBatchResult(1, new(lateId, ordered[1])));
            (await RunBatchAsync(next.Continuation)).Should().Be(new ManagedFileScanPolicyBatchResult(1, null));
            (await ReadMarkedAsync(allIds)).Should().BeEquivalentTo(allIds);

            var audited = await db.FileAccessEvents.AsNoTracking()
                .Where(row => row.FileVersionId.HasValue && allIds.Contains(row.FileVersionId.Value) &&
                    row.Purpose == ManagedFileScanPolicyReconciler.AuditPurpose)
                .Select(row => row.FileVersionId!.Value).ToArrayAsync(ct);
            audited.Should().BeEquivalentTo(allIds);
        }

        Task<Guid[]> ReadMarkedAsync(Guid[] ids)
            => db.FileVersions.AsNoTracking().Where(version => ids.Contains(version.Id) && version.NeedsRescan)
                .Select(version => version.Id).ToArrayAsync(ct);

        async Task<ManagedFileScanPolicyBatchResult> RunBatchAsync(ManagedFileScanPolicyCursor? cursor)
        {
            using var workerScope = factory.Services.CreateScope();
            var worker = workerScope.ServiceProvider;
            var reconciler = new ManagedFileScanPolicyReconciler(worker.GetRequiredService<MemoryDbContext>(),
                worker.GetRequiredService<IClock>(), Options.Create(policyOptions));
            return await reconciler.RunBatchAsync(cursor, ct);
        }

        async Task<int> RunAsync(IOptions<ManagedFileScanPolicyOptions> options)
        {
            using var workerScope = factory.Services.CreateScope();
            var worker = workerScope.ServiceProvider;
            var reconciler = new ManagedFileScanPolicyReconciler(worker.GetRequiredService<MemoryDbContext>(),
                worker.GetRequiredService<IClock>(), options);
            return await reconciler.RunAsync(ct);
        }

        FileVersion Seed(string name, int number, FileVersionLifecycle lifecycle, FileClassification classification,
            string scannerVersion, string policyVersion, FileAsset? existingAsset = null, Guid? id = null)
        {
            var asset = existingAsset ?? new FileAsset
            {
                TenantId = owner.TenantId,
                OwnerUserId = owner.Id,
                ProjectId = project,
                LogicalFileName = name,
                NormalizedFileName = name,
                CreatedByActorId = owner.Id.ToString("D"),
                State = FileAssetState.Active,
                CreatedAt = lastScan,
                UpdatedAt = lastScan
            };
            if (existingAsset is null) db.FileAssets.Add(asset);
            var ready = lifecycle == FileVersionLifecycle.Ready;
            var version = new FileVersion
            {
                Id = id ?? Guid.NewGuid(),
                FileAsset = asset,
                FileAssetId = asset.Id,
                ManagedObjectId = storage.Id,
                VersionNumber = number,
                ContentSha256 = storage.PlaintextSha256!,
                ContentType = "text/plain",
                DeduplicationScopeKey = Hash($"{asset.Id:D}/{number}"),
                Classification = classification,
                Lifecycle = lifecycle,
                ClassificationRevision = 3,
                SearchProjectionAllowed = ready,
                EmbeddingAllowed = ready,
                LastScanAt = lastScan,
                ScannerSetVersion = scannerVersion,
                SecurityPolicyVersion = policyVersion,
                CreatedAt = lastScan,
                UpdatedAt = lastScan
            };
            db.FileVersions.Add(version);
            return version;
        }

        FileRepresentation CreateRepresentation(FileVersion version, string name) => new()
        {
            FileVersionId = version.Id,
            Kind = FileRepresentationKind.SearchProjection,
            Classification = version.Classification,
            SourceClassificationRevision = version.ClassificationRevision,
            ContentHash = Hash(name),
            CreatedAt = lastScan
        };
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
