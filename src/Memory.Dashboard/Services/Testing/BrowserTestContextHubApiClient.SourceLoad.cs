using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private static readonly Lazy<SourceConnectionResult[]> SourceLoadRows = new(() =>
    {
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var longToken = new string('W', 140);
        return Enumerable.Range(1, 500).Select(index =>
            new SourceConnectionResult(
                Guid.Parse($"78540000-0000-0000-0000-{index:000000000000}"),
                ProjectContext.DefaultProjectId,
                $"LOAD-SOURCE-{index:000} 合成來源 / Synthetic source {longToken}",
                SourceKind.LocalRepo,
                index % 2 == 0,
                $"{{\"rootPath\":\"/isolated-browser-fixtures/LOAD-SOURCE-DETAIL-{index:000}-{longToken}\"}}",
                false,
                $"synthetic-cursor-{index:000}",
                index % 2 == 0 ? start : null,
                start.AddMinutes(-index),
                start))
            .ToArray();
    });

    private bool IsSourceLoadFixture()
        => _environment.IsEnvironment("Testing") &&
           Uri.TryCreate(_navigation.Uri, UriKind.Absolute, out var uri) &&
           QueryHelpers.ParseQuery(uri.Query).TryGetValue("sourceLoad", out var setting) &&
           setting.ToString() == "500";

    private static IReadOnlyList<SourceConnectionResult> ListSourceLoadFixture(SourceListRequest request)
        => SourceLoadRows.Value
            .Where(row => ProjectContext.Matches(row.ProjectId, request.ProjectId))
            .Where(row => request.Enabled is null || row.Enabled == request.Enabled)
            .Where(row => request.SourceKind is null || row.SourceKind == request.SourceKind)
            .ToArray();
}
