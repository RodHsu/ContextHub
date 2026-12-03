using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class MemoryCanonicalSearchEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Canonical_search_applies_to_keyword_and_vector_candidates_before_the_limit()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var (owner, project) = await CreateScopeAsync(db);
        const string query = "canonicallimitneedle";
        const int limit = 2;

        var taggedKeywordOnly = AddItem(db, owner, project, query);
        var taggedVectorOnly = AddItem(db, owner, project, "semantic match only");
        var decoys = Enumerable.Range(0, limit * 4 + 1).Select(_ =>
            AddItem(db, owner, project, string.Join(' ', Enumerable.Repeat(query, 12)))).ToArray();
        var tag = AddTag(db, owner, project, "Sparse tag");
        await db.SaveChangesAsync();
        Bind(db, tag, taggedKeywordOnly);
        Bind(db, tag, taggedVectorOnly);
        await db.SaveChangesAsync();

        var embedder = services.GetRequiredService<IEmbeddingProvider>();
        var vectors = services.GetRequiredService<IVectorStore>();
        var exactVector = await embedder.EmbedAsync(query, EmbeddingPurpose.Query, default);
        var lessSimilar = exactVector.Values.ToArray();
        // A one-word deterministic embedding occupies one coordinate. Add an orthogonal component.
        var orthogonalIndex = Array.FindIndex(lessSimilar, value => value == 0f);
        orthogonalIndex.Should().BeGreaterThanOrEqualTo(0);
        lessSimilar[orthogonalIndex] = 1f;
        await vectors.ReplaceChunkVectorAsync(taggedVectorOnly.Chunks.Single().Id, exactVector with { Values = lessSimilar }, default);
        foreach (var decoy in decoys)
            await vectors.ReplaceChunkVectorAsync(decoy.Chunks.Single().Id, exactVector, default);

        using var client = await CreateClientAsync(services, owner, project);
        var unfiltered = await SearchAsync(client, project, query, limit: limit);
        unfiltered.Should().HaveCount(limit).And.OnlyContain(id => decoys.Select(decoy => decoy.Id).Contains(id));

        (await SearchAsync(client, project, query, "SPARSE-tag", limit))
            .Should().BeEquivalentTo(new[] { taggedKeywordOnly.Id, taggedVectorOnly.Id });
        (await SearchAsync(client, project, query, limit: limit)).Should().Equal(unfiltered);
    }

    [DockerRequiredFact]
    public async Task Canonical_search_resolves_exact_same_scope_redirects_and_only_returns_current_editable_knowledge()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var (owner, project) = await CreateScopeAsync(db);
        const string query = "canonicalscopeneedle";
        const string canonicalName = "Controlled records";
        const string alias = "Legacy records";
        var otherProject = project + "-other";

        var tenant = new Tenant { Slug = otherProject, DisplayName = "Other synthetic tenant" };
        db.Tenants.Add(tenant);
        var otherTenantOwner = new TenantUser { Tenant = tenant, Username = otherProject, DisplayName = "Other tenant owner" };
        var sameTenantOwner = new TenantUser { TenantId = owner.TenantId, Username = otherProject, DisplayName = "Same tenant owner" };
        db.TenantUsers.AddRange(otherTenantOwner, sameTenantOwner);
        await db.SaveChangesAsync();

        var canonical = AddTag(db, owner, project, canonicalName);
        var sameTenantTag = AddTag(db, sameTenantOwner, project, canonicalName);
        var otherTenantTag = AddTag(db, otherTenantOwner, project, canonicalName);
        var otherProjectTag = AddTag(db, owner, otherProject, canonicalName);
        var retired = AddTag(db, owner, project, "Deprecated records", CanonicalTagStatus.Deprecated);
        await db.SaveChangesAsync();
        var intermediate = AddTag(db, owner, project, "Previous records", CanonicalTagStatus.Superseded, canonical.Id);
        await db.SaveChangesAsync();
        var historic = AddTag(db, owner, project, "Original records", CanonicalTagStatus.Superseded, intermediate.Id);
        await db.SaveChangesAsync();
        foreach (var definition in new[] { historic, sameTenantTag, otherTenantTag, otherProjectTag })
        {
            db.CanonicalTagAliases.Add(new CanonicalTagAlias
            {
                TenantId = definition.TenantId,
                OwnerUserId = definition.OwnerUserId,
                ProjectId = definition.ProjectId,
                DefinitionId = definition.Id,
                Alias = alias,
                NormalizedAlias = CanonicalTagResolver.NormalizeTag(alias)
            });
        }

        var current = AddItem(db, owner, project, query);
        var pending = AddItem(db, owner, project, query);
        pending.AuthorityState = MemoryAuthorityState.Pending;
        var archived = AddItem(db, owner, project, query);
        archived.Status = MemoryStatus.Archived;
        var readOnly = AddItem(db, owner, project, query);
        readOnly.IsReadOnly = true;
        var projectInfo = AddItem(db, owner, project, query);
        projectInfo.ExternalKey = DurableMemoryGovernancePolicy.ProjectInformationExternalKey;
        projectInfo.MemoryType = MemoryType.Artifact;
        var preference = AddItem(db, owner, project, query);
        preference.MemoryType = MemoryType.Preference;
        foreach (var row in new[] { current, pending, archived, readOnly, projectInfo, preference })
            Bind(db, canonical, row);
        Bind(db, canonical, AddItem(db, owner, project, query), resourceType: "Project");
        Bind(db, retired, AddItem(db, owner, project, query));
        Bind(db, sameTenantTag, AddItem(db, sameTenantOwner, project, query));
        Bind(db, otherTenantTag, AddItem(db, otherTenantOwner, project, query));
        Bind(db, otherProjectTag, AddItem(db, owner, otherProject, query));
        await db.SaveChangesAsync();

        using var client = await CreateClientAsync(services, owner, project);
        foreach (var term in new[] { "CONTROLLED_records", "Original records", "  ＬＥＧＡＣＹ__records  " })
            (await SearchAsync(client, project, query, term, includeArchived: true)).Should().Equal(current.Id);
        (await SearchAsync(client, project, query, "Controlled")).Should().BeEmpty();
        (await SearchAsync(client, project, query, retired.CanonicalName)).Should().BeEmpty();
    }

    [DockerRequiredFact]
    public async Task Canonical_search_reads_live_bindings_with_unfiltered_and_other_tag_caches_primed()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var (owner, project) = await CreateScopeAsync(db);
        const string query = "canonicalcacheneedle";
        var alphaItem = AddItem(db, owner, project, query);
        var betaItem = AddItem(db, owner, project, query);
        var alpha = AddTag(db, owner, project, "Alpha");
        var beta = AddTag(db, owner, project, "Beta");
        await db.SaveChangesAsync();
        var removedBinding = Bind(db, alpha, alphaItem);
        Bind(db, beta, betaItem);
        await db.SaveChangesAsync();

        using var client = await CreateClientAsync(services, owner, project);
        var unfiltered = await SearchAsync(client, project, query);
        unfiltered.Should().BeEquivalentTo(new[] { alphaItem.Id, betaItem.Id });
        (await SearchAsync(client, project, query, alpha.CanonicalName)).Should().Equal(alphaItem.Id);
        (await SearchAsync(client, project, query, beta.CanonicalName)).Should().Equal(betaItem.Id);
        (await SearchAsync(client, project, query)).Should().Equal(unfiltered);

        // Change binding state without a memory write. A previous search result cannot certify eligibility.
        (await db.CanonicalTagBindings.Where(binding => binding.Id == removedBinding.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(binding => binding.Status, "Removed"))).Should().Be(1);

        (await SearchAsync(client, project, query, alpha.CanonicalName)).Should().BeEmpty();
        (await SearchAsync(client, project, query, beta.CanonicalName)).Should().Equal(betaItem.Id);
        (await SearchAsync(client, project, query)).Should().Equal(unfiltered);
    }

    private static async Task<(TenantUser Owner, string Project)> CreateScopeAsync(MemoryDbContext db)
    {
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        return (owner, $"canonical-search-{Guid.NewGuid():N}");
    }

    private async Task<HttpClient> CreateClientAsync(IServiceProvider services, TenantUser owner, string project)
    {
        var security = services.GetRequiredService<ITenantSecurityService>();
        var token = await security.CreateTokenAsync(new(owner.TenantId, owner.Id, "Canonical search contract",
            Scopes: [SecurityScopes.MemoryRead], AllowedProjectIds: [project]), default);
        var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        return client;
    }

    private static async Task<Guid[]> SearchAsync(HttpClient client, string project, string query, string? canonicalTag = null,
        int limit = 10, bool includeArchived = false)
    {
        var url = $"/api/memories/search?projectId={Uri.EscapeDataString(project)}&query={Uri.EscapeDataString(query)}&limit={limit}";
        if (canonicalTag is not null)
            url += $"&canonicalTag={Uri.EscapeDataString(canonicalTag)}";
        if (includeArchived)
            url += "&includeArchived=true";
        var hits = await client.GetFromJsonAsync<MemorySearchHit[]>(url);
        return hits!.Select(hit => hit.MemoryId).ToArray();
    }

    private static MemoryItem AddItem(MemoryDbContext db, TenantUser owner, string project, string text)
    {
        var now = DateTimeOffset.UtcNow;
        var item = new MemoryItem
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            ExternalKey = $"canonical-search:{Guid.NewGuid():N}",
            Scope = MemoryScope.Project,
            MemoryType = MemoryType.Fact,
            Title = "Synthetic memory",
            Content = text,
            Summary = text,
            SourceType = "fixture",
            SourceRef = "memory-canonical-search-tests",
            CreatedAt = now,
            UpdatedAt = now,
            Chunks = [new MemoryItemChunk { ChunkKind = ChunkKind.Document, ChunkText = text, CreatedAt = now }]
        };
        db.MemoryItems.Add(item);
        return item;
    }

    private static CanonicalTagDefinition AddTag(MemoryDbContext db, TenantUser owner, string project, string name,
        CanonicalTagStatus status = CanonicalTagStatus.Active, Guid? redirectTo = null)
    {
        var now = DateTimeOffset.UtcNow;
        var definition = new CanonicalTagDefinition
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            CanonicalName = name,
            NormalizedName = CanonicalTagResolver.NormalizeTag(name),
            Status = status,
            RedirectToId = redirectTo,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.CanonicalTagDefinitions.Add(definition);
        return definition;
    }

    private static CanonicalTagBinding Bind(MemoryDbContext db, CanonicalTagDefinition definition, MemoryItem item,
        string resourceType = "Memory")
    {
        var binding = new CanonicalTagBinding
        {
            TenantId = definition.TenantId,
            OwnerUserId = definition.OwnerUserId,
            ProjectId = definition.ProjectId,
            DefinitionId = definition.Id,
            ResourceType = resourceType,
            ResourceId = item.Id.ToString("D"),
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.CanonicalTagBindings.Add(binding);
        return binding;
    }
}
