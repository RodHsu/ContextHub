namespace Memory.Application;

public sealed record TopologyEdgeRevisionRequest(string ParentProjectId, string ChildProjectId, string Dimension);

public sealed record TopologyEdgeRevisionResult(string ParentProjectId, string ChildProjectId, string Dimension, long Revision);

public sealed record TopologyPreviewEdgesQuery(string ChildProjectId, int Limit = 25, int Offset = 0);

public sealed record TopologyPreviewEdgesPage(
    string ChildProjectId, IReadOnlyList<TopologyEdgeRevisionResult> Items, int Limit, int Offset, bool HasMore);

public sealed record TopologyImpactPreviewRequest(
    string ParentProjectId, string ChildProjectId, string Dimension, long ExpectedRevision, IReadOnlyList<string> Rights);

public sealed record TopologyImpactPreviewDecision(string Right, bool BeforeAllowed, bool AfterAllowed);

public sealed record TopologyImpactPreviewResult(
    string ParentProjectId, string ChildProjectId, string Dimension, long Revision,
    IReadOnlyList<TopologyImpactPreviewDecision> Decisions);

public sealed record TopologyImpactAuthoritySnapshot(
    IReadOnlyList<AuthorizationTopologyEdge> Edges, IReadOnlyList<AuthorizationRule> Rules);

public sealed class TopologyImpactPreviewUnavailableException() : Exception("Topology impact preview is unavailable.");

internal static class TopologyImpactPreview
{
    internal const int MaxEdges = 96;
    internal const int MaxProjects = 32;
    internal const int MaxRules = 240;
    private const int MaxDepth = 16;
    private const int MaxPathVisits = 192;
    private const int MaxRights = 8;

    internal static TopologyImpactPreviewRequest Normalize(TopologyImpactPreviewRequest request)
    {
        var edge = NormalizeEdge(new(request.ParentProjectId, request.ChildProjectId, request.Dimension));
        if (request.ExpectedRevision <= 0 || request.Rights is null || request.Rights.Count is 0 or > MaxRights)
            throw new ArgumentException("An exact existing topology relation and bounded rights are required.");

        var rights = request.Rights.Select(right => RequireText(right, 200)).ToArray();
        if (rights.Contains("*") || rights.Distinct(StringComparer.OrdinalIgnoreCase).Count() != rights.Length)
            throw new ArgumentException("Rights must be explicit and unique.");

        return new(edge.ParentProjectId, edge.ChildProjectId, edge.Dimension, request.ExpectedRevision, rights);
    }

    internal static TopologyEdgeRevisionRequest NormalizeEdge(TopologyEdgeRevisionRequest request)
    {
        var parent = RequireText(request.ParentProjectId, 200);
        var child = RequireText(request.ChildProjectId, 200);
        var dimension = RequireText(request.Dimension, 100);
        if (!IsOrdinaryProject(parent) || !IsOrdinaryProject(child) || ProjectContext.Matches(parent, child))
        {
            throw new ArgumentException("An exact existing topology relation is required.");
        }

        return new(parent, child, dimension);
    }

    internal static TopologyPreviewEdgesQuery NormalizeEdgesQuery(TopologyPreviewEdgesQuery query)
    {
        var child = RequireText(query.ChildProjectId, 200);
        if (!IsOrdinaryProject(child) || query.Limit is < 1 or > 50 || query.Offset is < 0 or > 10_000)
            throw new ArgumentException("An explicit child project and bounded page are required.");

        return query with { ChildProjectId = child };
    }

    private static bool IsOrdinaryProject(string project)
        => project != ProjectContext.AllProjectIdsSentinel && !ProjectContext.Matches(project, ProjectContext.DefaultProjectId) &&
            !ProjectContext.IsShared(project) && !ProjectContext.IsUser(project);

    internal static bool MatchesTarget(AuthorizationTopologyEdge edge, TopologyImpactPreviewRequest request)
        => edge.AuthorizationInheritable && edge.Dimension == request.Dimension &&
            ProjectContext.Matches(edge.ParentProjectId, request.ParentProjectId) &&
            ProjectContext.Matches(edge.ChildProjectId, request.ChildProjectId);

    internal static TopologyImpactPreviewResult Compare(
        TopologyImpactPreviewRequest request, string principal, TopologyImpactAuthoritySnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.Edges.Count > MaxEdges || snapshot.Rules.Count > MaxRules)
            throw new TopologyImpactPreviewUnavailableException();

        var matching = snapshot.Edges.Where(edge => MatchesTarget(edge, request)).Take(2).ToArray();
        if (matching.Length != 1 || matching[0].Revision != request.ExpectedRevision)
            throw new TopologyImpactPreviewUnavailableException();

        EnsureGraphBudget(request.ChildProjectId, snapshot.Edges, cancellationToken);
        // Revision vectors are cache keys. Both private evaluations bypass the cache.
        var before = new EffectiveRightsRequest(request.ChildProjectId, principal, request.Rights,
            snapshot.Edges, snapshot.Rules, new(0, 0, 0, 0));
        var beforeResult = EffectiveRightsEvaluator.EvaluateWithoutCache(before);
        var after = before with { Edges = snapshot.Edges.Where(edge => !MatchesTarget(edge, request)).ToArray() };
        cancellationToken.ThrowIfCancellationRequested();
        var afterResult = EffectiveRightsEvaluator.EvaluateWithoutCache(after);
        cancellationToken.ThrowIfCancellationRequested();
        var decisions = beforeResult.Decisions.Zip(afterResult.Decisions,
            (current, proposed) => new TopologyImpactPreviewDecision(current.Right, current.Allowed, proposed.Allowed)).ToArray();
        return new(request.ParentProjectId, request.ChildProjectId, request.Dimension, request.ExpectedRevision, decisions);
    }

    internal static void EnsureGraphBudget(string root, IReadOnlyList<AuthorizationTopologyEdge> edges, CancellationToken cancellationToken)
    {
        var parents = edges.Where(edge => edge.AuthorizationInheritable)
            .ToLookup(edge => edge.ChildProjectId, edge => edge.ParentProjectId, ProjectContext.IdentityComparer);
        var visiting = new HashSet<string>(ProjectContext.IdentityComparer);
        var remainingVisits = MaxPathVisits;
        Walk(root, 0);

        void Walk(string projectId, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > MaxDepth || --remainingVisits < 0 || !visiting.Add(projectId))
                throw new TopologyImpactPreviewUnavailableException();

            foreach (var parent in parents[projectId].Distinct(ProjectContext.IdentityComparer))
                Walk(parent, depth + 1);

            visiting.Remove(projectId);
        }
    }

    private static string RequireText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength)
            throw new ArgumentException("Invalid topology impact preview scope.");

        return value.Trim();
    }
}
