using System.Globalization;
using Memory.Dashboard.Services;

namespace Memory.DashboardTests;

public sealed class HumanDisplayLocalizationTests
{
    [Theory]
    [InlineData("zh-Hant", "專案", "資源", "繼承", "預設拒絕", "完整刷新", "增量刷新", "未知")]
    [InlineData("en", "Project", "Resource", "Inherited", "Default deny", "Full", "Incremental", "Unknown")]
    public void Known_labels_are_localized_and_future_codes_are_retained(string language,
        string project, string resource, string inherited, string deny, string full, string incremental, string unknown)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            Assert.Equal(project, DashboardFormatting.PermissionTier("Project"));
            Assert.Equal(resource, DashboardFormatting.PermissionTier("Resource"));
            Assert.Equal(inherited, DashboardFormatting.PermissionTier("Inherited"));
            Assert.Equal(deny, DashboardFormatting.PermissionTier("DefaultDeny"));
            Assert.Equal("FutureTierKind", DashboardFormatting.PermissionTier("FutureTierKind"));
            Assert.Equal(full, CacheTelemetryPresentation.GraphRefreshMode("Full"));
            Assert.Equal(incremental, CacheTelemetryPresentation.GraphRefreshMode("Incremental"));
            Assert.Equal(incremental, CacheTelemetryPresentation.GraphRefreshMode("incremental"));
            Assert.Equal(unknown, CacheTelemetryPresentation.GraphRefreshMode("Unknown"));
            Assert.Equal(unknown, CacheTelemetryPresentation.GraphRefreshMode(null));
            Assert.Equal("ProviderMode-7", CacheTelemetryPresentation.GraphRefreshMode("ProviderMode-7"));
            var english = language == "en";
            Assert.Equal(english ? "Global" : "全域", CacheTelemetryPresentation.GraphRefreshScope("global"));
            Assert.Equal("future-scope", CacheTelemetryPresentation.GraphRefreshScope("future-scope"));
            Assert.Equal(english ? "Source revision changed" : "資料修訂已變更", CacheTelemetryPresentation.GraphRefreshError("RevisionChanged"));
            Assert.Equal(english ? "Refresh cancelled" : "刷新已取消", CacheTelemetryPresentation.GraphRefreshError("Cancelled"));
            Assert.Equal(english ? "Graph build timed out" : "建立圖譜逾時", CacheTelemetryPresentation.GraphRefreshError("BuildTimeout"));
            Assert.Equal(english ? "Graph build failed" : "建立圖譜失敗", CacheTelemetryPresentation.GraphRefreshError("BuildFailed"));
            Assert.Equal(english ? "No error recorded" : "未記錄錯誤", CacheTelemetryPresentation.GraphRefreshError(""));
            Assert.Equal("UnrecognizedRefreshError", CacheTelemetryPresentation.GraphRefreshError("UnrecognizedRefreshError"));
            const string unresolved = "Unrecognized diagnostic summary";
            Assert.Equal(unresolved, DashboardFormatting.PermissionExplanation(false, "FutureTierKind", unresolved));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
