using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class CanonicalTagSplitConfirmationAtomicityTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Commit_failure_leaves_the_split_pending_and_the_same_confirmation_can_be_retried()
    {
        const string failure = "SYNTHETIC_TAG_SPLIT_COMMIT_FAILURE";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var cancellationToken = deadline.Token;
        var services = environment.GetFactory().Services;
        using var fixture = services.CreateScope();
        var db = fixture.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking()
            .SingleAsync(user => user.Username == "contract-test-admin", cancellationToken);
        var project = $"Tag-Split-Atomic/{Guid.NewGuid():N}";
        var actor = new ContextHubRequestActor(owner.TenantId, owner.Id, owner.Username, owner.Role,
            [SecurityScopes.SecurityManage, SecurityScopes.MemoryRead], [project], IsAuthenticated: true);
        var service = SetActor(fixture.ServiceProvider, actor);

        var source = CreateDefinition(owner, project, "Database", 3);
        var target = CreateDefinition(owner, project, "PostgreSQL", 5);
        db.CanonicalTagDefinitions.AddRange(source, target);
        await db.SaveChangesAsync(cancellationToken);

        var selected = CreateBinding(source, "file-selected");
        var untouched = CreateBinding(source, "file-unselected");
        var existingTarget = CreateBinding(target, "file-existing");
        db.CanonicalTagBindings.AddRange(selected, untouched, existingTarget);
        await db.SaveChangesAsync(cancellationToken);

        var proposal = await service.PreviewSplitAsync(project, source.Id, [selected.ResourceId], cancellationToken);
        var review = await service.ReviewSplitAsync(project, proposal.ProposalId, target.Id, cancellationToken);
        var request = new ConfirmCanonicalTagSplitRequest(proposal.ProposalId, target.Id,
            review.SourceRevision, review.TargetRevision, review.ImpactSha256);
        var before = await ReadStateAsync(services, source.Id, target.Id, proposal.ProposalId, cancellationToken);

        // The isolated fixture fails this proposal at commit, after its writes have run.
        var trigger = $"tag_split_confirm_fail_{proposal.ProposalId:N}";
        var installFault = $$"""
            CREATE FUNCTION public.{{trigger}}() RETURNS trigger LANGUAGE plpgsql AS $fixture$
            BEGIN
                RAISE EXCEPTION '{{failure}}';
            END;
            $fixture$;
            CREATE CONSTRAINT TRIGGER {{trigger}} AFTER UPDATE ON public.canonical_tag_governance_proposals
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                WHEN (NEW.id = '{{proposal.ProposalId:D}}'::uuid)
                EXECUTE FUNCTION public.{{trigger}}();
            """;

        try
        {
            await db.Database.ExecuteSqlRawAsync(installFault, cancellationToken);

            using var rejected = services.CreateScope();
            var rejectedWriter = SetActor(rejected.ServiceProvider, actor);
            var error = await Record.ExceptionAsync(() => rejectedWriter.ConfirmSplitAsync(project, request, cancellationToken));
            var postgres = Assert.IsType<PostgresException>(error?.GetBaseException());
            postgres.MessageText.Should().Be(failure);

            var rolledBack = await ReadStateAsync(services, source.Id, target.Id, proposal.ProposalId, cancellationToken);
            rolledBack.Should().BeEquivalentTo(before);
            rolledBack.Proposal.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Pending);
        }
        finally
        {
            var removeFault = $"""
                DROP TRIGGER IF EXISTS {trigger} ON public.canonical_tag_governance_proposals;
                DROP FUNCTION IF EXISTS public.{trigger}();
                """;
            await db.Database.ExecuteSqlRawAsync(removeFault, CancellationToken.None);
        }

        using var retry = services.CreateScope();
        var retryWriter = SetActor(retry.ServiceProvider, actor);
        var reviewedAgain = await retryWriter.ReviewSplitAsync(project, proposal.ProposalId, target.Id, cancellationToken);
        reviewedAgain.Should().Be(review);

        var applied = await retryWriter.ConfirmSplitAsync(project, request, cancellationToken);
        applied.ProposalId.Should().Be(proposal.ProposalId);
        applied.SourceId.Should().Be(source.Id);
        applied.TargetId.Should().Be(target.Id);
        applied.SourceRevision.Should().Be(source.Revision + 1);
        applied.TargetRevision.Should().Be(target.Revision + 1);
        applied.MovedBindings.Should().Be(1);
        applied.Replayed.Should().BeFalse();

        var after = await ReadStateAsync(services, source.Id, target.Id, proposal.ProposalId, cancellationToken);
        after.Source.Revision.Should().Be(applied.SourceRevision);
        after.Source.Status.Should().Be(CanonicalTagStatus.Active);
        after.Source.RedirectToId.Should().BeNull();
        after.Target.Revision.Should().Be(applied.TargetRevision);
        after.Target.Status.Should().Be(CanonicalTagStatus.Active);
        after.Proposal.Status.Should().Be(CanonicalTagGovernanceProposalStatus.Applied);
        after.Proposal.TargetDefinitionId.Should().Be(target.Id);
        after.Proposal.AppliedAt.Should().Be(applied.AppliedAt);
        after.Bindings.Should().HaveCount(before.Bindings.Length + 1);
        after.Bindings.Single(binding => binding.Id == selected.Id).Status.Should().Be("Superseded");
        after.Bindings.Single(binding => binding.Id == untouched.Id).Should().BeEquivalentTo(
            before.Bindings.Single(binding => binding.Id == untouched.Id));
        after.Bindings.Single(binding => binding.Id == existingTarget.Id).Should().BeEquivalentTo(
            before.Bindings.Single(binding => binding.Id == existingTarget.Id));
        after.Bindings.Should().ContainSingle(binding =>
            binding.DefinitionId == target.Id && binding.ResourceId == selected.ResourceId && binding.Status == "Active");
    }

    private static ICanonicalTagGovernanceService SetActor(IServiceProvider services, ContextHubRequestActor actor)
    {
        services.GetRequiredService<IRequestActorAccessor>().Current = actor;
        return services.GetRequiredService<ICanonicalTagGovernanceService>();
    }

    private static CanonicalTagDefinition CreateDefinition(TenantUser owner, string project, string name, long revision)
    {
        var now = DateTimeOffset.UtcNow;
        return new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            CanonicalName = name,
            NormalizedName = name.ToLowerInvariant(),
            Revision = revision,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static CanonicalTagBinding CreateBinding(CanonicalTagDefinition definition, string resourceId)
        => new()
        {
            TenantId = definition.TenantId,
            OwnerUserId = definition.OwnerUserId,
            ProjectId = definition.ProjectId,
            DefinitionId = definition.Id,
            ResourceType = "File",
            ResourceId = resourceId,
            CreatedAt = DateTimeOffset.UtcNow
        };

    private static async Task<SplitState> ReadStateAsync(IServiceProvider services, Guid sourceId, Guid targetId,
        Guid proposalId, CancellationToken cancellationToken)
    {
        using var read = services.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var source = await db.CanonicalTagDefinitions.AsNoTracking()
            .SingleAsync(row => row.Id == sourceId, cancellationToken);
        var target = await db.CanonicalTagDefinitions.AsNoTracking()
            .SingleAsync(row => row.Id == targetId, cancellationToken);
        var proposal = await db.CanonicalTagGovernanceProposals.AsNoTracking()
            .SingleAsync(row => row.SourceDefinitionId == sourceId && row.Kind == CanonicalTagGovernanceProposalKind.Split, cancellationToken);
        proposal.Id.Should().Be(proposalId);
        var bindings = await db.CanonicalTagBindings.AsNoTracking()
            .Where(row => row.DefinitionId == sourceId || row.DefinitionId == targetId)
            .ToArrayAsync(cancellationToken);
        return new(source, target, proposal, bindings);
    }

    private sealed record SplitState(CanonicalTagDefinition Source, CanonicalTagDefinition Target,
        CanonicalTagGovernanceProposal Proposal, CanonicalTagBinding[] Bindings);
}
