using System.Globalization;
using Microsoft.AspNetCore.Localization;

namespace Memory.Dashboard.Services;

public static class DashboardLanguage
{
    public const string TraditionalChinese = "zh-Hant";
    public const string English = "en";
    internal const string PreferencePath = "/account/language";
    private static readonly CultureInfo FormattingCulture = CultureInfo.CurrentCulture;

    public static string Current => CultureInfo.CurrentUICulture.Name == English ? English : TraditionalChinese;

    public static string Text(string traditionalChinese, string english)
        => Current == English ? english : traditionalChinese;

    internal static RequestCulture RequestCulture(string language)
        => new(FormattingCulture, CultureInfo.GetCultureInfo(language));

    internal static RequestLocalizationOptions RequestOptions => new()
    {
        DefaultRequestCulture = RequestCulture(TraditionalChinese),
        SupportedCultures = [FormattingCulture],
        SupportedUICultures = [CultureInfo.GetCultureInfo(TraditionalChinese), CultureInfo.GetCultureInfo(English)],
        RequestCultureProviders = [new CookieRequestCultureProvider()]
    };
}
