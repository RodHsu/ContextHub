using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
        var results = await db.ReadEffectiveRightsRevisionsAsync(requests, default);

        results.Keys.Should().BeEquivalentTo(requests);
        foreach (var request in requests)
        {
            var authority = await db.ReadEffectiveRightsAuthorityAsync(request.ProjectKey, principal, ["metadata"],
                request.TenantId, request.OwnerUserId, default);
            results[request].Should().Be(authority.Revisions);
        }
        results[owned].Should().Be(new SecurityRevisionVector(15, 15, 15, 15));
        results[tenantWide].Should().Be(results[owned]);
        results[differentOwner].Should().Be(new SecurityRevisionVector(0, 0, 0, 0));
        results[differentTenant].Should().Be(new SecurityRevisionVector(0, 0, 0, 0));
        results[missing].Should().Be(new SecurityRevisionVector(0, 0, 0, 0));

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
}
