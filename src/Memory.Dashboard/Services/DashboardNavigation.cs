using Microsoft.AspNetCore.Components.Routing;

namespace Memory.Dashboard.Services;

public sealed record DashboardNavigationItem(string Mark, string Label, string Href, string Description, NavLinkMatch Match = NavLinkMatch.Prefix, bool RequiresAdmin = true, bool ShowInPrimaryNavigation = true);
public sealed record DashboardNavigationGroup(string Label, IReadOnlyList<DashboardNavigationItem> Items);
public sealed record DomainSurfaceLink(string Label, string Href, string Purpose);

public static class DashboardNavigation
{
    public static IReadOnlyList<DashboardNavigationGroup> Groups =>
    [
        new(T("總覽", "Overview"), [new("O", T("總覽", "Overview"), "/", T("健康、風險與待決事項", "Health, risks, and decisions"), NavLinkMatch.All)]),
        new(T("專案與協作", "Projects and collaboration"), [
            new("P", T("專案工作區", "Project workspace"), "/project-information", T("專案背景與生命週期", "Project context and lifecycle"), RequiresAdmin: false),
            new("H", T("專案拓撲", "Project topology"), "/project-tree", T("階層、關係與權限影響", "Hierarchy, relationships, and access impact")),
            new("W", T("專案待辦", "Project work items"), "/project-work-items", T("可執行工作與 checklist", "Actionable work and checklists"), RequiresAdmin: false),
            new("D", T("跨專案討論", "Cross-project discussions"), "/discussions", T("參與者範圍內的協作", "Collaboration within participant scopes"), RequiresAdmin: false)
        ]),
        new(T("知識與檔案", "Knowledge and files"), [
            new("F", T("受管檔案", "Managed files"), "/files", T("檔案、版本、隔離與權限", "Files, versions, quarantine, and permissions"), RequiresAdmin: false),
            new("M", T("記憶資料", "Memories"), "/memories", T("搜尋、內容與 revisions", "Search, content, and revisions"), RequiresAdmin: false),
            new("G", T("記憶圖譜", "Memory graph"), "/graph", T("關係與整合視圖", "Relationships and connected views"), RequiresAdmin: false),
            new("S", T("資料來源", "Data sources"), "/sources", T("來源與同步狀態", "Sources and sync status"), ShowInPrimaryNavigation: false),
            new("R", T("記憶整理", "Memory retention"), "/retention", T("保留、封存與治理候選", "Retention, archiving, and review candidates"), ShowInPrimaryNavigation: false)
        ]),
        new(T("Agent 自動化", "Agent automation"), [
            new("A", T("Agent 執行", "Agent executions"), "/agent-executions", T("Queue、lease、retry 與 evidence", "Queues, leases, retries, and evidence")),
            new("K", T("Agent 技能", "Agent skills"), "/skills", T("Skills lifecycle 與 telemetry", "Skill lifecycle and telemetry")),
            new("C", T("連線狀態", "Connectivity"), "/connectivity", T("Agent 連線與延遲觀測", "Agent connectivity telemetry"), ShowInPrimaryNavigation: false)
        ]),
        new(T("治理與安全", "Governance and security"), [
            new("Z", T("Secrets 與 MFA", "Secrets and MFA"), "/secrets", T("Credential inventory、assurance 與稽核", "Credentials, assurance, and audit")),
            new("I", T("治理建議", "Governance recommendations"), "/inbox", T("檢視與處理系統產生的建議", "Review system recommendations")),
            new("V", T("治理檢查", "Governance checks"), "/governance", T("政策、例外與 receipts", "Policies, exceptions, and receipts"), ShowInPrimaryNavigation: false),
            new("Q", T("ChatGPT 寫入審核", "ChatGPT write review"), "/chatgpt-proposals", T("提案 review 與 read-back", "Review proposals and verify results")),
            new("E", T("評估驗證", "Evaluation"), "/evaluation", T("評估 runs 與 evidence", "Evaluation runs and evidence"), ShowInPrimaryNavigation: false),
            new("X", T("安全管理", "Security administration"), "/security", T("角色、session 與稽核", "Roles, sessions, and audit"))
        ]),
        new(T("營運與監控", "Operations and monitoring"), [
            new("N", T("營運中心", "Operations"), "/operations", T("Authority、projection 與背景工作", "Data sources and background work")),
            new("O", T("即時監控", "Live monitoring"), "/monitoring", T("服務健康與流量趨勢", "Service health and traffic trends")),
            new("C", T("服務資源", "Service resources"), "/service-resources", T("Compose 容器健康、重啟與資源用量", "Compose health, restarts, and resource usage")),
            new("C", T("執行環境", "Runtime"), "/runtime", T("服務設定、依賴與執行狀態", "Service settings, dependencies, and runtime status")),
            new("W", T("背景工作", "Background jobs"), "/jobs", T("佇列、執行結果與維護", "Queues, results, and maintenance")),
            new("L", T("日誌與診斷", "Logs and diagnostics"), "/logs", T("可搜尋 runtime logs", "Search runtime logs")),
            new("F", T("效能", "Performance"), "/performance", T("受控 performance probes", "Controlled performance probes")),
            new("B", T("資料庫檢視", "Database diagnostics"), "/storage", T("受限 storage diagnostics", "Restricted storage diagnostics")),
            new("T", T("MCP 與 API", "MCP and API"), "/mcp-tools", T("產品介面與工具說明", "Product interfaces and tool reference"))
        ]),
        new(T("設定與帳戶", "Settings and account"), [
            new("Y", T("系統設定", "System settings"), "/settings", T("平台設定與更新頻率", "Platform settings and refresh intervals")),
            new("U", T("偏好", "Preferences"), "/preferences", T("個人顯示與行為", "Personal display and behavior"), RequiresAdmin: false),
            new("N", T("存取權杖", "Access tokens"), "/account/tokens", T("個人 token lifecycle", "Manage personal access tokens"), RequiresAdmin: false),
            new("A", T("個人驗證", "Personal authentication"), "/account/authentication", T("多重要素驗證狀態", "Multifactor authentication status"), RequiresAdmin: false)
        ])
    ];

    private static string T(string zh, string en) => DashboardLanguage.Text(zh, en);

    public static IEnumerable<DashboardNavigationGroup> VisibleGroups(bool isAdmin)
        => Groups.Select(group => new DashboardNavigationGroup(group.Label, group.Items.Where(item => isAdmin || !item.RequiresAdmin).ToArray()))
            .Where(group => group.Items.Count > 0);

    public static IEnumerable<DashboardNavigationGroup> PrimaryGroups(bool isAdmin)
        => VisibleGroups(isAdmin)
            .Select(group => new DashboardNavigationGroup(group.Label, group.Items.Where(item => item.ShowInPrimaryNavigation).ToArray()))
            .Where(group => group.Items.Count > 0);

    public static DashboardNavigationGroup? FindGroup(string href)
        => Groups.FirstOrDefault(group => group.Items.Any(item => IsCurrent(item, href)));

    public static bool IsCurrent(DashboardNavigationItem item, string href)
    {
        var path = href.Split('?', '#')[0].TrimEnd('/');
        return string.Equals(item.Href, path.Length == 0 ? "/" : path, StringComparison.OrdinalIgnoreCase);
    }
}
