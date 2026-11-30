using System.Data.Common;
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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class ProjectInformationWorkItemCountsEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Opt_in_returns_full_current_count_and_preserves_the_default_project_detail()
    {
        var seed = await SeedAsync();
        using var owner = await ReadClientAsync(seed.TenantId, seed.OwnerId, [seed.Project]);
        var path = ProjectDetailPath(seed.Project.ToLowerInvariant());
        using var ordinary = await owner.GetAsync(path);
        using var explicitlyDisabled = await owner.GetAsync(path + "?includeWorkItemCounts=false");
        ordinary.StatusCode.Should().Be(HttpStatusCode.OK);
        explicitlyDisabled.StatusCode.Should().Be(HttpStatusCode.OK);
        ordinary.Headers.CacheControl.Should().NotBeNull();
        ordinary.Headers.CacheControl!.NoStore.Should().BeTrue();
        explicitlyDisabled.Headers.CacheControl.Should().NotBeNull();
        explicitlyDisabled.Headers.CacheControl!.ToString().Should().Be(ordinary.Headers.CacheControl!.ToString());
        var before = await ordinary.Content.ReadFromJsonAsync<JsonElement>();
        var disabled = await explicitlyDisabled.Content.ReadFromJsonAsync<JsonElement>();
        before.GetProperty("projectId").GetString().Should().Be(seed.Project);
        before.TryGetProperty("workItemCounts", out _).Should().BeFalse();
        JsonElement.DeepEquals(before, disabled).Should().BeTrue();

        using var requested = await owner.GetAsync(path + "?includeWorkItemCounts=true");
        requested.StatusCode.Should().Be(HttpStatusCode.OK);
        requested.Headers.CacheControl!.NoStore.Should().BeTrue();
        var summary = (await requested.Content.ReadFromJsonAsync<ProjectInformationWorkItemCountsResult>())!;
        summary.Information.ProjectId.Should().Be(seed.Project);
        summary.WorkItemCounts.Should().Be(new ProjectWorkItemCounts(7, 224));
    }

    [DockerRequiredFact]
    public async Task Opt_in_distinguishes_real_zero_from_unavailable_projects_without_disclosing_scope()
    {
        var seed = await SeedAsync();
        using var owner = await ReadClientAsync(seed.TenantId, seed.OwnerId,
            [seed.Project, seed.Empty, seed.Archived, seed.MetadataArchived, seed.NoProjectInformation]);
        using var zero = await owner.GetAsync(CountsPath(seed.Empty));
        zero.StatusCode.Should().Be(HttpStatusCode.OK);
        zero.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await zero.Content.ReadFromJsonAsync<ProjectInformationWorkItemCountsResult>())!
            .WorkItemCounts.Should().Be(new ProjectWorkItemCounts(0, 0));

        foreach (var invalid in new[] { " ", "*", "DEFAULT", "shared", "user", seed.Archived,
                     seed.MetadataArchived, seed.NoProjectInformation, seed.Project + "-Unknown" })
            await AssertOpaqueAsync(owner, invalid);

        using var otherOwner = await ReadClientAsync(seed.TenantId, seed.OtherOwnerId, [seed.Project]);
        await AssertOpaqueAsync(otherOwner, seed.Project);
        using var otherTenant = await ReadClientAsync(seed.OtherTenantId, seed.OtherTenantOwnerId, [seed.Project]);
        await AssertOpaqueAsync(otherTenant, seed.Project);

        using var anonymous = environment.GetFactory().CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;
        using var signedOut = await anonymous.GetAsync(CountsPath(seed.Project));
        signedOut.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [DockerRequiredFact]
    public async Task Counts_and_project_authority_are_read_in_one_statement_under_existing_service_actor_scope()
    {
        var seed = await SeedAsync();
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var actors = services.GetRequiredService<IRequestActorAccessor>();
        actors.Current = new(seed.TenantId, seed.OwnerId, "synthetic-service", TenantUserRole.Owner,
            [SecurityScopes.MemoryRead], [seed.Project], IsAuthenticated: true, IsServiceActor: true);
        var capture = new ReadCounter();
        await using var db = new MemoryDbContext(new DbContextOptionsBuilder<MemoryDbContext>()
            .UseNpgsql(environment.PostgresConnectionString!, options => options.UseVector())
            .AddInterceptors(capture).Options);
        var service = new ProjectInformationService(db, services.GetRequiredService<ICacheVersionStore>(),
            services.GetRequiredService<IClock>(), actors, services.GetRequiredService<IMaintenanceCoordinator>());
        var result = await service.GetWithWorkItemCountsAsync(seed.Project, default);
        result.Should().NotBeNull();
        result!.WorkItemCounts.Should().Be(new ProjectWorkItemCounts(8, 225));
        var command = capture.Commands.Should().ContainSingle().Subject;
        command.Should().Contain("memory_items").And.Contain("project_work_items").And.Contain("count(");
        command.Should().NotContain("project_work_item_checklist_items");
    }

    private async Task<Seed> SeedAsync()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.SingleAsync(row => row.Username == "contract-test-admin");
        var now = DateTimeOffset.UtcNow;
        var suffix = Guid.NewGuid().ToString("N");
        var otherTenant = new Tenant
        {
            Slug = "counts-" + suffix,
            DisplayName = "Synthetic other tenant",
            Status = TenantStatus.Active
        };
        db.Tenants.Add(otherTenant);
        await db.SaveChangesAsync();
        var otherOwner = NewUser(owner.TenantId, "other-owner");
        var otherTenantOwner = NewUser(otherTenant.Id, "other-tenant");
        db.TenantUsers.AddRange(otherOwner, otherTenantOwner);
        await db.SaveChangesAsync();

        var project = "CountFixture-" + suffix;
        var empty = project + "-Empty";
        var archived = project + "-Archived";
        var metadataArchived = project + "-MetadataArchived";
        var noProjectInformation = project + "-ItemsOnly";
        var currentMetadata = Metadata(project);
        var archivedMetadata = Metadata(archived);
        archivedMetadata.Status = MemoryStatus.Archived;
        var metadataOnlyArchived = Metadata(metadataArchived);
        metadataOnlyArchived.MetadataJson = JsonSerializer.Serialize(new { archivedAt = now });
        db.MemoryItems.AddRange(currentMetadata, Metadata(empty), archivedMetadata, metadataOnlyArchived);
        db.ProjectWorkItems.AddRange(Enumerable.Range(0, 215).Select(index =>
            WorkItem(owner, index % 2 == 0 ? project.ToUpperInvariant() : project, ProjectWorkItemStatus.Pending)));
        db.ProjectWorkItems.AddRange(Enumerable.Range(0, 7).Select(_ => WorkItem(owner, project, ProjectWorkItemStatus.Completed)));
        var archivedItem = WorkItem(owner, project, ProjectWorkItemStatus.Completed);
        archivedItem.ArchivedAt = now;
        db.ProjectWorkItems.AddRange(
            WorkItem(owner, project, ProjectWorkItemStatus.Blocked),
            WorkItem(owner, project, ProjectWorkItemStatus.InProgress),
            WorkItem(owner, project, ProjectWorkItemStatus.Cancelled),
            archivedItem,
            WorkItem(owner, project + "-Nearby", ProjectWorkItemStatus.Completed),
            WorkItem(owner, noProjectInformation, ProjectWorkItemStatus.Completed),
            WorkItem(owner, archived, ProjectWorkItemStatus.Completed),
            WorkItem(owner, metadataArchived, ProjectWorkItemStatus.Completed),
            WorkItem(otherOwner, project, ProjectWorkItemStatus.Completed),
            WorkItem(otherTenantOwner, project, ProjectWorkItemStatus.Completed));
        await db.SaveChangesAsync();
        return new(owner.TenantId, owner.Id, otherOwner.Id, otherTenant.Id, otherTenantOwner.Id,
            project, empty, archived, metadataArchived, noProjectInformation);

        TenantUser NewUser(Guid tenantId, string label) => new()
        {
            TenantId = tenantId,
            Username = label + "-" + suffix,
            DisplayName = "Synthetic user",
            Role = TenantUserRole.Member,
            Status = TenantUserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };

        MemoryItem Metadata(string projectId) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = projectId,
            ExternalKey = "system:project-information",
            Scope = MemoryScope.Project,
            MemoryType = MemoryType.Artifact,
            SourceType = "project-information",
            SourceRef = projectId,
            Title = projectId,
            Importance = 1m,
            Confidence = 1m,
            CreatedAt = now,
            UpdatedAt = now,
            ValidFrom = now
        };

        ProjectWorkItem WorkItem(TenantUser user, string projectId, ProjectWorkItemStatus status) => new()
        {
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ProjectId = projectId,
            Title = "Synthetic work item",
            Status = status,
            DefinitionState = status == ProjectWorkItemStatus.Pending
                ? ProjectWorkItemDefinitionState.ReadyForDevelopment : ProjectWorkItemDefinitionState.Draft,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = status == ProjectWorkItemStatus.Completed ? now : null
        };
    }

    private async Task<HttpClient> ReadClientAsync(Guid tenantId, Guid ownerId, IReadOnlyList<string> projects)
    {
        var factory = environment.GetFactory();
        using var scope = factory.Services.CreateScope();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var token = await security.CreateTokenAsync(new(tenantId, ownerId, "Synthetic scoped completion reader",
            Scopes: [SecurityScopes.MemoryRead], AllowedProjectIds: projects), default);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        return client;
    }

    private static async Task AssertOpaqueAsync(HttpClient client, string project)
    {
        using var response = await client.GetAsync(CountsPath(project));
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
    }

    private static string ProjectDetailPath(string project) => $"/api/projects/information/{Uri.EscapeDataString(project)}";
    private static string CountsPath(string project) => ProjectDetailPath(project) + "?includeWorkItemCounts=true";

    private sealed record Seed(Guid TenantId, Guid OwnerId, Guid OtherOwnerId, Guid OtherTenantId, Guid OtherTenantOwnerId,
        string Project, string Empty, string Archived, string MetadataArchived, string NoProjectInformation);

    private sealed class ReadCounter : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
