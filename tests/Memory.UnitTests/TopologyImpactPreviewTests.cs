using FluentAssertions;
using Memory.Application;
using Memory.Domain;

namespace Memory.UnitTests;

public sealed class TopologyImpactPreviewTests
{
    private const string Principal = "self";
    private static readonly TopologyImpactPreviewRequest Request = new("target", "child", "organization", 4,
        ["read", "download", "manage"]);
    private static readonly AuthorizationTopologyEdge Target = new("Target", "Child", "organization", true, 4);

    [Fact]
    public void Preview_compares_only_the_selected_edge_and_does_not_poison_live_cache()
    {
        AuthorizationTopologyEdge[] edges = [Target, new("alternate", "child", "region", true, 2), new("outside", "other", "region", true, 1)];
        AuthorizationRule[] rules =
        [
            Rule("target", "read"), Rule("target", "download"), Rule("alternate", "download"), Rule("target", "manage"),
            Rule("child", "manage", AuthorizationEffect.Deny), Rule("alternate", "read", principal: "another-principal"),
            Rule("outside", "read")
        ];
        var evaluator = new EffectiveRightsEvaluator();
        var live = new EffectiveRightsRequest("child", Principal, Request.Rights, edges, rules, new(0, 0, 0, 0));
        var liveBefore = evaluator.Evaluate(live);

        var result = TopologyImpactPreview.Compare(Request, Principal, new(edges, rules), CancellationToken.None);

        result.Decisions.Should().BeEquivalentTo(new TopologyImpactPreviewDecision[]
        {
            new("read", true, false), new("download", true, true), new("manage", false, false)
        });
        evaluator.Evaluate(live).Should().BeSameAs(liveBefore);
        new EffectiveRightsEvaluator().Evaluate(live).Decisions.Should().Contain(x => x.Right == "read" && x.Allowed);
        edges[0].Should().BeSameAs(Target);
    }

    [Fact]
    public void Same_parent_alternate_dimension_preserves_inheritance()
    {
        AuthorizationTopologyEdge[] edges = [Target, Target with { Dimension = "region" }];

        var result = TopologyImpactPreview.Compare(Request, Principal, new(edges, [Rule("target", "read")]), CancellationToken.None);

        result.Decisions.Should().Contain(new TopologyImpactPreviewDecision("read", true, true));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("ambiguous")]
    [InlineData("cycle")]
    [InlineData("depth")]
    [InlineData("paths")]
    public void Incomplete_or_invalid_topology_cannot_return_a_partial_preview(string scenario)
    {
        AuthorizationTopologyEdge[] edges = scenario switch
        {
            "missing" => [Target with { AuthorizationInheritable = false }],
            "stale" => [Target with { Revision = 3 }],
            "ambiguous" => [Target, Target],
            "cycle" => [Target, new("child", "target", "region", true, 1)],
            "depth" => [Target, .. Enumerable.Range(0, 16).Select(i => new AuthorizationTopologyEdge($"deep-{i}",
                i == 0 ? "target" : $"deep-{i - 1}", "region", true, 1))],
            "paths" => [Target, .. Enumerable.Range(0, 7).SelectMany(i => new[]
            {
                new AuthorizationTopologyEdge($"north-{i}", i == 0 ? "target" : $"join-{i - 1}", "region", true, 1),
                new AuthorizationTopologyEdge($"south-{i}", i == 0 ? "target" : $"join-{i - 1}", "region", true, 1),
                new AuthorizationTopologyEdge($"join-{i}", $"north-{i}", "region", true, 1),
                new AuthorizationTopologyEdge($"join-{i}", $"south-{i}", "region", true, 1)
            })],
            _ => throw new InvalidOperationException()
        };

        Action preview = () => TopologyImpactPreview.Compare(Request, Principal, new(edges, []), CancellationToken.None);

        preview.Should().Throw<TopologyImpactPreviewUnavailableException>();
    }

    [Theory]
    [InlineData("*")]
    [InlineData("default")]
    [InlineData("shared")]
    [InlineData("user")]
    [InlineData("Child")]
    public void Special_or_ambiguous_target_scopes_are_rejected(string parent)
    {
        Action normalize = () => TopologyImpactPreview.Normalize(Request with { ParentProjectId = parent });
        Action normalizeEdge = () => TopologyImpactPreview.NormalizeEdge(new(parent, Request.ChildProjectId, Request.Dimension));

        normalize.Should().Throw<ArgumentException>();
        normalizeEdge.Should().Throw<ArgumentException>();
    }

    private static AuthorizationRule Rule(
        string project, string right, AuthorizationEffect effect = AuthorizationEffect.Allow, string principal = Principal)
        => new(project, principal, right, effect, AuthorizationRuleSource.PolicyDerived, "private-evidence");
}
