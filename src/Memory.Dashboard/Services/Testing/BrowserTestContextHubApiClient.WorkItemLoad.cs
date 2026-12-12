using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private enum WorkItemLoadMode
    {
        None,
        SingleProject,
        MultipleProjects
    }

    private static readonly string[] LoadProjectIds =
    [
        "dashboard-test",
        "dashboard-test-secondary",
        "Vital_AirMeet",
        "Vital_AirMeet_BackEnd",
        "Vital_AirMeet_Document"
    ];

    private static readonly Lazy<ProjectWorkItemResult[]> SingleProjectLoad =
        new(() => BuildWorkItemLoad(WorkItemLoadMode.SingleProject));
    private static readonly Lazy<ProjectWorkItemResult[]> MultipleProjectLoad =
        new(() => BuildWorkItemLoad(WorkItemLoadMode.MultipleProjects));
    private int _workItemLastPageReads;

    private WorkItemLoadMode GetWorkItemLoadMode()
    {
        if (!_environment.IsEnvironment("Testing") ||
            !Uri.TryCreate(_navigation.Uri, UriKind.Absolute, out var uri) ||
            !QueryHelpers.ParseQuery(uri.Query).TryGetValue("workItemLoad", out var value))
            return WorkItemLoadMode.None;

        return value.ToString() switch
        {
            "single" => WorkItemLoadMode.SingleProject,
            "multi" => WorkItemLoadMode.MultipleProjects,
            _ => WorkItemLoadMode.None
        };
    }

    private IEnumerable<ProjectWorkItemResult>? GetWorkItemLoadRows(string projectId)
        => GetWorkItemLoadMode() switch
        {
            WorkItemLoadMode.SingleProject => SingleProjectLoad.Value.Where(row => ProjectContext.Matches(row.ProjectId, projectId)),
            WorkItemLoadMode.MultipleProjects => MultipleProjectLoad.Value.Where(row => ProjectContext.Matches(row.ProjectId, projectId)),
            _ => null
        };

    private static ProjectWorkItemResult[] BuildWorkItemLoad(WorkItemLoadMode mode)
    {
        var date = DateTimeOffset.Parse("2026-12-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var longToken = new string('W', 128);
        var summary = string.Join('\n', Enumerable.Range(1, 35)
            .Select(index => $"第 {index:00} 段｜多語系長內容、清單與行動按鈕不能因超長的識別字而跑版。 {longToken}"));
        return Enumerable.Range(1, 500).Select(index =>
        {
            var projectId = LoadProjectIds[mode == WorkItemLoadMode.SingleProject ? 0 : (index - 1) / 100];
            var itemId = Guid.Parse($"78500000-0000-0000-0000-{index:000000000000}");
            var timestamp = date.AddMinutes(-index);
            var status = index % 2 == 0 ? ProjectWorkItemStatus.Pending : ProjectWorkItemStatus.InProgress;
            return new ProjectWorkItemResult(
                itemId,
                projectId,
                $"LOAD-{index:000} 工作項目 / Work item {longToken}",
                $"LOAD-DETAIL-{index:000}\n{summary}",
                [longToken, "500-row-synthetic-fixture"],
                [new(Guid.Parse($"78510000-0000-0000-0000-{index:000000000000}"), $"檢核步驟 / Check {longToken}", false, 0)],
                status,
                50,
                index == 500 ? date.AddDays(10) : null,
                timestamp,
                timestamp,
                null)
            {
                DefinitionState = index switch
                {
                    500 => ProjectWorkItemDefinitionState.InDevelopment,
                    499 => ProjectWorkItemDefinitionState.ReadyForDevelopment,
                    _ when index % 2 != 0 => ProjectWorkItemDefinitionState.InDevelopment,
                    <= 200 => ProjectWorkItemDefinitionState.Draft,
                    _ => ProjectWorkItemDefinitionState.ReadyForDevelopment
                },
                Revision = 1
            };
        }).ToArray();
    }
}
