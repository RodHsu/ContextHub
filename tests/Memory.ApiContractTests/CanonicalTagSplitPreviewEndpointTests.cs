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

public sealed class CanonicalTagSplitPreviewEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Parallel_previews_with_a_literal_slash_return_one_pending_proposal_and_leave_bindings_unchanged()
    {
        var seed = await SeedAsync(useSlashProject: true);
        using var first = await CreateClientAsync(seed.Owner, seed.Project, SecurityScopes.SecurityManage);
        using var second = await CreateClientAsync(seed.Owner, seed.Project, SecurityScopes.SecurityManage);

        var route = QueryRoute(seed.Project);
        var firstRequest = new SplitRequest(seed.Source.Id, ["file-one", " memory-two ", "file-one"]);
        var secondRequest = new SplitRequest(seed.Source.Id, ["memory-two", "file-one"]);
        var responses = await Task.WhenAll(first.PostAsJsonAsync(route, firstRequest), second.PostAsJsonAsync(route, secondRequest));
        using var left = responses[0];
        using var right = responses[1];
        var previews = new[] { await ReadPreviewAsync(left), await ReadPreviewAsync(right) };
        var created = previews.Single(preview => !preview.Replayed);
        var replay = previews.Single(preview => preview.Replayed);

        created.SourceId.Should().Be(seed.Source.Id);
        created.SourceRevision.Should().Be(seed.Source.Revision);
        created.ProposalId.Should().NotBeEmpty();
        created.TotalBindings.Should().Be(4);
        created.CandidateResourceIds.Should().BeEquivalentTo(new[] { "file-one", "memory-two" });
        replay.SourceId.Should().Be(created.SourceId);
        replay.SourceRevision.Should().Be(created.SourceRevision);
        replay.ProposalId.Should().Be(created.ProposalId);
        replay.TotalBindings.Should().Be(created.TotalBindings);
        replay.CandidateResourceIds.Should().Equal(created.CandidateResourceIds);

        await AssertPendingProposalAsync(seed, created);
        await AssertTagStateUnchangedAsync(seed);
    }

    [DockerRequiredFact]
    public async Task Malformed_or_unauthorized_requests_cannot_create_a_split_proposal()
    {
        var seed = await SeedAsync();
        using var owner = await CreateClientAsync(seed.Owner, seed.Project, SecurityScopes.SecurityManage);
        using var restrictedOwner = await CreateClientAsync(seed.Owner, seed.OtherProject, SecurityScopes.SecurityManage);
        using var peer = await CreateClientAsync(seed.PeerAdmin, seed.Project, SecurityScopes.SecurityManage);
        using var reader = await CreateClientAsync(seed.Owner, seed.Project, SecurityScopes.MemoryRead);
        using var foreignOwner = await CreateClientAsync(seed.ForeignOwner, seed.Project, SecurityScopes.SecurityManage);
        var route = LegacyRoute(seed.Project);
        var request = new SplitRequest(seed.Source.Id, ["file-one"]);

        using var missingProject = await owner.PostAsJsonAsync("/api/canonical-tags/split-preview", request);
        await AssertFailureAsync(missingProject, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitPreview");
        using var duplicateProject = await owner.PostAsJsonAsync($"{QueryRoute(seed.Project)}&projectId={seed.OtherProject}", request);
        await AssertFailureAsync(duplicateProject, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitPreview");
        using var defaultProject = await owner.PostAsJsonAsync(LegacyRoute("default"), request);
        await AssertFailureAsync(defaultProject, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitPreview");
        using var emptySource = await owner.PostAsJsonAsync(route, request with { SourceId = Guid.Empty });
        await AssertFailureAsync(emptySource, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitPreview");
        using var nullCandidates = await owner.PostAsJsonAsync(route, request with { CandidateResourceIds = null });
        await AssertFailureAsync(nullCandidates, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitPreview");
        using var blankCandidate = await owner.PostAsJsonAsync(route, request with { CandidateResourceIds = ["file-one", " "] });
        await AssertFailureAsync(blankCandidate, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitPreview");
        using var controlCandidate = await owner.PostAsJsonAsync(route, request with { CandidateResourceIds = ["file\none"] });
        await AssertFailureAsync(controlCandidate, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitPreview");
        using var oversizedCandidate = await owner.PostAsJsonAsync(route, request with { CandidateResourceIds = [new string('a', 513)] });
        await AssertFailureAsync(oversizedCandidate, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitPreview");
        using var oversizedRequest = await owner.PostAsJsonAsync(route, request with { CandidateResourceIds = Enumerable.Repeat("file-one", 5001).ToArray() });
        await AssertFailureAsync(oversizedRequest, HttpStatusCode.BadRequest, "InvalidCanonicalTagSplitPreview");

        using var forbidden = await reader.PostAsJsonAsync(route, request);
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var deniedProject = await restrictedOwner.PostAsJsonAsync(route, request);
        await AssertFailureAsync(deniedProject, HttpStatusCode.NotFound);
        using var wrongOwner = await peer.PostAsJsonAsync(route, request);
        await AssertFailureAsync(wrongOwner, HttpStatusCode.NotFound);
        using var wrongTenant = await foreignOwner.PostAsJsonAsync(route, request);
        await AssertFailureAsync(wrongTenant, HttpStatusCode.NotFound);

        await AssertNoProposalAsync(seed);
        await AssertTagStateUnchangedAsync(seed);
    }

    [DockerRequiredFact]
    public async Task Invalid_candidate_bindings_are_indistinguishable_and_legacy_path_still_returns_a_proposal_for_eligible_bindings()
    {
        var seed = await SeedAsync();
        using var client = await CreateClientAsync(seed.Owner, seed.Project, SecurityScopes.SecurityManage);
        var route = LegacyRoute(seed.Project);
        using var deprecated = await client.PostAsJsonAsync(route, new SplitRequest(seed.Deprecated.Id, ["file-one"]));
        await AssertFailureAsync(deprecated, HttpStatusCode.Conflict, "CanonicalTagSplitInactive");

        foreach (var id in new[] { "off-source", "historical", "ambiguous", "owner-mismatch", "project-mismatch", "missing" })
        {
            using var response = await client.PostAsJsonAsync(route, new SplitRequest(seed.Source.Id, ["file-one", id]));
            await AssertFailureAsync(response, HttpStatusCode.Conflict, "CanonicalTagSplitCandidatesChanged");
        }

        await AssertNoProposalAsync(seed);
        await AssertTagStateUnchangedAsync(seed);

        using var accepted = await client.PostAsJsonAsync(route, new SplitRequest(seed.Source.Id, ["file-one"]));
        var preview = await ReadPreviewAsync(accepted);
        preview.SourceId.Should().Be(seed.Source.Id);
        preview.SourceRevision.Should().Be(seed.Source.Revision);
        preview.TotalBindings.Should().Be(4);
        preview.CandidateResourceIds.Should().Equal("file-one");
        preview.Replayed.Should().BeFalse();
        await AssertPendingProposalAsync(seed, preview);
        await AssertTagStateUnchangedAsync(seed);
    }

    private async Task<HttpClient> CreateClientAsync(TenantUser actor, string project, string scopeName)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var token = await security.CreateTokenAsync(new(actor.TenantId, actor.Id, "Synthetic tag split fixture",
            Scopes: [scopeName], AllowedProjectIds: [project]), default);
        var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        return client;
    }

    private async Task<Fixture> SeedAsync(bool useSlashProject = false)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenantId = await db.TenantUsers.Where(user => user.Username == "contract-test-admin").Select(user => user.TenantId).SingleAsync();
        var fixtureId = $"tag-split-{Guid.NewGuid():N}";
        var project = useSlashProject ? $"{fixtureId}/Team/One" : fixtureId;
        var otherProject = $"{fixtureId}-outside";
        var owner = new TenantUser { TenantId = tenantId, Username = fixtureId, DisplayName = "Tag owner", Role = TenantUserRole.Owner };
        var peerAdmin = new TenantUser { TenantId = tenantId, Username = $"peer-{fixtureId}", DisplayName = "Peer administrator", Role = TenantUserRole.Admin };
        var foreignTenant = new Tenant { Slug = $"foreign-{fixtureId}", DisplayName = "Foreign split fixture" };
        var foreignOwner = new TenantUser
        {
            Tenant = foreignTenant,
            Username = $"foreign-{fixtureId}",
            DisplayName = "Foreign tag owner",
            Role = TenantUserRole.Owner
        };
        db.Tenants.Add(foreignTenant);
        db.TenantUsers.AddRange(owner, peerAdmin, foreignOwner);
        await db.SaveChangesAsync();

        var source = Definition(owner, project, "Active source label", CanonicalTagStatus.Active);
        var other = Definition(owner, project, "Other label", CanonicalTagStatus.Active);
        var deprecated = Definition(owner, project, "Deprecated source label", CanonicalTagStatus.Deprecated);
        db.CanonicalTagDefinitions.AddRange(source, other, deprecated);
        await db.SaveChangesAsync();

        db.CanonicalTagBindings.AddRange(
            Binding(owner, source, project, "File", "file-one"),
            Binding(owner, source, project, "Knowledge", "memory-two"),
            Binding(owner, source, project, "File", "ambiguous"),
            Binding(owner, source, project, "Skill", "ambiguous"),
            Binding(owner, source, project, "File", "historical", "Removed"),
            Binding(owner, other, project, "File", "off-source"),
            Binding(peerAdmin, source, project, "File", "owner-mismatch"),
            Binding(owner, source, otherProject, "File", "project-mismatch"));
        await db.SaveChangesAsync();

        var definitions = new[] { source.Id, other.Id, deprecated.Id };
        var committedDefinitions = await db.CanonicalTagDefinitions.AsNoTracking().Where(row => definitions.Contains(row.Id)).ToArrayAsync();
        var committedBindings = await db.CanonicalTagBindings.AsNoTracking().Where(row => definitions.Contains(row.DefinitionId)).ToArrayAsync();
        return new(project, otherProject, owner, peerAdmin, foreignOwner, source, deprecated, committedDefinitions, committedBindings);
    }

    private async Task AssertPendingProposalAsync(Fixture seed, SplitPreview preview)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var proposal = await db.CanonicalTagGovernanceProposals.AsNoTracking().SingleAsync(row => row.SourceDefinitionId == seed.Source.Id);
        proposal.Id.Should().Be(preview.ProposalId);
        proposal.OwnerUserId.Should().Be(seed.Owner.Id);
        proposal.TenantId.Should().Be(seed.Owner.TenantId);
        ProjectContext.Matches(proposal.ProjectId, seed.Project).Should().BeTrue();
        proposal.Kind.Should().Be(CanonicalTagGovernanceProposalKind.Split);
        proposal.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Pending);
        proposal.AppliedAt.Should().BeNull();
        proposal.TargetDefinitionId.Should().BeNull();
        proposal.AffectedBindingCount.Should().Be(preview.CandidateResourceIds.Length);
        JsonSerializer.Deserialize<string[]>(proposal.CandidateResourceIdsJson).Should().Equal(preview.CandidateResourceIds);
    }

    private async Task AssertNoProposalAsync(Fixture seed)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var definitionIds = seed.Definitions.Select(row => row.Id).ToArray();
        (await db.CanonicalTagGovernanceProposals.AnyAsync(row => definitionIds.Contains(row.SourceDefinitionId))).Should().BeFalse();
    }

    private async Task AssertTagStateUnchangedAsync(Fixture seed)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var definitionIds = seed.Definitions.Select(row => row.Id).ToArray();
        var definitions = await db.CanonicalTagDefinitions.AsNoTracking().Where(row => definitionIds.Contains(row.Id)).ToArrayAsync();
        definitions.Should().BeEquivalentTo(seed.Definitions);
        var bindings = await db.CanonicalTagBindings.AsNoTracking().Where(row => definitionIds.Contains(row.DefinitionId)).ToArrayAsync();
        bindings.Should().BeEquivalentTo(seed.Bindings);
    }

    private static async Task<SplitPreview> ReadPreviewAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (response.Headers.CacheControl?.NoStore ?? false).Should().BeTrue();
        var preview = await response.Content.ReadFromJsonAsync<SplitPreview>();
        Assert.NotNull(preview);
        return preview;
    }

    private static async Task AssertFailureAsync(HttpResponseMessage response, HttpStatusCode expected, string? code = null)
    {
        response.StatusCode.Should().Be(expected);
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

    private static string LegacyRoute(string project) => $"/api/canonical-tags/{Uri.EscapeDataString(project)}/split-preview";
    private static string QueryRoute(string project) => $"/api/canonical-tags/split-preview?projectId={Uri.EscapeDataString(project)}";

    private static CanonicalTagDefinition Definition(TenantUser owner, string project, string name, CanonicalTagStatus status) => new()
    {
        TenantId = owner.TenantId,
        OwnerUserId = owner.Id,
        ProjectId = project,
        CanonicalName = name,
        NormalizedName = CanonicalTagResolver.NormalizeTag(name),
        Status = status,
        Revision = 7,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static CanonicalTagBinding Binding(TenantUser owner, CanonicalTagDefinition tag, string project, string type, string id, string status = "Active") => new()
    {
        TenantId = owner.TenantId,
        OwnerUserId = owner.Id,
        DefinitionId = tag.Id,
        ProjectId = project,
        ResourceType = type,
        ResourceId = id,
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private sealed record SplitRequest(Guid SourceId, string[]? CandidateResourceIds);
    private sealed record SplitPreview(Guid SourceId, string[] CandidateResourceIds, int TotalBindings, Guid ProposalId, long SourceRevision, bool Replayed);
    private sealed record Fixture(string Project, string OtherProject, TenantUser Owner, TenantUser PeerAdmin, TenantUser ForeignOwner,
        CanonicalTagDefinition Source, CanonicalTagDefinition Deprecated, CanonicalTagDefinition[] Definitions, CanonicalTagBinding[] Bindings);

    private sealed class DockerRequiredFactAttribute : FactAttribute
    {
        public DockerRequiredFactAttribute()
        {
            if (!DockerTestGate.Current.IsAvailable) Skip = DockerTestGate.Current.Reason;
        }
    }
}

public sealed class CanonicalTagSplitPreviewClassificationTests
{
    [Theory]
    [InlineData("/api/canonical-tags/{projectId}/split-preview")]
    [InlineData("/api/canonical-tags/split-preview")]
    public void Split_preview_routes_are_governance_writes(string template)
    {
        ArrivalRequestClassification.ForHttp("POST", template, 128).Family.Should().Be("governance-write");
    }
}
