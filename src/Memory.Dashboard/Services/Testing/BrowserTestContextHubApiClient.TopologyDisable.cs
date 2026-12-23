using System.Net;
using Memory.Application;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private const string TopologyFixtureParent = "dashboard-test-secondary";
    private const string TopologyFixtureChild = "dashboard-test";
    private const string TopologyFixtureDimension = "dependency";
    private static readonly Guid TopologyFixtureAuditId = Guid.Parse("43a1263e-ab3a-40fa-9b3f-48b213c0cad8");
    private long _topologyFixtureRevision = 17;
    private bool _topologyFixtureDisabled;
    private int _topologyFixturePreviewCount;
    private int _topologyFixtureApplyCount;
    private string? _topologyFixtureProof;
    private DashboardExportAccount? _topologyFixtureAccount;

    public Task<TopologyPreviewEdgesPage?> GetTopologyPreviewEdgesAsync(
        TopologyPreviewEdgesQuery request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetTopologyFixtureMode() is null)
            return Task.FromException<TopologyPreviewEdgesPage?>(new NotSupportedException());

        IReadOnlyList<TopologyEdgeRevisionResult> edges = request.ChildProjectId == TopologyFixtureChild &&
            request.Offset == 0 && !_topologyFixtureDisabled
            ? [new(TopologyFixtureParent, TopologyFixtureChild, TopologyFixtureDimension, _topologyFixtureRevision)]
            : [];
        return Task.FromResult<TopologyPreviewEdgesPage?>(new(request.ChildProjectId, edges, request.Limit, request.Offset, false));
    }

    public Task<TopologyImpactCoverageResult> PreviewTopologyImpactCoverageAsync(
        TopologyImpactCoverageRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetTopologyFixtureMode() is null || _topologyFixtureDisabled ||
            !MatchesTopologyFixtureEdge(request.ParentProjectId, request.ChildProjectId, request.Dimension, request.ExpectedRevision))
        {
            throw new HttpRequestException("Synthetic topology preview conflict.", null, HttpStatusCode.Conflict);
        }

        _topologyFixtureAccount = account;
        _topologyFixtureProof = $"synthetic-topology-proof-{++_topologyFixturePreviewCount}";
        return Task.FromResult(new TopologyImpactCoverageResult(request.ExpectedRevision, new(2, 7, 0, 2), new(3, 9, 0, 1))
        {
            PreviewToken = _topologyFixtureProof,
            PreviewExpiresAt = IsFixtureEnabled("topologyUtcPreview")
                ? new DateTimeOffset(2032, 1, 1, 0, 15, 21, TimeSpan.Zero)
                : DateTimeOffset.UtcNow.AddMinutes(5)
        });
    }

    public Task<TopologyImpactApplyResult> ApplyTopologyImpactAsync(
        TopologyImpactApplyRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsFixtureEnabled("topologyUtcPreview"))
            throw new InvalidOperationException("The UTC preview fixture does not apply topology changes.");
        var mode = GetTopologyFixtureMode();
        var applyCount = ++_topologyFixtureApplyCount;
        if (mode is null || _topologyFixtureDisabled || _topologyFixtureAccount != account ||
            string.IsNullOrEmpty(_topologyFixtureProof) || _topologyFixtureProof != request.PreviewToken ||
            !MatchesTopologyFixtureEdge(request.ParentProjectId, request.ChildProjectId, request.Dimension, request.ExpectedRevision))
        {
            throw new HttpRequestException("Synthetic topology apply conflict.", null, HttpStatusCode.Conflict);
        }

        _topologyFixtureProof = null;
        if (mode == "conflict" && applyCount == 1)
        {
            _topologyFixtureRevision++;
            throw new HttpRequestException("Synthetic concurrent topology change.", null, HttpStatusCode.Conflict);
        }

        var expectedApplyCount = mode == "conflict" ? 2 : 1;
        if (applyCount != expectedApplyCount || _topologyFixturePreviewCount < 2)
            throw new HttpRequestException("Synthetic topology confirmation sequence differs.", null, HttpStatusCode.Conflict);

        _topologyFixtureDisabled = true;
        return Task.FromResult(new TopologyImpactApplyResult(++_topologyFixtureRevision, false, TopologyFixtureAuditId));
    }

    private bool MatchesTopologyFixtureEdge(string parent, string child, string dimension, long revision)
        => parent == TopologyFixtureParent && child == TopologyFixtureChild && dimension == TopologyFixtureDimension &&
           revision == _topologyFixtureRevision;

    private string? GetTopologyFixtureMode()
    {
        if (!_environment.IsEnvironment("Testing") ||
            !QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query).TryGetValue("topologyDisableFixture", out var value))
        {
            return null;
        }

        var mode = value.ToString();
        return mode is "owner" or "conflict" ? mode : null;
    }
}
