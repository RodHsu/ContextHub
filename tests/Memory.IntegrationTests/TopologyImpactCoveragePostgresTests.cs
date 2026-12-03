using System.Data;
using System.Data.Common;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class TopologyImpactCoveragePostgresTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    private const string Dimension = "organization";

    [DockerRequiredFact]
    public async Task Coverage_captures_exact_owner_edge_and_tenant_descendants_and_alternate_authority_only()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await LoadOwnerAsync(db);
        var now = DateTimeOffset.UtcNow;
        var request = NewRequest();
        var leaf = $"{request.ChildProjectId}-leaf";
        var end = $"{request.ChildProjectId}-end";
        var alternate = $"{request.ParentProjectId}-alternate";
        var foreignLeaf = $"{request.ChildProjectId}-foreign";
        var discussionLeaf = $"{request.ChildProjectId}-discussion";
        var otherTenant = new Tenant { Slug = foreignLeaf, DisplayName = "Other tenant", CreatedAt = now, UpdatedAt = now };
        var foreign = NewOwner(otherTenant.Id, now);
        var peer = NewOwner(owner.TenantId, now);
        db.Tenants.Add(otherTenant);
        db.TenantUsers.AddRange(peer, foreign);
        await db.SaveChangesAsync();

        var target = Edge(owner, request.ParentProjectId.ToUpperInvariant(), request.ChildProjectId, now);
        var duplicate = Edge(peer, request.ParentProjectId, request.ChildProjectId, now);
        var childToLeaf = Edge(peer, request.ChildProjectId, leaf, now);
        var leafToEnd = Edge(owner, leaf, end, now);
        var alternateToLeaf = Edge(peer, alternate, leaf, now);
        db.ProjectHierarchies.AddRange(target, duplicate, childToLeaf, leafToEnd, alternateToLeaf,
            Edge(foreign, request.ChildProjectId, foreignLeaf, now),
            Edge(owner, request.ChildProjectId, discussionLeaf, now, inheritable: false));
        var policy = Policy(owner, request.ParentProjectId, now);
        var peerPolicy = Policy(peer, alternate, now);
        var grant = Grant(owner, end, now);
        var resourcePolicy = Policy(owner, alternate, now);
        resourcePolicy.ResourceType = "File";
        resourcePolicy.ResourceId = "fixture-file";
        db.ProjectAuthorizationPolicies.AddRange(policy, peerPolicy, resourcePolicy,
            Policy(foreign, request.ParentProjectId, now), Policy(owner, discussionLeaf, now));
        db.ProjectExplicitGrants.Add(grant);
        var ownerVersion = Version(owner, request.ParentProjectId.ToUpperInvariant(), now);
        var peerVersion = Version(peer, alternate, now);
        var sameProjectPeerVersion = Version(peer, request.ParentProjectId, now);
        db.ProjectSecurityRevisions.AddRange(ownerVersion, peerVersion, sameProjectPeerVersion,
            Version(foreign, request.ParentProjectId, now), Version(owner, discussionLeaf, now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var projects = new[] { request.ParentProjectId, request.ChildProjectId, leaf, end, alternate };
        var outbox = db.AuthorityOutboxEvents.AsNoTracking().Where(item => projects.Contains(item.ProjectId))
            .OrderBy(item => item.Sequence).Select(item => item.Id);
        var originalEvents = await outbox.ToArrayAsync();
        var originalTarget = await db.ProjectHierarchies.AsNoTracking().SingleAsync(edge => edge.Id == target.Id);
        var result = await db.ReadTopologyImpactCoverageAsync(request, owner.TenantId, owner.Id, 5, 5, 3, CancellationToken.None);

        result.Should().NotBeNull();
        result!.TargetEdgeId.Should().Be(target.Id);
        result.Edges.Select(item => (item.Id, item.OwnerUserId)).Should().BeEquivalentTo(
            new[] { target, duplicate, childToLeaf, leafToEnd, alternateToLeaf }.Select(edge => (edge.Id, edge.OwnerUserId)));
        result.Rules.Should().BeEquivalentTo(new TopologyImpactCoverageRule[]
        {
            new(owner.Id, new(policy.ProjectId, policy.PrincipalId, policy.Right, policy.Effect,
                AuthorizationRuleSource.PolicyDerived, string.Empty)),
            new(peer.Id, new(peerPolicy.ProjectId, peerPolicy.PrincipalId, peerPolicy.Right, peerPolicy.Effect,
                AuthorizationRuleSource.PolicyDerived, string.Empty)),
            new(owner.Id, new(grant.ProjectId, grant.PrincipalId, grant.Right, grant.Effect,
                AuthorizationRuleSource.ExplicitGrant, string.Empty))
        });
        result.Versions.Should().BeEquivalentTo(new[] { ownerVersion, peerVersion, sameProjectPeerVersion }.Select(
            row => new TopologyImpactCoverageVersion(row.Id, row.OwnerUserId, row.ProjectId,
                row.TopologyRevision, row.PolicyRevision, row.GrantRevision)));
        db.Database.CurrentTransaction.Should().BeNull();
        db.ChangeTracker.Entries().Should().BeEmpty();
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var locked = await db.ReadTopologyImpactCoverageForApplyAsync(request, owner.TenantId, owner.Id, 5, 5, 3, CancellationToken.None);
            locked.Should().BeEquivalentTo(result);
            db.Database.CurrentTransaction.Should().BeSameAs(transaction);
        }
        (await outbox.ToArrayAsync()).Should().Equal(originalEvents);
        (await db.ProjectHierarchies.AsNoTracking().SingleAsync(edge => edge.Id == target.Id))
            .Should().BeEquivalentTo(originalTarget);
    }

    [DockerRequiredFact]
    public async Task Missing_and_stale_targets_and_each_budget_fail_closed()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await LoadOwnerAsync(db);
        var request = NewRequest();
        var leaf = $"{request.ChildProjectId}-leaf";
        var alternate = $"{request.ParentProjectId}-alternate";
        var now = DateTimeOffset.UtcNow;
        var target = Edge(owner, request.ParentProjectId, request.ChildProjectId, now);
        db.ProjectHierarchies.AddRange(target,
            Edge(owner, request.ChildProjectId, leaf, now), Edge(owner, alternate, leaf, now));
        db.ProjectAuthorizationPolicies.Add(Policy(owner, request.ParentProjectId, now));
        db.ProjectExplicitGrants.Add(Grant(owner, leaf, now));
        db.ProjectSecurityRevisions.AddRange(Version(owner, request.ParentProjectId, now), Version(owner, leaf, now));
        await db.SaveChangesAsync();

        (await db.ReadTopologyImpactCoverageAsync(request, owner.TenantId, Guid.NewGuid(), 4, 3, 2, CancellationToken.None))
            .Should().BeNull();
        (await ReadAsync(request with { Dimension = Dimension.ToUpperInvariant() })).Should().BeNull();
        var stale = await Assert.ThrowsAsync<SafeEditConflictException>(() => ReadAsync(request with { ExpectedRevision = 2 }));
        stale.Code.Should().Be(SafeEditConflictCodes.StaleReadVersion);
        stale.CurrentRevision.Should().BeNull();

        await Assert.ThrowsAsync<TopologyImpactPreviewUnavailableException>(() => ReadAsync(request, projects: 1));
        await Assert.ThrowsAsync<TopologyImpactPreviewUnavailableException>(() => ReadAsync(request, projects: 3));
        await Assert.ThrowsAsync<TopologyImpactPreviewUnavailableException>(() => ReadAsync(request, edges: 2));
        await Assert.ThrowsAsync<TopologyImpactPreviewUnavailableException>(() => ReadAsync(request, rules: 1));
        db.Database.CurrentTransaction.Should().BeNull();
        (await ReadAsync(request))!.TargetEdgeId.Should().Be(target.Id);

        await Assert.ThrowsAsync<TopologyImpactPreviewUnavailableException>(() => ReadForApplyAsync(request));
        await using (var existing = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead))
        {
            await Assert.ThrowsAsync<TopologyImpactPreviewUnavailableException>(() => ReadAsync(request));
            await Assert.ThrowsAsync<TopologyImpactPreviewUnavailableException>(() => ReadForApplyAsync(request));
            db.Database.CurrentTransaction.Should().BeSameAs(existing);
        }
        await using (var existing = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            using var ambient = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
            await Assert.ThrowsAsync<TopologyImpactPreviewUnavailableException>(() => ReadForApplyAsync(request));
            db.Database.CurrentTransaction.Should().BeSameAs(existing);
        }

        db.ProjectSecurityRevisions.Add(Version(owner, alternate, now));
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<TopologyImpactPreviewUnavailableException>(() => ReadAsync(request));

        Task<TopologyImpactCoverageSnapshot?> ReadAsync(TopologyImpactCoverageRequest input,
            int projects = 4, int edges = 3, int rules = 2)
            => db.ReadTopologyImpactCoverageAsync(input, owner.TenantId, owner.Id, projects, edges, rules, CancellationToken.None);

        Task<TopologyImpactCoverageSnapshot?> ReadForApplyAsync(TopologyImpactCoverageRequest input)
            => db.ReadTopologyImpactCoverageForApplyAsync(input, owner.TenantId, owner.Id, 4, 3, 2, CancellationToken.None);
    }

    [DockerRequiredFact]
    public async Task Concurrent_policy_commit_does_not_change_the_captured_coverage_snapshot()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var owner = await LoadOwnerAsync(db);
        var request = NewRequest();
        var now = DateTimeOffset.UtcNow;
        var policy = Policy(owner, request.ParentProjectId, now);
        db.ProjectHierarchies.Add(Edge(owner, request.ParentProjectId, request.ChildProjectId, now));
        db.ProjectAuthorizationPolicies.Add(policy);
        await db.SaveChangesAsync();

        var interceptor = new CommitAfterTargetRead(async token =>
        {
            policy.Effect = AuthorizationEffect.Deny;
            await db.SaveChangesAsync(token);
        });
        var options = new DbContextOptionsBuilder<MemoryDbContext>(services.GetRequiredService<DbContextOptions<MemoryDbContext>>())
            .AddInterceptors(interceptor).Options;
        await using var reader = new MemoryDbContext(options);
        var before = await reader.ReadTopologyImpactCoverageAsync(request, owner.TenantId, owner.Id, 2, 1, 1, CancellationToken.None);
        var after = await reader.ReadTopologyImpactCoverageAsync(request, owner.TenantId, owner.Id, 2, 1, 1, CancellationToken.None);

        interceptor.Committed.Should().BeTrue();
        before!.Rules.Should().ContainSingle().Which.Rule.Effect.Should().Be(AuthorizationEffect.Allow);
        after!.Rules.Should().ContainSingle().Which.Rule.Effect.Should().Be(AuthorizationEffect.Deny);
    }

    [DockerRequiredFact]
    public async Task Apply_coverage_waits_for_the_authority_writer_before_reading_versions()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var owner = await LoadOwnerAsync(db);
        var request = NewRequest();
        var now = DateTimeOffset.UtcNow;
        var policy = Policy(owner, request.ParentProjectId, now);
        var version = Version(owner, request.ParentProjectId, now);
        db.ProjectHierarchies.Add(Edge(owner, request.ParentProjectId, request.ChildProjectId, now));
        db.ProjectAuthorizationPolicies.Add(policy);
        db.ProjectSecurityRevisions.Add(version);
        await db.SaveChangesAsync();

        var interceptor = new ObserveCoverageLock();
        var options = new DbContextOptionsBuilder<MemoryDbContext>(services.GetRequiredService<DbContextOptions<MemoryDbContext>>())
            .AddInterceptors(interceptor).Options;
        await using var reader = new MemoryDbContext(options);
        await using var readTransaction = await reader.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        Task<TopologyImpactCoverageSnapshot?> pending;
        await using (var writeTransaction = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await db.AcquireTransactionLockAsync(PlatformFoundationStore.AuthorizationWriteLockKey);
            policy.Effect = AuthorizationEffect.Deny;
            version.PolicyRevision++;
            await db.SaveChangesAsync();

            pending = reader.ReadTopologyImpactCoverageForApplyAsync(request, owner.TenantId, owner.Id, 2, 1, 1, CancellationToken.None);
            await interceptor.Attempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            interceptor.ReadBeforeLock.Should().BeFalse();
            pending.IsCompleted.Should().BeFalse();
            await writeTransaction.CommitAsync();
        }

        var result = await pending;
        result!.Rules.Should().ContainSingle().Which.Rule.Effect.Should().Be(AuthorizationEffect.Deny);
        result.Versions.Should().ContainSingle().Which.Policy.Should().Be(version.PolicyRevision);
        reader.Database.CurrentTransaction.Should().BeSameAs(readTransaction);
    }

    private static TopologyImpactCoverageRequest NewRequest()
    {
        var parent = $"coverage-parent-{Guid.NewGuid():N}";
        return new(parent, $"{parent}-child", Dimension, 1);
    }

    private static Task<TenantUser> LoadOwnerAsync(MemoryDbContext db)
        => db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");

    private static TenantUser NewOwner(Guid tenantId, DateTimeOffset now) => new()
    {
        TenantId = tenantId,
        Username = $"coverage-owner-{Guid.NewGuid():N}",
        DisplayName = "Coverage owner",
        Role = TenantUserRole.Owner,
        CreatedAt = now,
        UpdatedAt = now
    };

    private static ProjectHierarchy Edge(TenantUser owner, string parent, string child, DateTimeOffset now, bool inheritable = true) => new()
    {
        TenantId = owner.TenantId,
        OwnerUserId = owner.Id,
        ParentProjectId = parent,
        ChildProjectId = child,
        Dimension = Dimension,
        AuthorizationInheritable = inheritable,
        CreatedAt = now,
        UpdatedAt = now
    };

    private static ProjectAuthorizationPolicy Policy(TenantUser owner, string project, DateTimeOffset now) => new()
    {
        TenantId = owner.TenantId,
        OwnerUserId = owner.Id,
        ProjectId = project,
        PrincipalId = "*",
        Right = "read",
        Effect = AuthorizationEffect.Allow,
        EvidenceRef = "private-policy",
        CreatedAt = now,
        UpdatedAt = now
    };

    private static ProjectExplicitGrant Grant(TenantUser owner, string project, DateTimeOffset now) => new()
    {
        TenantId = owner.TenantId,
        OwnerUserId = owner.Id,
        ProjectId = project,
        PrincipalId = "reviewer",
        Right = "write",
        Effect = AuthorizationEffect.Deny,
        EvidenceRef = "private-grant",
        CreatedAt = now,
        UpdatedAt = now
    };

    private static ProjectSecurityRevision Version(TenantUser owner, string project, DateTimeOffset now) => new()
    {
        TenantId = owner.TenantId,
        OwnerUserId = owner.Id,
        ProjectId = project,
        TopologyRevision = 2,
        PolicyRevision = 3,
        GrantRevision = 4,
        UpdatedAt = now
    };

    private sealed class ObserveCoverageLock : DbCommandInterceptor
    {
        public TaskCompletionSource Attempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ReadBeforeLock { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Attempted.Task.IsCompleted)
                ReadBeforeLock = true;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
                Attempted.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CommitAfterTargetRead(Func<CancellationToken, Task> commit) : DbCommandInterceptor
    {
        public bool Committed { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!Committed && command.CommandText.Contains("FROM project_hierarchies", StringComparison.OrdinalIgnoreCase))
            {
                await commit(cancellationToken);
                Committed = true;
            }
            return result;
        }
    }
}
