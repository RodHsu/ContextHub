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

public sealed class CanonicalTagLifecycleEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Concurrent_administrator_rename_preserves_the_peer_owners_alias_and_binding_once()
    {
        var seed = await SeedAsync(useSlashProject: true);
        using var first = await CreateClientAsync(seed.Admin, seed.Project, SecurityScopes.SecurityManage);
        using var second = await CreateClientAsync(seed.Admin, seed.Project, SecurityScopes.SecurityManage);
        var projectSpelling = seed.Project.ToUpperInvariant();
        var route = $"/api/canonical-tags/lifecycle?projectId={Uri.EscapeDataString(projectSpelling)}&includeReceipt=true";
        const string newName = "Verified release records";
        var review = await ReadPreviewAsync(first, projectSpelling, seed.Source);
        review.Should().Be(new LifecyclePreview(seed.Source.Id, projectSpelling, seed.Source.CanonicalName, seed.Source.Revision, 1));
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var observed = await db.CanonicalTagDefinitions.AsNoTracking().SingleAsync(tag => tag.Id == seed.Source.Id);
        observed.Revision.Should().Be(seed.Source.Revision);
        observed.CanonicalName.Should().Be(seed.Source.CanonicalName);
        (await db.CanonicalTagAliases.AnyAsync(row => row.DefinitionId == seed.Source.Id)).Should().BeFalse();
        (await db.CanonicalTagGovernanceProposals.AnyAsync(row => row.SourceDefinitionId == seed.Source.Id)).Should().BeFalse();
        await AssertBindingUnchangedAsync(db, seed.Binding);

        var request = Confirm(Rename(seed.Source, newName), review.ActiveBindingCount);

        var responses = await Task.WhenAll(
            first.PostAsJsonAsync(route, request),
            second.PostAsJsonAsync(route, request));
        using var applied = responses.Single(response => response.StatusCode == HttpStatusCode.OK);
        using var stale = responses.Single(response => response.StatusCode == HttpStatusCode.Conflict);
        AssertNoStore(applied);
        await AssertFailureAsync(stale, HttpStatusCode.Conflict, "StaleReadVersion");
        var receipt = await ReadReceiptAsync(applied);
        receipt.Should().Be(new LifecycleReceipt(receipt.AuditId, seed.Source.Id, projectSpelling, newName,
            CanonicalTagStatus.Active, seed.Source.Revision + 1));

        var definition = await db.CanonicalTagDefinitions.AsNoTracking().SingleAsync(tag => tag.Id == seed.Source.Id);
        definition.CanonicalName.Should().Be(newName);
        definition.NormalizedName.Should().Be(CanonicalTagResolver.NormalizeTag(newName));
        definition.OwnerUserId.Should().Be(seed.ResourceOwner.Id);
        definition.Revision.Should().Be(receipt.Revision);
        var alias = await db.CanonicalTagAliases.AsNoTracking().SingleAsync(row => row.DefinitionId == seed.Source.Id);
        alias.Alias.Should().Be(seed.Source.CanonicalName);
        alias.NormalizedAlias.Should().Be(seed.Source.NormalizedName);
        alias.TenantId.Should().Be(seed.Admin.TenantId);
        alias.OwnerUserId.Should().Be(seed.ResourceOwner.Id);
        ProjectContext.Matches(alias.ProjectId, seed.Project).Should().BeTrue();
        await AssertBindingUnchangedAsync(db, seed.Binding);
        await AssertAppliedAuditAsync(db, seed, receipt, CanonicalTagGovernanceProposalKind.Rename, newName);

        using var member = await CreateClientAsync(seed.ResourceOwner, seed.Project, SecurityScopes.MemoryRead);
        var ownerRegistry = $"/api/canonical-tags/registry?projectId={Uri.EscapeDataString(seed.Project)}&search={Uri.EscapeDataString(seed.Source.CanonicalName)}";
        var page = await member.GetFromJsonAsync<CanonicalTagRegistryPage>(ownerRegistry);
        var renamed = page!.Items.Should().ContainSingle().Subject;
        renamed.DefinitionId.Should().Be(seed.Source.Id);
        renamed.Name.Should().Be(newName);
        renamed.Aliases.Should().ContainSingle().Which.Should().Be(seed.Source.CanonicalName);
    }

    [DockerRequiredFact]
    public async Task Invalid_inaccessible_and_conflicting_lifecycle_requests_leave_the_registry_unchanged()
    {
        var seed = await SeedAsync();
        var outsideProject = seed.Project + "-outside";
        using var client = await CreateClientAsync(seed.Admin, seed.Project, SecurityScopes.SecurityManage);
        using var readOnly = await CreateClientAsync(seed.Admin, seed.Project, SecurityScopes.MemoryRead);
        using var foreignTenant = await CreateClientAsync(seed.ForeignAdmin, seed.Project, SecurityScopes.SecurityManage);
        var request = Rename(seed.Source, "Unique replacement");

        using var invalidProject = await client.PostAsJsonAsync(Route("default"), request);
        await AssertFailureAsync(invalidProject, HttpStatusCode.BadRequest, "InvalidCanonicalTagLifecycle");
        using var invalidName = await client.PostAsJsonAsync(Route(seed.Project), request with { Value = "  " });
        await AssertFailureAsync(invalidName, HttpStatusCode.BadRequest, "InvalidCanonicalTagLifecycle");
        var ambiguousRoute = $"/api/canonical-tags/lifecycle?projectId={seed.Project}&projectId={outsideProject}&includeReceipt=true";
        using var ambiguousProject = await client.PostAsJsonAsync(ambiguousRoute, request);
        await AssertFailureAsync(ambiguousProject, HttpStatusCode.BadRequest, "InvalidCanonicalTagLifecycle");
        using var inaccessibleProject = await client.PostAsJsonAsync(Route(outsideProject), request);
        await AssertFailureAsync(inaccessibleProject, HttpStatusCode.NotFound);
        using var inaccessibleDefinition = await client.PostAsJsonAsync(Route(seed.Project), request with { DefinitionId = seed.Outside.Id });
        await AssertFailureAsync(inaccessibleDefinition, HttpStatusCode.NotFound);
        using var inaccessibleTenant = await foreignTenant.PostAsJsonAsync(Route(seed.Project), request);
        await AssertFailureAsync(inaccessibleTenant, HttpStatusCode.NotFound);
        using var forbidden = await readOnly.PostAsJsonAsync(Route(seed.Project), request);
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var forbiddenPreview = await readOnly.GetAsync(PreviewRoute(seed.Project, seed.Source));
        forbiddenPreview.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var canonicalCollision = await client.PostAsJsonAsync(Route(seed.Project), request with { Value = "EXISTING__topic" });
        await AssertFailureAsync(canonicalCollision, HttpStatusCode.Conflict, "CanonicalTagNameConflict");
        using var aliasCollision = await client.PostAsJsonAsync(Route(seed.Project), request with { Value = "EXISTING__alias" });
        await AssertFailureAsync(aliasCollision, HttpStatusCode.Conflict, "CanonicalTagNameConflict");

        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var originalImpact = await ReadPreviewAsync(client, seed.Project, seed.Source);
        originalImpact.ActiveBindingCount.Should().Be(1);
        var concurrentBinding = new CanonicalTagBinding
        {
            TenantId = seed.ResourceOwner.TenantId,
            OwnerUserId = seed.ResourceOwner.Id,
            DefinitionId = seed.Source.Id,
            ProjectId = seed.Project,
            ResourceType = "File",
            ResourceId = Guid.NewGuid().ToString("D"),
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.CanonicalTagBindings.Add(concurrentBinding);
        await db.SaveChangesAsync();
        using var changedImpact = await client.PostAsJsonAsync(Route(seed.Project), Confirm(request, originalImpact.ActiveBindingCount));
        await AssertFailureAsync(changedImpact, HttpStatusCode.Conflict, "CanonicalTagImpactChanged");
        var currentImpact = await ReadPreviewAsync(client, seed.Project, seed.Source);
        currentImpact.Should().Be(originalImpact with { ActiveBindingCount = 2 });

        Guid[] definitionIds = [seed.Source.Id, seed.Collision.Id, seed.Outside.Id];
        var actual = await db.CanonicalTagDefinitions.AsNoTracking().Where(row => definitionIds.Contains(row.Id))
            .ToDictionaryAsync(row => row.Id);
        foreach (var expected in new[] { seed.Source, seed.Collision, seed.Outside })
        {
            var row = actual[expected.Id];
            row.CanonicalName.Should().Be(expected.CanonicalName);
            row.NormalizedName.Should().Be(expected.NormalizedName);
            row.Revision.Should().Be(expected.Revision);
            row.Status.Should().Be(CanonicalTagStatus.Active);
        }
        (await db.CanonicalTagAliases.AsNoTracking().Where(row => definitionIds.Contains(row.DefinitionId))
            .Select(row => row.Id).ToArrayAsync()).Should().Equal(seed.ExistingAliasId);
        (await db.CanonicalTagGovernanceProposals.AnyAsync(row => definitionIds.Contains(row.SourceDefinitionId))).Should().BeFalse();
        await AssertBindingUnchangedAsync(db, seed.Binding);
    }

    [DockerRequiredFact]
    public async Task Deprecation_returns_a_durable_audit_and_legacy_calls_still_return_no_content()
    {
        var seed = await SeedAsync();
        using var client = await CreateClientAsync(seed.Admin, seed.Project, SecurityScopes.SecurityManage);
        var request = new CanonicalTagLifecycleRequest(seed.Source.Id, CanonicalTagGovernanceProposalKind.Deprecate, string.Empty, seed.Source.Revision);
        var review = await ReadPreviewAsync(client, seed.Project, seed.Source);
        review.ActiveBindingCount.Should().Be(1);
        using var applied = await client.PostAsJsonAsync(Route(seed.Project), Confirm(request, review.ActiveBindingCount));
        applied.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStore(applied);
        var receipt = await ReadReceiptAsync(applied);
        receipt.Should().Be(new LifecycleReceipt(receipt.AuditId, seed.Source.Id, seed.Project, seed.Source.CanonicalName,
            CanonicalTagStatus.Deprecated, seed.Source.Revision + 1));

        using var stale = await client.PostAsJsonAsync(Route(seed.Project), request);
        await AssertFailureAsync(stale, HttpStatusCode.Conflict, "StaleReadVersion");
        using var deprecated = await client.PostAsJsonAsync(Route(seed.Project), request with { ExpectedRevision = receipt.Revision });
        await AssertFailureAsync(deprecated, HttpStatusCode.Conflict, "CanonicalTagNotActive");
        using var legacy = await client.PostAsJsonAsync(Route(seed.Collision.ProjectId, includeReceipt: false), Rename(seed.Collision, "Legacy client rename"));
        legacy.StatusCode.Should().Be(HttpStatusCode.NoContent);
        AssertNoStore(legacy);
        (await legacy.Content.ReadAsStringAsync()).Should().BeEmpty();

        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var definition = await db.CanonicalTagDefinitions.AsNoTracking().SingleAsync(tag => tag.Id == seed.Source.Id);
        definition.Status.Should().Be(CanonicalTagStatus.Deprecated);
        definition.Revision.Should().Be(receipt.Revision);
        definition.CanonicalName.Should().Be(seed.Source.CanonicalName);
        (await db.CanonicalTagAliases.AnyAsync(row => row.DefinitionId == seed.Source.Id)).Should().BeFalse();
        await AssertBindingUnchangedAsync(db, seed.Binding);
        await AssertAppliedAuditAsync(db, seed, receipt, CanonicalTagGovernanceProposalKind.Deprecate, "Deprecated");
        var legacyAudit = await db.CanonicalTagGovernanceProposals.AsNoTracking()
            .SingleAsync(row => row.SourceDefinitionId == seed.Collision.Id);
        legacyAudit.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Applied);
        legacyAudit.ProposedValue.Should().Be("Legacy client rename");
    }

    private static CanonicalTagLifecycleRequest Rename(CanonicalTagDefinition source, string name)
        => new(source.Id, CanonicalTagGovernanceProposalKind.Rename, name, source.Revision);

    private static string Route(string project, bool includeReceipt = true)
        => $"/api/canonical-tags/{Uri.EscapeDataString(project)}/lifecycle{(includeReceipt ? "?includeReceipt=true" : string.Empty)}";

    private static string PreviewRoute(string project, CanonicalTagDefinition definition)
        => $"/api/canonical-tags/lifecycle-preview?projectId={Uri.EscapeDataString(project)}&definitionId={definition.Id:D}&expectedRevision={definition.Revision}";

    private static object Confirm(CanonicalTagLifecycleRequest request, int activeBindingCount)
        => new { request.DefinitionId, request.Kind, request.Value, request.ExpectedRevision, ExpectedActiveBindings = activeBindingCount };

    private static async Task<LifecyclePreview> ReadPreviewAsync(HttpClient client, string project, CanonicalTagDefinition definition)
    {
        using var response = await client.GetAsync(PreviewRoute(project, definition));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStore(response);
        var preview = await response.Content.ReadFromJsonAsync<LifecyclePreview>();
        Assert.NotNull(preview);
        return preview;
    }

    private static async Task<LifecycleReceipt> ReadReceiptAsync(HttpResponseMessage response)
    {
        var receipt = await response.Content.ReadFromJsonAsync<LifecycleReceipt>();
        Assert.NotNull(receipt);
        receipt.AuditId.Should().NotBeEmpty();
        return receipt;
    }

    private static async Task AssertFailureAsync(HttpResponseMessage response, HttpStatusCode expected, string? code = null)
    {
        response.StatusCode.Should().Be(expected);
        AssertNoStore(response);
        if (code is null)
        {
            (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
            return;
        }

        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("code").GetString().Should().Be(code);
    }

    private static void AssertNoStore(HttpResponseMessage response)
        => (response.Headers.CacheControl?.NoStore ?? false).Should().BeTrue();

    private static async Task AssertBindingUnchangedAsync(MemoryDbContext db, CanonicalTagBinding expected)
    {
        var binding = await db.CanonicalTagBindings.AsNoTracking().SingleAsync(row => row.Id == expected.Id);
        binding.Should().BeEquivalentTo(expected);
    }

    private static async Task AssertAppliedAuditAsync(MemoryDbContext db, Fixture seed, LifecycleReceipt receipt,
        CanonicalTagGovernanceProposalKind kind, string proposedValue)
    {
        var audit = await db.CanonicalTagGovernanceProposals.AsNoTracking().SingleAsync(row => row.SourceDefinitionId == seed.Source.Id);
        audit.Id.Should().Be(receipt.AuditId);
        audit.Kind.Should().Be(kind);
        audit.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Applied);
        audit.TenantId.Should().Be(seed.Admin.TenantId);
        audit.OwnerUserId.Should().Be(seed.Admin.Id);
        ProjectContext.Matches(audit.ProjectId, seed.Project).Should().BeTrue();
        audit.AffectedBindingCount.Should().Be(1);
        audit.ProposedValue.Should().Be(proposedValue);
        audit.AppliedAt.Should().NotBeNull();
    }

    private async Task<HttpClient> CreateClientAsync(TenantUser actor, string project, params string[] scopes)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var token = await security.CreateTokenAsync(new(actor.TenantId, actor.Id, "Canonical tag lifecycle fixture",
            Scopes: scopes, AllowedProjectIds: [project]), default);
        var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        return client;
    }

    private async Task<Fixture> SeedAsync(bool useSlashProject = false)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var admin = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
        var fixtureId = $"tag-lifecycle-{Guid.NewGuid():N}";
        var project = useSlashProject ? $"{fixtureId}/Team/One" : fixtureId;
        var owner = new TenantUser { TenantId = admin.TenantId, Username = fixtureId, DisplayName = "Tag owner", Role = TenantUserRole.Member };
        var foreignTenant = new Tenant { Slug = $"foreign-{fixtureId}", DisplayName = "Foreign lifecycle fixture" };
        var foreignAdmin = new TenantUser
        {
            Tenant = foreignTenant,
            Username = $"foreign-{fixtureId}",
            DisplayName = "Foreign fixture owner",
            Role = TenantUserRole.Owner
        };
        db.Tenants.Add(foreignTenant);
        db.TenantUsers.AddRange(owner, foreignAdmin);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        var source = Definition(owner, project, "Original record label", now);
        var collision = Definition(owner, project, "Existing topic", now);
        var outside = Definition(owner, project + "-outside", "Outside project label", now);
        db.CanonicalTagDefinitions.AddRange(source, collision, outside);
        await db.SaveChangesAsync();
        var alias = new CanonicalTagAlias
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            DefinitionId = collision.Id,
            ProjectId = project,
            Alias = "Existing alias",
            NormalizedAlias = CanonicalTagResolver.NormalizeTag("Existing alias")
        };
        db.CanonicalTagAliases.Add(alias);
        var binding = new CanonicalTagBinding
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            DefinitionId = source.Id,
            ProjectId = project,
            ResourceType = "File",
            ResourceId = Guid.NewGuid().ToString("D"),
            EvidenceRef = "synthetic-lifecycle-fixture",
            CreatedAt = now
        };
        db.CanonicalTagBindings.Add(binding);
        await db.SaveChangesAsync();

        // PostgreSQL stores timestamps at microsecond precision. Use the database value as the comparison baseline.
        var committedBinding = await db.CanonicalTagBindings.AsNoTracking().SingleAsync(row => row.Id == binding.Id);
        return new Fixture(project, admin, owner, foreignAdmin, source, collision, outside, alias.Id, committedBinding);
    }

    private static CanonicalTagDefinition Definition(TenantUser owner, string project, string name, DateTimeOffset now) => new()
    {
        TenantId = owner.TenantId,
        OwnerUserId = owner.Id,
        ProjectId = project,
        CanonicalName = name,
        NormalizedName = CanonicalTagResolver.NormalizeTag(name),
        CreatedAt = now,
        UpdatedAt = now
    };

    private sealed record Fixture(string Project, TenantUser Admin, TenantUser ResourceOwner, TenantUser ForeignAdmin,
        CanonicalTagDefinition Source, CanonicalTagDefinition Collision, CanonicalTagDefinition Outside, Guid ExistingAliasId,
        CanonicalTagBinding Binding);

    private sealed record LifecycleReceipt(Guid AuditId, Guid DefinitionId, string ProjectId, string Name, CanonicalTagStatus Status, long Revision);

    private sealed record LifecyclePreview(Guid DefinitionId, string ProjectId, string Name, long Revision, int ActiveBindingCount);

    private sealed class DockerRequiredFactAttribute : FactAttribute
    {
        public DockerRequiredFactAttribute()
        {
            if (!DockerTestGate.Current.IsAvailable) Skip = DockerTestGate.Current.Reason;
        }
    }
}
