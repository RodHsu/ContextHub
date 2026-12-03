using System.Data;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class CanonicalTagSplitAuthorityTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Split_preview_waits_for_the_project_lock_and_rejects_a_recently_removed_candidate()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var cancellationToken = deadline.Token;
        var factory = environment.GetFactory();
        using var requester = factory.Services.CreateScope();
        var actor = UseBootstrapActor(requester.ServiceProvider);
        var requesterDb = requester.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var source = await CreateSourceAsync(requesterDb, actor, cancellationToken);
        var candidate = await AddBindingAsync(requesterDb, source, "file-1", cancellationToken);
        var untouched = await AddBindingAsync(requesterDb, source, "file-2", cancellationToken);

        using var holder = factory.Services.CreateScope();
        var holderDb = holder.ServiceProvider.GetRequiredService<MemoryDbContext>();
        await requesterDb.Database.OpenConnectionAsync(cancellationToken);
        await holderDb.Database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await holderDb.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await CanonicalTagMutationAuthority.LockAsync(holderDb, actor.TenantId!.Value, source.ProjectId, cancellationToken);
        await using var barrier = await PostgresAdvisoryLockBarrier.CreateAsync(transaction, holderDb.Database.GetDbConnection(),
            requesterDb.Database.GetDbConnection(), environment.PostgresConnectionString!, cancellationToken);

        var service = requester.ServiceProvider.GetRequiredService<ICanonicalTagGovernanceService>();
        var preview = service.PreviewSplitAsync(source.ProjectId.ToUpperInvariant(), source.Id, [candidate.ResourceId], cancellationToken);
        try
        {
            await barrier.WaitForWriterBlockedAsync(cancellationToken);
            var changed = await holderDb.CanonicalTagBindings.SingleAsync(binding => binding.Id == candidate.Id, cancellationToken);
            changed.Status = "Removed";
            await holderDb.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await barrier.ReleaseHolderAsync(cancellationToken);

            var rejection = await Record.ExceptionAsync(async () => await preview);
            rejection.Should().BeAssignableTo<InvalidOperationException>();
            rejection!.GetType().Name.Should().Be("CanonicalTagSplitPreviewConflictException");

            using var verification = factory.Services.CreateScope();
            var db = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
            (await db.CanonicalTagGovernanceProposals.AnyAsync(proposal => proposal.SourceDefinitionId == source.Id, cancellationToken))
                .Should().BeFalse();
            var states = await db.CanonicalTagBindings.AsNoTracking().Where(binding => binding.DefinitionId == source.Id)
                .ToDictionaryAsync(binding => binding.Id, binding => binding.Status, cancellationToken);
            states.Should().BeEquivalentTo(new Dictionary<Guid, string> { [candidate.Id] = "Removed", [untouched.Id] = "Active" });
            var original = await db.CanonicalTagDefinitions.AsNoTracking().SingleAsync(definition => definition.Id == source.Id, cancellationToken);
            original.Revision.Should().Be(source.Revision);
            original.Status.Should().Be(CanonicalTagStatus.Active);
        }
        finally
        {
            await barrier.ReleaseHolderAsync();
            await deadline.CancelAsync();
            await Record.ExceptionAsync(async () => await preview.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [DockerRequiredFact]
    public async Task Split_preview_replays_even_after_reordering_candidates_but_preserves_an_unverified_legacy_proposal()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var cancellationToken = deadline.Token;
        var factory = environment.GetFactory();
        using var initialScope = factory.Services.CreateScope();
        var actor = UseBootstrapActor(initialScope.ServiceProvider);
        var db = initialScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var source = await CreateSourceAsync(db, actor, cancellationToken);
        var first = await AddBindingAsync(db, source, "file-1", cancellationToken);
        var second = await AddBindingAsync(db, source, "file-2", cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var legacy = new CanonicalTagGovernanceProposal
        {
            TenantId = source.TenantId,
            OwnerUserId = source.OwnerUserId,
            ProjectId = source.ProjectId,
            Kind = CanonicalTagGovernanceProposalKind.Split,
            Status = CanonicalTagGovernanceProposalStatus.Pending,
            SourceDefinitionId = source.Id,
            ReasonCode = CanonicalTagReasonCodes.TooSpecific,
            CandidateResourceIdsJson = JsonSerializer.Serialize(new[] { first.ResourceId, second.ResourceId }),
            AffectedBindingCount = 2,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.CanonicalTagGovernanceProposals.Add(legacy);
        await db.SaveChangesAsync(cancellationToken);

        var verified = await initialScope.ServiceProvider.GetRequiredService<ICanonicalTagGovernanceService>()
            .PreviewSplitAsync(source.ProjectId, source.Id, [first.ResourceId, second.ResourceId], cancellationToken);
        var created = await db.CanonicalTagGovernanceProposals.AsNoTracking()
            .SingleAsync(proposal => proposal.SourceDefinitionId == source.Id && proposal.Id != legacy.Id, cancellationToken);
        created.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Pending);
        created.AffectedBindingCount.Should().Be(2);

        using var replayScope = factory.Services.CreateScope();
        replayScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = actor;
        var replay = await replayScope.ServiceProvider.GetRequiredService<ICanonicalTagGovernanceService>()
            .PreviewSplitAsync(source.ProjectId.ToUpperInvariant(), source.Id,
                [second.ResourceId, $" {first.ResourceId} ", first.ResourceId], cancellationToken);
        replay.SourceId.Should().Be(verified.SourceId);
        replay.TotalBindings.Should().Be(2);
        replay.CandidateResourceIds.Should().Equal(verified.CandidateResourceIds);

        var readback = replayScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var proposals = await readback.CanonicalTagGovernanceProposals.AsNoTracking()
            .Where(proposal => proposal.SourceDefinitionId == source.Id).ToArrayAsync(cancellationToken);
        proposals.Select(proposal => proposal.Id).Should().BeEquivalentTo(new[] { legacy.Id, created.Id });
        var retained = proposals.Single(proposal => proposal.Id == legacy.Id);
        retained.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Pending);
        retained.ProposedValue.Should().BeEmpty();
        JsonSerializer.Deserialize<string[]>(retained.CandidateResourceIdsJson).Should().Equal(first.ResourceId, second.ResourceId);
        var states = await readback.CanonicalTagBindings.AsNoTracking().Where(binding => binding.DefinitionId == source.Id)
            .ToDictionaryAsync(binding => binding.Id, binding => binding.Status, cancellationToken);
        states.Should().BeEquivalentTo(new Dictionary<Guid, string> { [first.Id] = "Active", [second.Id] = "Active" });
    }

    private static ContextHubRequestActor UseBootstrapActor(IServiceProvider services)
    {
        var db = services.GetRequiredService<MemoryDbContext>();
        var user = db.TenantUsers.AsNoTracking().Single(row => row.Username == "contract-test-admin");
        var actor = new ContextHubRequestActor(user.TenantId, user.Id, user.Username, user.Role, [SecurityScopes.SecurityManage], [],
            IsAuthenticated: true);
        services.GetRequiredService<IRequestActorAccessor>().Current = actor;
        return actor;
    }

    private static async Task<CanonicalTagDefinition> CreateSourceAsync(MemoryDbContext db, ContextHubRequestActor actor,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var source = new CanonicalTagDefinition
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            ProjectId = $"Tag-Split/{Guid.NewGuid():N}",
            CanonicalName = "Database",
            NormalizedName = "database",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.CanonicalTagDefinitions.Add(source);
        await db.SaveChangesAsync(cancellationToken);
        return source;
    }

    private static async Task<CanonicalTagBinding> AddBindingAsync(MemoryDbContext db, CanonicalTagDefinition source, string resourceId,
        CancellationToken cancellationToken)
    {
        var binding = new CanonicalTagBinding
        {
            TenantId = source.TenantId,
            OwnerUserId = source.OwnerUserId,
            DefinitionId = source.Id,
            ProjectId = source.ProjectId,
            ResourceType = "File",
            ResourceId = resourceId,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.CanonicalTagBindings.Add(binding);
        await db.SaveChangesAsync(cancellationToken);
        return binding;
    }
}
