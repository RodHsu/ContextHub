using Memory.Application;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private const int SyntheticLogIdBase = 7853000;
    private int _oldestLogReadFailures;
    private static readonly Lazy<LogEntryResult[]> LogLoadRows = new(() =>
    {
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var longToken = new string('W', 180);
        return Enumerable.Range(1, 500).Select(index =>
            new LogEntryResult(
                SyntheticLogIdBase + index,
                index % 2 == 0 ? "Synthetic Worker" : "Synthetic Gateway",
                "BrowserTests.LogLoad",
                index % 2 == 0 ? "Warning" : "Information",
                $"LOAD-LOG-{index:000} 合成日誌 / Synthetic layout evidence {longToken}",
                index % 2 == 0 ? $"Synthetic exception only for layout\n{longToken}" : string.Empty,
                $"synthetic-trace-{index:000}-{longToken}",
                $"synthetic-request-{index:000}-{longToken}",
                $"{{\"kind\":\"synthetic-log-fixture\",\"label\":\"LOAD-DETAIL-{index:000}\",\"longToken\":\"{longToken}\"}}",
                start.AddMinutes(-index)))
            .ToArray();
    });

    private static readonly Lazy<LogEntryResult[]> RepeatedTimeRows = new(() =>
    {
        var zones = new[]
        {
            (Name: "NY", First: new DateTimeOffset(2026, 11, 1, 5, 40, 0, TimeSpan.Zero), Repeat: TimeSpan.FromHours(1)),
            (Name: "LH", First: new DateTimeOffset(2026, 4, 4, 14, 40, 0, TimeSpan.Zero), Repeat: TimeSpan.FromMinutes(30))
        };
        return zones.SelectMany(zone => new[]
        {
            (Name: "BEFORE", Time: zone.First.AddMinutes(-1)),
            (Name: "FIRST", Time: zone.First),
            (Name: "SECOND", Time: zone.First.Add(zone.Repeat)),
            (Name: "AFTER", Time: zone.First.Add(zone.Repeat).AddMinutes(1))
        }.Select(item => (Label: $"DST-{zone.Name}-{item.Name}", item.Time)))
            .Select((item, index) => LogLoadRows.Value[index] with
            {
                Id = SyntheticLogIdBase + 501 + index,
                Message = item.Label,
                CreatedAt = item.Time
            }).ToArray();
    });

    private IEnumerable<LogEntryResult> LogFixtureRows()
    {
        if (IsFixtureEnabled("logRepeatedTime"))
            return LogLoadRows.Value.Concat(RepeatedTimeRows.Value);

        if (IsFixtureEnabled("logEarlyYear"))
            return LogLoadRows.Value.Select(row => (row.Id - SyntheticLogIdBase) switch
            {
                498 => row with { CreatedAt = DateTimeOffset.MaxValue },
                499 => row with { CreatedAt = DateTimeOffset.MinValue },
                500 => row with { CreatedAt = new DateTimeOffset(99, 6, 15, 0, 0, 0, TimeSpan.Zero) },
                _ => row
            });

        return LogLoadRows.Value;
    }

    private bool IsLogLoadFixture()
        => _environment.IsEnvironment("Testing") &&
           Uri.TryCreate(_navigation.Uri, UriKind.Absolute, out var uri) &&
           QueryHelpers.ParseQuery(uri.Query).TryGetValue("logLoad", out var setting) &&
           setting.ToString() == "500";

    private IReadOnlyList<LogEntryResult> SearchLogLoadFixture(LogQueryRequest request)
    {
        var services = (request.ServiceName ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var levels = (request.Level ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var temporarilyMissingOldest = IsFixtureEnabled("logReadback") &&
            Volatile.Read(ref _oldestLogReadFailures) == 1 && request.Query == "LOAD-LOG-500";
        return LogFixtureRows()
            .Where(row => !temporarilyMissingOldest || row.Id != SyntheticLogIdBase + 500)
            .Where(row => ProjectContext.Matches(row.ProjectId, request.ProjectId))
            .Where(row => services.Length == 0 || services.Contains(row.ServiceName, StringComparer.OrdinalIgnoreCase))
            .Where(row => levels.Length == 0 || levels.Contains(row.Level, StringComparer.OrdinalIgnoreCase))
            .Where(row => string.IsNullOrWhiteSpace(request.TraceId) || row.TraceId == request.TraceId)
            .Where(row => string.IsNullOrWhiteSpace(request.RequestId) || row.RequestId == request.RequestId)
            .Where(row => request.From is null || row.CreatedAt >= request.From.Value)
            .Where(row => request.To is null || row.CreatedAt <= request.To.Value)
            .Where(row => string.IsNullOrWhiteSpace(request.Query) ||
                row.Message.Contains(request.Query, StringComparison.Ordinal) ||
                row.Exception.Contains(request.Query, StringComparison.Ordinal))
            .OrderByDescending(row => row.CreatedAt)
            .Take(request.Limit)
            .ToArray();
    }

    private Task<LogEntryResult?> ReadLogLoadFixtureAsync(long id)
    {
        if (id == SyntheticLogIdBase + 500 && IsFixtureEnabled("logReadback") &&
            Interlocked.Increment(ref _oldestLogReadFailures) == 1)
            return Task.FromException<LogEntryResult?>(new HttpRequestException("Synthetic log detail failure",
                null, System.Net.HttpStatusCode.ServiceUnavailable));

        return Task.FromResult(LogFixtureRows().SingleOrDefault(log => log.Id == id));
    }
}
