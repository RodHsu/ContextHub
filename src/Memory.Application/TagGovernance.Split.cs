using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed partial class CanonicalTagGovernanceService
{
    private const int MaxSplitCandidates = 5000;
    private const string SplitPreviewPrefix = "split-preview-v1:";

    public async Task<CanonicalTagSplitPreview> PreviewSplitAsync(string projectId, Guid sourceId,
        IReadOnlyList<string> candidateResourceIds, CancellationToken cancellationToken)
    {
        var (actor, project) = RequireSplitProject(projectId, sourceId);
        if (candidateResourceIds is not { Count: > 0 and <= MaxSplitCandidates } ||
            candidateResourceIds.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl)))
            throw new ArgumentException("An explicit and bounded candidate list is required.");

        var candidates = candidateResourceIds.Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockSplitAsync(transaction, actor, project, cancellationToken);
        var definition = await ReadSplitDefinitionAsync(project, sourceId, actor, trackChanges: false, cancellationToken);
        var snapshot = await ReadSplitSnapshotAsync(project, definition, candidates, trackChanges: false, cancellationToken);
        var existing = await dbContext.CanonicalTagGovernanceProposals.AsNoTracking().Where(proposal =>
            proposal.TenantId == actor.TenantId && proposal.OwnerUserId == actor.UserId && ProjectContext.Matches(proposal.ProjectId, project) &&
            proposal.SourceDefinitionId == definition.Id && proposal.Kind == CanonicalTagGovernanceProposalKind.Split &&
            proposal.Status == CanonicalTagGovernanceProposalStatus.Pending && proposal.ProposedValue == snapshot.Fingerprint)
            .OrderBy(proposal => proposal.CreatedAt).ThenBy(proposal => proposal.Id).FirstOrDefaultAsync(cancellationToken);

        if (existing is not null)
        {
            var storedCandidates = ReadSplitCandidates(existing);
            if (!storedCandidates.ToHashSet(StringComparer.Ordinal).SetEquals(candidates))
                throw SplitConflict(CanonicalTagSplitPreviewConflictException.CandidatesChanged);
            await transaction.CommitAsync(cancellationToken);
            return new(sourceId, storedCandidates, snapshot.TotalBindings)
            {
                ProposalId = existing.Id,
                SourceRevision = definition.Revision,
                Replayed = true
            };
        }

        var now = clock.UtcNow;
        var pending = new CanonicalTagGovernanceProposal
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = definition.ProjectId,
            Kind = CanonicalTagGovernanceProposalKind.Split,
            Status = CanonicalTagGovernanceProposalStatus.Pending,
            SourceDefinitionId = sourceId,
            ProposedValue = snapshot.Fingerprint,
            ReasonCode = CanonicalTagReasonCodes.TooSpecific,
            CandidateResourceIdsJson = JsonSerializer.Serialize(candidates),
            AffectedBindingCount = candidates.Length,
            CreatedAt = now,
            UpdatedAt = now
        };
        await dbContext.CanonicalTagGovernanceProposals.AddAsync(pending, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(sourceId, candidates, snapshot.TotalBindings) { ProposalId = pending.Id, SourceRevision = definition.Revision };
    }

    public async Task<CanonicalTagSplitReview> ReviewSplitAsync(string projectId, Guid proposalId, Guid targetId, CancellationToken cancellationToken)
    {
        var (actor, project) = RequireSplitProject(projectId, proposalId);
        if (targetId == Guid.Empty) throw new ArgumentException("An existing target tag is required.");

        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockSplitAsync(transaction, actor, project, cancellationToken);
        var proposal = await ReadSplitProposalAsync(project, proposalId, actor, trackChanges: false, cancellationToken);
        var observation = await ReadSplitObservationAsync(project, proposal, targetId, actor, trackChanges: false, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return observation.Review;
    }

    public async Task<CanonicalTagSplitConfirmationResult> ConfirmSplitAsync(string projectId, ConfirmCanonicalTagSplitRequest request,
        CancellationToken cancellationToken)
    {
        var (actor, project) = RequireSplitProject(projectId, request.ProposalId);
        if (request.TargetId == Guid.Empty || request.SourceRevision is <= 0 or long.MaxValue || request.TargetRevision is <= 0 or long.MaxValue ||
            request.ImpactSha256 is not { Length: 64 } ||
            !request.ImpactSha256.All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f'))
        {
            throw new ArgumentException("The reviewed target, revisions and impact are required.");
        }

        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockSplitAsync(transaction, actor, project, cancellationToken);
        var proposal = await ReadSplitProposalAsync(project, request.ProposalId, actor, trackChanges: true, cancellationToken);
        var confirmationFingerprint = "split-applied-v1:" + HashSplit(request);
        if (proposal.Status == CanonicalTagGovernanceProposalStatus.Applied)
        {
            if (proposal.TargetDefinitionId != request.TargetId || proposal.ProposedValue != confirmationFingerprint ||
                proposal.AppliedAt is null || proposal.AffectedBindingCount is <= 0 or > MaxSplitCandidates)
                throw SplitConflict(CanonicalTagSplitPreviewConflictException.ConfirmationMismatch);

            await transaction.CommitAsync(cancellationToken);
            return SplitReceipt(proposal, request, replayed: true);
        }

        var observation = await ReadSplitObservationAsync(project, proposal, request.TargetId, actor, trackChanges: true, cancellationToken);
        var review = observation.Review;
        if (review.SourceRevision != request.SourceRevision || review.TargetRevision != request.TargetRevision || review.ImpactSha256 != request.ImpactSha256)
            throw SplitConflict(CanonicalTagSplitPreviewConflictException.ObservationChanged);
        if (review.BlockingHistoricalBindings > 0)
            throw SplitConflict(CanonicalTagSplitPreviewConflictException.TargetHistorical);

        var now = clock.UtcNow;
        // PostgreSQL stores microseconds. Return the same timestamp now and on replay.
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        foreach (var binding in observation.SourceBindings)
        {
            if (!observation.ExistingTargetKeys.Contains((binding.ResourceType, binding.ResourceId)))
            {
                await dbContext.CanonicalTagBindings.AddAsync(new CanonicalTagBinding
                {
                    TenantId = observation.Target.TenantId,
                    OwnerUserId = observation.Target.OwnerUserId,
                    DefinitionId = observation.Target.Id,
                    ProjectId = observation.Target.ProjectId,
                    ResourceType = binding.ResourceType,
                    ResourceId = binding.ResourceId,
                    Source = "GovernanceSplit",
                    Confidence = binding.Confidence,
                    EvidenceRef = $"split:{proposal.Id:D}",
                    Status = "Active",
                    CreatedAt = now,
                    LastValidatedAt = now
                }, cancellationToken);
            }

            binding.Status = "Superseded";
            binding.LastValidatedAt = now;
        }

        observation.Source.Revision++;
        observation.Target.Revision++;
        observation.Source.UpdatedAt = now;
        observation.Target.UpdatedAt = now;
        proposal.TargetDefinitionId = request.TargetId;
        proposal.Status = CanonicalTagGovernanceProposalStatus.Applied;
        proposal.ProposedValue = confirmationFingerprint;
        proposal.AppliedAt = now;
        proposal.UpdatedAt = now;
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SplitReceipt(proposal, request, replayed: false);
    }

    private (ContextHubRequestActor Actor, string Project) RequireSplitProject(string projectId, Guid id)
    {
        var actor = RequireActor(SecurityScopes.SecurityManage);
        ActorAuthorization.EnsureAuthenticatedUser(actor);
        if (!IsExplicitTagProject(projectId) || id == Guid.Empty)
            throw new ArgumentException("An explicit project and identifier are required.");

        var project = ProjectContext.Normalize(projectId);
        ActorAuthorization.EnsureProjectAllowed(actor, project, write: true);
        return (actor, project);
    }

    private Task LockSplitAsync(IApplicationTransaction transaction, ContextHubRequestActor actor, string project, CancellationToken cancellationToken)
    {
        if (!transaction.OwnsTransaction) throw new InvalidOperationException("A tag split requires its own transaction.");
        return CanonicalTagMutationAuthority.LockAsync(dbContext, actor.TenantId!.Value, project, cancellationToken);
    }

    private async Task<CanonicalTagDefinition> ReadSplitDefinitionAsync(string project, Guid id, ContextHubRequestActor actor,
        bool trackChanges, CancellationToken cancellationToken)
    {
        var definitions = dbContext.CanonicalTagDefinitions.Where(tag => tag.Id == id && tag.TenantId == actor.TenantId &&
            tag.OwnerUserId == actor.UserId && ProjectContext.Matches(tag.ProjectId, project));
        var definition = await (trackChanges ? definitions : definitions.AsNoTracking()).SingleOrDefaultAsync(cancellationToken)
            ?? throw new UnauthorizedAccessException("Canonical tag is not available.");
        if (definition.Status != CanonicalTagStatus.Active || definition.Revision is <= 0 or long.MaxValue)
            throw SplitConflict(CanonicalTagSplitPreviewConflictException.InactiveDefinition);
        return definition;
    }

    private async Task<CanonicalTagGovernanceProposal> ReadSplitProposalAsync(string project, Guid id, ContextHubRequestActor actor,
        bool trackChanges, CancellationToken cancellationToken)
    {
        var proposals = dbContext.CanonicalTagGovernanceProposals.Where(proposal => proposal.Id == id &&
            proposal.Kind == CanonicalTagGovernanceProposalKind.Split && proposal.TenantId == actor.TenantId &&
            proposal.OwnerUserId == actor.UserId && ProjectContext.Matches(proposal.ProjectId, project));
        return await (trackChanges ? proposals : proposals.AsNoTracking()).SingleOrDefaultAsync(cancellationToken)
            ?? throw new UnauthorizedAccessException("Canonical tag split proposal is not available.");
    }

    private IQueryable<CanonicalTagBinding> SplitBindings(string project, CanonicalTagDefinition definition)
        => dbContext.CanonicalTagBindings.Where(binding => binding.DefinitionId == definition.Id && binding.TenantId == definition.TenantId &&
            binding.OwnerUserId == definition.OwnerUserId && ProjectContext.Matches(binding.ProjectId, project));

    private async Task<SplitSnapshot> ReadSplitSnapshotAsync(string project, CanonicalTagDefinition definition, string[] candidates,
        bool trackChanges, CancellationToken cancellationToken)
    {
        var active = SplitBindings(project, definition).Where(binding => binding.Status == "Active");
        var matching = active.Where(binding => candidates.Contains(binding.ResourceId));
        var selected = await (trackChanges ? matching : matching.AsNoTracking()).Take(candidates.Length + 1).ToArrayAsync(cancellationToken);
        if (selected.Length != candidates.Length || !selected.Select(binding => binding.ResourceId).ToHashSet(StringComparer.Ordinal).SetEquals(candidates))
            throw SplitConflict(CanonicalTagSplitPreviewConflictException.CandidatesChanged);

        var total = await active.CountAsync(cancellationToken);
        // Retain the original fingerprint shape so previews made by earlier revisions remain usable.
        var fingerprint = SplitPreviewPrefix + HashSplit(new
        {
            definition.Id,
            definition.Revision,
            TotalBindings = total,
            Bindings = selected.OrderBy(binding => binding.Id).Select(binding => new { binding.Id, binding.ResourceType, binding.ResourceId })
        });
        return new(selected, total, fingerprint);
    }

    private async Task<SplitObservation> ReadSplitObservationAsync(string project, CanonicalTagGovernanceProposal proposal, Guid targetId,
        ContextHubRequestActor actor, bool trackChanges, CancellationToken cancellationToken)
    {
        if (proposal.SourceDefinitionId == targetId) throw new ArgumentException("The split target must differ from its source.");
        if (proposal.Status != CanonicalTagGovernanceProposalStatus.Pending || proposal.TargetDefinitionId is not null ||
            !proposal.ProposedValue.StartsWith(SplitPreviewPrefix, StringComparison.Ordinal))
            throw SplitConflict(CanonicalTagSplitPreviewConflictException.ProposalChanged);

        var candidates = ReadSplitCandidates(proposal);
        var source = await ReadSplitDefinitionAsync(project, proposal.SourceDefinitionId, actor, trackChanges, cancellationToken);
        var target = await ReadSplitDefinitionAsync(project, targetId, actor, trackChanges, cancellationToken);
        var snapshot = await ReadSplitSnapshotAsync(project, source, candidates, trackChanges, cancellationToken);
        if (snapshot.Fingerprint != proposal.ProposedValue)
            throw SplitConflict(CanonicalTagSplitPreviewConflictException.CandidatesChanged);

        // Candidate IDs cannot contain control characters, so the last separator unambiguously divides type and ID.
        const string resourceKeySeparator = "\u001f";
        var sourceKeys = snapshot.Bindings.Select(binding => binding.ResourceType + resourceKeySeparator + binding.ResourceId).ToArray();
        var relevantTargets = await SplitBindings(project, target).AsNoTracking()
            .Where(binding => candidates.Contains(binding.ResourceId) &&
                sourceKeys.Contains(binding.ResourceType + resourceKeySeparator + binding.ResourceId))
            .Select(binding => new { binding.Id, binding.ResourceType, binding.ResourceId, binding.Status })
            .Take(MaxSplitCandidates + 1).ToArrayAsync(cancellationToken);
        if (relevantTargets.Length > MaxSplitCandidates)
            throw SplitConflict(CanonicalTagSplitPreviewConflictException.TargetHistorical);

        var relevantGroups = relevantTargets.GroupBy(binding => (binding.ResourceType, binding.ResourceId)).ToArray();
        var existing = relevantGroups.Where(group => group.Count() == 1 && group.First().Status == "Active").Select(group => group.Key).ToHashSet();
        var impact = HashSplit(new
        {
            ProposalId = proposal.Id,
            SourceFingerprint = snapshot.Fingerprint,
            TargetId = target.Id,
            TargetRevision = target.Revision,
            Bindings = relevantTargets.OrderBy(binding => binding.Id)
        });
        var review = new CanonicalTagSplitReview(proposal.Id, source.Id, target.Id, source.Revision, target.Revision, snapshot.Bindings.Length,
            existing.Count, relevantGroups.Length - existing.Count, impact);
        return new(source, target, snapshot.Bindings, existing, review);
    }

    private static string[] ReadSplitCandidates(CanonicalTagGovernanceProposal proposal)
    {
        try
        {
            var candidates = JsonSerializer.Deserialize<string[]>(proposal.CandidateResourceIdsJson);
            if (candidates is { Length: > 0 and <= MaxSplitCandidates } && candidates.Length == proposal.AffectedBindingCount &&
                candidates.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 512 && !id.Any(char.IsControl)) &&
                candidates.Distinct(StringComparer.Ordinal).Count() == candidates.Length) return candidates;
        }
        catch (JsonException) { }

        throw SplitConflict(CanonicalTagSplitPreviewConflictException.ProposalChanged);
    }

    private static CanonicalTagSplitConfirmationResult SplitReceipt(CanonicalTagGovernanceProposal proposal,
        ConfirmCanonicalTagSplitRequest request, bool replayed)
        => new(proposal.Id, proposal.SourceDefinitionId, request.TargetId, request.SourceRevision + 1, request.TargetRevision + 1,
            proposal.AffectedBindingCount, proposal.AppliedAt!.Value, replayed);

    private static string HashSplit<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static CanonicalTagSplitPreviewConflictException SplitConflict(string code) => new(code);

    private sealed record SplitSnapshot(CanonicalTagBinding[] Bindings, int TotalBindings, string Fingerprint);

    private sealed record SplitObservation(CanonicalTagDefinition Source, CanonicalTagDefinition Target, CanonicalTagBinding[] SourceBindings,
        HashSet<(string ResourceType, string ResourceId)> ExistingTargetKeys, CanonicalTagSplitReview Review);
}
