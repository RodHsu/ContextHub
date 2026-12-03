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

namespace Memory.ApiContractTests;

public sealed class CanonicalTagSplitConfirmationEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Concurrent_confirmation_moves_the_exact_candidates_and_replays_one_committed_receipt()
    {
        var seed = await SeedAsync();
        using var first = await CreateClientAsync(seed.Owner, seed.Project);
        using var second = await CreateClientAsync(seed.Owner, seed.Project);
        var pending = await StageAsync(first, seed);
        var reviewed = await ReviewAsync(first, seed, pending);

        reviewed.Should().BeEquivalentTo(new SplitReview(pending.Id, seed.Source.Id, seed.Target.Id,
            seed.Source.Revision, seed.Target.Revision, 2, 1, 0, reviewed.ImpactSha256));
        reviewed.ImpactSha256.Should().HaveLength(64);
        await AssertPendingStateAsync(seed, pending.Id);

        var request = Confirmation(reviewed);
        var responses = await Task.WhenAll(first.PostAsJsonAsync(ConfirmRoute(seed.Project), request),
            second.PostAsJsonAsync(ConfirmRoute(seed.Project), request));
        using var left = responses[0];
        using var right = responses[1];
        var results = new[] { await ReadSuccessAsync<SplitReceipt>(left), await ReadSuccessAsync<SplitReceipt>(right) };
        var applied = results.Single(receipt => !receipt.Replayed);
        var replay = results.Single(receipt => receipt.Replayed);
        applied.Should().Be(new SplitReceipt(pending.Id, seed.Source.Id, seed.Target.Id,
            seed.Source.Revision + 1, seed.Target.Revision + 1, 2, applied.AppliedAt, false));
        applied.AppliedAt.Should().BeAfter(DateTimeOffset.UnixEpoch);
        replay.Should().Be(applied with { Replayed = true });

        using var mismatch = await first.PostAsJsonAsync(ConfirmRoute(seed.Project), request with { TargetRevision = request.TargetRevision + 1 });
        await AssertFailureAsync(mismatch, HttpStatusCode.Conflict, "CanonicalTagSplitConfirmationMismatch");

        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var definitions = await db.CanonicalTagDefinitions.AsNoTracking().Where(tag => tag.Id == seed.Source.Id || tag.Id == seed.Target.Id)
            .ToDictionaryAsync(tag => tag.Id);
        definitions[seed.Source.Id].Status.Should().Be(CanonicalTagStatus.Active);
        definitions[seed.Source.Id].RedirectToId.Should().BeNull();
        definitions[seed.Source.Id].Revision.Should().Be(seed.Source.Revision + 1);
        definitions[seed.Target.Id].Status.Should().Be(CanonicalTagStatus.Active);
        definitions[seed.Target.Id].Revision.Should().Be(seed.Target.Revision + 1);
        var bindings = await db.CanonicalTagBindings.AsNoTracking().Where(row => row.DefinitionId == seed.Source.Id || row.DefinitionId == seed.Target.Id).ToArrayAsync();
        bindings.Should().HaveCount(6);
        bindings.Where(row => row.DefinitionId == seed.Source.Id && row.Status == "Active")
            .Select(row => row.ResourceId).Should().Equal("untouched");
        bindings.Where(row => row.DefinitionId == seed.Source.Id && row.Status == "Superseded")
            .Select(row => row.ResourceId).Should().BeEquivalentTo(new[] { "file-one", "memory-two" });
        bindings.Single(row => row.Id == seed.Existing.Id).Should().BeEquivalentTo(seed.Existing);
        bindings.Single(row => row.DefinitionId == seed.Target.Id && row.ResourceId == "file-one").Status.Should().Be("Active");
        bindings.Single(row => row.DefinitionId == seed.Target.Id && row.ResourceId == "target-only").Status.Should().Be("Active");
        var proposal = await db.CanonicalTagGovernanceProposals.AsNoTracking().SingleAsync(row => row.SourceDefinitionId == seed.Source.Id);
        proposal.Id.Should().Be(pending.Id);
        proposal.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Applied);
        proposal.TargetDefinitionId.Should().Be(seed.Target.Id);
        proposal.AppliedAt.Should().Be(applied.AppliedAt);
        (await db.CanonicalTagAliases.AnyAsync(alias => alias.DefinitionId == seed.Target.Id)).Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Malformed_review_and_confirmation_and_foreign_authority_leave_the_proposal_pending()
    {
        var seed = await SeedAsync();
        using var owner = await CreateClientAsync(seed.Owner, seed.Project);
        using var peer = await CreateClientAsync(seed.Peer, seed.Project);
        using var restricted = await CreateClientAsync(seed.Owner, seed.Project + "-outside");
        using var reader = await CreateClientAsync(seed.Owner, seed.Project, SecurityScopes.MemoryRead);
        var pending = await StageAsync(owner, seed);
        var request = Confirmation(await ReviewAsync(owner, seed, pending));

        using var duplicate = await owner.GetAsync(ReviewRoute(seed, pending.Id) + $"&targetId={seed.Target.Id:D}");
        await AssertFailureAsync(duplicate, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitConfirmation");
        using var emptyScope = await owner.PostAsJsonAsync("/api/canonical-tags/split/confirm", request);
        await AssertFailureAsync(emptyScope, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitConfirmation");
        using var badObservation = await owner.PostAsJsonAsync(ConfirmRoute(seed.Project), request with { ImpactSha256 = "invalid" });
        await AssertFailureAsync(badObservation, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitConfirmation");
        using var foreignReview = await peer.GetAsync(ReviewRoute(seed, pending.Id));
        await AssertFailureAsync(foreignReview, HttpStatusCode.NotFound);
        using var foreignConfirm = await peer.PostAsJsonAsync(ConfirmRoute(seed.Project), request);
        await AssertFailureAsync(foreignConfirm, HttpStatusCode.NotFound);
        using var deniedProject = await restricted.PostAsJsonAsync(ConfirmRoute(seed.Project), request);
        await AssertFailureAsync(deniedProject, HttpStatusCode.NotFound);
        using var missingScope = await reader.GetAsync(ReviewRoute(seed, pending.Id));
        missingScope.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertPendingStateAsync(seed, pending.Id);
    }

    [DockerRequiredFact]
    public async Task Historical_target_binding_blocks_the_whole_reviewed_split()
    {
        var seed = await SeedAsync(historicalTarget: true);
        using var owner = await CreateClientAsync(seed.Owner, seed.Project);
        var pending = await StageAsync(owner, seed);
        var reviewed = await ReviewAsync(owner, seed, pending);
        reviewed.BlockingHistoricalBindings.Should().Be(1);
        reviewed.ExistingTargetBindings.Should().Be(0);
        using var denied = await owner.PostAsJsonAsync(ConfirmRoute(seed.Project), Confirmation(reviewed));
        await AssertFailureAsync(denied, HttpStatusCode.Conflict, "CanonicalTagSplitTargetHistorical");
        await AssertPendingStateAsync(seed, pending.Id);
    }

    [DockerRequiredFact]
    public async Task Changing_a_reviewed_target_or_source_candidate_rejects_confirmation_without_partial_writes()
    {
        var seed = await SeedAsync();
        using var owner = await CreateClientAsync(seed.Owner, seed.Project);
        var pending = await StageAsync(owner, seed);
        var request = Confirmation(await ReviewAsync(owner, seed, pending));
        using (var scope = environment.GetFactory().Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var target = await db.CanonicalTagDefinitions.SingleAsync(row => row.Id == seed.Target.Id);
            target.Revision++;
            await db.SaveChangesAsync();
        }

        using var stale = await owner.PostAsJsonAsync(ConfirmRoute(seed.Project), request);
        await AssertConflictAsync(stale, "CanonicalTagSplitObservationChanged");
        request = Confirmation(await ReviewAsync(owner, seed, pending));

        using (var scope = environment.GetFactory().Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var binding = await db.CanonicalTagBindings.SingleAsync(row => row.DefinitionId == seed.Source.Id && row.ResourceId == "file-one");
            binding.Status = "Removed";
            await db.SaveChangesAsync();
        }

        using var changed = await owner.PostAsJsonAsync(ConfirmRoute(seed.Project), request);
        await AssertConflictAsync(changed, "CanonicalTagSplitProposalChanged", "CanonicalTagSplitCandidatesChanged", "CanonicalTagSplitObservationChanged");
        using var verification = environment.GetFactory().Services.CreateScope();
        var readback = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var proposal = await readback.CanonicalTagGovernanceProposals.AsNoTracking().SingleAsync(row => row.Id == pending.Id);
        proposal.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Pending);
        proposal.TargetDefinitionId.Should().BeNull();
        proposal.AppliedAt.Should().BeNull();
        var bindings = await readback.CanonicalTagBindings.AsNoTracking()
            .Where(row => row.DefinitionId == seed.Source.Id || row.DefinitionId == seed.Target.Id).ToArrayAsync();
        bindings.Should().HaveCount(5);
        bindings.Single(row => row.DefinitionId == seed.Source.Id && row.ResourceId == "file-one").Status.Should().Be("Removed");
        bindings.Single(row => row.DefinitionId == seed.Source.Id && row.ResourceId == "memory-two").Status.Should().Be("Active");
        bindings.Single(row => row.Id == seed.Existing.Id).Should().BeEquivalentTo(seed.Existing);
        var source = await readback.CanonicalTagDefinitions.AsNoTracking().SingleAsync(tag => tag.Id == seed.Source.Id);
        source.Revision.Should().Be(seed.Source.Revision);
        source.RedirectToId.Should().BeNull();
        var targetAfter = await readback.CanonicalTagDefinitions.AsNoTracking().SingleAsync(tag => tag.Id == seed.Target.Id);
        targetAfter.Revision.Should().Be(seed.Target.Revision + 1);
    }

    [DockerRequiredFact]
    public async Task Maximum_candidate_split_ignores_target_bindings_of_a_different_resource_type()
    {
        const int candidateLimit = 5_000;
        var seed = await SeedAsync();
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var additionalCandidates = Enumerable.Range(0, candidateLimit - 2)
            .Select(index => Binding(seed.Source, index % 2 == 0 ? "File" : "Knowledge", $"split-candidate-{index:D4}"))
            .ToArray();
        var crossTypeHistory = Binding(seed.Target, "Knowledge", "file-one");
        crossTypeHistory.Status = "Removed";
        var crossTypeActive = Binding(seed.Target, "File", "memory-two");
        db.CanonicalTagBindings.AddRange(additionalCandidates);
        db.CanonicalTagBindings.AddRange(additionalCandidates.Select(row => Binding(seed.Target, row.ResourceType, row.ResourceId)));
        db.CanonicalTagBindings.AddRange(crossTypeHistory, crossTypeActive);
        await db.SaveChangesAsync();

        var existingTargets = await db.CanonicalTagBindings.AsNoTracking().Where(row => row.DefinitionId == seed.Target.Id)
            .ToArrayAsync();
        var candidateIds = new[] { "file-one", "memory-two" }.Concat(additionalCandidates.Select(row => row.ResourceId)).ToArray();
        using var owner = await CreateClientAsync(seed.Owner, seed.Project);
        var pending = await StageAsync(owner, seed, candidateIds);
        var reviewed = await ReviewAsync(owner, seed, pending);

        reviewed.AffectedBindings.Should().Be(candidateLimit);
        reviewed.ExistingTargetBindings.Should().Be(candidateLimit - 1);
        reviewed.BlockingHistoricalBindings.Should().Be(0);
        reviewed.ImpactSha256.Should().HaveLength(64);

        var request = Confirmation(reviewed);
        using var confirmResponse = await owner.PostAsJsonAsync(ConfirmRoute(seed.Project), request);
        var applied = await ReadSuccessAsync<SplitReceipt>(confirmResponse);
        applied.Should().Be(new SplitReceipt(pending.Id, seed.Source.Id, seed.Target.Id,
            seed.Source.Revision + 1, seed.Target.Revision + 1, candidateLimit, applied.AppliedAt, false));
        applied.AppliedAt.Should().BeAfter(DateTimeOffset.UnixEpoch);

        using var replayResponse = await owner.PostAsJsonAsync(ConfirmRoute(seed.Project), request);
        var replay = await ReadSuccessAsync<SplitReceipt>(replayResponse);
        replay.Should().Be(applied with { Replayed = true });

        var sourceRows = await db.CanonicalTagBindings.AsNoTracking().Where(row => row.DefinitionId == seed.Source.Id).ToArrayAsync();
        sourceRows.Should().HaveCount(candidateLimit + 1);
        sourceRows.Where(row => row.Status == "Superseded").Select(row => row.ResourceId).Order()
            .Should().Equal(candidateIds.Order());
        var untouched = seed.Bindings.Single(row => row.DefinitionId == seed.Source.Id && row.ResourceId == "untouched");
        sourceRows.Single(row => row.Id == untouched.Id).Should().BeEquivalentTo(untouched);

        var targetRows = await db.CanonicalTagBindings.AsNoTracking().Where(row => row.DefinitionId == seed.Target.Id).ToArrayAsync();
        targetRows.Should().HaveCount(existingTargets.Length + 1);
        var existingTargetIds = existingTargets.Select(row => row.Id).ToHashSet();
        targetRows.Where(row => existingTargetIds.Contains(row.Id)).OrderBy(row => row.Id)
            .Should().BeEquivalentTo(existingTargets.OrderBy(row => row.Id), options => options.WithStrictOrdering());
        var moved = targetRows.Single(row => !existingTargetIds.Contains(row.Id));
        (moved.ResourceType, moved.ResourceId, moved.Status, moved.Source).Should().Be(("File", "file-one", "Active", "GovernanceSplit"));

        var proposal = await db.CanonicalTagGovernanceProposals.AsNoTracking().SingleAsync(row => row.SourceDefinitionId == seed.Source.Id);
        proposal.Id.Should().Be(pending.Id);
        proposal.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Applied);
        proposal.TargetDefinitionId.Should().Be(seed.Target.Id);
        proposal.AppliedAt.Should().Be(applied.AppliedAt);
    }

    private async Task<Fixture> SeedAsync(bool historicalTarget = false)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenantId = await db.TenantUsers.Where(user => user.Username == "contract-test-admin").Select(user => user.TenantId).SingleAsync();
        var identity = $"split-confirm-{Guid.NewGuid():N}";
        var project = $"{identity}/Team/One";
        var owner = new TenantUser { TenantId = tenantId, Username = identity, DisplayName = "Split owner", Role = TenantUserRole.Owner };
        var peer = new TenantUser { TenantId = tenantId, Username = $"peer-{identity}", DisplayName = "Split peer", Role = TenantUserRole.Admin };
        db.TenantUsers.AddRange(owner, peer);
        await db.SaveChangesAsync();

        var source = Definition(owner, project, "Source label", 3);
        var target = Definition(owner, project, "Target label", 7);
        db.CanonicalTagDefinitions.AddRange(source, target);
        await db.SaveChangesAsync();

        var existing = Binding(target, "Knowledge", "memory-two");
        existing.Status = historicalTarget ? "Removed" : "Active";
        db.CanonicalTagBindings.AddRange(existing, Binding(source, "File", "file-one"), Binding(source, "Knowledge", "memory-two"),
            Binding(source, "File", "untouched"), Binding(target, "Skill", "target-only"));
        await db.SaveChangesAsync();

        var bindings = await db.CanonicalTagBindings.AsNoTracking().Where(row => row.DefinitionId == source.Id || row.DefinitionId == target.Id).ToArrayAsync();
        return new(project, owner, peer, source, target, bindings.Single(row => row.Id == existing.Id), bindings);
    }

    private async Task<HttpClient> CreateClientAsync(TenantUser actor, string project, string scopeName = SecurityScopes.SecurityManage)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var token = await security.CreateTokenAsync(new(actor.TenantId, actor.Id, "Synthetic split confirmation fixture",
            Scopes: [scopeName], AllowedProjectIds: [project]), default);
        var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        return client;
    }

    private async Task AssertPendingStateAsync(Fixture seed, Guid proposalId)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var proposal = await db.CanonicalTagGovernanceProposals.AsNoTracking().SingleAsync(row => row.SourceDefinitionId == seed.Source.Id);
        proposal.Id.Should().Be(proposalId);
        proposal.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Pending);
        proposal.AppliedAt.Should().BeNull();
        proposal.TargetDefinitionId.Should().BeNull();
        var bindings = await db.CanonicalTagBindings.AsNoTracking().Where(row => row.DefinitionId == seed.Source.Id || row.DefinitionId == seed.Target.Id).ToArrayAsync();
        bindings.Should().BeEquivalentTo(seed.Bindings);
        var definitions = await db.CanonicalTagDefinitions.AsNoTracking().Where(row => row.Id == seed.Source.Id || row.Id == seed.Target.Id)
            .ToDictionaryAsync(row => row.Id);
        definitions[seed.Source.Id].Revision.Should().Be(seed.Source.Revision);
        definitions[seed.Target.Id].Revision.Should().Be(seed.Target.Revision);
    }

    private static async Task<PendingProposal> StageAsync(HttpClient client, Fixture seed, string[]? candidateIds = null)
    {
        using var response = await client.PostAsJsonAsync($"/api/canonical-tags/split-preview?projectId={Uri.EscapeDataString(seed.Project)}",
            new { SourceId = seed.Source.Id, CandidateResourceIds = candidateIds ?? ["file-one", "memory-two"] });
        return new((await ReadSuccessAsync<StagedSplit>(response)).ProposalId);
    }

    private static async Task<SplitReview> ReviewAsync(HttpClient client, Fixture seed, PendingProposal pending)
    {
        using var response = await client.GetAsync(ReviewRoute(seed, pending.Id));
        return await ReadSuccessAsync<SplitReview>(response);
    }

    private static async Task<T> ReadSuccessAsync<T>(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (response.Headers.CacheControl?.NoStore ?? false).Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<T>();
        Assert.NotNull(result);
        return result;
    }

    private static async Task AssertConflictAsync(HttpResponseMessage response, params string[] codes)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (response.Headers.CacheControl?.NoStore ?? false).Should().BeTrue();
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.EnumerateObject().Select(property => property.Name).Should().Equal("code");
        payload.GetProperty("code").GetString().Should().BeOneOf(codes);
    }

    private static async Task AssertFailureAsync(HttpResponseMessage response, HttpStatusCode status, string? code = null)
    {
        response.StatusCode.Should().Be(status);
        (response.Headers.CacheControl?.NoStore ?? false).Should().BeTrue();
        if (code is null)
        {
            (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
            return;
        }

        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.EnumerateObject().Select(property => property.Name).Should().Equal("code");
        payload.GetProperty("code").GetString().Should().Be(code);
    }

    private static SplitConfirmation Confirmation(SplitReview review)
        => new(review.ProposalId, review.TargetId, review.SourceRevision, review.TargetRevision, review.ImpactSha256);

    private static string ReviewRoute(Fixture seed, Guid proposalId)
        => $"/api/canonical-tags/split-review?projectId={Uri.EscapeDataString(seed.Project)}&proposalId={proposalId:D}&targetId={seed.Target.Id:D}";

    private static string ConfirmRoute(string project) => $"/api/canonical-tags/split/confirm?projectId={Uri.EscapeDataString(project)}";

    private static CanonicalTagDefinition Definition(TenantUser owner, string project, string name, long revision) => new()
    {
        TenantId = owner.TenantId,
        OwnerUserId = owner.Id,
        ProjectId = project,
        CanonicalName = name,
        NormalizedName = CanonicalTagResolver.NormalizeTag(name),
        Status = CanonicalTagStatus.Active,
        Revision = revision,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static CanonicalTagBinding Binding(CanonicalTagDefinition definition, string type, string resourceId) => new()
    {
        TenantId = definition.TenantId,
        OwnerUserId = definition.OwnerUserId,
        DefinitionId = definition.Id,
        ProjectId = definition.ProjectId,
        ResourceType = type,
        ResourceId = resourceId,
        Status = "Active",
        CreatedAt = DateTimeOffset.UtcNow
    };

    private sealed record Fixture(string Project, TenantUser Owner, TenantUser Peer, CanonicalTagDefinition Source, CanonicalTagDefinition Target,
        CanonicalTagBinding Existing, CanonicalTagBinding[] Bindings);
    private sealed record StagedSplit(Guid ProposalId);
    private sealed record PendingProposal(Guid Id);
    private sealed record SplitConfirmation(Guid ProposalId, Guid TargetId, long SourceRevision, long TargetRevision, string ImpactSha256);
    private sealed record SplitReview(Guid ProposalId, Guid SourceId, Guid TargetId, long SourceRevision, long TargetRevision,
        int AffectedBindings, int ExistingTargetBindings, int BlockingHistoricalBindings, string ImpactSha256);
    private sealed record SplitReceipt(Guid ProposalId, Guid SourceId, Guid TargetId, long SourceRevision, long TargetRevision,
        int MovedBindings, DateTimeOffset AppliedAt, bool Replayed);

    private sealed class DockerRequiredFactAttribute : FactAttribute
    {
        public DockerRequiredFactAttribute()
        {
            if (!DockerTestGate.Current.IsAvailable) Skip = DockerTestGate.Current.Reason;
        }
    }
}

public sealed class CanonicalTagSplitConfirmationClassificationTests
{
    [Theory]
    [InlineData("GET", "/api/canonical-tags/split-review", "governance-read")]
    [InlineData("POST", "/api/canonical-tags/split/confirm", "governance-write")]
    public void Split_review_is_a_governance_read_and_confirmation_is_a_governance_write(string method, string template, string family)
    {
        ArrivalRequestClassification.ForHttp(method, template, 128).Family.Should().Be(family);
    }
}
