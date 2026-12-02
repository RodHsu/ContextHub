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

public sealed class SkillCanonicalTagAssignmentEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Registry_lists_only_scoped_definitions_and_bounds_aliases_and_taxonomy()
    {
        var seed = await SeedAsync();
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var now = DateTimeOffset.UtcNow;
        CanonicalTagDefinition Tag(string name, Guid tenantId, Guid ownerId, string projectId) => new()
        {
            TenantId = tenantId,
            OwnerUserId = ownerId,
            ProjectId = projectId,
            CanonicalName = name,
            NormalizedName = CanonicalTagResolver.NormalizeTag(name),
            CreatedAt = now,
            UpdatedAt = now
        };

        var ownerId = seed.OtherOwner.Id;
        var visible = seed.ForeignDefinition;
        var deprecated = Tag("Archived local topic", seed.Tenant, ownerId, seed.Project.ToLowerInvariant());
        deprecated.Status = CanonicalTagStatus.Deprecated;
        var superseded = Tag("Old local topic", seed.Tenant, ownerId, seed.Project);
        superseded.Status = CanonicalTagStatus.Superseded;
        superseded.RedirectToId = visible.Id;
        var hiddenRedirect = Tag("Old hidden redirect", seed.Tenant, ownerId, seed.Project);
        hiddenRedirect.Status = CanonicalTagStatus.Superseded;
        hiddenRedirect.RedirectToId = seed.Target.Id;
        var crossProject = Tag("Other project topic", seed.Tenant, ownerId, seed.Project + "-outside");
        var crossTenant = Tag("Other tenant topic", seed.OtherTenant.Id, seed.OtherTenantOwner.Id, seed.Project);
        db.CanonicalTagDefinitions.AddRange(deprecated, superseded, hiddenRedirect, crossProject, crossTenant);
        await db.SaveChangesAsync();

        CanonicalTagAlias Alias(string name, Guid owner, string project) => new()
        {
            TenantId = seed.Tenant,
            OwnerUserId = owner,
            ProjectId = project,
            DefinitionId = visible.Id,
            Alias = name,
            NormalizedAlias = CanonicalTagResolver.NormalizeTag(name)
        };
        db.CanonicalTagAliases.AddRange(Enumerable.Range(0, 9).Select(index => Alias($"Alternative {index}", ownerId, seed.Project)));
        db.CanonicalTagAliases.Add(Alias("Private other owner alias", seed.Owner, seed.Project));
        db.CanonicalTagAliases.Add(Alias("Private cross project alias", ownerId, crossProject.ProjectId));
        db.CanonicalTagRelations.AddRange(new[] { deprecated.Id, seed.Target.Id, crossProject.Id, crossTenant.Id }.Select(id =>
            new CanonicalTagRelation { SourceDefinitionId = visible.Id, TargetDefinitionId = id, RelationType = "Related" }));
        await db.SaveChangesAsync();

        using var member = await ScopedClientAsync(security, seed.Tenant, ownerId, seed.Project, [SecurityScopes.MemoryRead]);
        var path = $"/api/canonical-tags/{Uri.EscapeDataString(seed.Project.ToUpperInvariant())}/registry";
        using var response = await member.GetAsync(path + "?search=Alternative%208");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var match = (await response.Content.ReadFromJsonAsync<CanonicalTagRegistryPage>())!.Items.Should().ContainSingle().Subject;
        match.DefinitionId.Should().Be(visible.Id);
        match.Aliases.Should().Equal(Enumerable.Range(0, 8).Select(index => $"Alternative {index}"));
        match.HasMoreAliases.Should().BeTrue();
        match.Relations.Should().ContainSingle().Which.Should().Be(new CanonicalTagRegistryRelation(deprecated.Id, deprecated.CanonicalName, "Related"));
        (await member.GetFromJsonAsync<CanonicalTagRegistryPage>(path + "?search=Private"))!.Items.Should().BeEmpty();
        var old = (await member.GetFromJsonAsync<CanonicalTagRegistryPage>(path + "?status=Superseded"))!.Items;
        old.Select(entry => entry.DefinitionId).Should().BeEquivalentTo(new[] { superseded.Id, hiddenRedirect.Id });
        old.Single(entry => entry.DefinitionId == superseded.Id).RedirectToId.Should().Be(visible.Id);
        old.Single(entry => entry.DefinitionId == hiddenRedirect.Id).RedirectToId.Should().BeNull();

        using var denied = await member.GetAsync($"/api/canonical-tags/{crossProject.ProjectId}/registry");
        denied.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var invalid = await member.GetAsync("/api/canonical-tags/default/registry");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var unbounded = await member.GetAsync(path + "?limit=51");
        unbounded.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var missingScope = OwnerClient(seed);
        using var missingScopeResult = await missingScope.GetAsync(path);
        missingScopeResult.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [DockerRequiredFact]
    public async Task Registry_paginates_stably_beyond_two_thousand_definitions()
    {
        var seed = await SeedAsync();
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var now = DateTimeOffset.UtcNow;
        db.CanonicalTagDefinitions.AddRange(Enumerable.Range(0, 2_101).Select(index => new CanonicalTagDefinition
        {
            TenantId = seed.Tenant,
            OwnerUserId = seed.OtherOwner.Id,
            ProjectId = seed.Project,
            CanonicalName = $"Topic {index:D4}",
            NormalizedName = $"topic-{index:D4}",
            CreatedAt = now,
            UpdatedAt = now
        }));
        await db.SaveChangesAsync();
        using var member = await ScopedClientAsync(security, seed.Tenant, seed.OtherOwner.Id, seed.Project, [SecurityScopes.MemoryRead]);
        var path = $"/api/canonical-tags/{seed.Project}/registry?search=Topic&limit=50&offset=";
        var first = (await member.GetFromJsonAsync<CanonicalTagRegistryPage>(path + "2000"))!;
        var next = (await member.GetFromJsonAsync<CanonicalTagRegistryPage>(path + "2050"))!;
        var last = (await member.GetFromJsonAsync<CanonicalTagRegistryPage>(path + "2100"))!;
        first.Items.Select(item => item.Name).Should().Equal(Enumerable.Range(2000, 50).Select(index => $"Topic {index:D4}"));
        next.Items.Select(item => item.Name).Should().Equal(Enumerable.Range(2050, 50).Select(index => $"Topic {index:D4}"));
        last.Items.Should().ContainSingle().Which.Name.Should().Be("Topic 2100");
        first.HasMore.Should().BeTrue();
        next.HasMore.Should().BeTrue();
        last.HasMore.Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Exact_concurrent_request_replays_original_assignment_and_one_immutable_audit_across_restart()
    {
        var seed = await SeedAsync();
        var request = Command(seed);
        using var first = OwnerClient(seed);
        using var second = OwnerClient(seed);
        var receipts = await Task.WhenAll(AssignAsync(first, request),
            AssignAsync(second, request with { ProjectId = request.ProjectId.ToUpperInvariant() }));
        var original = receipts.Single(receipt => !receipt.Replayed);
        receipts.Single(receipt => receipt.Replayed).Should().Be(original with { Replayed = true });
        original.ProjectId.Should().Be(seed.Project);
        original.PreviousDefinitionRevision.Should().Be(seed.Definition.Revision);
        original.DefinitionRevision.Should().Be(seed.Definition.Revision + 1);

        using (var scope = environment.GetFactory().Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            await AssertAssignmentAsync(db, seed, original);
            Func<Task> mutate = () => db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE skill_canonical_tag_assignment_audits SET assigned_at = assigned_at WHERE id = {original.ReceiptId}");
            await mutate.Should().ThrowAsync<PostgresException>();
        }
        await environment.RestartApplicationAsync();
        using var restarted = OwnerClient(seed);
        (await AssignAsync(restarted, request)).Should().Be(original with { Replayed = true });
        await AssertConflictAsync(restarted, request with { DefinitionId = seed.Target.Id },
            SkillCanonicalTagAssignmentConflicts.RequestIdentityMismatch);
        await AssertConflictAsync(restarted, request with { ExpectedDefinitionRevision = original.DefinitionRevision },
            SkillCanonicalTagAssignmentConflicts.RequestIdentityMismatch);
        await AssertConflictAsync(restarted, request with
        {
            ExpectedDefinitionRevision = original.DefinitionRevision,
            RequestId = Guid.NewGuid().ToString("N")
        }, SkillCanonicalTagAssignmentConflicts.AlreadyAssigned);

        var readPath = PathFor(request.SkillId) + "?projectId=" + Uri.EscapeDataString(seed.Project);
        var read = await restarted.GetFromJsonAsync<SkillCanonicalTagBindingsResult>(readPath);
        read.Should().NotBeNull();
        read!.Items.Should().ContainSingle().Which.Should().Be(new SkillCanonicalTagBindingResult(
            original.BindingId, original.DefinitionId, seed.Definition.CanonicalName, original.DefinitionRevision, "Manual", 1m));
        using var finalScope = environment.GetFactory().Services.CreateScope();
        await AssertAssignmentAsync(finalScope.ServiceProvider.GetRequiredService<MemoryDbContext>(), seed, original);
    }

    [DockerRequiredFact]
    public async Task Manual_binding_removal_and_restore_keep_exact_receipts_and_original_assignment()
    {
        var seed = await SeedAsync();
        using var owner = OwnerClient(seed);
        using var concurrent = OwnerClient(seed);
        var assignment = Command(seed);
        var assigned = await AssignAsync(owner, assignment);
        var path = PathFor(seed.Skill.Id);
        var projectQuery = "?projectId=" + Uri.EscapeDataString(seed.Project);
        var remove = new SkillCanonicalTagBindingRequest(seed.Skill.Id, seed.Project, assigned.DefinitionId, assigned.BindingId,
            assigned.DefinitionRevision, Guid.NewGuid().ToString("N"), SkillCanonicalTagBindingOperation.Remove);
        var removals = await Task.WhenAll(
            ApplyBindingOperationAsync(owner, remove),
            ApplyBindingOperationAsync(concurrent, remove with { ProjectId = seed.Project.ToUpperInvariant() }));
        var removed = removals.Single(result => !result.Replayed);
        removals.Single(result => result.Replayed).Should().Be(removed with { Replayed = true });
        removed.BindingId.Should().Be(assigned.BindingId);
        removed.DefinitionRevision.Should().Be(assigned.DefinitionRevision + 1);
        (await AssignAsync(owner, assignment)).Should().Be(assigned with { Replayed = true });
        (await owner.GetFromJsonAsync<SkillCanonicalTagBindingsResult>(path + projectQuery))!.Items.Should().BeEmpty();

        await environment.RestartApplicationAsync();
        using var restarted = OwnerClient(seed);
        using var historicalResponse = await restarted.GetAsync(path + "/restorable" + projectQuery);
        historicalResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        historicalResponse.Headers.CacheControl!.NoStore.Should().BeTrue();
        var historical = (await historicalResponse.Content.ReadFromJsonAsync<RestorableSkillCanonicalTags>())!;
        var restorable = historical.Items.Should().ContainSingle().Subject;
        restorable.Should().Be(new RestorableSkillCanonicalTag(assigned.DefinitionId, assigned.BindingId,
            seed.Definition.CanonicalName, removed.DefinitionRevision, removed.ReceiptId, removed.ChangedAt));

        var restore = remove with
        {
            Operation = SkillCanonicalTagBindingOperation.Restore,
            ExpectedDefinitionRevision = restorable.DefinitionRevision,
            ExpectedRemovalReceiptId = restorable.RemovalReceiptId,
            RequestId = Guid.NewGuid().ToString("N")
        };
        await AssertBindingConflictAsync(restarted, restore with { RequestId = remove.RequestId },
            SkillCanonicalTagAssignmentConflicts.RequestIdentityMismatch);
        await AssertBindingConflictAsync(restarted, restore with { ExpectedDefinitionRevision = assigned.DefinitionRevision },
            SkillCanonicalTagAssignmentConflicts.StaleDefinitionRevision);
        await AssertBindingConflictAsync(restarted, restore with { ExpectedRemovalReceiptId = Guid.NewGuid() }, "RemovalReceiptMismatch");
        var restored = await ApplyBindingOperationAsync(restarted, restore);
        restored.DefinitionRevision.Should().Be(removed.DefinitionRevision + 1);
        restored.RestoresRemovalReceiptId.Should().Be(removed.ReceiptId);
        (await ApplyBindingOperationAsync(restarted, restore)).Should().Be(restored with { Replayed = true });
        (await ApplyBindingOperationAsync(restarted, remove)).Should().Be(removed with { Replayed = true });
        (await AssignAsync(restarted, assignment)).Should().Be(assigned with { Replayed = true });
        (await restarted.GetFromJsonAsync<RestorableSkillCanonicalTags>(path + "/restorable" + projectQuery))!.Items.Should().BeEmpty();
        (await restarted.GetFromJsonAsync<SkillCanonicalTagBindingsResult>(path + projectQuery))!.Items
            .Should().ContainSingle().Which.Should().Be(new SkillCanonicalTagBindingResult(
                assigned.BindingId, assigned.DefinitionId, seed.Definition.CanonicalName, restored.DefinitionRevision, "Manual", 1m));

        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var binding = await db.CanonicalTagBindings.AsNoTracking().SingleAsync(row => row.Id == assigned.BindingId);
        binding.Status.Should().Be("Active");
        binding.EvidenceRef.Should().Be($"skill-tag-assignment:{assigned.ReceiptId:D}");
        (await db.SkillCanonicalTagAssignmentAudits.CountAsync(row => row.BindingId == binding.Id)).Should().Be(1);
        (await db.SkillCanonicalTagBindingReceipts.CountAsync(row => row.BindingId == binding.Id)).Should().Be(2);
        Func<Task> mutate = () => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE skill_canonical_tag_binding_receipts SET changed_at = changed_at WHERE id = {removed.ReceiptId}");
        await mutate.Should().ThrowAsync<PostgresException>();
    }

    [DockerRequiredFact]
    public async Task Binding_restore_never_exposes_or_resurrects_unowned_or_unattested_history()
    {
        var seed = await SeedAsync();
        using var owner = OwnerClient(seed);
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var historical = NewBinding(seed, seed.Definition.Id, "Removed");
        var superseded = NewBinding(seed, seed.Target.Id, "Superseded");
        db.CanonicalTagBindings.AddRange(historical, superseded);
        await db.SaveChangesAsync();

        var request = new SkillCanonicalTagBindingRequest(seed.Skill.Id, seed.Project, seed.Definition.Id, historical.Id,
            seed.Definition.Revision, Guid.NewGuid().ToString("N"), SkillCanonicalTagBindingOperation.Restore, Guid.NewGuid());
        var path = PathFor(seed.Skill.Id);
        var operation = path + "/binding-operations";
        var restorable = path + "/restorable?projectId=" + Uri.EscapeDataString(seed.Project);
        (await owner.GetFromJsonAsync<RestorableSkillCanonicalTags>(restorable))!.Items.Should().BeEmpty();
        await AssertBindingConflictAsync(owner, request, "RemovalReceiptMismatch");
        await AssertBindingConflictAsync(owner, request with { BindingId = superseded.Id, DefinitionId = seed.Target.Id }, "BindingStateConflict");

        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        using var foreign = await ScopedClientAsync(security, seed.Tenant, seed.OtherOwner.Id, seed.Project, [SecurityScopes.SkillsManage]);
        using var hiddenOperation = await foreign.PostAsJsonAsync(operation, request);
        using var hiddenHistory = await foreign.GetAsync(restorable);
        hiddenOperation.StatusCode.Should().Be(HttpStatusCode.NotFound);
        hiddenHistory.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await hiddenOperation.Content.ReadAsStringAsync()).Should().BeEmpty();
        (await hiddenHistory.Content.ReadAsStringAsync()).Should().BeEmpty();
        using var missingAction = await owner.PostAsJsonAsync(operation, request with { Operation = default, ExpectedRemovalReceiptId = null });
        missingAction.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await db.SkillCanonicalTagBindingReceipts.CountAsync(row => row.SkillId == seed.Skill.Id)).Should().Be(0);
    }

    [DockerRequiredFact]
    public async Task Rejected_authorization_and_malformed_intent_cannot_create_binding_or_audit()
    {
        var seed = await SeedAsync();
        var request = Command(seed);
        var factory = environment.GetFactory();
        using var caller = OwnerClient(seed);
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;
        await AssertStatusAsync(anonymous, request, HttpStatusCode.Unauthorized);

        using var scope = factory.Services.CreateScope();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        using var readOnly = await ScopedClientAsync(security, seed.Tenant, seed.Owner, seed.Project, [SecurityScopes.SkillsRead]);
        await AssertStatusAsync(readOnly, request, HttpStatusCode.Forbidden);
        using var wrongProject = await ScopedClientAsync(security, seed.Tenant, seed.Owner, seed.Project + "-other", [SecurityScopes.SkillsManage]);
        await AssertStatusAsync(wrongProject, request, HttpStatusCode.NotFound);
        using var wrongOwner = await ScopedClientAsync(security, seed.Tenant, seed.OtherOwner.Id, seed.Project, [SecurityScopes.SkillsManage]);
        await AssertStatusAsync(wrongOwner, request, HttpStatusCode.NotFound);
        using var wrongTenant = await ScopedClientAsync(security, seed.OtherTenant.Id, seed.OtherTenantOwner.Id, seed.Project, [SecurityScopes.SkillsManage]);
        await AssertStatusAsync(wrongTenant, request, HttpStatusCode.NotFound);
        await AssertStatusAsync(caller, request with { DefinitionId = seed.ForeignDefinition.Id }, HttpStatusCode.NotFound);
        await AssertStatusAsync(caller, request with { SkillId = seed.Archived.Id }, HttpStatusCode.NotFound);
        await AssertStatusAsync(caller, request with { ProjectId = seed.Project + "-other" }, HttpStatusCode.NotFound);
        foreach (var malformed in new[]
                 {
                     request with { ProjectId = " " },
                     request with { ProjectId = "*" },
                     request with { ProjectId = "Default" },
                     request with { ExpectedDefinitionRevision = 0 },
                     request with { DefinitionId = Guid.Empty },
                     request with { RequestId = "with whitespace" }
                 })
            await AssertStatusAsync(caller, malformed, HttpStatusCode.BadRequest);

        using var wrongRoute = await caller.PostAsJsonAsync(PathFor(Guid.NewGuid()), request);
        wrongRoute.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertConflictAsync(caller, request with { ExpectedDefinitionRevision = request.ExpectedDefinitionRevision + 1 },
            SkillCanonicalTagAssignmentConflicts.StaleDefinitionRevision, seed.Definition.Revision);
        await AssertNoAssignmentAsync(scope.ServiceProvider.GetRequiredService<MemoryDbContext>(), seed);
    }

    [DockerRequiredFact]
    public async Task Historical_binding_is_preserved_and_inactive_definition_is_never_assigned()
    {
        var seed = await SeedAsync();
        var request = Command(seed);
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var removed = NewBinding(seed, seed.Definition.Id, "Removed");
        var superseded = NewBinding(seed, seed.Target.Id, "Superseded");
        db.CanonicalTagBindings.AddRange(removed, superseded);
        await db.SaveChangesAsync();
        using var client = OwnerClient(seed);
        await AssertConflictAsync(client, request, SkillCanonicalTagAssignmentConflicts.HistoricalBinding);
        await AssertConflictAsync(client, request with { DefinitionId = seed.Target.Id }, SkillCanonicalTagAssignmentConflicts.HistoricalBinding);
        await AssertConflictAsync(client, request with { DefinitionId = seed.Deprecated.Id }, SkillCanonicalTagAssignmentConflicts.InactiveDefinition);

        var rows = await db.CanonicalTagBindings.AsNoTracking().Where(row => row.ResourceId == request.SkillId.ToString("D"))
            .Select(row => new { row.Id, row.Status }).ToArrayAsync();
        rows.Should().BeEquivalentTo(new[] { new { removed.Id, removed.Status }, new { superseded.Id, superseded.Status } });
        (await db.SkillCanonicalTagAssignmentAudits.CountAsync(row => row.SkillId == seed.Skill.Id)).Should().Be(0);
        (await db.CanonicalTagDefinitions.AsNoTracking().SingleAsync(row => row.Id == seed.Definition.Id)).Revision.Should().Be(seed.Definition.Revision);
    }

    [DockerRequiredTheory]
    [InlineData("Removed")]
    [InlineData("Superseded")]
    public async Task A_durable_assignment_replays_its_original_receipt_across_restart_after_binding_becomes_historical(string status)
    {
        var seed = await SeedAsync();
        var request = Command(seed);
        SkillCanonicalTagAssignmentReceipt original;
        using (var caller = OwnerClient(seed))
            original = await AssignAsync(caller, request);
        original.Replayed.Should().BeFalse();

        if (status == "Superseded")
        {
            await RunGovernanceAsync(seed, service => service.ApplyMergeAsync(
                seed.Project, seed.Definition.Id, seed.Target.Id, original.DefinitionRevision, default));
        }
        else
        {
            // Seed the historical state in this fixture. Assignment intentionally has no manual-removal operation.
            using var setup = environment.GetFactory().Services.CreateScope();
            var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var binding = await db.CanonicalTagBindings.SingleAsync(row => row.Id == original.BindingId);
            binding.Status = status;
            await db.SaveChangesAsync();
        }

        var before = await HistoryAsync();
        before.Status.Should().Be(status);
        await environment.RestartApplicationAsync();
        using var restarted = OwnerClient(seed);
        var exact = request with { ProjectId = seed.Project.ToUpperInvariant() };
        (await AssignAsync(restarted, exact)).Should().Be(original with { Replayed = true });
        await AssertConflictAsync(restarted, exact with { ExpectedDefinitionRevision = before.Revision },
            SkillCanonicalTagAssignmentConflicts.RequestIdentityMismatch);
        await AssertConflictAsync(restarted, exact with
        {
            ExpectedDefinitionRevision = before.Revision,
            RequestId = Guid.NewGuid().ToString("N")
        }, status == "Removed" ? SkillCanonicalTagAssignmentConflicts.HistoricalBinding : SkillCanonicalTagAssignmentConflicts.InactiveDefinition);
        using (var scope = environment.GetFactory().Services.CreateScope())
        {
            var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
            using var otherOwner = await ScopedClientAsync(security, seed.Tenant, seed.OtherOwner.Id, seed.Project, [SecurityScopes.SkillsManage]);
            await AssertStatusAsync(otherOwner, exact, HttpStatusCode.NotFound);
        }
        (await HistoryAsync()).Should().Be(before);

        async Task<(string Status, string Evidence, long Revision, int BindingCount, Guid ReceiptId)> HistoryAsync()
        {
            using var scope = environment.GetFactory().Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var binding = await db.CanonicalTagBindings.AsNoTracking().SingleAsync(row => row.Id == original.BindingId);
            var revision = await db.CanonicalTagDefinitions.Where(row => row.Id == request.DefinitionId).Select(row => row.Revision).SingleAsync();
            var scopeBindings = await db.CanonicalTagBindings.CountAsync(row => row.ResourceType == "Skill" && row.ResourceId == seed.Skill.Id.ToString("D"));
            var receiptId = await db.SkillCanonicalTagAssignmentAudits.Where(row => row.SkillId == seed.Skill.Id).Select(row => row.Id).SingleAsync();
            return (binding.Status, binding.EvidenceRef, revision, scopeBindings, receiptId);
        }
    }

    [DockerRequiredFact]
    public async Task Receipt_write_failure_rolls_back_entire_assignment_and_exact_retry_can_succeed()
    {
        var seed = await SeedAsync();
        var request = Command(seed) with { RequestId = "synthetic-guarded-tag-assignment-rollback" };
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        using var client = OwnerClient(seed);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE skill_canonical_tag_assignment_audits ADD CONSTRAINT ck_synthetic_tag_assignment_rollback
            CHECK (request_id <> 'synthetic-guarded-tag-assignment-rollback') NOT VALID
            """);
        try
        {
            using var response = await client.PostAsJsonAsync(PathFor(request.SkillId), request);
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("RequestOutcomeUnknown");
            await AssertNoAssignmentAsync(db, seed);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE skill_canonical_tag_assignment_audits DROP CONSTRAINT ck_synthetic_tag_assignment_rollback");
        }
        var receipt = await AssignAsync(client, request);
        receipt.Replayed.Should().BeFalse();
        await AssertAssignmentAsync(db, seed, receipt);
    }

    [DockerRequiredFact]
    public async Task Assignment_merge_and_tag_lifecycle_wait_for_the_same_project_fence()
    {
        var seed = await SeedAsync();
        var request = Command(seed);
        using var client = OwnerClient(seed);
        using var blockerScope = environment.GetFactory().Services.CreateScope();
        var db = blockerScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var lockKey = $"canonical-tag-mutation:{seed.Tenant:N}:{ProjectContext.IdentityKey(seed.Project)}";
        using var waitDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<HttpResponseMessage> assignment;
        Task<Exception?> merge;
        Task<Exception?> lifecycle;
        await using (var transaction = await db.Database.BeginTransactionAsync(waitDeadline.Token))
        {
            await db.AcquireTransactionLockAsync(lockKey, waitDeadline.Token);
            assignment = client.PostAsJsonAsync(PathFor(request.SkillId), request, waitDeadline.Token);
            await WaitForWaitersAsync(1, waitDeadline.Token);
            merge = Record.ExceptionAsync(() => RunGovernanceAsync(seed, service => service.ApplyMergeAsync(
                seed.Project.ToLowerInvariant(), seed.Definition.Id, seed.Target.Id, seed.Definition.Revision, waitDeadline.Token)));
            await WaitForWaitersAsync(2, waitDeadline.Token);
            lifecycle = Record.ExceptionAsync(() => RunGovernanceAsync(seed, service => service.ApplyLifecycleAsync(
                seed.Project.ToUpperInvariant(), new(seed.Definition.Id, CanonicalTagGovernanceProposalKind.Deprecate,
                    string.Empty, seed.Definition.Revision), waitDeadline.Token)));
            await WaitForWaitersAsync(3, waitDeadline.Token);
            await transaction.CommitAsync(waitDeadline.Token);
        }
        using var outcome = await assignment;
        var mergeError = await merge;
        var lifecycleError = await lifecycle;
        (new[] { outcome.IsSuccessStatusCode, mergeError is null, lifecycleError is null }.Count(success => success)).Should().Be(1);
        if (outcome.IsSuccessStatusCode)
        {
            mergeError.Should().BeOfType<DbUpdateConcurrencyException>();
            lifecycleError.Should().BeOfType<DbUpdateConcurrencyException>();
            var original = (await outcome.Content.ReadFromJsonAsync<SkillCanonicalTagAssignmentReceipt>())!;
            await RunGovernanceAsync(seed, service => service.ApplyMergeAsync(seed.Project, seed.Definition.Id,
                seed.Target.Id, original.DefinitionRevision, waitDeadline.Token));
            (await AssignAsync(client, request)).Should().Be(original with { Replayed = true });
            var source = await db.CanonicalTagBindings.AsNoTracking().SingleAsync(row => row.Id == original.BindingId);
            source.Status.Should().Be("Superseded");
            (await db.CanonicalTagBindings.CountAsync(row => row.DefinitionId == seed.Target.Id && row.Status == "Active")).Should().Be(1);
        }
        else
        {
            outcome.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await outcome.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()
                .Should().Be(SkillCanonicalTagAssignmentConflicts.StaleDefinitionRevision);
            (mergeError ?? lifecycleError).Should().BeOfType<DbUpdateConcurrencyException>();
            (await db.SkillCanonicalTagAssignmentAudits.CountAsync(row => row.SkillId == seed.Skill.Id)).Should().Be(0);
            (await db.CanonicalTagBindings.CountAsync(row => row.DefinitionId == seed.Definition.Id)).Should().Be(0);
        }
    }

    [DockerRequiredFact]
    public async Task Candidate_lookup_returns_owned_active_revision_and_excludes_existing_bindings()
    {
        var seed = await SeedAsync();
        using var caller = OwnerClient(seed);
        using var first = await caller.GetAsync(CandidatePath(seed.Skill.Id, seed.Project.ToUpperInvariant(), "&limit=1"));
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        first.Headers.CacheControl!.NoStore.Should().BeTrue();
        var page = (await first.Content.ReadFromJsonAsync<SkillCanonicalTagCandidatesResult>())!;
        page.SkillId.Should().Be(seed.Skill.Id);
        ProjectContext.Matches(page.ProjectId, seed.Project).Should().BeTrue();
        page.Offset.Should().Be(0);
        page.HasMore.Should().BeTrue();
        page.Items.Should().ContainSingle().Which.Should().Be(
            new SkillCanonicalTagCandidate(seed.Definition.Id, seed.Definition.CanonicalName, seed.Definition.Revision));

        var next = (await caller.GetFromJsonAsync<SkillCanonicalTagCandidatesResult>(
            CandidatePath(seed.Skill.Id, seed.Project, "&offset=1&limit=1")))!;
        next.Offset.Should().Be(1);
        next.HasMore.Should().BeFalse();
        next.Items.Should().ContainSingle().Which.Should().Be(
            new SkillCanonicalTagCandidate(seed.Target.Id, seed.Target.CanonicalName, seed.Target.Revision));
        var searched = (await caller.GetFromJsonAsync<SkillCanonicalTagCandidatesResult>(
            CandidatePath(seed.Skill.Id, seed.Project, "&search=%20TaR%20")))!;
        searched.Items.Should().Equal(next.Items);

        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        db.CanonicalTagBindings.AddRange(NewBinding(seed, seed.Definition.Id, "Removed"), NewBinding(seed, seed.Target.Id, "Active"));
        await db.SaveChangesAsync();
        var excluded = (await caller.GetFromJsonAsync<SkillCanonicalTagCandidatesResult>(
            CandidatePath(seed.Skill.Id, seed.Project)))!;
        excluded.Items.Should().BeEmpty();
        (await db.SkillCanonicalTagAssignmentAudits.CountAsync(row => row.SkillId == seed.Skill.Id)).Should().Be(0);
    }

    [DockerRequiredFact]
    public async Task Candidate_lookup_requires_skill_management_and_explicit_writable_owner_scope()
    {
        var seed = await SeedAsync();
        var factory = environment.GetFactory();
        var path = CandidatePath(seed.Skill.Id, seed.Project);
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;
        using var scope = factory.Services.CreateScope();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        using var readOnly = await ScopedClientAsync(security, seed.Tenant, seed.Owner, seed.Project, [SecurityScopes.SkillsRead]);
        using var wrongProject = await ScopedClientAsync(security, seed.Tenant, seed.Owner, seed.Project + "-other", [SecurityScopes.SkillsManage]);
        using var wrongOwner = await ScopedClientAsync(security, seed.Tenant, seed.OtherOwner.Id, seed.Project, [SecurityScopes.SkillsManage]);
        using var wrongTenant = await ScopedClientAsync(security, seed.OtherTenant.Id, seed.OtherTenantOwner.Id, seed.Project, [SecurityScopes.SkillsManage]);
        using var owner = OwnerClient(seed);

        await AssertCandidateStatusAsync(anonymous, path, HttpStatusCode.Unauthorized);
        await AssertCandidateStatusAsync(readOnly, path, HttpStatusCode.Forbidden);
        await AssertCandidateStatusAsync(wrongProject, path, HttpStatusCode.NotFound);
        await AssertCandidateStatusAsync(wrongOwner, path, HttpStatusCode.NotFound);
        await AssertCandidateStatusAsync(wrongTenant, path, HttpStatusCode.NotFound);
        await AssertCandidateStatusAsync(owner, CandidatePath(seed.Archived.Id, seed.Project), HttpStatusCode.NotFound);
        await AssertCandidateStatusAsync(owner, CandidatePath(seed.Skill.Id, "Default"), HttpStatusCode.BadRequest);
        await AssertCandidateStatusAsync(owner, CandidatePath(seed.Skill.Id, seed.Project, "&limit=51"), HttpStatusCode.BadRequest);
        await AssertCandidateStatusAsync(owner, CandidatePath(seed.Skill.Id, seed.Project, "&offset=-1"), HttpStatusCode.BadRequest);
    }

    private static async Task AssertCandidateStatusAsync(HttpClient client, string path, HttpStatusCode expected)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(expected);
    }

    private async Task<Seed> SeedAsync()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var suffix = Guid.NewGuid().ToString("N");
        var project = $"Skills-Canonical-{suffix}";
        var now = DateTimeOffset.UtcNow;
        var anotherTenant = new Tenant { Slug = $"tag-{suffix}", DisplayName = "Synthetic tenant", Status = TenantStatus.Active };
        db.Tenants.Add(anotherTenant);
        await db.SaveChangesAsync();
        var otherTenantOwner = NewUser(anotherTenant.Id, "outside");
        var otherOwner = NewUser(owner.TenantId, "another");
        db.TenantUsers.AddRange(otherOwner, otherTenantOwner);
        await db.SaveChangesAsync();
        var skill = NewSkill("active");
        var archived = NewSkill("archived");
        archived.ArchivedAt = now;
        db.Skills.AddRange(skill, archived);
        var definition = NewTag("Source", owner.Id, project);
        var target = NewTag("Target", owner.Id, project);
        var foreignDefinition = NewTag("Foreign", otherOwner.Id, project);
        var deprecated = NewTag("Deprecated", owner.Id, project);
        deprecated.Status = CanonicalTagStatus.Deprecated;
        db.CanonicalTagDefinitions.AddRange(definition, target, foreignDefinition, deprecated);
        await db.SaveChangesAsync();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var token = await security.CreateTokenAsync(new(owner.TenantId, owner.Id, "Synthetic scoped Skill manager",
            Scopes: [SecurityScopes.SkillsRead, SecurityScopes.SkillsManage], AllowedProjectIds: [project]), default);
        return new(owner.TenantId, owner.Id, project, skill, archived, definition, target, foreignDefinition, deprecated,
            anotherTenant, otherTenantOwner, otherOwner, token.PlainToken);

        TenantUser NewUser(Guid tenantId, string label) => new()
        {
            TenantId = tenantId,
            Username = $"{label}-{suffix}",
            DisplayName = "Synthetic user",
            Role = TenantUserRole.Member,
            Status = TenantUserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };

        Skill NewSkill(string label) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            Name = label,
            StableKey = $"{label}-{suffix}",
            CreatedAt = now,
            UpdatedAt = now
        };

        CanonicalTagDefinition NewTag(string label, Guid userId, string tagProject) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = userId,
            ProjectId = tagProject,
            CanonicalName = label,
            NormalizedName = label.ToLowerInvariant(),
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private HttpClient OwnerClient(Seed seed)
    {
        var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.OwnerToken);
        return client;
    }

    private async Task<HttpClient> ScopedClientAsync(ITenantSecurityService security, Guid tenant, Guid owner, string project,
        IReadOnlyList<string> scopes)
    {
        var token = await security.CreateTokenAsync(new(tenant, owner, "Synthetic tag assignment test", Scopes: scopes,
            AllowedProjectIds: [project]), default);
        var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        return client;
    }

    private async Task WaitForWaitersAsync(int count, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(environment.PostgresConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var query = new NpgsqlCommand("""
            SELECT count(*) FROM pg_locks
            WHERE locktype = 'advisory' AND NOT granted
                AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
            """, connection);
        while ((long)(await query.ExecuteScalarAsync(cancellationToken))! < count)
            await Task.Delay(20, cancellationToken);
    }

    private async Task RunGovernanceAsync(Seed seed, Func<ICanonicalTagGovernanceService, Task> action)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current =
            new(seed.Tenant, seed.Owner, "contract-test-admin", TenantUserRole.Owner, [SecurityScopes.SecurityManage], [seed.Project], true);
        await action(scope.ServiceProvider.GetRequiredService<ICanonicalTagGovernanceService>());
    }

    private static async Task AssertAssignmentAsync(MemoryDbContext db, Seed seed, SkillCanonicalTagAssignmentReceipt receipt)
    {
        var rows = await db.SkillCanonicalTagAssignmentAudits.AsNoTracking().Where(row => row.SkillId == seed.Skill.Id).ToArrayAsync();
        var audit = rows.Should().ContainSingle().Subject;
        audit.Id.Should().Be(receipt.ReceiptId);
        audit.ActorUserId.Should().Be(seed.Owner);
        audit.TenantId.Should().Be(seed.Tenant);
        audit.RequestId.Should().Be(receipt.RequestId);
        audit.DefinitionRevision.Should().Be(receipt.DefinitionRevision);
        var binding = await db.CanonicalTagBindings.AsNoTracking().SingleAsync(row => row.DefinitionId == seed.Definition.Id);
        binding.Id.Should().Be(receipt.BindingId);
        binding.EvidenceRef.Should().Be($"skill-tag-assignment:{audit.Id:D}");
        binding.ResourceId.Should().Be(seed.Skill.Id.ToString("D"));
        binding.Status.Should().Be("Active");
        (await db.CanonicalTagDefinitions.AsNoTracking().SingleAsync(row => row.Id == seed.Definition.Id)).Revision.Should().Be(receipt.DefinitionRevision);
        (await db.Skills.AsNoTracking().SingleAsync(row => row.Id == seed.Skill.Id)).MetadataVersion.Should().Be(seed.Skill.MetadataVersion);
    }

    private static async Task AssertNoAssignmentAsync(MemoryDbContext db, Seed seed)
    {
        (await db.SkillCanonicalTagAssignmentAudits.CountAsync(row => row.SkillId == seed.Skill.Id)).Should().Be(0);
        (await db.CanonicalTagBindings.CountAsync(row => row.ResourceId == seed.Skill.Id.ToString("D"))).Should().Be(0);
        (await db.CanonicalTagDefinitions.AsNoTracking().SingleAsync(row => row.Id == seed.Definition.Id)).Revision.Should().Be(seed.Definition.Revision);
    }

    private static async Task<SkillCanonicalTagAssignmentReceipt> AssignAsync(HttpClient client, SkillCanonicalTagAssignmentRequest request)
    {
        using var response = await client.PostAsJsonAsync(PathFor(request.SkillId), request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return (await response.Content.ReadFromJsonAsync<SkillCanonicalTagAssignmentReceipt>())!;
    }

    private static async Task<SkillCanonicalTagBindingOperationResult> ApplyBindingOperationAsync(HttpClient client, SkillCanonicalTagBindingRequest request)
    {
        using var response = await client.PostAsJsonAsync(PathFor(request.SkillId) + "/binding-operations", request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return (await response.Content.ReadFromJsonAsync<SkillCanonicalTagBindingOperationResult>())!;
    }

    private static async Task AssertBindingConflictAsync(HttpClient client, SkillCanonicalTagBindingRequest request, string code)
    {
        using var response = await client.PostAsJsonAsync(PathFor(request.SkillId) + "/binding-operations", request);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be(code);
    }

    private static async Task AssertConflictAsync(HttpClient client, SkillCanonicalTagAssignmentRequest request, string code,
        long? visibleRevision = null)
    {
        using var response = await client.PostAsJsonAsync(PathFor(request.SkillId), request);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be(code);
        var revision = body.GetProperty("definitionRevision");
        if (visibleRevision.HasValue) revision.GetInt64().Should().Be(visibleRevision.Value);
        else revision.ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static async Task AssertStatusAsync(HttpClient client, SkillCanonicalTagAssignmentRequest request, HttpStatusCode status)
    {
        using var response = await client.PostAsJsonAsync(PathFor(request.SkillId), request);
        response.StatusCode.Should().Be(status);
        if (status == HttpStatusCode.NotFound) (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
    }

    private static CanonicalTagBinding NewBinding(Seed seed, Guid definitionId, string status) => new()
    {
        TenantId = seed.Tenant,
        OwnerUserId = seed.Owner,
        ProjectId = seed.Project,
        DefinitionId = definitionId,
        ResourceType = "Skill",
        ResourceId = seed.Skill.Id.ToString("D"),
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static SkillCanonicalTagAssignmentRequest Command(Seed seed) =>
        new(seed.Skill.Id, seed.Project, seed.Definition.Id, seed.Definition.Revision, Guid.NewGuid().ToString("N"));

    private static string PathFor(Guid skillId) => $"/api/skills/{skillId:D}/canonical-tags";

    private static string CandidatePath(Guid skillId, string projectId, string query = "")
        => $"{PathFor(skillId)}/candidates?projectId={Uri.EscapeDataString(projectId)}{query}";

    private sealed record Seed(Guid Tenant, Guid Owner, string Project, Skill Skill, Skill Archived, CanonicalTagDefinition Definition,
        CanonicalTagDefinition Target, CanonicalTagDefinition ForeignDefinition, CanonicalTagDefinition Deprecated,
        Tenant OtherTenant, TenantUser OtherTenantOwner, TenantUser OtherOwner, string OwnerToken);
}
