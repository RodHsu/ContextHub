using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class ManagedFileQuarantineReviewEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Quarantine_review_reads_only_the_exact_current_approved_marker_without_disclosing_or_writing_evidence()
    {
        var factory = environment.GetFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var security = services.GetRequiredService<ITenantSecurityService>();
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var suffix = Guid.NewGuid().ToString("N");
        var project = $"quarantine-review-{suffix}";
        var other = $"quarantine-other-{suffix}";
        var now = DateTimeOffset.UtcNow;
        var foreignTenant = new Tenant { Slug = $"review-foreign-{suffix}", DisplayName = "Synthetic foreign tenant" };
        db.Tenants.Add(foreignTenant);
        await db.SaveChangesAsync();
        var foreignOwner = new TenantUser { TenantId = foreignTenant.Id, Username = "foreign-review-owner", Role = TenantUserRole.Owner };
        db.TenantUsers.Add(foreignOwner);
        await db.SaveChangesAsync();

        var approved = AddVersion(owner, project, 7, needsRescan: true);
        var readySibling = AddVersion(owner, project, 8, needsRescan: false, file: approved.FileAsset, quarantined: false, number: 2);
        var plain = AddVersion(owner, project, 4, needsRescan: true);
        var idle = AddVersion(owner, project, 5, needsRescan: false);
        var denied = AddVersion(owner, project, 2, needsRescan: true);
        var outside = AddVersion(owner, other, 3, needsRescan: true);
        var foreign = AddVersion(foreignOwner, project, 6, needsRescan: true);
        var deletedAsset = AddVersion(owner, project, 2, needsRescan: true);
        deletedAsset.FileAsset!.State = FileAssetState.LogicalDeleted;
        deletedAsset.FileAsset.DeletedAt = now;
        await db.SaveChangesAsync();

        AddMarker(approved, 7, projectId: project.ToUpperInvariant());
        AddMarker(plain, 3);
        AddMarker(plain, 4, actor: foreignOwner);
        AddMarker(plain, 4, projectId: other);
        AddMarker(plain, 4, allowed: false);
        AddMarker(plain, 4, operation: FileOperation.SecurityRescan);
        AddMarker(plain, 4, versionId: approved.Id);
        AddMarker(plain, 4, fileId: approved.FileAssetId);
        AddMarker(idle, 5);
        AddMarker(denied, 2);
        AddMarker(outside, 3);
        AddMarker(foreign, 6, actor: foreignOwner);
        await db.SaveChangesAsync();

        await using (var grantScope = factory.Services.CreateAsyncScope())
        {
            grantScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current =
                new(owner.TenantId, owner.Id, owner.Username, TenantUserRole.Owner,
                    [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage], [project, other], true);
            var foundation = grantScope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
            foreach (var version in new[] { approved, plain, idle, denied, deletedAsset })
            {
                await foundation.UpsertExplicitGrantAsync(new(Guid.NewGuid(), project, owner.Id.ToString("D"), "metadata",
                    version == denied ? AuthorizationEffect.Deny : AuthorizationEffect.Allow,
                    "synthetic review metadata grant", 0, "File", version.FileAssetId.ToString("D")), default);
            }
            await foundation.UpsertExplicitGrantAsync(new(Guid.NewGuid(), other, owner.Id.ToString("D"), "metadata",
                AuthorizationEffect.Allow, "synthetic other project metadata grant", 0, "File", outside.FileAssetId.ToString("D")), default);
        }

        var versionIds = new[] { approved.Id, readySibling.Id, plain.Id, idle.Id, denied.Id, outside.Id, foreign.Id, deletedAsset.Id };
        var priorEvents = await ReadEventsAsync();
        var priorVersions = await ReadVersionsAsync();
        var priorFindings = await db.FileSecurityFindings.CountAsync(finding => versionIds.Contains(finding.FileVersionId));
        using var reviewer = await ClientAsync([SecurityScopes.MemoryRead, SecurityScopes.SecurityManage], [project, other]);
        using var restrictedReviewer = await ClientAsync([SecurityScopes.MemoryRead, SecurityScopes.SecurityManage], [project]);
        using var metadataReader = await ClientAsync([SecurityScopes.MemoryRead], [project]);
        using var securityOnly = await ClientAsync([SecurityScopes.SecurityManage], [project]);
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;

        await AssertReviewAsync(reviewer, approved, $"  {project.ToUpperInvariant()}  ", project, approvedRescanPending: true);
        await AssertReviewAsync(reviewer, plain, project, project, approvedRescanPending: false);
        await AssertReviewAsync(reviewer, idle, project, project, approvedRescanPending: false);
        await AssertReviewAsync(reviewer, outside, other, other, approvedRescanPending: true);
        await AssertStatusAsync(reviewer, readySibling, project, HttpStatusCode.NotFound);
        await AssertStatusAsync(reviewer, deletedAsset, project, HttpStatusCode.NotFound);
        await AssertStatusAsync(reviewer, approved, other, HttpStatusCode.NotFound);
        await AssertStatusAsync(reviewer, approved, project, HttpStatusCode.NotFound, fileId: plain.FileAssetId);
        await AssertStatusAsync(reviewer, foreign, project, HttpStatusCode.NotFound);
        await AssertStatusAsync(reviewer, denied, project, HttpStatusCode.NotFound);
        await AssertStatusAsync(restrictedReviewer, outside, other, HttpStatusCode.NotFound);
        await AssertStatusAsync(metadataReader, approved, project, HttpStatusCode.Forbidden);
        await AssertStatusAsync(securityOnly, approved, project, HttpStatusCode.Forbidden);
        await AssertStatusAsync(anonymous, approved, project, HttpStatusCode.Unauthorized);
        foreach (var invalidProject in new[] { null, "  ", "*" })
            await AssertStatusAsync(reviewer, approved, invalidProject, HttpStatusCode.BadRequest);

        (await ReadEventsAsync()).Should().BeEquivalentTo(priorEvents);
        (await ReadVersionsAsync()).Should().BeEquivalentTo(priorVersions);
        (await db.FileSecurityFindings.CountAsync(finding => versionIds.Contains(finding.FileVersionId))).Should().Be(priorFindings);

        FileVersion AddVersion(TenantUser user, string projectId, int revision, bool needsRescan, FileAsset? file = null,
            bool quarantined = true, int number = 1)
        {
            var name = $"synthetic-{Guid.NewGuid():N}";
            file ??= new FileAsset
            {
                TenantId = user.TenantId,
                OwnerUserId = user.Id,
                ProjectId = projectId,
                LogicalFileName = name,
                NormalizedFileName = name,
                State = FileAssetState.Active,
                CreatedByActorId = user.Id.ToString("D"),
                CreatedAt = now,
                UpdatedAt = now
            };
            var managedObject = new ManagedObject
            {
                TenantId = user.TenantId,
                OwnerUserId = user.Id,
                ProjectId = projectId,
                State = ManagedObjectState.Ready,
                StorageId = Guid.NewGuid().ToString("N") + suffix,
                PlaintextLength = 1,
                ChunkSize = 65536,
                ChunkCount = 1,
                KeyId = "synthetic-storage-key",
                WrappedDek = new byte[32],
                WrapNonce = new byte[12],
                WrapTag = new byte[16],
                CreatedAt = now,
                UpdatedAt = now,
                StagedUntil = now
            };
            var version = new FileVersion
            {
                FileAsset = file,
                ManagedObject = managedObject,
                VersionNumber = number,
                ContentSha256 = new string('a', 64),
                DeduplicationScopeKey = $"{file.Id:D}:{number}",
                Lifecycle = quarantined ? FileVersionLifecycle.Quarantined : FileVersionLifecycle.Ready,
                Classification = quarantined ? FileClassification.Quarantined : FileClassification.Normal,
                ClassificationRevision = revision,
                NeedsRescan = needsRescan,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.FileVersions.Add(version);
            return version;
        }

        void AddMarker(FileVersion version, long revision, TenantUser? actor = null, string? projectId = null,
            bool allowed = true, FileOperation operation = FileOperation.SecurityRelease, Guid? fileId = null, Guid? versionId = null)
        {
            var reporter = actor ?? owner;
            db.FileAccessEvents.Add(new FileAccessEvent
            {
                FileAssetId = fileId ?? version.FileAssetId,
                FileVersionId = versionId ?? version.Id,
                TenantId = reporter.TenantId,
                OwnerUserId = reporter.Id,
                ProjectId = projectId ?? version.FileAsset!.ProjectId!,
                ActorId = "synthetic-private-reviewer",
                Operation = operation,
                Purpose = "synthetic-private-evidence",
                Allowed = allowed,
                ReasonCode = $"ExternalApprovalVerifiedRescanRequired:{revision.ToString(CultureInfo.InvariantCulture)}",
                CreatedAt = now
            });
        }

        async Task<HttpClient> ClientAsync(string[] scopes, string[] projects)
        {
            var token = await security.CreateTokenAsync(new(owner.TenantId, owner.Id, "Synthetic quarantine reviewer",
                Scopes: scopes, AllowedProjectIds: projects), default);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
            return client;
        }

        Task<FileAccessEvent[]> ReadEventsAsync()
            => db.FileAccessEvents.AsNoTracking().Where(item => item.FileVersionId.HasValue && versionIds.Contains(item.FileVersionId.Value)).ToArrayAsync();

        async Task<VersionSnapshot[]> ReadVersionsAsync()
            => await db.FileVersions.AsNoTracking().Where(item => versionIds.Contains(item.Id))
                .Select(item => new VersionSnapshot(item.Id, item.ClassificationRevision, item.Classification, item.Lifecycle, item.NeedsRescan, item.UpdatedAt))
                .ToArrayAsync();
    }

    private static async Task AssertReviewAsync(HttpClient client, FileVersion version, string requestedProject,
        string expectedProject, bool approvedRescanPending)
    {
        using var response = await client.GetAsync(ReviewPath(version, requestedProject));
        response.EnsureSuccessStatusCode();
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var result = document.RootElement;
        result.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(new[]
        {
            "fileId", "fileVersionId", "projectId", "classificationRevision", "needsRescan", "approvedRescanPending"
        });
        result.GetProperty("fileId").GetGuid().Should().Be(version.FileAssetId);
        result.GetProperty("fileVersionId").GetGuid().Should().Be(version.Id);
        result.GetProperty("projectId").GetString().Should().Be(expectedProject);
        result.GetProperty("classificationRevision").GetInt64().Should().Be(version.ClassificationRevision);
        result.GetProperty("needsRescan").GetBoolean().Should().Be(version.NeedsRescan);
        result.GetProperty("approvedRescanPending").GetBoolean().Should().Be(approvedRescanPending);
    }

    private static async Task AssertStatusAsync(HttpClient client, FileVersion version, string? project, HttpStatusCode status, Guid? fileId = null)
    {
        using var response = await client.GetAsync(ReviewPath(version, project, fileId));
        response.StatusCode.Should().Be(status);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().NotContain("synthetic-private-evidence").And.NotContain("synthetic-private-reviewer");
    }

    private static string ReviewPath(FileVersion version, string? project, Guid? fileId = null)
    {
        var route = $"/api/files/{(fileId ?? version.FileAssetId):D}/versions/{version.Id:D}/quarantine-review";
        return project is null ? route : $"{route}?projectId={Uri.EscapeDataString(project)}";
    }

    private sealed record VersionSnapshot(Guid Id, long Revision, FileClassification Classification,
        FileVersionLifecycle Lifecycle, bool NeedsRescan, DateTimeOffset UpdatedAt);
}
