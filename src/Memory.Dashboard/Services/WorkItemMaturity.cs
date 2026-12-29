using Memory.Domain;

namespace Memory.Dashboard.Services;

internal enum WorkItemMaturity
{
    Discussing,
    Draft,
    ReadyForDevelopment,
    InDevelopment,
    Frozen,
    Superseded,
    StoredInDevelopment
}

internal static class WorkItemMaturityDisplay
{
    public static IReadOnlyList<ProjectWorkItemDefinitionState> WritableStates { get; } =
        Enum.GetValues<ProjectWorkItemDefinitionState>().Where(state => state != ProjectWorkItemDefinitionState.InDevelopment).ToArray();

    public static WorkItemMaturity Effective(ProjectWorkItemDefinitionState definition, ProjectWorkItemStatus status)
        => definition switch
        {
            ProjectWorkItemDefinitionState.InDevelopment => WorkItemMaturity.StoredInDevelopment,
            ProjectWorkItemDefinitionState.Discussing => WorkItemMaturity.Discussing,
            ProjectWorkItemDefinitionState.Draft => WorkItemMaturity.Draft,
            ProjectWorkItemDefinitionState.ReadyForDevelopment when status == ProjectWorkItemStatus.InProgress => WorkItemMaturity.InDevelopment,
            ProjectWorkItemDefinitionState.ReadyForDevelopment => WorkItemMaturity.ReadyForDevelopment,
            ProjectWorkItemDefinitionState.Frozen => WorkItemMaturity.Frozen,
            ProjectWorkItemDefinitionState.Superseded => WorkItemMaturity.Superseded,
            _ => WorkItemMaturity.Draft
        };

    public static ProjectWorkItemDefinitionState DefinitionFilter(WorkItemMaturity maturity) => maturity switch
    {
        WorkItemMaturity.StoredInDevelopment => ProjectWorkItemDefinitionState.InDevelopment,
        WorkItemMaturity.Discussing => ProjectWorkItemDefinitionState.Discussing,
        WorkItemMaturity.Draft => ProjectWorkItemDefinitionState.Draft,
        WorkItemMaturity.ReadyForDevelopment or WorkItemMaturity.InDevelopment => ProjectWorkItemDefinitionState.ReadyForDevelopment,
        WorkItemMaturity.Frozen => ProjectWorkItemDefinitionState.Frozen,
        WorkItemMaturity.Superseded => ProjectWorkItemDefinitionState.Superseded,
        _ => throw new ArgumentOutOfRangeException(nameof(maturity))
    };

    public static string Label(WorkItemMaturity maturity) => maturity switch
    {
        WorkItemMaturity.Discussing => DashboardLanguage.Text("討論中", "Discussing"),
        WorkItemMaturity.Draft => DashboardLanguage.Text("草稿", "Draft"),
        WorkItemMaturity.ReadyForDevelopment => DashboardLanguage.Text("可開發", "Ready for development"),
        WorkItemMaturity.StoredInDevelopment => DashboardLanguage.Text("開發中（已儲存）", "In development (stored)"),
        WorkItemMaturity.InDevelopment => DashboardLanguage.Text("開發中", "In development"),
        WorkItemMaturity.Frozen => DashboardLanguage.Text("已凍結", "Frozen"),
        WorkItemMaturity.Superseded => DashboardLanguage.Text("已取代", "Superseded"),
        _ => DashboardLanguage.Text("未知", "Unknown")
    };

    public static string DefinitionLabel(ProjectWorkItemDefinitionState definition)
        => Label(Effective(definition, ProjectWorkItemStatus.Pending));
}
