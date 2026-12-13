using System.Net;
using Memory.Application;

namespace Memory.Dashboard.Services;

internal static class DashboardUiErrorFormatter
{
    public static string? BuildSnapshotWarning(DashboardPageSnapshotStatusResult? snapshotStatus, string subject)
    {
        if (snapshotStatus is null)
        {
            return null;
        }

        if (!snapshotStatus.IsStale)
        {
            return string.IsNullOrWhiteSpace(snapshotStatus.Warning)
                ? null
                : snapshotStatus.Warning;
        }

        var age = DateTimeOffset.UtcNow - snapshotStatus.SnapshotAtUtc;
        if (!string.IsNullOrWhiteSpace(snapshotStatus.Warning))
        {
            return snapshotStatus.Warning;
        }

        var ageSeconds = Math.Max(1, (int)Math.Floor(age.TotalSeconds));
        return DashboardLanguage.Text(
            $"{subject}資料延遲 {ageSeconds} 秒，畫面顯示的是最後一份可用資料。",
            $"{subject} data is {ageSeconds} seconds old. Showing the last available data.");
    }

    public static string BuildLoadError(string subject, Exception exception, bool hasCachedData, bool includeExceptionMessage = true)
    {
        var prefix = hasCachedData
            ? DashboardLanguage.Text($"{subject} 刷新失敗，保留最後一份可用資料。", $"{subject} could not be refreshed. Showing the last available data.")
            : DashboardLanguage.Text($"{subject} 載入失敗。", $"{subject} could not be loaded.");

        return $"{prefix} {Describe(exception, includeExceptionMessage)}";
    }

    public static string BuildActionError(string action, Exception exception, bool includeExceptionMessage = true)
    {
        var detail = Describe(exception, includeExceptionMessage);
        return DashboardLanguage.Text($"{action}失敗：{detail}", $"{action} failed. {detail}");
    }

    private static string Describe(Exception exception, bool includeExceptionMessage = true)
        => exception switch
        {
            HttpRequestException httpException when httpException.StatusCode is HttpStatusCode statusCode
                => DashboardLanguage.Text($"API 回應 {(int)statusCode} {statusCode}。", $"The API returned {(int)statusCode} {statusCode}."),
            HttpRequestException
                => DashboardLanguage.Text("無法連線到 dashboard API。", "Could not connect to the Dashboard API."),
            TaskCanceledException
                => DashboardLanguage.Text("要求逾時。", "The request timed out."),
            InvalidOperationException invalidOperation when invalidOperation.Message.Contains("empty payload", StringComparison.OrdinalIgnoreCase)
                => DashboardLanguage.Text("API 回傳空白內容。", "The API returned an empty response."),
            _ => !includeExceptionMessage || string.IsNullOrWhiteSpace(exception.Message)
                ? DashboardLanguage.Text("發生未預期錯誤。", "An unexpected error occurred.")
                : exception.Message.Trim().TrimEnd('.', '。') + DashboardLanguage.Text("。", ".")
        };
}
