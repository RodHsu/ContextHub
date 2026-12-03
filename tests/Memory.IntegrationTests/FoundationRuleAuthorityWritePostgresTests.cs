using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class FoundationRuleAuthorityWritePostgresTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Policy_and_grant_writers_share_the_authority_lock_and_commit_both_first_revisions()
    {
        var services = environment.GetFactory().Services;
        using var observerScope = services.CreateScope();
        var observer = observerScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var owner = await LoadFixtureOwnerAsync(observer, token);
        var project = $"foundation-rule-write-{Guid.NewGuid():N}";
        var policy = CreateRule(project);
        var grant = CreateRule(project);
        (await observer.ProjectSecurityRevisions.AnyAsync(row => row.ProjectId == project, token)).Should().BeFalse();

        using var policyScope = CreateWriterScope(services, owner, project);
        using var grantScope = CreateWriterScope(services, owner, project);
        var policyPid = await PinConnectionAsync(policyScope, token);
        var grantPid = await PinConnectionAsync(grantScope, token);
        using var lockScope = services.CreateScope();
        var locker = lockScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        await using var transaction = await locker.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, token);
        await locker.AcquireTransactionLockAsync("project-authorization-topology", token);
        var policyWrite = WriteAsync(policyScope, isPolicy: true, policy, token);
        var grantWrite = WriteAsync(grantScope, isPolicy: false, grant, token);
        try
        {
            await WaitForBothWritersAsync(observer, policyPid, grantPid, token);
        }
        finally
        {
            await transaction.CommitAsync(CancellationToken.None);
            await Task.WhenAll(policyWrite, grantWrite);
        }

        (await policyWrite).Should().BeNull();
        (await grantWrite).Should().BeNull();
        var revision = await observer.ProjectSecurityRevisions.AsNoTracking().SingleAsync(row => row.ProjectId == project, token);
        revision.TenantId.Should().Be(owner.TenantId);
        revision.OwnerUserId.Should().Be(owner.Id);
        revision.PolicyRevision.Should().Be(1);
        revision.GrantRevision.Should().Be(1);
        revision.TopologyRevision.Should().Be(0);
        revision.TagRevision.Should().Be(0);
        var policyAudit = (await ReadRuleEventsAsync(observer, policy, token)).Should().ContainSingle().Which;
        var grantAudit = (await ReadRuleEventsAsync(observer, grant, token)).Should().ContainSingle().Which;
        AssertAudit(policyAudit, owner, policy, nameof(ProjectAuthorizationPolicy));
        AssertAudit(grantAudit, owner, grant, nameof(ProjectExplicitGrant));
        policyAudit.Should().Match<AuthorityOutboxEvent>(row => row.EventType == "Added" && row.AuthorityRevision == 1);
        grantAudit.Should().Match<AuthorityOutboxEvent>(row => row.EventType == "Added" && row.AuthorityRevision == 1);
    }

    [DockerRequiredFact]
    public Task Competing_policy_edits_commit_one_revision_and_the_rule_remains_project_bound()
        => VerifyCompetingEditsAsync(isPolicy: true);

    [DockerRequiredFact]
    public Task Competing_grant_edits_commit_one_revision_and_the_rule_remains_project_bound()
        => VerifyCompetingEditsAsync(isPolicy: false);

    private async Task VerifyCompetingEditsAsync(bool isPolicy)
    {
        var services = environment.GetFactory().Services;
        using var observerScope = services.CreateScope();
        var observer = observerScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var owner = await LoadFixtureOwnerAsync(observer, token);
        var project = $"foundation-rule-conflict-{Guid.NewGuid():N}";
        var initial = CreateRule(project);
        using (var initialScope = CreateWriterScope(services, owner, project))
            (await WriteAsync(initialScope, isPolicy, initial, token)).Should().BeNull();

        using var firstScope = CreateWriterScope(services, owner, project);
        using var secondScope = CreateWriterScope(services, owner, project);
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = UpdateAsync(firstScope, "private-first-evidence");
        var second = UpdateAsync(secondScope, "private-second-evidence");
        starting.SetResult();
        var attempts = await Task.WhenAll(first, second);
        attempts.Count(error => error is null).Should().Be(1);
        attempts.OfType<DbUpdateConcurrencyException>().Should().ContainSingle();

        var revision = await observer.ProjectSecurityRevisions.AsNoTracking().SingleAsync(row => row.ProjectId == project, token);
        revision.PolicyRevision.Should().Be(isPolicy ? 2 : 0);
        revision.GrantRevision.Should().Be(isPolicy ? 0 : 2);
        var events = await ReadRuleEventsAsync(observer, initial, token);
        events.Select(row => (row.EventType, row.AuthorityRevision)).Should().Equal(("Added", 1L), ("Modified", 2L));
        var aggregateType = isPolicy ? nameof(ProjectAuthorizationPolicy) : nameof(ProjectExplicitGrant);
        foreach (var audit in events)
            AssertAudit(audit, owner, initial, aggregateType);
        events[1].PayloadJson.Should().NotContain("private-first-evidence").And.NotContain("private-second-evidence");

        using var readScope = CreateWriterScope(services, owner, project);
        var effective = await readScope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>()
            .EvaluateAsync(project, initial.PrincipalId, [initial.Right], initial.ResourceType, initial.ResourceId, token);
        var decision = effective.Decisions.Should().ContainSingle().Which;
        decision.Allowed.Should().BeFalse();
        decision.Evidence.Should().Equal(attempts[0] is null ? "private-first-evidence" : "private-second-evidence");

        var otherProject = $"{project}-other";
        using (var moveScope = CreateWriterScope(services, owner, project, otherProject))
        {
            var move = initial with { ProjectId = otherProject, ExpectedRevision = 2 };
            (await WriteAsync(moveScope, isPolicy, move, token)).Should().BeOfType<DbUpdateConcurrencyException>();
            (await observer.ProjectSecurityRevisions.AnyAsync(row => row.ProjectId == otherProject, token)).Should().BeFalse();
            (await observer.AuthorityOutboxEvents.AnyAsync(row => row.ProjectId == otherProject, token)).Should().BeFalse();
        }

        using var equivalentScope = CreateWriterScope(services, owner, project);
        var equivalent = initial with { ProjectId = project.ToUpperInvariant(), ExpectedRevision = 2 };
        (await WriteAsync(equivalentScope, isPolicy, equivalent, token)).Should().BeNull();
        var finalEvents = await ReadRuleEventsAsync(observer, initial, token);
        finalEvents.Select(row => row.AuthorityRevision).Should().Equal(1L, 2L, 3L);

        async Task<Exception?> UpdateAsync(IServiceScope scope, string evidence)
        {
            await starting.Task.WaitAsync(token);
            return await WriteAsync(scope, isPolicy,
                initial with { ExpectedRevision = 1, Effect = AuthorizationEffect.Deny, EvidenceRef = evidence }, token);
        }
    }

    private static AuthorizationRuleUpsertRequest CreateRule(string project)
        => new(Guid.NewGuid(), project, "private-fixture-principal", "download", AuthorizationEffect.Allow, "private-fixture-evidence", 0,
            "File", "private-fixture-resource");

    private static Task<TenantUser> LoadFixtureOwnerAsync(MemoryDbContext db, CancellationToken token)
        => db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin", token);

    private static IServiceScope CreateWriterScope(IServiceProvider services, TenantUser owner, params string[] projects)
    {
        var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
            owner.TenantId, owner.Id, owner.Username, owner.Role, [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], projects,
            IsAuthenticated: true);
        return scope;
    }

    private static async Task<int> PinConnectionAsync(IServiceScope scope, CancellationToken token)
    {
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        await db.Database.OpenConnectionAsync(token);
        return ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
    }

    private static async Task WaitForBothWritersAsync(MemoryDbContext db, int policyPid, int grantPid, CancellationToken token)
    {
        while (true)
        {
            var waiting = await db.Database.SqlQuery<int>($"""
                SELECT 1 AS "Value"
                WHERE cardinality(pg_blocking_pids({policyPid})) > 0 AND cardinality(pg_blocking_pids({grantPid})) > 0
                """).AnyAsync(token);
            if (waiting)
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(50), token);
        }
    }

    private static Task<Exception?> WriteAsync(IServiceScope scope, bool isPolicy, AuthorizationRuleUpsertRequest request, CancellationToken token)
    {
        var store = scope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
        return Record.ExceptionAsync(() => isPolicy ? store.UpsertPolicyAsync(request, token) : store.UpsertExplicitGrantAsync(request, token));
    }

    private static Task<AuthorityOutboxEvent[]> ReadRuleEventsAsync(MemoryDbContext db, AuthorizationRuleUpsertRequest rule, CancellationToken token)
    {
        var id = rule.Id!.Value.ToString("D");
        return db.AuthorityOutboxEvents.AsNoTracking().Where(row => ProjectContext.Matches(row.ProjectId, rule.ProjectId) && row.AggregateId == id)
            .OrderBy(row => row.Sequence).ToArrayAsync(token);
    }

    private static void AssertAudit(AuthorityOutboxEvent audit, TenantUser owner, AuthorizationRuleUpsertRequest rule, string aggregateType)
    {
        audit.Category.Should().Be("Authorization");
        audit.AggregateType.Should().Be(aggregateType);
        audit.SecurityCritical.Should().BeTrue();
        audit.TenantId.Should().Be(owner.TenantId);
        audit.ProjectId.Should().Be(rule.ProjectId);
        using var details = JsonDocument.Parse(audit.PayloadJson);
        details.RootElement.GetProperty("aggregateId").GetString().Should().Be(rule.Id!.Value.ToString("D"));
        details.RootElement.GetProperty("authorityRevision").GetInt64().Should().Be(audit.AuthorityRevision);
        audit.PayloadJson.Should().NotContain(rule.PrincipalId).And.NotContain(rule.EvidenceRef).And.NotContain(rule.ResourceId!);
    }
}
