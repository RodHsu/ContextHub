using System.Net;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Components.Authorization;

namespace Memory.Dashboard.Services;

internal sealed class SecretMetadataReadState(IContextHubApiClient api, AuthenticationStateProvider authentication) : IDisposable
{
    private CancellationTokenSource? _inventoryRequest;
    private CancellationTokenSource? _selectionRequest;
    private bool _disposed;

    internal DashboardProjectAccount? Account { get; private set; }
    public string ProjectId { get; private set; } = string.Empty;
    public IReadOnlyList<SecretSummary> Secrets { get; private set; } = [];
    public SecretSummary? Selected { get; private set; }
    public EffectiveRightsResult? Rights { get; private set; }
    public StepUpAuthorizationResult? RevealRequirement { get; private set; }
    public StepUpAuthorizationResult? RevokeRequirement { get; private set; }
    public bool Loading { get; private set; }
    public bool PermissionDenied { get; private set; }
    public bool SelectionLoading { get; private set; }
    public string? Error { get; private set; }
    public string? SelectionError { get; private set; }
    public DateTimeOffset? LastUpdatedAt { get; private set; }

    public async Task LoadAsync(string projectId, DashboardProjectAccount? expectedAccount = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = projectId.Trim();
        var sameProject = ProjectContext.Matches(project, ProjectId);
        var previousAccount = Account;
        var preferredId = sameProject ? Selected?.Id : null;
        var previousRows = sameProject ? Secrets : [];
        var previousUpdatedAt = sameProject ? LastUpdatedAt : null;
        Cancel(ref _inventoryRequest);
        Cancel(ref _selectionRequest);
        ProjectId = project;
        Secrets = [];
        ClearSelection();
        PermissionDenied = false;
        Error = null;
        LastUpdatedAt = null;
        Loading = false;
        if (string.IsNullOrWhiteSpace(ProjectId)) return;
        var request = _inventoryRequest = new();
        var token = request.Token;
        Loading = true;
        DashboardProjectAccount? account = null;
        try
        {
            account = await DashboardProjectAccount.TryReadAsync(authentication, token);
            if (!Current(request, _inventoryRequest)) return;
            if (account is null || (expectedAccount is not null && expectedAccount != account))
            {
                ResetAccount(permissionDenied: true);
                return;
            }

            Account = account;
            if (account != previousAccount)
            {
                preferredId = null;
                previousRows = [];
                previousUpdatedAt = null;
            }

            var rows = account.Account is { } owner
                ? await api.GetSecretsAsync(project, owner, token)
                : await api.GetSecretsAsync(project, token);
            if (!await ConfirmAccountAsync(account, () => Current(request, _inventoryRequest), token)) return;
            if (rows.Any(row => !ProjectContext.Matches(row.ProjectId, project)))
                throw new InvalidOperationException("Secret metadata scope does not match its request.");
            Secrets = rows;
            LastUpdatedAt = DateTimeOffset.UtcNow;
            var selected = Secrets.FirstOrDefault(row => row.Id == preferredId) ?? Secrets.FirstOrDefault();
            if (selected is not null) await SelectAsync(selected.Id);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (ContextHubApiClient.GetInventoryHttpFailure(exception)?.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            if (account is not null && await ConfirmAccountAsync(account, () => Current(request, _inventoryRequest), token))
                PermissionDenied = true;
        }
        catch (Exception exception)
        {
            if (account is null || !await ConfirmAccountAsync(account, () => Current(request, _inventoryRequest), token)) return;
            var httpFailure = ContextHubApiClient.GetInventoryHttpFailure(exception);
            if (previousUpdatedAt.HasValue && httpFailure?.StatusCode is { } status && (int)status is >= 500 and <= 599)
            {
                Secrets = previousRows;
                Selected = Secrets.FirstOrDefault(secret => secret.Id == preferredId);
                LastUpdatedAt = previousUpdatedAt;
            }
            Error = httpFailure is not null
                ? DashboardUiErrorFormatter.BuildLoadError(DashboardLanguage.Text("憑證中繼資料", "Credential metadata"), httpFailure,
                    Secrets.Count > 0, includeExceptionMessage: false)
                : DashboardLanguage.Text("無法載入憑證中繼資料，請確認存取權限或稍後重試。", "Could not load credential metadata. Check your permissions or try again.");
        }
        finally { if (Current(request, _inventoryRequest)) Loading = false; }
    }

    public async Task SelectAsync(Guid secretId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (PermissionDenied || Error is not null || Account is not { } account) return;
        var selected = Secrets.FirstOrDefault(row => row.Id == secretId && ProjectContext.Matches(row.ProjectId, ProjectId));
        if (selected is null) return;
        Cancel(ref _selectionRequest);
        ClearSelection();
        var project = ProjectId;
        var resource = selected.Id.ToString("D");
        Selected = selected;
        var request = _selectionRequest = new();
        var token = request.Token;
        SelectionLoading = true;
        try
        {
            if (!await ConfirmSelectionAccountAsync()) return;
            string[] requestedRights = ["secret.metadata", "secret.use", "secret.manage", "secret.rotate", "secret.revoke", "secret.reveal", "secret.export"];
            var rights = account.Account is { } owner
                ? await api.GetEffectiveRightsAsync(project, requestedRights, "Secret", resource, owner, token)
                : await api.GetEffectiveRightsAsync(project, requestedRights, "Secret", resource, token);
            if (!await ConfirmSelectionAccountAsync()) return;
            if (!ProjectContext.Matches(rights.ProjectId, project) ||
                (account.Account is { } authenticatedAccount &&
                    (!Guid.TryParse(rights.PrincipalId, out var principal) || principal != authenticatedAccount.UserId)) ||
                rights.Decisions?.Count != requestedRights.Length ||
                !rights.Decisions.Select(decision => decision.Right).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(requestedRights))
                throw new InvalidOperationException("Secret rights scope does not match its request.");
            var reveal = await ReadRequirementAsync(StepUpOperationClass.SecretReveal, "secret:reveal");
            if (!await ConfirmSelectionAccountAsync()) return;
            var revoke = await ReadRequirementAsync(StepUpOperationClass.CredentialRevoke, "secret:revoke");
            if (!await ConfirmSelectionAccountAsync()) return;
            // Publish only one complete result bound to this project and logical secret.
            Rights = rights;
            RevealRequirement = reveal;
            RevokeRequirement = revoke;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!await ConfirmSelectionAccountAsync()) return;
            SelectionError = ContextHubApiClient.GetInventoryHttpFailure(exception) is { } httpFailure
                ? DashboardUiErrorFormatter.BuildLoadError(DashboardLanguage.Text("憑證權限", "Credential permissions"), httpFailure,
                    hasCachedData: false, includeExceptionMessage: false)
                : DashboardLanguage.Text("無法載入所選憑證的權限與驗證要求，請稍後重試。", "Could not load the selected credential's rights and assurance requirements. Try again later.");
        }
        finally { if (CurrentSelection(request, project, secretId)) SelectionLoading = false; }

        Task<bool> ConfirmSelectionAccountAsync()
            => ConfirmAccountAsync(account, () => CurrentSelection(request, project, secretId), token);

        Task<StepUpAuthorizationResult> ReadRequirementAsync(StepUpOperationClass operation, string purpose)
            => account.Account is { } owner
                ? api.GetStepUpRequirementAsync(operation, purpose, "Secret", resource, owner, token)
                : api.GetStepUpRequirementAsync(operation, purpose, "Secret", resource, token);
    }

    private async Task<bool> ConfirmAccountAsync(DashboardProjectAccount account, Func<bool> current, CancellationToken token)
    {
        if (!current()) return false;
        var activeAccount = await DashboardProjectAccount.TryReadAsync(authentication, token);
        if (!current()) return false;
        if (activeAccount == account && Account == account) return true;

        ResetAccount(permissionDenied: true);
        return false;
    }

    private bool Current(CancellationTokenSource request, CancellationTokenSource? active)
        => !_disposed && ReferenceEquals(request, active);
    private bool CurrentSelection(CancellationTokenSource request, string project, Guid secret)
        => Current(request, _selectionRequest) && ProjectContext.Matches(project, ProjectId) && Selected?.Id == secret;
    private void ClearSelection()
    {
        Selected = null;
        Rights = null;
        RevealRequirement = RevokeRequirement = null;
        SelectionError = null;
        SelectionLoading = false;
    }
    private static void Cancel(ref CancellationTokenSource? request)
    {
        request?.Cancel();
        request?.Dispose();
        request = null;
    }
    internal void ResetAccount(bool permissionDenied = false)
    {
        Account = null;
        ProjectId = string.Empty;
        Cancel(ref _inventoryRequest);
        Cancel(ref _selectionRequest);
        Secrets = [];
        ClearSelection();
        Loading = false;
        PermissionDenied = permissionDenied;
        Error = null;
        LastUpdatedAt = null;
    }

    public void Dispose()
    {
        _disposed = true;
        ResetAccount();
    }
}
