using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Memory.UnitTests;

public sealed class ProjectInformationCatalogScopeTests
{
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task Catalog_uses_canonical_project_access_inside_the_existing_tenant_and_owner_scope(bool serviceActor, int count)
    {
        await using var db = new MemoryManifestTestDb();
        var actor = Actor(["CONTEXT HUB", "HIDDEN"], serviceActor);
        var catalogEntry = Item(actor, "Context Hub", "Named project", information: true);
        catalogEntry.Content = "Synthetic project description";
        var hidden = Item(actor, "Hidden", "Hidden project", information: true);
        hidden.MetadataJson = "{\"isHidden\":true}";
        db.MemoryItems.AddRange(catalogEntry,
            Item(actor, "context hub", "Visible material"),
            Item(actor with { UserId = Guid.NewGuid() }, "Context Hub", "Other owner's material"),
            Item(actor with { TenantId = Guid.NewGuid() }, "Context Hub", "Other tenant's material"),
            Item(actor, "Unlisted", "Excluded project", information: true), hidden);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = Service(db, actor);

        var listed = Assert.Single(await service.ListAsync(includeInactive: false, default));
        Assert.Equal("Context Hub", listed.Information.ProjectId);
        Assert.Equal("Named project", listed.Information.DisplayName);
        Assert.Equal("Synthetic project description", listed.Information.Description);
        Assert.Equal(count, listed.ItemCount);
        var includingInactive = await service.ListAsync(includeInactive: true, default);
        Assert.Equal(new[] { "Hidden", "Context Hub" }, includingInactive.Select(item => item.Information.ProjectId));
        Assert.True(includingInactive[0].Information.IsHidden);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Theory]
    [InlineData(null, "default,Global")]
    [InlineData("DEFAULT", "default")]
    [InlineData("GLOBAL", "Global")]
    [InlineData("*", "")]
    public async Task Catalog_preserves_literal_project_identity_and_the_existing_reserved_project_exclusions(string? allowed, string expected)
    {
        await using var db = new MemoryManifestTestDb();
        var actor = Actor(allowed is null ? [] : [allowed]);
        db.MemoryItems.AddRange(
            Item(actor, "default", "default"), Item(actor, "Global", "Global"),
            Item(actor, "SHARED", "SHARED"), Item(actor, "USER", "USER"));
        await db.SaveChangesAsync();

        var listed = await Service(db, actor).ListAsync(includeInactive: true, default);

        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), listed.Select(item => item.Information.ProjectId));
    }

    [Fact]
    public void Catalog_query_uses_the_existing_project_identity_mapping_before_materializing_rows()
    {
        using var db = new MemoryDbContext(new DbContextOptionsBuilder<MemoryDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused;Password=unused").Options);
        var query = ProjectInformationService.ReadableCatalogItems(db.MemoryItems.AsNoTracking(), Actor(["ContextHub"]));

        query.ToQueryString().Should().Contain("project_identity_key").And.Contain("project_identity_equals")
            .And.Contain("tenant_id").And.Contain("owner_user_id");
    }

    private static ContextHubRequestActor Actor(IReadOnlyList<string> allowedProjects, bool service = false)
        => new(Guid.NewGuid(), Guid.NewGuid(), "catalog-reader", TenantUserRole.Admin, [SecurityScopes.MemoryRead],
            allowedProjects, true, service);

    private static MemoryItem Item(ContextHubRequestActor actor, string projectId, string title, bool information = false) => new()
    {
        TenantId = actor.TenantId,
        OwnerUserId = actor.UserId,
        ProjectId = projectId,
        ExternalKey = information ? DurableMemoryGovernancePolicy.ProjectInformationExternalKey : string.Empty,
        Title = title,
        UpdatedAt = DateTimeOffset.UnixEpoch
    };

    private static ProjectInformationService Service(IApplicationDbContext db, ContextHubRequestActor actor)
        => new(db, null!, null!, new RequestActorAccessor { Current = actor }, null!);
}
