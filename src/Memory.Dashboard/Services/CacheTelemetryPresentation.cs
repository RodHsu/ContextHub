using Memory.Application;

namespace Memory.Dashboard.Services;

public static class CacheTelemetryPresentation
{
    public static CacheMetricsSeriesResult InteractiveResults(IEnumerable<CacheMetricsSeriesResult> series)
    {
        var selected = series.Where(x => x.Kind == "final-result" && x.TrafficClass == "interactive").ToArray();
        return new("final-result", "interactive", selected.Sum(x => x.Hits), selected.Sum(x => x.Misses),
            selected.Sum(x => x.Sets), selected.Sum(x => x.Bypasses), selected.Sum(x => x.Errors),
            selected.Sum(x => x.InvalidPayloads), selected.Sum(x => x.DurationMs));
    }

    public static string Rate(CacheMetricsSeriesResult series)
        => series.HitRate.HasValue ? DashboardFormatting.Percent(series.HitRate.Value) : DashboardLanguage.Text("無樣本", "No samples");

    public static string Coverage(string? value) => value switch
    {
        "Observed" => DashboardLanguage.Text("已觀測實例正常（未保證所有副本）", "Observed instances are healthy. Other replicas may be unobserved."),
        "Partial" => DashboardLanguage.Text("部分資料：部署、延遲、重啟或遺失", "Partial coverage due to deployment, delay, restart, or loss"),
        "Unavailable" => DashboardLanguage.Text("尚未提供期間統計", "Metrics for this period are unavailable"),
        _ => DashboardLanguage.Text("覆蓋狀態未知", "Coverage unknown")
    };

    public static string Kind(string value) => value switch
    {
        "final-result" => DashboardLanguage.Text("最終結果", "Final result"),
        "search-final" => DashboardLanguage.Text("搜尋結果快取", "Search result cache"),
        "working-context-final" => DashboardLanguage.Text("工作脈絡快取", "Working-context cache"),
        "semantic-hits" => DashboardLanguage.Text("語意檢索快取", "Semantic retrieval cache"),
        "embedding-query" => DashboardLanguage.Text("查詢向量快取", "Query embedding cache"),
        CacheMetricKinds.OriginSearch => DashboardLanguage.Text("搜尋回源", "Search origin"),
        CacheMetricKinds.OriginContext => DashboardLanguage.Text("工作脈絡重建", "Working-context rebuild"),
        CacheMetricKinds.OriginSemantic => DashboardLanguage.Text("向量資料庫回源", "Vector database origin"),
        CacheMetricKinds.OriginEmbedding => DashboardLanguage.Text("向量服務回源", "Embedding service origin"),
        _ => value
    };

    public static string GraphRefreshMode(string? value) => value?.ToUpperInvariant() switch
    {
        "FULL" => DashboardLanguage.Text("完整刷新", "Full"),
        "INCREMENTAL" => DashboardLanguage.Text("增量刷新", "Incremental"),
        "UNKNOWN" or "" or null => DashboardLanguage.Text("未知", "Unknown"),
        _ => value!
    };

    public static string GraphRefreshScope(string? value) => value switch
    {
        "global" => DashboardLanguage.Text("全域", "Global"),
        null or "" => DashboardLanguage.Text("未知範圍", "Unknown scope"),
        _ => value
    };

    public static string GraphRefreshError(string? value) => value switch
    {
        "RevisionChanged" => DashboardLanguage.Text("資料修訂已變更", "Source revision changed"),
        "Cancelled" => DashboardLanguage.Text("刷新已取消", "Refresh cancelled"),
        "BuildTimeout" => DashboardLanguage.Text("建立圖譜逾時", "Graph build timed out"),
        "BuildFailed" => DashboardLanguage.Text("建立圖譜失敗", "Graph build failed"),
        _ => string.IsNullOrWhiteSpace(value) ? DashboardLanguage.Text("未記錄錯誤", "No error recorded") : value
    };

    public static string Traffic(string value) => value switch
    {
        "interactive" => DashboardLanguage.Text("互動請求", "Interactive requests"),
        "graph-background" => DashboardLanguage.Text("圖譜背景刷新", "Background graph refresh"),
        "application" => DashboardLanguage.Text("應用程序", "Application"),
        _ => value
    };
}
