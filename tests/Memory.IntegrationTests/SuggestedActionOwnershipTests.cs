using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class SuggestedActionOwnershipTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredTheory]
    [InlineData(true, SuggestedActionStatus.Executed, GovernanceFindingStatus.Accepted)]
    [InlineData(false, SuggestedActionStatus.Dismissed, GovernanceFindingStatus.Dismissed)]
    public async Task Decisions_update_only_the_suggestions_and_finding_in_the_actions_own_scope(
        bool accept, SuggestedActionStatus actionStatus, GovernanceFindingStatus findingStatus)
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var project = "action-scope-" + Guid.NewGuid().ToString("N");
        var findingKey = project + "-finding";
        var actionKey = project + "-action";
        var foreignUser = await CreateUserAsync("peer");
        var user = await CreateUserAsync("manager");
        var foreignFinding = Finding(foreignUser);
        var finding = Finding(user);
        var foreignAction = Action(foreignUser);
        var action = Action(user);
        var duplicate = Action(user);
        db.GovernanceFindings.AddRange(foreignFinding, finding);
        db.SuggestedActions.AddRange(foreignAction, action, duplicate);
        await db.SaveChangesAsync();

        services.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
            user.TenantId, user.Id, user.Username, user.Role,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [project], true);
        var service = services.GetRequiredService<ISuggestedActionService>();

        var result = accept
            ? (await service.AcceptAsync(action.Id, default)).Action
            : await service.DismissAsync(action.Id, default);

        Assert.Equal(actionStatus, result.Status);
        var storedActions = await db.SuggestedActions.AsNoTracking()
            .Where(item => item.ProjectId == project).ToDictionaryAsync(item => item.Id, item => item.Status);
        var storedFindings = await db.GovernanceFindings.AsNoTracking()
            .Where(item => item.ProjectId == project).ToDictionaryAsync(item => item.Id, item => item.Status);
        Assert.Equal(actionStatus, storedActions[action.Id]);
        Assert.Equal(SuggestedActionStatus.Superseded, storedActions[duplicate.Id]);
        Assert.Equal(SuggestedActionStatus.Pending, storedActions[foreignAction.Id]);
        Assert.Equal(findingStatus, storedFindings[finding.Id]);
        Assert.Equal(GovernanceFindingStatus.Open, storedFindings[foreignFinding.Id]);

        async Task<TenantUser> CreateUserAsync(string label)
        {
            var tenant = new Tenant { Slug = project + "-" + label, DisplayName = label };
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
            var account = SignedInDashboardFixture.CreateAdmin(tenant.Id, label, Guid.NewGuid().ToString("N"));
            db.TenantUsers.Add(account);
            await db.SaveChangesAsync();
            return account;
        }

        GovernanceFinding Finding(TenantUser account) => new()
        {
            TenantId = account.TenantId,
            OwnerUserId = account.Id,
            ProjectId = project,
            Type = GovernanceFindingType.ConflictCandidate,
            Title = "Conflict candidate",
            DedupKey = findingKey
        };

        SuggestedAction Action(TenantUser account) => new()
        {
            TenantId = account.TenantId,
            OwnerUserId = account.Id,
            ProjectId = project,
            Type = SuggestedActionType.ReviewConflictCandidate,
            Title = "Review conflict",
            DedupKey = actionKey,
            PayloadJson = JsonSerializer.Serialize(new { findingId = findingKey })
        };
    }
}
