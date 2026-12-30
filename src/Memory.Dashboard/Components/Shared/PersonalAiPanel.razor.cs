using System.Globalization;
using System.Text.Json;
using Memory.Application;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Op = Memory.Dashboard.Services.PersonalAiOperation;

namespace Memory.Dashboard.Components.Shared;

public partial class PersonalAiPanel : IDisposable
{
    private static string T(string zh, string en) => DashboardLanguage.Text(zh, en);
    private static readonly string[] Zones = TimeZoneInfo.GetSystemTimeZones()
        .Select(z => TimeZoneInfo.TryConvertWindowsIdToIanaId(z.Id, out var id) ? id : z.Id)
        .Append("Asia/Taipei").Append("UTC").Distinct().Order().ToArray();
    private readonly CancellationTokenSource _lifetime = new();
    private DashboardExportAccount? _account;
    private PersonalAiState? _state;
    private PersonalAiSettings _draft = new();
    private string[] _projects = [];
    private string _query = "";
    private string? _apiKey;
    private int _keyGeneration;
    private string? _notice, _error;
    private bool _busy, _tested, _consent, _showReport, _confirmRevoke, _disposed, _polling, _projectsUnavailable;
    private DateTimeOffset[] _next = [];
    private ElementReference _reload;
    private bool Local => _draft.Provider is "Ollama" or "LocalOpenAI";
    private bool CanReuse => _state?.Settings is { HasKey: true } saved && saved.Provider == _draft.Provider
        && saved.Endpoint == _draft.Endpoint;
    private bool CanTest => !string.IsNullOrWhiteSpace(_draft.Model) && (Local
        ? !string.IsNullOrWhiteSpace(_draft.Endpoint)
        : CanReuse || !string.IsNullOrWhiteSpace(_apiKey));
    private bool CanSave => CanTest && _tested && _consent && (_draft.Projects.Length > 0 || _draft.Shared || _draft.Preferences)
        && (!_draft.Insights || _draft.Projects.Length > 0);
    private int Pending => _state?.Proposals.Count(p => p.Status == "Pending") ?? 0;
    private bool Running => _state?.Runs.Any(run => run.Status is "Pending" or "Running") == true;
    private IEnumerable<int> DayOptions => _draft.Frequency == "Monthly" ? Enumerable.Range(1, 31) : Enumerable.Range(0, 7);
    private string DayName(int day) => _draft.Frequency == "Monthly" ? day.ToString(CultureInfo.InvariantCulture)
        : CultureInfo.GetCultureInfo(DashboardLanguage.Current).DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)day);
    private string ExtraScope => string.Join(" · ", new[]
    {
        _draft.Shared ? T("個人跨專案知識", "Cross-project knowledge") : null,
        _draft.Preferences ? T("偏好", "Preferences") : null,
        _draft.Insights ? T("對話知識", "Conversation insights") : null
    }.OfType<string>().DefaultIfEmpty(T("未選取", "None")));

    internal static string Date(DateTimeOffset instant, string zone)
        => (TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var info) ? TimeZoneInfo.ConvertTime(instant, info) : instant)
            .ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture);

    internal static string Status(string code) => code switch
    {
        "Pending" => T("待處理", "Pending"),
        "Running" => T("執行中", "Running"),
        "Completed" => T("完成", "Completed"),
        "Partial" => T("部分完成", "Partial"),
        "Failed" => T("失敗", "Failed"),
        "Cancelled" => T("已取消", "Cancelled"),
        "Applied" => T("已套用", "Applied"),
        "Rejected" => T("已拒絕", "Rejected"),
        "Restored" => T("已復原", "Restored"),
        _ => code
    };

    private void ClearMessages() => _error = _notice = null;
    private void PrepareResume()
    {
        if (_state is null || _busy || Running) return;
        ReadSettings(_state);
        _draft.Enabled = true;
        _showReport = false;
        _notice = T("已帶入先前的設定。確認資料範圍並儲存後，排程才會恢復。", "Previous settings loaded. Confirm the scope and save to resume.");
    }

    private void ClearPreview() => _next = [];
    private void ResetConsent() => _consent = false;
    private void ChangeConnection() => _tested = _consent = false;
    private void ChangeDestination()
    {
        ClearKey();
        ChangeConnection();
    }

    private void ChangeProvider()
    {
        _draft.Endpoint = _draft.Model = "";
        ChangeDestination();
    }

    private void ClearKey()
    {
        _apiKey = null;
        _keyGeneration++;
    }

    private void EnterKey(ChangeEventArgs args)
    {
        _apiKey = (args.Value as string)?.Trim();
        ChangeConnection();
    }

    private void ChangeFrequency()
    {
        _draft.Days = [];
        ClearPreview();
    }

    private void TimeChanged(ChangeEventArgs args)
    {
        _draft.Time = args.Value as string ?? "";
        ClearPreview();
    }

    private void ToggleProject(string name, bool include)
    {
        _draft.Projects = include ? _draft.Projects.Append(name).ToArray()
            : _draft.Projects.Where(p => !ProjectContext.Matches(p, name)).ToArray();
        ResetConsent();
    }

    private void ToggleDay(int day, bool include)
    {
        _draft.Days = include ? _draft.Days.Append(day).Order().ToArray() : _draft.Days.Where(d => d != day).ToArray();
        ClearPreview();
    }

    protected override Task OnInitializedAsync() => ReloadAsync();

    private Task ReloadAsync() => ExecuteAsync(Op.Read);
    private Task ProposalAsync((Op Action, Guid Id) selection) => ExecuteAsync(selection.Action, selection.Id);

    private void ReadSettings(PersonalAiState state)
    {
        ClearKey();
        _draft = state.Settings with { };
        _next = state.Next;
        _tested = _draft.Version > 0 && (Local || _draft.HasKey) && CanTest;
        ResetConsent();
        _confirmRevoke = false;
        _projects = _projects.Concat(_draft.Projects).Distinct(ProjectContext.IdentityComparer).Order().ToArray();
    }

    private async Task ExecuteAsync(Op op, Guid? id = null, bool background = false)
    {
        if (_disposed || _busy || (op == Op.Save && !CanSave) || (op == Op.Test && !CanTest)) return;

        _busy = true;
        if (!background) ClearMessages();
        var ct = _lifetime.Token;
        try
        {
            _account ??= await DashboardExportAccount.RequireAsync(Authentication);
            await _account.EnsureCurrentAsync(Authentication);
            if (_account.SessionId is null) throw new UnauthorizedAccessException();
            if (op == Op.Read && !background)
            {
                try
                {
                    var list = await Api.GetProjectInformationProjectsAsync(false, _account, ct);
                    _projects = list.Select(p => p.Information.ProjectId)
                        .Where(p => !ProjectContext.IsShared(p) && !ProjectContext.IsUser(p)).ToArray();
                    _projectsUnavailable = false;
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException)
                {
                    // Project discovery is optional. A directory outage must not prevent pause or revocation.
                    _projects = [];
                    _projectsUnavailable = true;
                }
                await _account.EnsureCurrentAsync(Authentication);
            }

            var configuration = op is Op.Save or Op.Test or Op.Preview
                ? new PersonalAiSave(_draft with { }, op == Op.Preview || string.IsNullOrWhiteSpace(_apiKey) ? null : _apiKey)
                : null;
            var command = configuration is null && op != Op.Read
                ? new PersonalAiCommand(_state!.Settings.Version, Guid.NewGuid()) : null;
            var result = await Api.PersonalAiAsync(op, _account, ct, configuration, command, id);
            await _account.EnsureCurrentAsync(Authentication);
            if (_disposed) return;
            if (op == Op.Preview)
            {
                _next = result.Next;
                return;
            }
            if (op == Op.Test)
            {
                _tested = true;
                _notice = T("連線測試成功。請確認資料範圍並儲存。", "Connection verified. Confirm the scope and save.");
                return;
            }

            _state = result;
            if (!background && op is Op.Read or Op.Save or Op.Pause or Op.Revoke) ReadSettings(result);
            if (!background)
                _notice = op switch
                {
                    Op.Read => null,
                    Op.Run => T("已排入佇列，可至執行報告查看結果。", "Queued. Check the report for results."),
                    Op.Pause => T("排程已暫停。勾選啟用並儲存即可恢復。", "Paused. Enable the schedule and save to resume."),
                    Op.Revoke => T("金鑰已撤銷。", "Key revoked."),
                    Op.Save => T("已儲存個人設定。", "Personal settings saved."),
                    _ => T("已更新審核結果。", "Review updated.")
                };
            if (Running && !_polling) _ = FollowRunAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException or OperationCanceledException or PersonalAiException)
        {
            if (_disposed) return;
            if (op == Op.Test) _tested = false;
            if (ex is UnauthorizedAccessException || op == Op.Read && !background)
            {
                _state = null;
                _account = null;
                _projects = [];
                _draft = new();
                ClearKey();
            }
            _error = ex switch
            {
                UnauthorizedAccessException => T("請重新登入。", "Please sign in again."),
                PersonalAiException failure => Explain(failure.Message),
                _ => T("無法確認結果，請重新讀取後再操作。", "Result unconfirmed. Reload before trying again.")
            };
        }
        finally
        {
            _busy = false;
        }
    }

    internal static string Explain(string code) => code switch
    {
        "" => "",
        "connection_test" => T("連線測試", "Connection test"),
        "cancelled" => T("已取消這次排程。", "This scheduled run was cancelled."),
        "invalid_settings" => T("請確認專案、日期、時區與用量上限。", "Check projects, days, time zone and limits."),
        "version_conflict" or "stale_proposal" => T("資料已變更，請重新讀取並核對版本。", "Data changed. Reload and review the latest version."),
        "invalid_connection" => T("請確認供應商、模型、目的地與金鑰。", "Check the provider, model, destination and key."),
        "budget_exceeded" => T("用量超過上限或無法估價。", "Limit exceeded or pricing unavailable."),
        "already_running" => T("已有執行中的工作。", "A run is already in progress."),
        "key_rejected" or "invalid_key" or "missing_key" => T("請確認 API 金鑰是否有效。", "Check the API key."),
        "invalid_model" or "model_rejected" => T("請確認模型名稱及存取權限。", "Check model name and access."),
        "endpoint_denied" => T("請使用平台核准的 HTTPS 來源。", "Use a platform-approved HTTPS origin."),
        "provider_unreachable" => T("平台無法連線至供應商。", "The platform cannot reach this provider."),
        "rate_limited" => T("供應商已限制請求頻率。", "Provider rate limit reached."),
        "provider_timeout" or "invalid_reply" or "provider_error" or "interrupted" => T("結果未明，已保留預估用量。請核對供應商計費紀錄。", "Outcome unknown. Estimated usage is reserved. Check provider billing."),
        "review_required" => T("請檢視待審核項目。", "Check pending suggestions."),
        "access_denied" => T("目前無權執行此工作。", "Insufficient access to run this job."),
        _ => T("無法確認結果，請重新讀取後再操作。", "Result unconfirmed. Reload before trying again.")
    };

    private async Task FollowRunAsync(CancellationToken ct)
    {
        _polling = true;
        try
        {
            while (Running && !_disposed)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                if (_busy) continue;
                await ExecuteAsync(Op.Read, background: true);
                if (_disposed) return;
                StateHasChanged();
                if (_error is not null) return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { _polling = false; }
    }

    public void Dispose()
    {
        _disposed = true;
        ClearKey();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
