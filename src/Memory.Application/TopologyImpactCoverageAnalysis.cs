using System.Globalization;

namespace Memory.Application;

internal static class TopologyImpactCoverageAnalysis
{
    internal const int MaxEvaluatedDecisions = 2048;

    internal static TopologyImpactCoverageResult Compare(
        TopologyImpactCoverageRequest request, Guid ownerUserId, TopologyImpactCoverageSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ownerUserId == Guid.Empty || snapshot.TargetEdgeId == Guid.Empty ||
            snapshot.Edges.Count > TopologyImpactCoverageLimits.MaxEdges || snapshot.Rules.Count > TopologyImpactCoverageLimits.MaxRules ||
            snapshot.Edges.Any(row => row.Id == Guid.Empty || row.OwnerUserId == Guid.Empty || !ValidEdge(row.Edge)) ||
            snapshot.Edges.Select(row => row.Id).Distinct().Count() != snapshot.Edges.Count)
            throw new TopologyImpactPreviewUnavailableException();

        var projects = snapshot.Edges.SelectMany(row => new[] { row.Edge.ParentProjectId, row.Edge.ChildProjectId })
            .ToHashSet(ProjectContext.IdentityComparer);
        if (projects.Count > TopologyImpactCoverageLimits.MaxProjects ||
            snapshot.Rules.Any(row => row.OwnerUserId == Guid.Empty || !ValidRule(row.Rule) || !projects.Contains(row.Rule.ProjectId)))
            throw new TopologyImpactPreviewUnavailableException();

        var exactTarget = snapshot.Edges.Where(row => row.OwnerUserId == ownerUserId &&
            row.Edge.Dimension == request.Dimension &&
            ProjectContext.Matches(row.Edge.ParentProjectId, request.ParentProjectId) &&
            ProjectContext.Matches(row.Edge.ChildProjectId, request.ChildProjectId)).Take(2).ToArray();
        if (exactTarget.Length != 1 || exactTarget[0].Id != snapshot.TargetEdgeId ||
            exactTarget[0].Edge.Revision != request.ExpectedRevision)
            throw new TopologyImpactPreviewUnavailableException();

        var remaining = MaxEvaluatedDecisions;
        var owner = CompareScope(request.ChildProjectId, snapshot.TargetEdgeId,
            snapshot.Edges.Where(row => row.OwnerUserId == ownerUserId).ToArray(),
            snapshot.Rules.Where(row => row.OwnerUserId == ownerUserId).Select(row => row.Rule).ToArray(),
            ref remaining, cancellationToken);
        var tenant = CompareScope(request.ChildProjectId, snapshot.TargetEdgeId, snapshot.Edges,
            snapshot.Rules.Select(row => row.Rule).ToArray(), ref remaining, cancellationToken);
        return new(request.ExpectedRevision, owner, tenant);
    }

    private static TopologyImpactCoverageScope CompareScope(
        string child, Guid targetEdgeId, IReadOnlyList<TopologyImpactCoverageEdge> edges,
        IReadOnlyList<AuthorizationRule> rules, ref int remaining, CancellationToken cancellationToken)
    {
        var beforeEdges = edges.Select(row => row.Edge).ToArray();
        var afterEdges = edges.Where(row => row.Id != targetEdgeId).Select(row => row.Edge).ToArray();
        var parents = beforeEdges.ToLookup(edge => edge.ChildProjectId, edge => edge.ParentProjectId, ProjectContext.IdentityComparer);
        var children = beforeEdges.ToLookup(edge => edge.ParentProjectId, edge => edge.ChildProjectId, ProjectContext.IdentityComparer);
        var projects = ReachableFrom(child, children, cancellationToken);
        var fallbackPrincipal = FindWildcardRepresentative(rules);
        var granted = 0;
        var revoked = 0;
        var evaluated = 0;

        foreach (var project in projects)
        {
            TopologyImpactPreview.EnsureGraphBudget(project, beforeEdges, cancellationToken);
            var relevant = ReachableFrom(project, parents, cancellationToken);
            var applicable = rules.Where(rule => relevant.Contains(rule.ProjectId)).ToArray();
            var comparisons = DecisionsByPrincipal(applicable, fallbackPrincipal);
            foreach (var (principal, rights) in comparisons)
            {
                cancellationToken.ThrowIfCancellationRequested();
                remaining -= rights.Count;
                if (remaining < 0)
                    throw new TopologyImpactPreviewUnavailableException();

                var principalRules = applicable.Where(rule => rule.PrincipalId == "*" ||
                    string.Equals(rule.PrincipalId, principal, StringComparison.OrdinalIgnoreCase)).ToArray();
                var request = new EffectiveRightsRequest(project, principal, rights,
                    beforeEdges, principalRules, new(0, 0, 0, 0));
                var before = EffectiveRightsEvaluator.EvaluateWithoutCache(request).Decisions;
                cancellationToken.ThrowIfCancellationRequested();
                var after = EffectiveRightsEvaluator.EvaluateWithoutCache(request with { Edges = afterEdges }).Decisions;
                cancellationToken.ThrowIfCancellationRequested();
                evaluated += rights.Count;
                for (var index = 0; index < before.Count; index++)
                {
                    if (before[index].Allowed == after[index].Allowed)
                        continue;
                    if (after[index].Allowed)
                        granted++;
                    else
                        revoked++;
                }
            }
        }

        return new(projects.Count, evaluated, granted, revoked);
    }

    private static Dictionary<string, List<string>> DecisionsByPrincipal(
        IReadOnlyList<AuthorizationRule> rules, string fallbackPrincipal)
    {
        var comparisons = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var right in rules.GroupBy(rule => rule.Right, StringComparer.OrdinalIgnoreCase))
        {
            // Unnamed principals share one class for this right. Without a wildcard
            // rule that entire class remains denied, so there is no comparison to run.
            var principals = right.Select(rule => rule.PrincipalId == "*" ? fallbackPrincipal : rule.PrincipalId)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var principal in principals)
            {
                if (!comparisons.TryGetValue(principal, out var rights))
                    comparisons.Add(principal, rights = []);
                rights.Add(right.Key);
            }
        }

        return comparisons;
    }

    private static string FindWildcardRepresentative(IReadOnlyList<AuthorizationRule> rules)
    {
        var named = rules.Select(rule => rule.PrincipalId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The names are finite, so one of these distinct candidates must fall outside the set.
        return Enumerable.Range(0, named.Count + 1)
            .Select(index => "#coverage-fallback-" + index.ToString(CultureInfo.InvariantCulture))
            .First(candidate => !named.Contains(candidate));
    }

    private static HashSet<string> ReachableFrom(
        string root, ILookup<string, string> adjacency, CancellationToken cancellationToken)
    {
        var reached = new HashSet<string>(ProjectContext.IdentityComparer) { root };
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var next in adjacency[current])
            {
                if (reached.Add(next))
                    pending.Enqueue(next);
            }
        }

        return reached;
    }

    private static bool ValidEdge(AuthorizationTopologyEdge edge)
        => edge.AuthorizationInheritable && edge.Revision > 0 &&
            ValidText(edge.ParentProjectId, 200) && ValidText(edge.ChildProjectId, 200) &&
            ValidText(edge.Dimension, 100) && !ProjectContext.Matches(edge.ParentProjectId, edge.ChildProjectId);

    private static bool ValidRule(AuthorizationRule rule)
        => ValidText(rule.ProjectId, 200) && ValidText(rule.PrincipalId, 300) && ValidText(rule.Right, 200) &&
            rule.PrincipalId == rule.PrincipalId.Trim() && rule.Right == rule.Right.Trim() &&
            rule.ResourceType is null && rule.ResourceId is null &&
            Enum.IsDefined(rule.Effect) && Enum.IsDefined(rule.Source);

    private static bool ValidText(string value, int maxLength)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);
}
