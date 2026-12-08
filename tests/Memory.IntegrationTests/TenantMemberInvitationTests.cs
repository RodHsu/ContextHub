using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class TenantMemberInvitationTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Manager_can_issue_and_revoke_only_member_invitations_for_their_tenant()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var (manager, other, member) = await SeedAsync(db);
        var clock = new FixtureClock();
        var service = new TenantMemberInvitationService(db, clock);
        var issued = Assert.IsType<IssuedTenantMemberInvitation>(await service.IssueAsync(
            manager.TenantId, manager.Id, "NewMember", "New member", default));

        issued.Invitation.Username.Should().Be("newmember");
        issued.Invitation.ExpiresAt.Should().Be(clock.UtcNow.AddHours(24));
        issued.TenantSlug.Should().Be(manager.Tenant!.Slug);
        var row = await db.TenantMemberInvitations.SingleAsync(item => item.Id == issued.Invitation.Id);
        row.Role.Should().Be(TenantUserRole.Member);
        row.CodeDigest.Should().Be(TenantSecurityService.HashToken(issued.Code));
        row.CodeDigest.Should().NotBe(issued.Code);
        (await service.ListAsync(manager.TenantId, manager.Id, 0, default)).Should().ContainSingle();
        (await service.ListAsync(other.TenantId, other.Id, 0, default)).Should().BeEmpty();
        (await service.RevokeAsync(other.TenantId, other.Id, row.Id, default)).Should().BeFalse();

        var foreignIssue = () => service.IssueAsync(other.TenantId, manager.Id, "foreign", "Foreign member", default);
        await foreignIssue.Should().ThrowAsync<UnauthorizedAccessException>();
        var memberIssue = () => service.IssueAsync(manager.TenantId, member.Id, "extra", "Extra member", default);
        await memberIssue.Should().ThrowAsync<UnauthorizedAccessException>();
        (await service.IssueAsync(manager.TenantId, manager.Id, "newmember", "Duplicate", default)).Should().BeNull();
        (await service.RevokeAsync(manager.TenantId, manager.Id, row.Id, default)).Should().BeTrue();
        (await service.RedeemAsync(issued.Code, () => "fixture-password-hash", default)).Should().BeFalse();

        var audit = await db.SecurityAuditEvents.AsNoTracking()
            .Where(item => item.TenantId == manager.TenantId)
            .ToListAsync();
        audit.Select(item => item.EventType).Should().BeEquivalentTo(new[]
        {
            SecurityAuditEventType.TenantMemberInvitationIssued,
            SecurityAuditEventType.TenantMemberInvitationRevoked
        });
        audit.Should().OnlyContain(item => !item.DetailsJson.Contains(issued.Code) && !item.DetailsJson.Contains(row.CodeDigest));
    }

    [DockerRequiredFact]
    public async Task Concurrent_redemption_creates_one_bound_account_and_one_audit()
    {
        var services = environment.GetFactory().Services;
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var (manager, other, _) = await SeedAsync(db);
        var clock = new FixtureClock();
        var service = new TenantMemberInvitationService(db, clock);
        var issued = Assert.IsType<IssuedTenantMemberInvitation>(await service.IssueAsync(
            manager.TenantId, manager.Id, "newmember", "New member", default));

        async Task<bool> RedeemAsync()
        {
            await using var redeemScope = services.CreateAsyncScope();
            var redeemDb = redeemScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            return await new TenantMemberInvitationService(redeemDb, clock)
                .RedeemAsync(issued.Code, () => "fixture-password-hash", default);
        }

        (await Task.WhenAll(RedeemAsync(), RedeemAsync())).Should().BeEquivalentTo(new[] { true, false });
        (await RedeemAsync()).Should().BeFalse();
        var created = await db.TenantUsers.AsNoTracking()
            .Where(item => (item.TenantId == manager.TenantId || item.TenantId == other.TenantId) && item.Username == "newmember")
            .ToListAsync();
        var member = created.Should().ContainSingle().Which;
        member.TenantId.Should().Be(manager.TenantId);
        member.Status.Should().Be(TenantUserStatus.Active);
        member.Role.Should().Be(TenantUserRole.Member);
        var redeemed = await db.TenantMemberInvitations.AsNoTracking().SingleAsync(item => item.Id == issued.Invitation.Id);
        redeemed.RedeemedAt.Should().Be(clock.UtcNow);
        var audits = await db.SecurityAuditEvents.AsNoTracking()
            .Where(item => item.TenantId == manager.TenantId && item.EventType == SecurityAuditEventType.TenantMemberInvitationRedeemed)
            .ToListAsync();
        audits.Should().ContainSingle().Which.ActorUserId.Should().Be(member.Id);
    }

    [DockerRequiredFact]
    public async Task Expired_invitation_cannot_be_consumed_or_block_explicit_reissue()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var (manager, _, _) = await SeedAsync(db);
        var clock = new FixtureClock();
        var service = new TenantMemberInvitationService(db, clock);
        var original = Assert.IsType<IssuedTenantMemberInvitation>(await service.IssueAsync(
            manager.TenantId, manager.Id, "expiredmember", "Expired member", default));
        clock.UtcNow = original.Invitation.ExpiresAt;

        (await service.RedeemAsync(original.Code, () => "fixture-password-hash", default)).Should().BeFalse();
        var issued = Assert.IsType<IssuedTenantMemberInvitation>(await service.IssueAsync(
            manager.TenantId, manager.Id, "expiredmember", "Expired member", default));
        issued.Code.Should().NotBe(original.Code);
        (await service.RedeemAsync(original.Code, () => "fixture-password-hash", default)).Should().BeFalse();
        (await service.RedeemAsync(issued.Code, () => "fixture-password-hash", default)).Should().BeTrue();
    }

    [DockerRequiredFact]
    public async Task Interrupted_redemption_rolls_back_the_member_consumption_and_audit()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var (manager, _, _) = await SeedAsync(db);
        var clock = new FixtureClock();
        var service = new TenantMemberInvitationService(db, clock);
        var issued = Assert.IsType<IssuedTenantMemberInvitation>(await service.IssueAsync(
            manager.TenantId, manager.Id, "interrupted", "Interrupted member", default));
        var dbOptions = scope.ServiceProvider.GetRequiredService<DbContextOptions<MemoryDbContext>>();
        var interruptedOptions = new DbContextOptionsBuilder<MemoryDbContext>(dbOptions)
            .AddInterceptors(new InterruptBeforeCommit()).Options;
        await using (var interrupted = new MemoryDbContext(interruptedOptions))
        {
            var redemption = () => new TenantMemberInvitationService(interrupted, clock)
                .RedeemAsync(issued.Code, () => "fixture-password-hash", default);
            await redemption.Should().ThrowAsync<InvalidOperationException>().WithMessage("Fixture interrupted before commit.");
        }

        (await db.TenantUsers.AnyAsync(item => item.TenantId == manager.TenantId && item.Username == "interrupted"))
            .Should().BeFalse();
        var invitation = await db.TenantMemberInvitations.AsNoTracking().SingleAsync(item => item.Id == issued.Invitation.Id);
        invitation.RedeemedAt.Should().BeNull();
        (await db.SecurityAuditEvents.AnyAsync(item => item.TenantId == manager.TenantId &&
            item.EventType == SecurityAuditEventType.TenantMemberInvitationRedeemed)).Should().BeFalse();
        (await service.RedeemAsync(issued.Code, () => "fixture-password-hash", default)).Should().BeTrue();
    }

    private static async Task<(TenantUser Manager, TenantUser Other, TenantUser Member)> SeedAsync(MemoryDbContext db)
    {
        var own = new Tenant { Slug = $"invitation-{Guid.NewGuid():N}", DisplayName = "Fixture tenant" };
        var other = new Tenant { Slug = $"invitation-{Guid.NewGuid():N}", DisplayName = "Other fixture tenant" };
        var manager = new TenantUser { TenantId = own.Id, Tenant = own, Username = "manager", Role = TenantUserRole.Admin };
        var otherManager = new TenantUser { TenantId = other.Id, Tenant = other, Username = "manager", Role = TenantUserRole.Admin };
        var member = new TenantUser { TenantId = own.Id, Tenant = own, Username = "member" };
        db.Tenants.AddRange(own, other);
        db.TenantUsers.AddRange(manager, otherManager, member);
        await db.SaveChangesAsync();
        return (manager, otherManager, member);
    }

    private sealed class FixtureClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 8, 2, 0, 0, TimeSpan.Zero);
    }

    private sealed class InterruptBeforeCommit : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Fixture interrupted before commit.");
    }
}
