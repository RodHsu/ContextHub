using System.Globalization;
using Memory.Application;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace Memory.Dashboard.Components.Shared;

public partial class WorkItemEditorPanel
{
    [Parameter] public string ProjectId { get; set; } = string.Empty;
    [Parameter] public Guid WorkItemId { get; set; }
    [Parameter] public string IdentityKey { get; set; } = string.Empty;
    [Parameter] public EventCallback<ProjectWorkItemResult> Committed { get; set; }
    [CascadingParameter] private Task<AuthenticationState>? EditingAuthenticationState { get; set; }
    [Inject] private WorkItemEditRecoveryJournal RecoveryJournal { get; set; } = null!;
    [Inject] private IWorkItemEditBrowserRecoveryStore BrowserRecovery { get; set; } = null!;

    private WorkItemEditDraftState? _state;
    private WorkItemEditDraftState State => _state ??= new(ApiClient, RecoveryJournal, browserRecovery: BrowserRecovery);
    private bool _disposed, _priorityValid = true, _dueValid = true;
    private string _boundProject = string.Empty, _boundIdentity = string.Empty, _priorityInput = string.Empty, _dueInput = string.Empty;
    private Guid _boundId;
    private DashboardExportAccount? _boundAccount;
    private Guid? _lastNotifiedReceipt;
    private ChecklistDraft? _checklistDraft;
    private long _generation;
    private bool ValidSelection => _boundId != Guid.Empty && _boundProject.Length > 0 && _boundIdentity.Length > 0;
    private bool Busy => State.Loading || State.Saving || State.Recovering || State.CheckingRecoveryStorage;
    private bool FieldsDisabled => _disposed || Busy || State.OutcomeUnknown || _checklistDraft is not null ||
        !State.RecoveryStorageReady || State.Base is null || State.Base.IsArchived || State.Base.Revision is not > 0;
    private bool CanSave => !FieldsDisabled && State.CanApply && State.HasDraft && _priorityValid && _dueValid;
    private bool LifecycleDisabled => EditActionDisabled || _checklistDraft is not null;
    private bool EditActionDisabled => _disposed || !State.CanApply || State.HasDraft || !_priorityValid || !_dueValid;
    private bool RestoreDisabled => _disposed || !State.CanApply || State.Base?.IsArchived != true;
    private bool StructuralDisabled => LifecycleDisabled || State.Base?.IsArchived != false;
    private bool CanAddChecklistItem => !StructuralDisabled && State.Base is { Status: not ProjectWorkItemStatus.Completed } item && item.ChecklistItems.Count < 100;
    private bool ChecklistDraftReadOnly => Busy || State.OutcomeUnknown;
    private bool CanSubmitChecklistDraft => _checklistDraft is { } draft && !EditActionDisabled &&
        State.Base is { IsArchived: false } item && (draft.Operation switch
        {
            WorkItemEditOperation.ChecklistAdd => item.Status != ProjectWorkItemStatus.Completed &&
                item.ChecklistItems.Count < 100 && CurrentChecklistItem(draft.Id) is null && ValidChecklistText(draft.Text),
            WorkItemEditOperation.ChecklistText => CurrentChecklistItem(draft.Id) is { } leaf &&
                ValidChecklistText(draft.Text) && draft.Text.Trim() != leaf.Content,
            WorkItemEditOperation.ChecklistRemove => CurrentChecklistItem(draft.Id) is not null,
            _ => false
        });
    private string TitleValue => State.Draft.Title ?? State.Base?.Title ?? string.Empty;
    private string DescriptionValue => State.Draft.Description ?? State.Base?.Description ?? string.Empty;
    private string TagsValue => string.Join(", ", State.Draft.Tags ?? State.Base?.Tags ?? []);
    private string PriorityValue => !_priorityValid ? _priorityInput : (State.Draft.Priority ?? State.Base?.Priority)?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
    private string DefinitionValue => (State.Draft.DefinitionState ?? State.Base?.DefinitionState)?.ToString() ?? string.Empty;
    private EditDueAtMode DueMode => State.Draft.DueAt?.Mode ?? EditDueAtMode.Keep;
    private string DueInputValue => DueMode == EditDueAtMode.Set ? _dueInput : UtcInput(State.Base?.DueAt);
    private string StatusText => State.Saving ? T("儲存中；請勿重新送出。", "Saving. Please wait.") :
        State.Recovering ? T("核對原請求回執中。", "Checking the original request receipt.") :
        State.Loading ? T("讀取目前範圍資料中。", "Loading the selected work item.") :
        State.OutcomeUnknown ? T("原請求結果未知。", "The original request outcome is unknown.") :
        T("僅使用實際讀取版本進行編輯。", "Edits use the original revision read from the server.");

    protected override async Task OnParametersSetAsync()
    {
        if (_disposed) return;
        var project = ProjectId?.Trim() ?? string.Empty; var identity = IdentityKey?.Trim() ?? string.Empty;
        DashboardExportAccount? account = null;
        if (identity.StartsWith("tenant:", StringComparison.Ordinal))
        {
            if (EditingAuthenticationState?.IsCompletedSuccessfully == true &&
                WorkItemEditorIdentity.SubjectKey(EditingAuthenticationState.Result.User) == identity)
            {
                account = DashboardExportAccount.Require(EditingAuthenticationState.Result.User);
            }
            else identity = string.Empty;
        }
        if (_boundId == WorkItemId && _boundIdentity == identity && _boundAccount == account &&
            ProjectContext.Matches(_boundProject, project)) return;
        _generation++; _boundProject = project; _boundId = WorkItemId; _boundIdentity = identity; _lastNotifiedReceipt = null;
        _boundAccount = account;
        ResetValidation(); _checklistDraft = null; State.Bind(project, WorkItemId, identity, account);
        if (ValidSelection) await State.LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (await State.InitializeRecoveryStorageAsync() && !_disposed) StateHasChanged();
    }

    private void TitleChanged(ChangeEventArgs args) => Change(patch => patch with { Title = args.Value?.ToString() ?? string.Empty });
    private void DescriptionChanged(ChangeEventArgs args) => Change(patch => patch with { Description = args.Value?.ToString() ?? string.Empty });
    private void TagsChanged(ChangeEventArgs args) => Change(patch => patch with
    {
        Tags = (args.Value?.ToString() ?? string.Empty)
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
    });
    private void PriorityChanged(ChangeEventArgs args)
    {
        if (FieldsDisabled) return;
        _priorityInput = args.Value?.ToString() ?? string.Empty;
        _priorityValid = int.TryParse(_priorityInput, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 100;
        if (_priorityValid) Change(patch => patch with { Priority = value });
    }
    private void DefinitionChanged(ChangeEventArgs args)
    {
        if (Enum.TryParse<ProjectWorkItemDefinitionState>(args.Value?.ToString(), out var value) && Enum.IsDefined(value))
            Change(patch => patch with { DefinitionState = value });
    }
    private void DueModeChanged(ChangeEventArgs args)
    {
        if (FieldsDisabled || !Enum.TryParse<EditDueAtMode>(args.Value?.ToString(), out var mode) || !Enum.IsDefined(mode)) return;
        _dueValid = true;
        if (mode == EditDueAtMode.Set)
        {
            _dueInput = UtcInput(State.Base?.DueAt);
            SetDueValue();
        }
        else Change(patch => patch with { DueAt = mode == EditDueAtMode.Keep ? null : new(EditDueAtMode.Clear) });
    }
    private void DueValueChanged(ChangeEventArgs args)
    {
        if (FieldsDisabled || DueMode != EditDueAtMode.Set) return;
        _dueInput = args.Value?.ToString() ?? string.Empty; SetDueValue();
    }
    private void SetDueValue()
    {
        _dueValid = DateTimeOffset.TryParseExact(_dueInput, ["yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value);
        Change(patch => patch with { DueAt = new(EditDueAtMode.Set, _dueValid ? value : null) });
    }
    private void Change(Func<WorkItemEditPatch, WorkItemEditPatch> change)
    {
        if (!FieldsDisabled) State.SetDraft(change(State.Draft));
    }

    private Task SaveAsync() => CanSave ? RunAsync(() => State.ApplyAsync()) : Task.CompletedTask;
    private Task CompleteAsync() => StructuralDisabled || State.Base!.ChecklistItems.Any(row => !row.IsCompleted)
        ? Task.CompletedTask : RunAsync(() => State.ApplyAsync(WorkItemEditOperation.Update, new(Status: ProjectWorkItemStatus.Completed)));
    private Task ReopenAsync() => StructuralDisabled || State.Base?.Status != ProjectWorkItemStatus.Completed
        ? Task.CompletedTask : RunAsync(() => State.ApplyAsync(WorkItemEditOperation.Reopen));
    private Task ArchiveAsync() => LifecycleDisabled || State.Base?.IsArchived != false
        ? Task.CompletedTask : RunAsync(() => State.ApplyAsync(WorkItemEditOperation.Archive));
    private Task RestoreAsync() => RestoreDisabled
        ? Task.CompletedTask : RunAsync(() => State.ApplyAsync(WorkItemEditOperation.Restore));
    private Task ChecklistChangedAsync(long? revision, ProjectWorkItemChecklistItemResult leaf, ChangeEventArgs args)
    {
        if (StructuralDisabled || State.Base?.Revision != revision ||
            State.Base?.Status == ProjectWorkItemStatus.Completed && leaf.IsCompleted) return Task.CompletedTask;
        var completed = args.Value is bool value ? value : bool.TryParse(args.Value?.ToString(), out var parsed) && parsed;
        return RunAsync(() => State.ApplyAsync(WorkItemEditOperation.ChecklistComplete, new(ChecklistItemId: leaf.Id, IsCompleted: completed)));
    }

    private ProjectWorkItemChecklistItemResult? CurrentChecklistItem(Guid id)
        => State.Base?.ChecklistItems.FirstOrDefault(leaf => leaf.Id == id);

    private static bool ValidChecklistText(string text) => text.Trim().Length is > 0 and <= 500;

    private void StartChecklistAdd(long? revision)
    {
        if (CanAddChecklistItem && State.Base?.Revision == revision)
            _checklistDraft = ChecklistDraft.Open(WorkItemEditOperation.ChecklistAdd, Guid.NewGuid(), string.Empty);
    }

    private void StartChecklistChange(long? revision, Guid id, WorkItemEditOperation operation)
    {
        if (!StructuralDisabled && State.Base?.Revision == revision && CurrentChecklistItem(id) is { } leaf)
            _checklistDraft = ChecklistDraft.Open(operation, id, leaf.Content);
    }

    private void ChecklistTextChanged(ChecklistDraft draft, ChangeEventArgs args)
    {
        if (!ChecklistDraftReadOnly && _checklistDraft is { } current && current.InstanceId == draft.InstanceId)
            _checklistDraft = current with { Text = args.Value?.ToString() ?? string.Empty };
    }

    private void CancelChecklistDraft(ChecklistDraft draft)
    {
        if (!ChecklistDraftReadOnly && _checklistDraft?.InstanceId == draft.InstanceId)
            _checklistDraft = null;
    }

    private Task SubmitChecklistDraftAsync(long? revision, ChecklistDraft draft)
    {
        if (!CanSubmitChecklistDraft || State.Base?.Revision != revision || _checklistDraft != draft) return Task.CompletedTask;
        var content = draft.Operation == WorkItemEditOperation.ChecklistRemove ? null : draft.Text.Trim();
        return RunAsync(() => State.ApplyAsync(draft.Operation, new(ChecklistItemId: draft.Id, ChecklistContent: content)));
    }

    private Task MoveChecklistItemAsync(long? revision, Guid id, int offset)
    {
        if (StructuralDisabled || State.Base is not { } item || item.Revision != revision) return Task.CompletedTask;
        var order = item.ChecklistItems.OrderBy(leaf => leaf.SortOrder).Select(leaf => leaf.Id).ToArray();
        var index = Array.IndexOf(order, id);
        var destination = index + offset;
        if (index < 0 || destination < 0 || destination >= order.Length) return Task.CompletedTask;
        (order[index], order[destination]) = (order[destination], order[index]);
        return RunAsync(() => State.ApplyAsync(WorkItemEditOperation.ChecklistReorder, new(ChecklistOrder: order)));
    }
    private Task CompareAsync() => Busy || State.OutcomeUnknown ? Task.CompletedTask : RunAsync(State.ReloadForComparisonAsync, notify: false);
    private void AdoptComparison(ProjectWorkItemResult comparison)
    {
        if (!_disposed && ReferenceEquals(State.Comparison, comparison))
            State.AcceptComparison();
    }
    private Task RecoverAsync() => Busy || !State.OutcomeUnknown ? Task.CompletedTask : RunAsync(State.RecoverAsync);
    private Task LoadAsync() => Busy || State.OutcomeUnknown ? Task.CompletedTask : RunAsync(State.LoadAsync, notify: false);

    // Event IDs can survive a render when the callback delegate is otherwise equal.
    // Bind the rendered controls to their original scope, not the current target at dispatch.
    private void InScope(long renderedGeneration, Action action)
    {
        if (!_disposed && renderedGeneration == _generation) action();
    }
    private Task InScopeAsync(long renderedGeneration, Func<Task> action)
        => !_disposed && renderedGeneration == _generation ? action() : Task.CompletedTask;

    private async Task RunAsync(Func<Task> operation, bool notify = true)
    {
        if (_disposed) return;
        var generation = _generation;
        var task = operation();
        await InvokeAsync(StateHasChanged);
        await task;
        if (_disposed || generation != _generation) return;
        if (notify && State.LastReceipt is { } receipt && receipt.ReceiptId != _lastNotifiedReceipt &&
            receipt.WorkItemId == _boundId && ProjectContext.Matches(receipt.ProjectId, _boundProject))
        {
            _lastNotifiedReceipt = receipt.ReceiptId;
            if (_checklistDraft?.Operation == receipt.Operation) _checklistDraft = null;
            if (!State.HasDraft) ResetValidation();
            await Committed.InvokeAsync(receipt.Result);
        }
    }

    private void ResetValidation() { _priorityValid = _dueValid = true; _priorityInput = _dueInput = string.Empty; }
    private static string T(string zh, string en) => DashboardLanguage.Text(zh, en);

    private static string UtcInput(DateTimeOffset? value) => value?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty;
    private static string UtcText(DateTimeOffset? value) => value?.ToUniversalTime().ToString("yyyy/MM/dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) ?? T("未設定", "Not set");
    private string DraftMaturityLabel(ProjectWorkItemResult item) => WorkItemMaturityDisplay.Label(
        WorkItemMaturityDisplay.Effective(State.Draft.DefinitionState ?? item.DefinitionState, State.Draft.Status ?? item.Status));

    private string DraftDueLabel(ProjectWorkItemResult item) => DueMode switch
    {
        EditDueAtMode.Clear => T("明確清除", "Clear"),
        EditDueAtMode.Set when !_dueValid => T("日期時間無效", "Invalid date and time"),
        EditDueAtMode.Set => UtcText(State.Draft.DueAt?.Value),
        _ => UtcText(item.DueAt)
    };

    private static string StatusLabel(ProjectWorkItemStatus value) => value switch
    {
        ProjectWorkItemStatus.Pending => T("待處理", "Pending"),
        ProjectWorkItemStatus.InProgress => T("進行中", "In progress"),
        ProjectWorkItemStatus.Blocked => T("已阻塞", "Blocked"),
        ProjectWorkItemStatus.Completed => T("已完成", "Completed"),
        _ => T("已取消", "Cancelled")
    };
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _generation++; _state?.Dispose();
        ResetValidation(); _boundProject = _boundIdentity = string.Empty; _boundId = Guid.Empty;
        _checklistDraft = null;
    }

    // Reopening a leaf starts a new draft even at the same work item revision.
    private sealed record ChecklistDraft(Guid InstanceId, WorkItemEditOperation Operation, Guid Id, string OriginalText, string Text)
    {
        public static ChecklistDraft Open(WorkItemEditOperation operation, Guid id, string text)
            => new(Guid.NewGuid(), operation, id, text, text);
    }
}
