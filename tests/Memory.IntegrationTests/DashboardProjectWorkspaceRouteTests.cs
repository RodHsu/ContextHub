extern alias dashboard;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using DashboardApiClient = dashboard::Memory.Dashboard.Services.IContextHubApiClient;

namespace Memory.IntegrationTests;

public sealed class DashboardProjectWorkspaceRouteTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Signed_in_workspace_routes_keep_nested_and_literal_percent_project_ids_distinct()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using var backend = environment.GetFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = MemoryApplicationFactory.TestBootstrapToken })));
        backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var backendHttp = backend.CreateClient();
        await using var seed = backend.Services.CreateAsyncScope();
        var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenant = await db.TenantUsers.Where(user => user.Username == "contract-test-admin")
            .Select(user => user.Tenant!).SingleAsync(ct);
        var suffix = Guid.NewGuid().ToString("N");
        var ownerPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var otherPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var owner = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"workspace-owner-{suffix}", ownerPassword);
        var other = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"workspace-other-{suffix}", otherPassword);
        db.TenantUsers.AddRange(owner, other);
        await db.SaveChangesAsync(ct);

        await using var dashboard = SignedInDashboardFixture.Create(backendHttp.BaseAddress!, environment.PostgresConnectionString);
        var ownerAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, owner.Username, ownerPassword, "/project-information", ct);
        var otherAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, other.Username, otherPassword, "/project-information", ct);
        await using var clientScope = dashboard.Services.CreateAsyncScope();
        var client = clientScope.ServiceProvider.GetRequiredService<DashboardApiClient>();
        var parent = $"Workspace+{suffix}";
        var nested = $"{parent}/child";
        var literal = $"{parent}%2Fchild";
        var nestedInfo = await client.UpsertProjectInformationAsync(new(nested, "Nested project", "Nested content"), ownerAccount, ct);
        var literalInfo = await client.UpsertProjectInformationAsync(new(literal, "Literal percent project", "Literal content"), ownerAccount, ct);
        nestedInfo.ProjectId.Should().Be(nested);
        literalInfo.ProjectId.Should().Be(literal);
        nestedInfo.MemoryId.Should().NotBe(literalInfo.MemoryId);

        var nestedRead = Assert.IsType<ProjectInformationResult>(await client.GetProjectInformationAsync(nested, ownerAccount, ct));
        var literalRead = Assert.IsType<ProjectInformationResult>(await client.GetProjectInformationAsync(literal, ownerAccount, ct));
        nestedRead.Description.Should().Be("Nested content");
        literalRead.Description.Should().Be("Literal content");
        (await client.GetProjectInformationAsync(nested, otherAccount, ct)).Should().BeNull();
        (await client.GetProjectInformationAsync(literal, otherAccount, ct)).Should().BeNull();

        using var mismatch = new HttpRequestMessage(HttpMethod.Put, $"/api/projects/information/{Uri.EscapeDataString(nested)}")
        {
            Content = JsonContent.Create(new ProjectInformationUpdateRequest(literal, "Wrong route", "Do not change"))
        };
        ApplyTestActor(mismatch);
        using var rejected = await backendHttp.SendAsync(mismatch, ct);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetProjectInformationAsync(literal, ownerAccount, ct))!.Description.Should().Be("Literal content");

        var hidden = await client.UpdateProjectLifecycleAsync(new(nested, ProjectLifecycleAction.Hide), ownerAccount, ct);
        hidden.ProjectId.Should().Be(nested);
        hidden.IsHidden.Should().BeTrue();
        (await client.GetProjectInformationAsync(literal, ownerAccount, ct))!.IsHidden.Should().BeFalse();
        (await client.UpdateProjectLifecycleAsync(new(nested, ProjectLifecycleAction.Unhide), ownerAccount, ct)).IsHidden.Should().BeFalse();

        var nestedLeaf = $"{parent}/nested-leaf";
        var literalLeaf = $"{parent}/literal-leaf";
        await client.SetProjectChildrenAsync(new(nested, [nestedLeaf]), ownerAccount, ct);
        await client.SetProjectChildrenAsync(new(literal, [literalLeaf]), ownerAccount, ct);
        var nestedHierarchy = await client.GetProjectChildrenAsync(nested, ownerAccount, ct);
        var literalHierarchy = await client.GetProjectChildrenAsync(literal, ownerAccount, ct);
        nestedHierarchy.ParentProjectId.Should().Be(nested);
        nestedHierarchy.ChildProjectIds.Should().Equal(nestedLeaf);
        literalHierarchy.ParentProjectId.Should().Be(literal);
        literalHierarchy.ChildProjectIds.Should().Equal(literalLeaf);
        (await client.GetProjectChildrenAsync(nested, otherAccount, ct)).ChildProjectIds.Should().BeEmpty();

        using var legacyCounts = new HttpRequestMessage(HttpMethod.Get,
            $"/api/projects/information/{Uri.EscapeDataString(nested)}?includeWorkItemCounts=true");
        ApplyTestActor(legacyCounts);
        using var legacyCountResponse = await backendHttp.SendAsync(legacyCounts, ct);
        legacyCountResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var legacyProjection = await legacyCountResponse.Content.ReadFromJsonAsync<ProjectInformationWorkItemCountsResult>(ct);
        legacyProjection!.Information.ProjectId.Should().Be(nested);

        void ApplyTestActor(HttpRequestMessage message)
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            message.Headers.Add("X-ContextHub-Act-As-TenantId", tenant.Id.ToString("D"));
            message.Headers.Add("X-ContextHub-Act-As-UserId", owner.Id.ToString("D"));
        }
    }

    [DockerRequiredFact]
    public async Task Signed_in_workspace_tags_and_resource_rights_use_the_exact_project_scope()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using var backend = environment.GetFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = MemoryApplicationFactory.TestBootstrapToken })));
        backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var backendHttp = backend.CreateClient();
        await using var seed = backend.Services.CreateAsyncScope();
        var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenant = await db.TenantUsers.Where(user => user.Username == "contract-test-admin")
            .Select(user => user.Tenant!).SingleAsync(ct);
        var suffix = Guid.NewGuid().ToString("N");
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var owner = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"tag-route-owner-{suffix}", password);
        db.TenantUsers.Add(owner);
        await db.SaveChangesAsync(ct);

        await using var dashboard = SignedInDashboardFixture.Create(backendHttp.BaseAddress!, environment.PostgresConnectionString);
        var account = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, owner.Username, password, "/project-information", ct);
        await using var clientScope = dashboard.Services.CreateAsyncScope();
        var client = clientScope.ServiceProvider.GetRequiredService<DashboardApiClient>();
        var nested = $"TagWorkspace-{suffix}/child";
        var literal = $"TagWorkspace-{suffix}%2Fchild";
        var nestedInfo = await client.UpsertProjectInformationAsync(new(nested, "Nested project", ""), account, ct);
        var literalInfo = await client.UpsertProjectInformationAsync(new(literal, "Literal project", ""), account, ct);
        var now = DateTimeOffset.UtcNow;
        var nestedTag = CreateTag(nested, "nested-definition");
        var literalTag = CreateTag(literal, "literal-definition");
        db.CanonicalTagDefinitions.AddRange(nestedTag, literalTag);
        await db.SaveChangesAsync(ct);
        db.CanonicalTagDailyAggregates.AddRange(CreateQuality(nestedTag), CreateQuality(literalTag));
        await db.SaveChangesAsync(ct);

        const MemoryCanonicalTagTargetKind project = MemoryCanonicalTagTargetKind.Project;
        var nestedCandidates = Assert.IsType<MemoryCanonicalTagCandidatesResult>(
            await client.GetMemoryCanonicalTagCandidatesAsync(project, nested, nestedInfo.MemoryId, null, 25, 0, account, ct));
        nestedCandidates.TargetId.Should().Be(nestedInfo.MemoryId);
        nestedCandidates.ProjectId.Should().Be(nested);
        nestedCandidates.Items.Should().ContainSingle(item => item.DefinitionId == nestedTag.Id);
        var literalCandidates = Assert.IsType<MemoryCanonicalTagCandidatesResult>(
            await client.GetMemoryCanonicalTagCandidatesAsync(project, literal, literalInfo.MemoryId, null, 25, 0, account, ct));
        literalCandidates.TargetId.Should().Be(literalInfo.MemoryId);
        literalCandidates.Items.Should().ContainSingle(item => item.DefinitionId == literalTag.Id);

        var command = new MemoryCanonicalTagAssignmentRequest(nestedInfo.MemoryId, nested, nestedCandidates.TargetVersion,
            nestedTag.Id, nestedTag.Revision, $"tag-{suffix}");
        var receipt = await client.AssignMemoryCanonicalTagAsync(project, command, account, ct);
        receipt.ProjectId.Should().Be(nested);
        receipt.TargetId.Should().Be(nestedInfo.MemoryId);
        (await client.GetMemoryCanonicalTagBindingsAsync(project, nested, nestedInfo.MemoryId, 25, 0, account, ct))!
            .Items.Should().ContainSingle(item => item.BindingId == receipt.BindingId);
        (await client.GetMemoryCanonicalTagBindingsAsync(project, literal, literalInfo.MemoryId, 25, 0, account, ct))!
            .Items.Should().BeEmpty();

        (await client.GetBoundCanonicalTagQualityAsync(nested, 7, account, ct))!
            .Should().ContainSingle(window => window.DefinitionId == nestedTag.Id);
        (await client.GetBoundCanonicalTagQualityAsync(literal, 7, account, ct))!
            .Should().ContainSingle(window => window.DefinitionId == literalTag.Id);
        var registry = Assert.IsType<CanonicalTagRegistryPage>(
            await client.GetBoundCanonicalTagRegistryAsync(literal, "", null, 0, 25, account, ct));
        registry.ProjectId.Should().Be(literal);
        registry.Items.Should().ContainSingle(item => item.DefinitionId == literalTag.Id);

        var resource = Guid.NewGuid().ToString("D");
        var nestedRights = await client.GetEffectiveRightsAsync(nested, ["file.read"], "File", resource, account, ct);
        var literalRights = await client.GetEffectiveRightsAsync(literal, ["file.read"], "File", resource, account, ct);
        nestedRights.ProjectId.Should().Be(nested);
        literalRights.ProjectId.Should().Be(literal);
        nestedRights.PrincipalId.Should().Be(owner.Id.ToString("D"));
        literalRights.PrincipalId.Should().Be(owner.Id.ToString("D"));

        CanonicalTagDefinition CreateTag(string projectId, string name) => new()
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = projectId,
            CanonicalName = name,
            NormalizedName = name,
            CreatedAt = now,
            UpdatedAt = now
        };

        CanonicalTagDailyAggregate CreateQuality(CanonicalTagDefinition tag) => new()
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = tag.ProjectId,
            DefinitionId = tag.Id,
            Day = DateOnly.FromDateTime(now.UtcDateTime),
            SearchImpressions = 25,
            Selections = 5,
            UpdatedAt = now
        };
    }
}
