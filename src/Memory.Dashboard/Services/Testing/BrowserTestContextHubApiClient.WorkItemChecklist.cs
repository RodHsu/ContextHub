using System.Collections.Concurrent;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    public Task<IReadOnlyList<ProjectWorkItemResult>> GetProjectWorkItemsAsync(
        ProjectWorkItemListRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetProjectWorkItemsAsync(request, cancellationToken);

    public Task<ProjectWorkItemResult> CreateProjectWorkItemAsync(
        ProjectWorkItemCreateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => CreateProjectWorkItemAsync(request, cancellationToken);

    public Task<ProjectWorkItemResult?> GetWorkItemForEditAsync(string projectId, Guid workItemId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetWorkItemForEditAsync(projectId, workItemId, cancellationToken);

    public Task<WorkItemEditReceipt> ApplyWorkItemEditAsync(WorkItemEditCommand command, DashboardExportAccount account, CancellationToken cancellationToken)
        => ApplyWorkItemEditAsync(command, cancellationToken);

    public Task<WorkItemEditReceipt?> RecoverWorkItemEditAsync(WorkItemEditRecoveryRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => RecoverWorkItemEditAsync(request, cancellationToken);

    private static readonly Guid ChecklistEditFixtureId = Guid.Parse("a9486ac7-a277-4f8c-be3d-7c9bceff1bd3");
    private static readonly ConcurrentDictionary<Guid, ChecklistFixture> ChecklistReloadFixtures = new();
    private readonly ChecklistFixture _localChecklistFixture = new();

    private sealed class ChecklistFixture
    {
        internal WorkItemEditReceipt? LostResponse { get; set; }
        internal ProjectWorkItem Item { get; } = CreateChecklistFixture();
    }

    private static ProjectWorkItem CreateChecklistFixture() => new()
    {
        Id = ChecklistEditFixtureId,
        ProjectId = "dashboard-test",
        Title = "Checklist editor browser fixture",
        DefinitionState = ProjectWorkItemDefinitionState.ReadyForDevelopment,
        Status = ProjectWorkItemStatus.InProgress,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        ChecklistItems =
        [
            new()
            {
                Id = Guid.Parse("54000000-0000-0000-0000-000000000001"),
                WorkItemId = ChecklistEditFixtureId,
                Content = "Fixture completed row",
                IsCompleted = true
            },
            new()
            {
                Id = Guid.Parse("54000000-0000-0000-0000-000000000002"),
                WorkItemId = ChecklistEditFixtureId,
                Content = "Fixture remaining row",
                SortOrder = 1
            }
        ]
    };

    private ChecklistFixture? GetChecklistFixture(string projectId, out bool loseResponse)
    {
        loseResponse = false;
        if (!_environment.IsEnvironment("Testing") || !ProjectContext.Matches(projectId, "dashboard-test"))
            return null;

        var query = QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query);
        if (!query.TryGetValue("checklistEditFixture", out var mode))
            return null;
        if (mode == "hard-reload")
        {
            loseResponse = true;
            return query.TryGetValue("checklistRun", out var run) && Guid.TryParse(run, out var id) && id != Guid.Empty
                ? ChecklistReloadFixtures.GetOrAdd(id, static _ => new ChecklistFixture())
                : null;
        }

        loseResponse = mode == "lost-response";
        return _localChecklistFixture;
    }

    private IReadOnlyList<ProjectWorkItemResult>? ReadChecklistFixture(string projectId)
    {
        var fixture = GetChecklistFixture(projectId, out _);
        if (fixture is null)
            return null;
        lock (fixture)
            return [WorkItemEditProjection.ToResult(fixture.Item)];
    }

    public Task<WorkItemEditReceipt> ApplyWorkItemEditAsync(WorkItemEditCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fixture = GetChecklistFixture(command.ProjectId, out var loseResponse);
        var checklistEdit = command.Operation is WorkItemEditOperation.ChecklistAdd or WorkItemEditOperation.ChecklistText or
            WorkItemEditOperation.ChecklistRemove or WorkItemEditOperation.ChecklistReorder;
        var dateEdit = command.Operation == WorkItemEditOperation.Update && command.Patch.DueAt is not null &&
            IsFixtureEnabled("checklistEditFixture", "date");
        var maturityEdit = command.Operation == WorkItemEditOperation.Update && command.Patch.DefinitionState.HasValue &&
            IsFixtureEnabled("checklistEditFixture", "maturity");
        if (fixture is null || command.WorkItemId != fixture.Item.Id || (!checklistEdit && !dateEdit && !maturityEdit))
            throw new NotSupportedException("Versioned work item edits are unavailable outside the configured fixture.");

        lock (fixture)
        {
            var edit = WorkItemEditContract.Normalize(command);
            var previousRevision = fixture.Item.Revision;
            var now = DateTimeOffset.UtcNow;
            var changed = WorkItemEditAggregate.Apply(fixture.Item, edit, now);
            var row = WorkItemEditProjection.ToResult(fixture.Item);
            var receipt = new WorkItemEditReceipt(Guid.NewGuid(), changed ? Guid.NewGuid() : null,
                row.ProjectId, row.Id, edit.RequestId, WorkItemEditContract.Hash(edit), WorkItemEditContract.IntentHashVersion,
                edit.Operation, previousRevision, fixture.Item.Revision, changed, now, row);
            if (loseResponse)
            {
                fixture.LostResponse = receipt;
                return Task.FromException<WorkItemEditReceipt>(new HttpRequestException("The fixture committed before losing the response."));
            }

            return Task.FromResult(receipt);
        }
    }

    public Task<WorkItemEditReceipt?> RecoverWorkItemEditAsync(WorkItemEditRecoveryRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fixture = GetChecklistFixture(request.ProjectId, out _);
        if (fixture is null)
            return Task.FromResult<WorkItemEditReceipt?>(null);
        lock (fixture)
        {
            var receipt = fixture.LostResponse;
            return Task.FromResult(receipt is not null && receipt.WorkItemId == request.WorkItemId &&
                receipt.RequestId == request.RequestId && receipt.RequestHash == request.ExpectedRequestHash &&
                receipt.HashVersion == request.HashVersion ? receipt : null);
        }
    }
}
