using Memory.Application;
using Memory.Domain;

namespace Memory.Dashboard.Services;

public static class DashboardText
{
    private static string T(string zh, string en) => DashboardLanguage.Text(zh, en);

    public static string ValueOrNotAvailable(string? value)
        => string.IsNullOrWhiteSpace(value) ? T("未提供", "Not available") : value;

    public static string Label(SecretKind value) => value switch
    {
        SecretKind.Opaque => T("不透明憑證", "Opaque credential"),
        SecretKind.ApiToken => T("API 權杖", "API token"),
        SecretKind.OAuthCredential => T("OAuth 憑證", "OAuth credential"),
        SecretKind.SshPrivateKeyPkcs8 => T("SSH 私鑰（PKCS#8）", "SSH private key (PKCS#8)"),
        SecretKind.SshCertificateAuthorityReference => T("SSH 憑證授權單位參照", "SSH certificate authority reference"),
        SecretKind.TotpSeed => T("TOTP 種子", "TOTP seed"),
        _ => value.ToString()
    };

    public static string Label(FileOperation value) => value switch
    {
        FileOperation.Metadata => T("讀取中繼資料", "Read metadata"),
        FileOperation.Read => T("讀取檔案", "Read file"),
        FileOperation.Download => T("下載檔案", "Download file"),
        FileOperation.Extract => T("擷取內容", "Extract content"),
        FileOperation.Ocr => T("光學文字辨識", "Optical character recognition"),
        FileOperation.Embed => T("建立向量嵌入", "Create embedding"),
        FileOperation.SearchIndex => T("建立搜尋索引", "Build search index"),
        FileOperation.AutoShare => T("自動共用", "Automatically share"),
        FileOperation.CrossProjectShare => T("跨專案共用", "Share across projects"),
        FileOperation.SecurityRescan => T("重新掃描安全性", "Rescan for security"),
        FileOperation.SecurityRelease => T("解除安全隔離", "Release from security quarantine"),
        FileOperation.Delete => T("刪除檔案", "Delete file"),
        _ => value.ToString()
    };

    public static string AuditEventLabel(SecurityAuditEventType value, string outcome) => value switch
    {
        SecurityAuditEventType.TenantCreated => T("已建立租戶", "Tenant created"),
        SecurityAuditEventType.TenantUserCreated when outcome == "Updated" => T("已更新租戶帳戶", "Tenant account updated"),
        SecurityAuditEventType.TenantUserCreated => T("已建立租戶帳戶", "Tenant account created"),
        SecurityAuditEventType.ProjectGrantUpserted => T("已更新專案授權", "Project grant updated"),
        SecurityAuditEventType.ApiTokenCreated => T("已建立 API 權杖", "API token created"),
        SecurityAuditEventType.ApiTokenUpdated => T("已更新 API 權杖", "API token updated"),
        SecurityAuditEventType.ApiTokenRevoked => T("已撤銷 API 權杖", "API token revoked"),
        SecurityAuditEventType.ApiTokenAuthenticated => T("API 權杖驗證成功", "API token authenticated"),
        SecurityAuditEventType.ApiTokenAuthenticationFailed => T("API 權杖驗證失敗", "API token authentication failed"),
        SecurityAuditEventType.ApiTokenProjectDenied => T("API 權杖無專案權限", "API token denied project access"),
        SecurityAuditEventType.ProjectDisplayNameUpdated => T("已更新專案顯示名稱", "Project display name updated"),
        SecurityAuditEventType.ConversationInsightGovernanceUpdated => T("已更新對話洞察治理", "Conversation insight governance updated"),
        SecurityAuditEventType.GovernanceFindingGovernanceUpdated => T("已更新治理檢查紀錄", "Governance finding updated"),
        SecurityAuditEventType.ProjectWorkItemGovernanceExclusionUpdated => T("已更新待辦的治理排除", "Work item governance exclusion updated"),
        SecurityAuditEventType.GovernanceBatchItemProcessed => T("已處理治理批次項目", "Governance batch item processed"),
        SecurityAuditEventType.GovernanceBatchExecutionCompleted => T("治理批次執行完成", "Governance batch execution completed"),
        SecurityAuditEventType.TenantMemberInvitationIssued => T("已發送成員邀請", "Member invitation issued"),
        SecurityAuditEventType.TenantMemberInvitationRevoked => T("已撤銷成員邀請", "Member invitation revoked"),
        SecurityAuditEventType.TenantMemberInvitationRedeemed => T("已領取成員邀請", "Member invitation redeemed"),
        _ => value.ToString()
    };

    public static string AuditOutcome(SecurityAuditEventType eventType, string value) => eventType switch
    {
        SecurityAuditEventType.GovernanceFindingGovernanceUpdated =>
            TryReadNamedAuditStatus<GovernanceFindingStatus>(value, out var findingStatus) ? Label(findingStatus) : value,
        SecurityAuditEventType.ConversationInsightGovernanceUpdated => value switch
        {
            "Reopened" => T("已重新開啟待決", "Reopened for a decision"),
            "ResolvedSkipped" => T("已略過並結案", "Skipped and resolved"),
            "ResolvedRejected" or "ResolvedRejectedProposal" => T("提案已駁回並結案", "Proposal rejected and resolved"),
            "ResolvedWithoutDelete" => T("已結案，未刪除資料", "Resolved without deleting data"),
            "ResolvedAlreadyArchived" => T("確認已歸檔並結案", "Resolved based on prior archival"),
            "ResolvedAppliedProposal" => T("確認提案已套用並結案", "Resolved based on the applied proposal"),
            _ => TryReadNamedAuditStatus<ConversationPromotionStatus>(value, out var promotionStatus) ? PromotionAuditStatus(promotionStatus) : value
        },
        SecurityAuditEventType.GovernanceBatchItemProcessed when value == "MaturedHardDelete" =>
            T("保留期已滿並永久刪除", "Permanently deleted after retention period"),
        SecurityAuditEventType.GovernanceBatchItemProcessed =>
            TryReadNamedAuditStatus<GovernanceBatchItemDisposition>(value, out var disposition) ? BatchItemAuditStatus(disposition) : value,
        SecurityAuditEventType.GovernanceBatchExecutionCompleted => value switch
        {
            "Completed" => T("已完成", "Completed"),
            "MutationLimit" => T("已達異動上限", "Mutation limit reached"),
            "DurationLimit" => T("已達執行時間上限", "Time limit reached"),
            "ScanLimit" => T("已達掃描上限", "Scan limit reached"),
            "Cancelled" => T("已取消", "Cancelled"),
            "DryRunPreview" => T("僅預覽", "Dry-run preview"),
            _ => value
        },
        SecurityAuditEventType.ApiTokenCreated when value == "BootstrapEnsured" =>
            T("已確認啟動用服務權杖", "Bootstrap service token confirmed"),
        _ => AuditOutcome(value)
    };

    private static bool TryReadNamedAuditStatus<TEnum>(string value, out TEnum result) where TEnum : struct, Enum
        => Enum.TryParse(value, ignoreCase: false, out result)
            && Enum.IsDefined(result)
            && string.Equals(value, result.ToString(), StringComparison.Ordinal);

    private static string PromotionAuditStatus(ConversationPromotionStatus value) => value switch
    {
        ConversationPromotionStatus.Pending => T("等待中", "Pending"),
        ConversationPromotionStatus.Promoted => T("已提升", "Promoted"),
        ConversationPromotionStatus.Skipped => T("已略過", "Skipped"),
        ConversationPromotionStatus.Failed => T("失敗", "Failed"),
        ConversationPromotionStatus.Deferred => T("已延後", "Deferred"),
        ConversationPromotionStatus.RequiresUserDecision => T("需要使用者決策", "User decision required"),
        ConversationPromotionStatus.HostBlocked => T("主機阻擋", "Blocked by host"),
        _ => value.ToString()
    };

    private static string BatchItemAuditStatus(GovernanceBatchItemDisposition value) => value switch
    {
        GovernanceBatchItemDisposition.Applied => T("已套用", "Applied"),
        GovernanceBatchItemDisposition.NoOp => T("未變更", "No change"),
        GovernanceBatchItemDisposition.Failed => T("失敗", "Failed"),
        GovernanceBatchItemDisposition.Deferred => T("已延後", "Deferred"),
        GovernanceBatchItemDisposition.RequiresUserDecision => T("需要使用者決策", "User decision required"),
        GovernanceBatchItemDisposition.UnknownResult => T("結果不明", "Unknown outcome"),
        _ => value.ToString()
    };

    public static string AuditOutcome(string value) => value switch
    {
        "Succeeded" => T("成功", "Succeeded"),
        "Failed" => T("失敗", "Failed"),
        "Updated" => T("已更新", "Updated"),
        "MissingToken" => T("缺少權杖", "Missing token"),
        "InvalidToken" => T("權杖無效", "Invalid token"),
        "TenantInactive" => T("租戶未啟用", "Tenant inactive"),
        "UserInactive" => T("帳戶未啟用", "Account inactive"),
        "TokenRevoked" => T("權杖已撤銷", "Token revoked"),
        "TokenExpired" => T("權杖已到期", "Token expired"),
        "Denied" => T("拒絕", "Denied"),
        "Excluded" => T("已排除", "Excluded"),
        "Revoked" => T("已撤銷", "Revoked"),
        _ => value
    };

    public static string Label(SkillLifecycleStatus value) => value switch
    {
        SkillLifecycleStatus.Draft => T("草稿", "Draft"),
        SkillLifecycleStatus.Published => T("已發布", "Published"),
        SkillLifecycleStatus.Deprecated => T("已淘汰", "Deprecated"),
        SkillLifecycleStatus.Revoked => T("已撤銷", "Revoked"),
        SkillLifecycleStatus.Archived => T("已歸檔", "Archived"),
        _ => value.ToString()
    };

    public static string Label(SkillTrustLevel value) => value switch
    {
        SkillTrustLevel.Unverified => T("未驗證", "Unverified"),
        SkillTrustLevel.SourceVerified => T("來源已驗證", "Source verified"),
        SkillTrustLevel.Signed => T("已簽署", "Signed"),
        SkillTrustLevel.Attested => T("已證明", "Attested"),
        SkillTrustLevel.Trusted => T("受信任", "Trusted"),
        _ => value.ToString()
    };

    public static string Label(SkillRiskLevel value) => value switch
    {
        SkillRiskLevel.Low => T("低", "Low"),
        SkillRiskLevel.Medium => T("中", "Medium"),
        SkillRiskLevel.High => T("高", "High"),
        SkillRiskLevel.Critical => T("嚴重", "Critical"),
        _ => value.ToString()
    };

    public static string Label(SkillSourceDriftStatus value) => value switch
    {
        SkillSourceDriftStatus.InSync => T("一致", "In sync"),
        SkillSourceDriftStatus.Changed => T("已變更", "Changed"),
        SkillSourceDriftStatus.Deleted => T("已刪除", "Deleted"),
        SkillSourceDriftStatus.TrustChanged => T("信任狀態已變更", "Trust changed"),
        SkillSourceDriftStatus.Compromised => T("來源已遭入侵", "Source compromised"),
        _ => value.ToString()
    };

    public static string Label(SkillBindingScope value) => value switch
    {
        SkillBindingScope.Tenant => T("租戶", "Tenant"),
        SkillBindingScope.Project => T("專案", "Project"),
        SkillBindingScope.Repository => T("儲存庫", "Repository"),
        SkillBindingScope.AgentType => T("Agent 類型", "Agent type"),
        SkillBindingScope.Execution => T("執行", "Execution"),
        _ => value.ToString()
    };

    public static string Label(SkillBindingMode value) => value switch
    {
        SkillBindingMode.Recommended => T("建議使用", "Recommended"),
        SkillBindingMode.Auto => T("自動", "Automatic"),
        SkillBindingMode.Required => T("必要", "Required"),
        SkillBindingMode.AllowList => T("允許清單", "Allow list"),
        SkillBindingMode.Disabled => T("已停用", "Disabled"),
        _ => value.ToString()
    };

    public static string Label(SkillSearchGenerationStatus value) => value switch
    {
        SkillSearchGenerationStatus.Building => T("建置中", "Building"),
        SkillSearchGenerationStatus.Validating => T("驗證中", "Validating"),
        SkillSearchGenerationStatus.Active => T("使用中", "Active"),
        SkillSearchGenerationStatus.Failed => T("失敗", "Failed"),
        SkillSearchGenerationStatus.RolledBack => T("已回復", "Rolled back"),
        SkillSearchGenerationStatus.Retired => T("已停用", "Retired"),
        _ => value.ToString()
    };

    public static string Label(SkillResolutionStatus value) => value switch
    {
        SkillResolutionStatus.Searching => T("搜尋中", "Searching"),
        SkillResolutionStatus.NoApplicableSkill => T("無適用技能", "No applicable skill"),
        SkillResolutionStatus.Selected => T("已選取", "Selected"),
        SkillResolutionStatus.RequiresHumanDecision => T("需人工決策", "Requires a decision"),
        SkillResolutionStatus.Cancelled => T("已取消", "Cancelled"),
        SkillResolutionStatus.Completed => T("已完成", "Completed"),
        _ => value.ToString()
    };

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
            MemoryJobType.IngestConversation => T("整理對話檢查點", "Ingest conversation checkpoint"),
            MemoryJobType.PromoteConversationInsights => T("提升對話洞察", "Promote conversation insights"),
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
            "healthy" => T("正常", "Healthy"),
            "ready" => T("正常", "Ready"),
            "running" => T("執行中", "Running"),
            "degraded" => T("降級", "Degraded"),
            "warning" => T("降級", "Warning"),
            "error" => T("異常", "Error"),
            "critical" => T("異常", "Critical"),
            "failed" => T("異常", "Failed"),
            "unhealthy" => T("異常", "Unhealthy"),
            "pending" => T("等待中", "Pending"),
            "completed" => T("已完成", "Completed"),
            "active" => T("啟用", "Active"),
            "archived" => T("封存", "Archived"),
            "suspended" => T("已停用", "Suspended"),
            "disabled" => T("已停用", "Disabled"),
            "exited" => T("已停止", "Exited"),
            "n/a" => T("未提供", "Unavailable"),
            _ => status
        };

    public static string DockerStatus(string status)
        => status.ToLowerInvariant() switch
        {
            "created" => T("已建立", "Created"),
            "starting" => T("啟動中", "Starting"),
            "restarting" => T("重新啟動中", "Restarting"),
            "paused" => T("已暫停", "Paused"),
            "removing" => T("移除中", "Removing"),
            "dead" => T("已失效", "Dead"),
            "none" => T("未設定健康檢查", "No health check"),
            "unknown" => T("未知", "Unknown"),
            "running" or "exited" or "healthy" or "unhealthy" or "n/a" => Status(status),
            _ => status
        };

    public static string Service(string name)
        => name.ToLowerInvariant() switch
        {
            "mcp-server" => T("MCP 伺服器", "MCP server"),
            "postgres" => "PostgreSQL",
            "redis" => "Redis",
            "embedding-service" or "embeddings" => T("向量服務", "Embedding service"),
            "dashboard" => T("主控台", "Dashboard"),
            "worker" => T("背景工作器", "Worker"),
            _ => name
        };

    public static string LogLevel(string level)
        => level.ToLowerInvariant() switch
        {
            "trace" => T("追蹤", "Trace"),
            "debug" => T("偵錯", "Debug"),
            "information" or "info" => T("資訊", "Information"),
            "warning" or "warn" => T("警告", "Warning"),
            "error" => T("錯誤", "Error"),
            "critical" or "fatal" => T("嚴重", "Critical"),
            _ => level
        };

    public static string PerformanceMetric(string name)
        => name switch
        {
            "Chunking" => T("切塊 (Chunking)", "Chunking"),
            "Query Embedding" => T("查詢向量化 (Query Embedding)", "Query Embedding"),
            "Document Embedding" => T("文件向量化 (Document Embedding)", "Document Embedding"),
            "Keyword Search" => T("關鍵字搜尋 (Keyword Search)", "Keyword Search"),
            "Vector Search" => T("向量搜尋 (Vector Search)", "Vector Search"),
            "Hybrid Search" => T("混合搜尋 (Hybrid Search)", "Hybrid Search"),
            _ => name
        };

    public static string Label(SourceKind value)
        => value switch
        {
            SourceKind.LocalRepo => T("本機儲存庫", "Local repository"),
            SourceKind.LocalDocs => T("本機文件", "Local documents"),
            SourceKind.RuntimeLogRule => T("執行日誌規則", "Runtime log rule"),
            SourceKind.GitHubPull => T("GitHub 合併請求（PR）", "GitHub pull request"),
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
            GovernanceFindingType.StaleMemoryCandidate => T("記憶過期候選", "Stale memory candidate"),
            GovernanceFindingType.SupersededMemoryCandidate => T("已被取代的記憶候選", "Superseded memory candidate"),
            GovernanceFindingType.DuplicateMemoryCandidate => T("重複記憶候選", "Potential duplicate memory"),
            GovernanceFindingType.LowSignalEpisodeCandidate => T("低訊號事件記憶候選", "Low-signal episode candidate"),
            GovernanceFindingType.MisplacedProjectCandidate => T("專案歸屬錯置候選", "Potentially misplaced project assignment"),
            GovernanceFindingType.ObsoleteMemoryCandidate => T("過時記憶候選", "Obsolete memory candidate"),
            GovernanceFindingType.LowValueMemoryCandidate => T("低價值記憶候選", "Low-value memory candidate"),
            GovernanceFindingType.InvalidMemoryCandidate => T("無效記憶候選", "Invalid memory candidate"),
            GovernanceFindingType.MergeMemoryCandidate => T("記憶合併候選", "Memory merge candidate"),
            GovernanceFindingType.ArchiveMemoryCandidate => T("記憶封存候選", "Memory archive candidate"),
            GovernanceFindingType.MoveMemoryCandidate => T("記憶移轉候選", "Memory move candidate"),
            GovernanceFindingType.SharedKnowledgePromotionCandidate => T("提升為共用知識候選", "Candidate for shared knowledge promotion"),
            GovernanceFindingType.SharedKnowledgeDemotionCandidate => T("共用知識降級候選", "Candidate for shared knowledge demotion"),
            GovernanceFindingType.ReplacementChainCandidate => T("取代關係鏈候選", "Replacement chain candidate"),
            GovernanceFindingType.AuthoritativeSourceCandidate => T("權威來源候選", "Authoritative source candidate"),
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
            GovernanceFindingStatus.HostBlocked => T("主機阻擋", "Blocked by host"),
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

    public static string Label(MemoryRetentionRecommendedAction value) => value switch
    {
        MemoryRetentionRecommendedAction.Keep => T("保留", "Keep"),
        MemoryRetentionRecommendedAction.Archive => T("封存", "Archive"),
        MemoryRetentionRecommendedAction.Merge => T("合併", "Merge"),
        MemoryRetentionRecommendedAction.Delete => T("刪除", "Delete"),
        MemoryRetentionRecommendedAction.Restore => T("還原", "Restore"),
        MemoryRetentionRecommendedAction.NeedsReview => T("需要審核", "Needs review"),
        _ => value.ToString()
    };
}
