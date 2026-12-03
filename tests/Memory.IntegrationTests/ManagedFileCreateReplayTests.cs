using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class ManagedFileCreateReplayTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Create_replays_only_in_its_current_canonical_project_or_unassigned_scope()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var accessor = services.GetRequiredService<IRequestActorAccessor>();
        var actor = await GetBootstrapActorAsync(db);
        var projectA = $"replay-a-{Guid.NewGuid():N}";
        var projectB = $"replay-b-{Guid.NewGuid():N}";
        accessor.Current = actor with { AllowedProjectIds = [projectA, projectB] };
        var objectA = AddReadyObject(db, actor, projectA);
        var objectB = AddReadyObject(db, actor, projectB);
        var unassignedObject = AddReadyObject(db, actor, projectA);
        await db.SaveChangesAsync();
        var files = services.GetRequiredService<IManagedFileService>();
        var request = Request(objectA, projectA, Guid.NewGuid().ToString("N"));

        var first = await files.CreateAsync(request, default);
        first.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
        var alias = await files.CreateAsync(request with { ProjectId = projectA.ToUpperInvariant() }, default);
        alias.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
        alias.FileId.Should().Be(first.FileId);
        alias.FileVersionId.Should().Be(first.FileVersionId);
        alias.BinaryReused.Should().BeTrue();

        accessor.Current = actor with { AllowedProjectIds = [projectB] };
        var adjacent = await files.CreateAsync(request with { ProjectId = projectB, ManagedObjectId = objectB.Id }, default);
        adjacent.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
        adjacent.FileId.Should().NotBe(first.FileId!.Value);
        adjacent.FileVersionId.Should().NotBe(first.FileVersionId!.Value);
        (await db.FileAssets.AsNoTracking().SingleAsync(asset => asset.Id == adjacent.FileId)).ProjectId.Should().Be(projectB);
        Func<Task> denied = () => files.CreateAsync(request, default);
        await denied.Should().ThrowAsync<UnauthorizedAccessException>();

        accessor.Current = actor with { AllowedProjectIds = [projectA, projectB] };
        var unassignedRequest = request with { ProjectId = null, ManagedObjectId = unassignedObject.Id };
        var unassigned = await files.CreateAsync(unassignedRequest, default);
        unassigned.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
        unassigned.FileId.Should().NotBe(first.FileId!.Value).And.NotBe(adjacent.FileId!.Value);
        var draft = await db.FileAssets.AsNoTracking().SingleAsync(asset => asset.Id == unassigned.FileId);
        draft.ProjectId.Should().BeNull();
        draft.State.Should().Be(FileAssetState.Unassigned);
        var draftReplay = await files.CreateAsync(unassignedRequest with { ProjectId = "  " }, default);
        draftReplay.FileVersionId.Should().Be(unassigned.FileVersionId);
        (await db.FileAccessEvents.CountAsync(row => row.ReasonCode == "Created:" + request.IdempotencyKey)).Should().Be(3);
    }

    [DockerRequiredFact]
    public async Task Tenant_admin_cannot_replay_another_uploaders_creation_receipt()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var accessor = services.GetRequiredService<IRequestActorAccessor>();
        var admin = await GetBootstrapActorAsync(db);
        admin.IsAdmin.Should().BeTrue();
        var projectId = $"replay-owner-{Guid.NewGuid():N}";
        var memberUser = new TenantUser
        {
            TenantId = admin.TenantId!.Value,
            Username = $"replay-member-{Guid.NewGuid():N}",
            DisplayName = "Replay Member",
            Email = $"{Guid.NewGuid():N}@example.test",
            PasswordHash = "synthetic-fixture-only",
            Role = TenantUserRole.Member,
            Status = TenantUserStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.TenantUsers.Add(memberUser);
        await db.SaveChangesAsync();
        var member = admin with
        {
            UserId = memberUser.Id,
            Username = memberUser.Username,
            Role = memberUser.Role,
            AllowedProjectIds = [projectId]
        };
        var memberObject = AddReadyObject(db, member, projectId);
        var adminObject = AddReadyObject(db, admin, projectId);
        await db.SaveChangesAsync();
        var request = Request(memberObject, projectId, Guid.NewGuid().ToString("N"));
        var files = services.GetRequiredService<IManagedFileService>();

        accessor.Current = member;
        var memberResult = await files.CreateAsync(request, default);
        accessor.Current = admin;
        var adminResult = await files.CreateAsync(request with { ManagedObjectId = adminObject.Id }, default);
        adminResult.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
        adminResult.FileId.Should().NotBe(memberResult.FileId!.Value);
        adminResult.FileVersionId.Should().NotBe(memberResult.FileVersionId!.Value);
        (await db.FileAssets.AsNoTracking().SingleAsync(asset => asset.Id == adminResult.FileId))
            .OwnerUserId.Should().Be(admin.UserId);
    }

    [DockerRequiredFact]
    public async Task Request_lock_serializes_alias_retries_even_with_different_filenames()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actor = await GetBootstrapActorAsync(db);
        var projectId = $"replay-race-{Guid.NewGuid():N}";
        var managedObject = AddReadyObject(db, actor, projectId);
        await db.SaveChangesAsync();
        var request = Request(managedObject, projectId, Guid.NewGuid().ToString("N"));

        var results = await Task.WhenAll(CreateAsync(request), CreateAsync(request with
        {
            ProjectId = projectId.ToUpperInvariant(),
            FileName = "other-name.txt"
        }));

        results.Should().OnlyContain(result => result.Outcome == ManagedFileCreateOutcome.Created);
        results.Select(result => result.FileVersionId).Distinct().Should().ContainSingle();
        (await db.FileAccessEvents.CountAsync(row => row.ReasonCode == "Created:" + request.IdempotencyKey)).Should().Be(1);
        (await db.FileVersions.CountAsync(version => version.ManagedObjectId == managedObject.Id)).Should().Be(1);

        async Task<ManagedFileCreateResult> CreateAsync(CreateManagedFileRequest command)
        {
            using var child = environment.GetFactory().Services.CreateScope();
            child.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = actor;
            return await child.ServiceProvider.GetRequiredService<IManagedFileService>().CreateAsync(command, default);
        }
    }

    [DockerRequiredFact]
    public async Task Replay_rechecks_the_current_asset_scope_and_live_version()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var actor = await GetBootstrapActorAsync(db);
        services.GetRequiredService<IRequestActorAccessor>().Current = actor;
        var projectId = $"replay-drift-{Guid.NewGuid():N}";
        var managedObject = AddReadyObject(db, actor, projectId);
        await db.SaveChangesAsync();
        var request = Request(managedObject, projectId, Guid.NewGuid().ToString("N"));
        var files = services.GetRequiredService<IManagedFileService>();
        var result = await files.CreateAsync(request, default);
        var asset = await db.FileAssets.SingleAsync(row => row.Id == result.FileId);
        var version = await db.FileVersions.SingleAsync(row => row.Id == result.FileVersionId);
        Func<Task> replay = () => files.CreateAsync(request, default);

        asset.ProjectId = projectId + "-adjacent";
        await db.SaveChangesAsync();
        await replay.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("File version is not available.");

        asset.ProjectId = projectId;
        version.Lifecycle = FileVersionLifecycle.LogicalDeleted;
        await db.SaveChangesAsync();
        await replay.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("File version is not available.");

        var receipt = await db.FileAccessEvents.SingleAsync(row => row.ReasonCode == "Created:" + request.IdempotencyKey);
        receipt.FileVersionId = null;
        await db.SaveChangesAsync();
        await replay.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("File version is not available.");
        (await db.FileAccessEvents.CountAsync(row => row.ReasonCode == "Created:" + request.IdempotencyKey)).Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Same_name_and_content_can_be_registered_again_after_logical_deletion()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var actor = await GetBootstrapActorAsync(db);
        services.GetRequiredService<IRequestActorAccessor>().Current = actor;
        var project = $"reupload-history-{Guid.NewGuid():N}";
        var originalObject = AddReadyObject(db, actor, project);
        var replacementObject = AddReadyObject(db, actor, project);
        replacementObject.PlaintextSha256 = originalObject.PlaintextSha256;
        await db.SaveChangesAsync();

        var files = services.GetRequiredService<IManagedFileService>();
        var originalRequest = Request(originalObject, project, Guid.NewGuid().ToString("N"));
        var original = await files.CreateAsync(originalRequest, default);
        var originalAssetId = original.FileId!.Value;
        var originalVersionId = original.FileVersionId!.Value;

        // Keep a legacy v1 key in persisted history to cover upgrades as well as fresh databases.
        var legacyInput = string.Join('|', actor.TenantId, actor.UserId, project, originalRequest.FileName, originalObject.PlaintextSha256);
        var legacyKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(legacyInput)));
        await db.FileVersions.Where(version => version.Id == originalVersionId)
            .ExecuteUpdateAsync(update => update.SetProperty(version => version.DeduplicationScopeKey, legacyKey));
        var delete = await files.RequestDeleteAsync(new(originalAssetId, "Fixture retirement", "retire-original"), default);
        delete.State.Should().Be(FileDeletionState.PhysicalDeletePending);

        var replacementRequest = Request(replacementObject, project, Guid.NewGuid().ToString("N"));
        var replacement = await files.CreateAsync(replacementRequest, default);
        replacement.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
        replacement.FileId.Should().NotBe(originalAssetId);
        replacement.FileVersionId.Should().NotBe(originalVersionId);
        replacement.VersionNumber.Should().Be(1);
        replacement.BinaryReused.Should().BeFalse();
        var replay = await files.CreateAsync(replacementRequest with { ProjectId = project.ToUpperInvariant() }, default);
        replay.FileId.Should().Be(replacement.FileId);
        replay.FileVersionId.Should().Be(replacement.FileVersionId);

        var retired = await db.FileVersions.AsNoTracking().SingleAsync(version => version.Id == originalVersionId);
        retired.DeduplicationScopeKey.Should().Be(legacyKey);
        retired.Lifecycle.Should().Be(FileVersionLifecycle.LogicalDeleted);
        var current = await db.FileVersions.AsNoTracking().SingleAsync(version => version.Id == replacement.FileVersionId);
        current.DeduplicationScopeKey.Should().NotBe(legacyKey);
        current.ContentSha256.Should().Be(retired.ContentSha256);
        current.ManagedObjectId.Should().Be(replacementObject.Id);
        (await db.FileAccessEvents.CountAsync(row => row.ReasonCode == "Created:" + originalRequest.IdempotencyKey)).Should().Be(1);
        (await db.FileAccessEvents.CountAsync(row => row.ReasonCode == "Created:" + replacementRequest.IdempotencyKey)).Should().Be(1);
        (await db.ManagedObjects.AsNoTracking().SingleAsync(row => row.Id == originalObject.Id)).State.Should().Be(ManagedObjectState.Ready);
    }

    [DockerRequiredFact]
    public async Task Registration_queries_only_scoped_same_name_ids_or_the_target_version_number()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var admin = await GetBootstrapActorAsync(db);
        var now = DateTimeOffset.UtcNow;
        var member = new TenantUser
        {
            TenantId = admin.TenantId!.Value,
            Username = $"files-query-{Guid.NewGuid():N}",
            DisplayName = "File Query Fixture",
            Email = $"{Guid.NewGuid():N}@example.test",
            PasswordHash = "synthetic-fixture-only",
            Role = TenantUserRole.Member,
            Status = TenantUserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.TenantUsers.Add(member);
        await db.SaveChangesAsync();
        var project = $"file-registration-query-{Guid.NewGuid():N}";
        var actor = admin with { UserId = member.Id, Username = member.Username, Role = member.Role, AllowedProjectIds = [project] };
        var accessor = services.GetRequiredService<IRequestActorAccessor>();
        accessor.Current = actor;
        var target = SeedFile(actor, project, "fixture.txt", FileAssetState.Active, 1, 4);
        var sameName = SeedFile(actor, project.ToUpperInvariant(), "fixture.txt", FileAssetState.Active, 1);
        SeedFile(actor, project, "fixture.txt", FileAssetState.LogicalDeleted, 1);
        SeedFile(admin, project, "fixture.txt", FileAssetState.Active, 1);
        SeedFile(actor, project + "-adjacent", "fixture.txt", FileAssetState.Active, 1);
        for (var index = 0; index < 12; index++)
            SeedFile(actor, project, $"unrelated-{index}.txt", FileAssetState.Active, 1, 2, 3, 4, 5, 6);
        var upload = AddReadyObject(db, actor, project);
        await db.SaveChangesAsync();

        var interceptor = new CaptureRegistrationQueries();
        var options = new DbContextOptionsBuilder<MemoryDbContext>(services.GetRequiredService<DbContextOptions<MemoryDbContext>>())
            .AddInterceptors(interceptor).Options;
        await using var registrationDb = new MemoryDbContext(options);
        var files = new ManagedFileService(registrationDb, accessor, services.GetRequiredService<IClock>(),
            services.GetRequiredService<IPlatformFoundationStore>(), services.GetRequiredService<IHighAssuranceApprovalVerifier>());
        var request = Request(upload, project.ToUpperInvariant(), Guid.NewGuid().ToString("N"));

        var detected = await files.CreateAsync(request with { Intent = ManagedFileCreateIntent.Detect }, default);
        detected.Outcome.Should().Be(ManagedFileCreateOutcome.PossibleExistingFile);
        detected.CandidateFileIds.Should().BeEquivalentTo(new[] { target.Id, sameName.Id });
        interceptor.Commands.Should().Contain(command =>
            command.StartsWith("SELECT f.id", StringComparison.OrdinalIgnoreCase) &&
            command.Contains("FROM file_assets AS", StringComparison.OrdinalIgnoreCase) &&
            command.Contains("normalized_file_name", StringComparison.OrdinalIgnoreCase));
        interceptor.Commands.Should().NotContain(command => command.Contains("LEFT JOIN file_versions", StringComparison.OrdinalIgnoreCase));

        interceptor.Commands.Clear();
        var newVersion = await files.CreateAsync(request with { Intent = ManagedFileCreateIntent.CreateNewVersion, ExistingFileId = target.Id }, default);
        newVersion.FileId.Should().Be(target.Id);
        newVersion.VersionNumber.Should().Be(5);
        interceptor.Commands.Should().Contain(command =>
            command.Contains("max(", StringComparison.OrdinalIgnoreCase) &&
            command.Contains("FROM file_versions AS", StringComparison.OrdinalIgnoreCase) &&
            command.Contains("file_asset_id", StringComparison.OrdinalIgnoreCase));
        interceptor.Commands.Should().NotContain(command => command.Contains("LEFT JOIN file_versions", StringComparison.OrdinalIgnoreCase));
        (await db.FileVersions.AsNoTracking().Where(version => version.FileAssetId == target.Id)
            .OrderBy(version => version.VersionNumber).Select(version => version.VersionNumber).ToArrayAsync()).Should().Equal(1, 4, 5);

        FileAsset SeedFile(ContextHubRequestActor owner, string scopeProject, string name, FileAssetState state, params int[] versions)
        {
            var content = AddReadyObject(db, owner, scopeProject);
            var asset = new FileAsset
            {
                TenantId = owner.TenantId,
                OwnerUserId = owner.UserId,
                ProjectId = scopeProject,
                LogicalFileName = name,
                NormalizedFileName = name,
                State = state,
                CreatedByActorId = owner.UserId!.Value.ToString("D"),
                CreatedAt = now,
                UpdatedAt = now,
                DeletedAt = state == FileAssetState.LogicalDeleted ? now : null
            };
            foreach (var version in versions)
            {
                asset.Versions.Add(new FileVersion
                {
                    ManagedObjectId = content.Id,
                    VersionNumber = version,
                    ContentSha256 = content.PlaintextSha256,
                    DeduplicationScopeKey = RandomHash(),
                    Lifecycle = state == FileAssetState.LogicalDeleted ? FileVersionLifecycle.LogicalDeleted : FileVersionLifecycle.IntegrityVerified,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            db.FileAssets.Add(asset);
            return asset;
        }
    }

    [DockerRequiredFact]
    public async Task Registration_rechecks_file_metadata_acl_on_replay_and_append()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var actor = await GetBootstrapActorAsync(db);
        services.GetRequiredService<IRequestActorAccessor>().Current = actor;
        var files = services.GetRequiredService<IManagedFileService>();
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        var project = $"registration-revoked-{Guid.NewGuid():N}";
        var originalObject = AddReadyObject(db, actor, project);
        var appendObject = AddReadyObject(db, actor, project);
        await db.SaveChangesAsync();

        var originalRequest = Request(originalObject, project, Guid.NewGuid().ToString("N"));
        var original = await files.CreateAsync(originalRequest, default);
        var fileId = original.FileId!.Value;
        var before = await files.CreateAsync(originalRequest, default);
        before.FileVersionId.Should().Be(original.FileVersionId);
        before.BinaryReused.Should().BeTrue();

        await foundation.UpsertExplicitGrantAsync(new(Guid.NewGuid(), project, actor.UserId!.Value.ToString("D"),
            "metadata", AuthorizationEffect.Deny, "registration-acl-fixture", 0, "File", fileId.ToString("D")), default);

        Func<Task> replay = () => files.CreateAsync(originalRequest with { ProjectId = project.ToUpperInvariant() }, default);
        await replay.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("File version is not available.");
        var appendRequest = Request(appendObject, project, Guid.NewGuid().ToString("N")) with
        {
            Intent = ManagedFileCreateIntent.CreateNewVersion,
            ExistingFileId = fileId
        };
        Func<Task> append = () => files.CreateAsync(appendRequest, default);
        await append.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("Existing file is not available.");

        (await db.FileVersions.CountAsync(version => version.FileAssetId == fileId)).Should().Be(1);
        (await db.FileAccessEvents.CountAsync(row => row.FileAssetId == fileId && row.Allowed &&
            row.Operation == FileOperation.Metadata && row.ReasonCode.StartsWith("Created:"))).Should().Be(1);
        (await db.ManagedObjects.AsNoTracking().SingleAsync(row => row.Id == appendObject.Id))
            .State.Should().Be(ManagedObjectState.Ready);
    }

    [DockerRequiredFact]
    public async Task Registration_excludes_inherited_metadata_denials_from_all_candidate_outcomes_and_attachment()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var actor = await GetBootstrapActorAsync(db);
        services.GetRequiredService<IRequestActorAccessor>().Current = actor;
        var files = services.GetRequiredService<IManagedFileService>();
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        var project = $"registration-child-{Guid.NewGuid():N}";
        var parent = $"registration-parent-{Guid.NewGuid():N}";
        var originalObject = AddReadyObject(db, actor, project);
        var exactObject = AddReadyObject(db, actor, project, originalObject.PlaintextSha256);
        var sameNameObject = AddReadyObject(db, actor, project);
        var semanticObject = AddReadyObject(db, actor, project, originalObject.PlaintextSha256);
        var confirmedObject = AddReadyObject(db, actor, project, originalObject.PlaintextSha256);
        await db.SaveChangesAsync();

        var original = await files.CreateAsync(Request(originalObject, project, Guid.NewGuid().ToString("N")), default);
        await foundation.UpsertTopologyEdgeAsync(new(parent, project, "repository", true, 0), default);
        await foundation.UpsertPolicyAsync(new(null, parent, "*", "metadata",
            AuthorizationEffect.Deny, "registration-acl-fixture", 0), default);
        var rights = await foundation.EvaluateAsync(project, actor.UserId!.Value.ToString("D"), ["metadata"],
            "File", original.FileId!.Value.ToString("D"), default);
        var decision = rights.Decisions.Should().ContainSingle().Subject;
        decision.Allowed.Should().BeFalse();
        decision.Tier.Should().Be("Inherited");

        await AssertIndependentCreationAsync(exactObject, "fixture.txt", ManagedFileCreateIntent.Detect);
        await AssertIndependentCreationAsync(sameNameObject, "fixture.txt", ManagedFileCreateIntent.Detect);
        await AssertIndependentCreationAsync(semanticObject, "alternative.txt", ManagedFileCreateIntent.Detect);
        await AssertIndependentCreationAsync(confirmedObject, "confirmed.txt", ManagedFileCreateIntent.CreateSeparateLogicalFile,
            semanticPurposeConfirmed: true);
        (await db.FileVersions.CountAsync(version => version.ManagedObjectId == originalObject.Id)).Should().Be(1);
        (await db.ManagedObjects.AsNoTracking().SingleAsync(row => row.Id == originalObject.Id))
            .State.Should().Be(ManagedObjectState.Ready);

        async Task AssertIndependentCreationAsync(ManagedObject upload, string fileName, ManagedFileCreateIntent intent,
            bool semanticPurposeConfirmed = false)
        {
            var result = await files.CreateAsync(Request(upload, project.ToUpperInvariant(), Guid.NewGuid().ToString("N")) with
            {
                FileName = fileName,
                Intent = intent,
                SemanticPurposeConfirmed = semanticPurposeConfirmed
            }, default);
            result.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
            result.FileId!.Value.Should().NotBe(original.FileId!.Value);
            result.FileVersionId!.Value.Should().NotBe(original.FileVersionId!.Value);
            result.CandidateFileIds.Should().BeEmpty();
            result.BinaryReused.Should().BeFalse();
            (await db.FileVersions.AsNoTracking().SingleAsync(row => row.Id == result.FileVersionId))
                .ManagedObjectId.Should().Be(upload.Id);
            (await db.ManagedObjects.AsNoTracking().SingleAsync(row => row.Id == upload.Id))
                .State.Should().Be(ManagedObjectState.Ready);
        }
    }

    [DockerRequiredFact]
    public async Task Registration_keeps_eligible_lower_ranked_content_and_omits_other_owner_candidates_for_admin()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var admin = await GetBootstrapActorAsync(db);
        admin.IsAdmin.Should().BeTrue();
        var accessor = services.GetRequiredService<IRequestActorAccessor>();
        accessor.Current = admin;
        var files = services.GetRequiredService<IManagedFileService>();
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        var now = DateTimeOffset.UtcNow;
        var member = new TenantUser
        {
            TenantId = admin.TenantId!.Value,
            Username = $"registration-member-{Guid.NewGuid():N}",
            DisplayName = "Registration Member",
            Email = $"{Guid.NewGuid():N}@example.test",
            PasswordHash = "synthetic-fixture-only",
            Role = TenantUserRole.Member,
            Status = TenantUserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.TenantUsers.Add(member);
        await db.SaveChangesAsync();
        var project = $"registration-ranked-{Guid.NewGuid():N}";
        var memberActor = admin with { UserId = member.Id, Username = member.Username, Role = member.Role };
        var memberObject = AddReadyObject(db, memberActor, project);
        var hiddenObject = AddReadyObject(db, admin, project);
        var eligibleObject = AddReadyObject(db, admin, project);
        var incoming = AddReadyObject(db, admin, project, hiddenObject.PlaintextSha256);
        var different = AddReadyObject(db, admin, project);
        await db.SaveChangesAsync();

        accessor.Current = memberActor;
        var peer = await files.CreateAsync(Request(memberObject, project, Guid.NewGuid().ToString("N")), default);
        accessor.Current = admin;
        var hidden = await files.CreateAsync(Request(hiddenObject, project, Guid.NewGuid().ToString("N")), default);
        var eligible = await files.CreateAsync(Request(eligibleObject, project, Guid.NewGuid().ToString("N")) with
        {
            FileName = "eligible.txt"
        }, default);

        // Seed two existing physical copies so the matching-name candidate ranks first.
        await db.ManagedObjects.Where(row => row.Id == eligibleObject.Id).ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.PlaintextSha256, hiddenObject.PlaintextSha256));
        await db.FileVersions.Where(row => row.Id == eligible.FileVersionId).ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.ContentSha256, hiddenObject.PlaintextSha256));
        await foundation.UpsertExplicitGrantAsync(new(Guid.NewGuid(), project, admin.UserId!.Value.ToString("D"),
            "metadata", AuthorizationEffect.Deny, "registration-acl-fixture", 0, "File", hidden.FileId!.Value.ToString("D")), default);

        var detected = await files.CreateAsync(Request(different, project, Guid.NewGuid().ToString("N")) with
        {
            Intent = ManagedFileCreateIntent.Detect
        }, default);
        detected.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
        detected.FileId!.Value.Should().NotBe(peer.FileId!.Value);
        detected.CandidateFileIds.Should().BeEmpty();

        var semanticRequest = Request(incoming, project, Guid.NewGuid().ToString("N"));
        var decision = await files.CreateAsync(semanticRequest, default);
        decision.Outcome.Should().Be(ManagedFileCreateOutcome.RequiresSemanticPurposeDecision);
        decision.CandidateFileIds.Should().Equal(eligible.FileId!.Value);

        var confirmed = await files.CreateAsync(semanticRequest with
        {
            Intent = ManagedFileCreateIntent.CreateSeparateLogicalFile,
            SemanticPurposeConfirmed = true
        }, default);
        confirmed.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
        confirmed.BinaryReused.Should().BeTrue();
        (await db.FileVersions.AsNoTracking().SingleAsync(row => row.Id == confirmed.FileVersionId))
            .ManagedObjectId.Should().Be(eligibleObject.Id);
        (await db.FileVersions.CountAsync(row => row.ManagedObjectId == hiddenObject.Id)).Should().Be(1);
        (await db.ManagedObjects.AsNoTracking().SingleAsync(row => row.Id == incoming.Id))
            .State.Should().Be(ManagedObjectState.Orphaned);
    }


    private sealed class CaptureRegistrationQueries : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private static CreateManagedFileRequest Request(ManagedObject managedObject, string projectId, string key)
        => new(managedObject.Id, "fixture.txt", "text/plain", "replay fixture", key, projectId, ManagedFileCreateIntent.CreateNewFile);

    private static ManagedObject AddReadyObject(MemoryDbContext db, ContextHubRequestActor actor, string projectId, string? plaintextSha256 = null)
    {
        var now = DateTimeOffset.UtcNow;
        var managedObject = new ManagedObject
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = projectId,
            State = ManagedObjectState.Ready,
            StorageId = RandomHash(),
            PlaintextLength = 10,
            ChunkSize = 65536,
            ChunkCount = 1,
            KeyId = "replay-fixture-key",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            PlaintextSha256 = plaintextSha256 ?? RandomHash(),
            StagedUntil = now.AddHours(1),
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ManagedObjects.Add(managedObject);
        return managedObject;
    }

    private static string RandomHash() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static async Task<ContextHubRequestActor> GetBootstrapActorAsync(MemoryDbContext db)
    {
        var user = await db.TenantUsers.SingleAsync(row => row.Username == "contract-test-admin");
        return new(user.TenantId, user.Id, user.Username, user.Role, [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [], IsAuthenticated: true);
    }
}
