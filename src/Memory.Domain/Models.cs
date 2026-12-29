namespace Memory.Domain;

public enum MemoryScope
{
    User,
    Repo,
    Project,
    Task
}

public enum MemoryType
{
    Fact,
    Decision,
    Episode,
    Artifact,
    Summary,
    Preference
}

public enum UserPreferenceKind
{
    CommunicationStyle,
    EngineeringPrinciple,
    ToolingPreference,
    Constraint,
    AntiPattern
}

public enum MemoryStatus
{
    Active,
    Stale,
    Superseded,
    Archived
}

/// <summary>
/// Durable authority state for status-like memory facts and decisions.
/// <see cref="MemoryStatus"/> remains the legacy lifecycle status for compatibility.
/// </summary>
public enum MemoryAuthorityState
{
    Current,
    Superseded,
    Historical,
    Pending
}

public enum ChunkKind
{
    Document,
    Code,
    Log
}

public enum VectorStatus
{
    Active,
    Superseded,
    Failed
}

public enum MemoryJobType
{
    Reindex,
    Cleanup,
    RefreshSummary,
    IngestConversation,
    PromoteConversationInsights,
    SyncSource,
    AnalyzeGovernance,
    RunEvaluation,
    ExecuteSuggestedAction
}

public enum SourceKind
{
    LocalRepo,
    LocalDocs,
    RuntimeLogRule,
    GitHubPull
}

public enum SourceSyncTrigger
{
    Manual,
    Scheduled,
    Action,
    Recovery
}

public enum SourceSyncStatus
{
    Pending,
    Running,
    Completed,
    Failed
}

public enum GovernanceFindingType
{
    DuplicateCandidate,
    ConflictCandidate,
    StaleSource,
    MissingSource,
    ReindexRequired,
    StaleMemoryCandidate,
    SupersededMemoryCandidate,
    DuplicateMemoryCandidate,
    LowSignalEpisodeCandidate,
    MisplacedProjectCandidate,
    ObsoleteMemoryCandidate,
    LowValueMemoryCandidate,
    InvalidMemoryCandidate,
    MergeMemoryCandidate,
    ArchiveMemoryCandidate,
    MoveMemoryCandidate,
    SharedKnowledgePromotionCandidate,
    SharedKnowledgeDemotionCandidate,
    ReplacementChainCandidate,
    AuthoritativeSourceCandidate
}

public enum GovernanceFindingStatus
{
    Open,
    Accepted,
    Dismissed,
    Resolved,
    Deferred,
    RequiresUserDecision,
    HostBlocked
}

public enum GovernanceFindingDisposition
{
    Deferred,
    RequiresUserDecision,
    HostBlocked
}

public enum EvaluationRunStatus
{
    Pending,
    Running,
    Completed,
    Failed
}

public enum SuggestedActionType
{
    SyncSourceNow,
    ArchiveStaleMemory,
    MergeDuplicateCandidate,
    ReviewConflictCandidate,
    ReindexProject,
    RefreshSharedSummary
}

public enum SuggestedActionStatus
{
    Pending,
    Accepted,
    Dismissed,
    Executed,
    Failed,
    Superseded
}

public enum MemoryJobStatus
{
    Pending,
    Running,
    Completed,
    Failed
}

public enum MaintenanceRunType
{
    RetrievalTelemetryRetention,
    MaintenanceMode,
    VacuumFullReclaim,
    DomainOwnerRepair,
    MemoryDataRetention
}

public enum ProjectWorkItemStatus
{
    Pending,
    InProgress,
    Blocked,
    Completed,
    Cancelled
}

public enum ProjectWorkItemDefinitionState
{
    Discussing,
    Draft,
    ReadyForDevelopment,
    Frozen,
    Superseded,
    // Retained readers must preserve the value in rows, history and receipts.
    InDevelopment = 5
}

public enum MaintenanceRunStatus
{
    Scheduled,
    Draining,
    Running,
    Completed,
    Failed,
    Cancelled
}

public enum ConversationEventType
{
    TurnCompleted,
    SessionCheckpoint,
    Idle,
    ProjectSwitched,
    TaskSwitched
}

public enum ConversationSourceKind
{
    HostEvent,
    AgentSupplemental
}

public enum ConversationInsightType
{
    Fact,
    Decision,
    Artifact,
    Episode,
    PreferenceCandidate
}

public enum ConversationPromotionStatus
{
    Pending,
    Promoted,
    Skipped,
    Failed,
    Deferred,
    RequiresUserDecision,
    HostBlocked
}

public enum ConversationInsightDisposition
{
    Deferred,
    RequiresUserDecision,
    HostBlocked
}

public enum TenantStatus
{
    Active,
    Suspended,
    Archived
}

public enum TenantUserRole
{
    Owner,
    Admin,
    Member
}

public enum TenantUserStatus
{
    Active,
    Disabled,
    Archived
}

public enum SecurityAuditEventType
{
    TenantCreated,
    TenantUserCreated,
    ProjectGrantUpserted,
    ApiTokenCreated,
    ApiTokenUpdated,
    ApiTokenRevoked,
    ApiTokenAuthenticated,
    ApiTokenAuthenticationFailed,
    ApiTokenProjectDenied,
    ProjectDisplayNameUpdated,
    ConversationInsightGovernanceUpdated,
    GovernanceFindingGovernanceUpdated,
    ProjectWorkItemGovernanceExclusionUpdated,
    GovernanceBatchItemProcessed,
    GovernanceBatchExecutionCompleted,
    TenantMemberInvitationIssued,
    TenantMemberInvitationRevoked,
    TenantMemberInvitationRedeemed
}

public enum AgentConnectivityStatus
{
    Unknown,
    Healthy,
    Degraded,
    Unavailable
}

public sealed class InstanceSetting
{
    public string InstanceId { get; set; } = string.Empty;
    public string SettingKey { get; set; } = string.Empty;
    public string ValueJson { get; set; } = "{}";
    public int Revision { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "system";
}

public sealed class AgentConnectivityObservation
{
    public Guid Id { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public string AgentId { get; set; } = string.Empty;
    public string AgentName { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = string.Empty;
    public string BridgeVersion { get; set; } = string.Empty;
    public string EndpointHost { get; set; } = string.Empty;
    public string Transport { get; set; } = "mcp-streamable-http";
    public string McpMethod { get; set; } = string.Empty;
    public string ToolName { get; set; } = string.Empty;
    public int Attempt { get; set; }
    public bool Success { get; set; }
    public int? StatusCode { get; set; }
    public string ErrorKind { get; set; } = string.Empty;
    public double ClientElapsedMs { get; set; }
    public double? ServerElapsedMs { get; set; }
    public double? NetworkOverheadMs { get; set; }
    public bool SessionWasInitialized { get; set; }
    public bool ReconnectAttempted { get; set; }
    public string CorrelationId { get; set; } = string.Empty;
    public string Source { get; set; } = "stdio-bridge";
    public DateTimeOffset ObservedAtUtc { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

public sealed class AgentConnectivitySummary
{
    public DateTimeOffset BucketStartUtc { get; set; }
    public int BucketMinutes { get; set; } = 1;
    public string ProjectId { get; set; } = string.Empty;
    public string AgentId { get; set; } = string.Empty;
    public string EndpointHost { get; set; } = string.Empty;
    public string Transport { get; set; } = "mcp-streamable-http";
    public string McpMethod { get; set; } = string.Empty;
    public string ToolName { get; set; } = string.Empty;
    public int SampleCount { get; set; }
    public int SuccessCount { get; set; }
    public int FailureCount { get; set; }
    public int TimeoutCount { get; set; }
    public int AuthFailureCount { get; set; }
    public int ReconnectCount { get; set; }
    public double AvgClientElapsedMs { get; set; }
    public double P95ClientElapsedMs { get; set; }
    public double MaxClientElapsedMs { get; set; }
    public DateTimeOffset LastObservedAtUtc { get; set; }
    public AgentConnectivityStatus Status { get; set; } = AgentConnectivityStatus.Unknown;
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class Tenant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Slug { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public TenantStatus Status { get; set; } = TenantStatus.Active;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<TenantUser> Users { get; set; } = [];
    public List<TenantProjectGrant> ProjectGrants { get; set; } = [];
    public List<ApiToken> ApiTokens { get; set; } = [];
}

public sealed class TenantUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public TenantUserRole Role { get; set; } = TenantUserRole.Member;
    public TenantUserStatus Status { get; set; } = TenantUserStatus.Active;
    public DateTimeOffset? LastLoginAt { get; set; }
    public DateTimeOffset? PasswordUpdatedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Tenant? Tenant { get; set; }
    public List<ApiToken> ApiTokens { get; set; } = [];
}

public sealed class TenantProjectGrant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string ProjectId { get; set; } = "default";
    public bool CanRead { get; set; } = true;
    public bool CanWrite { get; set; }
    public bool CanManageTokens { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Tenant? Tenant { get; set; }
}

public sealed class ApiToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public string TokenPrefix { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public string TokenLastFour { get; set; } = string.Empty;
    public string[] Scopes { get; set; } = [];
    public string[] AllowedProjectIds { get; set; } = [];
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public string LastUsedIp { get; set; } = string.Empty;
    public string LastUsedUserAgent { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Tenant? Tenant { get; set; }
    public TenantUser? OwnerUser { get; set; }
}

public sealed class SecurityAuditEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? ActorUserId { get; set; }
    public Guid? ApiTokenId { get; set; }
    public SecurityAuditEventType EventType { get; set; }
    public string Outcome { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
    public string DetailsJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class MemoryItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ProjectId { get; set; } = "default";
    public string ExternalKey { get; set; } = string.Empty;
    public MemoryScope Scope { get; set; }
    public MemoryType MemoryType { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string[] Tags { get; set; } = [];
    public string SourceType { get; set; } = string.Empty;
    public string SourceRef { get; set; } = string.Empty;
    public decimal Importance { get; set; }
    public decimal Confidence { get; set; }
    public int Version { get; set; } = 1;
    public MemoryStatus Status { get; set; } = MemoryStatus.Active;
    public MemoryAuthorityState AuthorityState { get; set; } = MemoryAuthorityState.Current;
    /// <summary>References the predecessor replaced by this memory item.</summary>
    public Guid? SupersedesId { get; set; }
    /// <summary>References the successor that replaced this memory item.</summary>
    public Guid? SupersededById { get; set; }
    public DateTimeOffset? ValidFrom { get; set; }
    public DateTimeOffset? ValidUntil { get; set; }
    /// <summary>Optional durable memory item that evidences the successor relationship.</summary>
    public Guid? SuccessorEvidenceId { get; set; }
    /// <summary>Stable external evidence reference retained when evidence is not a memory item.</summary>
    public string SuccessorEvidenceRef { get; set; } = string.Empty;
    public bool IsReadOnly { get; set; }
    public string MetadataJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public MemoryItem? Supersedes { get; set; }
    public MemoryItem? SupersededBy { get; set; }
    public MemoryItem? SuccessorEvidence { get; set; }
    public List<MemoryItemRevision> Revisions { get; set; } = [];
    public List<MemoryItemChunk> Chunks { get; set; } = [];
    public List<MemoryLink> OutgoingLinks { get; set; } = [];
    public List<MemoryLink> IncomingLinks { get; set; } = [];
}

public sealed class MemoryItemRevision
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemoryItemId { get; set; }
    public int Version { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string MetadataJson { get; set; } = "{}";
    public string ChangedBy { get; set; } = "system";
    public DateTimeOffset CreatedAt { get; set; }
    public MemoryItem? MemoryItem { get; set; }
}

public sealed class MemoryItemChunk
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemoryItemId { get; set; }
    public ChunkKind ChunkKind { get; set; }
    public int ChunkIndex { get; set; }
    public string ChunkText { get; set; } = string.Empty;
    public string MetadataJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public MemoryItem? MemoryItem { get; set; }
    public List<MemoryChunkVector> Vectors { get; set; } = [];
}

public sealed class MemoryChunkVector
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ChunkId { get; set; }
    public string ModelKey { get; set; } = string.Empty;
    public int Dimension { get; set; }
    public string Status { get; set; } = VectorStatus.Active.ToString();
    public DateTimeOffset CreatedAt { get; set; }
    public MemoryItemChunk? Chunk { get; set; }
}

public sealed class MemoryLink
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid FromId { get; set; }
    public Guid ToId { get; set; }
    public string LinkType { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public MemoryItem? From { get; set; }
    public MemoryItem? To { get; set; }
}

public sealed class MemoryJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ProjectId { get; set; } = "default";
    public MemoryJobType JobType { get; set; }
    public MemoryJobStatus Status { get; set; } = MemoryJobStatus.Pending;
    public string PayloadJson { get; set; } = "{}";
    public string Error { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class MaintenanceRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public MaintenanceRunType MaintenanceType { get; set; }
    public MaintenanceRunStatus Status { get; set; } = MaintenanceRunStatus.Running;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string TriggeredBy { get; set; } = "system";
    public string PolicyJson { get; set; } = "{}";
    public string ResultJson { get; set; } = "{}";
    public string Error { get; set; } = string.Empty;
}

public sealed class RuntimeLogEntry
{
    public long Id { get; set; }
    public string ProjectId { get; set; } = "default";
    public string ServiceName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Level { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Exception { get; set; } = string.Empty;
    public string TraceId { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class RetrievalEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ProjectId { get; set; } = "default";
    public string Channel { get; set; } = string.Empty;
    public string EntryPoint { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
    public string QueryText { get; set; } = string.Empty;
    public string QueryHash { get; set; } = string.Empty;
    public string QueryMode { get; set; } = string.Empty;
    public string[] IncludedProjectIds { get; set; } = [];
    public bool UseSummaryLayer { get; set; }
    public int Limit { get; set; }
    public bool CacheHit { get; set; }
    public int ResultCount { get; set; }
    public double DurationMs { get; set; }
    public bool Success { get; set; }
    public string Error { get; set; } = string.Empty;
    public string TraceId { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public string MetadataJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public List<RetrievalHit> Hits { get; set; } = [];
}

public sealed class McpToolCallEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ProjectId { get; set; } = "default";
    public string ServiceName { get; set; } = string.Empty;
    public string ToolName { get; set; } = string.Empty;
    public bool Success { get; set; }
    public double DurationMs { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class RetrievalHit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RetrievalEventId { get; set; }
    public int Rank { get; set; }
    public Guid? MemoryId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string MemoryType { get; set; } = string.Empty;
    public string SourceType { get; set; } = string.Empty;
    public string SourceRef { get; set; } = string.Empty;
    public decimal? Score { get; set; }
    public string Excerpt { get; set; } = string.Empty;
    public string ProjectId { get; set; } = "default";
    public DateTimeOffset? CreatedAt { get; set; }
    public RetrievalEvent? RetrievalEvent { get; set; }
}

public sealed class RetrievalTelemetryDailySummary
{
    public DateOnly SummaryDate { get; set; }
    public Guid TenantId { get; set; }
    public Guid OwnerUserId { get; set; }
    public string ProjectId { get; set; } = "default";
    public string Channel { get; set; } = string.Empty;
    public string EntryPoint { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
    public string QueryMode { get; set; } = string.Empty;
    public long RequestCount { get; set; }
    public long SuccessCount { get; set; }
    public long ErrorCount { get; set; }
    public long ZeroResultCount { get; set; }
    public long CacheHitCount { get; set; }
    public long ResultCountSum { get; set; }
    public double DurationMsSum { get; set; }
    public double DurationMsMax { get; set; }
    public double DurationMsP95 { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class RetrievalTelemetryDailyHitSummary
{
    public DateOnly SummaryDate { get; set; }
    public Guid TenantId { get; set; }
    public Guid OwnerUserId { get; set; }
    public string ProjectId { get; set; } = "default";
    public string EntryPoint { get; set; } = string.Empty;
    public Guid MemoryId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string MemoryType { get; set; } = string.Empty;
    public string SourceType { get; set; } = string.Empty;
    public string SourceRef { get; set; } = string.Empty;
    public long HitCount { get; set; }
    public int BestRank { get; set; }
    public decimal? BestScore { get; set; }
    public decimal? AverageScore { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class EmbeddingUsageHourly
{
    public DateTimeOffset BucketStartUtc { get; set; }
    public string ServiceName { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Profile { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
    public string SourceKind { get; set; } = "unknown";
    public int MaxTokens { get; set; }
    public long TotalInputs { get; set; }
    public long TruncatedInputs { get; set; }
    public long TotalTokenCount { get; set; }
    public long TotalTruncatedTokens { get; set; }
    public int MaxTokenCount { get; set; }
    public string HistogramJson { get; set; } = "{}";
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class LogIngestionCheckpoint
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ServiceName { get; set; } = string.Empty;
    public DateTimeOffset LastSeenAt { get; set; }
}

public sealed class SourceConnection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ProjectId { get; set; } = "default";
    public string Name { get; set; } = string.Empty;
    public SourceKind SourceKind { get; set; }
    public bool Enabled { get; set; } = true;
    public string ConfigJson { get; set; } = "{}";
    public string SecretJsonProtected { get; set; } = string.Empty;
    public long Revision { get; set; } = 1;
    public string LastCursor { get; set; } = string.Empty;
    public DateTimeOffset? LastSuccessfulSyncAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<SourceSyncRun> SyncRuns { get; set; } = [];
}

public sealed class SourceSyncRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SourceConnectionId { get; set; }
    public string ProjectId { get; set; } = "default";
    public SourceSyncTrigger Trigger { get; set; } = SourceSyncTrigger.Manual;
    public SourceSyncStatus Status { get; set; } = SourceSyncStatus.Pending;
    public int ScannedCount { get; set; }
    public int UpsertedCount { get; set; }
    public int ArchivedCount { get; set; }
    public int ErrorCount { get; set; }
    public string CursorBefore { get; set; } = string.Empty;
    public string CursorAfter { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public SourceConnection? SourceConnection { get; set; }
}

public sealed class GovernanceFinding
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ProjectId { get; set; } = "default";
    public Guid? SourceConnectionId { get; set; }
    public Guid? PrimaryMemoryId { get; set; }
    public Guid? SecondaryMemoryId { get; set; }
    public GovernanceFindingType Type { get; set; }
    public GovernanceFindingStatus Status { get; set; } = GovernanceFindingStatus.Open;
    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string DetailsJson { get; set; } = "{}";
    public string DedupKey { get; set; } = string.Empty;
    public string GovernanceReason { get; set; } = string.Empty;
    public string GovernanceRunId { get; set; } = string.Empty;
    public string GovernanceActor { get; set; } = string.Empty;
    public int GovernanceRetryCount { get; set; }
    public DateTimeOffset? GovernanceUpdatedAt { get; set; }
    public string GovernanceEvidenceFingerprint { get; set; } = string.Empty;
    public string GovernancePolicyVersion { get; set; } = string.Empty;
    public DateTimeOffset? GovernanceBlockedAt { get; set; }
    public DateTimeOffset? GovernanceLastReevaluatedAt { get; set; }
    public DateTimeOffset? GovernanceLastEvidenceChangedAt { get; set; }
    public string GovernanceBlockingLayer { get; set; } = string.Empty;
    public string GovernanceReasonClass { get; set; } = string.Empty;
    public string GovernanceRelatedTool { get; set; } = string.Empty;
    public bool GovernanceEvidenceChangedSinceBlock { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class EvaluationSuite
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ProjectId { get; set; } = "default";
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<EvaluationCase> Cases { get; set; } = [];
    public List<EvaluationRun> Runs { get; set; } = [];
}

public sealed class EvaluationCase
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SuiteId { get; set; }
    public string ProjectId { get; set; } = "default";
    public string ScenarioLabel { get; set; } = string.Empty;
    public string Query { get; set; } = string.Empty;
    public string[] ExpectedMemoryIds { get; set; } = [];
    public string[] ExpectedExternalKeys { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public EvaluationSuite? Suite { get; set; }
    public List<EvaluationRunItem> RunItems { get; set; } = [];
}

public sealed class EvaluationRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SuiteId { get; set; }
    public string ProjectId { get; set; } = "default";
    public EvaluationRunStatus Status { get; set; } = EvaluationRunStatus.Pending;
    public string EmbeddingProfile { get; set; } = string.Empty;
    public string QueryMode { get; set; } = string.Empty;
    public bool UseSummaryLayer { get; set; }
    public int TopK { get; set; } = 5;
    public decimal HitRate { get; set; }
    public decimal RecallAtK { get; set; }
    public decimal MeanReciprocalRank { get; set; }
    public double AverageLatencyMs { get; set; }
    public string Error { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public EvaluationSuite? Suite { get; set; }
    public List<EvaluationRunItem> Items { get; set; } = [];
}

public sealed class EvaluationRunItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunId { get; set; }
    public Guid CaseId { get; set; }
    public string Query { get; set; } = string.Empty;
    public string ScenarioLabel { get; set; } = string.Empty;
    public string[] ExpectedMemoryIds { get; set; } = [];
    public string[] ExpectedExternalKeys { get; set; } = [];
    public string[] HitMemoryIds { get; set; } = [];
    public string[] HitExternalKeys { get; set; } = [];
    public bool HitAtK { get; set; }
    public decimal RecallAtK { get; set; }
    public decimal ReciprocalRank { get; set; }
    public double LatencyMs { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public EvaluationRun? Run { get; set; }
    public EvaluationCase? Case { get; set; }
}

public sealed class SuggestedAction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ProjectId { get; set; } = "default";
    public SuggestedActionType Type { get; set; }
    public SuggestedActionStatus Status { get; set; } = SuggestedActionStatus.Pending;
    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public string DedupKey { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ExecutedAt { get; set; }
}

public sealed class ConversationSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ConversationId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = "default";
    public string ProjectName { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string SourceSystem { get; set; } = string.Empty;
    public string Status { get; set; } = "Active";
    public string LastTurnId { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset LastCheckpointAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<ConversationCheckpoint> Checkpoints { get; set; } = [];
    public List<ConversationInsight> Insights { get; set; } = [];
}

public sealed class ConversationCheckpoint
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ConversationId { get; set; } = string.Empty;
    public string TurnId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = "default";
    public string ProjectName { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string SourceSystem { get; set; } = string.Empty;
    public ConversationEventType EventType { get; set; }
    public ConversationSourceKind SourceKind { get; set; }
    public string SourceRef { get; set; } = string.Empty;
    public string UserMessageSummary { get; set; } = string.Empty;
    public string AgentMessageSummary { get; set; } = string.Empty;
    public string ToolCallsJson { get; set; } = "[]";
    public string SessionSummary { get; set; } = string.Empty;
    public string ShortExcerpt { get; set; } = string.Empty;
    public string DedupKey { get; set; } = string.Empty;
    public string MetadataJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public ConversationSession? Session { get; set; }
    public List<ConversationInsight> Insights { get; set; } = [];
}

public sealed class ConversationInsight
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public Guid CheckpointId { get; set; }
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ConversationId { get; set; } = string.Empty;
    public string TurnId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = "default";
    public string ProjectName { get; set; } = string.Empty;
    public string TaskId { get; set; } = string.Empty;
    public string SourceSystem { get; set; } = string.Empty;
    public ConversationSourceKind SourceKind { get; set; }
    public ConversationInsightType InsightType { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string SourceRef { get; set; } = string.Empty;
    public string[] Tags { get; set; } = [];
    public decimal Importance { get; set; }
    public decimal Confidence { get; set; }
    public string DedupKey { get; set; } = string.Empty;
    public ConversationPromotionStatus PromotionStatus { get; set; } = ConversationPromotionStatus.Pending;
    public Guid? PromotedMemoryId { get; set; }
    public string Error { get; set; } = string.Empty;
    public string GovernanceReason { get; set; } = string.Empty;
    public string GovernanceRunId { get; set; } = string.Empty;
    public int GovernanceRetryCount { get; set; }
    public DateTimeOffset? GovernanceUpdatedAt { get; set; }
    public string GovernanceEvidenceFingerprint { get; set; } = string.Empty;
    public string GovernancePolicyVersion { get; set; } = string.Empty;
    public DateTimeOffset? GovernanceBlockedAt { get; set; }
    public DateTimeOffset? GovernanceLastReevaluatedAt { get; set; }
    public DateTimeOffset? GovernanceLastEvidenceChangedAt { get; set; }
    public string GovernanceBlockingLayer { get; set; } = string.Empty;
    public string GovernanceReasonClass { get; set; } = string.Empty;
    public string GovernanceRelatedTool { get; set; } = string.Empty;
    public bool GovernanceEvidenceChangedSinceBlock { get; set; }
    public string MetadataJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public ConversationSession? Session { get; set; }
    public ConversationCheckpoint? Checkpoint { get; set; }
}

public sealed class KnowledgeGovernanceSnapshot
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid OwnerUserId { get; set; }
    public string GovernanceRunId { get; set; } = string.Empty;
    public bool IsReReview { get; set; }
    public int Generation { get; set; }
    public string ProjectSetHash { get; set; } = string.Empty;
    public string ProjectIdsJson { get; set; } = "[]";
    public string ResultJson { get; set; } = "{}";
    public int TotalCount { get; set; }
    public int ScannedCount { get; set; }
    public bool CoverageComplete { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
}

public sealed class GovernanceBatchRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid OwnerUserId { get; set; }
    public string GovernanceRunId { get; set; } = string.Empty;
    public string SnapshotToken { get; set; } = string.Empty;
    public string ProjectSetHash { get; set; } = string.Empty;
    public string ProjectIdsJson { get; set; } = "[]";
    public string PlanJson { get; set; } = "[]";
    public string LastCursor { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<GovernanceBatchExecution> Executions { get; set; } = [];
}

public sealed class GovernanceBatchExecution
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid GovernanceBatchRunId { get; set; }
    public string RequestHash { get; set; } = string.Empty;
    public string RequestJson { get; set; } = "{}";
    public string CursorBefore { get; set; } = string.Empty;
    public string CursorAfter { get; set; } = string.Empty;
    public string Status { get; set; } = "Running";
    public string ResultJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public GovernanceBatchRun? Run { get; set; }
}

public sealed class MemoryRetentionState
{
    public Guid ResourceId { get; set; }
    public Guid TenantId { get; set; }
    public Guid OwnerUserId { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public string ResourceType { get; set; } = nameof(MemoryItem);
    public string Classification { get; set; } = string.Empty;
    public string PolicyKind { get; set; } = string.Empty;
    public string PolicyVersion { get; set; } = string.Empty;
    public int GracePeriodDays { get; set; }
    public string LifecycleStatus { get; set; } = "Candidate";
    public DateTimeOffset? QuarantinedAt { get; set; }
    public DateTimeOffset? DeleteEligibleAt { get; set; }
    public DateTimeOffset? LastRevalidatedAt { get; set; }
    public string EvidenceFingerprint { get; set; } = string.Empty;
    public string ReasonCodesJson { get; set; } = "[]";
    public string BlockedReasonsJson { get; set; } = "[]";
    public Guid? ReplacementResourceId { get; set; }
    public string GovernanceRunId { get; set; } = string.Empty;
    public string ClaimToken { get; set; } = string.Empty;
    public DateTimeOffset? ClaimedAt { get; set; }
    public int ClaimAttemptCount { get; set; }
    public string ClaimLastError { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ResourceTombstone
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ResourceId { get; set; }
    public string ResourceType { get; set; } = nameof(MemoryItem);
    public Guid TenantId { get; set; }
    public Guid OwnerUserId { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;
    public string Classification { get; set; } = string.Empty;
    public DateTimeOffset ArchivedAt { get; set; }
    public DateTimeOffset DeletedAt { get; set; }
    public string RetentionPolicyVersion { get; set; } = string.Empty;
    public string ReasonCodesJson { get; set; } = "[]";
    public Guid? ReplacementResourceId { get; set; }
    public string GovernanceRunId { get; set; } = string.Empty;
    public Guid AuditId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class GovernanceRunReceipt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public long EventSequence { get; set; }
    public Guid TenantId { get; set; }
    public Guid OwnerUserId { get; set; }
    public string GovernanceRunId { get; set; } = string.Empty;
    public string EventKey { get; set; } = string.Empty;
    public string Actor { get; set; } = string.Empty;
    public string ExecutionMode { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
    public string ToolContractVersion { get; set; } = string.Empty;
    public string SchemaHash { get; set; } = string.Empty;
    public string PublishedCatalogVersion { get; set; } = string.Empty;
    public string RuntimeEvidenceVersion { get; set; } = string.Empty;
    public string RuntimeServiceName { get; set; } = string.Empty;
    public string RuntimeBuildVersion { get; set; } = string.Empty;
    public DateTimeOffset? RuntimeBuildTimestampUtc { get; set; }
    public string RuntimeDerivedIdentity { get; set; } = string.Empty;
    public string RuntimeIdentityHash { get; set; } = string.Empty;
    public string InitialSnapshotToken { get; set; } = string.Empty;
    public string FinalSnapshotToken { get; set; } = string.Empty;
    public bool CoverageComplete { get; set; }
    public string AcceptanceEvidenceVersion { get; set; } = string.Empty;
    public int? AuthorizedDurableMemoryCount { get; set; }
    public int? CoveredDurableMemoryCount { get; set; }
    public int? ScannedDurableMemoryCount { get; set; }
    public int? TotalDurableMemoryCount { get; set; }
    public int? SharedScopeOccurrences { get; set; }
    public int? UserScopeOccurrences { get; set; }
    public bool? UserScopeHandledSeparately { get; set; }
    public bool? CountInvariantSatisfied { get; set; }
    public int InitialGovernanceActionable { get; set; }
    public int FinalGovernanceActionable { get; set; }
    public int CandidateCount { get; set; }
    public int ExecutionActionableCount { get; set; }
    public int GovernedExceptionCount { get; set; }
    public int Applied { get; set; }
    public int Failed { get; set; }
    public int Deferred { get; set; }
    public int RequiresUserDecision { get; set; }
    public int HostBlocked { get; set; }
    public int ExceptionNew { get; set; }
    public int ExceptionResolved { get; set; }
    public int ExceptionUnchanged { get; set; }
    public int ExceptionEscalated { get; set; }
    public string GovernedExceptionStatesJson { get; set; } = "[]";
    public int Quarantined { get; set; }
    public int DeleteEligible { get; set; }
    public int DeleteMatured { get; set; }
    public int AutoDeleted { get; set; }
    public int DeleteCancelled { get; set; }
    public int Tombstoned { get; set; }
    public int SemanticAutoResolved { get; set; }
    public int BusinessWorkItemActionable { get; set; }
    public string SkillCoverageJson { get; set; } = "{}";
    public string SkillSignalCountsJson { get; set; } = "{}";
    public string FinalConvergenceStatus { get; set; } = string.Empty;
    public string StoppedReason { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public bool LatestBatchReceived { get; set; }
    public string RequestIdentityHash { get; set; } = string.Empty;
    public string RequestHash { get; set; } = string.Empty;
    public string FailurePhase { get; set; } = string.Empty;
    public string AuditIdsJson { get; set; } = "[]";
    public string ProjectIdsJson { get; set; } = "[]";
    public bool IsReplay { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Durable, server-derived projection used by the scheduled-governance
/// reliability read model. One canonical row is kept per governance run;
/// replay receipt ids are retained separately so repeated read-back is
/// idempotent without changing the immutable receipt history.
/// </summary>
public sealed class ScheduledGovernanceReliabilityRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid OwnerUserId { get; set; }
    public string GovernanceRunId { get; set; } = string.Empty;
    public Guid ReceiptId { get; set; }
    public long? ReceiptEventSequence { get; set; }
    public string ExecutionMode { get; set; } = string.Empty;
    public bool IsReplay { get; set; }
    public int ReplayProjectionCount { get; set; }
    public string ReplayReceiptIdsJson { get; set; } = "[]";
    public DateTimeOffset ObservedAtUtc { get; set; }
    public DateTimeOffset? ExpectedAtUtc { get; set; }
    public long? SignedDriftTicks { get; set; }
    public long? AbsoluteDriftTicks { get; set; }
    public bool? DriftWithinTolerance { get; set; }
    public bool CountedTowardGate { get; set; }
    public bool Qualifies { get; set; }
    public bool IsIgnored { get; set; }
    public bool IsFailed { get; set; }
    public string NaturalOriginStatus { get; set; } = "Unattested";
    public bool PlatformSignedNaturalOriginAttested { get; set; }
    public string EvidenceBoundary { get; set; } = string.Empty;
    public string ReasonsJson { get; set; } = "[]";
    public string ProjectionJson { get; set; } = "{}";
    public string IntendedTimeZoneId { get; set; } = string.Empty;
    public string SchedulerTimeZoneId { get; set; } = string.Empty;
    public long CadenceTicks { get; set; }
    public string IntendedLocalRunTimesJson { get; set; } = "[]";
    public string SchedulerLocalRunTimesJson { get; set; } = "[]";
    public string CompensationDescription { get; set; } = string.Empty;
    public string? ResetReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ProjectHierarchy
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ParentProjectId { get; set; } = string.Empty;
    public string ChildProjectId { get; set; } = string.Empty;
    public string Dimension { get; set; } = "discussion";
    public bool AuthorizationInheritable { get; set; }
    public long Revision { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class DiscussionThread
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string HostProjectId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = "Open";
    public DateTimeOffset? ArchivedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<DiscussionParticipant> Participants { get; set; } = [];
    public List<DiscussionMessage> Messages { get; set; } = [];
}

public sealed class DiscussionParticipant
{
    public Guid ThreadId { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public DateTimeOffset LastReadAt { get; set; }
    public DiscussionThread? Thread { get; set; }
}

public sealed class DiscussionMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ThreadId { get; set; }
    public string SenderProjectId { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DiscussionThread? Thread { get; set; }
}

public sealed class ProjectWorkItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public long Revision { get; set; } = 1;
    public Guid? TenantId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string[] Tags { get; set; } = [];
    public ProjectWorkItemStatus Status { get; set; } = ProjectWorkItemStatus.Pending;
    public ProjectWorkItemDefinitionState DefinitionState { get; set; } = ProjectWorkItemDefinitionState.Draft;
    public int Priority { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public string GovernanceExclusionsJson { get; set; } = "[]";
    public ICollection<ProjectWorkItemChecklistItem> ChecklistItems { get; set; } = [];
}

public sealed class ProjectWorkItemChecklistItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkItemId { get; set; }
    public string Content { get; set; } = string.Empty;
    public bool IsCompleted { get; set; }
    public int SortOrder { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public ProjectWorkItem? WorkItem { get; set; }
}
