using Memory.Application;
using Memory.Domain;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private const int InventoryLoadCount = 500;
    private const string InventoryLoadProject = "ContextHub";
    private const string InventoryLongValue = "跨部門資料匯入與版本一致性 " +
        "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW" +
        "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW";

    private IReadOnlyList<MemoryDocument> BuildMemoryLoad()
        => Enumerable.Range(1, InventoryLoadCount).Select(index => CreateMemory(
            index, $"load-memory-{index:000}", $"LOAD-MEMORY-{index:000} {InventoryLongValue}",
            $"合成摘要 / Synthetic summary {index:000} {InventoryLongValue}", false) with
        {
            ProjectId = InventoryLoadProject,
            Content = $"LOAD-MEMORY-BODY-{index:000}\n" + string.Join('\n', Enumerable.Repeat(InventoryLongValue, 16))
        }).ToArray();

    private static IReadOnlyList<JobListItemResult> BuildJobLoad()
        => Enumerable.Range(1, InventoryLoadCount).Select(index => new JobListItemResult(
            InventoryLoadId("78710000", index),
            index % 2 == 0 ? MemoryJobType.RefreshSummary : MemoryJobType.Reindex,
            index % 2 == 0 ? MemoryJobStatus.Completed : MemoryJobStatus.Pending,
            $$"""{"marker":"LOAD-JOB-{{index:000}}","notes":"{{InventoryLongValue}}"}""",
            string.Empty, DateTimeOffset.UnixEpoch.AddMinutes(InventoryLoadCount - index),
            null, null, InventoryLoadProject)).ToArray();

    private static readonly IReadOnlyList<ManagedFileInventoryResult> FileInventoryLoad =
        Enumerable.Range(1, InventoryLoadCount).Select(index => new ManagedFileInventoryResult(
            InventoryLoadId("78720000", index), InventoryLoadId("78730000", index),
            $"LOAD-FILE-{index:000}-{InventoryLongValue}.txt", DownloadFixtureProject, FileAssetState.Active, 1,
            FileVersionLifecycle.Ready, FileClassification.Normal, 1, false, DateTimeOffset.UnixEpoch, 0,
            null, 0, DateTimeOffset.UnixEpoch)).ToArray();

    private static readonly string[] StorageLoadColumns = ["id", "title", "content"];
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
        return new(request.Table, "Synthetic memory data", StorageLoadColumns, StorageLoadColumns, request.Query,
            request.Column, InventoryPage(matches, request.Page, request.PageSize));
    }

    private static bool ContainsLoadText(string? value, string? query)
        => string.IsNullOrWhiteSpace(query) || value?.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) == true;

    private static PagedResult<T> InventoryPage<T>(IReadOnlyList<T> items, int page, int pageSize)
        => new(items.Skip((page - 1) * pageSize).Take(pageSize).ToArray(), page, pageSize, items.Count);

    private static Guid InventoryLoadId(string prefix, int index) => Guid.Parse(FormattableString.Invariant(
        $"{prefix}-0000-0000-0000-{index:D12}"));
}
