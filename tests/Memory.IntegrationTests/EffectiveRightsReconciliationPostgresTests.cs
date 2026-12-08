using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Memory.IntegrationTests;

public sealed class EffectiveRightsReconciliationPostgresTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Batched_revisions_match_request_authority_for_ancestors_and_each_scope()
    {
        const string principal = "reconciliation-fixture";
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var prefix = $"rights-reconcile-{Guid.NewGuid():N}";
        var child = $"{prefix}-child";
        var firstParent = $"{prefix}-first";
        var secondParent = $"{prefix}-second";
        var sharedAncestor = $"{prefix}-ancestor";
        var discussionParent = $"{prefix}-discussion";
        var now = DateTimeOffset.UtcNow;

        db.ProjectHierarchies.AddRange(
            Edge(firstParent, child, true), Edge(secondParent, child, true),
            Edge(sharedAncestor, firstParent, true), Edge(sharedAncestor, secondParent, true),
            Edge(discussionParent, child, false));
        db.ProjectSecurityRevisions.AddRange(
            Revision(child, 1), Revision(firstParent, 2), Revision(secondParent, 4),
            Revision(sharedAncestor, 8), Revision(discussionParent, 16));
        await db.SaveChangesAsync();

        var projectKey = ProjectContext.IdentityKey(child.ToUpperInvariant());
        var owned = new EffectiveRightsRevisionScope(projectKey, owner.TenantId, owner.Id);
        var tenantWide = new EffectiveRightsRevisionScope(projectKey, owner.TenantId, null);
        var differentOwner = new EffectiveRightsRevisionScope(projectKey, owner.TenantId, Guid.NewGuid());
        var differentTenant = new EffectiveRightsRevisionScope(projectKey, Guid.NewGuid(), null);
        var missing = new EffectiveRightsRevisionScope(ProjectContext.IdentityKey(prefix), owner.TenantId, owner.Id);
        EffectiveRightsRevisionScope[] requests = [owned, tenantWide, differentOwner, differentTenant, missing];
        var results = await db.ReadEffectiveRightsGenerationsAsync(requests, default);

        results.Keys.Should().BeEquivalentTo(requests);
        foreach (var request in requests)
        {
            var authority = await db.ReadEffectiveRightsAuthorityAsync(request.ProjectKey, principal, ["metadata"],
                request.TenantId, request.OwnerUserId, default);
            results[request].Revisions.Should().Be(authority.Revisions);
            results[request].AuthorityStamp.Should().Be(authority.AuthorityStamp).And.HaveLength(64);
        }
        results.Values.Select(result => result.AuthorityStamp).Should().OnlyHaveUniqueItems();
        (await db.ReadEffectiveRightsGenerationsAsync(requests, default)).Should().BeEquivalentTo(results);
        results[owned].Revisions.Should().Be(new SecurityRevisionVector(15, 15, 15, 15));
        results[tenantWide].Revisions.Should().Be(results[owned].Revisions);
        results[differentOwner].Revisions.Should().Be(new SecurityRevisionVector(0, 0, 0, 0));
        results[differentTenant].Revisions.Should().Be(new SecurityRevisionVector(0, 0, 0, 0));
        results[missing].Revisions.Should().Be(new SecurityRevisionVector(0, 0, 0, 0));

        var evaluator = new EffectiveRightsEvaluator();
        var cached = new EffectiveRightsRequest(child, principal, ["metadata"], [], [], new(0, 0, 0, 0))
        {
            AuthorityScope = new(owner.TenantId, owner.Id)
        };
        var stale = evaluator.Evaluate(cached);
        var metrics = new CacheMetricsBuffer(TimeProvider.System);
        using var reconciler = new EffectiveRightsReconciliationHostedService(evaluator,
            environment.GetFactory().Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, metrics, NullLogger<EffectiveRightsReconciliationHostedService>.Instance);
        await reconciler.ReconcileAsync(default);
        evaluator.Evaluate(cached).Should().NotBeSameAs(stale);
        metrics.Snapshot().Should().ContainSingle().Which.Should().Match<CacheMetricBucket>(row =>
            row.Kind == CacheMetricKinds.EffectiveRightsReconciliation && row.TrafficClass == "application" &&
            row.Observations == 1 && row.Errors == 0 && row.Bypasses == 0);

        ProjectHierarchy Edge(string parent, string project, bool inheritable) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ParentProjectId = parent,
            ChildProjectId = project,
            Dimension = inheritable ? "authorization" : "discussion",
            AuthorizationInheritable = inheritable,
            CreatedAt = now,
            UpdatedAt = now
        };

        ProjectSecurityRevision Revision(string project, long revision) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            TopologyRevision = revision,
            PolicyRevision = revision,
            GrantRevision = revision,
            TagRevision = revision,
            UpdatedAt = now
        };
    }

    [DockerRequiredFact]
    public async Task Each_hosted_replica_reconciles_its_nonempty_cache_on_its_own_timer()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var project = $"rights-two-replicas-{Guid.NewGuid():N}";
        var unchangedProject = $"{project}-unchanged";
        var revision = new ProjectSecurityRevision
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            PolicyRevision = 1,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.ProjectSecurityRevisions.Add(revision);
        await db.SaveChangesAsync();

        var firstClock = new ReconciliationClock();
        var secondClock = new ReconciliationClock();
        using var firstHost = BuildReplica(configuration, firstClock);
        using var secondHost = BuildReplica(configuration, secondClock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Task.WhenAll(firstHost.StartAsync(deadline.Token), secondHost.StartAsync(deadline.Token));
        var firstTimer = await firstClock.Started.Task.WaitAsync(deadline.Token);
        var secondTimer = await secondClock.Started.Task.WaitAsync(deadline.Token);
        firstTimer.Period.Should().Be(TimeSpan.FromMinutes(1));
        secondTimer.Period.Should().Be(TimeSpan.FromMinutes(1));

        var firstCache = firstHost.Services.GetRequiredService<IEffectiveRightsEvaluator>();
        var secondCache = secondHost.Services.GetRequiredService<IEffectiveRightsEvaluator>();
        firstCache.Should().NotBeSameAs(secondCache);
        var firstMetrics = firstHost.Services.GetRequiredService<CacheMetricsBuffer>();
        var secondMetrics = secondHost.Services.GetRequiredService<CacheMetricsBuffer>();
        firstMetrics.BootId.Should().NotBe(secondMetrics.BootId);
        var projectScope = new EffectiveRightsRevisionScope(ProjectContext.IdentityKey(project), owner.TenantId, owner.Id);
        var controlScope = projectScope with { ProjectKey = ProjectContext.IdentityKey(unchangedProject) };
        var initial = await db.ReadEffectiveRightsGenerationsAsync([projectScope, controlScope], deadline.Token);
        var request = new EffectiveRightsRequest(project, "timer-fixture", ["metadata"], [], [], initial[projectScope].Revisions)
        {
            AuthorityScope = new(owner.TenantId, owner.Id),
            AuthorityStamp = initial[projectScope].AuthorityStamp
        };
        var control = request with
        {
            ProjectId = unchangedProject,
            Revisions = initial[controlScope].Revisions,
            AuthorityStamp = initial[controlScope].AuthorityStamp
        };
        var firstStale = firstCache.Evaluate(request);
        var secondStale = secondCache.Evaluate(request);
        var firstUnchanged = firstCache.Evaluate(control);
        var secondUnchanged = secondCache.Evaluate(control);

        revision.PolicyRevision = 2;
        await db.SaveChangesAsync(deadline.Token);
        var updated = await db.ReadEffectiveRightsGenerationsAsync([projectScope, controlScope], deadline.Token);
        updated[projectScope].Revisions.Should().Be(new SecurityRevisionVector(0, 2, 0, 0));
        updated[projectScope].AuthorityStamp.Should().NotBe(initial[projectScope].AuthorityStamp);
        updated[controlScope].Should().Be(initial[controlScope]);
        var current = request with
        {
            Revisions = updated[projectScope].Revisions,
            AuthorityStamp = updated[projectScope].AuthorityStamp
        };
        var firstCurrent = firstCache.Evaluate(current);
        var secondCurrent = secondCache.Evaluate(current);

        firstTimer.Tick();
        await AssertNonemptyBatchAsync(firstMetrics, deadline.Token);
        secondMetrics.Snapshot().Should().BeEmpty();
        secondCache.Evaluate(request).Should().BeSameAs(secondStale);
        firstCache.Evaluate(request).Should().NotBeSameAs(firstStale);
        firstCache.Evaluate(current).Should().BeSameAs(firstCurrent);
        firstCache.Evaluate(control).Should().BeSameAs(firstUnchanged);

        secondTimer.Tick();
        await AssertNonemptyBatchAsync(secondMetrics, deadline.Token);
        secondCache.Evaluate(request).Should().NotBeSameAs(secondStale);
        secondCache.Evaluate(current).Should().BeSameAs(secondCurrent);
        secondCache.Evaluate(control).Should().BeSameAs(secondUnchanged);

        await Task.WhenAll(firstHost.StopAsync(deadline.Token), secondHost.StopAsync(deadline.Token));
        firstTimer.IsDisposed.Should().BeTrue();
        secondTimer.IsDisposed.Should().BeTrue();
    }

    private static IHost BuildReplica(IConfiguration configuration, ReconciliationClock clock)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddConfiguration(configuration);
        builder.Services.AddMemoryApplication();
        builder.Services.AddMemoryInfrastructure(builder.Configuration, "mcp-server");
        // Run the registered reconciler through the host lifecycle without unrelated background jobs.
        foreach (var descriptor in builder.Services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService) &&
                     descriptor.ImplementationType != typeof(EffectiveRightsReconciliationHostedService)).ToArray())
            builder.Services.Remove(descriptor);
        builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
        return builder.Build();
    }

    private static async Task AssertNonemptyBatchAsync(CacheMetricsBuffer metrics, CancellationToken cancellationToken)
    {
        var rows = metrics.Snapshot();
        while (rows.Count == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
            rows = metrics.Snapshot();
        }

        rows.Should().ContainSingle().Which.Should().Match<CacheMetricBucket>(row =>
            row.Kind == CacheMetricKinds.EffectiveRightsReconciliation && row.TrafficClass == "application" &&
            row.Observations == 1 && row.Errors == 0 && row.Bypasses == 0);
    }

    private sealed class ReconciliationClock : TimeProvider
    {
        public TaskCompletionSource<ReconciliationTimer> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period == Timeout.InfiniteTimeSpan)
                return base.CreateTimer(callback, state, dueTime, period);

            var timer = new ReconciliationTimer(callback, state, period);
            Started.SetResult(timer);
            return timer;
        }
    }

    private sealed class ReconciliationTimer(TimerCallback callback, object? state, TimeSpan period) : ITimer
    {
        public TimeSpan Period { get; } = period;
        public bool IsDisposed { get; private set; }

        public void Tick() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => IsDisposed = true;
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
