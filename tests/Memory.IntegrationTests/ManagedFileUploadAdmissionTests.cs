using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Memory.IntegrationTests;

public sealed class ManagedFileUploadAdmissionTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    private const string AdmissionPath = "/api/files/uploads/admission";
    private const string ReusePath = "/api/files/uploads/reuse";

    [DockerRequiredFact]
    public async Task Explicit_reuse_creates_one_logical_reference_and_recovers_the_same_receipt()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var actor = await ReadActorAsync(db);
        var project = "explicit-reuse-" + NewIdentity();
        services.GetRequiredService<IRequestActorAccessor>().Current = actor with { AllowedProjectIds = [project] };
        var (source, content) = await SeedFileAsync(db, actor, project);
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        await foundation.UpsertExplicitGrantAsync(new(Guid.NewGuid(), project, actor.UserId!.Value.ToString("D"),
            "metadata", AuthorizationEffect.Allow, "fixture", 0), default);
        await GrantReuseRightAsync(foundation, actor, project, source.FileAssetId, "download", Guid.NewGuid(), AuthorizationEffect.Allow, 0);
        using var first = await CreateReuseClientAsync(services, actor, project);
        using var second = await CreateReuseClientAsync(services, actor, project);
        var request = ReuseRequest(project, source, content);

        var results = await Task.WhenAll(ConfirmReuseAsync(first, request),
            ConfirmReuseAsync(second, request with { ProjectId = project.ToUpperInvariant() }));
        var created = results.Single(result => !result.Replayed);
        results.Single(result => result.Replayed).Should().Be(created with { Replayed = true });
        created.SourceFileId.Should().Be(source.FileAssetId);
        created.SourceFileVersionId.Should().Be(source.Id);
        created.FileId.Should().NotBe(source.FileAssetId);
        created.FileVersionId.Should().NotBe(source.Id);
        (await ConfirmReuseAsync(first, request)).Should().Be(created with { Replayed = true });
        using var conflictingReplay = await first.PostAsJsonAsync(ReusePath, request with { Purpose = "different request" });
        conflictingReplay.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await conflictingReplay.Content.ReadAsStringAsync()).Should().Contain("RequestIdentityMismatch");
        using var competingName = await first.PostAsJsonAsync(ReusePath, request with { IdempotencyKey = NewIdentity() });
        competingName.StatusCode.Should().Be(HttpStatusCode.Conflict);

        string ParentsPath(Guid fileId) => $"/api/files/{fileId:D}/parents?projectId={project.ToUpperInvariant()}&limit=1";
        var relation = await db.FileRelations.AsNoTracking().SingleAsync(item => item.FileAssetId == created.FileId);
        relation.Kind.Should().Be(FileRelationKind.ParentFile);
        relation.TargetProjectId.Should().Be(project);
        relation.TargetId.Should().Be(source.FileAssetId.ToString("D"));
        relation.Purpose.Should().BeEmpty();
        var visibleLineage = await first.GetFromJsonAsync<ManagedFileParentPage>(ParentsPath(created.FileId));
        visibleLineage.Should().NotBeNull();
        visibleLineage!.FileId.Should().Be(created.FileId);
        visibleLineage.ParentFileIds.Should().Equal(source.FileAssetId);
        visibleLineage.HasMore.Should().BeFalse();
        var detail = await first.GetFromJsonAsync<ManagedFileInventoryResult>($"/api/files/{created.FileId:D}?projectId={project}");
        detail!.RelationCount.Should().Be(0);

        var attached = await db.FileVersions.AsNoTracking().SingleAsync(version => version.Id == created.FileVersionId);
        attached.ManagedObjectId.Should().Be(content.Id);
        attached.Classification.Should().Be(FileClassification.Restricted);
        attached.Lifecycle.Should().Be(FileVersionLifecycle.IntegrityVerified);
        attached.NeedsRescan.Should().BeTrue();
        attached.SearchProjectionAllowed.Should().BeFalse();
        attached.EmbeddingAllowed.Should().BeFalse();
        (await db.ManagedObjects.CountAsync(item => item.ProjectId == project)).Should().Be(1);
        (await db.ManagedTransferSessions.CountAsync(item => item.ProjectId == project)).Should().Be(0);
        (await db.ManagedObjectChunks.CountAsync(item => item.ManagedObjectId == content.Id)).Should().Be(0);
        (await db.FileVersions.CountAsync(item => item.ManagedObjectId == content.Id)).Should().Be(2);
        var audit = await db.FileAccessEvents.AsNoTracking().SingleAsync(item => item.FileAssetId == created.FileId);
        audit.ActorId.Should().Be(actor.UserId!.Value.ToString("D"));
        audit.Purpose.Should().Be(request.Purpose);
        audit.ReasonCode.Should().StartWith("SemanticReuse:v1:").And.NotContain(request.IdempotencyKey).And.NotContain(request.PlaintextSha256);

        await services.GetRequiredService<IManagedFileService>().RequestDeleteAsync(new(created.FileId, "fixture retirement", NewIdentity()), default);
        using var retiredLineage = await first.GetAsync(ParentsPath(created.FileId));
        retiredLineage.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var retiredReplay = await first.PostAsJsonAsync(ReusePath, request);
        retiredReplay.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var replacement = await ConfirmReuseAsync(first, request with
        {
            ProjectId = project.ToUpperInvariant(),
            IdempotencyKey = NewIdentity()
        });
        replacement.FileId.Should().NotBe(created.FileId);
        (await db.FileVersions.AsNoTracking().SingleAsync(version => version.Id == replacement.FileVersionId))
            .ManagedObjectId.Should().Be(content.Id);
        await GrantReuseRightAsync(foundation, actor, project, source.FileAssetId, "metadata", Guid.NewGuid(), AuthorizationEffect.Deny, 0);
        var hiddenLineage = await first.GetFromJsonAsync<ManagedFileParentPage>(ParentsPath(replacement.FileId));
        hiddenLineage.Should().NotBeNull();
        hiddenLineage!.ParentFileIds.Should().BeEmpty();
        hiddenLineage.HasMore.Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Explicit_reuse_replay_keeps_the_original_source_pin_after_a_new_source_version()
    {
        await using var factory = environment.GetFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IManagedObjectStore>(new NoBinaryAccess())));
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var actor = await ReadActorAsync(db);
        var project = "reuse-source-pin-" + NewIdentity();
        services.GetRequiredService<IRequestActorAccessor>().Current = actor with { AllowedProjectIds = [project] };
        var (source, content) = await SeedFileAsync(db, actor, project);
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        await foundation.UpsertExplicitGrantAsync(new(Guid.NewGuid(), project, actor.UserId!.Value.ToString("D"),
            "metadata", AuthorizationEffect.Allow, "fixture", 0), default);
        await GrantReuseRightAsync(foundation, actor, project, source.FileAssetId, "download", Guid.NewGuid(), AuthorizationEffect.Allow, 0);
        using var client = await CreateReuseClientAsync(services, actor, project, factory.CreateClient);
        var request = ReuseRequest(project, source, content);
        var created = await ConfirmReuseAsync(client, request);
        created.Replayed.Should().BeFalse();
        var originalRelation = await db.FileRelations.AsNoTracking().SingleAsync(row => row.FileAssetId == created.FileId);
        var originalAudit = await db.FileAccessEvents.AsNoTracking().SingleAsync(row => row.FileAssetId == created.FileId);

        var (newerVersion, newerContent) = await SeedFileAsync(db, actor, project, existingFile: source.FileAsset, versionNumber: 2);
        var latest = await client.GetFromJsonAsync<ManagedFileInventoryResult>($"/api/files/{source.FileAssetId:D}?projectId={project}");
        latest!.FileVersionId.Should().Be(newerVersion.Id);
        newerContent.Id.Should().NotBe(content.Id);

        var replay = await ConfirmReuseAsync(client, request);
        replay.Should().Be(created with { Replayed = true });
        replay.SourceFileVersionId.Should().Be(source.Id).And.NotBe(newerVersion.Id);
        using var conflict = await client.PostAsJsonAsync(ReusePath, ReuseRequest(project, newerVersion, newerContent) with
        {
            IdempotencyKey = request.IdempotencyKey
        });
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await conflict.Content.ReadAsStringAsync()).Should().Contain("RequestIdentityMismatch");

        var destination = await db.FileVersions.AsNoTracking().SingleAsync(row => row.FileAssetId == created.FileId);
        destination.Id.Should().Be(created.FileVersionId);
        destination.ManagedObjectId.Should().Be(content.Id);
        destination.ContentSha256.Should().Be(source.ContentSha256);
        var lineage = await client.GetFromJsonAsync<ManagedFileParentPage>($"/api/files/{created.FileId:D}/parents?projectId={project}");
        lineage!.ParentFileIds.Should().Equal(source.FileAssetId);
        (await db.FileRelations.AsNoTracking().SingleAsync(row => row.FileAssetId == created.FileId)).Should().BeEquivalentTo(originalRelation);
        (await db.FileAccessEvents.AsNoTracking().SingleAsync(row => row.FileAssetId == created.FileId)).Should().BeEquivalentTo(originalAudit);
        (await db.ManagedObjects.Where(item => item.ProjectId == project).Select(item => item.Id).ToArrayAsync())
            .Should().BeEquivalentTo(new[] { content.Id, newerContent.Id });
        (await db.ManagedObjectChunks.CountAsync(item => item.ManagedObjectId == content.Id || item.ManagedObjectId == newerContent.Id))
            .Should().Be(0);
        (await db.ManagedTransferSessions.CountAsync(item => item.ProjectId == project)).Should().Be(0);
    }

    [DockerRequiredFact]
    public async Task Explicit_reuse_masks_hidden_sources_and_rechecks_classification_and_reclaim_claims()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var actor = await ReadActorAsync(db);
        var project = "explicit-reuse-deny-" + NewIdentity();
        services.GetRequiredService<IRequestActorAccessor>().Current = actor with { AllowedProjectIds = [project] };
        var (source, content) = await SeedFileAsync(db, actor, project);
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        var metadata = Guid.NewGuid();
        var download = Guid.NewGuid();
        await GrantReuseRightAsync(foundation, actor, project, source.FileAssetId, "metadata", metadata, AuthorizationEffect.Allow, 0);
        await GrantReuseRightAsync(foundation, actor, project, source.FileAssetId, "download", download, AuthorizationEffect.Allow, 0);
        using var owner = await CreateReuseClientAsync(services, actor, project);
        var foreign = await AddActorAsync(db, actor, actor.TenantId!.Value);
        using var outsider = await CreateReuseClientAsync(services, foreign, project);
        var request = ReuseRequest(project, source, content);
        await ExpectAsync(outsider, request, HttpStatusCode.NotFound);
        await ExpectAsync(owner, request with { SourceFileVersionId = Guid.NewGuid() }, HttpStatusCode.NotFound);
        await ExpectAsync(owner, request with { ExpectedClassificationRevision = request.ExpectedClassificationRevision + 1 }, HttpStatusCode.Conflict);
        await ExpectAsync(owner, request with { PlaintextSha256 = NewDigest() }, HttpStatusCode.Conflict);
        await ExpectAsync(owner, request with { PlaintextLength = request.PlaintextLength + 1 }, HttpStatusCode.Conflict);
        await ExpectAsync(owner, request with { FileName = "ＦＩＸＴＵＲＥ.txt" }, HttpStatusCode.Conflict);

        await GrantReuseRightAsync(foundation, actor, project, source.FileAssetId, "metadata", metadata, AuthorizationEffect.Deny, 1);
        await ExpectAsync(owner, request, HttpStatusCode.NotFound);
        await GrantReuseRightAsync(foundation, actor, project, source.FileAssetId, "metadata", metadata, AuthorizationEffect.Allow, 2);
        await GrantReuseRightAsync(foundation, actor, project, source.FileAssetId, "download", download, AuthorizationEffect.Deny, 1);
        await ExpectAsync(owner, request, HttpStatusCode.NotFound);
        await GrantReuseRightAsync(foundation, actor, project, source.FileAssetId, "download", download, AuthorizationEffect.Allow, 2);
        await ExpectAsync(owner, request, HttpStatusCode.NotFound);
        await foundation.UpsertExplicitGrantAsync(new(Guid.NewGuid(), project, actor.UserId!.Value.ToString("D"),
            "metadata", AuthorizationEffect.Allow, "fixture", 0), default);

        source.Lifecycle = FileVersionLifecycle.Quarantined;
        source.Classification = FileClassification.Quarantined;
        await db.SaveChangesAsync();
        await ExpectAsync(owner, request, HttpStatusCode.NotFound);
        source.Lifecycle = FileVersionLifecycle.Ready;
        source.Classification = FileClassification.Normal;
        await db.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow;
        db.ManagedObjectReclaimClaims.Add(new ManagedObjectReclaimClaim
        {
            ManagedObjectId = content.Id,
            ClaimId = Guid.NewGuid(),
            Kind = ManagedObjectReclaimKind.FilePrimary,
            EncryptionGeneration = content.EncryptionGeneration,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
        await ExpectAsync(owner, request, HttpStatusCode.NotFound);

        (await db.FileAssets.CountAsync(item => item.ProjectId == project)).Should().Be(1);
        (await db.FileVersions.CountAsync(item => item.ManagedObjectId == content.Id)).Should().Be(1);
        (await db.FileAccessEvents.CountAsync(item => item.ProjectId == project && item.ReasonCode.StartsWith("SemanticReuse:"))).Should().Be(0);
        (await db.FileRelations.AnyAsync(item => ProjectContext.Matches(item.TargetProjectId, project) && item.Kind == FileRelationKind.ParentFile))
            .Should().BeFalse();

        static async Task ExpectAsync(HttpClient client, ConfirmManagedFileReuseRequest command, HttpStatusCode expected)
        {
            using var response = await client.PostAsJsonAsync(ReusePath, command);
            response.StatusCode.Should().Be(expected);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            if (expected == HttpStatusCode.NotFound)
                (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
        }
    }

    [DockerRequiredFact]
    public async Task Admission_discloses_only_ready_owned_matches_with_both_effective_rights_before_wrapping_or_writing()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var accessor = services.GetRequiredService<IRequestActorAccessor>();
        var actor = await ReadActorAsync(db);
        var project = "admission-" + Guid.NewGuid().ToString("N");
        var adjacent = project + "-adjacent";
        accessor.Current = actor with { AllowedProjectIds = [project, adjacent] };
        var (version, content) = await SeedFileAsync(db, actor, project);
        var keys = new CountingKeys();
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        var admission = CreateAdmission(services, keys);
        var request = Request(project, content.PlaintextSha256!);

        var metadataRule = Guid.NewGuid();
        var downloadRule = Guid.NewGuid();
        await SetRightAsync("metadata", AuthorizationEffect.Allow, metadataRule, 0);
        await SetRightAsync("download", AuthorizationEffect.Allow, downloadRule, 0);
        var exact = await admission.AdmitAsync(request with { ProjectId = project.ToUpperInvariant(), FileName = "  ＦＩＸＴＵＲＥ.txt " }, default);
        exact.Should().Be(new ManagedFileUploadAdmissionResult(ManagedFileUploadAdmissionOutcome.ExactDuplicate, version.FileAssetId, version.Id));
        var alternate = await admission.AdmitAsync(request with { FileName = "other.txt", IdempotencyKey = NewIdentity() }, default);
        alternate.Should().Be(new ManagedFileUploadAdmissionResult(ManagedFileUploadAdmissionOutcome.RequiresSemanticPurposeDecision));
        (await db.ManagedTransferSessions.CountAsync(row => row.ProjectId == project)).Should().Be(0);
        (await db.ManagedObjects.CountAsync(row => row.ProjectId == project)).Should().Be(1);
        keys.WrapCount.Should().Be(0);

        await SetRightAsync("metadata", AuthorizationEffect.Deny, metadataRule, 1);
        await AssertUploadAsync(request);
        await SetRightAsync("metadata", AuthorizationEffect.Allow, metadataRule, 2);
        await SetRightAsync("download", AuthorizationEffect.Deny, downloadRule, 1);
        await AssertUploadAsync(request);
        await SetRightAsync("download", AuthorizationEffect.Allow, downloadRule, 2);

        version.Classification = FileClassification.Quarantined;
        version.Lifecycle = FileVersionLifecycle.Quarantined;
        version.ClassificationRevision++;
        await db.SaveChangesAsync();
        await AssertUploadAsync(request);
        version.Classification = FileClassification.Normal;
        version.Lifecycle = FileVersionLifecycle.Ready;
        version.NeedsRescan = true;
        version.ClassificationRevision++;
        await db.SaveChangesAsync();
        await AssertUploadAsync(request);
        version.NeedsRescan = false;
        version.ClassificationRevision++;
        await db.SaveChangesAsync();

        await AssertUploadAsync(request with { PlaintextLength = 17 });
        await AssertUploadAsync(request with { PlaintextSha256 = NewDigest() });
        await AssertUploadAsync(request with { ProjectId = adjacent });
        var foreignOwner = await AddActorAsync(db, actor, actor.TenantId!.Value);
        accessor.Current = foreignOwner;
        await AssertUploadAsync(request);
        var foreignTenant = new Tenant { Slug = NewIdentity(), DisplayName = "Fixture", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Tenants.Add(foreignTenant);
        await db.SaveChangesAsync();
        accessor.Current = await AddActorAsync(db, actor, foreignTenant.Id);
        await AssertUploadAsync(request);
        accessor.Current = actor with { Scopes = [SecurityScopes.MemoryWrite] };
        await AssertUploadAsync(request);
        accessor.Current = actor with { AllowedProjectIds = [adjacent] };
        var inaccessible = () => admission.AdmitAsync(request with { IdempotencyKey = NewIdentity() }, default);
        await inaccessible.Should().ThrowAsync<UnauthorizedAccessException>();
        (await db.ManagedObjectChunks.CountAsync(chunk => chunk.ManagedObjectId == content.Id)).Should().Be(0);
        (await db.FileVersions.CountAsync(row => row.FileAssetId == version.FileAssetId)).Should().Be(1);

        Task<AuthorizationRule> SetRightAsync(string right, AuthorizationEffect effect, Guid id, long revision)
            => foundation.UpsertExplicitGrantAsync(new(id, project, actor.UserId!.Value.ToString("D"), right, effect,
                "fixture", revision, "File", version.FileAssetId.ToString("D")), default);

        async Task AssertUploadAsync(AdmitManagedFileUploadRequest command)
        {
            var before = keys.WrapCount;
            var output = await admission.AdmitAsync(command with { IdempotencyKey = NewIdentity() }, default);
            output.Outcome.Should().Be(ManagedFileUploadAdmissionOutcome.UploadRequired);
            output.FileId.Should().BeNull();
            output.FileVersionId.Should().BeNull();
            output.Upload.Should().NotBeNull();
            output.Upload!.Operation.Should().Be(ManagedTransferOperation.Upload);
            output.Upload.Object.ObjectId.Should().NotBe(content.Id);
            output.Upload.ResourcePath.Should().StartWith("/api/transfers/");
            keys.WrapCount.Should().Be(before + 1);
            (await db.ManagedObjectChunks.CountAsync(chunk => chunk.ManagedObjectId == output.Upload.Object.ObjectId)).Should().Be(0);
        }
    }

    [DockerRequiredFact]
    public async Task Admission_and_reuse_keep_identical_project_names_and_content_isolated_between_tenants()
    {
        await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
            {
                options.CurrentKeyId = "cross-tenant-fixture";
                options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            })));
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var template = await ReadActorAsync(db);
        var project = "admission-cross-tenant-" + NewIdentity();
        var first = await CreateTenantActorAsync();
        var second = await CreateTenantActorAsync();
        using var firstClient = await CreateReuseClientAsync(services, first, project, factory.CreateClient);
        using var secondClient = await CreateReuseClientAsync(services, second, project, factory.CreateClient);

        var (firstVersion, firstContent) = await SeedFileAsync(db, first, project);
        await GrantDeduplicationRightsAsync(first, firstVersion);
        var request = Request(project, firstContent.PlaintextSha256!);
        (await AdmitAsync(firstClient, request)).Should().Be(new ManagedFileUploadAdmissionResult(
            ManagedFileUploadAdmissionOutcome.ExactDuplicate, firstVersion.FileAssetId, firstVersion.Id));

        var secondAdmission = await AdmitAsync(secondClient, request);
        var secondUpload = AssertUpload(secondAdmission);
        secondUpload.Object.ObjectId.Should().NotBe(firstContent.Id);

        var reuse = ReuseRequest(project, firstVersion, firstContent);
        using var foreign = await secondClient.PostAsJsonAsync(ReusePath, reuse);
        using var unknown = await secondClient.PostAsJsonAsync(ReusePath, reuse with
        {
            SourceFileId = Guid.NewGuid(),
            SourceFileVersionId = Guid.NewGuid()
        });
        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknown.StatusCode.Should().Be(foreign.StatusCode);
        foreign.Headers.CacheControl!.NoStore.Should().BeTrue();
        unknown.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await foreign.Content.ReadAsStringAsync()).Should().BeEmpty();
        (await unknown.Content.ReadAsStringAsync()).Should().BeEmpty();

        var firstUpload = AssertUpload(await AdmitAsync(firstClient, request with { PlaintextSha256 = NewDigest() }));
        firstUpload.SessionId.Should().NotBe(secondUpload.SessionId);
        firstUpload.Object.ObjectId.Should().NotBe(secondUpload.Object.ObjectId).And.NotBe(firstContent.Id);
        var uploads = await db.ManagedTransferSessions.AsNoTracking().Where(row => row.ProjectId == project)
            .Select(row => new { row.TenantId, row.OwnerUserId, row.Id, row.ManagedObjectId }).ToArrayAsync();
        uploads.Select(upload => (upload.TenantId, upload.OwnerUserId, upload.Id, upload.ManagedObjectId)).Should().BeEquivalentTo(new[]
        {
            (first.TenantId, first.UserId, firstUpload.SessionId, firstUpload.Object.ObjectId),
            (second.TenantId, second.UserId, secondUpload.SessionId, secondUpload.Object.ObjectId)
        });

        var (secondVersion, secondContent) = await SeedFileAsync(db, second, project, request.PlaintextSha256);
        await GrantDeduplicationRightsAsync(second, secondVersion);
        (await AdmitAsync(secondClient, request with { IdempotencyKey = NewIdentity() })).Should().Be(new ManagedFileUploadAdmissionResult(
            ManagedFileUploadAdmissionOutcome.ExactDuplicate, secondVersion.FileAssetId, secondVersion.Id));
        secondContent.Id.Should().NotBe(firstContent.Id);
        (await db.FileVersions.CountAsync(row => row.FileAsset!.ProjectId == project)).Should().Be(2);

        async Task<ContextHubRequestActor> CreateTenantActorAsync()
        {
            var now = DateTimeOffset.UtcNow;
            var tenant = new Tenant { Slug = NewIdentity(), DisplayName = "Fixture", CreatedAt = now, UpdatedAt = now };
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
            return (await AddActorAsync(db, template, tenant.Id)) with { AllowedProjectIds = [project] };
        }

        async Task GrantDeduplicationRightsAsync(ContextHubRequestActor actor, FileVersion version)
        {
            services.GetRequiredService<IRequestActorAccessor>().Current = actor;
            var foundation = services.GetRequiredService<IPlatformFoundationStore>();
            await foundation.UpsertExplicitGrantAsync(new(Guid.NewGuid(), project, actor.UserId!.Value.ToString("D"),
                "metadata", AuthorizationEffect.Allow, "fixture", 0), default);
            await GrantReuseRightAsync(foundation, actor, project, version.FileAssetId, "download", Guid.NewGuid(), AuthorizationEffect.Allow, 0);
        }

        static async Task<ManagedFileUploadAdmissionResult> AdmitAsync(HttpClient client, AdmitManagedFileUploadRequest command)
        {
            using var response = await client.PostAsJsonAsync(AdmissionPath, command);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            using var payload = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            payload.RootElement.EnumerateObject().Select(property => property.Name).Should()
                .BeEquivalentTo("outcome", "fileId", "fileVersionId", "upload");
            return payload.RootElement.Deserialize<ManagedFileUploadAdmissionResult>(JsonSerializerOptions.Web)!;
        }

        static ManagedTransferSessionResult AssertUpload(ManagedFileUploadAdmissionResult result)
        {
            result.Outcome.Should().Be(ManagedFileUploadAdmissionOutcome.UploadRequired);
            result.FileId.Should().BeNull();
            result.FileVersionId.Should().BeNull();
            result.Upload.Should().NotBeNull();
            result.Upload!.Operation.Should().Be(ManagedTransferOperation.Upload);
            return result.Upload;
        }
    }

    [DockerRequiredFact]
    public async Task Concurrent_scoped_identity_consumes_once_and_never_replays_a_transfer_bearer()
    {
        using var outer = environment.GetFactory().Services.CreateScope();
        var db = outer.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actor = await ReadActorAsync(db);
        var project = "admission-race-" + NewIdentity();
        var request = Request(project, NewDigest());
        var keys = new CountingKeys();

        var results = await Task.WhenAll(AdmitInScopeAsync(request), AdmitInScopeAsync(request with
        {
            ProjectId = project.ToUpperInvariant(),
            FileName = "alternate.txt",
            Purpose = "alternate purpose"
        }));

        results.OfType<ManagedFileUploadAdmissionResult>().Single().Outcome.Should().Be(ManagedFileUploadAdmissionOutcome.UploadRequired);
        results.OfType<ManagedFileUploadAdmissionConsumedException>().Should().ContainSingle();
        keys.WrapCount.Should().Be(1);
        (await db.ManagedTransferSessions.CountAsync(row => ProjectContext.Matches(row.ProjectId, project))).Should().Be(1);

        var adjacent = await AdmitInScopeAsync(request with { ProjectId = project + "-adjacent" });
        adjacent.Should().BeOfType<ManagedFileUploadAdmissionResult>().Which.Outcome.Should().Be(ManagedFileUploadAdmissionOutcome.UploadRequired);

        async Task<object> AdmitInScopeAsync(AdmitManagedFileUploadRequest command)
        {
            using var scope = environment.GetFactory().Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = actor;
            try { return await CreateAdmission(scope.ServiceProvider, keys).AdmitAsync(command, default); }
            catch (ManagedFileUploadAdmissionConsumedException exception) { return exception; }
        }
    }

    [DockerRequiredFact]
    public async Task Quota_reservations_are_scoped_and_exclude_expired_and_completed_uploads()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var accessor = services.GetRequiredService<IRequestActorAccessor>();
        var actor = await ReadActorAsync(db);
        var project = "admission-quota-" + NewIdentity();
        var request = Request(project, NewDigest()) with { PlaintextLength = 16 };
        var keys = new CountingKeys();
        var admission = CreateAdmission(services, keys, new ManagedTransferOptions { MaxActiveUploadBytesPerOwnerProject = 16 });

        accessor.Current = actor;
        var first = (await admission.AdmitAsync(request, default)).Upload!;
        var retry = request with { IdempotencyKey = NewIdentity() };
        await FluentActions.Awaiting(() => admission.AdmitAsync(retry, default)).Should().ThrowAsync<ManagedUploadQuotaExceededException>();
        keys.WrapCount.Should().Be(1);

        await admission.AdmitAsync(retry with { ProjectId = project + "-other" }, default);
        accessor.Current = await AddActorAsync(db, actor, actor.TenantId!.Value);
        await admission.AdmitAsync(retry with { IdempotencyKey = NewIdentity() }, default);
        var tenant = new Tenant { Slug = NewIdentity(), DisplayName = "Fixture", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        accessor.Current = await AddActorAsync(db, actor, tenant.Id);
        await admission.AdmitAsync(retry with { IdempotencyKey = NewIdentity() }, default);

        accessor.Current = actor;
        await db.ManagedTransferSessions.Where(row => row.Id == first.SessionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.State, ManagedTransferSessionState.Completed));
        var second = (await admission.AdmitAsync(retry, default)).Upload!;
        await db.ManagedTransferSessions.Where(row => row.Id == second.SessionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        var third = (await admission.AdmitAsync(retry with { IdempotencyKey = NewIdentity() }, default)).Upload!;
        third.SessionId.Should().NotBe(second.SessionId);
        keys.WrapCount.Should().Be(6);
    }

    private static IManagedFileUploadAdmissionService CreateAdmission(IServiceProvider services, CountingKeys keys,
        ManagedTransferOptions? settings = null)
    {
        var db = services.GetRequiredService<MemoryDbContext>();
        var actor = services.GetRequiredService<IRequestActorAccessor>();
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        var options = Options.Create(settings ?? new ManagedTransferOptions());
        var transfers = new ManagedTransferService(db, actor, services.GetRequiredService<IClock>(), new NoBinaryAccess(), keys, foundation, options);
        return new ManagedFileUploadAdmissionService(db, actor, foundation, transfers, options);
    }

    private static async Task<ContextHubRequestActor> ReadActorAsync(MemoryDbContext db)
    {
        var user = await db.TenantUsers.AsNoTracking().SingleAsync(row => row.Username == "contract-test-admin");
        return new(user.TenantId, user.Id, user.Username, user.Role,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage], [], true);
    }

    private static async Task<ContextHubRequestActor> AddActorAsync(MemoryDbContext db, ContextHubRequestActor template, Guid tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        var username = NewIdentity();
        var user = new TenantUser
        {
            TenantId = tenantId,
            Username = username,
            Email = username + "@example.test",
            DisplayName = "Fixture",
            Role = TenantUserRole.Admin,
            PasswordHash = "fixture-only",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.TenantUsers.Add(user);
        await db.SaveChangesAsync();
        return template with { TenantId = tenantId, UserId = user.Id, Username = username, Role = user.Role };
    }

    private static async Task<(FileVersion Version, ManagedObject Content)> SeedFileAsync(MemoryDbContext db, ContextHubRequestActor actor,
        string project, string? digest = null, FileAsset? existingFile = null, int versionNumber = 1)
    {
        var now = DateTimeOffset.UtcNow;
        var content = new ManagedObject
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = project,
            State = ManagedObjectState.Ready,
            StorageId = NewDigest(),
            PlaintextSha256 = digest ?? NewDigest(),
            PlaintextLength = 16,
            ChunkSize = 65536,
            ChunkCount = 1,
            KeyId = "fixture",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            StagedUntil = now.AddHours(1),
            CreatedAt = now,
            UpdatedAt = now
        };
        var file = existingFile ?? new FileAsset
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = project,
            State = FileAssetState.Active,
            LogicalFileName = "fixture.txt",
            NormalizedFileName = "fixture.txt",
            CreatedAt = now,
            UpdatedAt = now
        };
        var version = new FileVersion
        {
            FileAsset = file,
            ManagedObject = content,
            VersionNumber = versionNumber,
            ContentSha256 = content.PlaintextSha256,
            DeduplicationScopeKey = NewDigest(),
            Lifecycle = FileVersionLifecycle.Ready,
            Classification = FileClassification.Normal,
            LastScanAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.FileVersions.Add(version);
        await db.SaveChangesAsync();
        return (version, content);
    }

    private static AdmitManagedFileUploadRequest Request(string project, string digest)
        => new(project, "fixture.txt", digest, 16, "synthetic purpose", NewIdentity());

    private static ConfirmManagedFileReuseRequest ReuseRequest(string project, FileVersion source, ManagedObject content)
        => new(project, source.FileAssetId, source.Id, source.ClassificationRevision, content.PlaintextSha256!,
            content.PlaintextLength, "second-usage.txt", "secondary purpose", NewIdentity());

    private async Task<HttpClient> CreateReuseClientAsync(IServiceProvider services, ContextHubRequestActor actor, string project,
        Func<HttpClient>? createClient = null)
    {
        var service = services.GetRequiredService<ITenantSecurityService>();
        var token = await service.CreateTokenAsync(new(actor.TenantId!.Value, actor.UserId!.Value,
            "Synthetic file reuse", Scopes: [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], AllowedProjectIds: [project]), default);
        var client = createClient?.Invoke() ?? environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        return client;
    }

    private static Task<AuthorizationRule> GrantReuseRightAsync(IPlatformFoundationStore foundation, ContextHubRequestActor actor,
        string project, Guid fileId, string right, Guid ruleId, AuthorizationEffect effect, long revision)
        => foundation.UpsertExplicitGrantAsync(new(ruleId, project, actor.UserId!.Value.ToString("D"), right, effect,
            "fixture", revision, "File", fileId.ToString("D")), default);

    private static async Task<ManagedFileReuseReceipt> ConfirmReuseAsync(HttpClient client, ConfirmManagedFileReuseRequest request)
    {
        using var response = await client.PostAsJsonAsync(ReusePath, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().NotContain(request.PlaintextSha256).And.NotContain(request.IdempotencyKey).And.NotContain("capability").And.NotContain("provider");
        return (await response.Content.ReadFromJsonAsync<ManagedFileReuseReceipt>())!;
    }

    private static string NewIdentity() => Guid.NewGuid().ToString("N");

    private static string NewDigest() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private sealed class CountingKeys : IManagedFileKeyAuthority
    {
        private int wrapCount;
        public int WrapCount => Volatile.Read(ref wrapCount);

        public WrappedManagedKey Wrap(Guid objectId, int generation, ReadOnlySpan<byte> plaintextKey)
        {
            Interlocked.Increment(ref wrapCount);
            return new("fixture", new byte[32], new byte[12], new byte[16]);
        }

        public byte[] Unwrap(Guid objectId, int generation, WrappedManagedKey wrappedKey) => throw new NotSupportedException();
        public WrappedManagedKey Rewrap(Guid objectId, int generation, WrappedManagedKey wrappedKey) => throw new NotSupportedException();
    }

    private sealed class NoBinaryAccess : IManagedObjectStore
    {
        public Task PutChunkAsync(string storageId, int chunkIndex, ReadOnlyMemory<byte> ciphertext, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> ReadChunkAsync(string storageId, int chunkIndex, Memory<byte> destination, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ChunkExistsAsync(string storageId, int chunkIndex, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteObjectAsync(string storageId, CancellationToken ct) => throw new NotSupportedException();
    }
}
