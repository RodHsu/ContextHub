using Memory.Application;
using Memory.Domain;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private const int InventoryLoadCount = 500;
    private int _lastMemoryReadFailures;
    private const string InventoryLoadProject = "ContextHub";
    private const string InventoryLongValue = "跨部門資料匯入與版本一致性 " +
        "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW" +
        "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW";

    private IReadOnlyList<MemoryDocument> BuildMemoryLoad()
    {
        var namedDates = IsFixtureEnabled("graphNamedDates");
        return Enumerable.Range(1, InventoryLoadCount).Select(index =>
        {
            var memory = CreateMemory(index, $"load-memory-{index:000}", $"LOAD-MEMORY-{index:000} {InventoryLongValue}",
                $"合成摘要 / Synthetic summary {index:000} {InventoryLongValue}", false);
            return memory with
            {
                ProjectId = InventoryLoadProject,
                Content = $"LOAD-MEMORY-BODY-{index:000}\n" + string.Join('\n', Enumerable.Repeat(InventoryLongValue, 16)),
                UpdatedAt = namedDates ? DomainLoadDate.AddMinutes(1 - index) : memory.UpdatedAt
            };
        }).ToArray();
    }

    private static IReadOnlyList<JobListItemResult> BuildJobLoad(DateTimeOffset? baseTime = null)
        => Enumerable.Range(1, InventoryLoadCount).Select(index => new JobListItemResult(
            InventoryLoadId("78710000", index),
            index % 2 == 0 ? MemoryJobType.RefreshSummary : MemoryJobType.Reindex,
            index % 2 == 0 ? MemoryJobStatus.Completed : MemoryJobStatus.Pending,
            $$"""{"marker":"LOAD-JOB-{{index:000}}","notes":"{{InventoryLongValue}}"}""",
            string.Empty, (baseTime ?? DateTimeOffset.UnixEpoch).AddMinutes(InventoryLoadCount - index),
            null, null, InventoryLoadProject)).ToArray();

    private int _jobsReadbackListFailures;
    private int _jobsFilterReads;
    private int _jobsPageRecoveryReads;
    private int _jobsPageRecoveryFirstSuccessRead;
    private int _jobsReadbackAttempts;
    private JobResult? _jobsReadback;
    private static Guid JobsReadbackId => InventoryLoadId("78711000", 1);

    private Task<EnqueueReindexResult> EnqueueJobsReadbackFixtureAsync(EnqueueReindexRequest request)
    {
        if (request.MemoryItemId != InventoryLoadId("78710000", InventoryLoadCount))
            return Task.FromException<EnqueueReindexResult>(new InvalidOperationException("The fixture only queues its selected memory."));

        var created = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        _jobsReadback = new JobResult(JobsReadbackId, MemoryJobType.Reindex, MemoryJobStatus.Pending,
            """{"marker":"LOAD-JOB-CONFIRMED"}""", string.Empty, created, null, null, request.ProjectId);
        Interlocked.Exchange(ref _jobsReadbackListFailures, 1);
        return Task.FromResult(new EnqueueReindexResult(JobsReadbackId, MemoryJobStatus.Pending));
    }

    private Task<JobResult> ReadJobsReadbackFixtureAsync(Guid id)
    {
        if (_jobsReadback is not { } job || job.Id != id)
            return Task.FromException<JobResult>(new HttpRequestException(null, null, System.Net.HttpStatusCode.NotFound));
        if (Interlocked.Increment(ref _jobsReadbackAttempts) == 1)
            return Task.FromException<JobResult>(JobsReadbackUnavailable());

        var completed = job with { Status = MemoryJobStatus.Completed, StartedAt = job.CreatedAt.AddSeconds(1), CompletedAt = job.CreatedAt.AddSeconds(2) };
        _jobsReadback = completed;
        return Task.FromResult(completed);
    }

    private static HttpRequestException JobsReadbackUnavailable() => new(null, null, System.Net.HttpStatusCode.ServiceUnavailable);

    private int _fileSizeLabelFixtureReads;

    public Task<ManagedFileContentMetadata?> ReadFileContentMetadataAsync(string projectId, Guid fileId, Guid versionId,
        string purpose, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(account);
        if (!IsFixtureEnabled("fileSizeLabel") || FileNameSearchFixtureMode() != "load" ||
            !ProjectContext.Matches(projectId, DownloadFixtureProject) ||
            fileId != FileInventoryLoad[^1].FileId || versionId != FileInventoryLoad[^1].FileVersionId ||
            purpose != "SYNTHETIC-SIZE-CHECK")
            return Task.FromResult<ManagedFileContentMetadata?>(null);

        return Interlocked.Increment(ref _fileSizeLabelFixtureReads) == 1
            ? Task.FromException<ManagedFileContentMetadata?>(new HttpRequestException(
                "SYNTHETIC-CONTENT-METADATA-UNAVAILABLE", null, System.Net.HttpStatusCode.ServiceUnavailable))
            : Task.FromResult<ManagedFileContentMetadata?>(new(fileId, versionId, 4096, new string('a', 64)));
    }

    public Task<ManagedFileAuditPage?> ReadFileAuditAsync(string projectId, Guid fileId, Guid versionId, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(account);
        if (!UseFileDownloadFixture() || !IsFixtureEnabled("fileNamedDates") || !ProjectContext.Matches(projectId, DownloadFixtureProject) ||
            fileId != DownloadFixtureFileId || versionId != DownloadFixtureLatestVersionId || limit != FileMetadataReadState.PageSize || offset != 0)
            return Task.FromResult<ManagedFileAuditPage?>(null);

        return Task.FromResult<ManagedFileAuditPage?>(new(fileId, versionId,
            [new(InventoryLoadId("7873d000", 1), FileOperation.Metadata, DomainLoadDate.AddMinutes(5))], limit, offset, false));
    }

    private static readonly IReadOnlyList<ManagedFileInventoryResult> FileInventoryLoad =
        Enumerable.Range(1, InventoryLoadCount).Select(index => new ManagedFileInventoryResult(
            InventoryLoadId("78720000", index), InventoryLoadId("78730000", index),
            $"LOAD-FILE-{index:000}-{InventoryLongValue}.txt", DownloadFixtureProject, FileAssetState.Active, 1,
            FileVersionLifecycle.Ready, FileClassification.Normal, 1, false, DateTimeOffset.UnixEpoch, 0,
            null, 0, DateTimeOffset.UnixEpoch)).ToArray();

    private int _pinnedFileDetailReads;
    private static readonly Guid PinnedFileRecoveryId = InventoryLoadId("78720000", InventoryLoadCount);
    private static readonly Guid PinnedFileRecoveryVersionId = InventoryLoadId("78731000", 1);

    private bool IsPinnedFileRecovery(string projectId, Guid fileId) => fileId == PinnedFileRecoveryId &&
        ProjectContext.Matches(projectId, DownloadFixtureProject) && FileNameSearchFixtureMode() == "load" &&
        IsFixtureEnabled("pinnedFileRecovery");

    private static IReadOnlyList<ManagedFileInventoryResult> PinnedFileRecoveryVersions { get; } =
        Enumerable.Range(1, FileMetadataReadState.PageSize + 1).Reverse().Select(versionNumber =>
        {
            var latest = FileInventoryLoad[^1];
            return latest with
            {
                FileVersionId = versionNumber == FileMetadataReadState.PageSize + 1 ? latest.FileVersionId : InventoryLoadId("78731000", versionNumber),
                VersionNumber = versionNumber
            };
        }).ToArray();

    private static readonly string[] StorageLoadColumns = ["id", "title", "content"];
    private int _storageSwitchFailures;
    private bool IsStorageRecoveryFixture() => IsFixtureEnabled("inventoryLoad") && IsFixtureEnabled("storageRecovery");
    private static readonly StorageRowResult[] StorageInventoryLoad = Enumerable.Range(1, InventoryLoadCount)
        .Select(index => new StorageRowResult(new Dictionary<string, string?>
        {
            ["id"] = InventoryLoadId("78740000", index).ToString("D"),
            ["title"] = $"LOAD-STORAGE-{index:000} {InventoryLongValue}",
            ["content"] = $"LOAD-STORAGE-BODY-{index:000} {InventoryLongValue}"
        })).ToArray();

    private static StorageTableRowsResult ReadStorageLoad(StorageRowsRequest request)
    {
        var matches = StorageInventoryLoad.Where(row => string.IsNullOrWhiteSpace(request.Query) ||
            row.Values.Any(column => (string.IsNullOrEmpty(request.Column) || request.Column == column.Key) &&
                ContainsLoadText(column.Value, request.Query))).ToArray();
        return new(request.Table, "合成資料", StorageLoadColumns, StorageLoadColumns, request.Query,
            request.Column, InventoryPage(matches, request.Page, request.PageSize));
    }

    private static bool ContainsLoadText(string? value, string? query)
        => string.IsNullOrWhiteSpace(query) || value?.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) == true;

    private static PagedResult<T> InventoryPage<T>(IReadOnlyList<T> items, int page, int pageSize)
        => new(items.Skip((page - 1) * pageSize).Take(pageSize).ToArray(), page, pageSize, items.Count);

    private static Guid InventoryLoadId(string prefix, int index) => Guid.Parse(FormattableString.Invariant(
        $"{prefix}-0000-0000-0000-{index:D12}"));
}
