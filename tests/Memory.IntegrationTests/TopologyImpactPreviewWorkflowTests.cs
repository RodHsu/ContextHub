using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class TopologyImpactPreviewWorkflowTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    private const string Right = "download";
    private const string Dimension = "organization";

    [DockerRequiredFact]
    public async Task Preview_matches_the_current_right_and_preserves_exact_database_authority_and_live_cache()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await LoadOwner(db);
        var request = NewRequest();
        var alternate = $"{request.ChildProjectId}-alternate";
        var actorAccessor = SetOwner(scope, owner, request, alternate);
        var service = scope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
        await service.UpsertTopologyEdgeAsync(new(request.ParentProjectId.ToUpperInvariant(), request.ChildProjectId, Dimension, true, 0), CancellationToken.None);
        await service.UpsertTopologyEdgeAsync(new(alternate, request.ChildProjectId, "region", true, 0), CancellationToken.None);
        await service.UpsertPolicyAsync(new(null, request.ParentProjectId, "*", Right, AuthorizationEffect.Allow, "private-target", 0), CancellationToken.None);
        await service.UpsertExplicitGrantAsync(new(null, alternate, owner.Id.ToString("D"), "read", AuthorizationEffect.Allow, "private-alternate", 0), CancellationToken.None);
        var original = await service.EvaluateAsync(request.ChildProjectId, owner.Id.ToString("D"), request.Rights, null, null, CancellationToken.None);
        var outbox = db.AuthorityOutboxEvents.AsNoTracking().Where(item => item.ProjectId == request.ChildProjectId)
            .OrderBy(item => item.Sequence).Select(item => item.Id);
        var originalEvents = await outbox.ToArrayAsync();

        var result = await service.PreviewDisablingEdgeAsync(request, CancellationToken.None);

        result.Should().NotBeNull();
        result!.Decisions.Should().BeEquivalentTo(new TopologyImpactPreviewDecision[] { new(Right, true, false), new("read", true, true) });
        JsonSerializer.Serialize(result).Should().NotContain("private-").And.NotContain(owner.Id.ToString("D")).And.NotContain(alternate);
        (await service.EvaluateAsync(request.ChildProjectId, owner.Id.ToString("D"), request.Rights, null, null, CancellationToken.None)).Should().BeSameAs(original);
        var edge = await db.ProjectHierarchies.AsNoTracking().SingleAsync(edge => edge.ChildProjectId == request.ChildProjectId && edge.Dimension == Dimension);
        edge.Revision.Should().Be(1);
        edge.AuthorizationInheritable.Should().BeTrue();
        (await outbox.ToArrayAsync()).Should().Equal(originalEvents);
        db.Database.CurrentTransaction.Should().BeNull();

        var stale = () => service.PreviewDisablingEdgeAsync(request with { ExpectedRevision = 2 }, CancellationToken.None);
        var staleError = (await stale.Should().ThrowAsync<SafeEditConflictException>()).Which;
        staleError.Code.Should().Be(SafeEditConflictCodes.StaleReadVersion);
        staleError.CurrentRevision.Should().BeNull();
        var actor = actorAccessor.Current;
        actorAccessor.Current = actor with { AllowedProjectIds = [request.ChildProjectId] };
        var parentScopeDenied = () => service.PreviewDisablingEdgeAsync(request, CancellationToken.None);
        await parentScopeDenied.Should().ThrowAsync<UnauthorizedAccessException>();
        actorAccessor.Current = actor with { IsServiceActor = true };
        var broadIdentityDenied = () => service.PreviewDisablingEdgeAsync(request, CancellationToken.None);
        await broadIdentityDenied.Should().ThrowAsync<UnauthorizedAccessException>();

        // An equally scoped identity cannot discover another owner's edge or revision.
        var peer = new TenantUser
        {
            TenantId = owner.TenantId,
            Username = $"preview-peer-{Guid.NewGuid():N}",
            DisplayName = "Preview peer",
            Role = TenantUserRole.Owner,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.TenantUsers.Add(peer);
        await db.SaveChangesAsync();
        actorAccessor.Current = actor with { UserId = peer.Id, Username = peer.Username };
        (await service.PreviewDisablingEdgeAsync(request, CancellationToken.None)).Should().BeNull();
    }

    [DockerRequiredFact]
    public async Task Concurrent_policy_commit_cannot_change_the_captured_topology_preview_snapshot()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await LoadOwner(writer);
        var request = NewRequest();
        var actorAccessor = SetOwner(scope, owner, request);
        var writes = scope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
        await writes.UpsertTopologyEdgeAsync(new(request.ParentProjectId, request.ChildProjectId, Dimension, true, 0), CancellationToken.None);
        await writes.UpsertPolicyAsync(new(null, request.ParentProjectId, "*", Right, AuthorizationEffect.Allow, "policy-before", 0), CancellationToken.None);
        var policy = await writer.ProjectAuthorizationPolicies.AsNoTracking()
            .SingleAsync(row => row.ProjectId == request.ParentProjectId && row.OwnerUserId == owner.Id);

        var interceptor = new CommitAfterEdgeRead(async cancellationToken =>
        {
            await writes.UpsertPolicyAsync(new(policy.Id, request.ParentProjectId, "*", Right,
                AuthorizationEffect.Deny, "policy-after", 1), cancellationToken);
        });
        var options = new DbContextOptionsBuilder<MemoryDbContext>(scope.ServiceProvider.GetRequiredService<DbContextOptions<MemoryDbContext>>())
            .AddInterceptors(interceptor).Options;
        await using var reader = new MemoryDbContext(options);
        var service = new PlatformFoundationStore(reader, actorAccessor, scope.ServiceProvider.GetRequiredService<IClock>(),
            scope.ServiceProvider.GetRequiredService<IEffectiveRightsEvaluator>());

        var before = await service.PreviewDisablingEdgeAsync(request, CancellationToken.None);
        var after = await service.PreviewDisablingEdgeAsync(request, CancellationToken.None);

        interceptor.Committed.Should().BeTrue();
        before!.Decisions.Should().Contain(new TopologyImpactPreviewDecision(Right, true, false));
        after!.Decisions.Should().Contain(new TopologyImpactPreviewDecision(Right, false, false));
    }

    [DockerRequiredFact]
    public async Task Oversized_ancestor_frontier_returns_unavailable_without_partial_rights()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await LoadOwner(db);
        var request = NewRequest();
        SetOwner(scope, owner, request);
        var service = scope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
        await service.UpsertTopologyEdgeAsync(new(request.ParentProjectId, request.ChildProjectId, Dimension, true, 0), CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        db.ProjectHierarchies.AddRange(Enumerable.Range(0, 33).Select(i => new ProjectHierarchy
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ParentProjectId = $"{request.ParentProjectId}-{i}",
            ChildProjectId = request.ChildProjectId,
            Dimension = Dimension,
            AuthorizationInheritable = true,
            CreatedAt = now,
            UpdatedAt = now
        }));
        await db.SaveChangesAsync();

        var preview = () => service.PreviewDisablingEdgeAsync(request, CancellationToken.None);

        await preview.Should().ThrowAsync<TopologyImpactPreviewUnavailableException>();
        db.Database.CurrentTransaction.Should().BeNull();
    }

    private static TopologyImpactPreviewRequest NewRequest()
    {
        var parent = $"preview-parent-{Guid.NewGuid():N}";
        return new(parent, $"{parent}-child", Dimension, 1, [Right, "read"]);
    }

    private static Task<TenantUser> LoadOwner(MemoryDbContext db)
        => db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");

    private static IRequestActorAccessor SetOwner(IServiceScope scope, TenantUser owner, TopologyImpactPreviewRequest request, params string[] alternateProjects)
    {
        var accessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        accessor.Current = new(owner.TenantId, owner.Id, owner.Username, owner.Role,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [request.ParentProjectId, request.ChildProjectId, .. alternateProjects], true);
        return accessor;
    }

    private sealed class CommitAfterEdgeRead(Func<CancellationToken, Task> commit) : DbCommandInterceptor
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
