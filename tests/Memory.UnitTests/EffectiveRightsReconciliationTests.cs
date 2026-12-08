using FluentAssertions;
using Memory.Application;
using Memory.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Memory.UnitTests;

public sealed class EffectiveRightsReconciliationTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid OtherTenant = Guid.NewGuid();
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid OtherOwner = Guid.NewGuid();
    private static readonly SecurityRevisionVector Earlier = new(1, 2, 3, 4);
    private static readonly SecurityRevisionVector Current = new(1, 3, 3, 4);

    [Fact]
    public async Task Each_replica_removes_only_entries_in_the_changed_authority_scope()
    {
        var first = new EffectiveRightsEvaluator();
        var second = new EffectiveRightsEvaluator();
        var stale = Request("Project-A");
        var equivalent = Request("PROJECT-A", right: "download");
        var unaffected = new[]
        {
            Request("Project-A", tenant: OtherTenant),
            Request("Project-A", owner: OtherOwner),
            Request("Project-B"),
            Request("Project-C")
        };
        var changed = Scope(stale);
        var firstStale = first.Evaluate(stale);
        var firstEquivalent = first.Evaluate(equivalent);
        var secondStale = second.Evaluate(stale);
        var firstUnaffected = unaffected.Select(first.Evaluate).ToArray();
        var secondUnaffected = unaffected.Select(second.Evaluate).ToArray();

        Task<IReadOnlyDictionary<EffectiveRightsRevisionScope, SecurityRevisionVector>> Read(
            IReadOnlyList<EffectiveRightsRevisionScope> scopes, CancellationToken cancellationToken)
        {
            scopes.Should().OnlyHaveUniqueItems();
            return Task.FromResult<IReadOnlyDictionary<EffectiveRightsRevisionScope, SecurityRevisionVector>>(
                scopes.Where(scope => scope.ProjectKey != ProjectContext.IdentityKey("Project-C"))
                    .ToDictionary(scope => scope, scope => scope == changed ? Current : Earlier));
        }

        (await first.ReconcileCacheBatchAsync(Read, default)).Should().Be(2);
        second.Evaluate(stale).Should().BeSameAs(secondStale);
        (await second.ReconcileCacheBatchAsync(Read, default)).Should().Be(1);
        first.Evaluate(stale).Should().NotBeSameAs(firstStale);
        first.Evaluate(equivalent).Should().NotBeSameAs(firstEquivalent);
        second.Evaluate(stale).Should().NotBeSameAs(secondStale);
        for (var index = 0; index < unaffected.Length; index++)
        {
            first.Evaluate(unaffected[index]).Should().BeSameAs(firstUnaffected[index]);
            second.Evaluate(unaffected[index]).Should().BeSameAs(secondUnaffected[index]);
        }
    }

    [Fact]
    public async Task Authority_stamp_keeps_cache_generations_distinct_and_retires_only_the_old_generation()
    {
        var cache = new EffectiveRightsEvaluator();
        var previous = Request("Project-A") with { AuthorityStamp = "earlier-fixture" };
        var current = previous with { AuthorityStamp = "current-fixture" };
        var unaffected = Request("Project-B") with { AuthorityStamp = "unaffected-fixture" };
        var oldResult = cache.Evaluate(previous);
        var newResult = cache.Evaluate(current);
        var unaffectedResult = cache.Evaluate(unaffected);

        newResult.Should().BeEquivalentTo(oldResult);
        newResult.Should().NotBeSameAs(oldResult);
        cache.Evaluate(current).Should().BeSameAs(newResult);
        var generations = new Dictionary<EffectiveRightsRevisionScope, EffectiveRightsAuthorityGeneration>
        {
            [Scope(current)] = new(current.Revisions, current.AuthorityStamp),
            [Scope(unaffected)] = new(unaffected.Revisions, unaffected.AuthorityStamp)
        };

        (await cache.ReconcileAuthorityCacheBatchAsync((_, _) =>
            Task.FromResult<IReadOnlyDictionary<EffectiveRightsRevisionScope, EffectiveRightsAuthorityGeneration>>(generations), default))
            .Should().Be(1);

        cache.Evaluate(previous).Should().NotBeSameAs(oldResult);
        cache.Evaluate(current).Should().BeSameAs(newResult);
        cache.Evaluate(unaffected).Should().BeSameAs(unaffectedResult);
    }

    [Fact]
    public async Task Revision_read_cannot_remove_a_newer_result_or_a_replacement_at_the_same_key()
    {
        var cache = new EffectiveRightsEvaluator();
        var request = Request("Project-A");
        var initial = cache.Evaluate(request);
        var pending = new TaskCompletionSource<IReadOnlyDictionary<EffectiveRightsRevisionScope, SecurityRevisionVector>>();
        var batch = cache.ReconcileCacheBatchAsync((_, _) => pending.Task, default);

        cache.InvalidateProject("project-a");
        var replacement = cache.Evaluate(request);
        var latestRequest = request with { Revisions = Current };
        var latest = cache.Evaluate(latestRequest);
        pending.SetResult(new Dictionary<EffectiveRightsRevisionScope, SecurityRevisionVector> { [Scope(request)] = Current });

        (await batch).Should().Be(0);
        replacement.Should().NotBeSameAs(initial);
        cache.Evaluate(request).Should().BeSameAs(replacement);
        cache.Evaluate(latestRequest).Should().BeSameAs(latest);
    }

    [Fact]
    public async Task Failed_reads_remove_nothing_and_a_later_bounded_batch_makes_progress()
    {
        var cache = new EffectiveRightsEvaluator();
        var requests = Enumerable.Range(0, 80).Select(index => Request($"Project-{index}")).ToArray();
        var initial = requests.Select(cache.Evaluate).ToArray();
        var firstBatch = new HashSet<EffectiveRightsRevisionScope>();
        var secondBatch = new HashSet<EffectiveRightsRevisionScope>();

        await FluentActions.Awaiting(() => cache.ReconcileCacheBatchAsync((scopes, _) =>
        {
            firstBatch.UnionWith(scopes);
            throw new InvalidOperationException("database unavailable");
        }, default)).Should().ThrowAsync<InvalidOperationException>();
        firstBatch.Should().HaveCount(64);
        for (var index = 0; index < requests.Length; index++)
            cache.Evaluate(requests[index]).Should().BeSameAs(initial[index]);

        var removed = await cache.ReconcileCacheBatchAsync((scopes, _) =>
        {
            secondBatch.UnionWith(scopes);
            return Task.FromResult<IReadOnlyDictionary<EffectiveRightsRevisionScope, SecurityRevisionVector>>(
                scopes.ToDictionary(scope => scope, _ => Current));
        }, default);
        secondBatch.Should().HaveCount(64);
        secondBatch.Except(firstBatch).Should().HaveCount(16);
        removed.Should().Be(64);
    }

    [Fact]
    public async Task Cancellation_during_read_preserves_the_cache_even_if_the_provider_completes()
    {
        var cache = new EffectiveRightsEvaluator();
        var request = Request("Project-A");
        var initial = cache.Evaluate(request);
        var pending = new TaskCompletionSource<IReadOnlyDictionary<EffectiveRightsRevisionScope, SecurityRevisionVector>>();
        using var stopping = new CancellationTokenSource();
        var batch = cache.ReconcileCacheBatchAsync((_, token) =>
        {
            token.Should().Be(stopping.Token);
            return pending.Task;
        }, stopping.Token);
        await stopping.CancelAsync();
        pending.SetResult(new Dictionary<EffectiveRightsRevisionScope, SecurityRevisionVector> { [Scope(request)] = Current });

        await FluentActions.Awaiting(() => batch).Should().ThrowAsync<OperationCanceledException>();
        cache.Evaluate(request).Should().BeSameAs(initial);
    }

    [Fact]
    public async Task An_empty_cache_does_not_read_authority()
    {
        var cache = new EffectiveRightsEvaluator();
        (await cache.ReconcileCacheBatchAsync((_, _) => throw new InvalidOperationException(), default)).Should().Be(0);
    }

    [Fact]
    public async Task Reconciliation_records_idle_and_failed_batches_but_not_host_shutdown()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var cache = new EffectiveRightsEvaluator();
        var metrics = new CacheMetricsBuffer(TimeProvider.System);
        using var reconciler = new EffectiveRightsReconciliationHostedService(cache,
            services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, metrics, NullLogger<EffectiveRightsReconciliationHostedService>.Instance);

        await reconciler.ReconcileAsync(default);
        var request = Request("Project-A");
        var before = cache.Evaluate(request);
        await FluentActions.Awaiting(() => reconciler.ReconcileAsync(default)).Should().ThrowAsync<InvalidOperationException>();
        cache.Evaluate(request).Should().BeSameAs(before);

        await FluentActions.Awaiting(() => reconciler.ReconcileAsync(new CancellationToken(canceled: true)))
            .Should().ThrowAsync<OperationCanceledException>();

        var rows = metrics.Snapshot();
        rows.Should().OnlyContain(row => row.Kind == CacheMetricKinds.EffectiveRightsReconciliation && row.TrafficClass == "application");
        rows.Sum(row => row.Bypasses).Should().Be(1);
        rows.Sum(row => row.Errors).Should().Be(1);
        rows.Sum(row => row.Observations).Should().Be(0);
    }

    [Theory]
    [InlineData("mcp-server", 1)]
    [InlineData("chatgpt-gateway", 1)]
    [InlineData("worker", 1)]
    [InlineData("integration-tests", 0)]
    public void Database_hosts_register_one_local_reconciler(string serviceName, int expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = "Host=localhost;Database=fixture;Username=fixture",
            ["ConnectionStrings:Redis"] = "localhost:6379"
        }).Build();
        var services = new ServiceCollection();
        services.AddMemoryApplication();
        services.AddMemoryInfrastructure(configuration, serviceName);
        services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType == typeof(EffectiveRightsReconciliationHostedService)).Should().HaveCount(expected);
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IEffectiveRightsEvaluator) &&
            descriptor.ImplementationType == typeof(EffectiveRightsEvaluator) && descriptor.Lifetime == ServiceLifetime.Singleton);
    }

    private static EffectiveRightsRequest Request(string project, Guid? tenant = null, Guid? owner = null,
        string right = "metadata") =>
        new(project, "principal", [right], [], [], Earlier) { AuthorityScope = new(tenant ?? Tenant, owner ?? Owner) };

    private static EffectiveRightsRevisionScope Scope(EffectiveRightsRequest request) =>
        new(ProjectContext.IdentityKey(request.ProjectId), request.AuthorityScope.TenantId, request.AuthorityScope.OwnerUserId);
}
