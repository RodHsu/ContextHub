using System.Globalization;

namespace Memory.Dashboard.Services;

public static class DashboardFormatting
{
    private static readonly CultureInfo DisplayCulture = CultureInfo.InvariantCulture;

    public static string Bytes(long value)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double size = value;
        var unitIndex = 0;
        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024d;
            unitIndex++;
        }

        return $"{Decimal(size)} {units[unitIndex]}";
    }

    public static string Percent(double value)
        => $"{Decimal(value)}%";

    public static string Integer(int value)
        => value.ToString("N0", DisplayCulture);

    public static string Integer(long value)
        => value.ToString("N0", DisplayCulture);

    public static string Decimal(double value)
        => value.ToString("#,##0.##", DisplayCulture);

    public static string Decimal(decimal value)
        => value.ToString("#,##0.##", DisplayCulture);

    public static string Relative(DateTimeOffset value)
    {
        var delta = DateTimeOffset.UtcNow - value;
        if (delta.TotalSeconds < 60)
        {
            var seconds = Math.Max((int)delta.TotalSeconds, 0);
            return DashboardLanguage.Text($"{seconds} 秒前", seconds == 1 ? "1 second ago" : $"{seconds} seconds ago");
        }

        if (delta.TotalMinutes < 60)
        {
            var minutes = (int)delta.TotalMinutes;
            return DashboardLanguage.Text($"{minutes} 分鐘前", minutes == 1 ? "1 minute ago" : $"{minutes} minutes ago");
        }

        if (delta.TotalHours < 24)
        {
            var hours = (int)delta.TotalHours;
            return DashboardLanguage.Text($"{hours} 小時前", hours == 1 ? "1 hour ago" : $"{hours} hours ago");
        }

        var days = (int)delta.TotalDays;
        return DashboardLanguage.Text($"{days} 天前", days == 1 ? "1 day ago" : $"{days} days ago");
    }

    public static string Timestamp(DateTimeOffset value)
        => value.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", DisplayCulture);

    public static string Date(DateOnly value)
        => value.ToString("yyyy/MM/dd", DisplayCulture);
}
