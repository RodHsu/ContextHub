using System.Text.Json.Serialization;

namespace Memory.Application;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TopologyImpactCoverageRequest(
    string ParentProjectId, string ChildProjectId, string Dimension, long ExpectedRevision);

public sealed record TopologyImpactCoverageEdge(Guid Id, Guid? OwnerUserId, AuthorizationTopologyEdge Edge);

public sealed record TopologyImpactCoverageRule(Guid? OwnerUserId, AuthorizationRule Rule);

public sealed record TopologyImpactCoverageSnapshot(
    Guid TargetEdgeId, IReadOnlyList<TopologyImpactCoverageEdge> Edges, IReadOnlyList<TopologyImpactCoverageRule> Rules)
{
    public IReadOnlyList<TopologyImpactCoverageVersion> Versions { get; init; } = [];
}

public sealed record TopologyImpactCoverageVersion(
    Guid Id, Guid? OwnerUserId, string ProjectId, long Topology, long Policy, long Grant);

public sealed record TopologyImpactCoverageScope(
    int InspectedProjects, int EvaluatedDecisions, int Granted, int Revoked);

public sealed record TopologyImpactCoverageResult(
    long Revision, TopologyImpactCoverageScope Owner, TopologyImpactCoverageScope Tenant)
{
    public string? PreviewToken { get; init; }
    public DateTimeOffset? PreviewExpiresAt { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TopologyImpactApplyRequest(
    string ParentProjectId, string ChildProjectId, string Dimension, long ExpectedRevision, string PreviewToken);

public sealed record TopologyImpactApplyResult(long Revision, bool AuthorizationInheritable, Guid AuditId);

internal static class TopologyImpactCoverageLimits
{
    internal const int MaxProjects = 32;
    internal const int MaxEdges = 96;
    internal const int MaxRules = 240;
}
