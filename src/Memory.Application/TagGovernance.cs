using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public static class CanonicalTagReasonCodes
{
    public const string ResultSelected = "ResultSelected";
    public const string UserRejected = "UserRejected";
    public const string IntentMismatch = "IntentMismatch";
    public const string FilterApplied = "FilterApplied";
    public const string SearchCandidateShown = "SearchCandidateShown";
    public const string HighImpressionLowSelection = "HighImpressionLowSelection";
    public const string StaleUnused = "StaleUnused";
    public const string DuplicateAlias = "DuplicateAlias";
    public const string Overbroad = "Overbroad";
    public const string TooSpecific = "TooSpecific";
    public const string TaxonomyConflict = "TaxonomyConflict";

    public static bool IsValid(string value) => value is
        ResultSelected or UserRejected or IntentMismatch or FilterApplied or SearchCandidateShown or
        HighImpressionLowSelection or StaleUnused or DuplicateAlias or Overbroad or TooSpecific or TaxonomyConflict;
}

public sealed record RecordTagTelemetryRequest(
    Guid DefinitionId,
    string ProjectId,
    CanonicalTagTelemetryKind Kind,
    string ReasonCode,
    string? RawQuery,
    string ResourceType,
    string ActorType);

public sealed record CanonicalTagQualityWindow(
    Guid DefinitionId,
    int Days,
    long Impressions,
    long FilterUses,
    long Selections,
    long Rejections,
    long Mismatches,
    decimal SelectionRate,
    decimal RejectionRate,
    decimal MismatchRate,
    decimal PrecisionProxy,
    IReadOnlyList<string> Signals,
    bool MeetsGovernanceThreshold)
{
    public string? CanonicalName { get; init; }
}

public sealed record CanonicalTagMergePreview(Guid SourceId, Guid TargetId, int AffectedBindings, int ConflictingBindings, IReadOnlyList<string> SampleResourceIds)
{
    public int BlockingHistoricalBindings { get; init; }
    public CanonicalTagMergeObservation? Confirmation { get; init; }
}

public sealed record CanonicalTagMergeObservation(long SourceRevision, long TargetRevision, string ImpactSha256);
public sealed record ConfirmCanonicalTagMergeRequest(Guid SourceId, Guid TargetId, long SourceRevision, long TargetRevision, string ImpactSha256, string RequestId);
public sealed record CanonicalTagMergeConfirmationResult(Guid ReceiptId, Guid SourceId, Guid TargetId, long SourceRevision,
    long TargetRevision, string ImpactSha256, int AffectedBindings, int ConflictingBindings, DateTimeOffset AppliedAt, bool Replayed);

public sealed class CanonicalTagMergeConfirmationConflictException(string code)
    : InvalidOperationException("The exact canonical tag merge confirmation could not be applied.")
{
    public string Code { get; } = code;
}

public sealed class CanonicalTagHistoricalBindingConflictException(int blockingBindings)
    : InvalidOperationException("The merge would overwrite historical bindings on the target tag.")
{
    public int BlockingBindings { get; } = blockingBindings;
}

public sealed record CanonicalTagSplitPreview(Guid SourceId, IReadOnlyList<string> CandidateResourceIds, int TotalBindings)
{
    public Guid ProposalId { get; init; }
    public long SourceRevision { get; init; }
    public bool Replayed { get; init; }
}

public sealed class CanonicalTagSplitPreviewConflictException(string code)
    : InvalidOperationException("The canonical tag split preview could not be prepared.")
{
    public const string InactiveDefinition = "CanonicalTagSplitInactive";
    public const string CandidatesChanged = "CanonicalTagSplitCandidatesChanged";

    public string Code { get; } = code;
}
public sealed record CanonicalTagLifecycleRequest(Guid DefinitionId, CanonicalTagGovernanceProposalKind Kind, string Value, long ExpectedRevision)
{
    public int? ExpectedActiveBindings { get; init; }
}

public sealed record CanonicalTagLifecyclePreviewResult(Guid DefinitionId, string ProjectId, string Name, long Revision, int ActiveBindingCount);
public sealed record CanonicalTagLifecycleResult(Guid AuditId, Guid DefinitionId, string ProjectId, string Name, CanonicalTagStatus Status, long Revision);

public sealed class CanonicalTagLifecycleConflictException(string code)
    : InvalidOperationException("The canonical tag lifecycle change could not be applied.")
{
    public const string InactiveDefinition = "CanonicalTagNotActive";
    public const string NameConflict = "CanonicalTagNameConflict";
    public const string ImpactChanged = "CanonicalTagImpactChanged";

    public string Code { get; } = code;
}

public sealed record CanonicalTagRegistryRelation(Guid TargetId, string TargetName, string Type);

public sealed record CanonicalTagRegistryEntry(
    Guid DefinitionId, string Name, CanonicalTagStatus Status, long Revision, Guid? RedirectToId,
    IReadOnlyList<string> Aliases, bool HasMoreAliases,
    IReadOnlyList<CanonicalTagRegistryRelation> Relations, bool HasMoreRelations);

public sealed record CanonicalTagRegistryPage(
    string ProjectId, int Offset, bool HasMore, IReadOnlyList<CanonicalTagRegistryEntry> Items);

public interface ICanonicalTagGovernanceService
{
    Task RecordAsync(RecordTagTelemetryRequest request, CancellationToken cancellationToken);
    Task<int> ReconcileAsync(string projectId, DateOnly? day, CancellationToken cancellationToken);
    Task<CanonicalTagRegistryPage> ListAsync(string projectId, string? search, CanonicalTagStatus? status, int offset, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<CanonicalTagQualityWindow>> GetQualityAsync(string projectId, int days, int minimumSamples, CancellationToken cancellationToken);
    Task<CanonicalTagMergePreview> PreviewMergeAsync(string projectId, Guid sourceId, Guid targetId, CancellationToken cancellationToken);
    Task ApplyMergeAsync(string projectId, Guid sourceId, Guid targetId, long expectedSourceRevision, CancellationToken cancellationToken);
    Task<CanonicalTagMergeConfirmationResult> ConfirmMergeAsync(string projectId, ConfirmCanonicalTagMergeRequest request, CancellationToken cancellationToken);
    Task<CanonicalTagSplitPreview> PreviewSplitAsync(string projectId, Guid sourceId, IReadOnlyList<string> candidateResourceIds, CancellationToken cancellationToken);
    Task<CanonicalTagLifecyclePreviewResult> PreviewLifecycleAsync(string projectId, Guid definitionId, long expectedRevision, CancellationToken cancellationToken);
    Task<CanonicalTagLifecycleResult> ApplyLifecycleAsync(string projectId, CanonicalTagLifecycleRequest request, CancellationToken cancellationToken);
}

public sealed class CanonicalTagGovernanceService(
    IApplicationDbContext dbContext,
    IRequestActorAccessor actorAccessor,
    IClock clock) : ICanonicalTagGovernanceService
{
    public async Task RecordAsync(RecordTagTelemetryRequest request, CancellationToken cancellationToken)
    {
        var actor = RequireActor(SecurityScopes.MemoryWrite);
        var projectId = ProjectContext.Normalize(request.ProjectId);
        ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: true);
        if (!CanonicalTagReasonCodes.IsValid(request.ReasonCode)) throw new InvalidOperationException("Tag telemetry reason code is not supported.");
        var definition = await Scope(dbContext.CanonicalTagDefinitions, actor).SingleOrDefaultAsync(x => x.Id == request.DefinitionId && Memory.Application.ProjectContext.Matches(x.ProjectId, projectId), cancellationToken)
            ?? throw new UnauthorizedAccessException("Canonical tag is not available.");
        var now = clock.UtcNow;
        await dbContext.CanonicalTagTelemetryEvents.AddAsync(new CanonicalTagTelemetryEvent
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            DefinitionId = definition.Id,
            ProjectId = projectId,
            Kind = request.Kind,
            ReasonCode = request.ReasonCode,
            QueryHash = string.IsNullOrWhiteSpace(request.RawQuery) ? string.Empty : HashQuery(request.RawQuery),
            ResourceType = RequireText(request.ResourceType, nameof(request.ResourceType), 100),
            ActorType = RequireText(request.ActorType, nameof(request.ActorType), 100),
            CreatedAt = now
        }, cancellationToken);
        definition.LastUsedAt = now;
        definition.UpdatedAt = now;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public Task<int> ReconcileAsync(string projectId, DateOnly? day, CancellationToken cancellationToken)
    {
        var actor = RequireActor(SecurityScopes.SecurityManage);
        var normalized = ProjectContext.Normalize(projectId);
        ActorAuthorization.EnsureProjectAllowed(actor, normalized, write: true);
        return dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await dbContext.AcquireTransactionLockAsync(CanonicalTagDailyReconciliation.LockKey, ct);
            var now = clock.UtcNow;
            var targetDay = day ?? DateOnly.FromDateTime(now.UtcDateTime);
            var events = Scope(dbContext.CanonicalTagTelemetryEvents, actor)
                .Where(x => ProjectContext.Matches(x.ProjectId, normalized));
            var count = await CanonicalTagDailyReconciliation.RebuildAsync(dbContext, events, targetDay, targetDay.AddDays(1), now, ct);
            var definitions = await Scope(dbContext.CanonicalTagDefinitions, actor)
                .Where(x => ProjectContext.Matches(x.ProjectId, normalized)).ToArrayAsync(ct);
            foreach (var definition in definitions) definition.LastValidatedAt = now;
            await dbContext.SaveChangesAsync(ct);
            return count;
        }, cancellationToken);
    }

    public async Task<CanonicalTagRegistryPage> ListAsync(
        string projectId, string? search, CanonicalTagStatus? status, int offset, int limit, CancellationToken cancellationToken)
    {
        const int maxRelated = 8;
        var actor = RequireActor(SecurityScopes.MemoryRead);
        var project = projectId.Trim();
        var searchText = search?.Trim() ?? string.Empty;
        if (project.Length is 0 or > 200 || project.Any(char.IsControl) || project == ProjectContext.AllProjectIdsSentinel ||
            ProjectContext.IsShared(project) || ProjectContext.IsUser(project) || ProjectContext.Matches(project, ProjectContext.DefaultProjectId) ||
            searchText.Length > 100 || searchText.Any(char.IsControl) ||
            (status.HasValue && !Enum.IsDefined(status.Value)) || offset is < 0 or > 10_000 || limit is < 1 or > 50)
            throw new ArgumentException("A valid explicit project and bounded canonical tag registry query are required.");

        ActorAuthorization.EnsureProjectAllowed(actor, project, write: false);
        var visibleDefinitions = Scope(dbContext.CanonicalTagDefinitions.AsNoTracking(), actor)
            .Where(definition => ProjectContext.Matches(definition.ProjectId, project));
        var visibleAliases = Scope(dbContext.CanonicalTagAliases.AsNoTracking(), actor)
            .Where(alias => ProjectContext.Matches(alias.ProjectId, project));
        var visibleRelations = from relation in dbContext.CanonicalTagRelations.AsNoTracking()
                               join target in visibleDefinitions on relation.TargetDefinitionId equals target.Id
                               select new { relation.Id, relation.SourceDefinitionId, relation.RelationType, Target = target };
        var matching = visibleDefinitions;
        if (status.HasValue)
            matching = matching.Where(definition => definition.Status == status.Value);

        if (searchText.Length > 0)
        {
            var prefix = CanonicalTagResolver.NormalizeTag(searchText);
            if (prefix.Length == 0)
                return new(project, offset, false, []);

            matching = matching.Where(definition => definition.NormalizedName.StartsWith(prefix) ||
                visibleAliases.Any(alias => alias.DefinitionId == definition.Id && alias.OwnerUserId == definition.OwnerUserId &&
                    alias.NormalizedAlias.StartsWith(prefix)));
        }

        var rows = await matching.OrderBy(definition => definition.NormalizedName).ThenBy(definition => definition.Id)
            .Skip(offset).Take(limit + 1)
            .Select(definition => new
            {
                definition.Id,
                definition.CanonicalName,
                definition.Status,
                definition.Revision,
                RedirectId = visibleDefinitions.Where(target => target.Id == definition.RedirectToId && target.OwnerUserId == definition.OwnerUserId)
                    .Select(target => (Guid?)target.Id).FirstOrDefault(),
                Aliases = visibleAliases.Where(alias => alias.DefinitionId == definition.Id && alias.OwnerUserId == definition.OwnerUserId)
                    .OrderBy(alias => alias.NormalizedAlias).ThenBy(alias => alias.Id).Take(maxRelated + 1)
                    .Select(alias => alias.Alias).ToArray(),
                Relations = visibleRelations.Where(relation => relation.SourceDefinitionId == definition.Id &&
                        relation.Target.OwnerUserId == definition.OwnerUserId)
                    .OrderBy(relation => relation.RelationType).ThenBy(relation => relation.Target.NormalizedName).ThenBy(relation => relation.Id)
                    .Take(maxRelated + 1)
                    .Select(relation => new CanonicalTagRegistryRelation(relation.Target.Id, relation.Target.CanonicalName, relation.RelationType))
                    .ToArray()
            }).ToArrayAsync(cancellationToken);
        return new(project, offset, rows.Length > limit && offset + limit <= 10_000,
            rows.Take(limit).Select(row => new CanonicalTagRegistryEntry(row.Id, row.CanonicalName, row.Status, row.Revision, row.RedirectId,
                row.Aliases.Take(maxRelated).ToArray(), row.Aliases.Length > maxRelated,
                row.Relations.Take(maxRelated).ToArray(), row.Relations.Length > maxRelated)).ToArray());
    }

    public async Task<IReadOnlyList<CanonicalTagQualityWindow>> GetQualityAsync(string projectId, int days, int minimumSamples, CancellationToken cancellationToken)
    {
        var actor = RequireActor(SecurityScopes.MemoryRead);
        var normalized = ProjectContext.Normalize(projectId);
        ActorAuthorization.EnsureProjectAllowed(actor, normalized, write: false);
        if (days is not 7 and not 30 and not 90) throw new InvalidOperationException("Tag quality window must be 7, 30, or 90 days.");
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var since = today.AddDays(1 - days);
        var totals = Scope(dbContext.CanonicalTagDailyAggregates.AsNoTracking(), actor)
            .Where(x => ProjectContext.Matches(x.ProjectId, normalized) && x.Day >= since && x.Day <= today)
            .GroupBy(x => x.DefinitionId)
            .Select(group => new
            {
                DefinitionId = group.Key,
                Impressions = group.Sum(x => x.SearchImpressions),
                FilterUses = group.Sum(x => x.FilterUses),
                Selections = group.Sum(x => x.Selections),
                Rejections = group.Sum(x => x.Rejections),
                Mismatches = group.Sum(x => x.Mismatches)
            });
        var definitions = Scope(dbContext.CanonicalTagDefinitions.AsNoTracking(), actor)
            .Where(x => ProjectContext.Matches(x.ProjectId, normalized));
        var aggregates = await (from total in totals
                                join definition in definitions on total.DefinitionId equals definition.Id into visible
                                from definition in visible.DefaultIfEmpty()
                                select new { Total = total, CanonicalName = definition == null ? null : definition.CanonicalName })
            .ToArrayAsync(cancellationToken);
        return aggregates.Select(row =>
        {
            var group = row.Total;
            var impressions = group.Impressions;
            var selections = group.Selections;
            var rejections = group.Rejections;
            var mismatches = group.Mismatches;
            var selectionRate = Rate(selections, impressions);
            var rejectionRate = Rate(rejections, Math.Max(1, selections + rejections));
            var mismatchRate = Rate(mismatches, Math.Max(1, impressions));
            var precision = Math.Clamp(selectionRate * (1m - rejectionRate) * (1m - mismatchRate), 0m, 1m);
            var signals = new List<string>();
            if (impressions >= minimumSamples && selectionRate < 0.05m) signals.Add(CanonicalTagReasonCodes.HighImpressionLowSelection);
            if (rejectionRate >= 0.25m) signals.Add(CanonicalTagReasonCodes.Overbroad);
            if (mismatchRate >= 0.20m) signals.Add(CanonicalTagReasonCodes.TaxonomyConflict);
            if (impressions == 0) signals.Add(CanonicalTagReasonCodes.StaleUnused);
            return new CanonicalTagQualityWindow(group.DefinitionId, days, impressions, group.FilterUses, selections, rejections, mismatches, selectionRate, rejectionRate, mismatchRate, precision, signals, impressions >= minimumSamples)
            {
                CanonicalName = row.CanonicalName
            };
        }).ToArray();
    }

    public async Task<CanonicalTagMergePreview> PreviewMergeAsync(string projectId, Guid sourceId, Guid targetId, CancellationToken cancellationToken)
    {
        var actor = RequireActor(SecurityScopes.MemoryRead);
        var normalized = ProjectContext.Normalize(projectId);
        var (source, target) = await LoadDefinitionsAsync(normalized, sourceId, targetId, actor, cancellationToken);
        var sameOwner = HasSameOwner(source, target);
        var sourceBindings = await MergeBindings(normalized, source, actor, sameOwner)
            .Where(binding => binding.Status == "Active").AsNoTracking().ToArrayAsync(cancellationToken);
        var (activeTargets, historicalTargets) = await ReadMergeTargetKeysAsync(normalized, target, actor, sameOwner, cancellationToken);
        var conflicts = sourceBindings.Count(binding => activeTargets.Contains((binding.ResourceType, binding.ResourceId)));
        var blocking = sourceBindings.Count(binding => historicalTargets.Contains((binding.ResourceType, binding.ResourceId)));
        var confirmation = blocking == 0 && actor.HasScope(SecurityScopes.SecurityManage) && OwnsBothDefinitions(actor, normalized, source, target) &&
            source.Status == CanonicalTagStatus.Active && target.Status == CanonicalTagStatus.Active &&
            source.Revision is > 0 and < long.MaxValue && target.Revision > 0 &&
            !await AliasAlreadyExistsAsync(source, cancellationToken)
            ? ObserveMerge(normalized, source, target, sourceBindings, activeTargets, historicalTargets) : null;
        return new(sourceId, targetId, sourceBindings.Length, conflicts, sourceBindings.Take(25).Select(x => x.ResourceType + ":" + x.ResourceId).ToArray())
        {
            BlockingHistoricalBindings = blocking,
            Confirmation = confirmation
        };
    }

    public async Task ApplyMergeAsync(string projectId, Guid sourceId, Guid targetId, long expectedSourceRevision, CancellationToken cancellationToken)
        => _ = await ApplyMergeCoreAsync(projectId, sourceId, targetId, expectedSourceRevision, null, cancellationToken);

    public async Task<CanonicalTagMergeConfirmationResult> ConfirmMergeAsync(string projectId, ConfirmCanonicalTagMergeRequest request, CancellationToken cancellationToken)
    {
        if (!IsExplicitTagProject(projectId) || request.SourceId == Guid.Empty || request.TargetId == Guid.Empty || request.SourceId == request.TargetId ||
            request.SourceRevision is <= 0 or long.MaxValue || request.TargetRevision <= 0 || request.ImpactSha256 is not { Length: 64 } ||
            !request.ImpactSha256.All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f') ||
            request.RequestId is not { Length: >= 1 and <= 128 } ||
            !request.RequestId.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-'))
            throw new ArgumentException("An explicit scoped merge observation and request identity are required.");

        return (await ApplyMergeCoreAsync(projectId, request.SourceId, request.TargetId, request.SourceRevision, request, cancellationToken))!;
    }

    private Task<CanonicalTagMergeConfirmationResult?> ApplyMergeCoreAsync(string projectId, Guid sourceId, Guid targetId,
        long expectedSourceRevision, ConfirmCanonicalTagMergeRequest? confirmation, CancellationToken cancellationToken)
    {
        return dbContext.ExecuteInTransactionAsync<CanonicalTagMergeConfirmationResult?>(async ct =>
        {
            var actor = RequireActor(SecurityScopes.SecurityManage);
            if (confirmation is not null)
            {
                ActorAuthorization.EnsureAuthenticatedUser(actor);
                ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
            }
            var normalized = ProjectContext.Normalize(projectId);
            ActorAuthorization.EnsureProjectAllowed(actor, normalized, write: true);
            await CanonicalTagMutationAuthority.LockAsync(dbContext, actor.TenantId!.Value, normalized, ct);
            var (source, target) = await LoadDefinitionsAsync(normalized, sourceId, targetId, actor, ct);
            var projectKey = ProjectContext.IdentityKey(normalized);
            if (confirmation is not null)
            {
                if (!OwnsBothDefinitions(actor, normalized, source, target)) throw new UnauthorizedAccessException("Tags are not available for confirmation.");
                var retained = await dbContext.CanonicalTagMergeReceipts.AsNoTracking().SingleOrDefaultAsync(receipt =>
                    receipt.TenantId == actor.TenantId.Value && receipt.ActorUserId == actor.UserId!.Value &&
                    receipt.ProjectKey == projectKey && receipt.RequestId == confirmation.RequestId, ct);
                if (retained is not null)
                {
                    if (retained.SourceId != sourceId || retained.TargetId != targetId || retained.SourceRevision != confirmation.SourceRevision ||
                        retained.TargetRevision != confirmation.TargetRevision || retained.ImpactSha256 != confirmation.ImpactSha256)
                        throw new CanonicalTagMergeConfirmationConflictException("RequestIdentityMismatch");
                    return ToConfirmationResult(retained, replayed: true);
                }
                if (source.Revision != expectedSourceRevision || target.Revision != confirmation.TargetRevision ||
                    source.Status != CanonicalTagStatus.Active || target.Status != CanonicalTagStatus.Active)
                    throw new CanonicalTagMergeConfirmationConflictException("MergeObservationChanged");
            }
            if (source.Revision != expectedSourceRevision) throw new DbUpdateConcurrencyException("Canonical tag revision conflict; reload before retrying.");
            if (source.Status != CanonicalTagStatus.Active || target.Status != CanonicalTagStatus.Active) throw new InvalidOperationException("Only active canonical tags can be merged.");
            var sameOwner = HasSameOwner(source, target);
            var tenantId = sameOwner ? target.TenantId : actor.TenantId;
            var ownerUserId = sameOwner ? target.OwnerUserId : actor.UserId;
            var sourceBindings = await MergeBindings(normalized, source, actor, sameOwner)
                .Where(binding => binding.Status == "Active").ToArrayAsync(ct);
            var (activeTargets, historicalTargets) = await ReadMergeTargetKeysAsync(normalized, target, actor, sameOwner, ct);
            var blockingBindings = sourceBindings.Count(binding => historicalTargets.Contains((binding.ResourceType, binding.ResourceId)));
            if (blockingBindings > 0) throw new CanonicalTagHistoricalBindingConflictException(blockingBindings);
            CanonicalTagMergeReceipt? mergeReceipt = null;
            if (confirmation is not null)
            {
                var observed = ObserveMerge(normalized, source, target, sourceBindings, activeTargets, historicalTargets);
                if (observed.ImpactSha256 != confirmation.ImpactSha256 || await AliasAlreadyExistsAsync(source, ct))
                    throw new CanonicalTagMergeConfirmationConflictException("MergeObservationChanged");
                var appliedAt = clock.UtcNow;
                appliedAt = appliedAt.AddTicks(-(appliedAt.Ticks % TimeSpan.TicksPerMicrosecond));
                mergeReceipt = new()
                {
                    TenantId = actor.TenantId.Value,
                    ActorUserId = actor.UserId!.Value,
                    ProjectId = normalized,
                    ProjectKey = projectKey,
                    RequestId = confirmation.RequestId,
                    SourceId = sourceId,
                    TargetId = targetId,
                    SourceRevision = observed.SourceRevision,
                    TargetRevision = observed.TargetRevision,
                    ImpactSha256 = observed.ImpactSha256,
                    AppliedAt = appliedAt,
                    AffectedBindings = sourceBindings.Length,
                    ConflictingBindings = sourceBindings.Count(binding => activeTargets.Contains((binding.ResourceType, binding.ResourceId)))
                };
                dbContext.CanonicalTagMergeReceipts.Add(mergeReceipt);
            }
            foreach (var binding in sourceBindings)
            {
                if (!activeTargets.Contains((binding.ResourceType, binding.ResourceId)))
                {
                    await dbContext.CanonicalTagBindings.AddAsync(new CanonicalTagBinding
                    {
                        TenantId = tenantId,
                        OwnerUserId = ownerUserId,
                        DefinitionId = targetId,
                        ProjectId = normalized,
                        ResourceType = binding.ResourceType,
                        ResourceId = binding.ResourceId,
                        Source = "GovernanceMerge",
                        Confidence = binding.Confidence,
                        EvidenceRef = $"merge:{sourceId:D}",
                        Status = "Active",
                        CreatedAt = clock.UtcNow,
                        LastValidatedAt = clock.UtcNow
                    }, ct);
                }
                binding.Status = "Superseded";
                binding.LastValidatedAt = clock.UtcNow;
            }
            source.Status = CanonicalTagStatus.Superseded;
            source.RedirectToId = targetId;
            source.Revision++;
            source.LastValidatedAt = clock.UtcNow;
            source.UpdatedAt = clock.UtcNow;
            await dbContext.CanonicalTagAliases.AddAsync(new CanonicalTagAlias
            {
                TenantId = tenantId,
                OwnerUserId = ownerUserId,
                DefinitionId = targetId,
                ProjectId = normalized,
                Alias = source.CanonicalName,
                NormalizedAlias = source.NormalizedName
            }, ct);
            await dbContext.CanonicalTagGovernanceProposals.AddAsync(new CanonicalTagGovernanceProposal
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.UserId,
                ProjectId = normalized,
                Kind = CanonicalTagGovernanceProposalKind.Merge,
                Status = CanonicalTagGovernanceProposalStatus.Applied,
                SourceDefinitionId = sourceId,
                TargetDefinitionId = targetId,
                ProposedValue = target.CanonicalName,
                ReasonCode = CanonicalTagReasonCodes.DuplicateAlias,
                AffectedBindingCount = sourceBindings.Length,
                Confidence = 1m,
                CandidateResourceIdsJson = JsonSerializer.Serialize(sourceBindings.Select(x => x.ResourceId)),
                CreatedAt = clock.UtcNow,
                UpdatedAt = clock.UtcNow,
                AppliedAt = clock.UtcNow
            }, ct);
            await dbContext.SaveChangesAsync(ct);
            return mergeReceipt is null ? null : ToConfirmationResult(mergeReceipt, replayed: false);
        }, cancellationToken);
    }

    private static bool IsExplicitTagProject(string? project) => project is { Length: > 0 and <= 512 } &&
        !string.IsNullOrWhiteSpace(project) && !project.Any(char.IsControl) &&
        !ProjectContext.Matches(project, ProjectContext.DefaultProjectId) && !ProjectContext.IsShared(project) &&
        !ProjectContext.IsUser(project) && !project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal);

    private static bool OwnsBothDefinitions(ContextHubRequestActor actor, string project, CanonicalTagDefinition source, CanonicalTagDefinition target)
        => actor.HasUser && IsExplicitTagProject(project) && source.TenantId == actor.TenantId && target.TenantId == actor.TenantId &&
            source.OwnerUserId == actor.UserId && target.OwnerUserId == actor.UserId;

    private Task<bool> AliasAlreadyExistsAsync(CanonicalTagDefinition source, CancellationToken ct)
        => dbContext.CanonicalTagAliases.AsNoTracking().AnyAsync(alias => alias.TenantId == source.TenantId && alias.OwnerUserId == source.OwnerUserId &&
            ProjectContext.Matches(alias.ProjectId, source.ProjectId) && alias.NormalizedAlias == source.NormalizedName, ct);

    private static CanonicalTagMergeObservation ObserveMerge(string project, CanonicalTagDefinition source, CanonicalTagDefinition target,
        IEnumerable<CanonicalTagBinding> bindings, IReadOnlySet<(string Type, string Id)> active, IReadOnlySet<(string Type, string Id)> historical)
    {
        var identity = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Contract = "CanonicalTagMerge/v1",
            Project = ProjectContext.IdentityKey(project),
            Source = new { source.Id, source.Revision, source.NormalizedName },
            Target = new { target.Id, target.Revision, target.NormalizedName },
            Bindings = bindings.OrderBy(binding => binding.Id).Select(binding => new
            {
                binding.Id,
                binding.ResourceType,
                binding.ResourceId,
                binding.Confidence,
                TargetActive = active.Contains((binding.ResourceType, binding.ResourceId)),
                TargetHistorical = historical.Contains((binding.ResourceType, binding.ResourceId))
            })
        });
        return new(source.Revision, target.Revision, Convert.ToHexStringLower(SHA256.HashData(identity)));
    }

    private static CanonicalTagMergeConfirmationResult ToConfirmationResult(CanonicalTagMergeReceipt receipt, bool replayed)
        => new(receipt.Id, receipt.SourceId, receipt.TargetId, receipt.SourceRevision, receipt.TargetRevision, receipt.ImpactSha256,
            receipt.AffectedBindings, receipt.ConflictingBindings, receipt.AppliedAt, replayed);

    public async Task<CanonicalTagSplitPreview> PreviewSplitAsync(string projectId, Guid sourceId, IReadOnlyList<string> candidateResourceIds, CancellationToken cancellationToken)
    {
        var actor = RequireActor(SecurityScopes.SecurityManage);
        ActorAuthorization.EnsureAuthenticatedUser(actor);
        if (!IsExplicitTagProject(projectId) || sourceId == Guid.Empty || candidateResourceIds is not { Count: > 0 and <= 5000 } ||
            candidateResourceIds.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl)))
        {
            throw new ArgumentException("An explicit project, source tag, and bounded candidate list are required.");
        }

        var project = ProjectContext.Normalize(projectId);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        var candidates = candidateResourceIds.Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToArray();

        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!transaction.OwnsTransaction)
            throw new InvalidOperationException("A split preview requires its own transaction.");

        await CanonicalTagMutationAuthority.LockAsync(dbContext, actor.TenantId!.Value, project, cancellationToken);
        var definition = await dbContext.CanonicalTagDefinitions.AsNoTracking().SingleOrDefaultAsync(tag =>
            tag.Id == sourceId && tag.TenantId == actor.TenantId && tag.OwnerUserId == actor.UserId &&
            ProjectContext.Matches(tag.ProjectId, project), cancellationToken)
            ?? throw new UnauthorizedAccessException("Canonical tag is not available.");
        if (definition.Status != CanonicalTagStatus.Active || definition.Revision <= 0)
            throw new CanonicalTagSplitPreviewConflictException(CanonicalTagSplitPreviewConflictException.InactiveDefinition);

        var active = dbContext.CanonicalTagBindings.AsNoTracking().Where(binding =>
            binding.DefinitionId == definition.Id && binding.TenantId == definition.TenantId && binding.OwnerUserId == definition.OwnerUserId &&
            ProjectContext.Matches(binding.ProjectId, project) && binding.Status == "Active");
        var selected = await active.Where(binding => candidates.Contains(binding.ResourceId))
            .Select(binding => new { binding.Id, binding.ResourceType, binding.ResourceId })
            .Take(candidates.Length + 1).ToArrayAsync(cancellationToken);
        if (selected.Length != candidates.Length || !selected.Select(binding => binding.ResourceId)
            .ToHashSet(StringComparer.Ordinal).SetEquals(candidates))
            throw new CanonicalTagSplitPreviewConflictException(CanonicalTagSplitPreviewConflictException.CandidatesChanged);

        var total = await active.CountAsync(cancellationToken);
        var snapshot = JsonSerializer.SerializeToUtf8Bytes(new
        {
            definition.Id,
            definition.Revision,
            TotalBindings = total,
            Bindings = selected.OrderBy(binding => binding.Id)
        });
        // Split proposals have no proposed target value yet. Store a versioned observation for exact pending replay.
        var observation = "split-preview-v1:" + Convert.ToHexStringLower(SHA256.HashData(snapshot));
        var existing = await dbContext.CanonicalTagGovernanceProposals.AsNoTracking().Where(proposal =>
            proposal.TenantId == actor.TenantId && proposal.OwnerUserId == actor.UserId && ProjectContext.Matches(proposal.ProjectId, project) &&
            proposal.SourceDefinitionId == definition.Id && proposal.Kind == CanonicalTagGovernanceProposalKind.Split &&
            proposal.Status == CanonicalTagGovernanceProposalStatus.Pending && proposal.ProposedValue == observation)
            .OrderBy(proposal => proposal.CreatedAt).ThenBy(proposal => proposal.Id).FirstOrDefaultAsync(cancellationToken);

        var now = clock.UtcNow;
        var proposal = existing ?? new CanonicalTagGovernanceProposal
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = definition.ProjectId,
            Kind = CanonicalTagGovernanceProposalKind.Split,
            Status = CanonicalTagGovernanceProposalStatus.Pending,
            SourceDefinitionId = sourceId,
            ProposedValue = observation,
            ReasonCode = CanonicalTagReasonCodes.TooSpecific,
            CandidateResourceIdsJson = JsonSerializer.Serialize(candidates),
            AffectedBindingCount = candidates.Length,
            Confidence = 0m,
            CreatedAt = now,
            UpdatedAt = now
        };
        if (existing is null)
        {
            await dbContext.CanonicalTagGovernanceProposals.AddAsync(proposal, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        var storedCandidates = existing is null ? candidates : JsonSerializer.Deserialize<string[]>(proposal.CandidateResourceIdsJson);
        if (storedCandidates is null || proposal.AffectedBindingCount != candidates.Length || storedCandidates.Length != candidates.Length ||
            !storedCandidates.ToHashSet(StringComparer.Ordinal).SetEquals(candidates))
            throw new CanonicalTagSplitPreviewConflictException(CanonicalTagSplitPreviewConflictException.CandidatesChanged);

        await transaction.CommitAsync(cancellationToken);
        return new(sourceId, storedCandidates, total) { ProposalId = proposal.Id, SourceRevision = definition.Revision, Replayed = existing is not null };
    }

    public Task<CanonicalTagLifecyclePreviewResult> PreviewLifecycleAsync(string projectId, Guid definitionId, long expectedRevision,
        CancellationToken cancellationToken)
    {
        var actor = RequireActor(SecurityScopes.SecurityManage);
        var project = RequireLifecycleProject(projectId, definitionId, expectedRevision, actor);
        return dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await CanonicalTagMutationAuthority.LockAsync(dbContext, actor.TenantId!.Value, project, ct);
            var definition = await ReadActiveLifecycleDefinitionAsync(dbContext.CanonicalTagDefinitions.AsNoTracking(),
                project, definitionId, expectedRevision, actor, ct);
            var bindingCount = await CountActiveLifecycleBindingsAsync(project, definition, ct);
            return new CanonicalTagLifecyclePreviewResult(definition.Id, project, definition.CanonicalName, definition.Revision, bindingCount);
        }, cancellationToken);
    }

    public Task<CanonicalTagLifecycleResult> ApplyLifecycleAsync(string projectId, CanonicalTagLifecycleRequest request, CancellationToken cancellationToken)
    {
        var actor = RequireActor(SecurityScopes.SecurityManage);
        var project = RequireLifecycleProject(projectId, request.DefinitionId, request.ExpectedRevision, actor);
        if (request.ExpectedActiveBindings < 0 ||
            request.Kind is not CanonicalTagGovernanceProposalKind.Rename and not CanonicalTagGovernanceProposalKind.Deprecate)
            throw new ArgumentException("A valid lifecycle operation and expected binding count are required.");

        var name = request.Value?.Trim() ?? string.Empty;
        var normalizedName = string.Empty;
        if (request.Kind == CanonicalTagGovernanceProposalKind.Rename)
        {
            if (name.Length is 0 or > 200 || name.Any(char.IsControl))
                throw new ArgumentException("A valid canonical tag name is required.");
            normalizedName = CanonicalTagResolver.NormalizeTag(name);
            if (normalizedName.Length is 0 or > 200)
                throw new ArgumentException("A valid normalized canonical tag name is required.");
        }

        return dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await CanonicalTagMutationAuthority.LockAsync(dbContext, actor.TenantId!.Value, project, ct);
            return await ApplyLifecycleWithinTransactionAsync(project, request, name, normalizedName, actor, ct);
        }, cancellationToken);
    }

    private async Task<CanonicalTagLifecycleResult> ApplyLifecycleWithinTransactionAsync(string project, CanonicalTagLifecycleRequest request,
        string name, string normalizedName, ContextHubRequestActor actor, CancellationToken cancellationToken)
    {
        var definition = await ReadActiveLifecycleDefinitionAsync(dbContext.CanonicalTagDefinitions,
            project, request.DefinitionId, request.ExpectedRevision, actor, cancellationToken);
        var bindingCount = await CountActiveLifecycleBindingsAsync(project, definition, cancellationToken);
        if (request.ExpectedActiveBindings is { } expectedBindings && bindingCount != expectedBindings)
            throw new CanonicalTagLifecycleConflictException(CanonicalTagLifecycleConflictException.ImpactChanged);

        if (request.Kind == CanonicalTagGovernanceProposalKind.Rename)
            await RenameDefinitionAsync(definition, name, normalizedName, cancellationToken);
        else
            definition.Status = CanonicalTagStatus.Deprecated;

        var now = clock.UtcNow;
        definition.Revision++;
        definition.LastValidatedAt = now;
        definition.UpdatedAt = now;
        var proposal = new CanonicalTagGovernanceProposal
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = definition.ProjectId,
            Kind = request.Kind,
            Status = CanonicalTagGovernanceProposalStatus.Applied,
            SourceDefinitionId = definition.Id,
            ProposedValue = request.Kind == CanonicalTagGovernanceProposalKind.Rename ? definition.CanonicalName : "Deprecated",
            ReasonCode = request.Kind == CanonicalTagGovernanceProposalKind.Rename ? CanonicalTagReasonCodes.DuplicateAlias : CanonicalTagReasonCodes.StaleUnused,
            AffectedBindingCount = bindingCount,
            Confidence = 1m,
            CandidateResourceIdsJson = "[]",
            CreatedAt = now,
            UpdatedAt = now,
            AppliedAt = now
        };
        await dbContext.CanonicalTagGovernanceProposals.AddAsync(proposal, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new(proposal.Id, definition.Id, project, definition.CanonicalName, definition.Status, definition.Revision);
    }

    private static string RequireLifecycleProject(string projectId, Guid definitionId, long expectedRevision, ContextHubRequestActor actor)
    {
        var project = projectId.Trim();
        if (project.Length is 0 or > 200 || project.Any(char.IsControl) || project == ProjectContext.AllProjectIdsSentinel ||
            ProjectContext.IsShared(project) || ProjectContext.IsUser(project) || ProjectContext.Matches(project, ProjectContext.DefaultProjectId) ||
            definitionId == Guid.Empty || expectedRevision <= 0)
            throw new ArgumentException("A valid explicit project, definition and revision are required.");

        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        return project;
    }

    private static async Task<CanonicalTagDefinition> ReadActiveLifecycleDefinitionAsync(IQueryable<CanonicalTagDefinition> definitions,
        string project, Guid definitionId, long expectedRevision, ContextHubRequestActor actor, CancellationToken cancellationToken)
    {
        var definition = await Scope(definitions, actor).SingleOrDefaultAsync(x =>
            ProjectContext.Matches(x.ProjectId, project) && x.Id == definitionId, cancellationToken)
            ?? throw new UnauthorizedAccessException("Canonical tag is not available.");

        if (definition.Revision != expectedRevision || definition.Revision == long.MaxValue)
            throw new DbUpdateConcurrencyException("Canonical tag revision conflict; reload before retrying.");
        if (definition.Status != CanonicalTagStatus.Active)
            throw new CanonicalTagLifecycleConflictException(CanonicalTagLifecycleConflictException.InactiveDefinition);
        return definition;
    }

    private Task<int> CountActiveLifecycleBindingsAsync(string project, CanonicalTagDefinition definition, CancellationToken cancellationToken)
        => dbContext.CanonicalTagBindings.CountAsync(binding =>
            binding.TenantId == definition.TenantId && ProjectContext.Matches(binding.ProjectId, project) &&
            binding.DefinitionId == definition.Id && binding.Status == "Active", cancellationToken);

    private async Task RenameDefinitionAsync(CanonicalTagDefinition definition, string name, string normalizedName, CancellationToken cancellationToken)
    {
        if (definition.CanonicalName == name)
            throw new ArgumentException("The new canonical tag name must differ from the current name.");

        var definitionCollision = await dbContext.CanonicalTagDefinitions.AnyAsync(other =>
            other.TenantId == definition.TenantId && other.OwnerUserId == definition.OwnerUserId &&
            ProjectContext.Matches(other.ProjectId, definition.ProjectId) && other.Id != definition.Id &&
            other.NormalizedName == normalizedName, cancellationToken);
        var aliases = await dbContext.CanonicalTagAliases.AsNoTracking().Where(alias =>
            alias.TenantId == definition.TenantId && alias.OwnerUserId == definition.OwnerUserId &&
            ProjectContext.Matches(alias.ProjectId, definition.ProjectId) &&
            (alias.NormalizedAlias == normalizedName || alias.NormalizedAlias == definition.NormalizedName))
            .Select(alias => new { alias.DefinitionId, alias.NormalizedAlias }).ToArrayAsync(cancellationToken);
        if (definitionCollision || aliases.Any(alias => alias.DefinitionId != definition.Id))
            throw new CanonicalTagLifecycleConflictException(CanonicalTagLifecycleConflictException.NameConflict);

        if (definition.NormalizedName != normalizedName && !aliases.Any(alias => alias.NormalizedAlias == definition.NormalizedName))
        {
            await dbContext.CanonicalTagAliases.AddAsync(new CanonicalTagAlias
            {
                TenantId = definition.TenantId,
                OwnerUserId = definition.OwnerUserId,
                DefinitionId = definition.Id,
                ProjectId = definition.ProjectId,
                Alias = definition.CanonicalName,
                NormalizedAlias = definition.NormalizedName
            }, cancellationToken);
        }

        definition.CanonicalName = name;
        definition.NormalizedName = normalizedName;
    }

    private static bool HasSameOwner(CanonicalTagDefinition source, CanonicalTagDefinition target)
        => source.TenantId == target.TenantId && source.OwnerUserId == target.OwnerUserId;

    private IQueryable<CanonicalTagBinding> MergeBindings(
        string projectId, CanonicalTagDefinition definition, ContextHubRequestActor actor, bool sameOwner)
    {
        var bindings = Scope(dbContext.CanonicalTagBindings, actor).Where(binding =>
            ProjectContext.Matches(binding.ProjectId, projectId) && binding.DefinitionId == definition.Id);
        return sameOwner
            ? bindings.Where(binding => binding.TenantId == definition.TenantId && binding.OwnerUserId == definition.OwnerUserId)
            : bindings;
    }

    private async Task<(HashSet<(string Type, string Id)> Active, HashSet<(string Type, string Id)> Historical)> ReadMergeTargetKeysAsync(
        string projectId, CanonicalTagDefinition target, ContextHubRequestActor actor, bool sameOwner, CancellationToken cancellationToken)
    {
        var tenantId = sameOwner ? target.TenantId : actor.TenantId;
        var ownerUserId = sameOwner ? target.OwnerUserId : actor.UserId;
        var rows = await MergeBindings(projectId, target, actor, sameOwner).AsNoTracking()
            .Where(binding => binding.Status == "Active" || (binding.TenantId == tenantId && binding.OwnerUserId == ownerUserId))
            .Select(binding => new { binding.ResourceType, binding.ResourceId, binding.Status }).ToArrayAsync(cancellationToken);
        var active = rows.Where(row => row.Status == "Active").Select(row => (row.ResourceType, row.ResourceId)).ToHashSet();
        var historical = rows.Where(row => row.Status != "Active").Select(row => (row.ResourceType, row.ResourceId)).ToHashSet();
        historical.ExceptWith(active);
        return (active, historical);
    }

    private async Task<(CanonicalTagDefinition Source, CanonicalTagDefinition Target)> LoadDefinitionsAsync(string projectId, Guid sourceId, Guid targetId, ContextHubRequestActor actor, CancellationToken cancellationToken)
    {
        ActorAuthorization.EnsureProjectAllowed(actor, projectId, write: actor.HasScope(SecurityScopes.MemoryWrite));
        if (sourceId == targetId) throw new InvalidOperationException("A tag cannot merge into itself.");
        var definitions = await Scope(dbContext.CanonicalTagDefinitions, actor).Where(x => Memory.Application.ProjectContext.Matches(x.ProjectId, projectId) && (x.Id == sourceId || x.Id == targetId)).ToArrayAsync(cancellationToken);
        return (definitions.SingleOrDefault(x => x.Id == sourceId) ?? throw new UnauthorizedAccessException("Source tag is not available."), definitions.SingleOrDefault(x => x.Id == targetId) ?? throw new UnauthorizedAccessException("Target tag is not available."));
    }

    private ContextHubRequestActor RequireActor(string scope)
    {
        var actor = actorAccessor.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, scope);
        return actor;
    }

    private static IQueryable<T> Scope<T>(IQueryable<T> query, ContextHubRequestActor actor) where T : class
        => !actor.HasUser ? query : actor.IsServiceActor || actor.IsAdmin
            ? query.Where(x => EF.Property<Guid?>(x, "TenantId") == actor.TenantId)
            : query.Where(x => EF.Property<Guid?>(x, "TenantId") == actor.TenantId && EF.Property<Guid?>(x, "OwnerUserId") == actor.UserId);

    private static string HashQuery(string query) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(query.Trim().Normalize(NormalizationForm.FormKC)))).ToLowerInvariant();
    private static decimal Rate(long numerator, long denominator) => denominator <= 0 ? 0m : decimal.Divide(numerator, denominator);
    private static string RequireText(string? value, string name, int maxLength)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length == 0 || normalized.Length > maxLength) throw new InvalidOperationException($"{name} is required and must not exceed {maxLength} characters.");
        return normalized;
    }
}

public interface ICanonicalTagBackgroundReconciler
{
    Task<int> RunAsync(CancellationToken cancellationToken);
}

public sealed class CanonicalTagBackgroundReconciler(IApplicationDbContext dbContext, IClock clock) : ICanonicalTagBackgroundReconciler
{
    public Task<int> RunAsync(CancellationToken cancellationToken)
        => dbContext.ExecuteInTransactionAsync(async ct =>
        {
            await dbContext.AcquireTransactionLockAsync(CanonicalTagDailyReconciliation.LockKey, ct);
            var now = clock.UtcNow;
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var count = await CanonicalTagDailyReconciliation.RebuildAsync(dbContext, dbContext.CanonicalTagTelemetryEvents,
                today.AddDays(-89), today.AddDays(1), now, ct);
            var staleCutoff = now.AddDays(-90);
            var staleSuggestions = await dbContext.CanonicalTagSuggestions.Where(x => x.Status == "Pending" && x.UpdatedAt < staleCutoff)
                .ToArrayAsync(ct);
            foreach (var suggestion in staleSuggestions) suggestion.Status = "Rejected";
            await dbContext.SaveChangesAsync(ct);
            return count + staleSuggestions.Length;
        }, cancellationToken);
}

internal static class CanonicalTagDailyReconciliation
{
    // The same derived bucket may be rebuilt by either the scheduled or manual service.
    internal const string LockKey = "canonical-tag-daily-reconciliation";

    internal static async Task<int> RebuildAsync(IApplicationDbContext dbContext, IQueryable<CanonicalTagTelemetryEvent> events,
        DateOnly firstDay, DateOnly untilDay, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var start = new DateTimeOffset(firstDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = new DateTimeOffset(untilDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var groups = await events.Where(x => x.CreatedAt >= start && x.CreatedAt < end)
            .GroupBy(x => new
            {
                x.TenantId,
                x.OwnerUserId,
                ProjectKey = ProjectContext.IdentityKey(x.ProjectId),
                x.DefinitionId,
                Day = DateOnly.FromDateTime(x.CreatedAt.UtcDateTime)
            })
            .Select(group => new
            {
                group.Key,
                ProjectId = group.Min(x => x.ProjectId)!,
                SearchImpressions = group.LongCount(x => x.Kind == CanonicalTagTelemetryKind.SearchImpression),
                FilterUses = group.LongCount(x => x.Kind == CanonicalTagTelemetryKind.FilterUse),
                Selections = group.LongCount(x => x.Kind == CanonicalTagTelemetryKind.Selection),
                Rejections = group.LongCount(x => x.Kind == CanonicalTagTelemetryKind.Rejection),
                Mismatches = group.LongCount(x => x.Kind == CanonicalTagTelemetryKind.Mismatch)
            }).ToArrayAsync(cancellationToken);
        foreach (var group in groups)
        {
            var key = group.Key;
            var rows = await dbContext.CanonicalTagDailyAggregates
                .Where(x => x.TenantId == key.TenantId && x.OwnerUserId == key.OwnerUserId &&
                    ProjectContext.IdentityKey(x.ProjectId) == key.ProjectKey && x.DefinitionId == key.DefinitionId && x.Day == key.Day)
                .OrderBy(x => x.Id).ToArrayAsync(cancellationToken);
            var aggregate = rows.FirstOrDefault();
            if (aggregate is null)
            {
                aggregate = new CanonicalTagDailyAggregate
                {
                    TenantId = key.TenantId,
                    OwnerUserId = key.OwnerUserId,
                    ProjectId = group.ProjectId,
                    DefinitionId = key.DefinitionId,
                    Day = key.Day
                };
                await dbContext.CanonicalTagDailyAggregates.AddAsync(aggregate, cancellationToken);
            }
            aggregate.SearchImpressions = group.SearchImpressions;
            aggregate.FilterUses = group.FilterUses;
            aggregate.Selections = group.Selections;
            aggregate.Rejections = group.Rejections;
            aggregate.Mismatches = group.Mismatches;
            aggregate.UpdatedAt = now;

            // Historical spellings could have created multiple rows for one logical bucket.
            // Keep those rows and place the rebuilt counts on the same primary row on every run.
            foreach (var duplicate in rows.Skip(1))
            {
                duplicate.SearchImpressions = 0;
                duplicate.FilterUses = 0;
                duplicate.Selections = 0;
                duplicate.Rejections = 0;
                duplicate.Mismatches = 0;
                duplicate.UpdatedAt = now;
            }
        }
        return groups.Length;
    }
}
