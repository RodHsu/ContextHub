using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class ProjectWorkItemSearchTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Five_hundred_rows_apply_maturity_filters_before_paging()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
        var project = $"work-item-maturity-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(1, 500).Select(index => new ProjectWorkItem
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            Title = $"工作項目 {index:000} / Work item",
            Description = string.Concat(Enumerable.Repeat("合成資料 Synthetic acceptance item. ", 40)),
            Status = index <= 200 ? ProjectWorkItemStatus.InProgress : ProjectWorkItemStatus.Pending,
            DefinitionState = ProjectWorkItemDefinitionState.ReadyForDevelopment,
            CreatedAt = now.AddMinutes(-index),
            UpdatedAt = now.AddMinutes(-index)
        }).ToArray();
        db.ProjectWorkItems.AddRange(rows);
        await db.SaveChangesAsync();

        services.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
            owner.TenantId, owner.Id, owner.Username, owner.Role, [SecurityScopes.MemoryRead], [project], IsAuthenticated: true);
        var service = services.GetRequiredService<IProjectWorkItemService>();
        var request = new ProjectWorkItemListRequest(project, DefinitionState: ProjectWorkItemDefinitionState.ReadyForDevelopment);
        var ready = request with { ExcludeStatus = ProjectWorkItemStatus.InProgress };
        for (var offset = 0; offset < 300; offset += 100)
        {
            var page = await service.ListAsync(ready with { Offset = offset }, default);
            page.Select(item => item.Id).Should().Equal(rows.Skip(200 + offset).Take(100).Select(item => item.Id));
        }
        (await service.ListAsync(ready with { Offset = 300 }, default)).Should().BeEmpty();
        (await service.ListAsync(request with { Status = ProjectWorkItemStatus.InProgress, Offset = 100 }, default))
            .Select(item => item.Id).Should().Equal(rows.Skip(100).Take(100).Select(item => item.Id));
        (await service.ListAsync(ready with { Status = ProjectWorkItemStatus.InProgress }, default)).Should().BeEmpty();
    }

    [DockerRequiredFact]
    public async Task Literal_search_filters_title_description_and_tags_before_paging_within_the_authorized_scope()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin", ct);
        var project = $"work-item-search-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var foreignTenant = new Tenant { Slug = project, DisplayName = "Search fixture tenant", CreatedAt = now, UpdatedAt = now };
        var peer = new TenantUser { TenantId = owner.TenantId, Username = project, DisplayName = "Search fixture peer", CreatedAt = now, UpdatedAt = now };
        var foreignOwner = new TenantUser { Tenant = foreignTenant, Username = project, DisplayName = "Search fixture owner", CreatedAt = now, UpdatedAt = now };
        db.TenantUsers.AddRange(peer, foreignOwner);
        await db.SaveChangesAsync(ct);
        const string text = @"驗收\%_ Review";
        var title = Row($"Title {text}", 60);
        var description = Row("Description hit", 50);
        description.Description = $"Description {text}";
        var tag = Row("Tag hit", 40);
        tag.Tags = [$"tag {text}"];
        var archived = Row($"Archived {text}", 90);
        archived.ArchivedAt = now;
        var otherOwner = Row($"Other owner {text}", 90);
        otherOwner.OwnerUserId = peer.Id;
        var otherTenant = Row($"Other tenant {text}", 90);
        otherTenant.TenantId = foreignTenant.Id;
        otherTenant.OwnerUserId = foreignOwner.Id;
        var otherProject = Row($"Other project {text}", 90);
        otherProject.ProjectId = $"{project}/other";
        var otherStatus = Row($"Other status {text}", 90);
        otherStatus.Status = ProjectWorkItemStatus.Pending;
        var otherDefinition = Row($"Other definition {text}", 90);
        otherDefinition.DefinitionState = ProjectWorkItemDefinitionState.Frozen;
        db.ProjectWorkItems.AddRange(Enumerable.Range(0, 101).Select(index => Row($"Unrelated work {index}", 95)));
        db.ProjectWorkItems.AddRange(title, description, tag, archived, otherOwner, otherTenant, otherProject, otherStatus, otherDefinition,
            Row(@"Different literal 驗收\ab Review", 99));
        await db.SaveChangesAsync(ct);

        services.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
            owner.TenantId, owner.Id, owner.Username, owner.Role, [SecurityScopes.MemoryRead], [project], IsAuthenticated: true);
        var workItems = services.GetRequiredService<IProjectWorkItemService>();
        var request = new ProjectWorkItemListRequest(project, ProjectWorkItemStatus.InProgress, Limit: 2,
            DefinitionState: ProjectWorkItemDefinitionState.Draft)
        { Query = @"  驗收\%_ rEVIEW  " };
        var first = await workItems.ListAsync(request, ct);
        first.Select(item => item.Id).Should().Equal(title.Id, description.Id);
        var second = await workItems.ListAsync(request with { Offset = 2 }, ct);
        second.Select(item => item.Id).Should().Equal(tag.Id);
        var withArchived = await workItems.ListAsync(request with { IncludeArchived = true, Limit = 4 }, ct);
        withArchived.Select(item => item.Id).Should().Equal(archived.Id, title.Id, description.Id, tag.Id);
        var blank = await workItems.ListAsync(request with { Query = " " }, ct);
        blank.Should().HaveCount(2).And.OnlyContain(item => item.Id != title.Id && item.Id != description.Id);

        ProjectWorkItem Row(string titleText, int priority) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            Title = titleText,
            Priority = priority,
            Status = ProjectWorkItemStatus.InProgress,
            DefinitionState = ProjectWorkItemDefinitionState.Draft,
            CreatedAt = now,
            UpdatedAt = now
        };
    }
}
