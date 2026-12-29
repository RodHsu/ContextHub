using Memory.Domain;

namespace Memory.Dashboard.Services;

internal static class WorkItemMaturityDisplay
{
    public static IReadOnlyList<ProjectWorkItemDefinitionState> Values { get; } =
    [
        ProjectWorkItemDefinitionState.Discussing,
        ProjectWorkItemDefinitionState.Draft,
        ProjectWorkItemDefinitionState.ReadyForDevelopment,
        ProjectWorkItemDefinitionState.InDevelopment,
        ProjectWorkItemDefinitionState.Frozen,
        ProjectWorkItemDefinitionState.Superseded
    ];

    public static string DefinitionLabel(ProjectWorkItemDefinitionState definition) => definition switch
    {
        ProjectWorkItemDefinitionState.Discussing => DashboardLanguage.Text("討論中", "Discussing"),
        ProjectWorkItemDefinitionState.Draft => DashboardLanguage.Text("草稿", "Draft"),
        ProjectWorkItemDefinitionState.ReadyForDevelopment => DashboardLanguage.Text("可開發", "Ready for development"),
        ProjectWorkItemDefinitionState.InDevelopment => DashboardLanguage.Text("開發中", "In development"),
        ProjectWorkItemDefinitionState.Frozen => DashboardLanguage.Text("已凍結", "Frozen"),
        ProjectWorkItemDefinitionState.Superseded => DashboardLanguage.Text("已取代", "Superseded"),
        _ => DashboardLanguage.Text("未知", "Unknown")
    };
}
