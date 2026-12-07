using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private static readonly Guid ChecklistEditFixtureId = Guid.Parse("a9486ac7-a277-4f8c-be3d-7c9bceff1bd3");
    private WorkItemEditReceipt? _lostChecklistEditResponse;
    private readonly ProjectWorkItem _checklistEditFixture = new()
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

    private bool IsChecklistEditFixture(string projectId) => _environment.IsEnvironment("Testing") &&
        ProjectContext.Matches(projectId, _checklistEditFixture.ProjectId) &&
        QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query).ContainsKey("checklistEditFixture");

    public Task<WorkItemEditReceipt> ApplyWorkItemEditAsync(WorkItemEditCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsChecklistEditFixture(command.ProjectId) || command.WorkItemId != _checklistEditFixture.Id ||
            command.Operation is not (WorkItemEditOperation.ChecklistAdd or WorkItemEditOperation.ChecklistText or
                WorkItemEditOperation.ChecklistRemove or WorkItemEditOperation.ChecklistReorder))
            throw new NotSupportedException("Versioned work item edits are unavailable outside the checklist fixture.");

        var edit = WorkItemEditContract.Normalize(command);
        var previousRevision = _checklistEditFixture.Revision;
        var now = DateTimeOffset.UtcNow;
        var changed = WorkItemEditAggregate.Apply(_checklistEditFixture, edit, now);
        var row = WorkItemEditProjection.ToResult(_checklistEditFixture);
        var receipt = new WorkItemEditReceipt(Guid.NewGuid(), changed ? Guid.NewGuid() : null,
            row.ProjectId, row.Id, edit.RequestId, WorkItemEditContract.Hash(edit), WorkItemEditContract.IntentHashVersion,
            edit.Operation, previousRevision, _checklistEditFixture.Revision, changed, now, row);
        if (QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("checklistEditFixture", out var mode) && mode == "lost-response")
        {
            _lostChecklistEditResponse = receipt;
            return Task.FromException<WorkItemEditReceipt>(new HttpRequestException("The fixture committed before losing the response."));
        }

        return Task.FromResult(receipt);
    }

    public Task<WorkItemEditReceipt?> RecoverWorkItemEditAsync(WorkItemEditRecoveryRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var receipt = _lostChecklistEditResponse;
        return Task.FromResult(IsChecklistEditFixture(request.ProjectId) && receipt is not null &&
            receipt.WorkItemId == request.WorkItemId && receipt.RequestId == request.RequestId &&
            receipt.RequestHash == request.ExpectedRequestHash && receipt.HashVersion == request.HashVersion ? receipt : null);
    }
}
