using System.Globalization;
using Memory.Dashboard.Services;
using Memory.Domain;

namespace Memory.DashboardTests;

public sealed class GovernanceHumanLabelTests
{
    [Theory]
    [InlineData("zh-Hant")]
    [InlineData("en")]
    public void Every_current_finding_type_has_a_human_label_and_unknown_values_stay_traceable(string language)
    {
        (GovernanceFindingType Type, string Zh, string En)[] cases =
        [
            (GovernanceFindingType.DuplicateCandidate, "重複候選", "Potential duplicate"),
            (GovernanceFindingType.ConflictCandidate, "衝突候選", "Potential conflict"),
            (GovernanceFindingType.StaleSource, "來源過期", "Stale source"),
            (GovernanceFindingType.MissingSource, "來源遺失", "Missing source"),
            (GovernanceFindingType.ReindexRequired, "需要重建索引", "Reindex required"),
            (GovernanceFindingType.StaleMemoryCandidate, "記憶過期候選", "Stale memory candidate"),
            (GovernanceFindingType.SupersededMemoryCandidate, "已被取代的記憶候選", "Superseded memory candidate"),
            (GovernanceFindingType.DuplicateMemoryCandidate, "重複記憶候選", "Potential duplicate memory"),
            (GovernanceFindingType.LowSignalEpisodeCandidate, "低訊號事件記憶候選", "Low-signal episode candidate"),
            (GovernanceFindingType.MisplacedProjectCandidate, "專案歸屬錯置候選", "Potentially misplaced project assignment"),
            (GovernanceFindingType.ObsoleteMemoryCandidate, "過時記憶候選", "Obsolete memory candidate"),
            (GovernanceFindingType.LowValueMemoryCandidate, "低價值記憶候選", "Low-value memory candidate"),
            (GovernanceFindingType.InvalidMemoryCandidate, "無效記憶候選", "Invalid memory candidate"),
            (GovernanceFindingType.MergeMemoryCandidate, "記憶合併候選", "Memory merge candidate"),
            (GovernanceFindingType.ArchiveMemoryCandidate, "記憶封存候選", "Memory archive candidate"),
            (GovernanceFindingType.MoveMemoryCandidate, "記憶移轉候選", "Memory move candidate"),
            (GovernanceFindingType.SharedKnowledgePromotionCandidate, "提升為共用知識候選", "Candidate for shared knowledge promotion"),
            (GovernanceFindingType.SharedKnowledgeDemotionCandidate, "共用知識降級候選", "Candidate for shared knowledge demotion"),
            (GovernanceFindingType.ReplacementChainCandidate, "取代關係鏈候選", "Replacement chain candidate"),
            (GovernanceFindingType.AuthoritativeSourceCandidate, "權威來源候選", "Authoritative source candidate")
        ];

        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            Assert.Equal(Enum.GetValues<GovernanceFindingType>(), cases.Select(row => row.Type));
            foreach (var (type, zh, en) in cases)
            {
                Assert.Equal(language == "en" ? en : zh, DashboardText.Label(type));
            }

            const GovernanceFindingType unknown = (GovernanceFindingType)9001;
            Assert.Equal(unknown.ToString(), DashboardText.Label(unknown));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData("zh-Hant")]
    [InlineData("en")]
    public void Audit_outcomes_only_localize_meanings_of_the_exact_event_and_preserve_unknown_codes(string language)
    {
        const SecurityAuditEventType finding = SecurityAuditEventType.GovernanceFindingGovernanceUpdated;
        const SecurityAuditEventType insight = SecurityAuditEventType.ConversationInsightGovernanceUpdated;
        const SecurityAuditEventType item = SecurityAuditEventType.GovernanceBatchItemProcessed;
        const SecurityAuditEventType batch = SecurityAuditEventType.GovernanceBatchExecutionCompleted;
        (SecurityAuditEventType Event, string Outcome, string Zh, string En)[] cases =
        [
            (finding, "Open", "待處理", "Open"),
            (finding, "Accepted", "已接受", "Accepted"),
            (finding, "Dismissed", "已忽略", "Dismissed"),
            (finding, "Resolved", "已解決", "Resolved"),
            (finding, "Deferred", "已延後", "Deferred"),
            (finding, "RequiresUserDecision", "需要使用者決策", "User decision required"),
            (finding, "HostBlocked", "主機阻擋", "Blocked by host"),
            (insight, "Pending", "等待中", "Pending"),
            (insight, "Promoted", "已提升", "Promoted"),
            (insight, "Skipped", "已略過", "Skipped"),
            (insight, "Failed", "失敗", "Failed"),
            (insight, "Deferred", "已延後", "Deferred"),
            (insight, "RequiresUserDecision", "需要使用者決策", "User decision required"),
            (insight, "HostBlocked", "主機阻擋", "Blocked by host"),
            (insight, "Reopened", "已重新開啟待決", "Reopened for a decision"),
            (insight, "ResolvedSkipped", "已略過並結案", "Skipped and resolved"),
            (insight, "ResolvedRejected", "提案已駁回並結案", "Proposal rejected and resolved"),
            (insight, "ResolvedWithoutDelete", "已結案，未刪除資料", "Resolved without deleting data"),
            (insight, "ResolvedAlreadyArchived", "確認已歸檔並結案", "Resolved based on prior archival"),
            (insight, "ResolvedRejectedProposal", "提案已駁回並結案", "Proposal rejected and resolved"),
            (insight, "ResolvedAppliedProposal", "確認提案已套用並結案", "Resolved based on the applied proposal"),
            (item, "Applied", "已套用", "Applied"),
            (item, "NoOp", "未變更", "No change"),
            (item, "Failed", "失敗", "Failed"),
            (item, "Deferred", "已延後", "Deferred"),
            (item, "RequiresUserDecision", "需要使用者決策", "User decision required"),
            (item, "UnknownResult", "結果不明", "Unknown outcome"),
            (item, "MaturedHardDelete", "保留期已滿並永久刪除", "Permanently deleted after retention period"),
            (batch, "Completed", "已完成", "Completed"),
            (batch, "MutationLimit", "已達異動上限", "Mutation limit reached"),
            (batch, "DurationLimit", "已達執行時間上限", "Time limit reached"),
            (batch, "ScanLimit", "已達掃描上限", "Scan limit reached"),
            (batch, "Cancelled", "已取消", "Cancelled"),
            (batch, "DryRunPreview", "僅預覽", "Dry-run preview"),
            (SecurityAuditEventType.ApiTokenCreated, "BootstrapEnsured", "已確認啟動用服務權杖", "Bootstrap service token confirmed"),
            (SecurityAuditEventType.ProjectWorkItemGovernanceExclusionUpdated, "Excluded", "已排除", "Excluded"),
            (SecurityAuditEventType.ProjectWorkItemGovernanceExclusionUpdated, "Revoked", "已撤銷", "Revoked"),
            (SecurityAuditEventType.TenantUserCreated, "Updated", "已更新", "Updated"),
            (SecurityAuditEventType.ApiTokenAuthenticated, "Succeeded", "成功", "Succeeded")
        ];

        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            foreach (var (eventType, outcome, zh, en) in cases)
            {
                Assert.Equal(language == "en" ? en : zh, DashboardText.AuditOutcome(eventType, outcome));
            }

            foreach (var eventType in new[] { finding, insight, item, batch })
            {
                Assert.Equal("FutureOutcome", DashboardText.AuditOutcome(eventType, "FutureOutcome"));
            }

            Assert.Equal("4", DashboardText.AuditOutcome(finding, "4"));
            Assert.Equal(" Deferred ", DashboardText.AuditOutcome(finding, " Deferred "));
            Assert.Equal("hostblocked", DashboardText.AuditOutcome(insight, "hostblocked"));
            Assert.Equal("Applied, NoOp", DashboardText.AuditOutcome(item, "Applied, NoOp"));
            Assert.Equal("NoOp", DashboardText.AuditOutcome(batch, "NoOp"));
            Assert.Equal("UnknownResult", DashboardText.AuditOutcome(batch, "UnknownResult"));
            Assert.Equal("ResolvedWithoutDelete", DashboardText.AuditOutcome(finding, "ResolvedWithoutDelete"));
            Assert.Equal("MaturedHardDelete", DashboardText.AuditOutcome(batch, "MaturedHardDelete"));
            Assert.Equal("BootstrapEnsured", DashboardText.AuditOutcome(SecurityAuditEventType.ApiTokenAuthenticated, "BootstrapEnsured"));
            Assert.Equal("Deferred", DashboardText.AuditOutcome(SecurityAuditEventType.ApiTokenAuthenticated, "Deferred"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
