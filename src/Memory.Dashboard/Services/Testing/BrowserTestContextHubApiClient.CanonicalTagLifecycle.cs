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
    private static readonly Guid LifecycleFixtureTagId = Guid.Parse("6276943c-6be0-4f37-9dce-d6d176d51f37");
    private static readonly Guid LifecycleFixtureRenameAuditId = Guid.Parse("86efab4f-09e8-4de4-bbd2-82bf5f8118b0");
    private static readonly Guid LifecycleFixtureDeprecateAuditId = Guid.Parse("a8c790cf-53bc-42d8-998b-1dca570f4a65");
    private CanonicalTagRegistryEntry _lifecycleFixtureTag = new(
        LifecycleFixtureTagId, LifecycleFixtureOriginalName, CanonicalTagStatus.Active, 7, null, [], false, [], false);
    private DashboardExportAccount? _lifecycleFixtureAccount;
    private long? _lifecycleFixtureLastReadRevision;
    private int _lifecycleFixtureAttempts;

    public Task<CanonicalTagRegistryPage?> GetBoundCanonicalTagRegistryAsync(
        string projectId, string search, CanonicalTagStatus? status, int offset, int limit,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetLifecycleFixtureMode() is null)
            return Task.FromResult<CanonicalTagRegistryPage?>(null);

        var matches = projectId == LifecycleFixtureProject && offset == 0 &&
            (!status.HasValue || status == _lifecycleFixtureTag.Status) &&
            (_lifecycleFixtureTag.Name.StartsWith(search, StringComparison.OrdinalIgnoreCase) ||
             _lifecycleFixtureTag.Aliases.Any(alias => alias.StartsWith(search, StringComparison.OrdinalIgnoreCase)));
        if (matches)
        {
            _lifecycleFixtureAccount = account;
            _lifecycleFixtureLastReadRevision = _lifecycleFixtureTag.Revision;
        }

        IReadOnlyList<CanonicalTagRegistryEntry> entries = matches ? [_lifecycleFixtureTag] : [];
        return Task.FromResult<CanonicalTagRegistryPage?>(new(projectId, offset, false, entries));
    }

    public Task<CanonicalTagLifecycleResult> ApplyCanonicalTagLifecycleAsync(
        string projectId, CanonicalTagLifecycleRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = GetLifecycleFixtureMode();
        if (mode is null || projectId != LifecycleFixtureProject || _lifecycleFixtureAccount != account)
            throw new HttpRequestException("Synthetic lifecycle scope mismatch.", null, HttpStatusCode.Forbidden);

        if (request.DefinitionId != _lifecycleFixtureTag.DefinitionId || request.ExpectedRevision != _lifecycleFixtureTag.Revision ||
            _lifecycleFixtureLastReadRevision != _lifecycleFixtureTag.Revision || _lifecycleFixtureTag.Status != CanonicalTagStatus.Active)
        {
            throw new HttpRequestException("Synthetic stale lifecycle revision.", null, HttpStatusCode.Conflict);
        }

        var attempts = ++_lifecycleFixtureAttempts;
        _lifecycleFixtureLastReadRevision = null;
        if (mode == "conflict" && attempts == 1)
        {
            _lifecycleFixtureTag = _lifecycleFixtureTag with { Revision = _lifecycleFixtureTag.Revision + 1 };
            throw new HttpRequestException("Synthetic concurrent lifecycle mutation.", null, HttpStatusCode.Conflict);
        }

        var tag = _lifecycleFixtureTag;
        var revision = tag.Revision + 1;
        Guid auditId;
        if (request.Kind == CanonicalTagGovernanceProposalKind.Rename && request.Value == LifecycleFixtureNewName &&
            tag.Name == LifecycleFixtureOriginalName && attempts == (mode == "conflict" ? 2 : 1))
        {
            _lifecycleFixtureTag = tag with { Name = request.Value, Revision = revision, Aliases = [tag.Name] };
            auditId = LifecycleFixtureRenameAuditId;
        }
        else if (request.Kind == CanonicalTagGovernanceProposalKind.Deprecate && tag.Name == LifecycleFixtureNewName && attempts == 2)
        {
            _lifecycleFixtureTag = tag with { Status = CanonicalTagStatus.Deprecated, Revision = revision };
            auditId = LifecycleFixtureDeprecateAuditId;
        }
        else
        {
            throw new HttpRequestException("Synthetic lifecycle confirmation sequence differs.", null, HttpStatusCode.Conflict);
        }

        return Task.FromResult(new CanonicalTagLifecycleResult(auditId, tag.DefinitionId, projectId,
            _lifecycleFixtureTag.Name, _lifecycleFixtureTag.Status, revision));
    }

    private string? GetLifecycleFixtureMode()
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
