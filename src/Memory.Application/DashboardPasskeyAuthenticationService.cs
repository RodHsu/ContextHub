using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

public sealed record DashboardPasskeyChallenge(Guid Id, string OptionsJson, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);

public sealed class DashboardPasskeyAuthenticationService(
    IApplicationDbContext dbContext,
    IWebAuthnCeremonyVerifier webAuthn,
    IMfaAuthorityCoordinator authority,
    IClock clock)
{
    private const string Purpose = "dashboard:passkey:sign-in";
    private const int MaxCredentialLength = 64 * 1024;
    private static readonly TimeSpan MaxChallengeLifetime = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string CreateOptions() => webAuthn.CreateAuthenticationOptions([]);

    public async Task<TenantUser?> AuthenticateAsync(DashboardPasskeyChallenge challenge, string credentialJson, CancellationToken cancellationToken)
    {
        if (!IsCurrent(challenge, clock.UtcNow) || string.IsNullOrEmpty(credentialJson) ||
            credentialJson.Length > MaxCredentialLength || string.IsNullOrEmpty(challenge.OptionsJson))
            return null;

        AuthenticatorAssertionRawResponse? response;
        AssertionOptions options;
        try
        {
            response = JsonSerializer.Deserialize<AuthenticatorAssertionRawResponse>(credentialJson, JsonOptions);
            options = AssertionOptions.FromJson(challenge.OptionsJson);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException or Fido2VerificationException)
        {
            return null;
        }
        if (response is null || response.Type != PublicKeyCredentialType.PublicKey || string.IsNullOrEmpty(response.Id) ||
            response.RawId is not { Length: >= 16 and <= 1024 } credentialId ||
            response.Response is not
            {
                UserHandle: { Length: 16 } userHandle,
                ClientDataJson: { Length: > 0 },
                AuthenticatorData: { Length: >= 37 },
                Signature: { Length: > 0 }
            } ||
            options is null || options.UserVerification != UserVerificationRequirement.Required ||
            options.AllowCredentials is { Count: > 0 } || options.Challenge is not { Length: 32 })
            return null;

        // Registration stores the user's GUID as the WebAuthn handle.
        var userId = new Guid(userHandle);
        var owners = dbContext.TenantUsers.AsNoTracking().Where(user =>
            user.Id == userId && user.Status == TenantUserStatus.Active && user.Tenant!.Status == TenantStatus.Active);
        var target = await dbContext.WebAuthnCredentials.AsNoTracking()
            .Where(credential => credential.CredentialId == credentialId && credential.ActorUserId == userId &&
                credential.UserHandle == userHandle && credential.State == MfaFactorState.Active && credential.UserVerificationRequired &&
                owners.Any(user => user.TenantId == credential.TenantId))
            .Select(credential => new { credential.Id, credential.TenantId })
            .SingleOrDefaultAsync(cancellationToken);
        if (target is null) return null;

        var actor = new ContextHubRequestActor(target.TenantId, userId, string.Empty, null, [], [], IsAuthenticated: false);
        await using var transaction = await dbContext.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var authoritySnapshot = await authority.LockCurrentAsync(actor, cancellationToken);
        await dbContext.AcquireTransactionLockAsync($"webauthn-ceremony:{challenge.Id:D}", cancellationToken);
        if (!IsCurrent(challenge, clock.UtcNow) ||
            await dbContext.WebAuthnCeremonies.AnyAsync(item => item.Id == challenge.Id, cancellationToken))
            return null;

        await dbContext.AcquireTransactionLockAsync($"webauthn-credential:{Convert.ToHexString(credentialId)}", cancellationToken);
        var active = await dbContext.WebAuthnCredentials.SingleOrDefaultAsync(item => item.Id == target.Id &&
            item.TenantId == target.TenantId && item.ActorUserId == userId && item.CredentialId == credentialId &&
            item.UserHandle == userHandle && item.State == MfaFactorState.Active && item.UserVerificationRequired, cancellationToken);
        if (active is null) return null;

        WebAuthnAssertionVerification verified;
        try
        {
            verified = await webAuthn.VerifyAuthenticationAsync(
                credentialJson, challenge.OptionsJson, active.PublicKey, active.SignCount,
                (verifiedHandle, verifiedId, _) => Task.FromResult(
                    CryptographicOperations.FixedTimeEquals(verifiedHandle, active.UserHandle) &&
                    CryptographicOperations.FixedTimeEquals(verifiedId, active.CredentialId)),
                cancellationToken);
        }
        catch (Exception exception) when (exception is Fido2VerificationException or JsonException or FormatException or ArgumentException or CryptographicException)
        {
            return null;
        }
        if (!CryptographicOperations.FixedTimeEquals(verified.CredentialId, active.CredentialId) ||
            (active.SignCount > 0 && verified.SignCount <= active.SignCount))
            return null;

        var user = await owners.SingleOrDefaultAsync(owner => owner.TenantId == target.TenantId, cancellationToken);
        var now = clock.UtcNow;
        if (user is null || !IsCurrent(challenge, now)) return null;
        var updated = await owners.Where(owner => owner.TenantId == target.TenantId)
            .ExecuteUpdateAsync(update => update.SetProperty(owner => owner.LastLoginAt, now), cancellationToken);
        if (updated != 1) return null;

        active.SignCount = verified.SignCount;
        active.IsBackedUp = verified.IsBackedUp;
        active.LastUsedAt = now;
        active.Revision++;
        await dbContext.WebAuthnCeremonies.AddAsync(new WebAuthnCeremony
        {
            Id = challenge.Id,
            TenantId = active.TenantId,
            ActorUserId = active.ActorUserId,
            SessionHash = Hash(Encoding.UTF8.GetBytes($"{Purpose}:{challenge.Id:D}")),
            Kind = WebAuthnCeremonyKind.Authentication,
            State = WebAuthnCeremonyState.Used,
            Purpose = Purpose,
            OptionsJson = challenge.OptionsJson,
            ChallengeHash = Hash(options.Challenge),
            AuthorityRevisionAtStart = authoritySnapshot.State.Revision,
            PolicyRevisionAtStart = authoritySnapshot.PolicyRevision,
            RequiredAssuranceAtStart = AssuranceLevel.Aal3,
            CreatedAt = challenge.IssuedAt.ToUniversalTime(),
            ExpiresAt = challenge.ExpiresAt.ToUniversalTime(),
            UsedAt = now
        }, cancellationToken);
        await dbContext.MfaSecurityEvents.AddAsync(new MfaSecurityEvent
        {
            TenantId = active.TenantId,
            ActorUserId = active.ActorUserId,
            FactorId = active.Id,
            Action = MfaSecurityAction.WebAuthnAuthenticated,
            AuthenticationMethod = MultiFactorAuthenticationService.MethodFor(active.Kind),
            AssuranceLevel = AssuranceLevel.Aal3,
            Purpose = Purpose,
            ResourceHash = Hash([]),
            ReasonCode = "DashboardPasskeyAuthenticated",
            Succeeded = true,
            CreatedAt = now
        }, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return user;
    }

    private static bool IsCurrent(DashboardPasskeyChallenge challenge, DateTimeOffset now)
        => challenge.Id != Guid.Empty && challenge.IssuedAt <= now && now < challenge.ExpiresAt &&
            challenge.ExpiresAt - challenge.IssuedAt <= MaxChallengeLifetime;

    private static string Hash(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));
}
