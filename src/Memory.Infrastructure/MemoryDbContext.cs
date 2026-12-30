using System.Data;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Memory.Infrastructure;

public sealed partial class MemoryDbContext(DbContextOptions<MemoryDbContext> options) : DbContext(options), IApplicationDbContext
{
    private readonly HashSet<Guid> automaticallyCapturedOutboxIds = [];

    private static readonly ValueConverter<string, JsonDocument> JsonDocumentConverter = new(
        value => JsonDocument.Parse(string.IsNullOrWhiteSpace(value) ? "{}" : value),
        document => document.RootElement.GetRawText());

    private static readonly ValueComparer<string> JsonStringComparer = new(
        (left, right) => string.Equals(NormalizeJson(left), NormalizeJson(right), StringComparison.Ordinal),
        value => NormalizeJson(value).GetHashCode(StringComparison.Ordinal),
        value => value);

    public DbSet<InstanceSetting> InstanceSettings => Set<InstanceSetting>();
    public DbSet<AgentConnectivityObservation> AgentConnectivityObservations => Set<AgentConnectivityObservation>();
    public DbSet<AgentConnectivitySummary> AgentConnectivitySummaries => Set<AgentConnectivitySummary>();
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<TenantUser> TenantUsers => Set<TenantUser>();
    public DbSet<TenantMemberInvitation> TenantMemberInvitations => Set<TenantMemberInvitation>();
    public DbSet<TenantProjectGrant> TenantProjectGrants => Set<TenantProjectGrant>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<SecurityAuditEvent> SecurityAuditEvents => Set<SecurityAuditEvent>();
    public DbSet<MemoryItem> MemoryItems => Set<MemoryItem>();
    public DbSet<MemoryItemRevision> MemoryItemRevisions => Set<MemoryItemRevision>();
    public DbSet<MemoryEditReceiptRecord> MemoryEditReceipts => Set<MemoryEditReceiptRecord>();
    public DbSet<MemoryItemChunk> MemoryItemChunks => Set<MemoryItemChunk>();
    public DbSet<MemoryChunkVector> MemoryChunkVectors => Set<MemoryChunkVector>();
    public DbSet<MemoryLink> MemoryLinks => Set<MemoryLink>();
    public DbSet<MemoryJob> MemoryJobs => Set<MemoryJob>();
    public DbSet<MaintenanceRun> MaintenanceRuns => Set<MaintenanceRun>();
    public DbSet<RuntimeLogEntry> RuntimeLogEntries => Set<RuntimeLogEntry>();
    public DbSet<McpToolCallEvent> McpToolCallEvents => Set<McpToolCallEvent>();
    public DbSet<RetrievalEvent> RetrievalEvents => Set<RetrievalEvent>();
    public DbSet<RetrievalHit> RetrievalHits => Set<RetrievalHit>();
    public DbSet<RetrievalTelemetryDailySummary> RetrievalTelemetryDailySummaries => Set<RetrievalTelemetryDailySummary>();
    public DbSet<RetrievalTelemetryDailyHitSummary> RetrievalTelemetryDailyHitSummaries => Set<RetrievalTelemetryDailyHitSummary>();
    public DbSet<EmbeddingUsageHourly> EmbeddingUsageHourly => Set<EmbeddingUsageHourly>();
    public DbSet<LogIngestionCheckpoint> LogIngestionCheckpoints => Set<LogIngestionCheckpoint>();
    public DbSet<SourceConnection> SourceConnections => Set<SourceConnection>();
    public DbSet<SourceSyncRun> SourceSyncRuns => Set<SourceSyncRun>();
    public DbSet<GovernanceFinding> GovernanceFindings => Set<GovernanceFinding>();
    public DbSet<EvaluationSuite> EvaluationSuites => Set<EvaluationSuite>();
    public DbSet<EvaluationCase> EvaluationCases => Set<EvaluationCase>();
    public DbSet<EvaluationRun> EvaluationRuns => Set<EvaluationRun>();
    public DbSet<EvaluationRunItem> EvaluationRunItems => Set<EvaluationRunItem>();
    public DbSet<SuggestedAction> SuggestedActions => Set<SuggestedAction>();
    public DbSet<ConversationSession> ConversationSessions => Set<ConversationSession>();
    public DbSet<ConversationCheckpoint> ConversationCheckpoints => Set<ConversationCheckpoint>();
    public DbSet<ConversationInsight> ConversationInsights => Set<ConversationInsight>();
    public DbSet<ConversationAdjudication> ConversationAdjudications => Set<ConversationAdjudication>();
    public DbSet<KnowledgeGovernanceSnapshot> KnowledgeGovernanceSnapshots => Set<KnowledgeGovernanceSnapshot>();
    public DbSet<GovernanceBatchRun> GovernanceBatchRuns => Set<GovernanceBatchRun>();
    public DbSet<GovernanceBatchExecution> GovernanceBatchExecutions => Set<GovernanceBatchExecution>();
    public DbSet<MemoryRetentionState> MemoryRetentionStates => Set<MemoryRetentionState>();
    public DbSet<ResourceTombstone> ResourceTombstones => Set<ResourceTombstone>();
    public DbSet<GovernanceRunReceipt> GovernanceRunReceipts => Set<GovernanceRunReceipt>();
    public DbSet<ScheduledGovernanceReliabilityRun> ScheduledGovernanceReliabilityRuns => Set<ScheduledGovernanceReliabilityRun>();
    public DbSet<NaturalOriginEvidenceLedgerEntry> NaturalOriginEvidenceLedgerEntries => Set<NaturalOriginEvidenceLedgerEntry>();
    public DbSet<ScheduledGovernanceAuthorityEpoch> ScheduledGovernanceAuthorityEpochs => Set<ScheduledGovernanceAuthorityEpoch>();
    public DbSet<ProjectHierarchy> ProjectHierarchies => Set<ProjectHierarchy>();
    public DbSet<ProjectSecurityRevision> ProjectSecurityRevisions => Set<ProjectSecurityRevision>();
    public DbSet<ProjectAuthorizationPolicy> ProjectAuthorizationPolicies => Set<ProjectAuthorizationPolicy>();
    public DbSet<ProjectExplicitGrant> ProjectExplicitGrants => Set<ProjectExplicitGrant>();
    public DbSet<CanonicalTagDefinition> CanonicalTagDefinitions => Set<CanonicalTagDefinition>();
    public DbSet<CanonicalTagAlias> CanonicalTagAliases => Set<CanonicalTagAlias>();
    public DbSet<CanonicalTagRelation> CanonicalTagRelations => Set<CanonicalTagRelation>();
    public DbSet<CanonicalTagBinding> CanonicalTagBindings => Set<CanonicalTagBinding>();
    public DbSet<SkillCanonicalTagAssignmentAudit> SkillCanonicalTagAssignmentAudits => Set<SkillCanonicalTagAssignmentAudit>();
    public DbSet<SkillCanonicalTagBindingReceipt> SkillCanonicalTagBindingReceipts => Set<SkillCanonicalTagBindingReceipt>();
    public DbSet<CanonicalTagMergeReceipt> CanonicalTagMergeReceipts => Set<CanonicalTagMergeReceipt>();
    public DbSet<CanonicalTagSuggestion> CanonicalTagSuggestions => Set<CanonicalTagSuggestion>();
    public DbSet<ManagedObject> ManagedObjects => Set<ManagedObject>();
    public DbSet<ManagedObjectReclaimClaim> ManagedObjectReclaimClaims => Set<ManagedObjectReclaimClaim>();
    public DbSet<ManagedObjectChunk> ManagedObjectChunks => Set<ManagedObjectChunk>();
    public DbSet<ManagedTransferSession> ManagedTransferSessions => Set<ManagedTransferSession>();
    public DbSet<ManagedTransferOperationRecord> ManagedTransferOperationRecords => Set<ManagedTransferOperationRecord>();
    public DbSet<FileAsset> FileAssets => Set<FileAsset>();
    public DbSet<FileVersion> FileVersions => Set<FileVersion>();
    public DbSet<FileRelation> FileRelations => Set<FileRelation>();
    public DbSet<FileProfile> FileProfiles => Set<FileProfile>();
    public DbSet<FileRepresentation> FileRepresentations => Set<FileRepresentation>();
    public DbSet<FileAccessEvent> FileAccessEvents => Set<FileAccessEvent>();
    public DbSet<ManagedFileCanonicalTagAssignmentAudit> ManagedFileCanonicalTagAssignmentAudits => Set<ManagedFileCanonicalTagAssignmentAudit>();
    public DbSet<MemoryCanonicalTagAssignmentAudit> MemoryCanonicalTagAssignmentAudits => Set<MemoryCanonicalTagAssignmentAudit>();
    public DbSet<FileSecurityFinding> FileSecurityFindings => Set<FileSecurityFinding>();
    public DbSet<FileSearchProjection> FileSearchProjections => Set<FileSearchProjection>();
    public DbSet<FileDeletionRecord> FileDeletionRecords => Set<FileDeletionRecord>();
    public DbSet<CanonicalTagTelemetryEvent> CanonicalTagTelemetryEvents => Set<CanonicalTagTelemetryEvent>();
    public DbSet<CanonicalTagDailyAggregate> CanonicalTagDailyAggregates => Set<CanonicalTagDailyAggregate>();
    public DbSet<CanonicalTagGovernanceProposal> CanonicalTagGovernanceProposals => Set<CanonicalTagGovernanceProposal>();
    public DbSet<Secret> Secrets => Set<Secret>();
    public DbSet<SecretVersion> SecretVersions => Set<SecretVersion>();
    public DbSet<SecretRelation> SecretRelations => Set<SecretRelation>();
    public DbSet<SecretGrant> SecretGrants => Set<SecretGrant>();
    public DbSet<SecretPolicy> SecretPolicies => Set<SecretPolicy>();
    public DbSet<SecretLease> SecretLeases => Set<SecretLease>();
    public DbSet<SecretAccessEvent> SecretAccessEvents => Set<SecretAccessEvent>();
    public DbSet<StepUpAssertion> StepUpAssertions => Set<StepUpAssertion>();
    public DbSet<StepUpAuthenticationAttempt> StepUpAuthenticationAttempts => Set<StepUpAuthenticationAttempt>();
    public DbSet<MfaAuthorityState> MfaAuthorityStates => Set<MfaAuthorityState>();
    public DbSet<TotpFactor> TotpFactors => Set<TotpFactor>();
    public DbSet<MfaRecoveryCode> MfaRecoveryCodes => Set<MfaRecoveryCode>();
    public DbSet<WebAuthnCredential> WebAuthnCredentials => Set<WebAuthnCredential>();
    public DbSet<WebAuthnCeremony> WebAuthnCeremonies => Set<WebAuthnCeremony>();
    public DbSet<MfaSecurityEvent> MfaSecurityEvents => Set<MfaSecurityEvent>();
    public DbSet<SshCertificateLease> SshCertificateLeases => Set<SshCertificateLease>();
    public DbSet<SshRevocationRecord> SshRevocationRecords => Set<SshRevocationRecord>();
    public DbSet<DiscussionThread> DiscussionThreads => Set<DiscussionThread>();
    public DbSet<DiscussionParticipant> DiscussionParticipants => Set<DiscussionParticipant>();
    public DbSet<DiscussionMessage> DiscussionMessages => Set<DiscussionMessage>();
    public DbSet<ProjectWorkItem> ProjectWorkItems => Set<ProjectWorkItem>();
    public DbSet<WorkItemEditHistory> WorkItemEditHistories => Set<WorkItemEditHistory>();
    public DbSet<WorkItemEditReceiptRecord> WorkItemEditReceipts => Set<WorkItemEditReceiptRecord>();
    public DbSet<WorkItemProposalOperation> WorkItemProposalOperations => Set<WorkItemProposalOperation>();
    public DbSet<ProjectWorkItemChecklistItem> ProjectWorkItemChecklistItems => Set<ProjectWorkItemChecklistItem>();
    public DbSet<AgentExecution> AgentExecutions => Set<AgentExecution>();
    public DbSet<AgentExecutionEvent> AgentExecutionEvents => Set<AgentExecutionEvent>();
    public DbSet<AgentExecutionOperation> AgentExecutionOperations => Set<AgentExecutionOperation>();
    public DbSet<AgentExecutionResolutionSnapshot> AgentExecutionResolutionSnapshots => Set<AgentExecutionResolutionSnapshot>();
    public DbSet<AgentExecutionResolutionItem> AgentExecutionResolutionItems => Set<AgentExecutionResolutionItem>();
    public DbSet<AgentExecutionResourceApproval> AgentExecutionResourceApprovals => Set<AgentExecutionResourceApproval>();
    public DbSet<AuthorityOutboxEvent> AuthorityOutboxEvents => Set<AuthorityOutboxEvent>();
    public DbSet<PlatformOutboxDelivery> PlatformOutboxDeliveries => Set<PlatformOutboxDelivery>();
    public DbSet<MonitoringActivityProjection> MonitoringActivityProjections => Set<MonitoringActivityProjection>();
    public DbSet<MonitoringProjectionState> MonitoringProjectionStates => Set<MonitoringProjectionState>();
    public DbSet<PlatformBackgroundRun> PlatformBackgroundRuns => Set<PlatformBackgroundRun>();
    public DbSet<PlatformBackgroundEvent> PlatformBackgroundEvents => Set<PlatformBackgroundEvent>();
    public DbSet<Skill> Skills => Set<Skill>();
    public DbSet<SkillVersion> SkillVersions => Set<SkillVersion>();
    public DbSet<SkillVersionDependency> SkillVersionDependencies => Set<SkillVersionDependency>();
    public DbSet<SkillBinding> SkillBindings => Set<SkillBinding>();
    public DbSet<SkillSearchGeneration> SkillSearchGenerations => Set<SkillSearchGeneration>();
    public DbSet<SkillSearchDocument> SkillSearchDocuments => Set<SkillSearchDocument>();
    public DbSet<SkillResolution> SkillResolutions => Set<SkillResolution>();
    public DbSet<SkillResolutionCandidate> SkillResolutionCandidates => Set<SkillResolutionCandidate>();
    public DbSet<SkillResolutionPin> SkillResolutionPins => Set<SkillResolutionPin>();
    public DbSet<SkillTelemetryEvent> SkillTelemetryEvents => Set<SkillTelemetryEvent>();
    public DbSet<SkillMaterialization> SkillMaterializations => Set<SkillMaterialization>();
    public DbSet<SkillMetadataProposal> SkillMetadataProposals => Set<SkillMetadataProposal>();
    public DbSet<SkillSourceObservation> SkillSourceObservations => Set<SkillSourceObservation>();
    public DbSet<SkillTelemetryDailyAggregate> SkillTelemetryDailyAggregates => Set<SkillTelemetryDailyAggregate>();
    public DbSet<SkillTelemetryAggregationLedger> SkillTelemetryAggregationLedgers => Set<SkillTelemetryAggregationLedger>();
    public DbSet<SkillTelemetryReconciliationRun> SkillTelemetryReconciliationRuns => Set<SkillTelemetryReconciliationRun>();

    public IsolationLevel? CurrentTransactionIsolationLevel => Database.CurrentTransaction?.GetDbTransaction().IsolationLevel;

    public async Task<IApplicationTransaction> BeginTransactionAsync(
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken = default)
    {
        if (Database.CurrentTransaction is not null)
        {
            return ExistingApplicationTransaction.Instance;
        }

        return new ApplicationTransaction(
            this,
            await Database.BeginTransactionAsync(isolationLevel, cancellationToken));
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        var scopes = PendingProjectSkillBindings();
        var roots = TrackedSkillTenants(scopes);
        var missing = scopes.Select(x => x.SkillId).Distinct().Where(id => !roots.ContainsKey(id)).ToArray();
        if (missing.Length > 0)
            foreach (var root in Skills.AsNoTracking().Where(x => missing.Contains(x.Id)).Select(x => new { x.Id, x.TenantId }).ToArray())
                roots.Add(root.Id, new(root.TenantId, root.TenantId));
        CaptureAuthorityOutboxEvents(scopes, roots);
        ValidateTrackedMemoryScores();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        var scopes = PendingProjectSkillBindings();
        var roots = TrackedSkillTenants(scopes);
        var missing = scopes.Select(x => x.SkillId).Distinct().Where(id => !roots.ContainsKey(id)).ToArray();
        if (missing.Length > 0)
            foreach (var root in await Skills.AsNoTracking().Where(x => missing.Contains(x.Id)).Select(x => new { x.Id, x.TenantId }).ToArrayAsync(cancellationToken))
                roots.Add(root.Id, new(root.TenantId, root.TenantId));
        CaptureAuthorityOutboxEvents(scopes, roots);
        ValidateTrackedMemoryScores();
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void ValidateTrackedMemoryScores()
    {
        foreach (var entry in ChangeTracker.Entries<MemoryItem>()
                     .Where(entry => entry.State is EntityState.Added or EntityState.Modified))
        {
            MemoryScoreContract.Validate(entry.Entity.Importance, entry.Entity.Confidence);
        }

        foreach (var entry in ChangeTracker.Entries<ConversationInsight>()
                     .Where(entry => entry.State is EntityState.Added or EntityState.Modified))
        {
            MemoryScoreContract.Validate(entry.Entity.Importance, entry.Entity.Confidence);
        }
    }

    private sealed record SkillTenantSnapshot(Guid? Current, Guid? Original);

    private AuthorityOutboxCapture.ProjectBindingScope[] PendingProjectSkillBindings()
        => ChangeTracker.Entries<SkillBinding>().SelectMany(AuthorityOutboxCapture.ProjectBindingScopes).ToArray();

    private Dictionary<Guid, SkillTenantSnapshot> TrackedSkillTenants(AuthorityOutboxCapture.ProjectBindingScope[] scopes)
    {
        if (scopes.Length == 0) return [];
        var ids = scopes.Select(x => x.SkillId).ToHashSet();
        return ChangeTracker.Entries<Skill>().Where(x => ids.Contains(x.Entity.Id))
            .ToDictionary(x => x.Entity.Id, x => new SkillTenantSnapshot(x.Entity.TenantId, x.Property(s => s.TenantId).OriginalValue));
    }

    private void CaptureAuthorityOutboxEvents(AuthorityOutboxCapture.ProjectBindingScope[] scopes, Dictionary<Guid, SkillTenantSnapshot> roots)
    {
        // A failed SaveChanges leaves generated audit rows Added. Rebuild only our own
        // uncommitted rows so a retry reflects the current mutation, not an aborted one.
        // Successfully saved rows and caller-authored authority events remain untouched.
        if (automaticallyCapturedOutboxIds.Count > 0)
        {
            foreach (var entry in ChangeTracker.Entries<AuthorityOutboxEvent>()
                         .Where(x => x.State == EntityState.Added && automaticallyCapturedOutboxIds.Contains(x.Entity.Id)).ToArray())
                entry.State = EntityState.Detached;
            automaticallyCapturedOutboxIds.Clear();
        }
        var now = DateTimeOffset.UtcNow;
        var pending = ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Where(entry => entry.Entity is not AuthorityOutboxEvent and not PlatformOutboxDelivery and not MonitoringActivityProjection and not MonitoringProjectionState)
            .Select(entry => AuthorityOutboxCapture.TryCreate(entry, now))
            .Where(value => value is not null)
            .Cast<AuthorityOutboxEvent>()
            .ToList();
        foreach (var scope in scopes)
        {
            if (!roots.TryGetValue(scope.SkillId, out var tenant))
                throw new InvalidOperationException("Project Skill binding owning root could not be resolved.");
            pending.Add(AuthorityOutboxCapture.CreateProjectBinding(scope, scope.Original ? tenant.Original : tenant.Current, now));
        }
        if (pending.Count == 0) return;

        var tracked = ChangeTracker.Entries<AuthorityOutboxEvent>()
            .Where(entry => entry.State == EntityState.Added)
            .Select(entry => (entry.Entity.TenantId, entry.Entity.ProjectId, entry.Entity.AggregateType, entry.Entity.AggregateId, entry.Entity.EventType))
            .ToHashSet();
        foreach (var item in pending)
        {
            var key = (item.TenantId, item.ProjectId, item.AggregateType, item.AggregateId, item.EventType);
            if (tracked.Add(key))
            {
                AuthorityOutboxEvents.Add(item);
                automaticallyCapturedOutboxIds.Add(item.Id);
            }
        }
    }

    private sealed class ApplicationTransaction(
        MemoryDbContext owner,
        IDbContextTransaction transaction) : IApplicationTransaction
    {
        private bool committed;

        public bool OwnsTransaction => true;

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            await transaction.CommitAsync(cancellationToken);
            committed = true;
        }

        public async ValueTask DisposeAsync()
        {
            if (!committed)
            {
                owner.ChangeTracker.Clear();
            }

            await transaction.DisposeAsync();
        }
    }

    private sealed class ExistingApplicationTransaction : IApplicationTransaction
    {
        public static ExistingApplicationTransaction Instance { get; } = new();

        public Task CommitAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public void ClearTrackedChanges()
        => ChangeTracker.Clear();

    public async Task<bool> LockMemoryEvidenceAsync(Guid memoryId, Guid tenantId, Guid ownerUserId, string projectId,
        CancellationToken cancellationToken)
    {
        if (!Database.IsNpgsql() || Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
        {
            throw new InvalidOperationException("Memory evidence requires a serializable PostgreSQL transaction.");
        }

        return await MemoryItems.FromSqlInterpolated($"""
            SELECT *
            FROM memory_items
            WHERE id = {memoryId}
              AND tenant_id = {tenantId}
              AND owner_user_id = {ownerUserId}
              AND public.project_identity_equals(project_id, {projectId})
            FOR SHARE
            """).AsNoTracking().Select(memory => (Guid?)memory.Id).SingleOrDefaultAsync(cancellationToken) is not null;
    }

    public async Task AcquireTransactionLockAsync(string lockKey, CancellationToken cancellationToken = default)
    {
        if (Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
        {
            await Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);
        }
    }

    public Task<bool> TryAcquireTransactionLockAsync(string lockKey, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql() || Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("A PostgreSQL read committed transaction is required for a non-blocking transaction lock.");

        return Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock(hashtextextended({lockKey}, 0)) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task AcquireSharedTransactionLockAsync(string lockKey, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql() || Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("A PostgreSQL read committed transaction is required for shared managed object admission.");

        await Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock_shared(hashtextextended({lockKey}, 0))", cancellationToken);
    }

    public Task<Guid[]> LockAvailableSecretLeaseRowsAsync(Guid[] ids, CancellationToken cancellationToken)
        => LockAvailableExpiryRowsAsync($"""
            SELECT id AS "Value" FROM secret_leases
            WHERE id = ANY({ids})
            ORDER BY id
            FOR UPDATE SKIP LOCKED
            """, cancellationToken);

    public Task<Guid[]> LockAvailableSshCertificateRowsAsync(Guid[] ids, CancellationToken cancellationToken)
        => LockAvailableExpiryRowsAsync($"""
            SELECT id AS "Value" FROM ssh_certificate_leases
            WHERE id = ANY({ids})
            ORDER BY id
            FOR UPDATE SKIP LOCKED
            """, cancellationToken);

    private Task<Guid[]> LockAvailableExpiryRowsAsync(FormattableString query, CancellationToken cancellationToken)
    {
        if (!Database.IsNpgsql() || Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("Secret expiry row locks require a PostgreSQL read committed transaction.");

        return Database.SqlQuery<Guid>(query).ToArrayAsync(cancellationToken);
    }

    public async Task<bool> LockAdjudicationInsightEvidenceAsync(Guid insightId, Guid linkedInsightId, Guid tenantId,
        Guid ownerUserId, string projectId, CancellationToken cancellationToken)
    {
        if (!Database.IsNpgsql() || Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
        {
            throw new InvalidOperationException("Adjudication insight evidence requires a serializable PostgreSQL transaction.");
        }

        // Both rows are locked in the same order even when two insights reference one another.
        var locked = await ConversationInsights.FromSqlInterpolated($"""
            SELECT *
            FROM conversation_insights
            WHERE id IN ({insightId}, {linkedInsightId})
              AND tenant_id = {tenantId}
              AND owner_user_id = {ownerUserId}
              AND public.project_identity_equals(project_id, {projectId})
            ORDER BY id
            FOR NO KEY UPDATE
            """).AsNoTracking().Select(insight => insight.Id).ToListAsync(cancellationToken);
        return locked.Count == 2;
    }

    public async Task<bool> LockOwnedActiveSkillAsync(Guid tenantId, Guid ownerId, Guid skillId, CancellationToken cancellationToken)
    {
        if (!Database.IsNpgsql() || Database.CurrentTransaction is null)
            throw new InvalidOperationException("Skill tag assignment requires a PostgreSQL transaction.");

        return await Skills.FromSqlInterpolated($"""
            SELECT * FROM skills
            WHERE id = {skillId} AND tenant_id = {tenantId} AND owner_user_id = {ownerId} AND archived_at IS NULL
            FOR NO KEY UPDATE
            """).AsNoTracking().Select(skill => (Guid?)skill.Id).SingleOrDefaultAsync(cancellationToken) is not null;
    }

    public async Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default)
    {
        if (Database.CurrentTransaction is not null)
        {
            return await operation(cancellationToken);
        }

        await using var transaction = await Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await operation(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<IReadOnlyList<MemoryItem>> LoadLockedArtifactPairAsync(Guid duplicateId, Guid authorityId,
        Guid tenantId, Guid ownerUserId, string projectId, CancellationToken cancellationToken)
    {
        if (!Database.IsNpgsql() || Database.CurrentTransaction is null)
            throw new InvalidOperationException("Artifact evidence requires a PostgreSQL transaction.");

        return await MemoryItems.FromSqlInterpolated($"""
            SELECT *
            FROM memory_items
            WHERE id IN ({duplicateId}, {authorityId})
              AND tenant_id = {tenantId}
              AND owner_user_id = {ownerUserId}
              AND public.project_identity_equals(project_id, {projectId})
            ORDER BY id
            FOR NO KEY UPDATE
            """).AsNoTracking().ToListAsync(cancellationToken);
    }

    public async Task<bool> LockMemoryCanonicalTagTargetAsync(Guid targetId, Guid tenantId, Guid ownerUserId,
        string projectId, CancellationToken cancellationToken)
    {
        if (!Database.IsNpgsql() || Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("Canonical tag assignment requires a PostgreSQL read committed transaction.");

        var locked = await Database.SqlQuery<Guid>($"""
            SELECT id AS "Value"
            FROM memory_items
            WHERE id = {targetId}
              AND tenant_id = {tenantId}
              AND owner_user_id = {ownerUserId}
              AND public.project_identity_equals(project_id, {projectId})
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        return locked.Count == 1;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigurePersonalAi(modelBuilder);
        modelBuilder.HasDbFunction(typeof(ProjectContext).GetMethod(nameof(ProjectContext.IdentityKey), [typeof(string)])!)
            .HasName("project_identity_key").HasSchema("public");
        modelBuilder.HasDbFunction(typeof(ProjectContext).GetMethod(nameof(ProjectContext.Matches), [typeof(string), typeof(string)])!)
            .HasName("project_identity_equals").HasSchema("public");

        modelBuilder.Entity<InstanceSetting>(entity =>
        {
            entity.ToTable("instance_settings");
            entity.HasKey(x => new { x.InstanceId, x.SettingKey });
            entity.Property(x => x.InstanceId).HasColumnName("instance_id");
            entity.Property(x => x.SettingKey).HasColumnName("setting_key");
            entity.Property(x => x.ValueJson)
                .HasColumnName("value_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.UpdatedBy).HasColumnName("updated_by");
        });

        modelBuilder.Entity<AgentConnectivityObservation>(entity =>
        {
            entity.ToTable("agent_connectivity_observations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.AgentId).HasColumnName("agent_id");
            entity.Property(x => x.AgentName).HasColumnName("agent_name");
            entity.Property(x => x.AgentVersion).HasColumnName("agent_version");
            entity.Property(x => x.BridgeVersion).HasColumnName("bridge_version");
            entity.Property(x => x.EndpointHost).HasColumnName("endpoint_host");
            entity.Property(x => x.Transport).HasColumnName("transport");
            entity.Property(x => x.McpMethod).HasColumnName("mcp_method");
            entity.Property(x => x.ToolName).HasColumnName("tool_name");
            entity.Property(x => x.Attempt).HasColumnName("attempt");
            entity.Property(x => x.Success).HasColumnName("success");
            entity.Property(x => x.StatusCode).HasColumnName("status_code");
            entity.Property(x => x.ErrorKind).HasColumnName("error_kind");
            entity.Property(x => x.ClientElapsedMs).HasColumnName("client_elapsed_ms");
            entity.Property(x => x.ServerElapsedMs).HasColumnName("server_elapsed_ms");
            entity.Property(x => x.NetworkOverheadMs).HasColumnName("network_overhead_ms");
            entity.Property(x => x.SessionWasInitialized).HasColumnName("session_was_initialized");
            entity.Property(x => x.ReconnectAttempted).HasColumnName("reconnect_attempted");
            entity.Property(x => x.CorrelationId).HasColumnName("correlation_id");
            entity.Property(x => x.Source).HasColumnName("source");
            entity.Property(x => x.ObservedAtUtc).HasColumnName("observed_at_utc");
            entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
            entity.HasIndex(x => new { x.ProjectId, x.ObservedAtUtc });
            entity.HasIndex(x => new { x.AgentId, x.ObservedAtUtc });
            entity.HasIndex(x => new { x.Success, x.ObservedAtUtc });
        });

        modelBuilder.Entity<AgentConnectivitySummary>(entity =>
        {
            entity.ToTable("agent_connectivity_summaries");
            entity.HasKey(x => new { x.BucketStartUtc, x.BucketMinutes, x.ProjectId, x.AgentId, x.EndpointHost, x.Transport, x.McpMethod, x.ToolName });
            entity.Property(x => x.BucketStartUtc).HasColumnName("bucket_start_utc");
            entity.Property(x => x.BucketMinutes).HasColumnName("bucket_minutes");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.AgentId).HasColumnName("agent_id");
            entity.Property(x => x.EndpointHost).HasColumnName("endpoint_host");
            entity.Property(x => x.Transport).HasColumnName("transport");
            entity.Property(x => x.McpMethod).HasColumnName("mcp_method");
            entity.Property(x => x.ToolName).HasColumnName("tool_name");
            entity.Property(x => x.SampleCount).HasColumnName("sample_count");
            entity.Property(x => x.SuccessCount).HasColumnName("success_count");
            entity.Property(x => x.FailureCount).HasColumnName("failure_count");
            entity.Property(x => x.TimeoutCount).HasColumnName("timeout_count");
            entity.Property(x => x.AuthFailureCount).HasColumnName("auth_failure_count");
            entity.Property(x => x.ReconnectCount).HasColumnName("reconnect_count");
            entity.Property(x => x.AvgClientElapsedMs).HasColumnName("avg_client_elapsed_ms");
            entity.Property(x => x.P95ClientElapsedMs).HasColumnName("p95_client_elapsed_ms");
            entity.Property(x => x.MaxClientElapsedMs).HasColumnName("max_client_elapsed_ms");
            entity.Property(x => x.LastObservedAtUtc).HasColumnName("last_observed_at_utc");
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc");
            entity.HasIndex(x => new { x.ProjectId, x.BucketStartUtc });
            entity.HasIndex(x => new { x.AgentId, x.BucketStartUtc });
        });

        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.ToTable("tenants");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.Slug).HasColumnName("slug");
            entity.Property(x => x.DisplayName).HasColumnName("display_name");
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => x.Slug).IsUnique();
            entity.HasMany(x => x.Users).WithOne(x => x.Tenant).HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.ProjectGrants).WithOne(x => x.Tenant).HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.ApiTokens).WithOne(x => x.Tenant).HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TenantUser>(entity =>
        {
            entity.ToTable("tenant_users");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.Username).HasColumnName("username");
            entity.Property(x => x.DisplayName).HasColumnName("display_name");
            entity.Property(x => x.Email).HasColumnName("email");
            entity.Property(x => x.PasswordHash).HasColumnName("password_hash");
            entity.Property(x => x.Role).HasColumnName("role").HasConversion<string>();
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.LastLoginAt).HasColumnName("last_login_at");
            entity.Property(x => x.PasswordUpdatedAt).HasColumnName("password_updated_at");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.Username }).IsUnique();
            entity.HasMany(x => x.ApiTokens).WithOne(x => x.OwnerUser).HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TenantMemberInvitation>(entity =>
        {
            entity.ToTable("tenant_member_invitations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.IssuedByUserId).HasColumnName("issued_by_user_id");
            entity.Property(x => x.Username).HasColumnName("username");
            entity.Property(x => x.DisplayName).HasColumnName("display_name");
            entity.Property(x => x.Role).HasColumnName("role").HasConversion<string>();
            entity.Property(x => x.CodeDigest).HasColumnName("code_digest");
            entity.Property(x => x.IssuedAt).HasColumnName("issued_at");
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            entity.Property(x => x.RedeemedAt).HasColumnName("redeemed_at");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => x.CodeDigest).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Username, x.ExpiresAt });
            entity.HasIndex(x => new { x.TenantId, x.IssuedAt });
        });

        modelBuilder.Entity<TenantProjectGrant>(entity =>
        {
            entity.ToTable("tenant_project_grants");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.CanRead).HasColumnName("can_read");
            entity.Property(x => x.CanWrite).HasColumnName("can_write");
            entity.Property(x => x.CanManageTokens).HasColumnName("can_manage_tokens");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.ProjectId }).IsUnique();
        });

        modelBuilder.Entity<ApiToken>(entity =>
        {
            entity.ToTable("api_tokens");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.Name).HasColumnName("name");
            entity.Property(x => x.Notes).HasColumnName("notes");
            entity.Property(x => x.TokenPrefix).HasColumnName("token_prefix");
            entity.Property(x => x.TokenHash).HasColumnName("token_hash");
            entity.Property(x => x.TokenLastFour).HasColumnName("token_last_four");
            entity.Property(x => x.Scopes).HasColumnName("scopes").HasColumnType("text[]");
            entity.Property(x => x.AllowedProjectIds).HasColumnName("allowed_project_ids").HasColumnType("text[]");
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            entity.Property(x => x.LastUsedAt).HasColumnName("last_used_at");
            entity.Property(x => x.LastUsedIp).HasColumnName("last_used_ip");
            entity.Property(x => x.LastUsedUserAgent).HasColumnName("last_used_user_agent");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Name });
            entity.HasIndex(x => x.LastUsedAt);
        });

        modelBuilder.Entity<SecurityAuditEvent>(entity =>
        {
            entity.ToTable("security_audit_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.ApiTokenId).HasColumnName("api_token_id");
            entity.Property(x => x.EventType).HasColumnName("event_type").HasConversion<string>();
            entity.Property(x => x.Outcome).HasColumnName("outcome");
            entity.Property(x => x.IpAddress).HasColumnName("ip_address");
            entity.Property(x => x.UserAgent).HasColumnName("user_agent");
            entity.Property(x => x.DetailsJson)
                .HasColumnName("details_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt });
            entity.HasIndex(x => new { x.ApiTokenId, x.CreatedAt });
        });

        modelBuilder.Entity<MemoryItem>(entity =>
        {
            entity.ToTable("memory_items", table =>
            {
                table.HasCheckConstraint("ck_memory_items_importance_normalized", "importance >= 0 AND importance <= 1");
                table.HasCheckConstraint("ck_memory_items_confidence_normalized", "confidence >= 0 AND confidence <= 1");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ExternalKey).HasColumnName("external_key");
            entity.Property(x => x.Scope).HasColumnName("scope").HasConversion<string>();
            entity.Property(x => x.MemoryType).HasColumnName("memory_type").HasConversion<string>();
            entity.Property(x => x.Title).HasColumnName("title");
            entity.Property(x => x.Content).HasColumnName("content");
            entity.Property(x => x.Summary).HasColumnName("summary");
            entity.Property(x => x.Tags).HasColumnName("tags").HasColumnType("text[]");
            entity.Property(x => x.SourceType).HasColumnName("source_type");
            entity.Property(x => x.SourceRef).HasColumnName("source_ref");
            entity.Property(x => x.Importance).HasColumnName("importance");
            entity.Property(x => x.Confidence).HasColumnName("confidence");
            entity.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken();
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.AuthorityState).HasColumnName("authority_state").HasConversion<string>();
            entity.Property(x => x.SupersedesId).HasColumnName("supersedes_id");
            entity.Property(x => x.SupersededById).HasColumnName("superseded_by_id");
            entity.Property(x => x.ValidFrom).HasColumnName("valid_from");
            entity.Property(x => x.ValidUntil).HasColumnName("valid_until");
            entity.Property(x => x.SuccessorEvidenceId).HasColumnName("successor_evidence_id");
            entity.Property(x => x.SuccessorEvidenceRef).HasColumnName("successor_evidence_ref");
            entity.Property(x => x.IsReadOnly).HasColumnName("is_read_only");
            entity.Property(x => x.MetadataJson).HasColumnName("metadata_json");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.ProjectId, x.OwnerUserId, x.ExternalKey }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.Status });
            entity.HasIndex(x => new
            {
                x.TenantId,
                x.OwnerUserId,
                x.ProjectId,
                x.AuthorityState,
                x.ValidFrom,
                x.ValidUntil
            })
                .HasDatabaseName("ix_memory_items_authority_window");
            entity.HasIndex(x => x.SupersedesId)
                .IsUnique()
                .HasFilter("supersedes_id IS NOT NULL")
                .HasDatabaseName("ux_memory_items_supersedes_id");
            entity.HasIndex(x => x.SupersededById)
                .IsUnique()
                .HasFilter("superseded_by_id IS NOT NULL")
                .HasDatabaseName("ux_memory_items_superseded_by_id");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.SuccessorEvidenceId })
                .HasDatabaseName("ix_memory_items_successor_evidence");
            entity.HasOne(x => x.Supersedes)
                .WithMany()
                .HasForeignKey(x => x.SupersedesId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_memory_items_supersedes");
            entity.HasOne(x => x.SupersededBy)
                .WithMany()
                .HasForeignKey(x => x.SupersededById)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_memory_items_superseded_by");
            entity.HasOne(x => x.SuccessorEvidence)
                .WithMany()
                .HasForeignKey(x => x.SuccessorEvidenceId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_memory_items_successor_evidence");
            entity.HasMany(x => x.Revisions).WithOne(x => x.MemoryItem).HasForeignKey(x => x.MemoryItemId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Chunks).WithOne(x => x.MemoryItem).HasForeignKey(x => x.MemoryItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MemoryItemRevision>(entity =>
        {
            entity.ToTable("memory_item_revisions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.MemoryItemId).HasColumnName("memory_item_id");
            entity.Property(x => x.Version).HasColumnName("version");
            entity.Property(x => x.Title).HasColumnName("title");
            entity.Property(x => x.Content).HasColumnName("content");
            entity.Property(x => x.Summary).HasColumnName("summary");
            entity.Property(x => x.MetadataJson).HasColumnName("metadata_json");
            entity.Property(x => x.ChangedBy).HasColumnName("changed_by");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        modelBuilder.Entity<MemoryEditReceiptRecord>(entity =>
        {
            entity.ToTable("memory_edit_receipts");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ProjectKey).HasColumnName("project_key");
            entity.Property(x => x.MemoryItemId).HasColumnName("memory_item_id");
            entity.Property(x => x.RequestId).HasColumnName("request_id");
            entity.Property(x => x.RequestHash).HasColumnName("request_hash");
            entity.Property(x => x.HashVersion).HasColumnName("hash_version");
            entity.Property(x => x.PreviousVersion).HasColumnName("previous_version");
            entity.Property(x => x.Version).HasColumnName("version");
            entity.Property(x => x.RevisionId).HasColumnName("revision_id");
            entity.Property(x => x.CommittedAt).HasColumnName("committed_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectKey, x.MemoryItemId, x.RequestId })
                .HasDatabaseName("ux_memory_edit_receipt_scope_request").IsUnique();
        });

        modelBuilder.Entity<MemoryItemChunk>(entity =>
        {
            entity.ToTable("memory_item_chunks");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.MemoryItemId).HasColumnName("memory_item_id");
            entity.Property(x => x.ChunkKind).HasColumnName("chunk_kind").HasConversion<string>();
            entity.Property(x => x.ChunkIndex).HasColumnName("chunk_index");
            entity.Property(x => x.ChunkText).HasColumnName("chunk_text");
            entity.Property(x => x.MetadataJson).HasColumnName("metadata_json");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasMany(x => x.Vectors).WithOne(x => x.Chunk).HasForeignKey(x => x.ChunkId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MemoryChunkVector>(entity =>
        {
            entity.ToTable("memory_chunk_vectors");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.ChunkId).HasColumnName("chunk_id");
            entity.Property(x => x.ModelKey).HasColumnName("model_key");
            entity.Property(x => x.Dimension).HasColumnName("dimension");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        modelBuilder.Entity<MemoryLink>(entity =>
        {
            entity.ToTable("memory_links");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.FromId).HasColumnName("from_id");
            entity.Property(x => x.ToId).HasColumnName("to_id");
            entity.Property(x => x.LinkType).HasColumnName("link_type");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasOne(x => x.From).WithMany(x => x.OutgoingLinks).HasForeignKey(x => x.FromId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.To).WithMany(x => x.IncomingLinks).HasForeignKey(x => x.ToId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MemoryJob>(entity =>
        {
            entity.ToTable("memory_jobs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.JobType).HasColumnName("job_type").HasConversion<string>();
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.PayloadJson).HasColumnName("payload_json");
            entity.Property(x => x.Error).HasColumnName("error");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.StartedAt).HasColumnName("started_at");
            entity.Property(x => x.CompletedAt).HasColumnName("completed_at");
        });

        modelBuilder.Entity<MaintenanceRun>(entity =>
        {
            entity.ToTable("maintenance_runs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.MaintenanceType).HasColumnName("maintenance_type").HasConversion<string>();
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.StartedAt).HasColumnName("started_at");
            entity.Property(x => x.CompletedAt).HasColumnName("completed_at");
            entity.Property(x => x.TriggeredBy).HasColumnName("triggered_by");
            entity.Property(x => x.PolicyJson)
                .HasColumnName("policy_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.ResultJson)
                .HasColumnName("result_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.Error).HasColumnName("error");
            entity.HasIndex(x => x.StartedAt);
        });

        modelBuilder.Entity<RuntimeLogEntry>(entity =>
        {
            entity.ToTable("runtime_log_entries");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ServiceName).HasColumnName("service_name");
            entity.Property(x => x.Category).HasColumnName("category");
            entity.Property(x => x.Level).HasColumnName("level");
            entity.Property(x => x.Message).HasColumnName("message");
            entity.Property(x => x.Exception).HasColumnName("exception");
            entity.Property(x => x.TraceId).HasColumnName("trace_id");
            entity.Property(x => x.RequestId).HasColumnName("request_id");
            entity.Property(x => x.PayloadJson).HasColumnName("payload_json");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        modelBuilder.Entity<McpToolCallEvent>(entity =>
        {
            entity.ToTable("mcp_tool_call_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ServiceName).HasColumnName("service_name");
            entity.Property(x => x.ToolName).HasColumnName("tool_name");
            entity.Property(x => x.Success).HasColumnName("success");
            entity.Property(x => x.DurationMs).HasColumnName("duration_ms");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => x.CreatedAt);
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt });
            entity.HasIndex(x => new { x.ProjectId, x.CreatedAt });
        });

        modelBuilder.Entity<RetrievalEvent>(entity =>
        {
            entity.ToTable("retrieval_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Channel).HasColumnName("channel");
            entity.Property(x => x.EntryPoint).HasColumnName("entry_point");
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.QueryText).HasColumnName("query_text");
            entity.Property(x => x.QueryHash).HasColumnName("query_hash");
            entity.Property(x => x.QueryMode).HasColumnName("query_mode");
            entity.Property(x => x.IncludedProjectIds).HasColumnName("included_project_ids").HasColumnType("text[]");
            entity.Property(x => x.UseSummaryLayer).HasColumnName("use_summary_layer");
            entity.Property(x => x.Limit).HasColumnName("result_limit");
            entity.Property(x => x.CacheHit).HasColumnName("cache_hit");
            entity.Property(x => x.ResultCount).HasColumnName("result_count");
            entity.Property(x => x.DurationMs).HasColumnName("duration_ms");
            entity.Property(x => x.Success).HasColumnName("success");
            entity.Property(x => x.Error).HasColumnName("error");
            entity.Property(x => x.TraceId).HasColumnName("trace_id");
            entity.Property(x => x.RequestId).HasColumnName("request_id");
            entity.Property(x => x.MetadataJson)
                .HasColumnName("metadata_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasMany(x => x.Hits).WithOne(x => x.RetrievalEvent).HasForeignKey(x => x.RetrievalEventId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RetrievalHit>(entity =>
        {
            entity.ToTable("retrieval_hits");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.RetrievalEventId).HasColumnName("retrieval_event_id");
            entity.Property(x => x.Rank).HasColumnName("rank");
            entity.Property(x => x.MemoryId).HasColumnName("memory_id");
            entity.Property(x => x.Title).HasColumnName("title");
            entity.Property(x => x.MemoryType).HasColumnName("memory_type");
            entity.Property(x => x.SourceType).HasColumnName("source_type");
            entity.Property(x => x.SourceRef).HasColumnName("source_ref");
            entity.Property(x => x.Score).HasColumnName("score");
            entity.Property(x => x.Excerpt).HasColumnName("excerpt");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.CreatedAt, x.RetrievalEventId })
                .HasDatabaseName("ix_retrieval_hits_created_at_event_id");
        });

        modelBuilder.Entity<RetrievalTelemetryDailySummary>(entity =>
        {
            entity.ToTable("retrieval_telemetry_daily_summaries");
            entity.HasKey(x => new { x.SummaryDate, x.TenantId, x.OwnerUserId, x.ProjectId, x.Channel, x.EntryPoint, x.Purpose, x.QueryMode });
            entity.Property(x => x.SummaryDate).HasColumnName("summary_date");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Channel).HasColumnName("channel");
            entity.Property(x => x.EntryPoint).HasColumnName("entry_point");
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.QueryMode).HasColumnName("query_mode");
            entity.Property(x => x.RequestCount).HasColumnName("request_count");
            entity.Property(x => x.SuccessCount).HasColumnName("success_count");
            entity.Property(x => x.ErrorCount).HasColumnName("error_count");
            entity.Property(x => x.ZeroResultCount).HasColumnName("zero_result_count");
            entity.Property(x => x.CacheHitCount).HasColumnName("cache_hit_count");
            entity.Property(x => x.ResultCountSum).HasColumnName("result_count_sum");
            entity.Property(x => x.DurationMsSum).HasColumnName("duration_ms_sum");
            entity.Property(x => x.DurationMsMax).HasColumnName("duration_ms_max");
            entity.Property(x => x.DurationMsP95).HasColumnName("duration_ms_p95");
            entity.Property(x => x.FirstSeenAt).HasColumnName("first_seen_at");
            entity.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => x.SummaryDate);
            entity.HasIndex(x => new { x.ProjectId, x.EntryPoint, x.SummaryDate });
        });

        modelBuilder.Entity<RetrievalTelemetryDailyHitSummary>(entity =>
        {
            entity.ToTable("retrieval_telemetry_daily_hit_summaries");
            entity.HasKey(x => new { x.SummaryDate, x.TenantId, x.OwnerUserId, x.ProjectId, x.EntryPoint, x.MemoryId, x.SourceRef });
            entity.Property(x => x.SummaryDate).HasColumnName("summary_date");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.EntryPoint).HasColumnName("entry_point");
            entity.Property(x => x.MemoryId).HasColumnName("memory_id");
            entity.Property(x => x.Title).HasColumnName("title");
            entity.Property(x => x.MemoryType).HasColumnName("memory_type");
            entity.Property(x => x.SourceType).HasColumnName("source_type");
            entity.Property(x => x.SourceRef).HasColumnName("source_ref");
            entity.Property(x => x.HitCount).HasColumnName("hit_count");
            entity.Property(x => x.BestRank).HasColumnName("best_rank");
            entity.Property(x => x.BestScore).HasColumnName("best_score");
            entity.Property(x => x.AverageScore).HasColumnName("average_score");
            entity.Property(x => x.FirstSeenAt).HasColumnName("first_seen_at");
            entity.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => x.SummaryDate);
            entity.HasIndex(x => new { x.ProjectId, x.EntryPoint, x.SummaryDate, x.HitCount });
        });

        modelBuilder.Entity<EmbeddingUsageHourly>(entity =>
        {
            entity.ToTable("embedding_usage_hourly");
            entity.HasKey(x => new { x.BucketStartUtc, x.ServiceName, x.Provider, x.Profile, x.Purpose, x.SourceKind, x.MaxTokens });
            entity.Property(x => x.BucketStartUtc).HasColumnName("bucket_start_utc");
            entity.Property(x => x.ServiceName).HasColumnName("service_name");
            entity.Property(x => x.Provider).HasColumnName("provider");
            entity.Property(x => x.Profile).HasColumnName("profile");
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.SourceKind).HasColumnName("source_kind");
            entity.Property(x => x.MaxTokens).HasColumnName("max_tokens");
            entity.Property(x => x.TotalInputs).HasColumnName("total_inputs");
            entity.Property(x => x.TruncatedInputs).HasColumnName("truncated_inputs");
            entity.Property(x => x.TotalTokenCount).HasColumnName("total_token_count");
            entity.Property(x => x.TotalTruncatedTokens).HasColumnName("total_truncated_tokens");
            entity.Property(x => x.MaxTokenCount).HasColumnName("max_token_count");
            entity.Property(x => x.HistogramJson)
                .HasColumnName("histogram_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.FirstSeenAt).HasColumnName("first_seen_at");
            entity.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => x.BucketStartUtc);
            entity.HasIndex(x => new { x.ServiceName, x.Profile, x.Purpose, x.SourceKind, x.BucketStartUtc });
        });

        modelBuilder.Entity<LogIngestionCheckpoint>(entity =>
        {
            entity.ToTable("log_ingestion_checkpoints");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.ServiceName).HasColumnName("service_name");
            entity.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
        });

        modelBuilder.Entity<SourceConnection>(entity =>
        {
            entity.ToTable("source_connections");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Name).HasColumnName("name");
            entity.Property(x => x.SourceKind).HasColumnName("source_kind").HasConversion<string>();
            entity.Property(x => x.Enabled).HasColumnName("enabled");
            entity.Property(x => x.ConfigJson)
                .HasColumnName("config_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.SecretJsonProtected).HasColumnName("secret_json_protected");
            entity.Property(x => x.Revision).HasColumnName("revision").IsConcurrencyToken();
            entity.Property(x => x.LastCursor).HasColumnName("last_cursor");
            entity.Property(x => x.LastSuccessfulSyncAt).HasColumnName("last_successful_sync_at");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.Name }).IsUnique();
            entity.HasMany(x => x.SyncRuns).WithOne(x => x.SourceConnection).HasForeignKey(x => x.SourceConnectionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SourceSyncRun>(entity =>
        {
            entity.ToTable("source_sync_runs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SourceConnectionId).HasColumnName("source_connection_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Trigger).HasColumnName("trigger").HasConversion<string>();
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.ScannedCount).HasColumnName("scanned_count");
            entity.Property(x => x.UpsertedCount).HasColumnName("upserted_count");
            entity.Property(x => x.ArchivedCount).HasColumnName("archived_count");
            entity.Property(x => x.ErrorCount).HasColumnName("error_count");
            entity.Property(x => x.CursorBefore).HasColumnName("cursor_before");
            entity.Property(x => x.CursorAfter).HasColumnName("cursor_after");
            entity.Property(x => x.Error).HasColumnName("error");
            entity.Property(x => x.StartedAt).HasColumnName("started_at");
            entity.Property(x => x.CompletedAt).HasColumnName("completed_at");
        });

        modelBuilder.Entity<GovernanceFinding>(entity =>
        {
            entity.ToTable("governance_findings");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.SourceConnectionId).HasColumnName("source_connection_id");
            entity.Property(x => x.PrimaryMemoryId).HasColumnName("primary_memory_id");
            entity.Property(x => x.SecondaryMemoryId).HasColumnName("secondary_memory_id");
            entity.Property(x => x.Type).HasColumnName("type").HasConversion<string>();
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.Title).HasColumnName("title");
            entity.Property(x => x.Summary).HasColumnName("summary");
            entity.Property(x => x.DetailsJson)
                .HasColumnName("details_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.DedupKey).HasColumnName("dedup_key");
            entity.Property(x => x.GovernanceReason).HasColumnName("governance_reason");
            entity.Property(x => x.GovernanceRunId).HasColumnName("governance_run_id");
            entity.Property(x => x.GovernanceActor).HasColumnName("governance_actor");
            entity.Property(x => x.GovernanceRetryCount).HasColumnName("governance_retry_count");
            entity.Property(x => x.GovernanceUpdatedAt).HasColumnName("governance_updated_at");
            entity.Property(x => x.GovernanceEvidenceFingerprint).HasColumnName("governance_evidence_fingerprint");
            entity.Property(x => x.GovernancePolicyVersion).HasColumnName("governance_policy_version");
            entity.Property(x => x.GovernanceBlockedAt).HasColumnName("governance_blocked_at");
            entity.Property(x => x.GovernanceLastReevaluatedAt).HasColumnName("governance_last_reevaluated_at");
            entity.Property(x => x.GovernanceLastEvidenceChangedAt).HasColumnName("governance_last_evidence_changed_at");
            entity.Property(x => x.GovernanceBlockingLayer).HasColumnName("governance_blocking_layer");
            entity.Property(x => x.GovernanceReasonClass).HasColumnName("governance_reason_class");
            entity.Property(x => x.GovernanceRelatedTool).HasColumnName("governance_related_tool");
            entity.Property(x => x.GovernanceEvidenceChangedSinceBlock).HasColumnName("governance_evidence_changed_since_block");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.DedupKey }).IsUnique();
        });

        modelBuilder.Entity<EvaluationSuite>(entity =>
        {
            entity.ToTable("evaluation_suites");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Name).HasColumnName("name");
            entity.Property(x => x.Description).HasColumnName("description");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasMany(x => x.Cases).WithOne(x => x.Suite).HasForeignKey(x => x.SuiteId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Runs).WithOne(x => x.Suite).HasForeignKey(x => x.SuiteId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EvaluationCase>(entity =>
        {
            entity.ToTable("evaluation_cases");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SuiteId).HasColumnName("suite_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ScenarioLabel).HasColumnName("scenario_label");
            entity.Property(x => x.Query).HasColumnName("query");
            entity.Property(x => x.ExpectedMemoryIds).HasColumnName("expected_memory_ids").HasColumnType("text[]");
            entity.Property(x => x.ExpectedExternalKeys).HasColumnName("expected_external_keys").HasColumnType("text[]");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasMany(x => x.RunItems).WithOne(x => x.Case).HasForeignKey(x => x.CaseId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EvaluationRun>(entity =>
        {
            entity.ToTable("evaluation_runs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SuiteId).HasColumnName("suite_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.EmbeddingProfile).HasColumnName("embedding_profile");
            entity.Property(x => x.QueryMode).HasColumnName("query_mode");
            entity.Property(x => x.UseSummaryLayer).HasColumnName("use_summary_layer");
            entity.Property(x => x.TopK).HasColumnName("top_k");
            entity.Property(x => x.HitRate).HasColumnName("hit_rate");
            entity.Property(x => x.RecallAtK).HasColumnName("recall_at_k");
            entity.Property(x => x.MeanReciprocalRank).HasColumnName("mean_reciprocal_rank");
            entity.Property(x => x.AverageLatencyMs).HasColumnName("average_latency_ms");
            entity.Property(x => x.Error).HasColumnName("error");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.StartedAt).HasColumnName("started_at");
            entity.Property(x => x.CompletedAt).HasColumnName("completed_at");
            entity.HasMany(x => x.Items).WithOne(x => x.Run).HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EvaluationRunItem>(entity =>
        {
            entity.ToTable("evaluation_run_items");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.RunId).HasColumnName("run_id");
            entity.Property(x => x.CaseId).HasColumnName("case_id");
            entity.Property(x => x.Query).HasColumnName("query");
            entity.Property(x => x.ScenarioLabel).HasColumnName("scenario_label");
            entity.Property(x => x.ExpectedMemoryIds).HasColumnName("expected_memory_ids").HasColumnType("text[]");
            entity.Property(x => x.ExpectedExternalKeys).HasColumnName("expected_external_keys").HasColumnType("text[]");
            entity.Property(x => x.HitMemoryIds).HasColumnName("hit_memory_ids").HasColumnType("text[]");
            entity.Property(x => x.HitExternalKeys).HasColumnName("hit_external_keys").HasColumnType("text[]");
            entity.Property(x => x.HitAtK).HasColumnName("hit_at_k");
            entity.Property(x => x.RecallAtK).HasColumnName("recall_at_k");
            entity.Property(x => x.ReciprocalRank).HasColumnName("reciprocal_rank");
            entity.Property(x => x.LatencyMs).HasColumnName("latency_ms");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        modelBuilder.Entity<SuggestedAction>(entity =>
        {
            entity.ToTable("suggested_actions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Type).HasColumnName("type").HasConversion<string>();
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.Title).HasColumnName("title");
            entity.Property(x => x.Summary).HasColumnName("summary");
            entity.Property(x => x.PayloadJson)
                .HasColumnName("payload_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.DedupKey).HasColumnName("dedup_key");
            entity.Property(x => x.Error).HasColumnName("error");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.ExecutedAt).HasColumnName("executed_at");
            entity.HasIndex(x => new { x.ProjectId, x.Type, x.DedupKey });
        });

        modelBuilder.Entity<ConversationSession>(entity =>
        {
            entity.ToTable("conversation_sessions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ConversationId).HasColumnName("conversation_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ProjectName).HasColumnName("project_name");
            entity.Property(x => x.TaskId).HasColumnName("task_id");
            entity.Property(x => x.SourceSystem).HasColumnName("source_system");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.LastTurnId).HasColumnName("last_turn_id");
            entity.Property(x => x.StartedAt).HasColumnName("started_at");
            entity.Property(x => x.LastCheckpointAt).HasColumnName("last_checkpoint_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.SourceSystem, x.ConversationId })
                .IsUnique()
                .HasFilter("tenant_id IS NOT NULL AND owner_user_id IS NOT NULL")
                .HasDatabaseName("ix_conversation_sessions_source_conversation");
            entity.HasMany(x => x.Checkpoints).WithOne(x => x.Session).HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Insights).WithOne(x => x.Session).HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ConversationCheckpoint>(entity =>
        {
            entity.ToTable("conversation_checkpoints");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SessionId).HasColumnName("session_id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ConversationId).HasColumnName("conversation_id");
            entity.Property(x => x.TurnId).HasColumnName("turn_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ProjectName).HasColumnName("project_name");
            entity.Property(x => x.TaskId).HasColumnName("task_id");
            entity.Property(x => x.SourceSystem).HasColumnName("source_system");
            entity.Property(x => x.EventType).HasColumnName("event_type").HasConversion<string>();
            entity.Property(x => x.SourceKind).HasColumnName("source_kind").HasConversion<string>();
            entity.Property(x => x.SourceRef).HasColumnName("source_ref");
            entity.Property(x => x.UserMessageSummary).HasColumnName("user_message_summary");
            entity.Property(x => x.AgentMessageSummary).HasColumnName("agent_message_summary");
            entity.Property(x => x.ToolCallsJson)
                .HasColumnName("tool_calls_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.SessionSummary).HasColumnName("session_summary");
            entity.Property(x => x.ShortExcerpt).HasColumnName("short_excerpt");
            entity.Property(x => x.DedupKey).HasColumnName("dedup_key");
            entity.Property(x => x.MetadataJson)
                .HasColumnName("metadata_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.DedupKey })
                .IsUnique()
                .HasFilter("tenant_id IS NOT NULL AND owner_user_id IS NOT NULL")
                .HasDatabaseName("ix_conversation_checkpoints_dedup_key");
            entity.HasMany(x => x.Insights).WithOne(x => x.Checkpoint).HasForeignKey(x => x.CheckpointId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ConversationInsight>(entity =>
        {
            entity.ToTable("conversation_insights", table =>
            {
                table.HasCheckConstraint("ck_conversation_insights_importance_normalized", "importance >= 0 AND importance <= 1");
                table.HasCheckConstraint("ck_conversation_insights_confidence_normalized", "confidence >= 0 AND confidence <= 1");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SessionId).HasColumnName("session_id");
            entity.Property(x => x.CheckpointId).HasColumnName("checkpoint_id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ConversationId).HasColumnName("conversation_id");
            entity.Property(x => x.TurnId).HasColumnName("turn_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ProjectName).HasColumnName("project_name");
            entity.Property(x => x.TaskId).HasColumnName("task_id");
            entity.Property(x => x.SourceSystem).HasColumnName("source_system");
            entity.Property(x => x.SourceKind).HasColumnName("source_kind").HasConversion<string>();
            entity.Property(x => x.InsightType).HasColumnName("insight_type").HasConversion<string>();
            entity.Property(x => x.Title).HasColumnName("title");
            entity.Property(x => x.Content).HasColumnName("content");
            entity.Property(x => x.Summary).HasColumnName("summary");
            entity.Property(x => x.SourceRef).HasColumnName("source_ref");
            entity.Property(x => x.Tags).HasColumnName("tags").HasColumnType("text[]");
            entity.Property(x => x.Importance).HasColumnName("importance");
            entity.Property(x => x.Confidence).HasColumnName("confidence");
            entity.Property(x => x.DedupKey).HasColumnName("dedup_key");
            entity.Property(x => x.PromotionStatus).HasColumnName("promotion_status").HasConversion<string>();
            entity.Property(x => x.PromotedMemoryId).HasColumnName("promoted_memory_id");
            entity.Property(x => x.Error).HasColumnName("error");
            entity.Property(x => x.GovernanceReason).HasColumnName("governance_reason");
            entity.Property(x => x.GovernanceRunId).HasColumnName("governance_run_id");
            entity.Property(x => x.GovernanceRetryCount).HasColumnName("governance_retry_count");
            entity.Property(x => x.GovernanceUpdatedAt).HasColumnName("governance_updated_at");
            entity.Property(x => x.GovernanceEvidenceFingerprint).HasColumnName("governance_evidence_fingerprint");
            entity.Property(x => x.GovernancePolicyVersion).HasColumnName("governance_policy_version");
            entity.Property(x => x.GovernanceBlockedAt).HasColumnName("governance_blocked_at");
            entity.Property(x => x.GovernanceLastReevaluatedAt).HasColumnName("governance_last_reevaluated_at");
            entity.Property(x => x.GovernanceLastEvidenceChangedAt).HasColumnName("governance_last_evidence_changed_at");
            entity.Property(x => x.GovernanceBlockingLayer).HasColumnName("governance_blocking_layer");
            entity.Property(x => x.GovernanceReasonClass).HasColumnName("governance_reason_class");
            entity.Property(x => x.GovernanceRelatedTool).HasColumnName("governance_related_tool");
            entity.Property(x => x.GovernanceEvidenceChangedSinceBlock).HasColumnName("governance_evidence_changed_since_block");
            entity.Property(x => x.MetadataJson)
                .HasColumnName("metadata_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.DedupKey })
                .IsUnique()
                .HasFilter("tenant_id IS NOT NULL AND owner_user_id IS NOT NULL")
                .HasDatabaseName("ix_conversation_insights_dedup_key");
        });

        modelBuilder.Entity<ConversationAdjudication>(entity =>
        {
            entity.ToTable("conversation_adjudications");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.InsightId).HasColumnName("insight_id");
            entity.Property(x => x.RequestHash).HasColumnName("request_hash");
            entity.Property(x => x.EvidenceFingerprint).HasColumnName("evidence_fingerprint");
            entity.Property(x => x.Action).HasColumnName("action");
            entity.Property(x => x.Outcome).HasColumnName("outcome");
            entity.Property(x => x.PreviousStatus).HasColumnName("previous_status");
            entity.Property(x => x.ResultStatus).HasColumnName("result_status");
            entity.Property(x => x.Reason).HasColumnName("reason");
            entity.Property(x => x.GovernanceRunId).HasColumnName("governance_run_id");
            entity.Property(x => x.Actor).HasColumnName("actor");
            entity.Property(x => x.SourceUpdatedAt).HasColumnName("source_updated_at");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.InsightId, x.CreatedAt })
                .HasDatabaseName("ix_conversation_adjudications_owner_insight");
        });

        modelBuilder.Entity<KnowledgeGovernanceSnapshot>(entity =>
        {
            entity.ToTable("knowledge_governance_snapshots");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.GovernanceRunId).HasColumnName("governance_run_id");
            entity.Property(x => x.IsReReview).HasColumnName("is_re_review");
            entity.Property(x => x.Generation).HasColumnName("generation");
            entity.Property(x => x.ProjectSetHash).HasColumnName("project_set_hash");
            entity.Property(x => x.ProjectIdsJson).HasColumnName("project_ids_json").HasColumnType("jsonb");
            entity.Property(x => x.ResultJson).HasColumnName("result_json").HasColumnType("jsonb");
            entity.Property(x => x.TotalCount).HasColumnName("total_count");
            entity.Property(x => x.ScannedCount).HasColumnName("scanned_count");
            entity.Property(x => x.CoverageComplete).HasColumnName("coverage_complete");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.CompletedAt).HasColumnName("completed_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.GovernanceRunId, x.IsReReview, x.Generation }).IsUnique();
        });

        modelBuilder.Entity<GovernanceBatchRun>(entity =>
        {
            entity.ToTable("governance_batch_runs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.GovernanceRunId).HasColumnName("governance_run_id");
            entity.Property(x => x.SnapshotToken).HasColumnName("snapshot_token");
            entity.Property(x => x.ProjectSetHash).HasColumnName("project_set_hash");
            entity.Property(x => x.ProjectIdsJson).HasColumnName("project_ids_json").HasColumnType("jsonb");
            entity.Property(x => x.PlanJson).HasColumnName("plan_json").HasColumnType("jsonb");
            entity.Property(x => x.LastCursor).HasColumnName("last_cursor");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.GovernanceRunId, x.SnapshotToken }).IsUnique();
            entity.HasMany(x => x.Executions).WithOne(x => x.Run).HasForeignKey(x => x.GovernanceBatchRunId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GovernanceBatchExecution>(entity =>
        {
            entity.ToTable("governance_batch_executions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.GovernanceBatchRunId).HasColumnName("governance_batch_run_id");
            entity.Property(x => x.RequestHash).HasColumnName("request_hash");
            entity.Property(x => x.RequestJson).HasColumnName("request_json").HasColumnType("jsonb");
            entity.Property(x => x.CursorBefore).HasColumnName("cursor_before");
            entity.Property(x => x.CursorAfter).HasColumnName("cursor_after");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.ResultJson).HasColumnName("result_json").HasColumnType("jsonb");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.CompletedAt).HasColumnName("completed_at");
            entity.HasIndex(x => new { x.GovernanceBatchRunId, x.RequestHash }).IsUnique();
        });

        modelBuilder.Entity<MemoryRetentionState>(entity =>
        {
            entity.ToTable("memory_retention_states");
            entity.HasKey(x => x.ResourceId);
            entity.Property(x => x.ResourceId).HasColumnName("resource_id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ResourceType).HasColumnName("resource_type");
            entity.Property(x => x.Classification).HasColumnName("classification");
            entity.Property(x => x.PolicyKind).HasColumnName("policy_kind");
            entity.Property(x => x.PolicyVersion).HasColumnName("policy_version");
            entity.Property(x => x.GracePeriodDays).HasColumnName("grace_period_days");
            entity.Property(x => x.LifecycleStatus).HasColumnName("lifecycle_status");
            entity.Property(x => x.QuarantinedAt).HasColumnName("quarantined_at");
            entity.Property(x => x.DeleteEligibleAt).HasColumnName("delete_eligible_at");
            entity.Property(x => x.LastRevalidatedAt).HasColumnName("last_revalidated_at");
            entity.Property(x => x.EvidenceFingerprint).HasColumnName("evidence_fingerprint");
            entity.Property(x => x.ReasonCodesJson).HasColumnName("reason_codes_json").HasColumnType("jsonb");
            entity.Property(x => x.BlockedReasonsJson).HasColumnName("blocked_reasons_json").HasColumnType("jsonb");
            entity.Property(x => x.ReplacementResourceId).HasColumnName("replacement_resource_id");
            entity.Property(x => x.GovernanceRunId).HasColumnName("governance_run_id");
            entity.Property(x => x.ClaimToken).HasColumnName("claim_token");
            entity.Property(x => x.ClaimedAt).HasColumnName("claimed_at");
            entity.Property(x => x.ClaimAttemptCount).HasColumnName("claim_attempt_count");
            entity.Property(x => x.ClaimLastError).HasColumnName("claim_last_error");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.LifecycleStatus });
            entity.HasIndex(x => new { x.LifecycleStatus, x.DeleteEligibleAt, x.ClaimedAt });
        });

        modelBuilder.Entity<ResourceTombstone>(entity =>
        {
            entity.ToTable("resource_tombstones");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.ResourceId).HasColumnName("resource_id");
            entity.Property(x => x.ResourceType).HasColumnName("resource_type");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ContentHash).HasColumnName("content_hash");
            entity.Property(x => x.Classification).HasColumnName("classification");
            entity.Property(x => x.ArchivedAt).HasColumnName("archived_at");
            entity.Property(x => x.DeletedAt).HasColumnName("deleted_at");
            entity.Property(x => x.RetentionPolicyVersion).HasColumnName("retention_policy_version");
            entity.Property(x => x.ReasonCodesJson).HasColumnName("reason_codes_json").HasColumnType("jsonb");
            entity.Property(x => x.ReplacementResourceId).HasColumnName("replacement_resource_id");
            entity.Property(x => x.GovernanceRunId).HasColumnName("governance_run_id");
            entity.Property(x => x.AuditId).HasColumnName("audit_id");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ResourceType, x.ResourceId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.DeletedAt });
        });

        modelBuilder.Entity<GovernanceRunReceipt>(entity =>
        {
            entity.ToTable("governance_run_receipts");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.EventSequence).HasColumnName("event_sequence").ValueGeneratedOnAdd();
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.GovernanceRunId).HasColumnName("governance_run_id");
            entity.Property(x => x.EventKey).HasColumnName("event_key");
            entity.Property(x => x.Actor).HasColumnName("actor");
            entity.Property(x => x.ExecutionMode).HasColumnName("execution_mode");
            entity.Property(x => x.StartedAt).HasColumnName("started_at");
            entity.Property(x => x.CompletedAt).HasColumnName("completed_at");
            entity.Property(x => x.ToolContractVersion).HasColumnName("tool_contract_version");
            entity.Property(x => x.SchemaHash).HasColumnName("schema_hash");
            entity.Property(x => x.PublishedCatalogVersion).HasColumnName("published_catalog_version");
            entity.Property(x => x.RuntimeEvidenceVersion).HasColumnName("runtime_evidence_version");
            entity.Property(x => x.RuntimeServiceName).HasColumnName("runtime_service_name");
            entity.Property(x => x.RuntimeBuildVersion).HasColumnName("runtime_build_version");
            entity.Property(x => x.RuntimeBuildTimestampUtc).HasColumnName("runtime_build_timestamp_utc");
            entity.Property(x => x.RuntimeDerivedIdentity).HasColumnName("runtime_derived_identity");
            entity.Property(x => x.RuntimeIdentityHash).HasColumnName("runtime_identity_hash");
            entity.Property(x => x.InitialSnapshotToken).HasColumnName("initial_snapshot_token");
            entity.Property(x => x.FinalSnapshotToken).HasColumnName("final_snapshot_token");
            entity.Property(x => x.CoverageComplete).HasColumnName("coverage_complete");
            entity.Property(x => x.AcceptanceEvidenceVersion).HasColumnName("acceptance_evidence_version");
            entity.Property(x => x.AuthorizedDurableMemoryCount).HasColumnName("authorized_durable_memory_count");
            entity.Property(x => x.CoveredDurableMemoryCount).HasColumnName("covered_durable_memory_count");
            entity.Property(x => x.ScannedDurableMemoryCount).HasColumnName("scanned_durable_memory_count");
            entity.Property(x => x.TotalDurableMemoryCount).HasColumnName("total_durable_memory_count");
            entity.Property(x => x.SharedScopeOccurrences).HasColumnName("shared_scope_occurrences");
            entity.Property(x => x.UserScopeOccurrences).HasColumnName("user_scope_occurrences");
            entity.Property(x => x.UserScopeHandledSeparately).HasColumnName("user_scope_handled_separately");
            entity.Property(x => x.CountInvariantSatisfied).HasColumnName("count_invariant_satisfied");
            entity.Property(x => x.InitialGovernanceActionable).HasColumnName("initial_governance_actionable");
            entity.Property(x => x.FinalGovernanceActionable).HasColumnName("final_governance_actionable");
            entity.Property(x => x.CandidateCount).HasColumnName("candidate_count");
            entity.Property(x => x.ExecutionActionableCount).HasColumnName("execution_actionable_count");
            entity.Property(x => x.GovernedExceptionCount).HasColumnName("governed_exception_count");
            entity.Property(x => x.Applied).HasColumnName("applied");
            entity.Property(x => x.Failed).HasColumnName("failed");
            entity.Property(x => x.Deferred).HasColumnName("deferred");
            entity.Property(x => x.RequiresUserDecision).HasColumnName("requires_user_decision");
            entity.Property(x => x.HostBlocked).HasColumnName("host_blocked");
            entity.Property(x => x.ExceptionNew).HasColumnName("exception_new");
            entity.Property(x => x.ExceptionResolved).HasColumnName("exception_resolved");
            entity.Property(x => x.ExceptionUnchanged).HasColumnName("exception_unchanged");
            entity.Property(x => x.ExceptionEscalated).HasColumnName("exception_escalated");
            entity.Property(x => x.GovernedExceptionStatesJson).HasColumnName("governed_exception_states_json").HasColumnType("jsonb");
            entity.Property(x => x.Quarantined).HasColumnName("quarantined");
            entity.Property(x => x.DeleteEligible).HasColumnName("delete_eligible");
            entity.Property(x => x.DeleteMatured).HasColumnName("delete_matured");
            entity.Property(x => x.AutoDeleted).HasColumnName("auto_deleted");
            entity.Property(x => x.DeleteCancelled).HasColumnName("delete_cancelled");
            entity.Property(x => x.Tombstoned).HasColumnName("tombstoned");
            entity.Property(x => x.SemanticAutoResolved).HasColumnName("semantic_auto_resolved");
            entity.Property(x => x.BusinessWorkItemActionable).HasColumnName("business_work_item_actionable");
            entity.Property(x => x.SkillCoverageJson).HasColumnName("skill_coverage_json").HasColumnType("jsonb");
            entity.Property(x => x.SkillSignalCountsJson).HasColumnName("skill_signal_counts_json").HasColumnType("jsonb");
            entity.Property(x => x.FinalConvergenceStatus).HasColumnName("final_convergence_status");
            entity.Property(x => x.StoppedReason).HasColumnName("stopped_reason");
            entity.Property(x => x.EventType).HasColumnName("event_type");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.LatestBatchReceived).HasColumnName("latest_batch_received");
            entity.Property(x => x.RequestIdentityHash).HasColumnName("request_identity_hash");
            entity.Property(x => x.RequestHash).HasColumnName("request_hash");
            entity.Property(x => x.FailurePhase).HasColumnName("failure_phase");
            entity.Property(x => x.AuditIdsJson).HasColumnName("audit_ids_json").HasColumnType("jsonb");
            entity.Property(x => x.ProjectIdsJson).HasColumnName("project_ids_json").HasColumnType("jsonb");
            entity.Property(x => x.IsReplay).HasColumnName("is_replay");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.GovernanceRunId, x.EventKey }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.CompletedAt });
        });

        modelBuilder.Entity<ScheduledGovernanceReliabilityRun>(entity =>
        {
            entity.ToTable("scheduled_governance_reliability_runs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.GovernanceRunId).HasColumnName("governance_run_id");
            entity.Property(x => x.ReceiptId).HasColumnName("receipt_id");
            entity.Property(x => x.ReceiptEventSequence)
                .HasColumnName("receipt_event_sequence")
                .IsConcurrencyToken();
            entity.Property(x => x.ExecutionMode).HasColumnName("execution_mode");
            entity.Property(x => x.IsReplay).HasColumnName("is_replay");
            entity.Property(x => x.ReplayProjectionCount).HasColumnName("replay_projection_count");
            entity.Property(x => x.ReplayReceiptIdsJson)
                .HasColumnName("replay_receipt_ids_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.ObservedAtUtc).HasColumnName("observed_at_utc");
            entity.Property(x => x.ExpectedAtUtc).HasColumnName("expected_at_utc");
            entity.Property(x => x.SignedDriftTicks).HasColumnName("signed_drift_ticks");
            entity.Property(x => x.AbsoluteDriftTicks).HasColumnName("absolute_drift_ticks");
            entity.Property(x => x.DriftWithinTolerance).HasColumnName("drift_within_tolerance");
            entity.Property(x => x.CountedTowardGate).HasColumnName("counted_toward_gate");
            entity.Property(x => x.Qualifies).HasColumnName("qualifies");
            entity.Property(x => x.IsIgnored).HasColumnName("is_ignored");
            entity.Property(x => x.IsFailed).HasColumnName("is_failed");
            entity.Property(x => x.NaturalOriginStatus).HasColumnName("natural_origin_status");
            entity.Property(x => x.PlatformSignedNaturalOriginAttested).HasColumnName("platform_signed_natural_origin_attested");
            entity.Property(x => x.EvidenceBoundary).HasColumnName("evidence_boundary");
            entity.Property(x => x.ReasonsJson)
                .HasColumnName("reasons_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.ProjectionJson)
                .HasColumnName("projection_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.IntendedTimeZoneId).HasColumnName("intended_time_zone_id");
            entity.Property(x => x.SchedulerTimeZoneId).HasColumnName("scheduler_time_zone_id");
            entity.Property(x => x.CadenceTicks).HasColumnName("cadence_ticks");
            entity.Property(x => x.IntendedLocalRunTimesJson)
                .HasColumnName("intended_local_run_times_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.SchedulerLocalRunTimesJson)
                .HasColumnName("scheduler_local_run_times_json")
                .HasColumnType("jsonb")
                .HasConversion(JsonDocumentConverter, JsonStringComparer);
            entity.Property(x => x.CompensationDescription).HasColumnName("compensation_description");
            entity.Property(x => x.ResetReason).HasColumnName("reset_reason");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.GovernanceRunId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ObservedAtUtc });
        });

        modelBuilder.Entity<NaturalOriginEvidenceLedgerEntry>(entity =>
        {
            entity.ToTable("natural_origin_evidence_ledger");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.EvidenceKind).HasColumnName("evidence_kind").HasConversion<string>();
            entity.Property(x => x.Issuer).HasColumnName("issuer");
            entity.Property(x => x.Environment).HasColumnName("environment");
            entity.Property(x => x.KeyId).HasColumnName("key_id");
            entity.Property(x => x.Algorithm).HasColumnName("algorithm");
            entity.Property(x => x.EvidenceVersion).HasColumnName("evidence_version");
            entity.Property(x => x.JtiHash).HasColumnName("jti_hash");
            entity.Property(x => x.SourceSystem).HasColumnName("source_system");
            entity.Property(x => x.SourceEventIdHash).HasColumnName("source_event_id_hash");
            entity.Property(x => x.SourceSequence).HasColumnName("source_sequence");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectScopeHash).HasColumnName("project_scope_hash");
            entity.Property(x => x.TriggerKind).HasColumnName("trigger_kind");
            entity.Property(x => x.Audience).HasColumnName("audience");
            entity.Property(x => x.ActorBindingHash).HasColumnName("actor_binding_hash");
            entity.Property(x => x.TaskBindingHash).HasColumnName("task_binding_hash");
            entity.Property(x => x.AutomationBindingHash).HasColumnName("automation_binding_hash");
            entity.Property(x => x.GovernanceRunIdHash).HasColumnName("governance_run_id_hash");
            entity.Property(x => x.SlotIdHash).HasColumnName("slot_id_hash");
            entity.Property(x => x.ExpectedAtUtc).HasColumnName("expected_at_utc");
            entity.Property(x => x.IssuedAtUtc).HasColumnName("issued_at_utc");
            entity.Property(x => x.ObservedAtUtc).HasColumnName("observed_at_utc");
            entity.Property(x => x.ExpiresAtUtc).HasColumnName("expires_at_utc");
            entity.Property(x => x.ScheduleDigest).HasColumnName("schedule_digest");
            entity.Property(x => x.ConfigurationDigest).HasColumnName("configuration_digest");
            entity.Property(x => x.RequestIdentityHash).HasColumnName("request_identity_hash");
            entity.Property(x => x.DispatchIdentityHash).HasColumnName("dispatch_identity_hash");
            entity.Property(x => x.ReceiptId).HasColumnName("receipt_id");
            entity.Property(x => x.ReceiptEventKeyHash).HasColumnName("receipt_event_key_hash");
            entity.Property(x => x.SignatureDigest).HasColumnName("signature_digest");
            entity.Property(x => x.TenantBindingHash).HasColumnName("tenant_binding_hash");
            entity.Property(x => x.ToolContractVersion).HasColumnName("tool_contract_version");
            entity.Property(x => x.SchemaHash).HasColumnName("schema_hash");
            entity.Property(x => x.PublishedCatalogVersion).HasColumnName("published_catalog_version");
            entity.Property(x => x.RuntimeIdentityHash).HasColumnName("runtime_identity_hash");
            entity.Property(x => x.VerificationStatus).HasColumnName("verification_status");
            entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
            entity.HasIndex(x => new { x.Issuer, x.JtiHash }).IsUnique();
            entity.HasIndex(x => new { x.SourceSystem, x.SourceEventIdHash }).IsUnique();
            entity.HasIndex(x => new
            {
                x.TenantId,
                x.OwnerUserId,
                x.GovernanceRunIdHash,
                x.SlotIdHash,
                x.EvidenceKind
            }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.GovernanceRunIdHash, x.ExpectedAtUtc });
        });

        modelBuilder.Entity<ScheduledGovernanceAuthorityEpoch>(entity =>
        {
            entity.ToTable("scheduled_governance_authority_epochs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.Environment).HasColumnName("environment");
            entity.Property(x => x.ConfigurationDigest).HasColumnName("configuration_digest");
            entity.Property(x => x.AuthorityEpochDigest).HasColumnName("authority_epoch_digest");
            entity.Property(x => x.Generation).HasColumnName("generation");
            entity.Property(x => x.PreviousAuthorityEpochDigest).HasColumnName("previous_authority_epoch_digest");
            entity.Property(x => x.PreviousGeneration).HasColumnName("previous_generation");
            entity.Property(x => x.RequestHash).HasColumnName("request_hash");
            entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.Environment, x.Generation }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.Environment, x.AuthorityEpochDigest }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.Environment, x.RequestHash }).IsUnique();
        });

        modelBuilder.Entity<ProjectHierarchy>(entity =>
        {
            entity.ToTable("project_hierarchies");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ParentProjectId).HasColumnName("parent_project_id");
            entity.Property(x => x.ChildProjectId).HasColumnName("child_project_id");
            entity.Property(x => x.Dimension).HasColumnName("dimension");
            entity.Property(x => x.AuthorizationInheritable).HasColumnName("authorization_inheritable");
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.Revision).IsConcurrencyToken();
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.Dimension, x.ParentProjectId, x.ChildProjectId }).IsUnique();
        });

        modelBuilder.Entity<ProjectSecurityRevision>(entity =>
        {
            entity.ToTable("project_security_revisions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.TopologyRevision).HasColumnName("topology_revision");
            entity.Property(x => x.PolicyRevision).HasColumnName("policy_revision");
            entity.Property(x => x.GrantRevision).HasColumnName("grant_revision");
            entity.Property(x => x.TagRevision).HasColumnName("tag_revision");
            entity.Property(x => x.TopologyRevision).IsConcurrencyToken();
            entity.Property(x => x.PolicyRevision).IsConcurrencyToken();
            entity.Property(x => x.GrantRevision).IsConcurrencyToken();
            entity.Property(x => x.TagRevision).IsConcurrencyToken();
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId }).IsUnique();
        });

        ConfigureAuthorizationRule<ProjectAuthorizationPolicy>(modelBuilder, "project_authorization_policies");
        ConfigureAuthorizationRule<ProjectExplicitGrant>(modelBuilder, "project_explicit_grants");

        modelBuilder.Entity<CanonicalTagDefinition>(entity =>
        {
            entity.ToTable("canonical_tag_definitions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.CanonicalName).HasColumnName("canonical_name");
            entity.Property(x => x.NormalizedName).HasColumnName("normalized_name");
            entity.Property(x => x.Description).HasColumnName("description");
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.RedirectToId).HasColumnName("redirect_to_id");
            entity.Property(x => x.Revision).HasColumnName("revision").IsConcurrencyToken();
            entity.Property(x => x.LastUsedAt).HasColumnName("last_used_at");
            entity.Property(x => x.LastValidatedAt).HasColumnName("last_validated_at");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.NormalizedName }).IsUnique();
        });
        modelBuilder.Entity<CanonicalTagAlias>(entity =>
        {
            entity.ToTable("canonical_tag_aliases");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.DefinitionId).HasColumnName("definition_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Alias).HasColumnName("alias");
            entity.Property(x => x.NormalizedAlias).HasColumnName("normalized_alias");
            entity.HasOne(x => x.Definition).WithMany().HasForeignKey(x => x.DefinitionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.NormalizedAlias }).IsUnique();
        });
        modelBuilder.Entity<CanonicalTagRelation>(entity =>
        {
            entity.ToTable("canonical_tag_relations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SourceDefinitionId).HasColumnName("source_definition_id");
            entity.Property(x => x.TargetDefinitionId).HasColumnName("target_definition_id");
            entity.Property(x => x.RelationType).HasColumnName("relation_type");
            entity.HasIndex(x => new { x.SourceDefinitionId, x.TargetDefinitionId, x.RelationType }).IsUnique();
        });
        modelBuilder.Entity<CanonicalTagBinding>(entity =>
        {
            entity.ToTable("canonical_tag_bindings");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.DefinitionId).HasColumnName("definition_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ResourceType).HasColumnName("resource_type");
            entity.Property(x => x.ResourceId).HasColumnName("resource_id");
            entity.Property(x => x.Source).HasColumnName("source");
            entity.Property(x => x.Confidence).HasColumnName("confidence");
            entity.Property(x => x.EvidenceRef).HasColumnName("evidence_ref");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.LastValidatedAt).HasColumnName("last_validated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.DefinitionId, x.ProjectId, x.ResourceType, x.ResourceId }).IsUnique();
        });
        modelBuilder.Entity<CanonicalTagSuggestion>(entity =>
        {
            entity.ToTable("canonical_tag_suggestions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.SuggestedName).HasColumnName("suggested_name");
            entity.Property(x => x.NormalizedName).HasColumnName("normalized_name");
            entity.Property(x => x.Rationale).HasColumnName("rationale");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.Status, x.NormalizedName });
        });

        modelBuilder.Entity<ManagedObject>(entity =>
        {
            entity.ToTable("managed_objects");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.SecurityDomain).HasColumnName("security_domain").HasConversion<string>();
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.StorageId).HasColumnName("storage_id");
            entity.Property(x => x.PlaintextLength).HasColumnName("plaintext_length");
            entity.Property(x => x.ChunkSize).HasColumnName("chunk_size");
            entity.Property(x => x.ChunkCount).HasColumnName("chunk_count");
            entity.Property(x => x.EncryptionSchemaVersion).HasColumnName("encryption_schema_version");
            entity.Property(x => x.EncryptionGeneration).HasColumnName("encryption_generation");
            entity.Property(x => x.EncryptionAlgorithm).HasColumnName("encryption_algorithm");
            entity.Property(x => x.KeyId).HasColumnName("key_id");
            entity.Property(x => x.WrappedDek).HasColumnName("wrapped_dek");
            entity.Property(x => x.WrapNonce).HasColumnName("wrap_nonce");
            entity.Property(x => x.WrapTag).HasColumnName("wrap_tag");
            entity.Property(x => x.PlaintextSha256).HasColumnName("plaintext_sha256");
            entity.Property(x => x.StagedUntil).HasColumnName("staged_until");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.TombstonedAt).HasColumnName("tombstoned_at");
            entity.HasIndex(x => x.StorageId).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.State });
            entity.HasMany(x => x.Chunks).WithOne(x => x.ManagedObject).HasForeignKey(x => x.ManagedObjectId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ManagedObjectReclaimClaim>(entity =>
        {
            entity.ToTable("managed_object_reclaim_claims");
            entity.HasKey(x => x.ManagedObjectId);
            entity.Property(x => x.ManagedObjectId).HasColumnName("managed_object_id").ValueGeneratedNever();
            entity.Property(x => x.ClaimId).HasColumnName("claim_id");
            entity.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
            entity.Property(x => x.EncryptionGeneration).HasColumnName("encryption_generation");
            entity.Property(x => x.AttemptId).HasColumnName("attempt_id");
            entity.Property(x => x.LeaseExpiresAt).HasColumnName("lease_expires_at");
            entity.Property(x => x.AttemptCount).HasColumnName("attempt_count");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasOne<ManagedObject>().WithOne().HasForeignKey<ManagedObjectReclaimClaim>(x => x.ManagedObjectId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => x.ClaimId).IsUnique().HasDatabaseName("ux_managed_object_reclaim_claim_id");
        });
        modelBuilder.Entity<ManagedObjectChunk>(entity =>
        {
            entity.ToTable("managed_object_chunks");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.ManagedObjectId).HasColumnName("managed_object_id");
            entity.Property(x => x.ChunkIndex).HasColumnName("chunk_index");
            entity.Property(x => x.LocatorFormat).HasColumnName("locator_format").HasConversion<string>();
            entity.Property(x => x.PlaintextOffset).HasColumnName("plaintext_offset");
            entity.Property(x => x.PlaintextLength).HasColumnName("plaintext_length");
            entity.Property(x => x.CiphertextLength).HasColumnName("ciphertext_length");
            entity.Property(x => x.Nonce).HasColumnName("nonce");
            entity.Property(x => x.AuthenticationTag).HasColumnName("authentication_tag");
            entity.Property(x => x.PlaintextSha256).HasColumnName("plaintext_sha256");
            entity.Property(x => x.CiphertextSha256).HasColumnName("ciphertext_sha256");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.ManagedObjectId, x.ChunkIndex }).IsUnique();
            entity.HasIndex(x => new { x.ManagedObjectId, x.Nonce }).IsUnique();
        });
        modelBuilder.Entity<ManagedTransferSession>(entity =>
        {
            entity.ToTable("managed_transfer_sessions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.ManagedObjectId).HasColumnName("managed_object_id");
            entity.Property(x => x.FileVersionId).HasColumnName("file_version_id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ActorId).HasColumnName("actor_id");
            entity.Property(x => x.AgentId).HasColumnName("agent_id");
            entity.Property(x => x.ExecutionId).HasColumnName("execution_id");
            entity.Property(x => x.CapabilityId).HasColumnName("capability_id");
            entity.Property(x => x.CapabilityHash).HasColumnName("capability_hash");
            entity.Property(x => x.Operation).HasColumnName("operation").HasConversion<string>();
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.MaxBytes).HasColumnName("max_bytes");
            entity.Property(x => x.UsedBytes).HasColumnName("used_bytes");
            entity.Property(x => x.MaxConcurrency).HasColumnName("max_concurrency");
            entity.Property(x => x.MaxBytesPerSecond).HasColumnName("max_bytes_per_second");
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.EncryptionGeneration).HasColumnName("encryption_generation");
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasOne(x => x.ManagedObject).WithMany().HasForeignKey(x => x.ManagedObjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Operations).WithOne(x => x.Session).HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => x.CapabilityId).IsUnique();
            entity.HasIndex(x => x.CapabilityHash).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.State, x.ExpiresAt });
        });
        modelBuilder.Entity<ManagedTransferOperationRecord>(entity =>
        {
            entity.ToTable("managed_transfer_operations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SessionId).HasColumnName("session_id");
            entity.Property(x => x.RequestId).HasColumnName("request_id");
            entity.Property(x => x.RequestHash).HasColumnName("request_hash");
            entity.Property(x => x.BytesTransferred).HasColumnName("bytes_transferred");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.SessionId, x.RequestId }).IsUnique();
        });

        ConfigureManagedFiles(modelBuilder);
        ConfigureCanonicalTagGovernance(modelBuilder);

        modelBuilder.Entity<DiscussionThread>(entity =>
        {
            entity.ToTable("discussion_threads");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.HostProjectId).HasColumnName("host_project_id");
            entity.Property(x => x.Title).HasColumnName("title");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.ArchivedAt).HasColumnName("archived_at");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.HostProjectId, x.UpdatedAt });
            entity.HasMany(x => x.Participants).WithOne(x => x.Thread).HasForeignKey(x => x.ThreadId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Messages).WithOne(x => x.Thread).HasForeignKey(x => x.ThreadId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DiscussionParticipant>(entity =>
        {
            entity.ToTable("discussion_participants");
            entity.HasKey(x => new { x.ThreadId, x.ProjectId });
            entity.Property(x => x.ThreadId).HasColumnName("thread_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.LastReadAt).HasColumnName("last_read_at");
            entity.HasIndex(x => x.ProjectId);
        });

        modelBuilder.Entity<DiscussionMessage>(entity =>
        {
            entity.ToTable("discussion_messages");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.ThreadId).HasColumnName("thread_id");
            entity.Property(x => x.SenderProjectId).HasColumnName("sender_project_id");
            entity.Property(x => x.Content).HasColumnName("content");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.ThreadId, x.CreatedAt });
        });

        modelBuilder.Entity<ProjectWorkItem>(entity =>
        {
            entity.ToTable("project_work_items", table => table.HasCheckConstraint("ck_work_item_revision_positive", "revision > 0"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Title).HasColumnName("title");
            entity.Property(x => x.Description).HasColumnName("description");
            entity.Property(x => x.Tags).HasColumnName("tags").HasColumnType("text[]");
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.DefinitionState).HasColumnName("definition_state").HasConversion<string>();
            entity.Property(x => x.Priority).HasColumnName("priority");
            entity.Property(x => x.DueAt).HasColumnName("due_at");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.CompletedAt).HasColumnName("completed_at");
            entity.Property(x => x.ArchivedAt).HasColumnName("archived_at");
            entity.Property(x => x.GovernanceExclusionsJson).HasColumnName("governance_exclusions_json").HasColumnType("jsonb");
            entity.Property(x => x.Revision).HasColumnName("revision").HasDefaultValue(1L).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.Status, x.DueAt });
        });

        modelBuilder.Entity<WorkItemEditHistory>(entity =>
        {
            entity.ToTable("work_item_edit_history", table =>
            {
                table.HasCheckConstraint("ck_work_item_edit_history_revision_step", "previous_revision > 0 AND revision = previous_revision + 1");
                table.HasCheckConstraint("ck_work_item_edit_history_request", "length(request_id) BETWEEN 1 AND 200");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.WorkItemId).HasColumnName("work_item_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.PreviousRevision).HasColumnName("previous_revision");
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.Operation).HasColumnName("operation");
            entity.Property(x => x.RequestId).HasColumnName("request_id");
            entity.Property(x => x.BeforeJson).HasColumnName("before_json").HasColumnType("jsonb");
            entity.Property(x => x.AfterJson).HasColumnName("after_json").HasColumnType("jsonb");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.WorkItemId, x.Revision }).IsUnique();
            entity.HasOne<ProjectWorkItem>().WithMany().HasForeignKey(x => x.WorkItemId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkItemEditReceiptRecord>(entity =>
        {
            entity.ToTable("work_item_edit_receipts", table =>
            {
                table.HasCheckConstraint("ck_work_item_edit_receipts_request", "length(request_id) BETWEEN 1 AND 200");
                table.HasCheckConstraint("ck_work_item_edit_receipts_hash", "request_hash ~ '^[0-9a-f]{64}$'");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.WorkItemId).HasColumnName("work_item_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ProjectKey).HasColumnName("project_key");
            entity.Property(x => x.RequestId).HasColumnName("request_id");
            entity.Property(x => x.RequestHash).HasColumnName("request_hash");
            entity.Property(x => x.ResultJson).HasColumnName("result_json").HasColumnType("jsonb");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.TenantId, x.ActorUserId, x.ProjectKey, x.WorkItemId, x.RequestId }).IsUnique();
            entity.HasOne<ProjectWorkItem>().WithMany().HasForeignKey(x => x.WorkItemId).OnDelete(DeleteBehavior.Restrict);
        });

        WorkItemProposalMapping.Configure(modelBuilder);

        modelBuilder.Entity<ProjectWorkItemChecklistItem>(entity =>
        {
            entity.ToTable("project_work_item_checklist_items");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.WorkItemId).HasColumnName("work_item_id");
            entity.Property(x => x.Content).HasColumnName("content");
            entity.Property(x => x.IsCompleted).HasColumnName("is_completed");
            entity.Property(x => x.SortOrder).HasColumnName("sort_order");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasOne(x => x.WorkItem).WithMany(x => x.ChecklistItems).HasForeignKey(x => x.WorkItemId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => new { x.WorkItemId, x.SortOrder });
        });

        modelBuilder.Entity<AgentExecution>(entity =>
        {
            entity.ToTable("agent_executions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.WorkItemId).HasColumnName("work_item_id");
            entity.Property(x => x.ParentExecutionId).HasColumnName("parent_execution_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.RepositoryId).HasColumnName("repository_id");
            entity.Property(x => x.AgentType).HasColumnName("agent_type");
            entity.Property(x => x.RequiredCapabilitiesJson).HasColumnName("required_capabilities_json").HasColumnType("jsonb");
            entity.Property(x => x.AllowedActionsJson).HasColumnName("allowed_actions_json").HasColumnType("jsonb");
            entity.Property(x => x.PackageJson).HasColumnName("package_json").HasColumnType("jsonb");
            entity.Property(x => x.PackageHash).HasColumnName("package_hash");
            entity.Property(x => x.PackageContextVersion).HasColumnName("package_context_version");
            entity.Property(x => x.SkillSnapshotJson).HasColumnName("skill_snapshot_json").HasColumnType("jsonb");
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.Priority).HasColumnName("priority");
            entity.Property(x => x.Attempt).HasColumnName("attempt");
            entity.Property(x => x.MaxAttempts).HasColumnName("max_attempts");
            entity.Property(x => x.ClaimedByAgentId).HasColumnName("claimed_by_agent_id");
            entity.Property(x => x.LeaseTokenHash).HasColumnName("lease_token_hash");
            entity.Property(x => x.LeaseVersion).HasColumnName("lease_version");
            entity.Property(x => x.LeaseExpiresAt).HasColumnName("lease_expires_at");
            entity.Property(x => x.FailureClass).HasColumnName("failure_class");
            entity.Property(x => x.StructuredReasonJson).HasColumnName("structured_reason_json").HasColumnType("jsonb");
            entity.Property(x => x.EligibleAt).HasColumnName("eligible_at");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.StartedAt).HasColumnName("started_at");
            entity.Property(x => x.CompletedAt).HasColumnName("completed_at");
            entity.HasOne(x => x.WorkItem).WithMany().HasForeignKey(x => x.WorkItemId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.TenantId, x.ProjectId, x.RepositoryId, x.Status, x.EligibleAt });
        });

        modelBuilder.Entity<AgentExecutionEvent>(entity =>
        {
            entity.ToTable("agent_execution_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.ExecutionId).HasColumnName("execution_id");
            entity.Property(x => x.EventType).HasColumnName("event_type").HasConversion<string>();
            entity.Property(x => x.Sequence).HasColumnName("sequence");
            entity.Property(x => x.AgentId).HasColumnName("agent_id");
            entity.Property(x => x.PayloadJson).HasColumnName("payload_json").HasColumnType("jsonb");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasOne(x => x.Execution).WithMany(x => x.Events).HasForeignKey(x => x.ExecutionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => new { x.ExecutionId, x.Sequence }).IsUnique();
        });

        modelBuilder.Entity<AgentExecutionOperation>(entity =>
        {
            entity.ToTable("agent_execution_operations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ExecutionId).HasColumnName("execution_id");
            entity.Property(x => x.AgentId).HasColumnName("agent_id");
            entity.Property(x => x.Operation).HasColumnName("operation");
            entity.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key");
            entity.Property(x => x.RequestHash).HasColumnName("request_hash");
            entity.Property(x => x.ProtectedResultJson).HasColumnName("protected_result_json");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasOne(x => x.Execution).WithMany().HasForeignKey(x => x.ExecutionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => new { x.TenantId, x.AgentId, x.Operation, x.IdempotencyKey }).IsUnique();
        });

        modelBuilder.ConfigurePlatformOperations();

        modelBuilder.ConfigureSkillModels();
    }

    private static void ConfigureManagedFiles(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FileAsset>(entity =>
        {
            entity.ToTable("file_assets");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.LogicalFileName).HasColumnName("logical_file_name");
            entity.Property(x => x.NormalizedFileName).HasColumnName("normalized_file_name");
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.CreatedByActorId).HasColumnName("created_by_actor_id");
            entity.Property(x => x.Revision).HasColumnName("revision").IsConcurrencyToken();
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.GovernanceReminderAt).HasColumnName("governance_reminder_at");
            entity.Property(x => x.DeletedAt).HasColumnName("deleted_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.NormalizedFileName });
        });
        modelBuilder.Entity<FileVersion>(entity =>
        {
            entity.ToTable("file_versions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.FileAssetId).HasColumnName("file_asset_id");
            entity.Property(x => x.ManagedObjectId).HasColumnName("managed_object_id");
            entity.Property(x => x.VersionNumber).HasColumnName("version_number");
            entity.Property(x => x.ContentSha256).HasColumnName("content_sha256");
            entity.Property(x => x.ContentType).HasColumnName("content_type");
            entity.Property(x => x.DeduplicationScopeKey).HasColumnName("deduplication_scope_key");
            entity.Property(x => x.Lifecycle).HasColumnName("lifecycle").HasConversion<string>();
            entity.Property(x => x.Classification).HasColumnName("classification").HasConversion<string>();
            entity.Property(x => x.ClassificationRevision).HasColumnName("classification_revision").IsConcurrencyToken();
            entity.Property(x => x.SearchProjectionAllowed).HasColumnName("search_projection_allowed");
            entity.Property(x => x.EmbeddingAllowed).HasColumnName("embedding_allowed");
            entity.Property(x => x.NeedsRescan).HasColumnName("needs_rescan");
            entity.Property(x => x.LastScanAt).HasColumnName("last_scan_at");
            entity.Property(x => x.ScannerSetVersion).HasColumnName("scanner_set_version");
            entity.Property(x => x.SecurityPolicyVersion).HasColumnName("security_policy_version");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasOne(x => x.FileAsset).WithMany(x => x.Versions).HasForeignKey(x => x.FileAssetId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.ManagedObject).WithMany().HasForeignKey(x => x.ManagedObjectId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.FileAssetId, x.VersionNumber }).IsUnique();
            entity.HasIndex(x => x.DeduplicationScopeKey).IsUnique();
            entity.HasIndex(x => x.ManagedObjectId);
            entity.HasIndex(x => new { x.ContentSha256, x.Classification, x.Lifecycle });
        });
        modelBuilder.Entity<FileRelation>(entity =>
        {
            entity.ToTable("file_relations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.FileAssetId).HasColumnName("file_asset_id");
            entity.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
            entity.Property(x => x.TargetProjectId).HasColumnName("target_project_id");
            entity.Property(x => x.TargetId).HasColumnName("target_id");
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasOne(x => x.FileAsset).WithMany(x => x.Relations).HasForeignKey(x => x.FileAssetId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => new { x.FileAssetId, x.Kind, x.TargetProjectId, x.TargetId }).IsUnique();
        });
        modelBuilder.Entity<FileProfile>(entity =>
        {
            entity.ToTable("file_profiles");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.FileVersionId).HasColumnName("file_version_id");
            entity.Property(x => x.DetectedContentType).HasColumnName("detected_content_type");
            entity.Property(x => x.SizeBytes).HasColumnName("size_bytes");
            entity.Property(x => x.PageCount).HasColumnName("page_count");
            entity.Property(x => x.MetadataJson).HasColumnName("metadata_json").HasColumnType("jsonb");
            entity.Property(x => x.ClassificationRevision).HasColumnName("classification_revision");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.FileVersionId, x.ClassificationRevision }).IsUnique();
        });
        modelBuilder.Entity<FileRepresentation>(entity =>
        {
            entity.ToTable("file_representations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.FileVersionId).HasColumnName("file_version_id");
            entity.Property(x => x.ManagedObjectId).HasColumnName("managed_object_id");
            entity.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
            entity.Property(x => x.Classification).HasColumnName("classification").HasConversion<string>();
            entity.Property(x => x.SourceClassificationRevision).HasColumnName("source_classification_revision");
            entity.Property(x => x.ContentHash).HasColumnName("content_hash");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.InvalidatedAt).HasColumnName("invalidated_at");
            entity.HasOne(x => x.FileVersion).WithMany(x => x.Representations).HasForeignKey(x => x.FileVersionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => new { x.FileVersionId, x.Kind, x.SourceClassificationRevision });
        });
        modelBuilder.Entity<FileAccessEvent>(entity =>
        {
            entity.ToTable("file_access_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.FileAssetId).HasColumnName("file_asset_id");
            entity.Property(x => x.FileVersionId).HasColumnName("file_version_id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ActorId).HasColumnName("actor_id");
            entity.Property(x => x.Operation).HasColumnName("operation").HasConversion<string>();
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.Allowed).HasColumnName("allowed");
            entity.Property(x => x.ReasonCode).HasColumnName("reason_code");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.TenantId, x.ProjectId, x.FileAssetId, x.CreatedAt });
        });
        modelBuilder.Entity<ManagedFileCanonicalTagAssignmentAudit>(entity =>
        {
            entity.ToTable("file_canonical_tag_assignment_audits");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ProjectKey).HasColumnName("project_key").UseCollation("C");
            entity.Property(x => x.FileId).HasColumnName("file_id");
            entity.Property(x => x.FileVersionId).HasColumnName("file_version_id");
            entity.Property(x => x.ClassificationRevision).HasColumnName("classification_revision");
            entity.Property(x => x.DefinitionId).HasColumnName("definition_id");
            entity.Property(x => x.BindingId).HasColumnName("binding_id");
            entity.Property(x => x.RequestId).HasColumnName("request_id").UseCollation("C");
            entity.Property(x => x.PreviousDefinitionRevision).HasColumnName("previous_definition_revision");
            entity.Property(x => x.DefinitionRevision).HasColumnName("definition_revision");
            entity.Property(x => x.AssignedAt).HasColumnName("assigned_at");
            entity.HasIndex(x => new { x.TenantId, x.ActorUserId, x.ProjectKey, x.RequestId }).IsUnique();
            entity.HasIndex(x => x.BindingId).IsUnique();
        });
        modelBuilder.Entity<MemoryCanonicalTagAssignmentAudit>(entity =>
        {
            entity.ToTable("memory_canonical_tag_assignment_audits");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ProjectKey).HasColumnName("project_key").UseCollation("C");
            entity.Property(x => x.ResourceType).HasColumnName("resource_type");
            entity.Property(x => x.TargetId).HasColumnName("target_id");
            entity.Property(x => x.TargetVersion).HasColumnName("target_version");
            entity.Property(x => x.DefinitionId).HasColumnName("definition_id");
            entity.Property(x => x.BindingId).HasColumnName("binding_id");
            entity.Property(x => x.RequestId).HasColumnName("request_id").UseCollation("C");
            entity.Property(x => x.PreviousDefinitionRevision).HasColumnName("previous_definition_revision");
            entity.Property(x => x.DefinitionRevision).HasColumnName("definition_revision");
            entity.Property(x => x.AssignedAt).HasColumnName("assigned_at");
            entity.HasIndex(x => new { x.TenantId, x.ActorUserId, x.ProjectKey, x.RequestId }).IsUnique();
            entity.HasIndex(x => x.BindingId).IsUnique();
        });
        modelBuilder.Entity<FileSecurityFinding>(entity =>
        {
            entity.ToTable("file_security_findings");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.FileVersionId).HasColumnName("file_version_id");
            entity.Property(x => x.ScannerRuleId).HasColumnName("scanner_rule_id");
            entity.Property(x => x.Category).HasColumnName("category").HasConversion<string>();
            entity.Property(x => x.Severity).HasColumnName("severity").HasConversion<string>();
            entity.Property(x => x.Confidence).HasColumnName("confidence");
            entity.Property(x => x.ScannerVersion).HasColumnName("scanner_version");
            entity.Property(x => x.DetectedAt).HasColumnName("detected_at");
            entity.Property(x => x.Disposition).HasColumnName("disposition").HasConversion<string>();
            entity.Property(x => x.EvidenceHash).HasColumnName("evidence_hash");
            entity.Property(x => x.RedactedEvidence).HasColumnName("redacted_evidence");
            entity.HasOne(x => x.FileVersion).WithMany(x => x.Findings).HasForeignKey(x => x.FileVersionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => new { x.FileVersionId, x.ScannerRuleId, x.EvidenceHash }).IsUnique();
        });
        modelBuilder.Entity<FileSearchProjection>(entity =>
        {
            entity.ToTable("file_search_projections");
            entity.HasKey(x => x.FileVersionId);
            entity.Property(x => x.FileVersionId).HasColumnName("file_version_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Classification).HasColumnName("classification").HasConversion<string>();
            entity.Property(x => x.ClassificationRevision).HasColumnName("classification_revision");
            entity.Property(x => x.ContentSearchEnabled).HasColumnName("content_search_enabled");
            entity.Property(x => x.EmbeddingEnabled).HasColumnName("embedding_enabled");
            entity.Property(x => x.RedactedText).HasColumnName("redacted_text");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.InvalidatedAt).HasColumnName("invalidated_at");
            entity.HasIndex(x => new { x.ProjectId, x.ContentSearchEnabled, x.ClassificationRevision });
        });
        modelBuilder.Entity<FileDeletionRecord>(entity =>
        {
            entity.ToTable("file_deletion_records");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.FileAssetId).HasColumnName("file_asset_id");
            entity.Property(x => x.ManagedObjectId).HasColumnName("managed_object_id");
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.LegalHold).HasColumnName("legal_hold");
            entity.Property(x => x.ReferenceBlocked).HasColumnName("reference_blocked");
            entity.Property(x => x.RetainUntil).HasColumnName("retain_until");
            entity.Property(x => x.Reason).HasColumnName("reason");
            entity.Property(x => x.RequestId).HasColumnName("request_id");
            entity.Property(x => x.AttemptCount).HasColumnName("attempt_count");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.PrimaryDeletedAt).HasColumnName("primary_deleted_at");
            entity.Property(x => x.FullyExpiredAt).HasColumnName("fully_expired_at");
            entity.Property(x => x.VerifiedAt).HasColumnName("verified_at");
            entity.HasIndex(x => new { x.FileAssetId, x.ManagedObjectId, x.RequestId }).IsUnique();
            entity.HasIndex(x => new { x.State, x.RetainUntil });
        });

        modelBuilder.Entity<Secret>(entity =>
        {
            entity.ToTable("secrets");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Name).HasColumnName("name");
            entity.Property(x => x.NormalizedName).HasColumnName("normalized_name");
            entity.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.CurrentVersionId).HasColumnName("current_version_id");
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            entity.Property(x => x.CompromisedAt).HasColumnName("compromised_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.NormalizedName }).IsUnique();
            entity.HasIndex(x => x.CurrentVersionId);
            entity.HasMany(x => x.Versions).WithOne(x => x.Secret).HasForeignKey(x => x.SecretId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Relations).WithOne(x => x.Secret).HasForeignKey(x => x.SecretId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<SecretVersion>(entity =>
        {
            entity.ToTable("secret_versions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SecretId).HasColumnName("secret_id");
            entity.Property(x => x.VersionNumber).HasColumnName("version_number");
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.EnvelopeSchemaVersion).HasColumnName("envelope_schema_version");
            entity.Property(x => x.EncryptionAlgorithm).HasColumnName("encryption_algorithm");
            entity.Property(x => x.KeyId).HasColumnName("key_id");
            entity.Property(x => x.WrappedDek).HasColumnName("wrapped_dek");
            entity.Property(x => x.WrapNonce).HasColumnName("wrap_nonce");
            entity.Property(x => x.WrapTag).HasColumnName("wrap_tag");
            entity.Property(x => x.Ciphertext).HasColumnName("ciphertext");
            entity.Property(x => x.CiphertextNonce).HasColumnName("ciphertext_nonce");
            entity.Property(x => x.CiphertextTag).HasColumnName("ciphertext_tag");
            entity.Property(x => x.CiphertextSha256).HasColumnName("ciphertext_sha256");
            entity.Property(x => x.PlaintextLength).HasColumnName("plaintext_length");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.RetiredAt).HasColumnName("retired_at");
            entity.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            entity.Property(x => x.CompromisedAt).HasColumnName("compromised_at");
            entity.HasIndex(x => new { x.SecretId, x.VersionNumber }).IsUnique();
            entity.HasIndex(x => x.CiphertextSha256);
        });
        modelBuilder.Entity<SecretRelation>(entity =>
        {
            entity.ToTable("secret_relations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SecretId).HasColumnName("secret_id");
            entity.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
            entity.Property(x => x.TargetProjectId).HasColumnName("target_project_id");
            entity.Property(x => x.TargetId).HasColumnName("target_id");
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.IsStale).HasColumnName("is_stale");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.LastValidatedAt).HasColumnName("last_validated_at");
            entity.HasIndex(x => new { x.SecretId, x.Kind, x.TargetProjectId, x.TargetId }).IsUnique();
        });
        modelBuilder.Entity<SecretGrant>(entity =>
        {
            entity.ToTable("secret_grants");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.SecretId).HasColumnName("secret_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.PrincipalId).HasColumnName("principal_id");
            entity.Property(x => x.Right).HasColumnName("secret_right").HasConversion<string>();
            entity.Property(x => x.Effect).HasColumnName("effect").HasConversion<string>();
            entity.Property(x => x.EvidenceRef).HasColumnName("evidence_ref");
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.SecretId, x.PrincipalId, x.Right }).IsUnique();
        });
        modelBuilder.Entity<SecretPolicy>(entity =>
        {
            entity.ToTable("secret_policies");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.SecretId).HasColumnName("secret_id");
            entity.Property(x => x.PrincipalId).HasColumnName("principal_id");
            entity.Property(x => x.Right).HasColumnName("secret_right").HasConversion<string>();
            entity.Property(x => x.Effect).HasColumnName("effect").HasConversion<string>();
            entity.Property(x => x.EvidenceRef).HasColumnName("evidence_ref");
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.SecretId, x.PrincipalId, x.Right }).IsUnique();
        });
        modelBuilder.Entity<SecretLease>(entity =>
        {
            entity.ToTable("secret_leases");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SecretId).HasColumnName("secret_id");
            entity.Property(x => x.SecretVersionId).HasColumnName("secret_version_id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ActorId).HasColumnName("actor_id");
            entity.Property(x => x.ExecutionId).HasColumnName("execution_id");
            entity.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.Target).HasColumnName("target");
            entity.Property(x => x.CapabilityId).HasColumnName("capability_id");
            entity.Property(x => x.CapabilityHash).HasColumnName("capability_hash");
            entity.Property(x => x.AuthorityRevision).HasColumnName("authority_revision");
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.MaxUses).HasColumnName("max_uses");
            entity.Property(x => x.UsedCount).HasColumnName("used_count");
            entity.Property(x => x.MaxConcurrency).HasColumnName("max_concurrency");
            entity.Property(x => x.ActiveUses).HasColumnName("active_uses");
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            entity.HasIndex(x => x.CapabilityId).IsUnique();
            entity.HasIndex(x => new { x.SecretId, x.State, x.ExpiresAt });
        });
        modelBuilder.Entity<SecretAccessEvent>(entity =>
        {
            entity.ToTable("secret_access_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SecretId).HasColumnName("secret_id");
            entity.Property(x => x.SecretVersionId).HasColumnName("secret_version_id");
            entity.Property(x => x.LeaseId).HasColumnName("lease_id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ActorId).HasColumnName("actor_id");
            entity.Property(x => x.Operation).HasColumnName("operation").HasConversion<string>();
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.TargetHash).HasColumnName("target_hash");
            entity.Property(x => x.RequestId).HasColumnName("request_id");
            entity.Property(x => x.Allowed).HasColumnName("allowed");
            entity.Property(x => x.ReasonCode).HasColumnName("reason_code");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.SecretId, x.RequestId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.ProjectId, x.SecretId, x.CreatedAt });
        });
        modelBuilder.Entity<StepUpAssertion>(entity =>
        {
            entity.ToTable("step_up_assertions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.SessionHash).HasColumnName("session_hash");
            entity.Property(x => x.AuthenticationMethod).HasColumnName("authentication_method").HasConversion<string>();
            entity.Property(x => x.AssuranceLevel).HasColumnName("assurance_level").HasConversion<string>();
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.ResourceType).HasColumnName("resource_type");
            entity.Property(x => x.ResourceId).HasColumnName("resource_id");
            entity.Property(x => x.NonceHash).HasColumnName("nonce_hash");
            entity.Property(x => x.MfaAuthorityRevision).HasColumnName("mfa_authority_revision");
            entity.Property(x => x.MfaPolicyRevision).HasColumnName("mfa_policy_revision");
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.MaxUses).HasColumnName("max_uses");
            entity.Property(x => x.UsedCount).HasColumnName("used_count");
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.AuthTime).HasColumnName("auth_time");
            entity.Property(x => x.IssuedAt).HasColumnName("issued_at");
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            entity.HasIndex(x => new { x.TenantId, x.ActorUserId, x.State, x.ExpiresAt });
        });
        modelBuilder.Entity<StepUpAuthenticationAttempt>(entity =>
        {
            entity.ToTable("step_up_authentication_attempts");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.SessionHash).HasColumnName("session_hash");
            entity.Property(x => x.Succeeded).HasColumnName("succeeded");
            entity.Property(x => x.ReasonCode).HasColumnName("reason_code");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.TenantId, x.ActorUserId, x.CreatedAt });
        });
        modelBuilder.Entity<MfaAuthorityState>(entity =>
        {
            entity.ToTable("mfa_authority_states");
            entity.HasKey(x => new { x.TenantId, x.ActorUserId });
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.Revision).HasColumnName("revision").IsConcurrencyToken();
            entity.Property(x => x.PolicyRevision).HasColumnName("policy_revision");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });
        modelBuilder.Entity<TotpFactor>(entity =>
        {
            entity.ToTable("totp_factors");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.SeedSecretId).HasColumnName("seed_secret_id");
            entity.Property(x => x.SeedSecretVersionId).HasColumnName("seed_secret_version_id");
            entity.Property(x => x.Issuer).HasColumnName("issuer");
            entity.Property(x => x.AccountName).HasColumnName("account_name");
            entity.Property(x => x.AuthorityRevisionAtStart).HasColumnName("authority_revision_at_start");
            entity.Property(x => x.PolicyRevisionAtStart).HasColumnName("policy_revision_at_start");
            entity.Property(x => x.RequiredAssuranceAtStart).HasColumnName("required_assurance_at_start").HasConversion<string>();
            entity.Property(x => x.AuthorizationAssertionId).HasColumnName("authorization_assertion_id");
            entity.Property(x => x.AuthorizationAssertionRevision).HasColumnName("authorization_assertion_revision");
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.LastAcceptedCounter).HasColumnName("last_accepted_counter");
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.ConfirmedAt).HasColumnName("confirmed_at");
            entity.Property(x => x.RemovedAt).HasColumnName("removed_at");
            entity.HasIndex(x => new { x.TenantId, x.ActorUserId, x.State });
            entity.HasOne<Secret>().WithMany().HasForeignKey(x => x.SeedSecretId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<SecretVersion>().WithMany().HasForeignKey(x => x.SeedSecretVersionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<StepUpAssertion>().WithMany().HasForeignKey(x => x.AuthorizationAssertionId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<MfaRecoveryCode>(entity =>
        {
            entity.ToTable("mfa_recovery_codes");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TotpFactorId).HasColumnName("totp_factor_id");
            entity.Property(x => x.Salt).HasColumnName("salt");
            entity.Property(x => x.CodeHash).HasColumnName("code_hash");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UsedAt).HasColumnName("used_at");
            entity.HasIndex(x => new { x.TotpFactorId, x.UsedAt });
        });
        modelBuilder.Entity<WebAuthnCredential>(entity =>
        {
            entity.ToTable("webauthn_credentials");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.CredentialId).HasColumnName("credential_id");
            entity.Property(x => x.PublicKey).HasColumnName("public_key");
            entity.Property(x => x.UserHandle).HasColumnName("user_handle");
            entity.Property(x => x.SignCount).HasColumnName("sign_count");
            entity.Property(x => x.Transports).HasColumnName("transports");
            entity.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
            entity.Property(x => x.UserVerificationRequired).HasColumnName("user_verification_required");
            entity.Property(x => x.IsBackupEligible).HasColumnName("is_backup_eligible");
            entity.Property(x => x.IsBackedUp).HasColumnName("is_backed_up");
            entity.Property(x => x.AaGuid).HasColumnName("aaguid");
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.LastUsedAt).HasColumnName("last_used_at");
            entity.Property(x => x.RemovedAt).HasColumnName("removed_at");
            entity.HasIndex(x => x.CredentialId).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.ActorUserId, x.State });
        });
        modelBuilder.Entity<WebAuthnCeremony>(entity =>
        {
            entity.ToTable("webauthn_ceremonies");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.SessionHash).HasColumnName("session_hash");
            entity.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.ResourceType).HasColumnName("resource_type");
            entity.Property(x => x.ResourceId).HasColumnName("resource_id");
            entity.Property(x => x.OptionsJson).HasColumnName("options_json");
            entity.Property(x => x.ChallengeHash).HasColumnName("challenge_hash");
            entity.Property(x => x.UserVerificationRequired).HasColumnName("user_verification_required");
            entity.Property(x => x.AuthorityRevisionAtStart).HasColumnName("authority_revision_at_start");
            entity.Property(x => x.PolicyRevisionAtStart).HasColumnName("policy_revision_at_start");
            entity.Property(x => x.RequiredAssuranceAtStart).HasColumnName("required_assurance_at_start").HasConversion<string>();
            entity.Property(x => x.AuthorizationAssertionId).HasColumnName("authorization_assertion_id");
            entity.Property(x => x.AuthorizationAssertionRevision).HasColumnName("authorization_assertion_revision");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            entity.Property(x => x.UsedAt).HasColumnName("used_at");
            entity.HasIndex(x => new { x.TenantId, x.ActorUserId, x.State, x.ExpiresAt });
            entity.HasOne<StepUpAssertion>().WithMany().HasForeignKey(x => x.AuthorizationAssertionId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<MfaSecurityEvent>(entity =>
        {
            entity.ToTable("mfa_security_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.FactorId).HasColumnName("factor_id");
            entity.Property(x => x.Action).HasColumnName("action").HasConversion<string>();
            entity.Property(x => x.AuthenticationMethod).HasColumnName("authentication_method").HasConversion<string>();
            entity.Property(x => x.AssuranceLevel).HasColumnName("assurance_level").HasConversion<string>();
            entity.Property(x => x.Purpose).HasColumnName("purpose");
            entity.Property(x => x.ResourceHash).HasColumnName("resource_hash");
            entity.Property(x => x.ReasonCode).HasColumnName("reason_code");
            entity.Property(x => x.Succeeded).HasColumnName("succeeded");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.TenantId, x.ActorUserId, x.CreatedAt });
        });
        modelBuilder.Entity<SshCertificateLease>(entity =>
        {
            entity.ToTable("ssh_certificate_leases");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SecretLeaseId).HasColumnName("secret_lease_id");
            entity.Property(x => x.CaSecretId).HasColumnName("ca_secret_id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ActorId).HasColumnName("actor_id");
            entity.Property(x => x.ExecutionId).HasColumnName("execution_id");
            entity.Property(x => x.TargetHost).HasColumnName("target_host");
            entity.Property(x => x.TargetPort).HasColumnName("target_port");
            entity.Property(x => x.TargetUser).HasColumnName("target_user");
            entity.Property(x => x.PublicKey).HasColumnName("public_key");
            entity.Property(x => x.PublicKeyFingerprint).HasColumnName("public_key_fingerprint");
            entity.Property(x => x.Certificate).HasColumnName("certificate");
            entity.Property(x => x.CertificateFingerprint).HasColumnName("certificate_fingerprint");
            entity.Property(x => x.Serial).HasColumnName("serial");
            entity.Property(x => x.RenewalCount).HasColumnName("renewal_count");
            entity.Property(x => x.MaxRenewals).HasColumnName("max_renewals");
            entity.Property(x => x.SessionStartedAt).HasColumnName("session_started_at");
            entity.Property(x => x.MaxSessionExpiresAt).HasColumnName("max_session_expires_at");
            entity.Property(x => x.ValidAfter).HasColumnName("valid_after");
            entity.Property(x => x.ValidBefore).HasColumnName("valid_before");
            entity.Property(x => x.RenewalEligibleAt).HasColumnName("renewal_eligible_at");
            entity.Property(x => x.AuthorityRevision).HasColumnName("authority_revision");
            entity.Property(x => x.Revision).HasColumnName("revision");
            entity.Property(x => x.State).HasColumnName("state").HasConversion<string>();
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            entity.HasIndex(x => x.Serial).IsUnique();
            entity.HasIndex(x => new { x.SecretLeaseId, x.State, x.ValidBefore });
        });
        modelBuilder.Entity<SshRevocationRecord>(entity =>
        {
            entity.ToTable("ssh_revocation_records");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.SshCertificateLeaseId).HasColumnName("ssh_certificate_lease_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Serial).HasColumnName("serial");
            entity.Property(x => x.CertificateFingerprint).HasColumnName("certificate_fingerprint");
            entity.Property(x => x.ReasonCode).HasColumnName("reason_code");
            entity.Property(x => x.KrlRequired).HasColumnName("krl_required");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.ReconciledAt).HasColumnName("reconciled_at");
            entity.HasIndex(x => x.SshCertificateLeaseId).IsUnique();
            entity.HasIndex(x => new { x.KrlRequired, x.ReconciledAt });
        });
    }

    private static void ConfigureCanonicalTagGovernance(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CanonicalTagTelemetryEvent>(entity =>
        {
            entity.ToTable("canonical_tag_telemetry_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.DefinitionId).HasColumnName("definition_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
            entity.Property(x => x.ReasonCode).HasColumnName("reason_code");
            entity.Property(x => x.QueryHash).HasColumnName("query_hash");
            entity.Property(x => x.ResourceType).HasColumnName("resource_type");
            entity.Property(x => x.ActorType).HasColumnName("actor_type");
            entity.Property(x => x.ResultCount).HasColumnName("result_count");
            entity.Property(x => x.Locale).HasColumnName("locale").HasMaxLength(64);
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.DefinitionId, x.CreatedAt });
        });
        modelBuilder.Entity<CanonicalTagDailyAggregate>(entity =>
        {
            entity.ToTable("canonical_tag_daily_aggregates");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.DefinitionId).HasColumnName("definition_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Day).HasColumnName("day");
            entity.Property(x => x.SearchImpressions).HasColumnName("search_impressions");
            entity.Property(x => x.FilterUses).HasColumnName("filter_uses");
            entity.Property(x => x.Selections).HasColumnName("selections");
            entity.Property(x => x.Rejections).HasColumnName("rejections");
            entity.Property(x => x.Mismatches).HasColumnName("mismatches");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.DefinitionId, x.Day }).IsUnique();
        });
        modelBuilder.Entity<CanonicalTagGovernanceProposal>(entity =>
        {
            entity.ToTable("canonical_tag_governance_proposals");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<string>();
            entity.Property(x => x.SourceDefinitionId).HasColumnName("source_definition_id");
            entity.Property(x => x.TargetDefinitionId).HasColumnName("target_definition_id");
            entity.Property(x => x.ProposedValue).HasColumnName("proposed_value");
            entity.Property(x => x.ReasonCode).HasColumnName("reason_code");
            entity.Property(x => x.CandidateResourceIdsJson).HasColumnName("candidate_resource_ids_json").HasColumnType("jsonb");
            entity.Property(x => x.AffectedBindingCount).HasColumnName("affected_binding_count");
            entity.Property(x => x.Confidence).HasColumnName("confidence");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.AppliedAt).HasColumnName("applied_at");
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.ProjectId, x.Status, x.Kind });
        });

        modelBuilder.Entity<CanonicalTagMergeReceipt>(entity =>
        {
            entity.ToTable("canonical_tag_merge_receipts");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.TenantId).HasColumnName("tenant_id");
            entity.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(x => x.ProjectId).HasColumnName("project_id");
            entity.Property(x => x.ProjectKey).HasColumnName("project_key").UseCollation("C");
            entity.Property(x => x.RequestId).HasColumnName("request_id").UseCollation("C");
            entity.Property(x => x.SourceId).HasColumnName("source_id");
            entity.Property(x => x.TargetId).HasColumnName("target_id");
            entity.Property(x => x.SourceRevision).HasColumnName("source_revision");
            entity.Property(x => x.TargetRevision).HasColumnName("target_revision");
            entity.Property(x => x.ImpactSha256).HasColumnName("impact_sha256").UseCollation("C");
            entity.Property(x => x.AffectedBindings).HasColumnName("affected_bindings");
            entity.Property(x => x.ConflictingBindings).HasColumnName("conflicting_bindings");
            entity.Property(x => x.AppliedAt).HasColumnName("applied_at");
            entity.HasIndex(x => new { x.TenantId, x.ActorUserId, x.ProjectKey, x.RequestId }).IsUnique()
                .HasDatabaseName("ux_canonical_tag_merge_receipt_request");
        });
    }

    private static void ConfigureAuthorizationRule<TEntity>(ModelBuilder modelBuilder, string tableName)
        where TEntity : class
    {
        var entity = modelBuilder.Entity<TEntity>();
        entity.ToTable(tableName);
        entity.HasKey("Id");
        entity.Property<Guid>("Id").HasColumnName("id");
        entity.Property<Guid?>("TenantId").HasColumnName("tenant_id");
        entity.Property<Guid?>("OwnerUserId").HasColumnName("owner_user_id");
        entity.Property<string>("ProjectId").HasColumnName("project_id");
        entity.Property<string>("PrincipalId").HasColumnName("principal_id");
        entity.Property<string>("Right").HasColumnName("right_key");
        entity.Property<AuthorizationEffect>("Effect").HasColumnName("effect").HasConversion<string>();
        entity.Property<string?>("ResourceType").HasColumnName("resource_type");
        entity.Property<string?>("ResourceId").HasColumnName("resource_id");
        entity.Property<string>("EvidenceRef").HasColumnName("evidence_ref");
        entity.Property<long>("Revision").HasColumnName("revision");
        entity.Property<long>("Revision").IsConcurrencyToken();
        entity.Property<DateTimeOffset>("CreatedAt").HasColumnName("created_at");
        entity.Property<DateTimeOffset>("UpdatedAt").HasColumnName("updated_at");
        entity.HasIndex("TenantId", "OwnerUserId", "ProjectId", "PrincipalId", "Right", "ResourceType", "ResourceId");
    }

    private static string NormalizeJson(string? value)
        => string.IsNullOrWhiteSpace(value) ? "{}" : value;
}
