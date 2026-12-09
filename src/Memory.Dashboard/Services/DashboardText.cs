using Memory.Domain;

namespace Memory.Dashboard.Services;

public static class DashboardText
{
    private static string T(string zh, string en) => DashboardLanguage.Text(zh, en);

    public static string Label(MemoryScope value)
        => value switch
        {
            MemoryScope.User => T("使用者", "User"),
            MemoryScope.Repo => T("儲存庫", "Repository"),
            MemoryScope.Project => T("專案", "Project"),
            MemoryScope.Task => T("任務", "Task"),
            _ => value.ToString()
        };

    public static string Label(MemoryType value)
        => value switch
        {
            MemoryType.Fact => T("事實", "Fact"),
            MemoryType.Decision => T("決策", "Decision"),
            MemoryType.Episode => T("事件", "Episode"),
            MemoryType.Artifact => T("產物", "Artifact"),
            MemoryType.Summary => T("摘要", "Summary"),
            MemoryType.Preference => T("偏好", "Preference"),
            _ => value.ToString()
        };

    public static string Label(MemoryStatus value)
        => value switch
        {
            MemoryStatus.Active => T("啟用", "Active"),
            MemoryStatus.Stale => T("過期", "Stale"),
            MemoryStatus.Superseded => T("已取代", "Superseded"),
            MemoryStatus.Archived => T("封存", "Archived"),
            _ => value.ToString()
        };

    public static string Label(UserPreferenceKind value)
        => value switch
        {
            UserPreferenceKind.CommunicationStyle => T("溝通風格", "Communication style"),
            UserPreferenceKind.EngineeringPrinciple => T("工程原則", "Engineering principle"),
            UserPreferenceKind.ToolingPreference => T("工具偏好", "Tooling preference"),
            UserPreferenceKind.Constraint => T("限制條件", "Constraint"),
            UserPreferenceKind.AntiPattern => T("反模式", "Anti-pattern"),
            _ => value.ToString()
        };

    public static string Label(MemoryJobType value)
        => value switch
        {
            MemoryJobType.Reindex => T("重新索引", "Reindex"),
            MemoryJobType.Cleanup => T("清理", "Cleanup"),
            MemoryJobType.RefreshSummary => T("重建共用綜合層", "Refresh shared summary"),
            MemoryJobType.IngestConversation => T("整理對話 checkpoint", "Ingest conversation checkpoint"),
            MemoryJobType.PromoteConversationInsights => T("提升對話 insights", "Promote conversation insights"),
            MemoryJobType.SyncSource => T("同步來源", "Sync source"),
            MemoryJobType.AnalyzeGovernance => T("分析治理檢查", "Analyze governance"),
            MemoryJobType.RunEvaluation => T("執行評測", "Run evaluation"),
            MemoryJobType.ExecuteSuggestedAction => T("執行建議", "Run recommendation"),
            _ => value.ToString()
        };

    public static string Label(MemoryJobStatus value)
        => value switch
        {
            MemoryJobStatus.Pending => T("等待中", "Pending"),
            MemoryJobStatus.Running => T("執行中", "Running"),
            MemoryJobStatus.Completed => T("已完成", "Completed"),
            MemoryJobStatus.Failed => T("失敗", "Failed"),
            _ => value.ToString()
        };

    public static string Label(ChunkKind value)
        => value switch
        {
            ChunkKind.Document => T("文件", "Document"),
            ChunkKind.Code => T("程式碼", "Code"),
            ChunkKind.Log => T("日誌", "Log"),
            _ => value.ToString()
        };

    public static string Status(string status)
        => status.ToLowerInvariant() switch
        {
            "healthy" or "ready" => "正常",
            "running" => "執行中",
            "degraded" or "warning" => "降級",
            "error" or "critical" or "failed" or "unhealthy" => "異常",
            "pending" => "等待中",
            "completed" => "已完成",
            "active" => "啟用",
            "archived" => "封存",
            "exited" => "已停止",
            "n/a" => "未提供",
            _ => status
        };

    public static string Service(string name)
        => name.ToLowerInvariant() switch
        {
            "mcp-server" => "MCP 伺服器",
            "postgres" => "PostgreSQL",
            "redis" => "Redis",
            "embedding-service" or "embeddings" => "向量服務",
            "dashboard" => "主控台",
            "worker" => "背景工作器",
            _ => name
        };

    public static string LogLevel(string level)
        => level.ToLowerInvariant() switch
        {
            "trace" => "追蹤",
            "debug" => "偵錯",
            "information" or "info" => "資訊",
            "warning" or "warn" => "警告",
            "error" => "錯誤",
            "critical" or "fatal" => "嚴重",
            _ => level
        };

    public static string PerformanceMetric(string name)
        => name switch
        {
            "Chunking" => "切塊 (Chunking)",
            "Query Embedding" => "查詢向量化 (Query Embedding)",
            "Document Embedding" => "文件向量化 (Document Embedding)",
            "Keyword Search" => "關鍵字搜尋 (Keyword Search)",
            "Vector Search" => "向量搜尋 (Vector Search)",
            "Hybrid Search" => "混合搜尋 (Hybrid Search)",
            _ => name
        };

    public static string PreferenceTag(string tag)
        => tag switch
        {
            "user-preference" => "使用者偏好",
            nameof(UserPreferenceKind.CommunicationStyle) => T("溝通風格", "Communication style"),
            nameof(UserPreferenceKind.EngineeringPrinciple) => T("工程原則", "Engineering principle"),
            nameof(UserPreferenceKind.ToolingPreference) => T("工具偏好", "Tooling preference"),
            nameof(UserPreferenceKind.Constraint) => T("限制條件", "Constraint"),
            nameof(UserPreferenceKind.AntiPattern) => T("反模式", "Anti-pattern"),
            _ => tag
        };

    public static string Label(SourceKind value)
        => value switch
        {
            SourceKind.LocalRepo => T("本機 Repo", "Local repository"),
            SourceKind.LocalDocs => T("本機文件", "Local documents"),
            SourceKind.RuntimeLogRule => T("Runtime Log Rule", "Runtime log rule"),
            SourceKind.GitHubPull => T("GitHub Pull", "GitHub pull request"),
            _ => value.ToString()
        };

    public static string Label(SourceSyncStatus value)
        => value switch
        {
            SourceSyncStatus.Pending => T("等待中", "Pending"),
            SourceSyncStatus.Running => T("同步中", "Syncing"),
            SourceSyncStatus.Completed => T("已完成", "Completed"),
            SourceSyncStatus.Failed => T("失敗", "Failed"),
            _ => value.ToString()
        };

    public static string Label(GovernanceFindingType value)
        => value switch
        {
            GovernanceFindingType.DuplicateCandidate => T("重複候選", "Potential duplicate"),
            GovernanceFindingType.ConflictCandidate => T("衝突候選", "Potential conflict"),
            GovernanceFindingType.StaleSource => T("來源過期", "Stale source"),
            GovernanceFindingType.MissingSource => T("來源遺失", "Missing source"),
            GovernanceFindingType.ReindexRequired => T("需要重建索引", "Reindex required"),
            _ => value.ToString()
        };

    public static string Label(GovernanceFindingStatus value)
        => value switch
        {
            GovernanceFindingStatus.Open => T("待處理", "Open"),
            GovernanceFindingStatus.Accepted => T("已接受", "Accepted"),
            GovernanceFindingStatus.Dismissed => T("已忽略", "Dismissed"),
            GovernanceFindingStatus.Resolved => T("已解決", "Resolved"),
            GovernanceFindingStatus.Deferred => T("已延後", "Deferred"),
            GovernanceFindingStatus.RequiresUserDecision => T("需要使用者決策", "User decision required"),
            GovernanceFindingStatus.HostBlocked => T("Host 阻擋", "Blocked by host"),
            _ => value.ToString()
        };

    public static string Label(SuggestedActionType value)
        => value switch
        {
            SuggestedActionType.SyncSourceNow => T("立即同步來源", "Sync source now"),
            SuggestedActionType.ArchiveStaleMemory => T("封存過期記憶", "Archive stale memory"),
            SuggestedActionType.MergeDuplicateCandidate => T("處理重複候選", "Review potential duplicate"),
            SuggestedActionType.ReviewConflictCandidate => T("檢閱衝突候選", "Review potential conflict"),
            SuggestedActionType.ReindexProject => T("重新索引專案", "Reindex project"),
            SuggestedActionType.RefreshSharedSummary => T("更新綜合層", "Refresh shared summary"),
            _ => value.ToString()
        };

    public static string Label(SuggestedActionStatus value)
        => value switch
        {
            SuggestedActionStatus.Pending => T("待處理", "Pending"),
            SuggestedActionStatus.Accepted => T("已接受", "Accepted"),
            SuggestedActionStatus.Dismissed => T("已忽略", "Dismissed"),
            SuggestedActionStatus.Executed => T("已執行", "Executed"),
            SuggestedActionStatus.Superseded => T("已取代", "Superseded"),
            SuggestedActionStatus.Failed => T("失敗", "Failed"),
            _ => value.ToString()
        };
    public static string Label(MaintenanceRunStatus value) => value switch
    {
        MaintenanceRunStatus.Scheduled => T("已排程", "Scheduled"),
        MaintenanceRunStatus.Draining => T("正在排空", "Draining"),
        MaintenanceRunStatus.Running => T("執行中", "Running"),
        MaintenanceRunStatus.Completed => T("已完成", "Completed"),
        MaintenanceRunStatus.Failed => T("失敗", "Failed"),
        MaintenanceRunStatus.Cancelled => T("已取消", "Cancelled"),
        _ => value.ToString()
    };
}
