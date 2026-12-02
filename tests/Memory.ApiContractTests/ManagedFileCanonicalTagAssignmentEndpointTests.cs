using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Memory.ApiContractTests;

public sealed class ManagedFileCanonicalTagAssignmentEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Candidates_are_pinned_and_exclude_unavailable_tags_and_unsafe_latest_versions()
    {
        var seed = await SeedAsync();
        using var writer = Client(seed.WriterToken);
        var path = CandidatePath(seed.File.Id, seed.Project);
        using var response = await writer.GetAsync(path + "&limit=1");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var first = (await response.Content.ReadFromJsonAsync<CandidatePage>())!;
        first.FileId.Should().Be(seed.File.Id);
        first.ProjectId.Should().Be(seed.Project);
        first.FileVersionId.Should().Be(seed.Version.Id);
        first.ClassificationRevision.Should().Be(seed.Version.ClassificationRevision);
        first.Offset.Should().Be(0);
        first.HasMore.Should().BeTrue();
        first.Items.Should().Equal(new Candidate(seed.Alpha.Id, seed.Alpha.CanonicalName, seed.Alpha.Revision));
        var second = (await writer.GetFromJsonAsync<CandidatePage>(path + "&limit=1&offset=1"))!;
        second.Offset.Should().Be(1);
        second.HasMore.Should().BeFalse();
        second.Items.Should().Equal(new Candidate(seed.Beta.Id, seed.Beta.CanonicalName, seed.Beta.Revision));
        (await writer.GetFromJsonAsync<CandidatePage>(path + "&search=bet"))!.Items.Should().Equal(second.Items);

        using var reader = Client(seed.ReaderToken);
        using var readCandidates = await reader.GetAsync(path);
        readCandidates.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var readAssignment = await reader.PostAsJsonAsync(PathFor(seed.File.Id), Command(seed));
        readAssignment.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await AssertHiddenAsync(await writer.GetAsync(CandidatePath(seed.OtherOwnerFile.Id, seed.Project)));
        await AssertHiddenAsync(await writer.GetAsync(CandidatePath(seed.DeniedFile.Id, seed.Project)));
        await AssertHiddenAsync(await writer.GetAsync(CandidatePath(seed.File.Id, seed.Project + "-outside")));
        await AssertHiddenAsync(await writer.GetAsync(CandidatePath(Guid.NewGuid(), seed.Project)));
        await AssertHiddenAsync(await writer.PostAsJsonAsync(PathFor(seed.File.Id), Command(seed) with { DefinitionId = seed.OtherOwnerTag.Id }));
        await AssertHiddenAsync(await writer.PostAsJsonAsync(PathFor(seed.OtherOwnerFile.Id), Command(seed) with { FileId = seed.OtherOwnerFile.Id }));

        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var latest = NewVersion(seed.File.Id, seed.Version.ManagedObjectId, 2, DateTimeOffset.UtcNow);
        latest.Classification = FileClassification.Quarantined;
        latest.Lifecycle = FileVersionLifecycle.Quarantined;
        latest.SearchProjectionAllowed = false;
        db.FileVersions.Add(latest);
        await db.SaveChangesAsync();
        await AssertHiddenAsync(await writer.GetAsync(path));
        await AssertHiddenAsync(await writer.PostAsJsonAsync(PathFor(seed.File.Id), Command(seed)));

        await db.FileVersions.Where(row => row.Id == latest.Id).ExecuteUpdateAsync(update => update
            .SetProperty(row => row.Lifecycle, FileVersionLifecycle.Ready)
            .SetProperty(row => row.Classification, FileClassification.Normal)
            .SetProperty(row => row.SearchProjectionAllowed, true)
            .SetProperty(row => row.NeedsRescan, true));
        await AssertHiddenAsync(await writer.GetAsync(path));
        await AssertHiddenAsync(await writer.PostAsJsonAsync(PathFor(seed.File.Id), Command(seed)));
        await db.FileVersions.Where(row => row.Id == latest.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Lifecycle, FileVersionLifecycle.LogicalDeleted));
        var eligibleAgain = (await writer.GetFromJsonAsync<CandidatePage>(path))!;
        eligibleAgain.FileVersionId.Should().Be(seed.Version.Id);
        await AssertUnchangedAsync(db, seed);
    }

    [DockerRequiredFact]
    public async Task Concurrent_exact_requests_persist_one_binding_and_immutable_receipt_then_replay_after_restart()
    {
        var seed = await SeedAsync();
        var command = Command(seed);
        Receipt original;
        using (var first = Client(seed.WriterToken))
        using (var second = Client(seed.WriterToken))
        using (var scope = environment.GetFactory().Services.CreateScope())
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            Task<Receipt> firstRequest;
            Task<Receipt> secondRequest;
            await using (var transaction = await db.Database.BeginTransactionAsync(deadline.Token))
            {
                await db.AcquireTransactionLockAsync($"canonical-tag-mutation:{seed.TenantId:N}:{ProjectContext.IdentityKey(seed.Project)}",
                    deadline.Token);
                var blockerPid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
                firstRequest = AssignAsync(first, command, deadline.Token);
                secondRequest = AssignAsync(second, command with { ProjectId = command.ProjectId.ToUpperInvariant() }, deadline.Token);
                await WaitForBlockedRequestsAsync(blockerPid, 2, deadline.Token);
                await transaction.CommitAsync(deadline.Token);
            }
            var receipts = await Task.WhenAll(firstRequest, secondRequest);
            original = receipts.Single(result => !result.Replayed);
            receipts.Single(result => result.Replayed).Should().Be(original with { Replayed = true });
            original.FileId.Should().Be(seed.File.Id);
            original.FileVersionId.Should().Be(seed.Version.Id);
            original.ClassificationRevision.Should().Be(seed.Version.ClassificationRevision);
            original.DefinitionId.Should().Be(seed.Alpha.Id);
            original.PreviousDefinitionRevision.Should().Be(seed.Alpha.Revision);
            original.DefinitionRevision.Should().Be(seed.Alpha.Revision + 1);
            original.RequestId.Should().Be(command.RequestId);
            original.ProjectId.Should().Be(seed.Project);

            var auditIds = await ReadAuditIdsAsync(db, seed.File.Id);
            auditIds.Should().Equal(original.ReceiptId);
            Func<Task> updateAudit = () => db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE file_canonical_tag_assignment_audits SET assigned_at = assigned_at WHERE id = {original.ReceiptId}");
            Func<Task> deleteAudit = () => db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM file_canonical_tag_assignment_audits WHERE id = {original.ReceiptId}");
            await updateAudit.Should().ThrowAsync<PostgresException>();
            await deleteAudit.Should().ThrowAsync<PostgresException>();
        }

        await environment.RestartApplicationAsync();
        using var restarted = Client(seed.WriterToken);
        (await AssignAsync(restarted, command)).Should().Be(original with { Replayed = true });
        await AssertConflictAsync(restarted, command with { DefinitionId = seed.Beta.Id }, "RequestIdentityMismatch");
        await AssertConflictAsync(restarted, command with { ExpectedClassificationRevision = command.ExpectedClassificationRevision + 1 },
            "RequestIdentityMismatch");
        await AssertConflictAsync(restarted, command with
        {
            RequestId = Guid.NewGuid().ToString("N"),
            ExpectedDefinitionRevision = original.DefinitionRevision
        }, "AlreadyAssigned");

        var assigned = (await restarted.GetFromJsonAsync<ManagedFileCanonicalTagPage>(
            $"{PathFor(seed.File.Id)}?projectId={seed.Project}"))!;
        assigned.Items.Should().Contain(new ManagedFileCanonicalTag(original.BindingId, seed.Alpha.Id, seed.Alpha.CanonicalName,
            original.DefinitionRevision));
        using var finalScope = environment.GetFactory().Services.CreateScope();
        var final = finalScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var assignedBinding = await final.CanonicalTagBindings.AsNoTracking()
            .SingleAsync(row => row.DefinitionId == seed.Alpha.Id && row.ResourceType == "File" && row.ResourceId == seed.File.Id.ToString("D"));
        assignedBinding.Id.Should().Be(original.BindingId);
        assignedBinding.EvidenceRef.Should().Be($"file-tag-assignment:{original.ReceiptId:D}");
        assignedBinding.Source.Should().Be("Manual");
        (await ReadAuditIdsAsync(final, seed.File.Id)).Should().Equal(original.ReceiptId);
        (await final.CanonicalTagDefinitions.AsNoTracking().SingleAsync(row => row.Id == seed.Alpha.Id))
            .Revision.Should().Be(original.DefinitionRevision);

        await SetMetadataRightAsync(seed, AuthorizationEffect.Deny, expectedRevision: 1);
        await AssertHiddenAsync(await restarted.PostAsJsonAsync(PathFor(seed.File.Id), command));
        (await ReadAuditIdsAsync(final, seed.File.Id)).Should().Equal(original.ReceiptId);
    }

    [DockerRequiredFact]
    public async Task Stale_file_and_definition_observations_or_authorization_drift_write_no_binding_or_receipt()
    {
        var seed = await SeedAsync();
        using var writer = Client(seed.WriterToken);
        var command = Command(seed);
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var newer = NewVersion(seed.File.Id, seed.Version.ManagedObjectId, 2, DateTimeOffset.UtcNow);
        db.FileVersions.Add(newer);
        await db.SaveChangesAsync();
        await AssertConflictAsync(writer, command, "FileObservationChanged");

        var pin = command with { FileVersionId = newer.Id, ExpectedClassificationRevision = newer.ClassificationRevision };
        await db.FileVersions.Where(row => row.Id == newer.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ClassificationRevision, 2L));
        await AssertConflictAsync(writer, pin, "FileObservationChanged");
        pin = pin with { ExpectedClassificationRevision = 2 };

        await db.CanonicalTagDefinitions.Where(row => row.Id == seed.Alpha.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Revision, row => row.Revision + 1));
        await AssertConflictAsync(writer, pin, "StaleDefinitionRevision", seed.Alpha.Revision + 1);
        pin = pin with { ExpectedDefinitionRevision = seed.Alpha.Revision + 1 };

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<HttpResponseMessage> pending;
        await using (var transaction = await db.Database.BeginTransactionAsync(deadline.Token))
        {
            await db.AcquireTransactionLockAsync($"managed-file-delete:{seed.File.Id:D}", deadline.Token);
            var blockerPid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            pending = writer.PostAsJsonAsync(PathFor(seed.File.Id), pin, deadline.Token);
            await WaitForBlockedRequestsAsync(blockerPid, 1, deadline.Token);
            await SetMetadataRightAsync(seed, AuthorizationEffect.Deny, expectedRevision: 1);
            await transaction.CommitAsync(deadline.Token);
        }
        await AssertHiddenAsync(await pending);
        await AssertHiddenAsync(await writer.GetAsync(CandidatePath(seed.File.Id, seed.Project)));
        await AssertUnchangedAsync(db, seed, seed.Alpha.Revision + 1);
    }

    private async Task<Seed> SeedAsync()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var suffix = Guid.NewGuid().ToString("N");
        var project = "File-Canonical-" + suffix;
        var now = DateTimeOffset.UtcNow;
        var otherOwner = new TenantUser
        {
            TenantId = owner.TenantId,
            Username = "another-" + suffix,
            DisplayName = "Synthetic owner",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.TenantUsers.Add(otherOwner);
        await db.SaveChangesAsync();

        var file = NewAsset(owner.Id, "visible");
        var otherOwnerFile = NewAsset(otherOwner.Id, "foreign-owner");
        var denied = NewAsset(owner.Id, "metadata-denied");
        var version = NewVersion(file.Id, AddStorage(owner.Id).Id, 1, now);
        db.FileAssets.AddRange(file, otherOwnerFile, denied);
        db.FileVersions.AddRange(version, NewVersion(otherOwnerFile.Id, AddStorage(otherOwner.Id).Id, 1, now),
            NewVersion(denied.Id, AddStorage(owner.Id).Id, 1, now));
        var alpha = NewTag("Alpha", owner.Id, project);
        var beta = NewTag("Beta", owner.Id, project);
        var bound = NewTag("Bound", owner.Id, project);
        var foreign = NewTag("Foreign owner tag", otherOwner.Id, project);
        var otherProject = NewTag("Other project tag", owner.Id, project + "-outside");
        var inactive = NewTag("Deprecated tag", owner.Id, project);
        inactive.Status = CanonicalTagStatus.Deprecated;
        db.CanonicalTagDefinitions.AddRange(alpha, beta, bound, foreign, otherProject, inactive);
        await db.SaveChangesAsync();
        db.CanonicalTagBindings.Add(new CanonicalTagBinding
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            DefinitionId = bound.Id,
            ResourceType = "File",
            ResourceId = file.Id.ToString("D"),
            Status = "Active",
            CreatedAt = now
        });
        await db.SaveChangesAsync();

        var security = services.GetRequiredService<ITenantSecurityService>();
        var writer = await security.CreateTokenAsync(new(owner.TenantId, owner.Id, "Synthetic file tag writer",
            Scopes: [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], AllowedProjectIds: [project]), default);
        var reader = await security.CreateTokenAsync(new(owner.TenantId, owner.Id, "Synthetic file tag reader",
            Scopes: [SecurityScopes.MemoryRead], AllowedProjectIds: [project]), default);
        var seed = new Seed(owner.TenantId, owner.Id, project, file, denied, otherOwnerFile, version, alpha, beta, foreign,
            Guid.NewGuid(), writer.PlainToken, reader.PlainToken);
        await SetMetadataRightAsync(seed, AuthorizationEffect.Allow, expectedRevision: 0);
        await SetMetadataRightAsync(seed, AuthorizationEffect.Allow, expectedRevision: 0, fileId: otherOwnerFile.Id);
        await SetMetadataRightAsync(seed, AuthorizationEffect.Deny, expectedRevision: 0, fileId: denied.Id);
        return seed;

        FileAsset NewAsset(Guid userId, string name) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = userId,
            ProjectId = project,
            State = FileAssetState.Active,
            LogicalFileName = name,
            NormalizedFileName = name,
            CreatedByActorId = owner.Id.ToString("D"),
            CreatedAt = now,
            UpdatedAt = now
        };

        CanonicalTagDefinition NewTag(string name, Guid userId, string definitionProject) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = userId,
            ProjectId = definitionProject,
            CanonicalName = name,
            NormalizedName = CanonicalTagResolver.NormalizeTag(name),
            CreatedAt = now,
            UpdatedAt = now
        };

        ManagedObject AddStorage(Guid userId)
        {
            var storage = new ManagedObject
            {
                TenantId = owner.TenantId,
                OwnerUserId = userId,
                ProjectId = project,
                State = ManagedObjectState.Ready,
                StorageId = Guid.NewGuid().ToString("N") + suffix,
                PlaintextLength = 1,
                ChunkSize = 65536,
                ChunkCount = 1,
                KeyId = "synthetic-key",
                WrappedDek = new byte[32],
                WrapNonce = new byte[12],
                WrapTag = new byte[16],
                CreatedAt = now,
                UpdatedAt = now,
                StagedUntil = now
            };
            db.ManagedObjects.Add(storage);
            return storage;
        }
    }

    private static FileVersion NewVersion(Guid fileId, Guid storageId, int number, DateTimeOffset now) => new()
    {
        FileAssetId = fileId,
        ManagedObjectId = storageId,
        VersionNumber = number,
        ContentType = "text/plain",
        ContentSha256 = new string('b', 64),
        DeduplicationScopeKey = $"{fileId:D}:{number}",
        Classification = FileClassification.Normal,
        Lifecycle = FileVersionLifecycle.Ready,
        SearchProjectionAllowed = true,
        LastScanAt = now,
        CreatedAt = now,
        UpdatedAt = now
    };

    private async Task SetMetadataRightAsync(Seed seed, AuthorizationEffect effect, long expectedRevision, Guid? fileId = null)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<IRequestActorAccessor>().Current =
            new(seed.TenantId, seed.OwnerId, "contract-test-admin", TenantUserRole.Owner,
                [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [seed.Project], true);
        await services.GetRequiredService<IPlatformFoundationStore>().UpsertExplicitGrantAsync(
            new(fileId.HasValue ? null : seed.GrantId, seed.Project, seed.OwnerId.ToString("D"), "metadata", effect,
                "synthetic-file-metadata-grant", expectedRevision, "File", (fileId ?? seed.File.Id).ToString("D")), default);
    }

    private async Task WaitForBlockedRequestsAsync(int blockerPid, int expected, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(environment.PostgresConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var query = new NpgsqlCommand("""
            SELECT count(DISTINCT pid) FROM pg_locks
            WHERE locktype = 'advisory' AND NOT granted AND @blocker = ANY(pg_blocking_pids(pid))
            """, connection);
        query.Parameters.AddWithValue("blocker", blockerPid);
        while ((long)(await query.ExecuteScalarAsync(cancellationToken))! < expected)
            await Task.Delay(20, cancellationToken);
    }

    private HttpClient Client(string token)
    {
        var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<Receipt> AssignAsync(HttpClient client, Assignment command, CancellationToken ct = default)
    {
        using var response = await client.PostAsJsonAsync(PathFor(command.FileId), command, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return (await response.Content.ReadFromJsonAsync<Receipt>(ct))!;
    }

    private static async Task AssertConflictAsync(HttpClient client, Assignment command, string code, long? revision = null)
    {
        using var response = await client.PostAsJsonAsync(PathFor(command.FileId), command);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be(code);
        if (revision.HasValue)
            body.GetProperty("definitionRevision").GetInt64().Should().Be(revision.Value);
    }

    private static async Task AssertHiddenAsync(HttpResponseMessage response)
    {
        using (response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
        }
    }

    private static Task<Guid[]> ReadAuditIdsAsync(MemoryDbContext db, Guid fileId)
        => db.Database.SqlQuery<Guid>(
            $"SELECT id AS \"Value\" FROM file_canonical_tag_assignment_audits WHERE file_id = {fileId}").ToArrayAsync();

    private static async Task AssertUnchangedAsync(MemoryDbContext db, Seed seed, long? expectedRevision = null)
    {
        (await ReadAuditIdsAsync(db, seed.File.Id)).Should().BeEmpty();
        var resourceId = seed.File.Id.ToString("D");
        (await db.CanonicalTagBindings.CountAsync(row => row.ResourceType == "File" && row.ResourceId == resourceId)).Should().Be(1);
        (await db.CanonicalTagDefinitions.AsNoTracking().SingleAsync(row => row.Id == seed.Alpha.Id)).Revision
            .Should().Be(expectedRevision ?? seed.Alpha.Revision);
    }

    private static Assignment Command(Seed seed)
        => new(seed.File.Id, seed.Project, seed.Version.Id, seed.Version.ClassificationRevision,
            seed.Alpha.Id, seed.Alpha.Revision, Guid.NewGuid().ToString("N"));

    private static string PathFor(Guid fileId) => $"/api/files/{fileId:D}/canonical-tags";
    private static string CandidatePath(Guid fileId, string project)
        => $"{PathFor(fileId)}/candidates?projectId={Uri.EscapeDataString(project)}";

    private sealed record Candidate(Guid DefinitionId, string Name, long DefinitionRevision);
    private sealed record CandidatePage(Guid FileId, string ProjectId, Guid FileVersionId, long ClassificationRevision, int Offset,
        bool HasMore, IReadOnlyList<Candidate> Items);
    private sealed record Assignment(Guid FileId, string ProjectId, Guid FileVersionId, long ExpectedClassificationRevision,
        Guid DefinitionId, long ExpectedDefinitionRevision, string RequestId);
    private sealed record Receipt(Guid ReceiptId, Guid FileId, string ProjectId, Guid FileVersionId, long ClassificationRevision,
        Guid DefinitionId, Guid BindingId, string RequestId, long PreviousDefinitionRevision, long DefinitionRevision,
        DateTimeOffset AssignedAt, bool Replayed);

    private sealed record Seed(Guid TenantId, Guid OwnerId, string Project, FileAsset File, FileAsset DeniedFile, FileAsset OtherOwnerFile,
        FileVersion Version, CanonicalTagDefinition Alpha, CanonicalTagDefinition Beta, CanonicalTagDefinition OtherOwnerTag, Guid GrantId,
        string WriterToken, string ReaderToken);
}
