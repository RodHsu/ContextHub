using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed record TenantMemberInvitationSummary(
    Guid Id, string Username, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, DateTimeOffset? RedeemedAt);

public sealed class IssuedTenantMemberInvitation(TenantMemberInvitationSummary invitation, string tenantSlug, string code)
{
    public TenantMemberInvitationSummary Invitation { get; } = invitation;
    public string TenantSlug { get; } = tenantSlug;
    public string Code { get; } = code;
}

public sealed class TenantMemberInvitationService(IApplicationDbContext db, IClock clock)
{
    public const int PageSize = 50;
    private static readonly TimeSpan ValidFor = TimeSpan.FromHours(24);

    public async Task<IReadOnlyList<TenantMemberInvitationSummary>> ListAsync(
        Guid tenantId, Guid managerUserId, int offset, CancellationToken cancellationToken)
    {
        await EnsureManagerAsync(tenantId, managerUserId, cancellationToken);
        return await db.TenantMemberInvitations.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .OrderByDescending(item => item.IssuedAt).ThenBy(item => item.Id)
            .Skip(Math.Max(0, offset))
            .Take(PageSize + 1)
            .Select(item => new TenantMemberInvitationSummary(item.Id, item.Username, item.ExpiresAt, item.RevokedAt, item.RedeemedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<IssuedTenantMemberInvitation?> IssueAsync(
        Guid tenantId, Guid managerUserId, string username, string displayName, CancellationToken cancellationToken)
    {
        var normalizedUsername = TenantSecurityService.NormalizeUsername(username);
        var name = displayName.Trim();
        if (normalizedUsername.Length > 128 || name.Length is < 1 or > 160)
            throw new InvalidOperationException("Invitation account information is invalid.");

        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockAccountAsync(tenantId, normalizedUsername, cancellationToken);
        await EnsureManagerAsync(tenantId, managerUserId, cancellationToken);
        var tenantSlug = await db.Tenants.AsNoTracking().Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Slug).SingleAsync(cancellationToken);
        var now = clock.UtcNow;
        if (await MemberExistsAsync(tenantId, normalizedUsername, cancellationToken) ||
            await db.TenantMemberInvitations.AnyAsync(item => item.TenantId == tenantId &&
                item.Username == normalizedUsername && item.ExpiresAt > now &&
                item.RevokedAt == null && item.RedeemedAt == null, cancellationToken))
            return null;

        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var invitation = new TenantMemberInvitation
        {
            TenantId = tenantId,
            IssuedByUserId = managerUserId,
            Username = normalizedUsername,
            DisplayName = name,
            CodeDigest = TenantSecurityService.HashToken(code),
            IssuedAt = now,
            ExpiresAt = now.Add(ValidFor)
        };
        await db.TenantMemberInvitations.AddAsync(invitation, cancellationToken);
        await AuditAsync(invitation, managerUserId, SecurityAuditEventType.TenantMemberInvitationIssued, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(new(invitation.Id, invitation.Username, invitation.ExpiresAt, null, null), tenantSlug, code);
    }

    public async Task<bool> RevokeAsync(Guid tenantId, Guid managerUserId, Guid invitationId, CancellationToken cancellationToken)
    {
        await EnsureManagerAsync(tenantId, managerUserId, cancellationToken);
        var username = await db.TenantMemberInvitations.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.Id == invitationId)
            .Select(item => item.Username)
            .SingleOrDefaultAsync(cancellationToken);
        if (username is null)
            return false;

        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockAccountAsync(tenantId, username, cancellationToken);
        await EnsureManagerAsync(tenantId, managerUserId, cancellationToken);
        var now = clock.UtcNow;
        var invitation = await PendingAt(now).SingleOrDefaultAsync(item => item.Id == invitationId &&
            item.TenantId == tenantId, cancellationToken);
        if (invitation is null)
            return false;

        invitation.RevokedAt = now;
        await AuditAsync(invitation, managerUserId, SecurityAuditEventType.TenantMemberInvitationRevoked, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> RedeemAsync(string? code, Func<string> createPasswordHash, CancellationToken cancellationToken)
    {
        var trimmedCode = code?.Trim();
        if (trimmedCode is not { Length: 64 } || !trimmedCode.All(Uri.IsHexDigit))
            return false;

        var digest = TenantSecurityService.HashToken(trimmedCode.ToUpperInvariant());
        var account = await db.TenantMemberInvitations.AsNoTracking()
            .Where(item => item.CodeDigest == digest)
            .Select(item => new { item.TenantId, item.Username })
            .SingleOrDefaultAsync(cancellationToken);
        if (account is null)
            return false;

        try
        {
            await using var transaction = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await LockAccountAsync(account.TenantId, account.Username, cancellationToken);
            var now = clock.UtcNow;
            var invitation = await PendingAt(now).SingleOrDefaultAsync(item => item.CodeDigest == digest &&
                item.TenantId == account.TenantId && item.Username == account.Username &&
                item.Role == TenantUserRole.Member, cancellationToken);
            if (invitation is null ||
                !await db.Tenants.AnyAsync(tenant => tenant.Id == invitation.TenantId && tenant.Status == TenantStatus.Active, cancellationToken) ||
                await MemberExistsAsync(invitation.TenantId, invitation.Username, cancellationToken))
                return false;

            var passwordHash = createPasswordHash();
            if (string.IsNullOrWhiteSpace(passwordHash))
                return false;

            var user = new TenantUser
            {
                TenantId = invitation.TenantId,
                Username = invitation.Username,
                DisplayName = invitation.DisplayName,
                Role = invitation.Role,
                Status = TenantUserStatus.Active,
                PasswordHash = passwordHash,
                PasswordUpdatedAt = now,
                CreatedAt = now,
                UpdatedAt = now
            };
            invitation.RedeemedAt = now;
            await db.TenantUsers.AddAsync(user, cancellationToken);
            await AuditAsync(invitation, user.Id, SecurityAuditEventType.TenantMemberInvitationRedeemed, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // Existing account creation also enforces the tenant/username unique constraint.
            if (await MemberExistsAsync(account.TenantId, account.Username, cancellationToken))
                return false;

            throw;
        }
    }

    private IQueryable<TenantMemberInvitation> PendingAt(DateTimeOffset now)
        => db.TenantMemberInvitations.Where(item => item.ExpiresAt > now && item.RevokedAt == null && item.RedeemedAt == null);

    private async Task EnsureManagerAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken)
    {
        var role = await db.TenantUsers.AsNoTracking()
            .Where(user => user.TenantId == tenantId && user.Id == userId &&
                user.Status == TenantUserStatus.Active && user.Tenant!.Status == TenantStatus.Active)
            .Select(user => (TenantUserRole?)user.Role)
            .SingleOrDefaultAsync(cancellationToken);
        if (!ActorAuthorization.IsTenantManagementRole(role))
            throw new UnauthorizedAccessException("Tenant invitation management is unavailable.");
    }

    private Task<bool> MemberExistsAsync(Guid tenantId, string username, CancellationToken cancellationToken)
        => db.TenantUsers.AnyAsync(user => user.TenantId == tenantId && user.Username == username, cancellationToken);

    private Task LockAccountAsync(Guid tenantId, string username, CancellationToken cancellationToken)
        => db.AcquireTransactionLockAsync($"tenant-member-invitation:{tenantId:N}:{username}", cancellationToken);

    private async Task AuditAsync(
        TenantMemberInvitation invitation, Guid actorUserId, SecurityAuditEventType eventType,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await db.SecurityAuditEvents.AddAsync(new SecurityAuditEvent
        {
            TenantId = invitation.TenantId,
            ActorUserId = actorUserId,
            EventType = eventType,
            Outcome = "Succeeded",
            DetailsJson = JsonSerializer.Serialize(new { InvitationId = invitation.Id }),
            CreatedAt = now
        }, cancellationToken);
    }
}
