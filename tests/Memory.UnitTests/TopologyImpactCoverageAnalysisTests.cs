using FluentAssertions;
using Memory.Application;
using Memory.Domain;

namespace Memory.UnitTests;

public sealed class TopologyImpactCoverageAnalysisTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Peer = Guid.NewGuid();
    private static readonly Guid Target = Guid.NewGuid();
    private static readonly TopologyImpactCoverageRequest Request = new("root", "child", "organization", 7);

    [Fact]
    public void Compares_descendants_and_preserves_another_owners_parallel_edge()
    {
        var snapshot = new TopologyImpactCoverageSnapshot(Target,
            [
                Edge(Owner, "ROOT", "CHILD", id: Target, revision: 7),
                Edge(Owner, "child", "leaf"),
                Edge(Owner, "alternate", "child", dimension: "repository"),
                Edge(Peer, "root", "child"),
                Edge(Peer, "child", "peer-leaf")
            ],
            [
                Rule(Owner, "root", "*", "read", AuthorizationEffect.Allow),
                Rule(Owner, "root", "Named", "read", AuthorizationEffect.Deny),
                Rule(Owner, "alternate", "named", "READ", AuthorizationEffect.Allow),
                Rule(Owner, "root", "*", "write", AuthorizationEffect.Deny),
                Rule(Owner, "alternate", "*", "write", AuthorizationEffect.Allow)
            ]);

        var result = TopologyImpactCoverageAnalysis.Compare(Request, Owner, snapshot, default);

        result.Should().Be(new TopologyImpactCoverageResult(7,
            new(InspectedProjects: 2, EvaluatedDecisions: 6, Granted: 4, Revoked: 2),
            new(InspectedProjects: 3, EvaluatedDecisions: 9, Granted: 0, Revoked: 0)));
    }

    [Fact]
    public void A_wildcard_principal_class_stays_distinct_from_every_named_principal()
    {
        var snapshot = new TopologyImpactCoverageSnapshot(Target, [Edge(Owner, "root", "child", id: Target, revision: 7)],
            [
                Rule(Owner, "root", "*", "read", AuthorizationEffect.Allow),
                Rule(Owner, "child", "#coverage-fallback-0", "read", AuthorizationEffect.Deny)
            ]);

        var result = TopologyImpactCoverageAnalysis.Compare(Request, Owner, snapshot, default);

        result.Owner.Should().Be(new TopologyImpactCoverageScope(1, 2, 0, 1));
        result.Tenant.Should().Be(result.Owner);
    }

    [Fact]
    public void Rejects_mismatched_target_revision_and_duplicate_owner_target()
    {
        var target = Edge(Owner, "root", "child", id: Target, revision: 7);
        var snapshot = new TopologyImpactCoverageSnapshot(Target, [target], []);
        var duplicate = snapshot with { Edges = [target, Edge(Owner, "ROOT", "CHILD")] };
        var mismatched = snapshot with { TargetEdgeId = Guid.NewGuid() };

        Unavailable(duplicate);
        Unavailable(mismatched);
        Unavailable(snapshot, Request with { ExpectedRevision = 6 });
    }

    [Fact]
    public void Rejects_cycles_and_path_depth_overrun_even_without_rules()
    {
        var target = Edge(Owner, "root", "child", id: Target, revision: 7);
        var cycle = new TopologyImpactCoverageSnapshot(Target, [target, Edge(Peer, "child", "root")], []);
        var deep = new TopologyImpactCoverageSnapshot(Target,
            [target, Edge(Owner, "upstream-0", "root"), .. Enumerable.Range(1, 17)
                .Select(index => Edge(Owner, $"upstream-{index}", $"upstream-{index - 1}"))], []);

        Unavailable(cycle);
        Unavailable(deep);
    }

    [Fact]
    public void Rejects_decision_budget_overrun_across_both_authority_scopes()
    {
        var snapshot = new TopologyImpactCoverageSnapshot(Target,
            [Edge(Owner, "root", "child", id: Target, revision: 7),
                .. Enumerable.Range(0, 10).Select(index => Edge(Owner, "child", $"leaf-{index}"))],
            Enumerable.Range(0, 100).Select(index => Rule(Owner, "root", "*", $"right-{index}", AuthorizationEffect.Allow)).ToArray());

        Unavailable(snapshot);
    }

    [Fact]
    public void Rejects_a_rule_outside_the_authority_snapshot_or_with_a_resource_override()
    {
        var target = Edge(Owner, "root", "child", id: Target, revision: 7);
        var unrelated = Rule(Owner, "unrelated", "*", "read", AuthorizationEffect.Allow);
        var childRule = Rule(Owner, "child", "*", "read", AuthorizationEffect.Allow);
        var resourceRule = childRule with { Rule = childRule.Rule with { ResourceType = "File", ResourceId = "fixture" } };

        Unavailable(new(Target, [target], [unrelated]));
        Unavailable(new(Target, [target], [resourceRule]));
    }

    private static void Unavailable(TopologyImpactCoverageSnapshot snapshot, TopologyImpactCoverageRequest? request = null)
    {
        var compare = () => TopologyImpactCoverageAnalysis.Compare(request ?? Request, Owner, snapshot, default);
        compare.Should().Throw<TopologyImpactPreviewUnavailableException>();
    }

    private static TopologyImpactCoverageEdge Edge(
        Guid owner, string parent, string child, Guid? id = null, long revision = 1, string dimension = "organization")
        => new(id ?? Guid.NewGuid(), owner, new(parent, child, dimension, true, revision));

    private static TopologyImpactCoverageRule Rule(Guid owner, string project, string principal, string right, AuthorizationEffect effect)
        => new(owner, new(project, principal, right, effect, AuthorizationRuleSource.PolicyDerived, string.Empty));
}
