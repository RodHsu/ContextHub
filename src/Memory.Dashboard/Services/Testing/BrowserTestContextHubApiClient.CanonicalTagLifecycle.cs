using System.Net;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private const string LifecycleFixtureProject = "dashboard-test";
    private const string LifecycleFixtureOriginalName = "Release checklist";
    private const string LifecycleFixtureNewName = "Release readiness";
    private const int LifecycleFixtureActiveBindings = 3;
    private static readonly Guid LifecycleFixtureTagId = Guid.Parse("6276943c-6be0-4f37-9dce-d6d176d51f37");
    private static readonly Guid LifecycleFixtureRenameAuditId = Guid.Parse("86efab4f-09e8-4de4-bbd2-82bf5f8118b0");
    private static readonly Guid LifecycleFixtureDeprecateAuditId = Guid.Parse("a8c790cf-53bc-42d8-998b-1dca570f4a65");
    private CanonicalTagRegistryEntry _canonicalTagLifecycleFixtureTag = new(
        LifecycleFixtureTagId, LifecycleFixtureOriginalName, CanonicalTagStatus.Active, 7, null, [], false, [], false);
    private DashboardExportAccount? _canonicalTagLifecycleFixtureAccount;
    private long? _canonicalTagLifecycleFixtureLastReadRevision;
    private long? _canonicalTagLifecycleFixturePreviewRevision;
    private int _canonicalTagLifecycleFixtureAttempts;

    public Task<CanonicalTagRegistryPage?> GetBoundCanonicalTagRegistryAsync(
        string projectId, string search, CanonicalTagStatus? status, int offset, int limit,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsSplitFixture(projectId))
            return Task.FromResult<CanonicalTagRegistryPage?>(GetSplitFixtureRegistry(projectId, offset));

        if (GetCanonicalTagLifecycleFixtureMode() is null)
            return Task.FromResult<CanonicalTagRegistryPage?>(null);

        var matches = projectId == LifecycleFixtureProject && offset == 0 &&
            (!status.HasValue || status == _canonicalTagLifecycleFixtureTag.Status) &&
            (_canonicalTagLifecycleFixtureTag.Name.StartsWith(search, StringComparison.OrdinalIgnoreCase) ||
             _canonicalTagLifecycleFixtureTag.Aliases.Any(alias => alias.StartsWith(search, StringComparison.OrdinalIgnoreCase)));
        if (matches)
        {
            _canonicalTagLifecycleFixtureAccount = account;
            _canonicalTagLifecycleFixtureLastReadRevision = _canonicalTagLifecycleFixtureTag.Revision;
            _canonicalTagLifecycleFixturePreviewRevision = null;
        }

        IReadOnlyList<CanonicalTagRegistryEntry> entries = matches ? [_canonicalTagLifecycleFixtureTag] : [];
        return Task.FromResult<CanonicalTagRegistryPage?>(new(projectId, offset, false, entries));
    }

    public Task<CanonicalTagLifecyclePreviewResult?> PreviewCanonicalTagLifecycleAsync(
        string projectId, Guid definitionId, long expectedRevision, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetCanonicalTagLifecycleFixtureMode() is null || projectId != LifecycleFixtureProject || _canonicalTagLifecycleFixtureAccount != account)
            throw new HttpRequestException("Synthetic lifecycle scope mismatch.", null, HttpStatusCode.Forbidden);

        var tag = _canonicalTagLifecycleFixtureTag;
        if (definitionId != tag.DefinitionId || tag.Status != CanonicalTagStatus.Active ||
            expectedRevision != tag.Revision || _canonicalTagLifecycleFixtureLastReadRevision != tag.Revision)
        {
            throw new HttpRequestException("Synthetic stale lifecycle preview.", null, HttpStatusCode.Conflict);
        }

        _canonicalTagLifecycleFixturePreviewRevision = tag.Revision;
        return Task.FromResult<CanonicalTagLifecyclePreviewResult?>(new(definitionId, projectId, tag.Name, tag.Revision, LifecycleFixtureActiveBindings));
    }

    public Task<CanonicalTagLifecycleResult> ApplyCanonicalTagLifecycleAsync(
        string projectId, CanonicalTagLifecycleRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = GetCanonicalTagLifecycleFixtureMode();
        if (mode is null || projectId != LifecycleFixtureProject || _canonicalTagLifecycleFixtureAccount != account)
            throw new HttpRequestException("Synthetic lifecycle scope mismatch.", null, HttpStatusCode.Forbidden);

        var previewRevision = _canonicalTagLifecycleFixturePreviewRevision;
        _canonicalTagLifecycleFixturePreviewRevision = null;
        if (request.DefinitionId != _canonicalTagLifecycleFixtureTag.DefinitionId || request.ExpectedRevision != _canonicalTagLifecycleFixtureTag.Revision ||
            previewRevision != request.ExpectedRevision || request.ExpectedActiveBindings != LifecycleFixtureActiveBindings ||
            _canonicalTagLifecycleFixtureTag.Status != CanonicalTagStatus.Active)
        {
            throw new HttpRequestException("Synthetic stale lifecycle revision.", null, HttpStatusCode.Conflict);
        }

        var attempts = ++_canonicalTagLifecycleFixtureAttempts;
        _canonicalTagLifecycleFixtureLastReadRevision = null;
        if (mode == "conflict" && attempts == 1)
        {
            _canonicalTagLifecycleFixtureTag = _canonicalTagLifecycleFixtureTag with { Revision = _canonicalTagLifecycleFixtureTag.Revision + 1 };
            throw new HttpRequestException("Synthetic concurrent lifecycle mutation.", null, HttpStatusCode.Conflict);
        }

        var tag = _canonicalTagLifecycleFixtureTag;
        var revision = tag.Revision + 1;
        Guid auditId;
        if (request.Kind == CanonicalTagGovernanceProposalKind.Rename && request.Value == LifecycleFixtureNewName &&
            tag.Name == LifecycleFixtureOriginalName && attempts == (mode == "conflict" ? 2 : 1))
        {
            _canonicalTagLifecycleFixtureTag = tag with { Name = request.Value, Revision = revision, Aliases = [tag.Name] };
            auditId = LifecycleFixtureRenameAuditId;
        }
        else if (request.Kind == CanonicalTagGovernanceProposalKind.Deprecate && tag.Name == LifecycleFixtureNewName && attempts == 2)
        {
            _canonicalTagLifecycleFixtureTag = tag with { Status = CanonicalTagStatus.Deprecated, Revision = revision };
            auditId = LifecycleFixtureDeprecateAuditId;
        }
        else
        {
            throw new HttpRequestException("Synthetic lifecycle confirmation sequence differs.", null, HttpStatusCode.Conflict);
        }

        return Task.FromResult(new CanonicalTagLifecycleResult(auditId, tag.DefinitionId, projectId,
            _canonicalTagLifecycleFixtureTag.Name, _canonicalTagLifecycleFixtureTag.Status, revision));
    }

    private string? GetCanonicalTagLifecycleFixtureMode()
    {
        if (!_environment.IsEnvironment("Testing") ||
            !QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query).TryGetValue("tagLifecycleFixture", out var value))
        {
            return null;
        }

        var mode = value.ToString();
        return mode is "owner" or "conflict" ? mode : null;
    }
}
