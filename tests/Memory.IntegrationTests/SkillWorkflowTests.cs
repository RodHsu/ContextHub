using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Memory.IntegrationTests;

public sealed class SkillWorkflowTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Executable_publish_should_persist_hash_bound_sandbox_receipt_without_waiver()
    {
        using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ISkillSandboxSelfTestRunner>();
            services.AddSingleton<ISkillSandboxSelfTestRunner, PassingSandboxRunner>();
        }));
        using var scope = factory.Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var stableKey = $"sandbox-{Guid.NewGuid():N}"[..28];
        var bundle = new PortableSkillBundle([
            new("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes("---\nname: Sandbox publish\ndescription: Sandbox publish fixture\n---\n"))),
            new("scripts/check.sh", Convert.ToBase64String(Encoding.UTF8.GetBytes("exit 0")), true),
            new(".contexthub/self-test.json", Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"sandbox\":{\"entrypoint\":\"scripts/check.sh\",\"timeoutSeconds\":5}}")))
        ]);
        var imported = await service.ImportAsync(new(new(
            stableKey, "Sandbox publish", "Sandbox publish fixture", "Use for sandbox publish tests", "1.0.0", bundle,
            SkillSourceKind.Repository, $"https://example.test/{stableKey}", "commit-1", "MIT",
            RiskLevel: SkillRiskLevel.High, TrustLevel: SkillTrustLevel.SourceVerified), $"import-{Guid.NewGuid():N}"), CancellationToken.None);

        var published = await service.PublishAsync(new(
            imported.Version.Id, imported.Version.ContentHash, true, $"publish-{Guid.NewGuid():N}",
            new("approval:sandbox-test", "Reviewed isolated self-test evidence")), CancellationToken.None);

        published.PublishEvidence!.SandboxSelfTestExecuted.Should().BeTrue();
        published.PublishEvidence.SandboxSelfTestPassed.Should().BeTrue();
        published.PublishEvidence.SandboxReceiptId.Should().Be("sandbox-receipt-test");
        published.PublishEvidence.SandboxContractVersion.Should().Be(SkillSandboxContract.Version);
        published.PublishEvidence.SelfTestWaiverGranted.Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Registry_search_research_pinning_and_revocation_should_fail_closed()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var primary = await ImportAndPublishAsync(service, "incident-triage", "Incident triage", "Triage production incidents and logs", [], "incident-triage");
        var secondary = await ImportAndPublishAsync(service, "log-review", "Log review", "Analyze bounded application log evidence", [], "log-review");

        var reindex = await service.ReindexAsync(new("skill-search-v1", "deterministic", "1", 0m, true, true, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);
        reindex.Activated.Should().BeTrue();
        reindex.IndexedVersionCount.Should().BeGreaterThanOrEqualTo(2);

        var executionId = Guid.NewGuid();
        var first = await SearchAsync(service, executionId, [], [], "search-first");
        first.Candidates.Should().Contain(x => x.SkillVersionId == primary.Version.Id);
        first.Candidates.Should().Contain(x => x.SkillVersionId == secondary.Version.Id);

        var rejected = await service.RecordFeedbackAsync(new(
            first.ResolutionId, primary.Version.Id, SkillRejectionStage.SearchCandidateRejected,
            SkillRejectionReason.IncorrectTagOrTrigger, "Prefer direct log evidence", ["test:evidence"], [], ["logs"], ["logs"],
            $"feedback-{Guid.NewGuid():N}"), CancellationToken.None);
        rejected.ReSearchAllowed.Should().BeTrue();

        var alternative = await SearchAsync(service, executionId, [primary.Version.Id], [], "search-alternative");
        alternative.Round.Should().Be(2);
        alternative.Candidates.Should().ContainSingle(x => x.SkillVersionId == secondary.Version.Id);
        db.ChangeTracker.Clear(); // HTTP/MCP calls use a fresh request scope.
        var selected = await service.SelectAsync(new(alternative.ResolutionId, [secondary.Version.Id], "Best available evidence match", $"select-{Guid.NewGuid():N}"), CancellationToken.None);
        selected.PinnedVersions.Should().ContainSingle();
        selected.PinnedVersions[0].ContentHash.Should().Be(secondary.Version.ContentHash);
        var audit = (await service.ListResolutionsAsync("ContextHub", 20, CancellationToken.None))
            .Single(item => item.ResolutionId == alternative.ResolutionId);
        audit.Candidates.Should().ContainSingle(item => item.SkillVersionId == secondary.Version.Id && item.Pinned && !item.Released);
        audit.Events.Should().Contain(item => item.EventType == SkillTelemetryEventType.SearchImpression);
        audit.Events.Should().Contain(item => item.EventType == SkillTelemetryEventType.Selected);
        var executionSnapshot = await service.CreateExecutionSnapshotAsync(new(
            executionId, alternative.ResolutionId, "execution-package-v1"), CancellationToken.None);
        executionSnapshot.ContractVersion.Should().Be(SkillExecutionSnapshotContract.Version);
        executionSnapshot.PinnedVersions.Should().ContainSingle(item =>
            item.SkillVersionId == secondary.Version.Id &&
            item.ContentHash == secondary.Version.ContentHash &&
            !item.IsDependency);
        executionSnapshot.SnapshotHash.Should().MatchRegex("^[a-f0-9]{64}$");
        var validSnapshot = await service.RevalidateExecutionSnapshotAsync(new(
            executionSnapshot, "execution-package-v1", [], [], [], SkillRiskLevel.Medium), CancellationToken.None);
        validSnapshot.Decision.Should().Be(SkillExecutionSnapshotDecision.Continue);
        validSnapshot.SnapshotHashValid.Should().BeTrue();
        validSnapshot.ExactPinsValid.Should().BeTrue();
        validSnapshot.PolicyValid.Should().BeTrue();
        validSnapshot.Issues.Should().BeEmpty();
        var changedContextSnapshot = await service.RevalidateExecutionSnapshotAsync(new(
            executionSnapshot, "execution-package-v2", [], [], [], SkillRiskLevel.Medium), CancellationToken.None);
        changedContextSnapshot.Decision.Should().Be(SkillExecutionSnapshotDecision.ReResolve);
        changedContextSnapshot.Issues.Should().Contain(item =>
            item.Reason == SkillRejectionReason.ExecutionContextChanged);
        var broadenedPolicySnapshot = await service.RevalidateExecutionSnapshotAsync(new(
            executionSnapshot, "execution-package-v1", [], [], ["write"], SkillRiskLevel.Medium), CancellationToken.None);
        broadenedPolicySnapshot.Decision.Should().Be(SkillExecutionSnapshotDecision.ReResolve);
        broadenedPolicySnapshot.Issues.Should().Contain(item => item.Code == "ExecutionPolicyChanged");

        var tamperedSnapshot = await service.RevalidateExecutionSnapshotAsync(new(
            executionSnapshot with { SnapshotHash = new string('0', 64) },
            "execution-package-v1", [], [], [], SkillRiskLevel.Medium), CancellationToken.None);
        tamperedSnapshot.Decision.Should().Be(SkillExecutionSnapshotDecision.RequiresHumanDecision);
        tamperedSnapshot.SnapshotHashValid.Should().BeFalse();
        tamperedSnapshot.Issues.Should().Contain(item => item.Code == "SnapshotIntegrityMismatch");

        db.ChangeTracker.Clear();
        var materialized = await service.MaterializeAsync(new(executionId, alternative.ResolutionId, secondary.Version.Id,
            secondary.Version.ContentHash, $"materialize-{Guid.NewGuid():N}"), CancellationToken.None);
        materialized.Status.Should().Be(SkillMaterializationStatus.Active);

        db.ChangeTracker.Clear();
        await service.ChangeLifecycleAsync(new(secondary.Version.Id, SkillLifecycleStatus.Revoked, "Security revocation fixture", $"revoke-{Guid.NewGuid():N}"), CancellationToken.None);
        db.ChangeTracker.Clear();
        (await db.SkillMaterializations.SingleAsync(x => x.Id == materialized.MaterializationId)).Status.Should().Be(SkillMaterializationStatus.Revoked);
        var revokedSnapshot = await service.RevalidateExecutionSnapshotAsync(new(
            executionSnapshot, "execution-package-v1", [], [], [], SkillRiskLevel.Medium), CancellationToken.None);
        revokedSnapshot.Decision.Should().Be(SkillExecutionSnapshotDecision.StopRevoked);
        revokedSnapshot.PolicyValid.Should().BeFalse();
        revokedSnapshot.Issues.Should().Contain(item =>
            item.SkillVersionId == secondary.Version.Id && item.Reason == SkillRejectionReason.Revoked);
        var staleIndexSearch = await SearchAsync(service, Guid.NewGuid(), [], [], "search-after-revoke");
        staleIndexSearch.Candidates.Should().NotContain(x => x.SkillVersionId == secondary.Version.Id);
        var getPinned = () => service.GetPinnedVersionAsync(new(executionId, alternative.ResolutionId, secondary.Version.Id, secondary.Version.ContentHash), CancellationToken.None);
        await getPinned.Should().ThrowAsync<UnauthorizedAccessException>();
        var cleanupKey = $"cleanup-{Guid.NewGuid():N}";
        var cleanupRequest = new SkillMaterializationCleanupRequest(executionId, "execution completed", cleanupKey);
        using var concurrentScope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(concurrentScope.ServiceProvider);
        var concurrentService = concurrentScope.ServiceProvider.GetRequiredService<ISkillService>();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledCleanup = () => concurrentService.CleanupMaterializationsAsync(cleanupRequest, cancelled.Token);
        await cancelledCleanup.Should().ThrowAsync<OperationCanceledException>();

        var receipts = await Task.WhenAll(
            service.CleanupMaterializationsAsync(cleanupRequest, CancellationToken.None),
            concurrentService.CleanupMaterializationsAsync(cleanupRequest, CancellationToken.None));
        receipts.Should().ContainSingle(receipt => receipt.Replayed);
        foreach (var receipt in receipts)
        {
            receipt.ExecutionId.Should().Be(executionId);
            receipt.CleanedCount.Should().Be(1);
            receipt.MaterializationIds.Should().Equal(materialized.MaterializationId);
        }

        using var readBackScope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(readBackScope.ServiceProvider);
        var readBackService = readBackScope.ServiceProvider.GetRequiredService<ISkillService>();
        var cleanupReplay = await readBackService.CleanupMaterializationsAsync(cleanupRequest, CancellationToken.None);
        cleanupReplay.Should().BeEquivalentTo(receipts.Single(receipt => receipt.Replayed));
        var otherExecution = cleanupRequest with { ExecutionId = Guid.NewGuid() };
        var conflictingCleanup = () => readBackService.CleanupMaterializationsAsync(otherExecution, CancellationToken.None);
        await conflictingCleanup.Should().ThrowAsync<InvalidOperationException>();

        using var http = environment.GetFactory().CreateClient();
        using var conflict = await http.PostAsJsonAsync("/api/skills/materializations/cleanup", otherExecution);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await conflict.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("code").GetString().Should().Be("SkillMaterializationCleanupConflict");

        var readBackDb = readBackScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var eventKey = $"cleanup:{cleanupKey}";
        (await readBackDb.SkillTelemetryEvents.CountAsync(item => item.IdempotencyKey == eventKey)).Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Skill_search_returns_the_ranked_binding_modes_and_replays_them_after_a_binding_change()
    {
        var factory = environment.GetFactory();
        using var scope = factory.Services.CreateScope();
        var actor = await CreateIndexTenantActorAsync(scope.ServiceProvider);
        SetIndexActor(scope.ServiceProvider, actor);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var project = $"binding-mode-{Guid.NewGuid():N}";
        var modes = new[]
        {
            SkillBindingMode.Required, SkillBindingMode.Auto, SkillBindingMode.AllowList,
            SkillBindingMode.Recommended, SkillBindingMode.Disabled
        };
        var skills = new Dictionary<SkillBindingMode, Guid>();
        SkillBindingResult? requiredBinding = null;
        foreach (var mode in modes)
        {
            var key = $"search-binding-{mode.ToString().ToLowerInvariant()}";
            var skill = await ImportAndPublishAsync(service, key, $"Binding {mode}", "Binding mode search fixture", [], key);
            skills.Add(mode, skill.Skill.Id);
            if (mode == SkillBindingMode.Recommended) continue;
            var binding = await service.UpsertBindingAsync(new(skill.Skill.Id, SkillBindingScope.Project, project,
                mode, "*", null, $"bind-{Guid.NewGuid():N}"), CancellationToken.None);
            if (mode == SkillBindingMode.Required) requiredBinding = binding;
        }

        var token = await security.CreateTokenAsync(new(actor.TenantId!.Value, actor.UserId!.Value, "Synthetic binding search",
            Scopes: [SecurityScopes.MemoryRead, SecurityScopes.SkillsRead, SecurityScopes.SkillsExecute],
            AllowedProjectIds: [project]), CancellationToken.None);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        var request = new SkillSearchForExecutionRequest(Guid.NewGuid(), null, project, "fixture-repo", "Codex",
            "Binding mode search fixture", [], [], [], [], [], [],
            new SkillSearchPolicy(TopN: 10, Threshold: 0m), $"binding-search-{Guid.NewGuid():N}");

        var first = await SearchHttpAsync(request);
        first.Replayed.Should().BeFalse();
        first.Status.Should().Be(SkillResolutionStatus.Searching);
        first.Candidates.ToDictionary(candidate => candidate.SkillId, candidate => candidate.EffectiveBindingMode)
            .Should().BeEquivalentTo(skills.Where(entry => entry.Key != SkillBindingMode.Disabled)
                .ToDictionary(entry => entry.Value, entry => entry.Key));

        await service.UpsertBindingAsync(new(skills[SkillBindingMode.Required], SkillBindingScope.Project, project,
            SkillBindingMode.Recommended, "*", requiredBinding!.Revision, $"rebind-{Guid.NewGuid():N}"), CancellationToken.None);

        var replay = await SearchHttpAsync(request);
        replay.Replayed.Should().BeTrue();
        replay.ResolutionId.Should().Be(first.ResolutionId);
        // PostgreSQL stores candidate scores at six decimal places.
        replay.Candidates.Should().BeEquivalentTo(first.Candidates,
            options => options.WithStrictOrdering().Excluding(candidate => candidate.Score));

        var fresh = await SearchHttpAsync(request with { IdempotencyKey = $"binding-search-{Guid.NewGuid():N}" });
        fresh.Candidates.Should().ContainSingle(candidate =>
            candidate.SkillId == skills[SkillBindingMode.Required] &&
            candidate.EffectiveBindingMode == SkillBindingMode.Recommended);

        async Task<SkillSearchForExecutionResult> SearchHttpAsync(SkillSearchForExecutionRequest query)
        {
            using var response = await client.PostAsJsonAsync("/api/skills/search-for-execution", query);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<SkillSearchForExecutionResult>())!;
        }
    }

    [DockerRequiredFact]
    public async Task Skill_search_ranks_canonical_and_alias_tags_once_after_scope_and_policy_filters()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actors = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var actor = actors.Current;
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var project = $"tag-scope-{suffix}";
        var canonicalSlug = $"canonical-{suffix}";
        var aliasSlug = $"alias-{suffix}";
        var now = DateTimeOffset.UtcNow;

        Task<SkillImportResult> PublishFixtureAsync(string name)
            => ImportAndPublishAsync(service, $"tag-{name}-{suffix}", $"Tag ranking {name} {suffix}",
                "Synthetic fixture skill", [], $"tag-rank-{name}-{suffix}");

        var active = await PublishFixtureAsync("active");
        var removed = await PublishFixtureAsync("removed");
        var otherProject = await PublishFixtureAsync("other");
        var disabled = await PublishFixtureAsync("disabled");
        await service.UpsertBindingAsync(new(disabled.Skill.Id, SkillBindingScope.Project, project,
            SkillBindingMode.Disabled, "*", null, $"disable-{suffix}"), CancellationToken.None);

        var otherOwner = new TenantUser
        {
            TenantId = actor.TenantId!.Value,
            Username = $"tag-owner-{suffix}",
            DisplayName = "Isolated fixture owner",
            Role = TenantUserRole.Owner,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.TenantUsers.Add(otherOwner);
        await db.SaveChangesAsync();
        actors.Current = actor with { UserId = otherOwner.Id, Username = otherOwner.Username };
        var foreign = await PublishFixtureAsync("foreign");
        actors.Current = actor;

        CanonicalTagDefinition Definition(string name, string? definitionProject = null) => new()
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = definitionProject ?? project,
            CanonicalName = name,
            NormalizedName = CanonicalTagResolver.NormalizeTag(name),
            CreatedAt = now,
            UpdatedAt = now
        };
        var definition = Definition(canonicalSlug);
        var collidingDefinition = Definition("Incident");
        var middle = Definition($"middle-{suffix}");
        var old = Definition($"old-{suffix}");
        var olderAlias = $"retained-alias-{suffix}";
        var foreignRedirect = Definition($"external-{suffix}", project + "-other");
        var crossScope = Definition($"cross-scope-{suffix}");
        var deprecated = Definition($"deprecated-{suffix}");
        deprecated.Status = CanonicalTagStatus.Deprecated;
        var deprecatedRedirect = Definition($"deprecated-redirect-{suffix}");
        var cycleStart = Definition($"cycle-start-{suffix}");
        var cycleEnd = Definition($"cycle-end-{suffix}");
        db.CanonicalTagDefinitions.AddRange(definition, collidingDefinition, middle, old, foreignRedirect, crossScope,
            deprecated, deprecatedRedirect, cycleStart, cycleEnd);
        await db.SaveChangesAsync();
        foreach (var (source, target) in new[] { (middle, definition), (old, middle), (foreignRedirect, definition),
                     (crossScope, foreignRedirect), (deprecatedRedirect, deprecated), (cycleStart, cycleEnd), (cycleEnd, cycleStart) })
        {
            source.Status = CanonicalTagStatus.Superseded;
            source.RedirectToId = target.Id;
        }
        await db.SaveChangesAsync();
        CanonicalTagAlias Alias(string key, Guid targetId) => new()
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = project,
            DefinitionId = targetId,
            Alias = key,
            NormalizedAlias = key
        };
        db.CanonicalTagAliases.AddRange(Alias(aliasSlug, definition.Id), Alias("incident", definition.Id),
            Alias(olderAlias, old.Id), Alias(old.NormalizedName, middle.Id), Alias(middle.NormalizedName, definition.Id),
            Alias(cycleStart.NormalizedName, definition.Id));
        CanonicalTagBinding Binding(SkillImportResult skill, string bindingProject, string status) => new()
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            DefinitionId = definition.Id,
            ProjectId = bindingProject,
            ResourceType = "Skill",
            ResourceId = skill.Skill.Id.ToString("D"),
            Status = status,
            CreatedAt = now
        };
        db.CanonicalTagBindings.AddRange(Binding(active, project, "Active"), Binding(removed, project, "Removed"),
            Binding(otherProject, project + "-other", "Active"), Binding(disabled, project, "Active"),
            Binding(foreign, project, "Active"));
        await db.SaveChangesAsync();

        // Keep keyword and embedding contributions neutral for these fixtures. The production scoring path is unchanged.
        Guid[] fixtureVersions = [active.Version.Id, removed.Version.Id, otherProject.Version.Id, disabled.Version.Id, foreign.Version.Id];
        await db.SkillSearchDocuments.Where(document => fixtureVersions.Contains(document.SkillVersionId))
            .ExecuteUpdateAsync(update => update.SetProperty(document => document.TermsJson, "[]")
                .SetProperty(document => document.EmbeddingJson, "[]"));
        db.ChangeTracker.Clear();
        Task<SkillSearchForExecutionResult> RankAsync(params string[] tags) => service.SearchForExecutionAsync(new(
            Guid.NewGuid(), null, project.ToUpperInvariant(), "neutralrepo", "neutralagent", "unmatchedgoal",
            [], tags, [], [], [], [], new SkillSearchPolicy(TopN: 50, Threshold: 0m), $"tag-search-{Guid.NewGuid():N}"),
            CancellationToken.None);

        foreach (var result in new[] { await RankAsync(canonicalSlug), await RankAsync(aliasSlug),
                     await RankAsync(old.NormalizedName), await RankAsync(olderAlias),
                     await RankAsync(canonicalSlug, aliasSlug, old.NormalizedName, olderAlias.ToUpperInvariant()) })
        {
            var matched = result.Candidates.Should().ContainSingle(candidate => candidate.SkillId == active.Skill.Id).Subject;
            matched.Score.Should().Be(0.10m);
            matched.MatchReasons.Should().Equal("tags", "canonical-tags");
            foreach (var skill in new[] { removed, otherProject })
            {
                var unbound = result.Candidates.Should().ContainSingle(candidate => candidate.SkillId == skill.Skill.Id).Subject;
                unbound.Score.Should().Be(0m);
                unbound.MatchReasons.Should().NotContain("canonical-tags");
            }
            result.Candidates.Should().NotContain(candidate => candidate.SkillId == disabled.Skill.Id || candidate.SkillId == foreign.Skill.Id);
        }

        var mixed = (await RankAsync(canonicalSlug, olderAlias, $"unknown-{suffix}"))
            .Candidates.Single(candidate => candidate.SkillId == active.Skill.Id);
        mixed.Score.Should().Be(0.05m);
        mixed.MatchReasons.Should().Equal("tags", "canonical-tags");
        foreach (var term in new[] { crossScope.NormalizedName, deprecatedRedirect.NormalizedName, cycleStart.NormalizedName })
        {
            var rejected = (await RankAsync(term)).Candidates.Single(candidate => candidate.SkillId == active.Skill.Id);
            rejected.Score.Should().Be(0m);
            rejected.MatchReasons.Should().NotContain("canonical-tags");
        }

        foreach (var term in new[] { "incident", "log" })
        {
            var legacy = (await RankAsync(term)).Candidates.Single(candidate => candidate.SkillId == active.Skill.Id);
            legacy.Score.Should().Be(0.10m);
            legacy.MatchReasons.Should().Equal("tags");
        }
    }

    [DockerRequiredFact]
    public async Task Required_dependency_should_be_pinned_with_multi_skill_selection()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var dependency = await ImportAndPublishAsync(service, $"base-{Guid.NewGuid():N}"[..26], "Base analysis", "Common analysis primitives", [], "base-analysis");
        var dependent = await ImportAndPublishAsync(service, $"parent-{Guid.NewGuid():N}"[..28], "Parent analysis", "Orchestrates common analysis primitives",
            [new SkillDependencyInput(dependency.Skill.Id, SkillDependencyKind.Requires, $"={dependency.Version.Version}")], "parent-analysis");
        await service.ReindexAsync(new("skill-search-v1", "deterministic", "1", 0m, true, true, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);

        var search = await SearchAsync(service, Guid.NewGuid(), [], [], "dependency-search");
        db.ChangeTracker.Clear(); // HTTP/MCP calls use a fresh request scope.
        var selected = await service.SelectAsync(new(search.ResolutionId, [dependent.Version.Id], "Required dependency closure", $"select-{Guid.NewGuid():N}"), CancellationToken.None);

        selected.PinnedVersions.Should().Contain(x => x.SkillVersionId == dependent.Version.Id && !x.IsDependency);
        selected.PinnedVersions.Should().Contain(x => x.SkillVersionId == dependency.Version.Id && x.IsDependency);
    }

    [DockerRequiredFact]
    public async Task Transitive_dependency_should_fail_selection_when_it_exceeds_the_pinned_execution_policy()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var dependency = await ImportAndPublishAsync(
            service,
            $"capability-base-{Guid.NewGuid():N}"[..31],
            "GPU dependency",
            "Requires an unavailable GPU capability",
            [],
            "gpu-dependency",
            requiredCapabilities: ["gpu"]);
        var dependent = await ImportAndPublishAsync(
            service,
            $"capability-parent-{Guid.NewGuid():N}"[..31],
            "Capability parent",
            "Orchestrates a capability-gated dependency",
            [new SkillDependencyInput(dependency.Skill.Id, SkillDependencyKind.Requires, $"={dependency.Version.Version}")],
            "capability-parent");
        await service.ReindexAsync(new("skill-search-v1", "deterministic", "1", 0m, true, true, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);

        var search = await SearchAsync(service, Guid.NewGuid(), [], [], "dependency-policy-search");
        search.Candidates.Should().Contain(item => item.SkillVersionId == dependent.Version.Id);
        search.Candidates.Should().NotContain(item => item.SkillVersionId == dependency.Version.Id);
        db.ChangeTracker.Clear();
        var select = () => service.SelectAsync(new(
            search.ResolutionId,
            [dependent.Version.Id],
            "Transitive execution policy fixture",
            $"select-{Guid.NewGuid():N}"), CancellationToken.None);

        await select.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Resolved Skill dependency no longer satisfies the pinned execution policy.");
    }

    [DockerRequiredFact]
    public async Task Conflicting_skills_should_be_rejected_before_exact_version_pinning()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var baseSkill = await ImportAndPublishAsync(service, $"conflict-base-{Guid.NewGuid():N}"[..30], "Conflict base", "Mutually exclusive base workflow", [], "conflict-base");
        var conflicting = await ImportAndPublishAsync(service, $"conflict-peer-{Guid.NewGuid():N}"[..30], "Conflict peer", "Mutually exclusive peer workflow",
            [new SkillDependencyInput(baseSkill.Skill.Id, SkillDependencyKind.ConflictsWith, "*")], "conflict-peer");
        await service.ReindexAsync(new("skill-search-v1", "deterministic", "1", 0m, true, true, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);

        var search = await SearchAsync(service, Guid.NewGuid(), [], [], "conflict-search");
        db.ChangeTracker.Clear();
        var select = () => service.SelectAsync(new(
            search.ResolutionId,
            [baseSkill.Version.Id, conflicting.Version.Id],
            "Conflict fixture",
            $"select-{Guid.NewGuid():N}"), CancellationToken.None);

        await select.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("SkillSetConflict:*");
    }

    [DockerRequiredFact]
    public async Task Metadata_governance_should_converge_to_a_hash_pinned_pending_proposal_exception()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var imported = await ImportAndPublishAsync(service, $"govern-{Guid.NewGuid():N}"[..28], "Governance target", "Metadata quality fixture", [], "metadata-governance");
        var actor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current;
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 40; index++)
        {
            db.SkillTelemetryEvents.Add(Telemetry(imported, actor, SkillTelemetryEventType.SearchImpression, null, index, now));
            if (index < 32)
            {
                db.SkillTelemetryEvents.Add(Telemetry(imported, actor, SkillTelemetryEventType.Rejected,
                    SkillRejectionReason.IncorrectTagOrTrigger, index + 100, now));
            }
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var review = await service.ReviewMetadataGovernanceAsync(new(), CancellationToken.None);
        review.Findings.Should().ContainSingle(x => x.SkillId == imported.Skill.Id);
        var finding = review.Findings.Single(x => x.SkillId == imported.Skill.Id);
        db.SkillMetadataProposals.Add(new SkillMetadataProposal
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            SkillId = imported.Skill.Id,
            ExpectedMetadataVersion = imported.Skill.MetadataVersion,
            ExpectedMetadataHash = finding.CurrentMetadataHash,
            ProposedPatchJson = "{}",
            EvidenceJson = "{}",
            Confidence = finding.Confidence,
            Status = SkillMetadataProposalStatus.Pending,
            GovernanceRunId = $"run-{Guid.NewGuid():N}",
            IdempotencyKey = $"proposal-{Guid.NewGuid():N}",
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rereview = await service.ReviewMetadataGovernanceAsync(new(), CancellationToken.None);
        rereview.Findings.Should().NotContain(x => x.SkillId == imported.Skill.Id);
        rereview.ExceptionCount.Should().BeGreaterThanOrEqualTo(1);

        var pending = (await service.ListMetadataProposalsAsync(SkillMetadataProposalStatus.Pending, CancellationToken.None))
            .Single(x => x.SkillId == imported.Skill.Id);
        var stale = await service.DecideMetadataProposalAsync(new(
            pending.Id, true, pending.ExpectedMetadataVersion + 1, pending.ExpectedMetadataHash,
            Description: "must not apply stale metadata"), CancellationToken.None);
        stale.Status.Should().Be(SkillMetadataProposalStatus.Stale);
        (await service.GetAsync(imported.Skill.Id, CancellationToken.None))!.Description.Should().Be(imported.Skill.Description);
    }

    [DockerRequiredFact]
    public async Task Metadata_governance_should_classify_quality_fixtures_and_exclude_runtime_and_policy_events()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current;
        var fixtures = new[]
        {
            (Key: "tag", Reason: SkillRejectionReason.IncorrectTagOrTrigger, Stage: SkillRejectionStage.SearchCandidateRejected, Expected: "TagMismatchSignal", Included: true),
            (Key: "broad", Reason: SkillRejectionReason.LowConfidenceMatch, Stage: SkillRejectionStage.SearchCandidateRejected, Expected: "DescriptionOverbreadthSignal", Included: true),
            (Key: "compat", Reason: SkillRejectionReason.IncorrectCompatibilityMetadata, Stage: SkillRejectionStage.MaterializedRejectedBeforeInvoke, Expected: "CompatibilityMismatchSignal", Included: true),
            (Key: "duplicate", Reason: SkillRejectionReason.DuplicateCoverage, Stage: SkillRejectionStage.PinnedReleasedBeforeMaterialize, Expected: "DuplicateSkillSignal", Included: true),
            (Key: "instruction", Reason: SkillRejectionReason.InstructionMismatch, Stage: SkillRejectionStage.MaterializedRejectedBeforeInvoke, Expected: "InstructionMismatchSignal", Included: true),
            (Key: "runtime", Reason: SkillRejectionReason.ToolUnavailable, Stage: SkillRejectionStage.InvocationAborted, Expected: string.Empty, Included: false),
            (Key: "policy", Reason: SkillRejectionReason.Revoked, Stage: SkillRejectionStage.RevokedOrPolicyCancelled, Expected: string.Empty, Included: false)
        };
        var imported = new Dictionary<string, SkillImportResult>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        foreach (var fixture in fixtures)
        {
            var skill = await ImportAndPublishAsync(service, $"fixture-{fixture.Key}-{Guid.NewGuid():N}"[..30], $"Fixture {fixture.Key}", $"Governance {fixture.Key} fixture", [], $"fixture-{fixture.Key}");
            imported[fixture.Key] = skill;
            for (var index = 0; index < 40; index++)
            {
                db.SkillTelemetryEvents.Add(Telemetry(skill, actor, SkillTelemetryEventType.SearchImpression, null, index + fixture.Key.GetHashCode(StringComparison.Ordinal), now));
                if (index < 32)
                {
                    var rejection = Telemetry(skill, actor, SkillTelemetryEventType.Rejected, fixture.Reason, index + 1000 + fixture.Key.GetHashCode(StringComparison.Ordinal), now);
                    rejection.RejectionStage = fixture.Stage;
                    db.SkillTelemetryEvents.Add(rejection);
                }
            }
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var review = await service.ReviewMetadataGovernanceAsync(new(), CancellationToken.None);
        foreach (var fixture in fixtures.Where(item => item.Included))
        {
            review.Findings.Should().Contain(item => item.SkillId == imported[fixture.Key].Skill.Id && item.SignalType == fixture.Expected);
        }
        foreach (var fixture in fixtures.Where(item => !item.Included))
        {
            review.Findings.Should().NotContain(item => item.SkillId == imported[fixture.Key].Skill.Id);
        }
    }

    [DockerRequiredFact]
    public async Task Skill_registry_should_enforce_explicit_read_and_management_scopes()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var accessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var owner = accessor.Current;
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        accessor.Current = owner with { Role = TenantUserRole.Member, Scopes = [], IsAuthenticated = true };

        var read = () => service.ListAsync("ContextHub", false, CancellationToken.None);
        await read.Should().ThrowAsync<UnauthorizedAccessException>();
        var import = () => service.ImportAsync(new(new(
            "denied", "Denied", "Denied scope", "Use never", "1.0.0",
            new PortableSkillBundle([]), SkillSourceKind.LocalUpload, "tests", "1", "MIT"), "denied-import-key"), CancellationToken.None);
        await import.Should().ThrowAsync<UnauthorizedAccessException>();

        accessor.Current = accessor.Current with { Scopes = [SecurityScopes.SkillsRead] };
        (await service.ListAsync("ContextHub", false, CancellationToken.None)).Should().NotBeNull();
    }

    [DockerRequiredFact]
    public async Task Skill_management_scopes_should_separate_author_publish_bind_reindex_and_security_authority()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var accessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var owner = accessor.Current;
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var stableKey = $"roles-{Guid.NewGuid():N}"[..28];
        var markdown = "---\nname: Role matrix\ndescription: Role matrix fixture\n---\n# Role matrix";
        var preview = new SkillImportPreviewRequest(
            stableKey, "Role matrix", "Role matrix fixture", "Use for authorization regression", "1.0.0",
            new PortableSkillBundle([
                new PortableSkillFile("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes(markdown))),
                new PortableSkillFile("scripts/check.ps1", Convert.ToBase64String(Encoding.UTF8.GetBytes("Write-Output 'fixture'")), Executable: true)
            ]),
            SkillSourceKind.Repository, $"https://example.test/{stableKey}", "commit-1", "MIT",
            RiskLevel: SkillRiskLevel.High, TrustLevel: SkillTrustLevel.SourceVerified);

        accessor.Current = owner with { Role = TenantUserRole.Member, Scopes = [SecurityScopes.SkillsManage] };
        var imported = await service.ImportAsync(new(preview, $"import-{Guid.NewGuid():N}"), CancellationToken.None);
        var publishWithoutScope = () => service.PublishAsync(new(imported.Version.Id, imported.Version.ContentHash, true, $"publish-{Guid.NewGuid():N}"), CancellationToken.None);
        await publishWithoutScope.Should().ThrowAsync<UnauthorizedAccessException>();

        accessor.Current = accessor.Current with { Scopes = [SecurityScopes.SkillsPublish] };
        var publishWithoutApproval = () => service.PublishAsync(new(imported.Version.Id, imported.Version.ContentHash, false, $"publish-{Guid.NewGuid():N}"), CancellationToken.None);
        await publishWithoutApproval.Should().ThrowAsync<InvalidOperationException>().WithMessage("*explicit publish approval*");
        var publishWithoutRiskAuthority = () => service.PublishAsync(new(imported.Version.Id, imported.Version.ContentHash, true,
            $"publish-{Guid.NewGuid():N}", new("approval:test", "Reviewed high-risk metadata")), CancellationToken.None);
        await publishWithoutRiskAuthority.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*skills:security*");

        accessor.Current = accessor.Current with { Scopes = [SecurityScopes.SkillsPublish, SecurityScopes.SkillsSecurity] };
        var publishWithoutEvidence = () => service.PublishAsync(new(imported.Version.Id, imported.Version.ContentHash, true,
            $"publish-{Guid.NewGuid():N}"), CancellationToken.None);
        await publishWithoutEvidence.Should().ThrowAsync<InvalidOperationException>().WithMessage("*structured approval evidence*");
        var publishWithoutWaiver = () => service.PublishAsync(new(imported.Version.Id, imported.Version.ContentHash, true,
            $"publish-{Guid.NewGuid():N}", new("approval:test", "Reviewed executable bundle")), CancellationToken.None);
        await publishWithoutWaiver.Should().ThrowAsync<InvalidOperationException>().WithMessage("*sandbox self-test*waiver*");
        var published = await service.PublishAsync(new(imported.Version.Id, imported.Version.ContentHash, true,
            $"publish-{Guid.NewGuid():N}", new("approval:test", "Reviewed executable bundle", true, "canary:test")), CancellationToken.None);
        published.PublishEvidence.Should().NotBeNull();
        published.PublishEvidence!.PublishApprovalGranted.Should().BeTrue();
        published.PublishEvidence.ApprovalReference.Should().Be("approval:test");
        published.PublishEvidence.ApprovalReason.Should().Be("Reviewed executable bundle");
        published.PublishEvidence.SandboxSelfTestExecuted.Should().BeFalse();
        published.PublishEvidence.SandboxSelfTestPassed.Should().BeFalse();
        published.PublishEvidence.SelfTestWaiverGranted.Should().BeTrue();
        published.PublishEvidence.CanaryReference.Should().Be("canary:test");

        accessor.Current = accessor.Current with { Scopes = [SecurityScopes.SkillsBind] };
        var binding = await service.UpsertBindingAsync(new(imported.Skill.Id, SkillBindingScope.Project, "ContextHub", SkillBindingMode.Recommended, "=1.0.0", null, $"bind-{Guid.NewGuid():N}"), CancellationToken.None);
        binding.Scope.Should().Be(SkillBindingScope.Project);

        accessor.Current = accessor.Current with { Scopes = [SecurityScopes.SkillsReindex] };
        (await service.ReindexAsync(new("roles-v1", "deterministic", "1", 0m, true, true, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None)).Activated.Should().BeTrue();

        accessor.Current = accessor.Current with { Scopes = [SecurityScopes.SkillsSecurity] };
        (await service.ChangeLifecycleAsync(new(imported.Version.Id, SkillLifecycleStatus.Revoked, "Security scope fixture", $"revoke-{Guid.NewGuid():N}"), CancellationToken.None)).Status.Should().Be(SkillLifecycleStatus.Revoked);

        accessor.Current = accessor.Current with { Scopes = [SecurityScopes.SkillsExecute] };
        var unauthorizedBinding = () => service.UpsertBindingAsync(new(imported.Skill.Id, SkillBindingScope.Project, "ContextHub", SkillBindingMode.Disabled, "*", binding.Revision, $"bind-{Guid.NewGuid():N}"), CancellationToken.None);
        await unauthorizedBinding.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [DockerRequiredFact]
    public async Task Default_version_should_support_optimistic_rollback_between_published_versions()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var stableKey = $"rollback-{Guid.NewGuid():N}"[..30];
        var first = await ImportAndPublishAsync(service, stableKey, "Rollback Skill", "Version one", [], "rollback-v1", "1.0.0");
        db.ChangeTracker.Clear();
        var second = await ImportAndPublishAsync(service, stableKey, "Rollback Skill", "Version two", [], "rollback-v2", "2.0.0");
        var before = (await service.GetAsync(first.Skill.Id, CancellationToken.None))!;
        before.DefaultVersionId.Should().Be(first.Version.Id);
        var diff = await service.DiffVersionsAsync(first.Skill.Id, first.Version.Id, second.Version.Id, CancellationToken.None);
        diff.ChangedPaths.Should().ContainSingle().Which.Should().Be("SKILL.md");
        diff.Left.ContentHash.Should().Be(first.Version.ContentHash);
        diff.Right.ContentHash.Should().Be(second.Version.ContentHash);

        db.ChangeTracker.Clear();
        var promoted = await service.SetDefaultVersionAsync(new(first.Skill.Id, second.Version.Id, before.MetadataVersion, $"default-{Guid.NewGuid():N}"), CancellationToken.None);
        db.ChangeTracker.Clear();
        var rolledBack = await service.SetDefaultVersionAsync(new(first.Skill.Id, first.Version.Id, promoted.MetadataVersion, $"rollback-{Guid.NewGuid():N}"), CancellationToken.None);

        rolledBack.DefaultVersionId.Should().Be(first.Version.Id);
        rolledBack.MetadataVersion.Should().Be(promoted.MetadataVersion + 1);
    }

    [DockerRequiredFact]
    public async Task Published_prereleases_should_sort_and_replace_a_revoked_default_by_semver_precedence()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var key = $"precedence-{Guid.NewGuid():N}"[..30];

        var stable = await ImportAndPublishAsync(service, key, "Precedence Skill", "Stable", [], "precedence-stable");
        db.ChangeTracker.Clear();
        await ImportAndPublishAsync(service, key, "Precedence Skill", "Second candidate", [], "precedence-2", "1.0.0-rc.2");
        db.ChangeTracker.Clear();
        var newest = await ImportAndPublishAsync(service, key, "Precedence Skill", "Tenth candidate", [], "precedence-10", "1.0.0-rc.10");
        db.ChangeTracker.Clear();

        var before = (await service.GetAsync(stable.Skill.Id, CancellationToken.None))!;
        before.DefaultVersionId.Should().Be(stable.Version.Id);
        before.Versions.Select(version => version.Version).Should().Equal("1.0.0", "1.0.0-rc.10", "1.0.0-rc.2");

        await service.ChangeLifecycleAsync(new(stable.Version.Id, SkillLifecycleStatus.Revoked, "Replace the default", $"revoke-{Guid.NewGuid():N}"), CancellationToken.None);
        db.ChangeTracker.Clear();
        var after = (await service.GetAsync(stable.Skill.Id, CancellationToken.None))!;
        after.DefaultVersionId.Should().Be(newest.Version.Id);
    }

    [DockerRequiredFact]
    public async Task Search_generation_should_support_atomic_validated_rollback_and_replay()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        await ImportAndPublishAsync(service, $"index-{Guid.NewGuid():N}"[..28], "Index rollback", "Search generation rollback fixture", [], "index-rollback");
        var first = await service.ReindexAsync(new("skill-search-v1", "deterministic", "1", 0m, true, true, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);
        var second = await service.ReindexAsync(new("skill-search-v2", "deterministic", "2", 0m, true, true, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);
        second.GenerationId.Should().NotBe(first.GenerationId);
        db.ChangeTracker.Clear();

        var request = new SkillSearchGenerationActivateRequest(first.GenerationId, "Rollback after shadow benchmark regression", $"activate-{Guid.NewGuid():N}");
        var rollback = await service.ActivateSearchGenerationAsync(request, CancellationToken.None);
        db.ChangeTracker.Clear();
        var replay = await service.ActivateSearchGenerationAsync(request, CancellationToken.None);

        rollback.Activated.Should().BeTrue();
        rollback.Replayed.Should().BeFalse();
        replay.Replayed.Should().BeTrue();
        (await db.SkillSearchGenerations.AsNoTracking().SingleAsync(item => item.Id == first.GenerationId)).Status.Should().Be(SkillSearchGenerationStatus.Active);
        (await db.SkillSearchGenerations.AsNoTracking().SingleAsync(item => item.Id == second.GenerationId)).Status.Should().Be(SkillSearchGenerationStatus.RolledBack);
        (await service.ListSearchGenerationsAsync(CancellationToken.None)).Should().Contain(item => item.GenerationId == first.GenerationId && item.Status == SkillSearchGenerationStatus.Active);
    }

    [DockerRequiredFact]
    public async Task Conditional_search_generation_requires_the_current_activation_and_distinguishes_expected_none()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var actor = UseIsolatedIndexActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var empty = new SkillSearchGenerationExpectation(null, null);
        var firstRequest = new SkillReindexRequest("initial", "deterministic", "1", 0m, true, true, "index-initial", empty);
        var first = await service.ReindexAsync(firstRequest, CancellationToken.None);
        (await service.ReindexAsync(firstRequest, CancellationToken.None)).Replayed.Should().BeTrue();
        var firstActive = await ActiveAsync();

        var staleRebuild = () => service.ReindexAsync(firstRequest with { IdempotencyKey = "stale-none" }, CancellationToken.None);
        await staleRebuild.Should().ThrowAsync<SkillSearchGenerationConflictException>();
        var second = await service.ReindexAsync(firstRequest with { SearchProfileVersion = "second", IdempotencyKey = "legacy-second", ExpectedActive = null },
            CancellationToken.None);
        var secondActive = await ActiveAsync();
        var restore = new SkillSearchGenerationActivateRequest(first.GenerationId, "Validated rollback fixture", "restore-first", Expect(secondActive));
        var result = await service.ActivateSearchGenerationAsync(restore, CancellationToken.None);
        result.Activated.Should().BeTrue();
        result.Replayed.Should().BeFalse();
        (await service.ActivateSearchGenerationAsync(restore, CancellationToken.None)).Replayed.Should().BeTrue();
        var restored = await ActiveAsync();
        restored.Id.Should().Be(firstActive.Id);
        restored.ActivatedAt!.Value.Should().BeAfter(firstActive.ActivatedAt!.Value);

        var staleRollback = () => service.ActivateSearchGenerationAsync(new(second.GenerationId, "Old confirmation", "stale-rollback", Expect(firstActive)),
            CancellationToken.None);
        await staleRollback.Should().ThrowAsync<SkillSearchGenerationConflictException>();
        var unchanged = await ActiveAsync();
        unchanged.Id.Should().Be(restored.Id);
        unchanged.ActivatedAt.Should().Be(restored.ActivatedAt);
        (await db.SkillSearchGenerations.AsNoTracking().CountAsync(item => item.TenantId == actor.TenantId)).Should().Be(2);

        Task<SkillSearchGeneration> ActiveAsync() => db.SkillSearchGenerations.AsNoTracking().SingleAsync(
            item => item.TenantId == actor.TenantId && item.Status == SkillSearchGenerationStatus.Active);
    }

    [DockerRequiredFact]
    public async Task Conditional_rebuild_does_not_replace_the_generation_activated_during_embedding()
    {
        using var setup = environment.GetFactory().Services.CreateScope();
        var actor = UseIsolatedIndexActor(setup.ServiceProvider);
        var originalService = setup.ServiceProvider.GetRequiredService<ISkillService>();
        await ImportAndPublishAsync(originalService, "conditional-index-fixture", "Conditional index fixture", "Compare activation after embedding", [], "conditional-index");
        var first = await originalService.ReindexAsync(new("first", "deterministic", "1", 0m, true, true, "first-index"), CancellationToken.None);
        var second = await originalService.ReindexAsync(new("second", "deterministic", "1", 0m, true, true, "second-index"), CancellationToken.None);
        var before = (await originalService.ListSearchGenerationsAsync(CancellationToken.None)).Single(item => item.GenerationId == second.GenerationId);
        var expectation = new SkillSearchGenerationExpectation(before.GenerationId, before.ActivatedAt);

        using var build = environment.GetFactory().Services.CreateScope();
        var (rebuildingService, provider) = WithBlockingEmbedding(build.ServiceProvider, actor);
        var request = new SkillReindexRequest("stale-shadow", "deterministic", "1", 0m, true, true, "stale-shadow", expectation);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var rebuilding = rebuildingService.ReindexAsync(request, timeout.Token);
        try
        {
            await provider.Entered.Task.WaitAsync(timeout.Token);
            var rollback = await originalService.ActivateSearchGenerationAsync(
                new(first.GenerationId, "Validated rollback while shadow is embedding", "concurrent-rollback", expectation), timeout.Token);
            rollback.Activated.Should().BeTrue();
        }
        finally
        {
            provider.Release.TrySetResult();
        }

        var completion = () => rebuilding;
        var replay = () => rebuildingService.ReindexAsync(request, timeout.Token);
        await completion.Should().ThrowAsync<SkillSearchGenerationConflictException>();
        await replay.Should().ThrowAsync<SkillSearchGenerationConflictException>();
        var generations = await originalService.ListSearchGenerationsAsync(timeout.Token);
        generations.Single(item => item.Status == SkillSearchGenerationStatus.Active).GenerationId.Should().Be(first.GenerationId);
        generations.Single(item => item.SearchProfileVersion == "stale-shadow").Status.Should().Be(SkillSearchGenerationStatus.Failed);
    }

    [DockerRequiredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mixed_rebuild_modes_reserve_one_exact_key_and_preserve_same_mode_replay(bool conditionalFirst)
    {
        using var setup = environment.GetFactory().Services.CreateScope();
        var actor = await CreateIndexTenantActorAsync(setup.ServiceProvider);
        SetIndexActor(setup.ServiceProvider, actor);
        var service = setup.ServiceProvider.GetRequiredService<ISkillService>();
        await ImportAndPublishAsync(service, "mixed-index-fixture", "Mixed index fixture", "Embed after reservation", [], "mixed-index-fixture");
        var active = (await service.ListSearchGenerationsAsync(CancellationToken.None)).Single(item => item.Status == SkillSearchGenerationStatus.Active);
        const string key = "mixed-reservation";
        var legacy = new SkillReindexRequest("mixed-mode", "deterministic", "1", 0m, true, true, key);
        var conditional = legacy with { ExpectedActive = new(active.GenerationId, active.ActivatedAt) };
        var neighbor = await service.ReindexAsync(legacy with { SearchProfileVersion = "neighbor", IdempotencyKey = key + "-neighbor", Activate = false },
            CancellationToken.None);

        using var buildingScope = environment.GetFactory().Services.CreateScope();
        var (builder, provider) = WithBlockingEmbedding(buildingScope.ServiceProvider, actor);
        var winningRequest = conditionalFirst ? conditional : legacy;
        var losingRequest = conditionalFirst ? legacy : conditional;
        var replayRequest = conditionalFirst ? winningRequest : winningRequest with { SearchProfileVersion = "ignored-legacy-replay" };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var building = builder.ReindexAsync(winningRequest, timeout.Token);
        SkillReindexResult inFlight;
        try
        {
            await provider.Entered.Task.WaitAsync(timeout.Token);
            var crossMode = () => service.ReindexAsync(losingRequest, timeout.Token);
            await crossMode.Should().ThrowAsync<SkillSearchGenerationConflictException>();

            inFlight = await service.ReindexAsync(replayRequest, timeout.Token);
            inFlight.Replayed.Should().BeTrue();
            inFlight.Status.Should().Be(SkillSearchGenerationStatus.Building);
            inFlight.GenerationId.Should().NotBe(neighbor.GenerationId);
        }
        finally
        {
            provider.Release.TrySetResult();
        }

        var completed = await building;
        completed.Activated.Should().BeTrue();
        completed.Replayed.Should().BeFalse();
        completed.GenerationId.Should().Be(inFlight.GenerationId);
        var replayed = await service.ReindexAsync(replayRequest, timeout.Token);
        replayed.Replayed.Should().BeTrue();
        replayed.GenerationId.Should().Be(completed.GenerationId);
        var replayCrossMode = () => service.ReindexAsync(losingRequest, timeout.Token);
        await replayCrossMode.Should().ThrowAsync<SkillSearchGenerationConflictException>();
        var generations = await service.ListSearchGenerationsAsync(timeout.Token);
        generations.Should().ContainSingle(item => item.SearchProfileVersion == "mixed-mode");
        generations.Single(item => item.Status == SkillSearchGenerationStatus.Active).GenerationId.Should().Be(completed.GenerationId);
    }

    [DockerRequiredFact]
    public async Task Tenant_search_generation_rebuild_and_rollback_keep_two_owners_searchable_and_isolated()
    {
        using var firstScope = environment.GetFactory().Services.CreateScope();
        var actor = await CreateIndexTenantActorAsync(firstScope.ServiceProvider);
        SetIndexActor(firstScope.ServiceProvider, actor);
        var firstService = firstScope.ServiceProvider.GetRequiredService<ISkillService>();
        var first = await ImportAndPublishAsync(firstService, "first-index-owner", "First index owner", "First owner fixture", [], "first-index-owner");

        using var secondScope = environment.GetFactory().Services.CreateScope();
        var secondActor = await CreateIndexTenantActorAsync(secondScope.ServiceProvider, actor);
        SetIndexActor(secondScope.ServiceProvider, secondActor);
        var secondService = secondScope.ServiceProvider.GetRequiredService<ISkillService>();
        var second = await ImportAndPublishAsync(secondService, "second-index-owner", "Second index owner", "Second owner fixture", [], "second-index-owner");

        using var otherTenantScope = environment.GetFactory().Services.CreateScope();
        var otherActor = await CreateIndexTenantActorAsync(otherTenantScope.ServiceProvider);
        SetIndexActor(otherTenantScope.ServiceProvider, otherActor);
        var otherTenant = otherTenantScope.ServiceProvider.GetRequiredService<ISkillService>();
        var other = await ImportAndPublishAsync(otherTenant, "other-index-tenant", "Other index tenant", "Other tenant fixture", [], "other-index-tenant");
        var otherActive = (await otherTenant.ListSearchGenerationsAsync(CancellationToken.None))
            .Single(item => item.Status == SkillSearchGenerationStatus.Active);

        SetIndexActor(firstScope.ServiceProvider, actor);
        var old = await firstService.ReindexAsync(new("tenant-first", "deterministic", "1", 0m, true, true, "tenant-first"), CancellationToken.None);
        var oldActive = (await firstService.ListSearchGenerationsAsync(CancellationToken.None)).Single(item => item.GenerationId == old.GenerationId);
        SetIndexActor(secondScope.ServiceProvider, secondActor);
        var rebuilt = await secondService.ReindexAsync(new("tenant-second", "deterministic", "1", 0m, true, true, "tenant-second",
            new(oldActive.GenerationId, oldActive.ActivatedAt)), CancellationToken.None);
        await AssertServingAsync(rebuilt.GenerationId);
        var newActive = (await secondService.ListSearchGenerationsAsync(CancellationToken.None)).Single(item => item.GenerationId == rebuilt.GenerationId);

        SetIndexActor(firstScope.ServiceProvider, actor);
        await firstService.ActivateSearchGenerationAsync(new(old.GenerationId, "Validated shared index rollback", "tenant-rollback",
            new(newActive.GenerationId, newActive.ActivatedAt)), CancellationToken.None);
        await AssertServingAsync(old.GenerationId);
        (await firstService.GetAsync(second.Skill.Id, CancellationToken.None)).Should().BeNull();
        SetIndexActor(secondScope.ServiceProvider, secondActor);
        (await secondService.GetAsync(first.Skill.Id, CancellationToken.None)).Should().BeNull();
        SetIndexActor(otherTenantScope.ServiceProvider, otherActor);
        var unrelatedSearch = await SearchAsync(otherTenant, Guid.NewGuid(), [], [], "other-tenant-search");
        unrelatedSearch.SearchGenerationId.Should().Be(otherActive.GenerationId);
        unrelatedSearch.Candidates.Select(item => item.SkillVersionId).Should().Equal(other.Version.Id);

        async Task AssertServingAsync(Guid generationId)
        {
            var db = firstScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var documents = await db.SkillSearchDocuments.AsNoTracking().Where(item => item.GenerationId == generationId)
                .Select(item => item.SkillVersionId).ToArrayAsync();
            documents.Should().BeEquivalentTo(new[] { first.Version.Id, second.Version.Id });
            SetIndexActor(firstScope.ServiceProvider, actor);
            var firstSearch = await SearchAsync(firstService, Guid.NewGuid(), [], [], "first-owner-search");
            SetIndexActor(secondScope.ServiceProvider, secondActor);
            var secondSearch = await SearchAsync(secondService, Guid.NewGuid(), [], [], "second-owner-search");
            firstSearch.SearchGenerationId.Should().Be(generationId);
            secondSearch.SearchGenerationId.Should().Be(generationId);
            firstSearch.Candidates.Select(item => item.SkillVersionId).Should().Equal(first.Version.Id);
            secondSearch.Candidates.Select(item => item.SkillVersionId).Should().Equal(second.Version.Id);
        }
    }

    [DockerRequiredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conditional_rebuild_rejects_publication_or_metadata_drift_during_embedding(bool metadataOnly)
    {
        using var setup = environment.GetFactory().Services.CreateScope();
        var actor = await CreateIndexTenantActorAsync(setup.ServiceProvider);
        SetIndexActor(setup.ServiceProvider, actor);
        var originalService = setup.ServiceProvider.GetRequiredService<ISkillService>();
        var first = await ImportAndPublishAsync(originalService, "index-current", "Current index owner", "Current discovery text", [], "index-current");
        var active = (await originalService.ListSearchGenerationsAsync(CancellationToken.None)).Single(item => item.Status == SkillSearchGenerationStatus.Active);

        using var secondScope = environment.GetFactory().Services.CreateScope();
        var secondActor = await CreateIndexTenantActorAsync(secondScope.ServiceProvider, actor);
        SetIndexActor(secondScope.ServiceProvider, secondActor);
        var secondService = secondScope.ServiceProvider.GetRequiredService<ISkillService>();
        var pending = metadataOnly ? null : await ImportSkillFixtureAsync(secondService, "index-pending", "Pending skill", "Pending discovery text", [], "index-pending");

        using var build = environment.GetFactory().Services.CreateScope();
        var (rebuildingService, provider) = WithBlockingEmbedding(build.ServiceProvider, actor);
        var request = new SkillReindexRequest("stale-documents", "deterministic", "1", 0m, true, true, "stale-documents",
            new(active.GenerationId, active.ActivatedAt));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var rebuilding = rebuildingService.ReindexAsync(request, timeout.Token);
        try
        {
            await provider.Entered.Task.WaitAsync(timeout.Token);
            if (pending is null)
            {
                SetIndexActor(setup.ServiceProvider, actor);
                await ImportSkillFixtureAsync(originalService, "index-current", "Current index owner", "Changed discovery text", [],
                    "index-current-updated", version: "2.0.0");
            }
            else
            {
                SetIndexActor(secondScope.ServiceProvider, secondActor);
                await secondService.PublishAsync(new(pending.Version.Id, pending.Version.ContentHash, false, "publish-pending"), timeout.Token);
            }
        }
        finally
        {
            provider.Release.TrySetResult();
        }

        SetIndexActor(setup.ServiceProvider, actor);
        var completion = () => rebuilding;
        var replay = () => rebuildingService.ReindexAsync(request, timeout.Token);
        await completion.Should().ThrowAsync<SkillSearchGenerationConflictException>();
        await replay.Should().ThrowAsync<SkillSearchGenerationConflictException>();
        var observed = await originalService.ListSearchGenerationsAsync(timeout.Token);
        var stillActive = observed.Single(item => item.Status == SkillSearchGenerationStatus.Active);
        stillActive.GenerationId.Should().Be(active.GenerationId);
        stillActive.ActivatedAt.Should().Be(active.ActivatedAt);
        observed.Single(item => item.SearchProfileVersion == request.SearchProfileVersion).Status.Should().Be(SkillSearchGenerationStatus.Failed);
        var firstSearch = await SearchAsync(originalService, Guid.NewGuid(), [], [], "current-owner-search");
        firstSearch.Candidates.Select(item => item.SkillVersionId).Should().Equal(first.Version.Id);
        if (pending is not null)
        {
            SetIndexActor(secondScope.ServiceProvider, secondActor);
            var secondSearch = await SearchAsync(secondService, Guid.NewGuid(), [], [], "new-owner-search");
            secondSearch.SearchGenerationId.Should().Be(active.GenerationId);
            secondSearch.Candidates.Select(item => item.SkillVersionId).Should().Equal(pending.Version.Id);
        }
    }

    [DockerRequiredFact]
    public async Task Publish_that_overlaps_index_switch_writes_the_new_serving_generation()
    {
        using var setup = environment.GetFactory().Services.CreateScope();
        var actor = await CreateIndexTenantActorAsync(setup.ServiceProvider);
        SetIndexActor(setup.ServiceProvider, actor);
        var service = setup.ServiceProvider.GetRequiredService<ISkillService>();
        var previous = await service.ReindexAsync(new("before-publish", "deterministic", "1", 0m, true, true, "before-publish"), CancellationToken.None);
        var active = (await service.ListSearchGenerationsAsync(CancellationToken.None)).Single(item => item.GenerationId == previous.GenerationId);
        var draft = await ImportSkillFixtureAsync(service, "publishing-index", "Publishing index", "Publish overlapping switch", [], "publishing-index");
        using var publishingScope = environment.GetFactory().Services.CreateScope();
        var (publisher, provider) = WithBlockingEmbedding(publishingScope.ServiceProvider, actor);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var publish = publisher.PublishAsync(new(draft.Version.Id, draft.Version.ContentHash, false, "overlapping-publish"), timeout.Token);
        SkillReindexResult rebuilt;
        try
        {
            await provider.Entered.Task.WaitAsync(timeout.Token);
            rebuilt = await service.ReindexAsync(new("during-publish", "deterministic", "1", 0m, true, true, "during-publish",
                new(active.GenerationId, active.ActivatedAt)), timeout.Token);
            rebuilt.IndexedVersionCount.Should().Be(0);
        }
        finally
        {
            provider.Release.TrySetResult();
        }
        (await publish).Status.Should().Be(SkillLifecycleStatus.Published);

        var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var documentGenerations = await db.SkillSearchDocuments.AsNoTracking().Where(item => item.SkillVersionId == draft.Version.Id)
            .Select(item => item.GenerationId).ToArrayAsync(timeout.Token);
        documentGenerations.Should().Equal(rebuilt.GenerationId);
        var search = await SearchAsync(service, Guid.NewGuid(), [], [], "overlapping-publish-search");
        search.SearchGenerationId.Should().Be(rebuilt.GenerationId);
        search.Candidates.Select(item => item.SkillVersionId).Should().Equal(draft.Version.Id);
    }

    [DockerRequiredFact]
    public async Task Search_generation_list_includes_the_authoritative_active_generation_past_recent_shadow_builds()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var actor = UseIsolatedIndexActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var original = await service.ReindexAsync(new("old-active", "deterministic", "1", 0m, true, true, "old-active"), CancellationToken.None);
        var later = DateTimeOffset.UtcNow.AddDays(1);
        db.SkillSearchGenerations.AddRange(Enumerable.Range(0, 101).Select(index => new SkillSearchGeneration
        {
            TenantId = actor.TenantId,
            SearchProfileVersion = $"shadow-{index}",
            EmbeddingModelId = "deterministic",
            EmbeddingModelVersion = "1",
            Status = SkillSearchGenerationStatus.Validating,
            CreatedAt = later.AddMinutes(index),
            UpdatedAt = later.AddMinutes(index)
        }));
        await db.SaveChangesAsync();

        var generations = await service.ListSearchGenerationsAsync(CancellationToken.None);
        generations.Should().HaveCount(100);
        generations.Single(item => item.Status == SkillSearchGenerationStatus.Active).GenerationId.Should().Be(original.GenerationId);
    }

    [DockerRequiredFact]
    public async Task Incremental_search_generation_should_reuse_unchanged_documents_and_rebuild_changed_metadata()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var first = await ImportAndPublishAsync(service, $"incremental-a-{Guid.NewGuid():N}"[..31], "Incremental alpha", "Initial alpha metadata", [], "incremental-alpha");
        await ImportAndPublishAsync(service, $"incremental-b-{Guid.NewGuid():N}"[..31], "Incremental beta", "Stable beta metadata", [], "incremental-beta");
        var full = await service.ReindexAsync(new("incremental-v1", "deterministic", "1", 0m, true, true, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);

        db.ChangeTracker.Clear();
        var skill = await db.Skills.SingleAsync(item => item.Id == first.Skill.Id);
        skill.Description = "Changed alpha metadata";
        skill.MetadataVersion++;
        skill.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var incremental = await service.ReindexAsync(new("incremental-v1", "deterministic", "1", 0m, false, true, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);
        incremental.GenerationId.Should().NotBe(full.GenerationId);
        incremental.BenchmarkJson.Should().Contain("\"buildMode\":\"incremental\"");
        incremental.BenchmarkJson.Should().Contain("\"reusedDocumentCount\":");
        incremental.BenchmarkJson.Should().Contain("\"regeneratedVersionCount\":1");
        var rebuilt = await db.SkillSearchDocuments.AsNoTracking().SingleAsync(item => item.GenerationId == incremental.GenerationId && item.SkillVersionId == first.Version.Id);
        rebuilt.SearchText.Should().Contain("Changed alpha metadata");

        var incompatible = () => service.ReindexAsync(new("incremental-v2", "deterministic", "1", 0m, false, false, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);
        await incompatible.Should().ThrowAsync<InvalidOperationException>().WithMessage("*FullRebuild=true*");
    }

    [DockerRequiredFact]
    public async Task Search_generation_and_idempotency_receipt_should_survive_application_restart()
    {
        SkillReindexRequest request;
        SkillReindexResult beforeRestart;
        await using (var scope = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseBootstrapActor(scope.ServiceProvider);
            var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
            await ImportAndPublishAsync(service, $"restart-{Guid.NewGuid():N}"[..30], "Restart recovery", "Application restart fixture", [], "restart-recovery");
            request = new("restart-v1", "deterministic", "1", 0m, true, true, $"restart-reindex-{Guid.NewGuid():N}");
            beforeRestart = await service.ReindexAsync(request, CancellationToken.None);
        }

        await environment.RestartApplicationAsync();

        await using var restartedScope = environment.GetFactory().Services.CreateAsyncScope();
        UseBootstrapActor(restartedScope.ServiceProvider);
        var restartedService = restartedScope.ServiceProvider.GetRequiredService<ISkillService>();
        var replay = await restartedService.ReindexAsync(request, CancellationToken.None);
        replay.Replayed.Should().BeTrue();
        replay.GenerationId.Should().Be(beforeRestart.GenerationId);
        replay.IndexedVersionCount.Should().Be(beforeRestart.IndexedVersionCount);
        (await restartedService.ListSearchGenerationsAsync(CancellationToken.None))
            .Should().Contain(item => item.GenerationId == beforeRestart.GenerationId && item.Status == SkillSearchGenerationStatus.Active);
    }

    [DockerRequiredFact]
    public async Task External_source_observation_should_detect_drift_without_mutating_published_content()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var imported = await ImportAndPublishAsync(service, $"source-{Guid.NewGuid():N}"[..29], "Source drift", "External source drift fixture", [], "source-drift");
        var request = new SkillSourceObservationRequest(
            imported.Skill.Id,
            imported.Version.SourceRef,
            "commit-2",
            new string('a', 64),
            SourceAvailable: true,
            SignatureVerified: false,
            CompromiseReported: false,
            EvidenceRef: "provider-refresh:test",
            IdempotencyKey: $"source-{Guid.NewGuid():N}");

        var drift = await service.RecordSourceObservationAsync(request, CancellationToken.None);
        var replay = await service.RecordSourceObservationAsync(request, CancellationToken.None);
        var current = await service.GetAsync(imported.Skill.Id, CancellationToken.None);

        drift.Status.Should().Be(SkillSourceDriftStatus.Changed);
        drift.RequiresNewDraft.Should().BeTrue();
        replay.Replayed.Should().BeTrue();
        current!.Versions.Single(item => item.Id == imported.Version.Id).ContentHash.Should().Be(imported.Version.ContentHash);
        current.Versions.Single(item => item.Id == imported.Version.Id).Status.Should().Be(SkillLifecycleStatus.Published);
        (await service.ListSourceObservationsAsync(imported.Skill.Id, CancellationToken.None)).Should().ContainSingle(item => item.ObservationId == drift.ObservationId);
    }

    [DockerRequiredFact]
    public async Task Telemetry_reconciliation_should_be_idempotent_retain_aggregates_and_protect_revocation_evidence()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current;
        var imported = await ImportAndPublishAsync(service, $"telemetry-{Guid.NewGuid():N}"[..30], "Telemetry retention", "Telemetry reconciliation fixture", [], "telemetry-retention");
        var old = DateTimeOffset.UtcNow.AddDays(-100);
        var impression = Telemetry(imported, actor, SkillTelemetryEventType.SearchImpression, null, 501, old);
        var rejection = Telemetry(imported, actor, SkillTelemetryEventType.Rejected, SkillRejectionReason.NotApplicable, 502, old);
        var revocation = Telemetry(imported, actor, SkillTelemetryEventType.Cancellation, SkillRejectionReason.Revoked, 503, old);
        revocation.RejectionStage = SkillRejectionStage.RevokedOrPolicyCancelled;
        db.SkillTelemetryEvents.AddRange(impression, rejection, revocation);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var request = new SkillTelemetryReconciliationRequest(90, 365, $"reconcile-{Guid.NewGuid():N}");

        var first = await service.ReconcileTelemetryAsync(request, CancellationToken.None);
        db.ChangeTracker.Clear();
        var replay = await service.ReconcileTelemetryAsync(request, CancellationToken.None);
        var analytics = await service.GetAnalyticsAsync(new(SkillId: imported.Skill.Id, WindowDays: 365, Dimension: SkillAnalyticsDimension.SkillVersion), CancellationToken.None);

        first.AggregatedEventCount.Should().BeGreaterThanOrEqualTo(3);
        first.DeletedRawEventCount.Should().Be(2);
        first.ProtectedRawEventCount.Should().Be(1);
        replay.Replayed.Should().BeTrue();
        replay.RunId.Should().Be(first.RunId);
        analytics.Should().ContainSingle(item => item.SkillVersionId == imported.Version.Id && item.SearchImpressionCount == 1 && item.RejectedCount == 1);
        var trend = await service.GetAnalyticsTrendAsync(new(SkillId: imported.Skill.Id, WindowDays: 90), CancellationToken.None);
        trend.Should().HaveCount(90);
        trend.Sum(item => item.SearchImpressionCount).Should().Be(0);
        (await db.SkillTelemetryEvents.AsNoTracking().CountAsync(item => item.SkillId == imported.Skill.Id)).Should().Be(1);
        (await db.SkillTelemetryDailyAggregates.AsNoTracking().SumAsync(item => item.SkillId == imported.Skill.Id ? item.EventCount : 0)).Should().Be(3);
    }

    [DockerRequiredFact]
    public async Task Concurrent_telemetry_reconciliation_should_serialize_to_one_exact_run()
    {
        using var firstScope = environment.GetFactory().Services.CreateScope();
        using var secondScope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(firstScope.ServiceProvider);
        UseBootstrapActor(secondScope.ServiceProvider);
        var firstService = firstScope.ServiceProvider.GetRequiredService<ISkillService>();
        var secondService = secondScope.ServiceProvider.GetRequiredService<ISkillService>();
        var key = $"reconcile-race-{Guid.NewGuid():N}";

        var results = await Task.WhenAll(
            firstService.ReconcileTelemetryAsync(new(90, 365, key), CancellationToken.None),
            secondService.ReconcileTelemetryAsync(new(90, 365, key), CancellationToken.None));

        results.Select(item => item.RunId).Distinct().Should().ContainSingle();
        results.Count(item => item.Replayed).Should().Be(1);
        results.Count(item => !item.Replayed).Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Concurrent_search_and_feedback_replay_should_converge_without_duplicate_events()
    {
        var executionId = Guid.NewGuid();
        var searchKey = $"concurrent-search-{Guid.NewGuid():N}";
        await using (var setupScope = environment.GetFactory().Services.CreateAsyncScope())
        {
            UseBootstrapActor(setupScope.ServiceProvider);
            var setup = setupScope.ServiceProvider.GetRequiredService<ISkillService>();
            await ImportAndPublishAsync(setup, $"concurrent-{Guid.NewGuid():N}"[..30], "Concurrent search", "Concurrent idempotency fixture", [], "concurrent-search");
            await setup.ReindexAsync(new("concurrent-v1", "deterministic", "1", 0m, true, true, $"reindex-{Guid.NewGuid():N}"), CancellationToken.None);
        }

        await using var firstScope = environment.GetFactory().Services.CreateAsyncScope();
        await using var secondScope = environment.GetFactory().Services.CreateAsyncScope();
        UseBootstrapActor(firstScope.ServiceProvider);
        UseBootstrapActor(secondScope.ServiceProvider);
        var firstService = firstScope.ServiceProvider.GetRequiredService<ISkillService>();
        var secondService = secondScope.ServiceProvider.GetRequiredService<ISkillService>();
        var searchRequest = new SkillSearchForExecutionRequest(
            executionId, null, "ContextHub", "ContextHub", "Codex", "concurrent idempotency fixture",
            ["concurrent"], [], [], [], [], [], new SkillSearchPolicy(TopN: 10, Threshold: 0m), searchKey);
        var searches = await Task.WhenAll(
            firstService.SearchForExecutionAsync(searchRequest, CancellationToken.None),
            secondService.SearchForExecutionAsync(searchRequest, CancellationToken.None));
        searches.Select(item => item.ResolutionId).Distinct().Should().ContainSingle();
        searches.Count(item => item.Replayed).Should().Be(1);

        var candidate = searches[0].Candidates.First();
        var feedbackKey = $"concurrent-feedback-{Guid.NewGuid():N}";
        var feedbackRequest = new SkillResolutionFeedbackRequest(
            searches[0].ResolutionId, candidate.SkillVersionId, SkillRejectionStage.SearchCandidateRejected,
            SkillRejectionReason.NotApplicable, "Concurrent rejection", ["fixture:concurrent"], [], [], [], feedbackKey);
        var feedback = await Task.WhenAll(
            firstService.RecordFeedbackAsync(feedbackRequest, CancellationToken.None),
            secondService.RecordFeedbackAsync(feedbackRequest, CancellationToken.None));
        feedback.Select(item => item.EventId).Distinct().Should().ContainSingle();
        feedback.Count(item => item.Replayed).Should().Be(1);
    }

    private static Task<SkillSearchForExecutionResult> SearchAsync(ISkillService service, Guid executionId, IReadOnlyList<Guid> excluded, IReadOnlyList<Guid> selected, string prefix)
        => service.SearchForExecutionAsync(new(
            executionId, null, "ContextHub", "ContextHub", "Codex", "incident log analysis primitives",
            ["incident", "log", "analysis"], [], [], [], [], excluded,
            new SkillSearchPolicy(TopN: 20, Threshold: 0m, MaxSearchRounds: 3, MaxSelectedSkills: 10),
            $"{prefix}-{Guid.NewGuid():N}"), CancellationToken.None);

    private static async Task<SkillImportResult> ImportAndPublishAsync(
        ISkillService service,
        string stableKey,
        string name,
        string description,
        IReadOnlyList<SkillDependencyInput> dependencies,
        string unique,
        string version = "1.0.0",
        IReadOnlyList<string>? requiredCapabilities = null)
    {
        var imported = await ImportSkillFixtureAsync(service, stableKey, name, description, dependencies, unique, version, requiredCapabilities);
        await service.PublishAsync(new(imported.Version.Id, imported.Version.ContentHash, false, $"publish-{unique}-{Guid.NewGuid():N}"), CancellationToken.None);
        var current = await service.GetAsync(imported.Skill.Id, CancellationToken.None);
        return imported with { Skill = current!, Version = current!.Versions.Single(x => x.Id == imported.Version.Id) };
    }

    private static Task<SkillImportResult> ImportSkillFixtureAsync(
        ISkillService service, string stableKey, string name, string description,
        IReadOnlyList<SkillDependencyInput> dependencies, string unique, string version = "1.0.0",
        IReadOnlyList<string>? requiredCapabilities = null)
    {
        var markdown = $"---\nname: {name}\ndescription: {description}\n---\n# {name}\nUse bounded evidence.";
        var preview = new SkillImportPreviewRequest(
            stableKey, name, description, $"Use when {description.ToLowerInvariant()}", version,
            new PortableSkillBundle([new PortableSkillFile("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes(markdown)))]),
            SkillSourceKind.Repository, $"https://example.test/{unique}", "commit-1", "MIT", ["incident", "log", "analysis"], [], ["tests"],
            RequiredCapabilities: requiredCapabilities,
            Dependencies: dependencies, TrustLevel: SkillTrustLevel.SourceVerified);
        return service.ImportAsync(new(preview, $"import-{unique}-{Guid.NewGuid():N}"), CancellationToken.None);
    }

    private static SkillTelemetryEvent Telemetry(
        SkillImportResult imported,
        ContextHubRequestActor actor,
        SkillTelemetryEventType eventType,
        SkillRejectionReason? reason,
        int index,
        DateTimeOffset now) => new()
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            SkillId = imported.Skill.Id,
            SkillVersionId = imported.Version.Id,
            ExecutionId = Guid.NewGuid(),
            ResolutionRound = 1,
            EventType = eventType,
            RejectionStage = reason.HasValue ? SkillRejectionStage.SearchCandidateRejected : null,
            ReasonClass = reason,
            ProjectId = "ContextHub",
            RepositoryId = "ContextHub",
            AgentType = "tests",
            IdempotencyKey = $"metadata-{eventType}-{index}-{Guid.NewGuid():N}",
            OccurredAt = now,
            CreatedAt = now
        };

    private static void UseBootstrapActor(IServiceProvider services)
    {
        var db = services.GetRequiredService<MemoryDbContext>();
        var user = db.TenantUsers.Include(x => x.Tenant).Single(x => x.Username == "contract-test-admin");
        services.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
            user.TenantId, user.Id, user.Username, user.Role,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SkillsRead, SecurityScopes.SkillsExecute,
             SecurityScopes.SkillsManage, SecurityScopes.SkillsPublish, SecurityScopes.SkillsSecurity, SecurityScopes.SkillsBind, SecurityScopes.SkillsReindex],
            [], true);
    }

    private static ContextHubRequestActor UseIsolatedIndexActor(IServiceProvider services)
    {
        UseBootstrapActor(services);
        var accessor = services.GetRequiredService<IRequestActorAccessor>();
        return accessor.Current = accessor.Current with { TenantId = Guid.NewGuid(), UserId = Guid.NewGuid() };
    }

    private static SkillSearchGenerationExpectation Expect(SkillSearchGeneration generation) => new(generation.Id, generation.ActivatedAt);

    private static async Task<ContextHubRequestActor> CreateIndexTenantActorAsync(
        IServiceProvider services, ContextHubRequestActor? existingTenant = null)
    {
        UseBootstrapActor(services);
        var accessor = services.GetRequiredService<IRequestActorAccessor>();
        var db = services.GetRequiredService<MemoryDbContext>();
        var now = DateTimeOffset.UtcNow;
        var tenantId = existingTenant?.TenantId ?? Guid.NewGuid();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        if (existingTenant is null)
        {
            db.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Slug = $"skills-index-{suffix}",
                DisplayName = "Skills index fixture",
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        var owner = new TenantUser
        {
            TenantId = tenantId,
            Username = $"skills-owner-{suffix}",
            DisplayName = "Index fixture owner",
            Role = existingTenant is null ? TenantUserRole.Admin : TenantUserRole.Member,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.TenantUsers.Add(owner);
        await db.SaveChangesAsync();
        return accessor.Current with
        {
            TenantId = tenantId,
            UserId = owner.Id,
            Username = owner.Username,
            Role = owner.Role
        };
    }

    private static void SetIndexActor(IServiceProvider services, ContextHubRequestActor actor)
        => services.GetRequiredService<IRequestActorAccessor>().Current = actor;

    private static (SkillService Service, BlockingSearchEmbeddingProvider Provider) WithBlockingEmbedding(
        IServiceProvider services, ContextHubRequestActor actor)
    {
        var accessor = services.GetRequiredService<IRequestActorAccessor>();
        accessor.Current = actor;
        var provider = new BlockingSearchEmbeddingProvider(services.GetRequiredService<IEmbeddingProvider>());
        var service = new SkillService(services.GetRequiredService<MemoryDbContext>(), accessor, provider,
            services.GetRequiredService<ISkillMaterializationStore>(), services.GetRequiredService<ISkillSandboxSelfTestRunner>(),
            services.GetRequiredService<ICanonicalTagResolver>(), services.GetRequiredService<TimeProvider>());
        return (service, provider);
    }

    private sealed class BlockingSearchEmbeddingProvider(IEmbeddingProvider inner) : IEmbeddingProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProviderName => inner.ProviderName;
        public string ExecutionProvider => inner.ExecutionProvider;
        public string EmbeddingProfile => inner.EmbeddingProfile;
        public string ModelKey => inner.ModelKey;
        public int Dimensions => inner.Dimensions;
        public int MaxTokens => inner.MaxTokens;
        public int InferenceThreads => inner.InferenceThreads;
        public int BatchSize => inner.BatchSize;
        public bool BatchingEnabled => inner.BatchingEnabled;

        public async Task<EmbeddingVector> EmbedAsync(string text, EmbeddingPurpose purpose, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return await inner.EmbedAsync(text, purpose, cancellationToken);
        }

        public Task<IReadOnlyList<EmbeddingVector>> EmbedBatchAsync(IReadOnlyList<BatchEmbeddingItem> items, CancellationToken cancellationToken)
            => inner.EmbedBatchAsync(items, cancellationToken);
    }

    private sealed class PassingSandboxRunner : ISkillSandboxSelfTestRunner
    {
        public Task<SkillSandboxSelfTestResult> RunAsync(SkillSandboxSelfTestRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PortableSkillBundleValidator.ComputeContentHash(request.Bundle).Should().Be(request.ContentHash);
            return Task.FromResult(new SkillSandboxSelfTestResult(true, true, "sandbox-receipt-test", string.Empty, "PASS", 10));
        }
    }
}
