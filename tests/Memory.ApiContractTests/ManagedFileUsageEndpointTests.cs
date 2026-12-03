using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class ManagedFileUsageEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    private const string UsagePath = "/api/dashboard/operations/managed-file-usage";

    [DockerRequiredFact]
    public async Task Usage_counts_ledger_states_and_limits_totals_to_the_admin_tenant_and_allowed_projects()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var suffix = Guid.NewGuid().ToString("N");
        var projectA = $"usage-a-{suffix}";
        var projectB = $"usage-b-{suffix}";
        var hidden = $"usage-hidden-{suffix}";
        var empty = $"usage-empty-{suffix}";
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Slug = $"usage-{suffix}", DisplayName = "Synthetic usage tenant" };
        var foreignTenant = new Tenant { Slug = $"usage-foreign-{suffix}", DisplayName = "Synthetic foreign tenant" };
        db.Tenants.AddRange(tenant, foreignTenant);
        await db.SaveChangesAsync();
        var admin = new TenantUser { TenantId = tenant.Id, Username = "usage-admin", Role = TenantUserRole.Admin };
        var member = new TenantUser { TenantId = tenant.Id, Username = "usage-member", Role = TenantUserRole.Member };
        var foreign = new TenantUser { TenantId = foreignTenant.Id, Username = "usage-foreign" };
        db.TenantUsers.AddRange(admin, member, foreign);
        await db.SaveChangesAsync();

        var sharedDigest = new string('a', 64);
        var readyA = AddObject(member, projectA, 40, ManagedObjectState.Ready, digest: sharedDigest);
        var fileA = AddFile(member, projectA);
        Pin(fileA, readyA);
        Pin(fileA, readyA, number: 2);
        Pin(fileA, readyA, FileVersionLifecycle.PendingUpload, number: 3);
        Pin(fileA, readyA, FileVersionLifecycle.LogicalDeleted, number: 4);
        var readyB = AddObject(member, projectB, 40, ManagedObjectState.Ready, digest: sharedDigest);
        Pin(AddFile(member, projectB), readyB);
        Pin(AddFile(member, projectA), readyB);
        Pin(AddFile(admin, projectA), readyA);
        Pin(AddFile(member, hidden), AddObject(member, hidden, 103, ManagedObjectState.Ready));
        Pin(AddFile(foreign, projectA), AddObject(foreign, projectA, 1_000, ManagedObjectState.Ready));
        AddObject(member, projectA, 5_000, ManagedObjectState.Ready, ManagedObjectSecurityDomain.Secret);

        var active = AddObject(member, projectA, 60, ManagedObjectState.Staged);
        AddSession(active, ManagedTransferOperation.Upload, now.AddHours(1), maxBytes: 59, usedBytes: 15);
        var expired = AddObject(member, projectA, 61, ManagedObjectState.Staged);
        AddSession(expired, ManagedTransferOperation.Upload, now.AddHours(-1), maxBytes: 61, usedBytes: 19);
        var wrongGeneration = AddObject(member, projectA, 62, ManagedObjectState.Staged);
        wrongGeneration.EncryptionGeneration = 2;
        AddSession(wrongGeneration, ManagedTransferOperation.Upload, now.AddHours(1), maxBytes: 62, usedBytes: 20);
        var secretStage = AddObject(member, projectA, 63, ManagedObjectState.Staged, ManagedObjectSecurityDomain.Secret);
        AddSession(secretStage, ManagedTransferOperation.Upload, now.AddHours(1), maxBytes: 63, usedBytes: 21);
        AddSession(readyA, ManagedTransferOperation.Download, now.AddHours(1), maxBytes: 40, usedBytes: 12);
        var claimed = AddObject(member, projectA, 64, ManagedObjectState.Staged);
        AddSession(claimed, ManagedTransferOperation.Upload, now.AddHours(1), maxBytes: 64, usedBytes: 22);

        var pending = AddObject(member, projectA, 90, ManagedObjectState.Ready);
        var pendingAsset = AddFile(member, projectA, deleted: true);
        Pin(pendingAsset, pending, FileVersionLifecycle.LogicalDeleted);
        AddTicket(pendingAsset, pending, FileDeletionState.PhysicalDeletePending, attempts: 2);
        AddTicket(pendingAsset, pending, FileDeletionState.PhysicalDeletePending, attempts: 1);

        var confirmed = AddObject(member, projectA, 120, ManagedObjectState.Tombstoned);
        var confirmedAsset = AddFile(member, projectA, deleted: true);
        Pin(confirmedAsset, confirmed, FileVersionLifecycle.LogicalDeleted);
        AddTicket(confirmedAsset, confirmed, FileDeletionState.BackupRetentionPending, deletedAt: now.AddMinutes(-5));
        AddTicket(confirmedAsset, confirmed, FileDeletionState.PrimaryDeleted, deletedAt: now.AddMinutes(-5));
        var noPin = AddObject(member, projectA, 1_200, ManagedObjectState.Corrupt);
        AddTicket(AddFile(member, projectA, deleted: true), noPin, FileDeletionState.PhysicalDeletePending);
        var noTimestamp = AddObject(member, projectA, 1_300, ManagedObjectState.Tombstoned);
        var noTimestampAsset = AddFile(member, projectA, deleted: true);
        Pin(noTimestampAsset, noTimestamp, FileVersionLifecycle.LogicalDeleted);
        AddTicket(noTimestampAsset, noTimestamp, FileDeletionState.PrimaryDeleted);

        await db.SaveChangesAsync();
        db.ManagedObjectReclaimClaims.Add(new ManagedObjectReclaimClaim
        {
            ManagedObjectId = claimed.Id,
            ClaimId = Guid.NewGuid(),
            Kind = ManagedObjectReclaimKind.StagedExpiry,
            EncryptionGeneration = claimed.EncryptionGeneration,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        using var restrictedAdmin = await ClientAsync(security, admin, [projectA, projectB, empty]);
        using var tenantAdmin = await ClientAsync(security, admin, [ProjectContext.AllProjectIdsSentinel]);
        using var nonAdmin = await ClientAsync(security, member, [projectA]);
        using var anonymous = environment.GetFactory().CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;

        var expectedA = new Usage(ReadyObjectCount: 2, ReadyObjectPlaintextBytes: 130, LiveVersionCount: 2, LiveVersionLogicalBytes: 80,
            ActiveUploadCount: 1, ActiveUploadDeclaredBytes: 59, ActiveUploadReceivedBytes: 15,
            PendingPrimaryDeletionObjectCount: 1, PendingPrimaryDeletionPlaintextBytes: 90,
            PrimaryDeletedObjectCount: 1, PrimaryDeletedPlaintextBytes: 120);
        var expectedB = new Usage(ReadyObjectCount: 1, ReadyObjectPlaintextBytes: 40, LiveVersionCount: 1, LiveVersionLogicalBytes: 40);
        var scopedTotal = expectedA with { ReadyObjectCount = 3, ReadyObjectPlaintextBytes = 170, LiveVersionCount = 3, LiveVersionLogicalBytes = 120 };
        var tenantTotal = expectedA with { ReadyObjectCount = 4, ReadyObjectPlaintextBytes = 273, LiveVersionCount = 4, LiveVersionLogicalBytes = 223 };
        (await GetUsageAsync(restrictedAdmin, $"  {projectA.ToUpperInvariant()}  ")).Should().Be(expectedA);
        (await GetUsageAsync(restrictedAdmin, projectB)).Should().Be(expectedB);
        (await GetUsageAsync(restrictedAdmin, empty)).Should().Be(new Usage());
        (await GetUsageAsync(restrictedAdmin)).Should().Be(scopedTotal);
        (await GetUsageAsync(restrictedAdmin, ProjectContext.AllProjectIdsSentinel)).Should().Be(scopedTotal);
        (await GetUsageAsync(tenantAdmin)).Should().Be(tenantTotal);

        using var hiddenResponse = await restrictedAdmin.GetAsync(PathFor(hidden));
        using var memberResponse = await nonAdmin.GetAsync(PathFor(projectA));
        using var anonymousResponse = await anonymous.GetAsync(PathFor(projectA));
        hiddenResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        memberResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        anonymousResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        ManagedObject AddObject(TenantUser owner, string project, long bytes, ManagedObjectState state,
            ManagedObjectSecurityDomain domain = ManagedObjectSecurityDomain.ManagedFile, string? digest = null)
        {
            var item = new ManagedObject
            {
                TenantId = owner.TenantId,
                OwnerUserId = owner.Id,
                ProjectId = project,
                SecurityDomain = domain,
                State = state,
                StorageId = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                PlaintextLength = bytes,
                PlaintextSha256 = digest ?? Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                ChunkCount = 1,
                ChunkSize = 65536,
                KeyId = "metadata-fixture",
                WrappedDek = new byte[32],
                WrapNonce = new byte[12],
                WrapTag = new byte[16],
                StagedUntil = now.AddHours(2),
                TombstonedAt = state == ManagedObjectState.Tombstoned ? now.AddMinutes(-5) : null,
                CreatedAt = now.AddHours(-2),
                UpdatedAt = now
            };
            db.ManagedObjects.Add(item);
            return item;
        }

        FileAsset AddFile(TenantUser owner, string project, bool deleted = false)
        {
            var name = $"synthetic-{Guid.NewGuid():N}";
            var file = new FileAsset
            {
                TenantId = owner.TenantId,
                OwnerUserId = owner.Id,
                ProjectId = project,
                LogicalFileName = name,
                NormalizedFileName = name,
                State = deleted ? FileAssetState.LogicalDeleted : FileAssetState.Active,
                DeletedAt = deleted ? now.AddMinutes(-10) : null,
                CreatedByActorId = owner.Id.ToString("D"),
                CreatedAt = now.AddHours(-2),
                UpdatedAt = now
            };
            db.FileAssets.Add(file);
            return file;
        }

        void Pin(FileAsset file, ManagedObject content, FileVersionLifecycle lifecycle = FileVersionLifecycle.Ready, int number = 1)
            => db.FileVersions.Add(new FileVersion
            {
                FileAsset = file,
                ManagedObject = content,
                VersionNumber = number,
                DeduplicationScopeKey = $"{file.Id:D}:{number}",
                ContentSha256 = content.PlaintextSha256!,
                Lifecycle = lifecycle,
                CreatedAt = now.AddHours(-2),
                UpdatedAt = now
            });

        void AddSession(ManagedObject content, ManagedTransferOperation operation, DateTimeOffset expiresAt, long maxBytes, long usedBytes)
            => db.ManagedTransferSessions.Add(new ManagedTransferSession
            {
                ManagedObject = content,
                TenantId = content.TenantId,
                OwnerUserId = content.OwnerUserId,
                ProjectId = content.ProjectId,
                ActorId = content.OwnerUserId!.Value.ToString("D"),
                CapabilityHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                Operation = operation,
                Purpose = "synthetic usage session",
                MaxBytes = maxBytes,
                UsedBytes = usedBytes,
                MaxConcurrency = 1,
                MaxBytesPerSecond = 65536,
                ExpiresAt = expiresAt,
                CreatedAt = now.AddHours(-2),
                UpdatedAt = now
            });

        void AddTicket(FileAsset file, ManagedObject content, FileDeletionState state, int attempts = 1, DateTimeOffset? deletedAt = null)
            => db.FileDeletionRecords.Add(new FileDeletionRecord
            {
                FileAssetId = file.Id,
                ManagedObjectId = content.Id,
                RequestId = Guid.NewGuid().ToString("N"),
                Reason = "synthetic usage ticket",
                State = state,
                AttemptCount = attempts,
                PrimaryDeletedAt = deletedAt,
                CreatedAt = now.AddMinutes(-10),
                UpdatedAt = now
            });
    }

    private async Task<HttpClient> ClientAsync(ITenantSecurityService security, TenantUser operatorUser, string[] allowedProjects)
    {
        var token = await security.CreateTokenAsync(new(operatorUser.TenantId, operatorUser.Id, "Synthetic managed-file usage",
            Scopes: [SecurityScopes.MemoryRead], AllowedProjectIds: allowedProjects), default);
        var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        return client;
    }

    private static async Task<Usage> GetUsageAsync(HttpClient client, string? projectId = null)
        => (await client.GetFromJsonAsync<Usage>(PathFor(projectId)))!;

    private static string PathFor(string? projectId)
        => projectId is null ? UsagePath : $"{UsagePath}?projectId={Uri.EscapeDataString(projectId)}";

    private sealed record Usage(
        long ReadyObjectCount = 0,
        long ReadyObjectPlaintextBytes = 0,
        long LiveVersionCount = 0,
        long LiveVersionLogicalBytes = 0,
        long ActiveUploadCount = 0,
        long ActiveUploadDeclaredBytes = 0,
        long ActiveUploadReceivedBytes = 0,
        long PendingPrimaryDeletionObjectCount = 0,
        long PendingPrimaryDeletionPlaintextBytes = 0,
        long PrimaryDeletedObjectCount = 0,
        long PrimaryDeletedPlaintextBytes = 0);
}
