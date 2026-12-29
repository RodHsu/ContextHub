extern alias dashboard;

using System.Net;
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

public sealed class DashboardWorkItemEditingAcceptanceTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Signed_in_editor_reads_saves_and_recovers_under_the_original_account_and_project()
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
        var owner = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"item-owner-{suffix}", ownerPassword);
        var other = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"item-other-{suffix}", otherPassword);
        db.TenantUsers.AddRange(owner, other);
        await db.SaveChangesAsync(ct);
        var project = $"dashboard/{suffix}";
        var item = new ProjectWorkItem
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = project,
            Title = "Original work item",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.ProjectWorkItems.Add(item);
        await db.SaveChangesAsync(ct);

        await using var dashboard = SignedInDashboardFixture.Create(backendHttp.BaseAddress!, environment.PostgresConnectionString);
        var ownerAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, owner.Username, ownerPassword, "/project-work-items", ct);
        var otherAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, other.Username, otherPassword, "/project-work-items", ct);
        await using var clientScope = dashboard.Services.CreateAsyncScope();
        var client = clientScope.ServiceProvider.GetRequiredService<DashboardApiClient>();
        var original = Assert.IsType<ProjectWorkItemResult>(await client.GetWorkItemForEditAsync(project, item.Id, ownerAccount, ct));
        original.Revision.Should().Be(item.Revision);
        original.Revision.Should().BeGreaterThan(0);
        (await client.GetWorkItemForEditAsync($"{project}/other", item.Id, ownerAccount, ct)).Should().BeNull();
        (await client.GetWorkItemForEditAsync(project, item.Id, otherAccount, ct)).Should().BeNull();

        var command = new WorkItemEditCommand(project, item.Id, original.Revision, $"edit-{suffix}",
            WorkItemEditOperation.Update, new(Title: "Updated work item"));
        Func<Task> denied = () => client.ApplyWorkItemEditAsync(command, otherAccount, ct);
        (await denied.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var receipt = await client.ApplyWorkItemEditAsync(command, ownerAccount, ct);
        receipt.Revision.Should().Be(original.Revision!.Value + 1);
        var recovery = new WorkItemEditRecoveryRequest(project, item.Id, command.RequestId, WorkItemEditContract.Hash(command));
        (await client.RecoverWorkItemEditAsync(recovery, otherAccount, ct)).Should().BeNull();
        var recovered = Assert.IsType<WorkItemEditReceipt>(await client.RecoverWorkItemEditAsync(recovery, ownerAccount, ct));
        recovered.ReceiptId.Should().Be(receipt.ReceiptId);
        recovered.Result.Title.Should().Be("Updated work item");
        var stored = await db.ProjectWorkItems.AsNoTracking().SingleAsync(row => row.Id == item.Id, ct);
        stored.OwnerUserId.Should().Be(owner.Id);
        stored.Revision.Should().Be(receipt.Revision);
    }

    [DockerRequiredFact]
    public async Task Signed_in_work_item_page_lists_counts_and_creates_only_in_the_original_account()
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
        var owner = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"page-owner-{suffix}", ownerPassword);
        var other = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"page-other-{suffix}", otherPassword);
        db.TenantUsers.AddRange(owner, other);
        await db.SaveChangesAsync(ct);

        await using var dashboard = SignedInDashboardFixture.Create(backendHttp.BaseAddress!, environment.PostgresConnectionString);
        var ownerAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, owner.Username, ownerPassword, "/project-work-items", ct);
        var otherAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, other.Username, otherPassword, "/project-work-items", ct);
        await using var clientScope = dashboard.Services.CreateAsyncScope();
        var client = clientScope.ServiceProvider.GetRequiredService<DashboardApiClient>();
        var project = $"page/{suffix}";
        var actors = seed.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var previousActor = actors.Current;
        try
        {
            actors.Current = new(tenant.Id, owner.Id, owner.Username, owner.Role,
                [SecurityScopes.MemoryWrite], [project], IsAuthenticated: true, IsInteractiveUser: true);
            await seed.ServiceProvider.GetRequiredService<IProjectInformationService>()
                .UpsertAsync(new(project, "Page acceptance project", string.Empty), ct);
        }
        finally
        {
            actors.Current = previousActor;
        }

        var ownerProjects = await client.GetProjectInformationProjectsAsync(false, ownerAccount, ct);
        ownerProjects.Should().Contain(row => row.Information.ProjectId == project);
        var otherProjects = await client.GetProjectInformationProjectsAsync(false, otherAccount, ct);
        otherProjects.Should().NotContain(row => row.Information.ProjectId == project);

        var empty = await client.GetProjectWorkItemCountsAsync(project, ownerAccount, ct);
        empty.Should().Be(new ProjectWorkItemCounts(0, 0));
        var created = await client.CreateProjectWorkItemAsync(new(project, "Page isolation example",
            DefinitionState: ProjectWorkItemDefinitionState.ReadyForDevelopment), ownerAccount, ct);
        created.ProjectId.Should().Be(project);

        var search = new ProjectWorkItemListRequest(project, Status: ProjectWorkItemStatus.Pending,
            Limit: 1, DefinitionState: ProjectWorkItemDefinitionState.ReadyForDevelopment)
        {
            Query = "isolation"
        };
        (await client.GetProjectWorkItemsAsync(search, ownerAccount, ct)).Should().ContainSingle(row => row.Id == created.Id);
        (await client.GetProjectWorkItemsAsync(search with { Offset = 1 }, ownerAccount, ct)).Should().BeEmpty();
        (await client.GetProjectWorkItemsAsync(search, otherAccount, ct)).Should().BeEmpty();
        (await client.GetProjectWorkItemCountsAsync(project, ownerAccount, ct)).Should().Be(new ProjectWorkItemCounts(0, 1));
        (await client.GetProjectWorkItemCountsAsync(project, otherAccount, ct)).Should().BeNull();

        var mature = await client.ApplyWorkItemEditAsync(new(project, created.Id, created.Revision, $"maturity-{suffix}",
            WorkItemEditOperation.Update, new(DefinitionState: ProjectWorkItemDefinitionState.InDevelopment)), ownerAccount, ct);
        mature.Result.DefinitionState.Should().Be(ProjectWorkItemDefinitionState.InDevelopment);
        mature.Result.Status.Should().Be(ProjectWorkItemStatus.Pending);
        var development = search with { DefinitionState = ProjectWorkItemDefinitionState.InDevelopment };
        (await client.GetProjectWorkItemsAsync(search, ownerAccount, ct)).Should().BeEmpty();
        (await client.GetProjectWorkItemsAsync(development, ownerAccount, ct)).Should().ContainSingle(row => row.Id == created.Id);
        (await client.GetProjectWorkItemsAsync(development, otherAccount, ct)).Should().BeEmpty();
        (await client.GetProjectWorkItemsAsync(development with { Status = ProjectWorkItemStatus.InProgress }, ownerAccount, ct)).Should().BeEmpty();

        var blocked = await client.ApplyWorkItemEditAsync(new(project, created.Id, mature.Revision, $"status-{suffix}",
            WorkItemEditOperation.Update, new(Status: ProjectWorkItemStatus.Blocked)), ownerAccount, ct);
        blocked.Result.DefinitionState.Should().Be(ProjectWorkItemDefinitionState.InDevelopment);
        blocked.Result.Status.Should().Be(ProjectWorkItemStatus.Blocked);
        (await client.GetProjectWorkItemsAsync(development with { Status = ProjectWorkItemStatus.Blocked }, ownerAccount, ct))
            .Should().ContainSingle(row => row.Id == created.Id);

        var stored = await db.ProjectWorkItems.AsNoTracking().SingleAsync(row => row.Id == created.Id, ct);
        stored.TenantId.Should().Be(tenant.Id);
        stored.OwnerUserId.Should().Be(owner.Id);
        stored.DefinitionState.Should().Be(ProjectWorkItemDefinitionState.InDevelopment);
        stored.Status.Should().Be(ProjectWorkItemStatus.Blocked);

        var directlyCreated = await client.CreateProjectWorkItemAsync(new(project, "Create in development",
            DefinitionState: ProjectWorkItemDefinitionState.InDevelopment), ownerAccount, ct);
        var readback = Assert.IsType<ProjectWorkItemResult>(await client.GetWorkItemForEditAsync(project, directlyCreated.Id, ownerAccount, ct));
        readback.DefinitionState.Should().Be(ProjectWorkItemDefinitionState.InDevelopment);
        readback.Status.Should().Be(ProjectWorkItemStatus.Pending);
    }
}
