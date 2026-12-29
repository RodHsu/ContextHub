using System.Globalization;
using System.Text.RegularExpressions;

namespace Memory.Dashboard.Services;

public static partial class DashboardFormatting
{
    private static readonly CultureInfo DisplayCulture = CultureInfo.InvariantCulture;
    private static readonly string[] DateTimeInputFormats =
    [
        "yyyy/MM/dd HH:mm", "yyyy/MM/dd HH:mm:ss", "yyyy/MM/dd HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"
    ];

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

    public static string DateTimeInput(DateTime value)
        => value.ToString("yyyy/MM/dd HH:mm:ss.FFFFFFF", DisplayCulture);

    public static bool TryParseDateTimeInput(string? input, out DateTime value)
        => DateTime.TryParseExact(input?.Trim(), DateTimeInputFormats, DisplayCulture, DateTimeStyles.None, out value);

    public static string PermissionTier(string tier) => tier switch
    {
        "Resource" => DashboardLanguage.Text("資源", "Resource"),
        "Project" => DashboardLanguage.Text("專案", "Project"),
        "Inherited" => DashboardLanguage.Text("繼承", "Inherited"),
        "DefaultDeny" => DashboardLanguage.Text("預設拒絕", "Default deny"),
        _ => tier
    };

    public static string PermissionExplanation(bool allowed, string tier, string explanation)
    {
        if (DashboardLanguage.Current == DashboardLanguage.English)
        {
            return explanation;
        }

        const string noRule = "No applicable rule was found.";
        if (explanation == noRule)
        {
            return "找不到適用的規則。";
        }

        var prefix = allowed
            ? $"Allowed at {tier} tier."
            : $"Denied at {tier} tier; deny wins within the selected tier.";
        if (!explanation.StartsWith(prefix, StringComparison.Ordinal))
        {
            return explanation;
        }

        var summary = explanation[prefix.Length..].TrimStart();
        var displayTier = PermissionTier(tier);
        var outcome = allowed ? $"在{displayTier}層級允許。" : $"在{displayTier}層級拒絕，同層級以拒絕為優先。";
        if (summary.Length == 0 || summary == noRule)
        {
            return summary.Length == 0 ? outcome : $"{outcome}找不到適用的規則。";
        }

        var counts = PermissionRuleCounts().Match(summary);
        return counts.Success
            ? $"{outcome}已評估 {counts.Groups[1].Value} 條政策衍生規則及 {counts.Groups[2].Value} 條明確授權規則。"
            : explanation;
    }

    [GeneratedRegex(@"\A([0-9]+) policy-derived and ([0-9]+) explicit rule\(s\) were evaluated\.\z", RegexOptions.CultureInvariant)]
    private static partial Regex PermissionRuleCounts();
}
