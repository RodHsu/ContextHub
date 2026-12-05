using Memory.Domain;

namespace Memory.Application;

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount);

public sealed record DashboardServiceHealthResult(
    string Name,
    string Status,
    string Description);

public sealed record DashboardOverviewMetricResult(
    string Key,
    string Label,
    long Value,
    string Unit,
    string CountingScope = "OperationalMetric",
    string Definition = "");

public sealed record DashboardMemoryInventoryCompositionResult(
    string MetricKey,
    string CountingScope,
    long TotalMemoryItemRows,
    long OwnedMemoryItemRows,
    long LegacyOwnerlessMemoryItemRows,
    long DefaultProjectRows,
    long SharedProjectRows,
    long UserProjectRows,
    long RegularProjectRows,
    IReadOnlyDictionary<string, long> ScopeCounts,
    IReadOnlyDictionary<string, long> MemoryTypeCounts,
    IReadOnlyDictionary<string, long> StatusCounts,
    long SystemProjectInformationRows,
    long ArtifactExchangeRows,
    long TombstoneRows,
    long RevisionRows,
    long ChunkRows,
    long VectorRows,
    long ConversationInsightRows)
{
    public bool ProjectPartitionInvariantSatisfied =>
        TotalMemoryItemRows == DefaultProjectRows + SharedProjectRows + UserProjectRows + RegularProjectRows;

    public bool OwnershipInvariantSatisfied =>
        TotalMemoryItemRows == OwnedMemoryItemRows + LegacyOwnerlessMemoryItemRows;
}

public sealed record DashboardSnapshotSectionStatusResult(
    string Key,
    string Label,
    DateTimeOffset CapturedAtUtc,
    int RefreshIntervalSeconds,
    bool IsStale,
    string LastError,
    string Warning);

public sealed record DashboardPageSnapshotStatusResult(
    DateTimeOffset SnapshotAtUtc,
    bool IsStale,
    string Warning,
    IReadOnlyList<DashboardSnapshotSectionStatusResult> Sections);

public sealed record RequestTrafficSampleResult(
    DateTimeOffset TimestampUtc,
    int InboundRequests,
    int OutboundRequests);

public sealed record DockerHostSummaryResult(
    string HostName,
    string ServerVersion,
    string OperatingSystem,
    string KernelVersion,
    int CpuCount,
    long TotalMemoryBytes,
    long EstimatedAvailableMemoryBytes,
    long ActiveContainerCount,
    long ImageCount,
    long VolumeCount,
    DateTimeOffset CapturedAtUtc);

public sealed record DockerContainerMetricResult(
    string Name,
    string Service,
    string Image,
    string State,
    string Health,
    int RestartCount,
    double CpuPercent,
    long MemoryUsageBytes,
    long MemoryLimitBytes,
    long NetworkRxBytes,
    long NetworkTxBytes,
    long DiskReadBytes,
    long DiskWriteBytes);

public sealed record DockerVolumeSummaryResult(
    string Name,
    string Driver,
    long SizeBytes,
    string Mountpoint);

public sealed record DashboardDockerHostResult(
    string Status,
    string Error,
    DockerHostSummaryResult Host);

public sealed record DashboardDependencyResourcesResult(
    string Status,
    string Error,
    IReadOnlyList<DockerContainerMetricResult> Containers,
    IReadOnlyList<DockerVolumeSummaryResult> Volumes);

public sealed record DashboardResourceSampleResult(
    DateTimeOffset TimestampUtc,
    double CpuPercent,
    double MemoryPercent,
    long MemoryUsageBytes,
    double NetworkRxBytesPerSecond,
    double NetworkTxBytesPerSecond,
    double DiskReadBytesPerSecond,
    double DiskWriteBytesPerSecond,
    int InboundRequests,
    int OutboundRequests);

public sealed record DashboardOverviewResult(
    string Namespace,
    string BuildVersion,
    DateTimeOffset BuildTimestampUtc,
    string EmbeddingProfile,
    string ModelKey,
    int Dimensions,
    int MaxTokens,
    long CacheVersion,
    IReadOnlyList<DashboardServiceHealthResult> Services,
    IReadOnlyList<DashboardOverviewMetricResult> Metrics,
    IReadOnlyList<RequestTrafficSampleResult> RequestTraffic,
    IReadOnlyList<JobListItemResult> ActiveJobs,
    IReadOnlyList<LogEntryResult> RecentErrors,
    DateTimeOffset SnapshotAtUtc,
    DashboardPageSnapshotStatusResult? SnapshotStatus = null,
    DashboardDockerHostResult? DockerHost = null,
    DashboardDependencyResourcesResult? DependencyResources = null,
    IReadOnlyList<DashboardResourceSampleResult>? ResourceSamples = null,
    DashboardEvaluationSummaryResult? EvaluationSummary = null,
    DashboardContextSavingsResult? ContextSavings = null,
    DashboardDiscussionActivityResult? DiscussionActivity = null,
    DashboardMemoryInventoryCompositionResult? MemoryInventory = null);

public sealed record DashboardDiscussionActivityResult(
    long ThreadCount,
    long OpenThreadCount,
    long RecentMessageCount,
    DateTimeOffset WindowStartedAtUtc,
    DateTimeOffset WindowEndedAtUtc,
    DateTimeOffset? LastMessageAtUtc,
    IReadOnlyList<DashboardDiscussionActivityTrendPointResult> Trend,
    IReadOnlyList<DashboardDiscussionHostCountResult> HostProjectCounts);

public sealed record DashboardDiscussionActivityTrendPointResult(
    DateTimeOffset TimestampUtc,
    int MessageCount);

public sealed record DashboardDiscussionHostCountResult(
    string HostProjectId,
    int MessageCount);

public sealed record DashboardContextSavingsResult(
    bool HasData,
    int SampleCount,
    long BaselineTokenEstimate,
    long ReturnedTokenEstimate,
    long EstimatedSavedTokens,
    double AverageSavingPercent,
    string Confidence,
    double SourceCoveragePercent,
    double CacheHitPercent,
    DateTimeOffset WindowStartedAtUtc,
    DateTimeOffset WindowEndedAtUtc,
    IReadOnlyList<DashboardContextSavingsTrendPointResult> Trend,
    bool HasRecentData = false,
    DateTimeOffset? LastSampleAtUtc = null,
    string WindowLabel = "最近 24 小時",
    IReadOnlyList<DashboardContextSavingsWindowResult>? Windows = null,
    double ExactCoveragePercent = 0d,
    string TokenCountingMode = TokenCountingModes.Approximate,
    long ActualToolCallCount = 0);

public sealed record DashboardContextSavingsWindowResult(
    string Key,
    string Label,
    bool HasData,
    int SampleCount,
    long BaselineTokenEstimate,
    long ReturnedTokenEstimate,
    long EstimatedSavedTokens,
    double SavingPercent,
    string Confidence,
    double SourceCoveragePercent,
    double CacheHitPercent,
    DateTimeOffset WindowStartedAtUtc,
    DateTimeOffset WindowEndedAtUtc,
    DateTimeOffset? LastSampleAtUtc,
    double ExactCoveragePercent = 0d,
    string TokenCountingMode = TokenCountingModes.Approximate,
    long ActualToolCallCount = 0,
    long? PositiveSavedTokens = null,
    long? IncreasedTokens = null,
    int? UnusableSampleCount = null,
    string? SavingsCalculationVersion = null);

public sealed record DashboardContextSavingsTrendPointResult(
    DateTimeOffset TimestampUtc,
    long BaselineTokenEstimate,
    long ReturnedTokenEstimate,
    long EstimatedSavedTokens,
    double SavingPercent,
    double ExactCoveragePercent = 0d,
    string TokenCountingMode = TokenCountingModes.Approximate);

public sealed record DashboardRuntimeParameterResult(
    string Section,
    string Key,
    string Value,
    bool IsSecret);

public sealed record DashboardRuntimeResult(
    string Namespace,
    string BuildVersion,
    DateTimeOffset BuildTimestampUtc,
    string EmbeddingProvider,
    string ExecutionProvider,
    string EmbeddingProfile,
    string ModelKey,
    int Dimensions,
    int MaxTokens,
    int InferenceThreads,
    int BatchSize,
    bool BatchingEnabled,
    IReadOnlyList<DashboardServiceHealthResult> Services,
    IReadOnlyList<DashboardRuntimeParameterResult> Parameters,
    DateTimeOffset SnapshotAtUtc,
    DashboardPageSnapshotStatusResult? SnapshotStatus = null,
    DashboardDockerHostResult? DockerHost = null,
    DashboardDependencyResourcesResult? DependencyResources = null);

public sealed record DashboardRedisTelemetryResult(
    string Status,
    string Warning,
    long UsedMemoryBytes,
    long MaxMemoryBytes,
    long KeyCount,
    long TotalCommandsProcessed,
    long TotalNetInputBytes,
    long TotalNetOutputBytes,
    double InstantaneousInputKbps,
    double InstantaneousOutputKbps,
    long ExpiredKeys,
    long EvictedKeys,
    long NetworkRxBytes,
    long NetworkTxBytes,
    long DiskReadBytes,
    long DiskWriteBytes,
    long PersistentStorageBytes,
    string PersistentStorageName,
    long CacheHits = 0,
    long CacheMisses = 0,
    long CacheSets = 0,
    long CacheBypasses = 0,
    long CacheErrors = 0,
    long KeyspaceHits = 0,
    long KeyspaceMisses = 0,
    long KeyspaceLookups = 0,
    double KeyspaceHitPercent = 0,
    long CacheLookups = 0,
    double CacheHitPercent = 0);

public sealed record DashboardPostgresTelemetryResult(
    string Status,
    string Warning,
    int ActiveConnections,
    long TransactionsCommitted,
    long TransactionsRolledBack,
    long BlocksRead,
    long BlocksHit,
    long RowsReturned,
    long RowsFetched,
    long RowsInserted,
    long RowsUpdated,
    long RowsDeleted,
    long TempFiles,
    long TempBytes,
    long Deadlocks,
    long NetworkRxBytes,
    long NetworkTxBytes,
    long DiskReadBytes,
    long DiskWriteBytes,
    long PersistentStorageBytes,
    string PersistentStorageName,
    long DatabaseSizeBytes,
    long BlockAccesses = 0,
    double BlockCacheHitPercent = 0);

public sealed record DashboardMonitoringResult(
    string Namespace,
    string BuildVersion,
    DateTimeOffset BuildTimestampUtc,
    IReadOnlyList<DashboardServiceHealthResult> Services,
    DateTimeOffset SnapshotAtUtc,
    DashboardRedisTelemetryResult Redis,
    DashboardPostgresTelemetryResult Postgres,
    DashboardPageSnapshotStatusResult? SnapshotStatus = null,
    DashboardDockerHostResult? DockerHost = null,
    DashboardDependencyResourcesResult? DependencyResources = null,
    IReadOnlyList<DashboardResourceSampleResult>? ResourceSamples = null,
    DashboardContextSavingsResult? ContextSavings = null,
    IReadOnlyList<EmbeddingUsageWindowResult>? EmbeddingUsage = null,
    DashboardDiscussionActivityResult? DiscussionActivity = null);

public sealed record DashboardAuthorityStateResult(
    long EventCount,
    long LatestSequence,
    long SecurityCriticalEventCount,
    DateTimeOffset? LastCommittedAtUtc,
    bool IsAuthoritative = true);

public sealed record DashboardProjectionStateResult(
    string ProjectId,
    long Generation,
    long AuthoritySequence,
    long Cursor,
    long Lag,
    DateTimeOffset? LastSuccessAtUtc,
    DateTimeOffset? NextRunAtUtc,
    bool IsStale,
    bool IsAuthoritative = false,
    long? ObservedAuthoritySequence = null);

public sealed record DashboardProjectionCoverageResult(bool HasUncoveredAuthorityScope, bool IsTruncated)
{
    public bool IsComplete => !HasUncoveredAuthorityScope && !IsTruncated;
}

public sealed record DashboardBackgroundRunResult(
    Guid RunId,
    string ProjectId,
    string JobType,
    PlatformBackgroundMode Mode,
    PlatformBackgroundRunStatus Status,
    long Generation,
    long AuthoritySequenceBoundary,
    long Cursor,
    long Expected,
    long Scanned,
    bool CoverageComplete,
    long Stale,
    long Drift,
    long Repaired,
    long Rebuilt,
    long Failed,
    int Attempt,
    int MaxAttempts,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string FailureCode,
    bool IsAuthoritative = false);

public sealed record DashboardAgentExecutionQueueResult(
    long Ready,
    long Claimed,
    long Running,
    long Blocked,
    long Retryable,
    long TerminalFailures,
    long Completed,
    long ExpiredLeases);

public sealed record DashboardLogicalStorageHealthResult(
    long ObjectCount,
    long LogicalBytes,
    long Ready,
    long Staged,
    long Orphaned,
    long Missing,
    long Corrupt,
    long ActiveTransfers,
    long CompletedTransfers,
    long FailedOrExpiredTransfers);

public sealed record DashboardOperationsResult(
    string Namespace,
    string BuildVersion,
    DateTimeOffset BuildTimestampUtc,
    string ProjectScope,
    IReadOnlyList<string> KnownProjectIds,
    IReadOnlyList<DashboardServiceHealthResult> Services,
    DashboardAuthorityStateResult Authority,
    IReadOnlyList<DashboardProjectionStateResult> Projections,
    IReadOnlyList<DashboardBackgroundRunResult> IncrementalRuns,
    IReadOnlyList<DashboardBackgroundRunResult> FullReconciliationRuns,
    DashboardAgentExecutionQueueResult AgentExecutions,
    DashboardLogicalStorageHealthResult LogicalStorage,
    DateTimeOffset SnapshotAtUtc,
    DashboardPageSnapshotStatusResult? SnapshotStatus = null)
{
    public DashboardProjectionCoverageResult? ProjectionCoverage { get; init; }
}

public sealed record RuntimeConfigurationResult(
    string Namespace,
    string EmbeddingProvider,
    string ExecutionProvider,
    string EmbeddingProfile,
    string ModelKey,
    int Dimensions,
    int MaxTokens,
    int InferenceThreads,
    int BatchSize,
    bool BatchingEnabled);

public sealed record MemoryListRequest(
    string? Query = null,
    MemoryScope? Scope = null,
    MemoryType? MemoryType = null,
    MemoryStatus? Status = null,
    string? SourceType = null,
    string? Tag = null,
    string? ProjectId = null,
    string? ProjectQuery = null,
    IReadOnlyList<string>? IncludedProjectIds = null,
    MemoryQueryMode QueryMode = MemoryQueryMode.CurrentOnly,
    bool UseSummaryLayer = false,
    int Page = 1,
    int PageSize = 25);

public sealed record ProjectSuggestionResult(
    string ProjectId,
    int ItemCount);

public sealed record MemoryListItemResult(
    Guid Id,
    string ProjectId,
    string ExternalKey,
    MemoryScope Scope,
    MemoryType MemoryType,
    string Title,
    string Summary,
    string SourceType,
    string SourceRef,
    IReadOnlyList<string> Tags,
    decimal Importance,
    decimal Confidence,
    int Version,
    MemoryStatus Status,
    DateTimeOffset UpdatedAt,
    bool IsReadOnly = false);

public sealed record MemoryRevisionResult(
    Guid Id,
    int Version,
    string Title,
    string Summary,
    string ChangedBy,
    DateTimeOffset CreatedAt);

public sealed record MemoryRevisionBodyResult(
    Guid Id,
    Guid MemoryId,
    string ProjectId,
    int Version,
    string Title,
    string Content,
    string Summary,
    string MetadataJson,
    string ChangedBy,
    DateTimeOffset CreatedAt);

public sealed record MemoryVectorResult(
    Guid Id,
    string ModelKey,
    int Dimension,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record MemoryChunkResult(
    Guid Id,
    ChunkKind ChunkKind,
    int ChunkIndex,
    string ChunkText,
    string MetadataJson,
    DateTimeOffset CreatedAt,
    IReadOnlyList<MemoryVectorResult> Vectors);

public sealed record MemoryDetailsResult(
    MemoryDocument Document,
    IReadOnlyList<MemoryRevisionResult> Revisions,
    IReadOnlyList<MemoryChunkResult> Chunks,
    IReadOnlyList<MemoryLinkResult>? Links = null,
    IReadOnlyList<MemoryGovernanceFindingSummaryResult>? Findings = null,
    MemorySourceContextResult? SourceContext = null,
    bool HasMoreRevisions = false);

public enum MemoryGraphMode
{
    Seeded,
    ProjectFull
}

public sealed record MemoryGraphRequest(
    string? Query = null,
    string? Tag = null,
    string? ProjectId = null,
    string? ProjectQuery = null,
    IReadOnlyList<string>? IncludedProjectIds = null,
    MemoryQueryMode QueryMode = MemoryQueryMode.CurrentOnly,
    bool UseSummaryLayer = false,
    MemoryGraphMode GraphMode = MemoryGraphMode.Seeded,
    int MaxNodes = 120,
    bool IncludeSimilarity = true,
    MemoryScope? Scope = null,
    MemoryType? MemoryType = null,
    MemoryStatus? Status = null,
    string? SourceType = null);

public sealed record MemoryGraphNodeResult(
    Guid Id,
    string Title,
    string Summary,
    string ProjectId,
    MemoryType MemoryType,
    MemoryScope Scope,
    MemoryStatus Status,
    IReadOnlyList<string> Tags,
    string SourceType,
    string SourceRef,
    DateTimeOffset UpdatedAt,
    decimal Importance,
    decimal Confidence,
    bool IsReadOnly,
    string? ThumbnailUrl,
    string? FaviconUrl,
    string SourceLabel,
    int ExplicitLinkCount,
    int SimilarityNeighborCount);

public sealed record MemoryGraphEdgeResult(
    Guid FromId,
    Guid ToId,
    string EdgeType,
    string Label,
    decimal? Score = null);

public sealed record MemoryGraphStatsResult(
    int SeedCount,
    int NodeCount,
    int EdgeCount,
    bool Truncated,
    string? TruncationReason = null);

public sealed record MemoryGraphResult(
    IReadOnlyList<MemoryGraphNodeResult> Nodes,
    IReadOnlyList<MemoryGraphEdgeResult> Edges,
    MemoryGraphStatsResult Stats);

public sealed record MemoryExportRequest(
    string? Query = null,
    MemoryScope? Scope = null,
    MemoryType? MemoryType = null,
    MemoryStatus? Status = null,
    string? SourceType = null,
    string? Tag = null,
    string ProjectId = ProjectContext.DefaultProjectId,
    IReadOnlyList<string>? IncludedProjectIds = null,
    MemoryQueryMode QueryMode = MemoryQueryMode.CurrentOnly,
    bool UseSummaryLayer = false,
    string? Passphrase = null);

public sealed record MemoryTransferDownloadResult(
    string FileName,
    string ContentType,
    string PayloadBase64,
    int ItemCount,
    bool Encrypted);

public sealed record MemoryImportRequest(
    string PackageBase64,
    string? Passphrase = null,
    bool ForceOverwrite = false,
    string? TargetProjectId = null);

public sealed record MemoryImportConflictResult(
    string ProjectId,
    string ExternalKey,
    Guid ExistingId,
    string ExistingTitle,
    string IncomingTitle,
    DateTimeOffset ExistingUpdatedAt);

public sealed record MemoryImportPreviewResult(
    string Namespace,
    int TotalItems,
    int NewItems,
    int ConflictItems,
    bool Encrypted,
    bool RequiresPassphrase,
    IReadOnlyList<MemoryImportConflictResult> Conflicts);

public sealed record MemoryImportApplyResult(
    int ImportedItems,
    int OverwrittenItems,
    IReadOnlyList<Guid> MemoryIds);

public sealed record JobListRequest(
    MemoryJobStatus? Status = null,
    MemoryJobType? JobType = null,
    int Page = 1,
    int PageSize = 25);

public sealed record JobListItemResult(
    Guid Id,
    MemoryJobType JobType,
    MemoryJobStatus Status,
    string PayloadJson,
    string Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string ProjectId = ProjectContext.DefaultProjectId);

public sealed record StorageTableSummaryResult(
    string Name,
    string Description,
    int RowCount,
    IReadOnlyList<string> Columns,
    bool IsLarge = false);

public sealed record StorageRowsRequest(
    string Table,
    string? Query = null,
    string? Column = null,
    int Page = 1,
    int PageSize = 50);

public sealed record StorageRowResult(
    IReadOnlyDictionary<string, string?> Values);

public sealed record StorageTableRowsResult(
    string Table,
    string Description,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> SearchableColumns,
    string? AppliedQuery,
    string? AppliedColumn,
    PagedResult<StorageRowResult> Rows,
    string Warning = "",
    string DataSource = "origin");

public interface IDashboardQueryService
{
    Task<DashboardOverviewResult> GetOverviewAsync(CancellationToken cancellationToken);
    Task<DashboardRuntimeResult> GetRuntimeAsync(CancellationToken cancellationToken);
    Task<DashboardMonitoringResult> GetMonitoringAsync(CancellationToken cancellationToken);
    Task<DashboardOperationsResult> GetOperationsAsync(string? projectId, CancellationToken cancellationToken);
    Task<PagedResult<MemoryListItemResult>> GetMemoriesAsync(MemoryListRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectSuggestionResult>> GetProjectSuggestionsAsync(string? query, int limit, CancellationToken cancellationToken);
    Task<MemoryDetailsResult?> GetMemoryDetailsAsync(Guid id, CancellationToken cancellationToken);
    Task<PagedResult<MemoryRevisionResult>?> GetMemoryRevisionsAsync(string projectId, Guid memoryId, int? page, int? pageSize, CancellationToken cancellationToken);
    Task<MemoryRevisionBodyResult?> GetMemoryRevisionAsync(string projectId, Guid memoryId, Guid revisionId, CancellationToken cancellationToken);
    Task<MemoryGraphResult> GetMemoryGraphAsync(MemoryGraphRequest request, CancellationToken cancellationToken);
    Task<PagedResult<JobListItemResult>> GetJobsAsync(JobListRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<StorageTableSummaryResult>> GetStorageTablesAsync(CancellationToken cancellationToken);
    Task<StorageTableRowsResult> GetStorageRowsAsync(StorageRowsRequest request, CancellationToken cancellationToken);
}

public interface IDashboardMemoryGraphIndexBuilder
{
    Task<DashboardMemoryGraphIndexSnapshotPayload> BuildAsync(CancellationToken cancellationToken);
}

public interface IDashboardMemoryGraphIndexRefreshService
{
    Task<DashboardMemoryGraphIndexRefreshResult> RefreshAsync(
        string trigger,
        int? refreshIntervalSeconds,
        CancellationToken cancellationToken);
}

public interface IMemoryTransferService
{
    Task<MemoryTransferDownloadResult> ExportAsync(MemoryExportRequest request, CancellationToken cancellationToken);
    Task<MemoryImportPreviewResult> PreviewImportAsync(MemoryImportRequest request, CancellationToken cancellationToken);
    Task<MemoryImportApplyResult> ApplyImportAsync(MemoryImportRequest request, CancellationToken cancellationToken);
}

public interface IStorageExplorerStore
{
    Task<IReadOnlyList<StorageTableSummaryResult>> ListTablesAsync(CancellationToken cancellationToken);
    Task<StorageTableRowsResult> GetRowsAsync(StorageRowsRequest request, CancellationToken cancellationToken);
}

public interface IRuntimeConfigurationAccessor
{
    RuntimeConfigurationResult Current { get; }
}

public interface IServiceHealthAccessor
{
    Task<IReadOnlyList<DashboardServiceHealthResult>> GetServicesAsync(CancellationToken cancellationToken);
}

public interface IRequestTrafficSnapshotAccessor
{
    IReadOnlyList<RequestTrafficSampleResult> GetRecentSamples(int limit);
    RequestTrafficSampleResult GetRecentSampleTotal(int seconds);
}
