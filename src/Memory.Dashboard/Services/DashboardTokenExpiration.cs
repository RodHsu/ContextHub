using System.Globalization;

namespace Memory.Dashboard.Services;

internal static class DashboardTokenExpiration
{
    public const string Example = "2026/12/31 23:59:59 +08:00";
    private const string DisplayFormat = "yyyy/MM/dd HH:mm:ss.FFFFFFF zzz";

    private static readonly string[] DisplayFormats =
    [
        "yyyy/MM/dd HH:mm zzz",
        "yyyy/MM/dd HH:mm:ss zzz",
        DisplayFormat
    ];

    public static string Format(DateTimeOffset? value)
        => value?.ToString(DisplayFormat, CultureInfo.InvariantCulture) ?? string.Empty;

    public static DateTimeOffset? ParseOptional(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (DateTimeOffset.TryParseExact(value.Trim(), DisplayFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiration) ||
            DateTimeOffset.TryParse(value, out expiration))
            return expiration;

        throw new TokenExpirationInputException();
    }
}

internal sealed class TokenExpirationInputException()
    : Exception(DashboardLanguage.Text("請輸入 yyyy/mm/dd HH:mm:ss 及時差（例如 +08:00），或貼上 ISO 8601。",
        "Enter yyyy/mm/dd HH:mm:ss and a UTC offset (for example, +08:00), or paste ISO 8601."));
