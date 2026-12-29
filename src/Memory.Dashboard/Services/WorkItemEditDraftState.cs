using System.Net;
using Memory.Application;

namespace Memory.Dashboard.Services;

/// <summary>Non-secret recovery metadata only. IdentityKey must be a subject key, never a credential.</summary>
public sealed record WorkItemEditRecoveryCheckpoint(string IdentityKey, string ProjectId, Guid WorkItemId,
    string RequestId, string ExpectedRequestHash, string HashVersion);

/// <summary>
/// Holds one scoped draft and the metadata needed to recover its exact pending intent.
/// The Dashboard shares the recovery journal across editors in one circuit.
/// </summary>
public sealed class WorkItemEditDraftState : IDisposable
{
    private readonly IWorkItemEditingApi _api;
    private readonly Func<string> _requestId;
    private readonly WorkItemEditRecoveryJournal _recoveryJournal;
    private readonly IWorkItemEditBrowserRecoveryStore? _browserRecovery;
    private DashboardExportAccount? _account;
    private CancellationTokenSource? _read, _write, _recovery, _browserRead;
    private PendingEdit? _pending;
    private long _generation;
    private bool _disposed, _browserReadAttempted, _browserReady;

    public WorkItemEditDraftState(IWorkItemEditingApi api, Func<string>? requestIdFactory = null)
        : this(api, new WorkItemEditRecoveryJournal(), requestIdFactory) { }

    internal WorkItemEditDraftState(IWorkItemEditingApi api, WorkItemEditRecoveryJournal recoveryJournal,
        Func<string>? requestIdFactory = null, IWorkItemEditBrowserRecoveryStore? browserRecovery = null)
    {
        _api = api;
        _recoveryJournal = recoveryJournal;
        _requestId = requestIdFactory ?? (() => Guid.NewGuid().ToString("N"));
        _browserRecovery = browserRecovery;
    }

    public string ProjectId { get; private set; } = string.Empty;
    public Guid WorkItemId { get; private set; }
    public string IdentityKey { get; private set; } = string.Empty;
    public ProjectWorkItemResult? Base { get; private set; }
    public ProjectWorkItemResult? Comparison { get; private set; }
    public WorkItemEditPatch Draft { get; private set; } = new();
    public bool HasDraft { get; private set; }
    public bool Loading { get; private set; }
    public bool Saving { get; private set; }
    public bool Recovering { get; private set; }
    public bool OutcomeUnknown { get; private set; }
    public string? ConflictCode { get; private set; }
    public long? ServerRevision { get; private set; }
    public string? Error { get; private set; }
    public WorkItemEditReceipt? LastReceipt { get; private set; }
    public bool CheckingRecoveryStorage { get; private set; }
    public bool RecoveryStorageReady => _browserRecovery is null || _browserReady;
    public bool RecoveryStorageUnavailable => _browserReadAttempted && !CheckingRecoveryStorage && !RecoveryStorageReady;
    public bool CanApply => ValidBinding && Base?.Revision is > 0 && !Loading && !Saving && !Recovering &&
        RecoveryStorageReady && !OutcomeUnknown && ConflictCode is null;

    public void Bind(string projectId, Guid workItemId, string identityKey, DashboardExportAccount? account = null)
    {
        if (_disposed) return;
        var project = projectId.Trim(); var identity = identityKey.Trim();
        if (ProjectContext.Matches(ProjectId, project) && WorkItemId == workItemId && IdentityKey == identity && _account == account) return;
        _generation++;
        Cancel(ref _read); Cancel(ref _write); Cancel(ref _recovery); Cancel(ref _browserRead);
        ProjectId = project; WorkItemId = workItemId; IdentityKey = identity; _account = account;
        Base = Comparison = null; Draft = new(); HasDraft = false;
        Loading = Saving = Recovering = OutcomeUnknown = false;
        _browserReadAttempted = _browserReady = CheckingRecoveryStorage = false;
        ConflictCode = Error = null; ServerRevision = null; LastReceipt = null; _pending = null;
        // Only metadata survives scope changes. It is not exposed for another identity/target.
        if (ValidBinding && _recoveryJournal.Find(IdentityKey, ProjectId, WorkItemId) is { } checkpoint)
            SetRecoveryPending(checkpoint);
    }

    internal async Task<bool> InitializeRecoveryStorageAsync(bool retry = false)
    {
        if (_browserRecovery is null || _disposed || !ValidBinding || CheckingRecoveryStorage || RecoveryStorageReady ||
            (_browserReadAttempted && !retry) || Saving || Recovering) return false;

        Cancel(ref _browserRead);
        var request = _browserRead = new();
        var generation = _generation;
        _browserReadAttempted = CheckingRecoveryStorage = true;
        try
        {
            var checkpoint = await _browserRecovery.ReadAsync(IdentityKey, ProjectId, WorkItemId, request.Token);
            if (!Current(generation, request, _browserRead)) return false;
            if (checkpoint is not null && !RestoreCheckpoint(checkpoint, allowDraft: true))
                throw new InvalidDataException("Browser and circuit recovery records disagree.");
            _browserReady = true;
            if (retry && !OutcomeUnknown) Error = null;
        }
        catch (Exception)
        {
            if (!Current(generation, request, _browserRead)) return false;
            Error = DashboardLanguage.Text("無法確認此分頁的原請求核對資料。請重試讀取，確認前暫停寫入。", "Could not confirm this tab’s recovery information. Retry loading it before editing.");
        }
        finally { if (Current(generation, request, _browserRead)) CheckingRecoveryStorage = false; }
        return true;
    }

    public Task LoadAsync()
    {
        if (HasDraft || ConflictCode is not null)
        {
            Error = DashboardLanguage.Text("草稿已保留，請先重新載入比較，再明確採用讀取版本。", "Your draft is retained. Reload for comparison and adopt the revision.");
            return Task.CompletedTask;
        }
        return ReadAsync(comparison: false);
    }

    public Task ReloadForComparisonAsync() => ReadAsync(comparison: true);

    public bool AcceptComparison()
    {
        if (_disposed || Saving || Recovering || Loading || OutcomeUnknown || !ValidRow(Comparison) || Comparison!.Revision is not > 0)
            return false;
        Base = Comparison; Comparison = null; ConflictCode = Error = null; ServerRevision = null;
        return true;
    }

    public void SetDraft(WorkItemEditPatch patch)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(patch);
        if (Loading || Saving || Recovering || OutcomeUnknown || !RecoveryStorageReady)
            throw new InvalidOperationException("Finish the scoped read or resolve the exact pending edit before changing its draft.");
        Draft = patch with
        {
            Tags = patch.Tags is null ? null : Array.AsReadOnly(patch.Tags.ToArray()),
            ChecklistOrder = patch.ChecklistOrder is null ? null : Array.AsReadOnly(patch.ChecklistOrder.ToArray())
        };
        HasDraft = true; Error = null;
    }

    public async Task ApplyAsync(WorkItemEditOperation operation = WorkItemEditOperation.Update, WorkItemEditPatch? patch = null)
    {
        if (_disposed || !ValidBinding || Saving || Recovering || Loading || OutcomeUnknown || !RecoveryStorageReady) return;
        if (ConflictCode is not null)
        {
            Error = DashboardLanguage.Text("草稿已保留，請比較並明確採用重新讀取的版本後再送出。", "Your draft is retained. Compare and adopt the newly read revision before submitting.");
            return;
        }
        if (Base?.Revision is not > 0)
        {
            ConflictCode = SafeEditConflictCodes.MissingReadVersion;
            Error = DashboardLanguage.Text("尚未取得有效的原讀取版本；請重新載入或更新程式。", "A valid original revision is unavailable. Reload or update the application.");
            return;
        }
        WorkItemEditCommand command;
        PendingEdit pending;
        try
        {
            command = WorkItemEditContract.Normalize(new(ProjectId, WorkItemId, Base.Revision, _requestId(), operation,
                patch ?? (operation == WorkItemEditOperation.Update ? Draft : new())));
            var checkpoint = new WorkItemEditRecoveryCheckpoint(IdentityKey, ProjectId, WorkItemId, command.RequestId,
                WorkItemEditContract.Hash(command), WorkItemEditContract.IntentHashVersion);
            pending = new(checkpoint, operation, operation == WorkItemEditOperation.Update && patch is null, command.ExpectedRevision);
        }
        catch (Exception)
        {
            Error = DashboardLanguage.Text("無法建立有效的編輯要求，草稿已保留；尚未送出儲存。", "Could not prepare a valid edit request. Your draft is retained and nothing was submitted.");
            return;
        }

        // Reserve the original identity before any network work, including between overlapping editors.
        var remembered = _recoveryJournal.Remember(pending.Checkpoint);
        if (!ReferenceEquals(remembered, pending.Checkpoint))
        {
            SetRecoveryPending(remembered);
            Error = DashboardLanguage.Text("此待辦仍有原請求待核對。", "This work item has a request awaiting recovery.");
            return;
        }

        Cancel(ref _read); Cancel(ref _write);
        Loading = false; Comparison = null; LastReceipt = null; Error = null;
        var request = _write = new(); var generation = _generation;
        _pending = pending;
        Saving = true;
        try
        {
            if (!await ReserveBrowserAsync(pending, generation, request)) return;
            var receipt = _account is { } account
                ? await _api.ApplyWorkItemEditAsync(command, account, request.Token)
                : await _api.ApplyWorkItemEditAsync(command, request.Token);
            if (!Current(generation, request, _write)) return;
            if (!Matches(receipt, pending)) { Unknown(DashboardLanguage.Text("回應無法綁定原編輯；保留原請求並核對回執。", "The response could not be matched to the edit. Check the original request receipt.")); return; }
            if (await ClearPendingAsync(pending, generation, request)) Complete(receipt, pending);
        }
        catch (SafeEditConflictException ex)
        {
            if (!Current(generation, request, _write)) return;
            if (!await ClearPendingAsync(pending, generation, request)) return;
            ConflictCode = KnownConflict(ex.Code);
            ServerRevision = ex.CurrentRevision is > 0 ? ex.CurrentRevision : null;
            Error = DashboardLanguage.Text("儲存發生衝突，草稿及原讀取版本已保留；請重新載入比較。", "The save conflicted with another revision. Your draft and original revision are retained. Reload for comparison.");
        }
        catch (NotSupportedException)
        {
            if (!Current(generation, request, _write)) return;
            if (await ClearPendingAsync(pending, generation, request)) Error = DashboardLanguage.Text("此伺服器尚未提供版本化編輯；草稿已保留。", "This server does not support revision-based edits. Your draft is retained.");
        }
        catch (HttpRequestException ex) when (DefiniteRejection(ex.StatusCode))
        {
            if (!Current(generation, request, _write)) return;
            if (await ClearPendingAsync(pending, generation, request)) Error = DashboardLanguage.Text("伺服器拒絕此編輯，草稿已保留；請確認存取範圍及契約。", "The server rejected this edit. Your draft is retained. Check your access and the request.");
        }
        catch (Exception)
        {
            if (Current(generation, request, _write)) Unknown(DashboardLanguage.Text("儲存結果未知；保留原請求，請核對回執，不要重新送出。", "The save outcome is unknown. Check the original receipt before submitting another edit."));
        }
        finally { if (Current(generation, request, _write)) Saving = false; }
    }

    public async Task RecoverAsync()
    {
        if (_disposed || !OutcomeUnknown || _pending is null || Saving || Recovering || !ValidBinding || !RecoveryStorageReady) return;
        Cancel(ref _read); Loading = false; Comparison = null;
        Cancel(ref _recovery);
        var pending = _pending; var request = _recovery = new(); var generation = _generation;
        Recovering = true; Error = null;
        try
        {
            if (_browserRecovery is not null)
                await _browserRecovery.EnsureCurrentIdentityAsync(pending.Checkpoint.IdentityKey);
            if (!Current(generation, request, _recovery)) return;
            var recovery = Recovery(pending.Checkpoint);
            var receipt = _account is { } account
                ? await _api.RecoverWorkItemEditAsync(recovery, account, request.Token)
                : await _api.RecoverWorkItemEditAsync(recovery, request.Token);
            if (!Current(generation, request, _recovery)) return;
            if (receipt is null) { Unknown(DashboardLanguage.Text("尚未取得原請求的已提交回執；結果仍未知，不會自動重送。", "The original receipt is unavailable. The outcome is still unknown. The request will not be resent automatically.")); return; }
            if (!Matches(receipt, pending)) { Unknown(DashboardLanguage.Text("回執不符合原編輯指紋；結果仍未知。", "The receipt did not match the edit fingerprint. The outcome is unknown.")); return; }
            if (await ClearPendingAsync(pending, generation, request, recovering: true)) Complete(receipt, pending);
        }
        catch (Exception)
        {
            if (Current(generation, request, _recovery)) Unknown(DashboardLanguage.Text("無法核對原請求回執；結果仍未知，不會自動重送。", "Could not validate the original receipt. The outcome is unknown. The request will not be resent automatically."));
        }
        finally { if (Current(generation, request, _recovery)) Recovering = false; }
    }

    public WorkItemEditRecoveryCheckpoint? CaptureCheckpoint() => _disposed ? null : _pending?.Checkpoint;

    public bool RestoreCheckpoint(WorkItemEditRecoveryCheckpoint checkpoint) => RestoreCheckpoint(checkpoint, allowDraft: false);

    private bool RestoreCheckpoint(WorkItemEditRecoveryCheckpoint checkpoint, bool allowDraft)
    {
        if (_disposed || !ValidBinding || Saving || Recovering || (HasDraft && !allowDraft) || checkpoint is null ||
            checkpoint.IdentityKey != IdentityKey || checkpoint.WorkItemId != WorkItemId || !ProjectContext.Matches(checkpoint.ProjectId, ProjectId))
            return false;
        WorkItemEditRecoveryRequest recovery;
        try { recovery = WorkItemEditRecovery.Normalize(Recovery(checkpoint)); }
        catch (ArgumentException) { return false; }
        var normalized = checkpoint with { ProjectId = recovery.ProjectId, RequestId = recovery.RequestId, ExpectedRequestHash = recovery.ExpectedRequestHash };
        if (_pending is not null && !SameCheckpoint(_pending.Checkpoint, normalized)) return false;
        var remembered = _recoveryJournal.Remember(normalized);
        if (!SameCheckpoint(remembered, normalized)) return false;
        SetRecoveryPending(remembered);
        Error = DashboardLanguage.Text("已還原原請求核對資料；尚未確認儲存結果。", "The original recovery information was restored. The save outcome is still unconfirmed.");
        return true;
    }

    private async Task ReadAsync(bool comparison)
    {
        if (_disposed || !ValidBinding || Saving || Recovering || (comparison && OutcomeUnknown)) return;
        Cancel(ref _read);
        var request = _read = new(); var generation = _generation;
        Loading = true; Error = null;
        if (comparison) Comparison = null; else Base = null;
        try
        {
            var result = _account is { } account
                ? await _api.GetWorkItemForEditAsync(ProjectId, WorkItemId, account, request.Token)
                : await _api.GetWorkItemForEditAsync(ProjectId, WorkItemId, request.Token);
            if (!Current(generation, request, _read)) return;
            if (!ValidRow(result)) { Error = DashboardLanguage.Text("目前範圍的待辦資料不可用。", "The work item is unavailable in this scope."); return; }
            if (!comparison) Base = result;
            if (result!.Revision is not > 0)
            {
                Error = DashboardLanguage.Text("讀取未提供有效版本；不會以預設版本代填或儲存。", "The server returned no valid original revision. Editing is disabled.");
                return;
            }
            if (!comparison) return;
            if (result.Revision < Base?.Revision || result.Revision < ServerRevision ||
                (ConflictCode == SafeEditConflictCodes.StaleReadVersion && result.Revision == Base?.Revision))
            {
                Error = DashboardLanguage.Text("比較版本尚未反映目前已知修訂，草稿已保留。請重新讀取。", "The comparison is older than the known revision. Your draft is retained. Reload to try again.");
                return;
            }
            Comparison = result;
        }
        catch (Exception)
        {
            if (Current(generation, request, _read)) Error = DashboardLanguage.Text("無法讀取目前範圍的待辦；草稿已保留。", "Could not load this work item. Your draft is retained.");
        }
        finally { if (Current(generation, request, _read)) Loading = false; }
    }

    private void Complete(WorkItemEditReceipt receipt, PendingEdit pending)
    {
        LastReceipt = receipt;
        // A separately obtained newer read may be retained, but server conflict counters
        // never become a base version. The receipt itself is only its original snapshot.
        if (Base?.Revision is not > 0 || Base.Revision <= receipt.Revision) Base = receipt.Result;
        if (pending.ClearDraft) { Draft = new(); HasDraft = false; }
        Comparison = null; ConflictCode = Error = null; ServerRevision = null;
        OutcomeUnknown = false;
    }

    private bool Matches(WorkItemEditReceipt? receipt, PendingEdit pending)
        => receipt is not null && receipt.ReceiptId != Guid.Empty && receipt.WorkItemId == WorkItemId &&
           ProjectContext.Matches(receipt.ProjectId, ProjectId) && receipt.RequestId == pending.Checkpoint.RequestId &&
           receipt.RequestHash == pending.Checkpoint.ExpectedRequestHash && receipt.HashVersion == pending.Checkpoint.HashVersion &&
           (!pending.Operation.HasValue || receipt.Operation == pending.Operation.Value) && receipt.Revision > 0 &&
           receipt.PreviousRevision > 0 && (!pending.OriginalRevision.HasValue || receipt.PreviousRevision == pending.OriginalRevision.Value) &&
           Enum.IsDefined(receipt.Operation) &&
           (receipt.Changed ? receipt.HistoryId is not null && receipt.HistoryId != Guid.Empty &&
               receipt.PreviousRevision < long.MaxValue && receipt.Revision == receipt.PreviousRevision + 1
               : receipt.HistoryId is null && receipt.Revision == receipt.PreviousRevision) &&
           receipt.Result is not null && ValidRow(receipt.Result) && receipt.Result.Revision == receipt.Revision;

    private void Unknown(string message) { OutcomeUnknown = true; Error = message; }
    private void SetRecoveryPending(WorkItemEditRecoveryCheckpoint checkpoint)
    {
        _pending = new(checkpoint, null, false, null);
        OutcomeUnknown = true;
        LastReceipt = null;
    }

    private async Task<bool> ReserveBrowserAsync(PendingEdit pending, long generation, CancellationTokenSource request)
    {
        if (_browserRecovery is null) return true;
        try
        {
            var existing = await _browserRecovery.ReserveAsync(pending.Checkpoint, request.Token);
            if (!Current(generation, request, _write)) return false;
            if (existing is null) return true;
            Forget(pending);
            SetRecoveryPending(_recoveryJournal.Remember(existing));
            Error = DashboardLanguage.Text("此分頁已有原請求待核對。", "This tab has a request awaiting recovery.");
        }
        catch (Exception)
        {
            if (Current(generation, request, _write))
            {
                Forget(pending);
                _browserReady = false;
                Error = DashboardLanguage.Text("未能確認核對資料已保存，本次編輯尚未送出。請重試讀取。", "Could not confirm that recovery information was saved. The edit was not submitted. Retry loading it.");
            }
        }
        return false;
    }

    private async Task<bool> ClearPendingAsync(PendingEdit pending, long generation, CancellationTokenSource request, bool recovering = false)
    {
        try
        {
            if (_browserRecovery is not null)
                await _browserRecovery.ClearAsync(pending.Checkpoint, request.Token);
        }
        catch (Exception)
        {
            if (Current(generation, request, recovering ? _recovery : _write))
                Unknown(DashboardLanguage.Text("原請求核對資料尚未清除。請再次核對回執，暫停新的送出。", "Recovery information could not be cleared. Check the receipt again before submitting new edits."));
            return false;
        }
        if (!Current(generation, request, recovering ? _recovery : _write)) return false;
        Forget(pending);
        return true;
    }

    private void Forget(PendingEdit pending)
    {
        _recoveryJournal.Forget(pending.Checkpoint);
        if (ReferenceEquals(_pending, pending)) _pending = null;
    }
    private bool ValidRow(ProjectWorkItemResult? result) => result is not null && result.Id == WorkItemId && ProjectContext.Matches(result.ProjectId, ProjectId);
    private bool ValidBinding => IdentityKey.Length > 0 && ProjectId.Length > 0 && WorkItemId != Guid.Empty &&
        !ProjectContext.IsShared(ProjectId) && !ProjectContext.IsUser(ProjectId) && ProjectId != ProjectContext.AllProjectIdsSentinel;
    private bool Current(long generation, CancellationTokenSource request, CancellationTokenSource? active)
        => !_disposed && generation == _generation && ReferenceEquals(request, active);
    private static WorkItemEditRecoveryRequest Recovery(WorkItemEditRecoveryCheckpoint checkpoint)
        => new(checkpoint.ProjectId, checkpoint.WorkItemId, checkpoint.RequestId, checkpoint.ExpectedRequestHash, checkpoint.HashVersion);
    private static bool SameCheckpoint(WorkItemEditRecoveryCheckpoint left, WorkItemEditRecoveryCheckpoint right)
        => left.IdentityKey == right.IdentityKey && ProjectContext.Matches(left.ProjectId, right.ProjectId) &&
           left.WorkItemId == right.WorkItemId && left.RequestId == right.RequestId &&
           left.ExpectedRequestHash == right.ExpectedRequestHash && left.HashVersion == right.HashVersion;
    private static string KnownConflict(string code) => code is SafeEditConflictCodes.MissingReadVersion or SafeEditConflictCodes.StaleReadVersion or
        SafeEditConflictCodes.RequestIdentityMismatch or SafeEditConflictCodes.RequiresReopen ? code : "EditConflict";
    private static bool DefiniteRejection(HttpStatusCode? status) => status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or
        HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.PreconditionFailed or HttpStatusCode.UnprocessableEntity;
    private static void Cancel(ref CancellationTokenSource? request) { request?.Cancel(); request?.Dispose(); request = null; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _generation++;
        Cancel(ref _read); Cancel(ref _write); Cancel(ref _recovery); Cancel(ref _browserRead);
        Base = Comparison = null; Draft = new(); HasDraft = false; LastReceipt = null;
        Loading = Saving = Recovering = OutcomeUnknown = false;
        ConflictCode = Error = null; ServerRevision = null; _pending = null;
    }

    private sealed record PendingEdit(WorkItemEditRecoveryCheckpoint Checkpoint, WorkItemEditOperation? Operation, bool ClearDraft, long? OriginalRevision);
}
