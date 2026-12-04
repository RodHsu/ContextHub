using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed class ScheduledGovernanceReviewedInsight
{
    private readonly string snapshotToken;

    internal ScheduledGovernanceReviewedInsight(Guid tenantId, Guid userId, string runId, Guid insightId,
        ConversationInsightSemanticEvidence evidence, string requestHash, string snapshotToken, int maxMutations)
    {
        TenantId = tenantId;
        UserId = userId;
        RunId = runId;
        InsightId = insightId;
        Evidence = evidence;
        RequestHash = requestHash;
        this.snapshotToken = snapshotToken;
        MaxMutations = maxMutations;
        SnapshotHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotToken)));
    }

    public Guid TenantId { get; }
    public Guid UserId { get; }
    public string RunId { get; }
    public Guid InsightId { get; }
    public ConversationInsightSemanticEvidence Evidence { get; }
    public string RequestHash { get; }
    public int MaxMutations { get; }
    public string SnapshotHash { get; }

    public Task EnsureWriteGrantAsync(IApplicationDbContext db, CancellationToken cancellationToken) =>
        GovernanceProjectScopeResolver.EnsureDurableGrantsAsync(db, TenantId, [Evidence.ProjectId], true, cancellationToken);

    public async Task<IAsyncDisposable> AcquireCurrentDecisionAsync(
        IGovernanceRunReceiptService receipts, CancellationToken cancellationToken)
    {
        var runLock = await receipts.AcquireRunLockAsync(RunId, cancellationToken);
        try
        {
            await ScheduledGovernanceDeferredInsightReview.ReadDecisionAsync(receipts,
                new(RunId, SnapshotToken: snapshotToken, ExecutionMode: GovernanceBatchExecutionMode.Scheduled),
                cancellationToken);
            return runLock;
        }
        catch
        {
            await runLock.DisposeAsync();
            throw;
        }
    }

    // Validate the opaque review digest before exposing claimed content to the worker.
    public async Task<bool> MatchesClaimedEvidenceAsync(IApplicationDbContext db, ContextHubRequestActor actor,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (actor.TenantId != TenantId || actor.UserId != UserId)
            return false;

        await EnsureWriteGrantAsync(db, cancellationToken);
        var candidates = GovernanceProjectScopeResolver.WithDurableWriteGrant(
            db, db.ConversationInsights.AsNoTracking(), TenantId);
        var current = await candidates.SingleOrDefaultAsync(
            row => row.TenantId == TenantId && row.OwnerUserId == UserId && row.Id == InsightId &&
                row.UpdatedAt == Evidence.InsightUpdatedAt && ProjectContext.Matches(row.ProjectId, Evidence.ProjectId),
            cancellationToken);
        if (current is null)
            return false;

        var proof = await GovernanceEvidenceFingerprint.ReadChangedDeferredInsightEvidenceAsync(
            db, actor, current, now, cancellationToken);
        return proof is { } match && match.MemoryId == Evidence.MemoryId && match.Hash == Evidence.DeferredEvidenceHash;
    }
}

// Internal scheduled runner boundary. The reviewed coordinator item is accepted only
// when it agrees with the persisted decision, immutable snapshot and evidence digest.
public sealed class ScheduledGovernanceDeferredInsightReview(
    IRequestActorAccessor actors, IGovernanceRunReceiptService receipts, IDurableMemoryGovernanceService snapshots)
{
    internal static readonly GovernanceReceiptContractIdentity Identity = new(
        ScheduledGovernanceContract.ToolContractVersion, ScheduledGovernanceContract.SchemaHash,
        ScheduledGovernanceContract.PublishedCatalogVersion);

    internal static string BindEvidence(string projectId, string itemKey, Guid memoryId, string evidenceHash) =>
        GovernanceExceptionIdentity.Hash(new
        {
            Contract = "scheduled-review/deferred-insight/v1",
            Project = ProjectContext.IdentityKey(projectId),
            ItemKey = itemKey,
            MemoryId = memoryId,
            EvidenceHash = evidenceHash
        });

    public async Task<ScheduledGovernanceReviewedInsight?> TryBindAsync(
        GovernanceBatchExecuteRequest request, GovernanceReviewItem item, CancellationToken cancellationToken)
    {
        var actor = actors.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.ScheduledGovernance);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        if (!actor.IsAdmin || actor.TenantId is not { } tenantId || actor.UserId is not { } userId)
            throw new UnauthorizedAccessException("Scheduled governance requires a tenant owner or administrator.");

        var runId = ScheduledGovernanceService.NormalizeGovernanceRunId(request.GovernanceRunId);
        if (request.ExecutionMode != GovernanceBatchExecutionMode.Scheduled || request.DryRun ||
            request.MaxMutations is < 1 or > 100 || request.MaxDurationSeconds is < 1 or > 120 ||
            request.AllowHardDelete || request.AllowMaturedDelete || request.MaxRiskLevel != GovernanceBatchRiskLevel.Low ||
            !string.IsNullOrWhiteSpace(request.Cursor) ||
            request.SemanticAutoResolutionConfidenceThreshold != GovernanceEvidenceFingerprint.DeferredInsightMinimumConfidence ||
            request.AllowedActionTypes is not { Count: > 0 } actions ||
            !actions.Contains(GovernanceBatchActionType.ConversationInsightDisposition) ||
            actions.Except(ScheduledGovernanceContract.FixedReversibleActions).Any() ||
            (request.ReceiptContractIdentity is { } identity && identity != Identity) ||
            (request.ToolContractVersion ?? GovernanceToolContract.ToolContractVersion).Trim() != GovernanceToolContract.ToolContractVersion ||
            !string.Equals((request.SchemaHash ?? GovernanceToolContract.SchemaHash).Trim(),
                GovernanceToolContract.SchemaHash, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A reversible initial scheduled Insight dispatch request is required.", nameof(request));

        if (item.GovernanceRunId != runId || item.ItemKind != GovernanceItemKind.ConversationInsight ||
            item.RecommendedAction != nameof(GovernanceBatchActionType.ConversationInsightDisposition) ||
            item.AuthorityResourceId is not { } insightId || item.RelatedResourceIds.Count != 1 ||
            item.RelatedResourceIds[0] == Guid.Empty || item.SemanticEvidenceHash is not { Length: 64 } ||
            !item.SemanticEvidenceHash.All(char.IsAsciiHexDigitLower) ||
            ScheduledGovernanceAutomationEligibility.Evaluate(item).Eligibility != ScheduledGovernanceEligibility.AutomationActionable)
            return null;

        var prefix = $"insight:{insightId:N}:";
        if (!item.ItemKey.StartsWith(prefix, StringComparison.Ordinal) ||
            !long.TryParse(item.ItemKey.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var version) ||
            version <= 0 || version > DateTimeOffset.MaxValue.UtcTicks ||
            item.ItemKey != prefix + version.ToString(CultureInfo.InvariantCulture))
            return null;

        request = request with { GovernanceRunId = runId };
        var persisted = await ReadDecisionAsync(receipts, request, cancellationToken);
        var proof = persisted.GovernedExceptionStates.SingleOrDefault(state =>
            state.Key == $"insight:{insightId:D}" && state.Kind == nameof(GovernanceItemKind.ConversationInsight) &&
            state.Disposition == nameof(ConversationPromotionStatus.Deferred));
        if (proof is null || proof.EvidenceFingerprint != item.SemanticEvidenceHash ||
            proof.ScheduledBindingFingerprint != BindEvidence(item.ProjectId, item.ItemKey, item.RelatedResourceIds[0], item.SemanticEvidenceHash))
            return null;

        var snapshotToken = persisted.FinalSnapshotToken;
        var snapshot = await snapshots.GetSnapshotAsync(runId, snapshotToken, request.IsReReview,
            requireWriteAuthorization: true, cancellationToken);
        var projects = DurableMemoryGovernancePolicy.ToExecutionProjectIds(snapshot.Coverage.GovernanceProjectIds);
        GovernanceBatchExecutor.EnsureExplicitScopeMatchesSnapshot(request.ProjectIds, projects);
        if (!snapshot.Coverage.GovernanceProjectIds.Any(project => ProjectContext.Matches(project, item.ProjectId)))
            return null;
        ActorAuthorization.EnsureProjectAllowed(actor, ProjectContext.Normalize(item.ProjectId), write: true);

        var evidence = new ConversationInsightSemanticEvidence(item.RelatedResourceIds[0], item.ProjectId,
            new DateTimeOffset(version, TimeSpan.Zero), request.SemanticAutoResolutionConfidenceThreshold)
        {
            DeferredEvidenceHash = item.SemanticEvidenceHash
        };
        return new(tenantId, userId, runId, insightId, evidence,
            GovernanceBatchExecutor.CanonicalRequestHash(request, snapshotToken, projects), snapshotToken, request.MaxMutations);
    }

    internal static async Task<GovernanceRunReceiptResult> ReadDecisionAsync(
        IGovernanceRunReceiptService receipts, GovernanceBatchExecuteRequest request, CancellationToken cancellationToken)
    {
        var saved = await receipts.GetScheduledReceiptSnapshotAsync(request.GovernanceRunId, Identity, cancellationToken);
        ScheduledGovernanceExecutionDecisionGate.EnsureReversible(saved?.Receipt, request);
        if (saved is not { Lineage.IsValid: true } persisted)
            throw new GovernanceBatchException(GovernanceBatchErrorCode.SchemaCapabilityMismatch, "Scheduled governance lineage is unavailable.");

        return persisted.Receipt;
    }
}
