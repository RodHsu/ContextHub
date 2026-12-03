using System.Net;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private const string SplitFixtureProject = "dashboard-test";
    private const string SplitFixtureResource = "split-fixture-resource";
    private static readonly Guid SplitFixtureSource = Guid.Parse("e0c4205d-19bb-426e-b23d-d17351c3ad7a");
    private static readonly Guid SplitFixtureTarget = Guid.Parse("d6120dab-979a-4dbb-b768-28ae388432ef");
    private static readonly Guid SplitFixtureProposal = Guid.Parse("38d962cc-18cc-4f30-a5de-6e07ff7c7510");
    private static readonly CanonicalTagSplitReview SplitFixtureReview = new(
        SplitFixtureProposal, SplitFixtureSource, SplitFixtureTarget, 7, 4, 1, 0, 0, new string('a', 64));
    private DashboardExportAccount? _splitFixtureAccount;
    private int _splitFixtureReviews;
    private CanonicalTagSplitConfirmationResult? _splitFixtureReceipt;

    private bool IsSplitFixture(string projectId) => _environment.IsEnvironment("Testing") && projectId == SplitFixtureProject &&
        QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query).ContainsKey("tagSplitFixture");

    private CanonicalTagRegistryPage GetSplitFixtureRegistry(string projectId, int offset)
        => new(projectId, offset, false, offset == 0
            ? [
                new(SplitFixtureSource, "Release documentation", CanonicalTagStatus.Active, _splitFixtureReceipt?.SourceRevision ?? 7, null, [], false, [], false),
                new(SplitFixtureTarget, "Release evidence", CanonicalTagStatus.Active, _splitFixtureReceipt?.TargetRevision ?? 4, null, [], false, [], false)
            ]
            : []);

    public Task<CanonicalTagSplitPreview> PreviewCanonicalTagSplitAsync(string projectId, Guid sourceId,
        IReadOnlyList<string> candidateResourceIds, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var largeSet = Enumerable.Range(0, 5000).Select(index => $"split-{new string('x', 60)}-{index:D4}");
        var small = candidateResourceIds.SequenceEqual([SplitFixtureResource]);
        if (!IsSplitFixture(projectId) || sourceId != SplitFixtureSource || (!small && !candidateResourceIds.SequenceEqual(largeSet)))
            throw new HttpRequestException("Synthetic split proposal differs.", null, HttpStatusCode.BadRequest);
        _splitFixtureAccount = account;
        return Task.FromResult(new CanonicalTagSplitPreview(sourceId, candidateResourceIds, small ? 2 : 5000)
        {
            ProposalId = SplitFixtureProposal,
            SourceRevision = 7
        });
    }

    public Task<CanonicalTagSplitReview> ReviewCanonicalTagSplitAsync(string projectId, Guid proposalId, Guid targetId,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSplitFixture(projectId) || _splitFixtureAccount != account || proposalId != SplitFixtureProposal ||
            targetId != SplitFixtureTarget || _splitFixtureReceipt is not null)
            throw new HttpRequestException("Synthetic split review differs.", null, HttpStatusCode.Conflict);

        _splitFixtureReviews++;
        return Task.FromResult(SplitFixtureReview);
    }

    public Task<CanonicalTagSplitConfirmationResult> ConfirmCanonicalTagSplitAsync(string projectId,
        ConfirmCanonicalTagSplitRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSplitFixture(projectId) || _splitFixtureAccount != account || _splitFixtureReviews != 2 ||
            request != new ConfirmCanonicalTagSplitRequest(SplitFixtureProposal, SplitFixtureTarget, 7, 4, SplitFixtureReview.ImpactSha256))
            throw new HttpRequestException("Synthetic split confirmation differs.", null, HttpStatusCode.Conflict);

        if (_splitFixtureReceipt is not null)
            return Task.FromResult(_splitFixtureReceipt with { Replayed = true });

        _splitFixtureReceipt = new(SplitFixtureProposal, SplitFixtureSource, SplitFixtureTarget, 8, 5, 1,
            new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero), false);
        throw new HttpRequestException("Synthetic lost split confirmation response.");
    }
}
