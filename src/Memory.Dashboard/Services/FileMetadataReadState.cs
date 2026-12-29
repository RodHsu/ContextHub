using System.Net;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Components.Authorization;

namespace Memory.Dashboard.Services;

public sealed class FileMetadataReadState(IContextHubApiClient api, AuthenticationStateProvider? inventoryAuthentication = null) : IDisposable
{
    private static string T(string zh, string en) => DashboardLanguage.Text(zh, en);

    public const int PageSize = 25;
    public const int MaxCanonicalTagOffset = 10_000;
    private CancellationTokenSource? _pageRequest;
    private InventoryScope? _inventoryScope;
    private CancellationTokenSource? _dlpSummaryRequest;
    private InventoryScope? _dlpSummaryScope;
    private CancellationTokenSource? _selectionRequest;
    private SelectionIntent? _selectionIntent;
    private CancellationTokenSource? _contentRequest;
    private CancellationTokenSource? _auditRequest;
    private (DashboardExportAccount Account, int Offset)? _auditRetry;
    private CancellationTokenSource? _quarantineReviewRequest;
    private CancellationTokenSource? _tagRequest;
    private (DashboardExportAccount Account, int Offset)? _tagRetry;
    private CancellationTokenSource? _parentRequest;
    private (DashboardExportAccount Account, int Offset)? _parentRetry;
    private bool _disposed;

    private sealed record InventoryScope(
        DashboardProjectAccount Identity, AuthenticationStateProvider Authentication, bool CanReviewFileSecurity);
    private sealed record SelectionIntent(InventoryScope? Scope, Guid FileId, Guid? VersionId, int VersionsOffset);
    public string ProjectId { get; private set; } = string.Empty;
    public string? SearchName { get; private set; }
    public IReadOnlyList<ManagedFileInventoryResult> Files { get; private set; } = [];
    public ManagedFileDlpSummary? DlpSummary { get; private set; }
    public bool DlpSummaryLoading { get; private set; }
    public ManagedFileInventoryResult? Selected { get; private set; }
    public ManagedFileInventoryResult? Version { get; private set; }
    public ManagedFileMetadataPage? Versions { get; private set; }
    public EffectiveRightsResult? Rights { get; private set; }
    public StepUpAuthorizationResult? ReleaseRequirement { get; private set; }
    public int Offset { get; private set; }
    public int VersionsOffset { get; private set; }
    public int? VersionsRetryOffset { get; private set; }
    public bool HasMore { get; private set; }
    public bool Legacy { get; private set; }
    public bool Loading { get; private set; }
    public bool PermissionDenied { get; private set; }
    public bool SelectionLoading { get; private set; }
    public string? Error { get; private set; }
    public string? SelectionError { get; private set; }
    internal bool SelectionRetryable { get; private set; }
    internal long SelectionGeneration { get; private set; }
    public bool DetailUnavailable { get; private set; }
    public bool PinnedVersion { get; private set; }
    public Guid? RequestedVersionId { get; private set; }
    public DateTimeOffset? LastUpdatedAt { get; private set; }
    public ManagedFileContentMetadata? ContentMetadata { get; private set; }
    public ManagedFileAuditPage? Audit { get; private set; }
    public bool ContentLoading { get; private set; }
    public bool AuditLoading { get; private set; }
    public string? ContentError { get; private set; }
    public string? AuditError { get; private set; }
    public string? QuarantineReviewStatus { get; private set; }
    public bool QuarantineReviewLoading { get; private set; }
    internal bool CanReviewFileSecurity => _inventoryScope?.CanReviewFileSecurity == true;
    public bool CanReadQuarantineReview => CanReviewFileSecurity && !Legacy && !SelectionLoading && !DetailUnavailable && SelectionError is null &&
        Version is { State: FileAssetState.Active, Lifecycle: FileVersionLifecycle.Quarantined, Classification: FileClassification.Quarantined } &&
        !string.IsNullOrWhiteSpace(ProjectId) && !ProjectId.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal);
    public ManagedFileCanonicalTagPage? CanonicalTags { get; private set; }
    public bool CanonicalTagsLoading { get; private set; }
    public string? CanonicalTagsError { get; private set; }
    public bool CanReadCanonicalTags => !Legacy && !PinnedVersion && !SelectionLoading && !DetailUnavailable &&
        SelectionError is null && Version is { Lifecycle: FileVersionLifecycle.Ready, Classification: FileClassification.Normal, NeedsRescan: false };
    public ManagedFileParentPage? Parents { get; private set; }
    public bool ParentsLoading { get; private set; }
    public string? ParentsError { get; private set; }
    public bool CanReadParents => !Legacy && !PinnedVersion && !SelectionLoading && !DetailUnavailable &&
        SelectionError is null && Version is { State: FileAssetState.Active } &&
        !string.IsNullOrWhiteSpace(ProjectId) && !ProjectContext.Matches(ProjectId, ProjectContext.DefaultProjectId);

    public async Task ReadParentsAsync(AuthenticationStateProvider authentication, int? offset = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (!CanReadParents || Version is not { } version) return;

        var retry = _parentRetry;
        ClearParents();
        var request = _parentRequest = new();
        var token = request.Token;
        var project = ProjectId;
        var selection = _selectionRequest;
        ParentsLoading = true;
        DashboardExportAccount? account = null;
        var requestedOffset = offset ?? 0;
        bool IsCurrent() => CurrentDisclosure(request, _parentRequest, selection, project, version);
        try
        {
            account = await DashboardExportAccount.RequireAsync(authentication);
            if (!IsCurrent()) return;
            if (offset is null && retry is { } previous && previous.Account == account)
                requestedOffset = previous.Offset;
            var page = await api.GetManagedFileParentsAsync(project, version.FileId, PageSize, requestedOffset, account, token);
            if (!IsCurrent()) return;
            await account.EnsureCurrentAsync(authentication);
            if (!IsCurrent()) return;
            if (page is null || page.FileId != version.FileId || !ProjectContext.Matches(page.ProjectId, project) ||
                page.Limit != PageSize || page.Offset != requestedOffset || page.ParentFileIds is null ||
                page.ParentFileIds.Count > PageSize || (page.HasMore && page.ParentFileIds.Count != PageSize) ||
                page.ParentFileIds.Any(id => id == Guid.Empty || id == version.FileId) ||
                page.ParentFileIds.Distinct().Count() != page.ParentFileIds.Count)
                ParentsError = T("目前無法取得檔案沿革。", "File lineage is unavailable.");
            else
                Parents = page;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (IsCurrent() && (account is null || await IsDisclosureAccountCurrentAsync(authentication, account)) && IsCurrent())
            {
                if (account is not null && IsTransientDisclosureFailure(exception))
                {
                    _parentRetry = (account, requestedOffset);
                    ParentsError = T("檔案沿革暫時無法讀取。請再次讀取以重試同一頁。", "File lineage is temporarily unavailable. Read again to retry the same page.");
                }
                else
                {
                    ParentsError = T("檔案沿革讀取未完成，請重試。", "Could not read file lineage. Try again.");
                }
            }
        }
        finally
        {
            if (IsCurrent()) ParentsLoading = false;
        }
    }

    public async Task ReadCanonicalTagsAsync(AuthenticationStateProvider authentication, int? offset = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset is < 0 or > MaxCanonicalTagOffset) throw new ArgumentOutOfRangeException(nameof(offset));
        if (!CanReadCanonicalTags || Version is not { } version) return;

        var retry = _tagRetry;
        ClearCanonicalTags();
        var request = _tagRequest = new();
        var token = request.Token;
        var project = ProjectId;
        var selection = _selectionRequest;
        CanonicalTagsLoading = true;
        DashboardExportAccount? account = null;
        var requestedOffset = offset ?? 0;
        bool IsCurrent() => CurrentDisclosure(request, _tagRequest, selection, project, version);
        try
        {
            account = await DashboardExportAccount.RequireAsync(authentication);
            if (!IsCurrent()) return;
            if (offset is null && retry is { } previous && previous.Account == account)
                requestedOffset = previous.Offset;
            var page = await api.GetManagedFileCanonicalTagsAsync(project, version.FileId, PageSize, requestedOffset, account, token);
            if (!IsCurrent()) return;
            await account.EnsureCurrentAsync(authentication);
            if (!IsCurrent()) return;
            if (page is null || page.FileId != version.FileId || !ProjectContext.Matches(page.ProjectId, project) ||
                page.Offset != requestedOffset || page.Items is null || page.Items.Count > PageSize ||
                (page.HasMore && page.Items.Count != PageSize) ||
                page.Items.Any(tag => tag is null || tag.BindingId == Guid.Empty || tag.TagId == Guid.Empty ||
                    string.IsNullOrWhiteSpace(tag.Name) || tag.TagRevision <= 0) ||
                page.Items.Select(tag => tag.BindingId).Distinct().Count() != page.Items.Count)
                CanonicalTagsError = T("目前無法取得檔案標籤。", "File tags are unavailable.");
            else
                CanonicalTags = page;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (IsCurrent() && (account is null || await IsDisclosureAccountCurrentAsync(authentication, account)) && IsCurrent())
            {
                if (account is not null && IsTransientDisclosureFailure(exception))
                {
                    _tagRetry = (account, requestedOffset);
                    CanonicalTagsError = T("檔案標籤暫時無法讀取。請再次讀取以重試同一頁。", "File tags are temporarily unavailable. Read again to retry the same page.");
                }
                else
                {
                    CanonicalTagsError = T("標籤讀取未完成，請重試。", "Could not read the tags. Try again.");
                }
            }
        }
        finally
        {
            if (IsCurrent())
                CanonicalTagsLoading = false;
        }
    }

    public async Task ReadContentMetadataAsync(string purpose, AuthenticationStateProvider authentication)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ClearContentMetadata();
        if (Version is not { } version) return;
        if (string.IsNullOrWhiteSpace(purpose) || purpose.Trim().Length > 200)
        { ContentError = T("請輸入不含秘密的明確用途（最多 200 字）。", "Enter a specific purpose without secrets (up to 200 characters)."); return; }
        var project = ProjectId;
        var selection = _selectionRequest;
        var request = _contentRequest = new();
        var token = request.Token;
        ContentLoading = true;
        DashboardExportAccount? account = null;
        bool IsCurrent() => CurrentDisclosure(request, _contentRequest, selection, project, version);
        try
        {
            account = await DashboardExportAccount.RequireAsync(authentication);
            if (!IsCurrent()) return;
            var result = await api.ReadFileContentMetadataAsync(project, version.FileId, version.FileVersionId, purpose, account, token);
            if (!IsCurrent() || !await IsDisclosureAccountCurrentAsync(authentication, account) || !IsCurrent()) return;
            if (result is null || result.FileId != version.FileId || result.FileVersionId != version.FileVersionId)
                ContentError = T("大小與雜湊不可用：尚未通過目前版本的下載授權，或服務未提供此資料。", "Size and hash are unavailable. Recheck download access for this version. The service may omit these details.");
            else ContentMetadata = result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrent() && (account is null || await IsDisclosureAccountCurrentAsync(authentication, account)) && IsCurrent())
                ContentError = T("大小與雜湊讀取未完成，請確認用途與下載權限。", "Could not read size and hash. Check the purpose and download access.");
        }
        finally { if (IsCurrent()) ContentLoading = false; }
    }

    public void ClearContentMetadata()
    {
        Cancel(ref _contentRequest);
        ContentMetadata = null;
        ContentError = null;
        ContentLoading = false;
    }

    public async Task ReadAuditAsync(AuthenticationStateProvider authentication, int? offset = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        Cancel(ref _auditRequest);
        var retry = _auditRetry;
        _auditRetry = null;
        Audit = null; AuditError = null; AuditLoading = false;
        if (Version is not { } version) return;
        var project = ProjectId;
        var selection = _selectionRequest;
        var request = _auditRequest = new();
        var token = request.Token;
        AuditLoading = true;
        DashboardExportAccount? account = null;
        var requestedOffset = offset ?? 0;
        bool IsCurrent() => CurrentDisclosure(request, _auditRequest, selection, project, version);
        try
        {
            account = await DashboardExportAccount.RequireAsync(authentication);
            if (!IsCurrent()) return;
            if (offset is null && retry is { } previous && previous.Account == account)
                requestedOffset = previous.Offset;
            var result = await api.ReadFileAuditAsync(project, version.FileId, version.FileVersionId, PageSize, requestedOffset, account, token);
            if (!IsCurrent() || !await IsDisclosureAccountCurrentAsync(authentication, account) || !IsCurrent()) return;
            var auditIds = new HashSet<Guid>();
            if (result is null || result.FileId != version.FileId || result.FileVersionId != version.FileVersionId ||
                result.Offset != requestedOffset || result.Limit != PageSize || result.Items is null || result.Items.Count > PageSize ||
                !result.Items.All(entry => entry is not null && auditIds.Add(entry.AuditId)))
                AuditError = T("稽核資料不可用；不代表沒有稽核紀錄。", "Audit data is unavailable. Records may still exist.");
            else Audit = result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (IsCurrent() && (account is null || await IsDisclosureAccountCurrentAsync(authentication, account)) && IsCurrent())
            {
                if (account is not null && IsTransientDisclosureFailure(exception))
                {
                    _auditRetry = (account, requestedOffset);
                    AuditError = T("稽核暫時無法讀取。請再次讀取以重試同一頁。", "Audit data is temporarily unavailable. Read again to retry the same page.");
                }
                else
                {
                    AuditError = T("稽核讀取未完成；需要既有稽核讀取資格。", "Could not read audit data. This action requires audit read access.");
                }
            }
        }
        finally { if (IsCurrent()) AuditLoading = false; }
    }

    internal static bool IsTransientDisclosureFailure(Exception exception)
        => exception is OperationCanceledException ||
           exception is HttpRequestException http && (http.StatusCode is null or HttpStatusCode.RequestTimeout
               or HttpStatusCode.TooManyRequests || (int)http.StatusCode.Value is >= 500 and <= 599);

    internal static async Task<bool> IsDisclosureAccountCurrentAsync(AuthenticationStateProvider authentication, DashboardExportAccount account)
    {
        try { return await DashboardExportAccount.RequireAsync(authentication) == account; }
        catch (Exception) { return false; }
    }

    private bool CurrentDisclosure(CancellationTokenSource request, CancellationTokenSource? active,
        CancellationTokenSource? selection, string project, ManagedFileInventoryResult version)
        => Current(request, active) && ReferenceEquals(selection, _selectionRequest) && ProjectContext.Matches(project, ProjectId)
            && Version?.FileId == version.FileId && Version.FileVersionId == version.FileVersionId;

    public async Task ReadQuarantineReviewAsync(AuthenticationStateProvider authentication)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!CanReadQuarantineReview || Version is not { } version) return;

        ClearQuarantineReview();
        var request = _quarantineReviewRequest = new();
        var token = request.Token;
        var project = ProjectId;
        var selection = _selectionRequest;
        QuarantineReviewLoading = true;
        bool IsCurrent() => CurrentDisclosure(request, _quarantineReviewRequest, selection, project, version);
        try
        {
            var account = await DashboardExportAccount.RequireAsync(authentication);
            if (!IsCurrent()) return;
            var result = await api.GetManagedFileQuarantineReviewAsync(project, version.FileId, version.FileVersionId, account, token);
            if (!IsCurrent()) return;
            await account.EnsureCurrentAsync(authentication);
            if (!IsCurrent()) return;

            if (result is null || result.FileId != version.FileId || result.FileVersionId != version.FileVersionId ||
                !ProjectContext.Matches(result.ProjectId, project) || result.ClassificationRevision != version.ClassificationRevision ||
                (result.ApprovedRescanPending && !result.NeedsRescan))
                QuarantineReviewStatus = T("目前無法核對此版本的隔離覆核狀態，請刷新檔案後再試。", "Could not verify quarantine review for this version. Refresh the file and try again.");
            else if (result.ApprovedRescanPending)
                QuarantineReviewStatus = T("已確認有核准的重掃待辦。", "An approved rescan is pending.");
            else if (result.NeedsRescan)
                QuarantineReviewStatus = T("此版本待重掃，尚無已核准的重掃紀錄。", "This version is pending a rescan. No approved rescan is recorded yet.");
            else
                QuarantineReviewStatus = T("此版本目前沒有待重掃紀錄。", "This version has no pending rescan on record.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is UnauthorizedAccessException || IsAccessDenied(error))
        {
            if (IsCurrent()) QuarantineReviewStatus = T("沒有讀取此版本隔離覆核狀態的權限。", "You do not have permission to read quarantine review for this version.");
        }
        catch (Exception)
        {
            if (IsCurrent()) QuarantineReviewStatus = T("隔離覆核狀態讀取未完成，請重試。", "Could not read quarantine review status. Try again.");
        }
        finally { if (IsCurrent()) QuarantineReviewLoading = false; }
    }

    public Task LoadAsync(string projectId, int offset = 0, bool refreshDlpSummary = false, CancellationToken cancellationToken = default)
        => LoadPageAsync(projectId, offset, refreshDlpSummary, cancellationToken);

    public Task SearchAsync(string projectId, string name, AuthenticationStateProvider authentication, int offset = 0,
        bool refreshDlpSummary = false, CancellationToken cancellationToken = default)
        => LoadPageAsync(projectId, offset, refreshDlpSummary, cancellationToken, name, authentication);

    private async Task LoadPageAsync(string projectId, int offset, bool refreshDlpSummary, CancellationToken cancellationToken,
        string? name = null, AuthenticationStateProvider? authentication = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        Cancel(ref _pageRequest);
        Cancel(ref _selectionRequest);
        var request = _pageRequest = CreateRequest(cancellationToken);
        var token = request.Token;
        var project = projectId.Trim();
        if (refreshDlpSummary || !ProjectContext.Matches(ProjectId, project)) ClearDlpSummary();
        var samePage = ProjectContext.Matches(ProjectId, project) && string.Equals(SearchName, name, StringComparison.Ordinal) && Offset == offset;
        var canRetainInventory = samePage && name is null;
        var cachedFiles = canRetainInventory ? Files : [];
        var cachedAt = canRetainInventory ? LastUpdatedAt : null;
        var cachedScope = _inventoryScope;
        var cachedHasMore = HasMore;
        var cachedLegacy = Legacy;
        var previousSelection = samePage ? _selectionIntent : null;
        ProjectId = project;
        SearchName = name;
        ClearInventory();
        _selectionIntent = previousSelection;
        Offset = offset;
        PermissionDenied = Loading = false;
        Error = null;
        if (string.IsNullOrWhiteSpace(ProjectId)) return;
        Loading = true;
        InventoryScope? inventoryScope = null;
        try
        {
            var provider = name is not null ? authentication : inventoryAuthentication;
            if (provider is not null)
            {
                var user = (await provider.GetAuthenticationStateAsync()).User;
                var identity = name is not null
                    ? new DashboardProjectAccount(DashboardExportAccount.Require(user), null)
                    : DashboardProjectAccount.Read(user);
                inventoryScope = new(identity, provider, DashboardRouteAuthorization.IsAdmin(user));
            }
            if (!Current(request, _pageRequest)) return;
            if (_selectionIntent?.Scope != inventoryScope) _selectionIntent = null;
            if (_dlpSummaryScope != inventoryScope) ClearDlpSummary();

            var account = inventoryScope?.Identity.Account;
            ManagedFileMetadataPage? page;
            if (name is null)
            {
                page = account is not null
                    ? await api.GetManagedFilePageAsync(project, PageSize, offset, account, token)
                    : await api.GetManagedFilePageAsync(project, PageSize, offset, token);
            }
            else
            {
                page = await api.SearchFileMetadataPageAsync(project, name, PageSize, offset, account!, token);
                if (!await InventoryRequestIsCurrentAsync()) return;
                if (page is null)
                {
                    Error = T("目前服務未提供專案檔名搜尋。可清除搜尋，返回檔案清單。", "This service does not support project file name search. Clear the search to return to the file list.");
                    return;
                }
            }
            var files = page?.Items;
            if (page is null)
            {
                if (!await InventoryRequestIsCurrentAsync()) return;
                files = account is not null
                    ? await api.GetManagedFilesAsync(project, PageSize, account, token)
                    : await api.GetManagedFilesAsync(project, PageSize, token);
            }
            if (!await InventoryRequestIsCurrentAsync()) return;
            if ((page is not null && (page.Offset != offset || page.Limit != PageSize)) ||
                files is null || files.Count > PageSize || files.Any(item => item is null || !ProjectContext.Matches(item.ProjectId, project)))
                throw new InvalidOperationException("Unexpected managed file inventory page.");

            Legacy = page is null;
            Offset = Legacy ? 0 : page!.Offset;
            HasMore = page?.HasMore ?? false;
            Files = files;
            _inventoryScope = inventoryScope;
            LastUpdatedAt = DateTimeOffset.UtcNow;
            var dlpRead = refreshDlpSummary ? ReadDlpSummaryAsync(project, inventoryScope, cancellationToken) : Task.CompletedTask;
            var selection = _selectionIntent;
            var selected = Files.FirstOrDefault(file => file.FileId == selection?.FileId);
            if (selected is not null && selection is not null)
                await SelectAsync(selected, selection.VersionId, selection.VersionsOffset, cancellationToken);
            else if (selection?.VersionId is null)
            {
                _selectionIntent = null;
                if (Files.FirstOrDefault() is { } first)
                    await SelectAsync(first, cancellationToken: cancellationToken);
            }
            await dlpRead;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (IsAccessDenied(exception) || ((name is not null || inventoryAuthentication is not null) && exception is UnauthorizedAccessException))
        {
            if (await InventoryRequestIsCurrentAsync()) DenyInventory();
        }
        catch (Exception exception)
        {
            if (!await InventoryRequestIsCurrentAsync()) return;
            var httpFailure = ContextHubApiClient.GetInventoryHttpFailure(exception);
            if (cachedAt.HasValue && cachedScope == inventoryScope &&
                httpFailure?.StatusCode is { } status && (int)status is >= 500 and <= 599)
            {
                Files = cachedFiles;
                _inventoryScope = cachedScope;
                Selected = Files.FirstOrDefault(file => file.FileId == _selectionIntent?.FileId);
                LastUpdatedAt = cachedAt;
                Legacy = cachedLegacy;
                HasMore = cachedHasMore;
            }
            var subject = name is null ? T("受管檔案", "managed files") : T("專案檔名搜尋", "project file name search");
            Error = httpFailure is not null
                ? DashboardUiErrorFormatter.BuildLoadError(subject, httpFailure, Files.Count > 0)
                : T($"{subject}讀取未完成，請確認權限或稍後重試。", $"Could not load {subject}. Check your access or try again later.");
        }
        finally { if (ReferenceEquals(request, _pageRequest)) Loading = false; }

        async Task<bool> InventoryRequestIsCurrentAsync()
        {
            if (!Current(request, _pageRequest)) return false;
            return await IsInventoryScopeCurrentAsync(inventoryScope) && Current(request, _pageRequest);
        }
    }

    private async Task ReadDlpSummaryAsync(string project, InventoryScope? scope, CancellationToken cancellationToken)
    {
        var request = _dlpSummaryRequest = CreateRequest(cancellationToken);
        var token = request.Token;
        _dlpSummaryScope = scope;
        DlpSummaryLoading = true;
        try
        {
            var result = scope?.Identity.Account is { } account
                ? await api.GetManagedFileDlpSummaryAsync(project, account, token)
                : await api.GetManagedFileDlpSummaryAsync(project, token);
            if (CurrentDlpSummary(request, project) && await IsInventoryScopeCurrentAsync(scope) &&
                CurrentDlpSummary(request, project))
                DlpSummary = result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (CurrentDlpSummary(request, project)) DlpSummary = null;
        }
        finally
        {
            if (ReferenceEquals(request, _dlpSummaryRequest) && ProjectContext.Matches(ProjectId, project)) DlpSummaryLoading = false;
        }
    }

    private bool CurrentDlpSummary(CancellationTokenSource request, string project)
        => Current(request, _dlpSummaryRequest) && !request.IsCancellationRequested && ProjectContext.Matches(ProjectId, project);

    public async Task SelectAsync(ManagedFileInventoryResult file, Guid? versionId = null, int versionsOffset = 0,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (versionsOffset < 0) throw new ArgumentOutOfRangeException(nameof(versionsOffset));
        if (PermissionDenied || Error is not null || !Files.Any(x => x.FileId == file.FileId)) return;
        Cancel(ref _selectionRequest);
        var request = _selectionRequest = CreateRequest(cancellationToken);
        var token = request.Token;
        var project = ProjectId;
        var scope = _inventoryScope;
        var account = scope?.Identity.Account;
        ClearSelection();
        _selectionIntent = new(scope, file.FileId, versionId, versionsOffset);
        SelectionLoading = true;
        VersionsOffset = versionsOffset;
        PinnedVersion = versionId.HasValue;
        RequestedVersionId = versionId;
        try
        {
            if (!await SelectionIsCurrentAsync()) return;
            Selected = file;
            var latest = account is null
                ? await api.GetManagedFileMetadataAsync(project, file.FileId, token)
                : await api.GetManagedFileMetadataAsync(project, file.FileId, account, token);
            if (!await SelectionIsCurrentAsync()) return;
            var selected = latest ?? file;
            if ((latest is null && !Legacy) || !MatchesFile(selected, project, file.FileId))
            {
                DetailUnavailable = true;
                return;
            }
            ManagedFileInventoryResult? version = selected;
            if (versionId is { } pin)
            {
                version = account is null
                    ? await api.GetManagedFileVersionAsync(project, file.FileId, pin, token)
                    : await api.GetManagedFileVersionAsync(project, file.FileId, pin, account, token);
                if (!await SelectionIsCurrentAsync()) return;
            }
            if (versionId.HasValue && version is not null &&
                (!MatchesFile(version, project, file.FileId) || version.FileVersionId != versionId.Value))
            {
                DetailUnavailable = true;
                return;
            }
            ManagedFileMetadataPage? versions = null;
            var versionsReadFailed = false;
            try
            {
                versions = account is null
                    ? await api.GetManagedFileVersionsAsync(project, file.FileId, PageSize, versionsOffset, token)
                    : await api.GetManagedFileVersionsAsync(project, file.FileId, PageSize, versionsOffset, account, token);
            }
            catch (Exception exception) when (!token.IsCancellationRequested && IsTransientDisclosureFailure(exception))
            {
                versionsReadFailed = true;
            }
            if (!await SelectionIsCurrentAsync()) return;
            string[] requestedRights = scope?.CanReviewFileSecurity == true
                ? ["metadata", "read", "download", "searchindex", "securityrelease", "delete"]
                : ["metadata", "read", "download", "searchindex", "delete"];
            var resourceId = file.FileId.ToString("D");
            var rights = account is null
                ? await api.GetEffectiveRightsAsync(project, requestedRights, "File", resourceId, token)
                : await api.GetEffectiveRightsAsync(project, requestedRights, "File", resourceId, account, token);
            if (!await SelectionIsCurrentAsync()) return;
            StepUpAuthorizationResult? requirement = null;
            if (version is not null && scope?.CanReviewFileSecurity == true)
            {
                var versionResourceId = version.FileVersionId.ToString("D");
                requirement = account is null
                    ? await api.GetStepUpRequirementAsync(StepUpOperationClass.RestrictedRelease, "file:quarantine-release", "FileVersion", versionResourceId, token)
                    : await api.GetStepUpRequirementAsync(StepUpOperationClass.RestrictedRelease, "file:quarantine-release", "FileVersion", versionResourceId, account, token);
                if (!await SelectionIsCurrentAsync()) return;
            }
            Selected = selected;
            Version = version;
            Versions = MatchesVersionPage(versions, project, file.FileId, versionsOffset) ? versions : null;
            VersionsOffset = Versions?.Offset ?? 0;
            VersionsRetryOffset = versionsReadFailed ? versionsOffset : null;
            Rights = rights is not null && ProjectContext.Matches(rights.ProjectId, project) &&
                (account is null || (Guid.TryParse(rights.PrincipalId, out var principal) && principal == account.UserId))
                ? rights : null;
            ReleaseRequirement = requirement;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (IsAccessDenied(exception) || exception is UnauthorizedAccessException)
        {
            if (await SelectionIsCurrentAsync()) DenyInventory();
        }
        catch (Exception exception)
        {
            if (!await SelectionIsCurrentAsync()) return;
            var failure = ContextHubApiClient.GetInventoryHttpFailure(exception) ?? exception;
            SelectionRetryable = IsTransientDisclosureFailure(failure);
            SelectionError = SelectionRetryable
                ? DashboardUiErrorFormatter.BuildLoadError(T("檔案詳情", "File details"), failure, hasCachedData: false, includeExceptionMessage: false)
                : T("無法載入檔案詳情或權限；請重新選取以重試。", "Could not load file details or rights. Select the file again to retry.");
        }
        finally { if (ReferenceEquals(request, _selectionRequest)) SelectionLoading = false; }

        async Task<bool> SelectionIsCurrentAsync()
        {
            if (!Current(request, _selectionRequest) || token.IsCancellationRequested) return false;
            var sameAccount = await IsInventoryScopeCurrentAsync(scope);
            if (!Current(request, _selectionRequest) || token.IsCancellationRequested) return false;
            if (!sameAccount) ResetAccount();
            return sameAccount;
        }
    }

    private static async Task<bool> IsInventoryScopeCurrentAsync(InventoryScope? scope)
    {
        if (scope is null) return true;
        try
        {
            var user = (await scope.Authentication.GetAuthenticationStateAsync()).User;
            return DashboardProjectAccount.Read(user) == scope.Identity &&
                DashboardRouteAuthorization.IsAdmin(user) == scope.CanReviewFileSecurity;
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool MatchesFile(ManagedFileInventoryResult result, string projectId, Guid fileId)
        => result.FileId == fileId && ProjectContext.Matches(result.ProjectId, projectId);

    private static bool MatchesVersionPage(ManagedFileMetadataPage? page, string projectId, Guid fileId, int offset)
        => page is { Limit: PageSize, Items: not null } && page.Offset == offset && page.Items.Count <= PageSize &&
            page.Items.All(version => version is not null && MatchesFile(version, projectId, fileId) &&
                version.FileVersionId != Guid.Empty && version.VersionNumber > 0) &&
            page.Items.Select(version => version.FileVersionId).Distinct().Count() == page.Items.Count;

    private bool Current(CancellationTokenSource request, CancellationTokenSource? active)
        => !_disposed && ReferenceEquals(request, active);

    private static bool IsAccessDenied(Exception exception)
        => ContextHubApiClient.GetInventoryHttpFailure(exception)?.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private static CancellationTokenSource CreateRequest(CancellationToken cancellationToken)
        => cancellationToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : new();

    internal void InvalidateDeletedFile(Guid fileId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Files = Files.Where(file => file.FileId != fileId).ToArray();
        if (Selected?.FileId != fileId) return;

        Cancel(ref _selectionRequest);
        ClearSelection();
    }

    private void DenyInventory()
    {
        Cancel(ref _selectionRequest);
        ClearDlpSummary();
        ClearInventory();
        PermissionDenied = true;
        Error = null;
    }

    internal void ResetAccount()
    {
        Cancel(ref _pageRequest);
        Cancel(ref _selectionRequest);
        ClearDlpSummary();
        ClearInventory();
        SearchName = null;
        Offset = 0;
        PermissionDenied = Loading = false;
        Error = null;
    }

    private void ClearDlpSummary()
    {
        Cancel(ref _dlpSummaryRequest);
        _dlpSummaryScope = null;
        DlpSummary = null;
        DlpSummaryLoading = false;
    }

    private void ClearInventory()
    {
        Files = [];
        _inventoryScope = null;
        HasMore = Legacy = false;
        LastUpdatedAt = null;
        ClearSelection();
    }

    private void ClearSelection()
    {
        SelectionGeneration++;
        _selectionIntent = null;
        ClearParents();
        ClearCanonicalTags();
        ClearQuarantineReview();
        ClearContentMetadata();
        Cancel(ref _auditRequest);
        _auditRetry = null;
        Audit = null;
        AuditError = null;
        AuditLoading = false;
        Selected = Version = null;
        Versions = null;
        Rights = null;
        ReleaseRequirement = null;
        SelectionError = null;
        SelectionRetryable = false;
        SelectionLoading = DetailUnavailable = PinnedVersion = false;
        VersionsOffset = 0;
        VersionsRetryOffset = null;
        RequestedVersionId = null;
    }

    private void ClearParents()
    {
        Cancel(ref _parentRequest);
        _parentRetry = null;
        Parents = null;
        ParentsError = null;
        ParentsLoading = false;
    }

    internal void ClearCanonicalTags()
    {
        Cancel(ref _tagRequest);
        _tagRetry = null;
        CanonicalTags = null;
        CanonicalTagsError = null;
        CanonicalTagsLoading = false;
    }

    internal void ClearQuarantineReview()
    {
        Cancel(ref _quarantineReviewRequest);
        QuarantineReviewStatus = null;
        QuarantineReviewLoading = false;
    }

    private static void Cancel(ref CancellationTokenSource? request)
    {
        request?.Cancel();
        request?.Dispose();
        request = null;
    }

    public void Dispose()
    {
        _disposed = true;
        Cancel(ref _pageRequest);
        Cancel(ref _selectionRequest);
        ClearDlpSummary();
        ClearInventory();
        Loading = false;
    }
}
