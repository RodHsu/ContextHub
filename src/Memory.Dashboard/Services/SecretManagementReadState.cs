using Memory.Application;
using Microsoft.AspNetCore.Components.Authorization;

namespace Memory.Dashboard.Services;

public enum SecretManagementTab { Expiry, Leases, History }

public sealed class SecretManagementReadState(IContextHubApiClient api, AuthenticationStateProvider authentication) : IDisposable
{
    private CancellationTokenSource? _request;
    private bool _disposed;
    private Func<Task<bool>>? _isCurrentSelection;
    public string ProjectId { get; private set; } = string.Empty;
    public Guid SecretId { get; private set; }
    public long Revision { get; private set; }
    public SecretManagementTab Tab { get; private set; }
    public SecretManagementExpiry? Expiry { get; private set; }
    public SecretManagementLeasePage? Leases { get; private set; }
    public SecretManagementHistoryPage? History { get; private set; }
    public bool Loading { get; private set; }
    public bool Requested { get; private set; }
    public string? Error { get; private set; }
    public int Offset { get; private set; }
    public bool HasMore => Leases?.HasMore ?? History?.HasMore ?? false;
    public const int PageSize = 25;

    public void Bind(string projectId, Guid secretId, long revision, Func<Task<bool>>? isCurrentSelection = null)
    {
        if (_disposed) return;
        _isCurrentSelection = isCurrentSelection;
        if (ProjectContext.Matches(ProjectId, projectId) && SecretId == secretId && Revision == revision) return;
        Cancel(); Clear();
        ProjectId = projectId.Trim(); SecretId = secretId; Revision = revision;
        Requested = false; Offset = 0;
    }

    public async Task LoadAsync(SecretManagementTab tab, int offset = 0)
    {
        if (_disposed || string.IsNullOrWhiteSpace(ProjectId) || SecretId == Guid.Empty) return;
        Cancel(); Clear();
        var project = ProjectId; var secret = SecretId;
        var revision = Revision;
        var isCurrentSelection = _isCurrentSelection;
        var request = _request = new(); var token = request.Token;
        Tab = tab; Offset = Math.Max(0, offset); Requested = Loading = true;
        DashboardProjectAccount? account = null;
        try
        {
            account = await DashboardProjectAccount.TryReadAsync(authentication, token);
            if (!Current(request)) return;
            if (account is null || !await HasCurrentSelectionAsync()) throw new UnauthorizedAccessException();
            var owner = account.Account;

            switch (tab)
            {
                case SecretManagementTab.Expiry:
                    var expiry = owner is null
                        ? await api.GetSecretManagementExpiryAsync(project, secret, token)
                        : await api.GetSecretManagementExpiryAsync(project, secret, owner, token);
                    if (!await ConfirmAccountAsync(account)) return;
                    if (expiry is null || expiry.SecretId != secret) throw new InvalidOperationException();
                    if (expiry.Revision != revision)
                    {
                        Error = DashboardLanguage.Text("版本期限的修訂與目前選取項目不符。請重新載入機密清冊後再查詢。", "The version expiry revision differs from the current selection. Reload the Secret inventory and try again.");
                        return;
                    }
                    Expiry = expiry; break;
                case SecretManagementTab.Leases:
                    var leases = owner is null
                        ? await api.GetSecretManagementLeasesAsync(project, secret, PageSize, Offset, token)
                        : await api.GetSecretManagementLeasesAsync(project, secret, PageSize, Offset, owner, token);
                    if (!await ConfirmAccountAsync(account)) return;
                    if (leases is null || leases.SecretId != secret || leases.Offset != Offset || leases.Limit != PageSize) throw new InvalidOperationException();
                    Leases = leases; break;
                case SecretManagementTab.History:
                    var history = owner is null
                        ? await api.GetSecretManagementHistoryAsync(project, secret, PageSize, Offset, token)
                        : await api.GetSecretManagementHistoryAsync(project, secret, PageSize, Offset, owner, token);
                    if (!await ConfirmAccountAsync(account)) return;
                    if (history is null || history.SecretId != secret || history.Offset != Offset || history.Limit != PageSize) throw new InvalidOperationException();
                    History = history; break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (account is null ? Current(request) : await ConfirmAccountAsync(account))
                Error = DashboardLanguage.Text("管理資訊無法取得。請確認既有管理讀取權限，或稍後重試。", "Could not load management information. Check your management read permissions or try again.");
        }
        finally { if (Current(request)) Loading = false; }

        async Task<bool> HasCurrentSelectionAsync()
            => Current(request) && (isCurrentSelection is null || await isCurrentSelection()) && Current(request);

        async Task<bool> ConfirmAccountAsync(DashboardProjectAccount expected)
        {
            if (!await HasCurrentSelectionAsync()) return false;
            var current = await DashboardProjectAccount.TryReadAsync(authentication, token);
            return Current(request) && current == expected;
        }
    }

    private bool Current(CancellationTokenSource request) => !_disposed && ReferenceEquals(request, _request);
    private void Clear() { Expiry = null; Leases = null; History = null; Error = null; Loading = false; }
    private void Cancel() { _request?.Cancel(); _request?.Dispose(); _request = null; }
    public void Dispose() { _disposed = true; Cancel(); Clear(); Requested = false; ProjectId = string.Empty; SecretId = Guid.Empty; }
}
