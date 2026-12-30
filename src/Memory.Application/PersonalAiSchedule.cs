using System.Globalization;

namespace Memory.Application;

public static class PersonalAiSchedule
{
    public static DateTimeOffset[] Next(PersonalAiSettings s, DateTimeOffset after)
    {
        if (s is null || s.Provider is not ("OpenAI" or "Claude" or "Gemini" or "Ollama" or "LocalOpenAI")
            || s.Mode is not ("Suggest" or "Assisted" or "Auto")
            || s.RunTokens is < 1000 or > 1000000 || s.MonthTokens < s.RunTokens || s.MonthTokens > 100000000
            || s.RunUsd is <= 0 || s.MonthUsd is <= 0 || s.MonthUsd < s.RunUsd
            || s.FullScanDays is < 1 or > 365 || s.Days is null || s.Days.Length > 31
            || s.Projects is null || s.Projects.Length > 200 || s.Projects.Any(p => string.IsNullOrWhiteSpace(p)
                || p.Length > 200 || p.Trim() != p || p == ProjectContext.AllProjectIdsSentinel ||
                p.Any(char.IsControl) || ProjectContext.IsShared(p) || ProjectContext.IsUser(p))
            || s.Projects.Distinct(ProjectContext.IdentityComparer).Count() != s.Projects.Length
            || s.TimeZone is not { Length: > 0 and <= 128 } || !TimeZoneInfo.TryFindSystemTimeZoneById(s.TimeZone, out var zone)
            || !TimeOnly.TryParseExact(s.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            throw new PersonalAiException("invalid_settings");

        var daily = s.Frequency == "Daily";
        var monthly = s.Frequency == "Monthly";
        if (!daily && ((!monthly && s.Frequency is not ("Weekly" or "Custom"))
            || s.Days.Length == 0 || s.Days.Any(d => monthly ? d is < 1 or > 31 : d is < 0 or > 6)))
            throw new PersonalAiException("invalid_settings");

        var start = TimeZoneInfo.ConvertTime(after, zone).Date;
        var result = new List<DateTimeOffset>();
        for (var i = 0; i < 370 && result.Count < 3; i++)
        {
            var day = start.AddDays(i);
            if (!daily && !s.Days.Contains(monthly ? day.Day : (int)day.DayOfWeek)) continue;
            var local = day.Add(time.ToTimeSpan());
            while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
            var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
            var utc = new DateTimeOffset(local, offset).ToUniversalTime();
            if (utc > after && !result.Contains(utc)) result.Add(utc);
        }
        return result.ToArray();
    }

    public static bool CanReserve(PersonalAiSettings settings, PersonalAiEstimate estimate,
        long runTokens, long monthTokens, decimal? runUsd, decimal? monthUsd) =>
        estimate.Tokens > 0 && estimate.Tokens <= settings.RunTokens - runTokens && estimate.Tokens <= settings.MonthTokens - monthTokens
        && (settings.RunUsd == null || estimate.Usd + runUsd <= settings.RunUsd)
        && (settings.MonthUsd == null || estimate.Usd + monthUsd <= settings.MonthUsd);
}
