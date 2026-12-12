using System.Net;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private const string SkillTagFixtureProject = "dashboard-test";
    private const string SkillTagFixtureOtherProject = "dashboard-test-secondary";
    private const string SkillTagFixtureName = "Release readiness";
    private static readonly Guid SkillTagFixtureDefinition = Guid.Parse("95f578d1-3d3f-453a-b626-5156abbc09ce");
    private static readonly Guid SkillTagFixtureBinding = Guid.Parse("75cbc8df-5c6f-4424-ad6c-e6972df7d51c");
    private readonly Guid _skillTagFixtureRemovalReceipt = Guid.NewGuid();
    private readonly HashSet<string> _skillTagFixtureRequestIds = new(StringComparer.Ordinal);
    private DashboardExportAccount? _skillTagFixtureAccount;
    private long _skillTagFixtureRevision = 7;

    public Task<SkillCanonicalTagBindingsResult?> GetSkillCanonicalTagsAsync(
        Guid skillId, string projectId, int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => ReadSkillTagFixtureAsync(skillId, projectId, offset, account, cancellationToken,
            () => UseSkillTagPagingFixture() && projectId == SkillTagFixtureProject
                ? new SkillCanonicalTagBindingsResult(skillId, projectId, offset, offset + limit < InventoryLoadCount,
                    DomainRows(index => new SkillCanonicalTagBindingResult(InventoryLoadId("78810000", index), InventoryLoadId("78820000", index),
                        DomainLoadName("TAG", index), 8, "Manual", 1m)).Skip(offset).Take(limit).ToArray())
                : new SkillCanonicalTagBindingsResult(skillId, projectId, offset, false,
                projectId == SkillTagFixtureProject && _skillTagFixtureRevision is 8 or 10
                    ? [new(SkillTagFixtureBinding, SkillTagFixtureDefinition, SkillTagFixtureName, _skillTagFixtureRevision, "Manual", 1m)]
                    : []));

    public Task<SkillCanonicalTagCandidatesResult?> GetSkillCanonicalTagCandidatesAsync(
        Guid skillId, string projectId, string? search, int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => ReadSkillTagFixtureAsync(skillId, projectId, offset, account, cancellationToken,
            () => new SkillCanonicalTagCandidatesResult(skillId, projectId, offset, false,
                projectId == SkillTagFixtureProject && _skillTagFixtureRevision == 7
                    ? [new(SkillTagFixtureDefinition, SkillTagFixtureName, _skillTagFixtureRevision)]
                    : []));

    public Task<RestorableSkillCanonicalTags?> GetRestorableSkillCanonicalTagsAsync(
        Guid skillId, string projectId, int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => ReadSkillTagFixtureAsync(skillId, projectId, offset, account, cancellationToken,
            () => UseSkillTagPagingFixture() && projectId == SkillTagFixtureProject
                ? new RestorableSkillCanonicalTags(skillId, projectId, offset, offset + limit < InventoryLoadCount,
                    DomainRows(index => new RestorableSkillCanonicalTag(InventoryLoadId("78830000", index), InventoryLoadId("78840000", index),
                        DomainLoadName("REMOVED-TAG", index), 9, InventoryLoadId("78850000", index), BrowserAuditTime)).Skip(offset).Take(limit).ToArray())
                : new RestorableSkillCanonicalTags(skillId, projectId, offset, false,
                projectId == SkillTagFixtureProject && _skillTagFixtureRevision == 9
                    ? [new(SkillTagFixtureDefinition, SkillTagFixtureBinding, SkillTagFixtureName, _skillTagFixtureRevision,
                        _skillTagFixtureRemovalReceipt, BrowserAuditTime)]
                    : []));

    public Task<SkillCanonicalTagAssignmentReceipt> AssignSkillCanonicalTagAsync(
        SkillCanonicalTagAssignmentRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_skillTagFixtureRevision != 7 || !AcceptSkillTagFixtureWrite(request.SkillId, request.ProjectId, request.DefinitionId,
            request.ExpectedDefinitionRevision, request.RequestId, account))
            throw new HttpRequestException("Synthetic Skill tag assignment differs from fixture.", null, HttpStatusCode.Conflict);

        return Task.FromResult(new SkillCanonicalTagAssignmentReceipt(Guid.NewGuid(), request.SkillId, request.ProjectId, request.DefinitionId,
            SkillTagFixtureBinding, request.RequestId, _skillTagFixtureRevision, ++_skillTagFixtureRevision, BrowserAuditTime));
    }

    public Task<SkillCanonicalTagBindingOperationResult> ApplySkillCanonicalTagBindingAsync(
        SkillCanonicalTagBindingRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var removing = request.Operation == SkillCanonicalTagBindingOperation.Remove;
        var validTransition = removing ? _skillTagFixtureRevision == 8 :
            request.Operation == SkillCanonicalTagBindingOperation.Restore && _skillTagFixtureRevision == 9;
        Guid? removalReceipt = removing ? null : _skillTagFixtureRemovalReceipt;
        if (!validTransition || request.BindingId != SkillTagFixtureBinding || request.ExpectedRemovalReceiptId != removalReceipt ||
            !AcceptSkillTagFixtureWrite(request.SkillId, request.ProjectId, request.DefinitionId,
                request.ExpectedDefinitionRevision, request.RequestId, account))
            throw new HttpRequestException("Synthetic Skill tag operation differs from fixture.", null, HttpStatusCode.Conflict);

        return Task.FromResult(new SkillCanonicalTagBindingOperationResult(removing ? _skillTagFixtureRemovalReceipt : Guid.NewGuid(),
            request.SkillId, request.ProjectId, request.DefinitionId, request.BindingId, request.RequestId, request.Operation,
            removalReceipt, _skillTagFixtureRevision, ++_skillTagFixtureRevision, BrowserAuditTime));
    }

    private async Task<T?> ReadSkillTagFixtureAsync<T>(
        Guid skillId, string project, int offset, DashboardExportAccount account, CancellationToken cancellationToken, Func<T> read)
        where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!UseSkillCanonicalTagFixture() || skillId != BrowserSkill.Id || (offset != 0 && !UseSkillTagPagingFixture()) ||
            offset is < 0 or > InventoryLoadCount ||
            project is not (SkillTagFixtureProject or SkillTagFixtureOtherProject))
            return null;

        _skillTagFixtureAccount ??= account;
        if (UseSkillTagPagingFixture() && offset == 25)
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        return account == _skillTagFixtureAccount ? read() : null;
    }

    private bool AcceptSkillTagFixtureWrite(
        Guid skillId, string project, Guid definitionId, long expectedRevision, string requestId, DashboardExportAccount account)
        => UseSkillCanonicalTagFixture() && skillId == BrowserSkill.Id && project == SkillTagFixtureProject &&
            definitionId == SkillTagFixtureDefinition && expectedRevision == _skillTagFixtureRevision &&
            account == _skillTagFixtureAccount && Guid.TryParseExact(requestId, "N", out _) && _skillTagFixtureRequestIds.Add(requestId);

    private bool UseSkillCanonicalTagFixture()
        => _environment.IsEnvironment("Testing") &&
            QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("skillCanonicalTagFixture", out var enabled) && enabled == "true";

    private bool UseSkillTagPagingFixture() => IsFixtureEnabled("skillTagPageLoad");
}
