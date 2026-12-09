extern alias dashboard;

using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Cbor;
using Fido2NetLib.Objects;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class MultiFactorWave4BWorkflowTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Closing_a_test_host_disposes_its_postgres_connection_pool()
    {
        var poolDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        NpgsqlDataSource source;
        await using (var host = environment.GetFactory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                var registration = services.Single(service => service.ServiceType == typeof(NpgsqlDataSource));
                var createSource = registration.ImplementationFactory
                    ?? throw new InvalidOperationException("Expected a host-owned PostgreSQL data source.");
                services.AddSingleton(_ => new PoolDisposalMarker(poolDisposed));
                services.Replace(ServiceDescriptor.Singleton<NpgsqlDataSource>(provider =>
                {
                    // DI releases singletons in reverse creation order. Observe completion
                    // after the pool even if another host shutdown path began disposal.
                    _ = provider.GetRequiredService<PoolDisposalMarker>();
                    return (NpgsqlDataSource)createSource(provider);
                }));
            })))
        {
            source = host.Services.GetRequiredService<NpgsqlDataSource>();
            await using var connection = await source.OpenConnectionAsync();
            connection.State.Should().Be(System.Data.ConnectionState.Open);
        }

        await poolDisposed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var reopen = async () =>
        {
            await using var connection = await source.OpenConnectionAsync();
        };
        await reopen.Should().ThrowAsync<ObjectDisposedException>();
    }

    private sealed class PoolDisposalMarker(TaskCompletionSource completion) : IDisposable
    {
        public void Dispose() => completion.TrySetResult();
    }

    [DockerRequiredFact]
    public async Task Password_step_up_audits_rate_limits_without_extending_the_shared_failure_window()
    {
        var failedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var clock = new MutableClock(failedAt);
        using var factory = CreatePersonalUpgradeFactory(clock);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        const string fixturePassword = "synthetic-step-up-password";
        var user = await CreateDashboardMemberAsync(services, fixturePassword);
        var options = services.GetRequiredService<IOptions<StepUpAuthenticationOptions>>();
        var maxFailures = options.Value.NormalizedMaxFailures;
        var deadline = failedAt + options.Value.NormalizedFailureWindow;
        var firstSession = Guid.NewGuid().ToString("D");
        var secondSession = Guid.NewGuid().ToString("D");
        var actor = new ContextHubRequestActor(user.TenantId, user.Id, user.Username, user.Role, [], [],
            IsAuthenticated: true, IsInteractiveUser: true, AuthenticationSessionId: firstSession);
        var actors = services.GetRequiredService<IRequestActorAccessor>();
        var verifier = new CountingPasswordVerifier();
        var stepUp = new StepUpAuthenticationService(db, actors, verifier, clock, options,
            services.GetRequiredService<IMfaAuthorityCoordinator>());
        var request = new PasswordStepUpRequest(fixturePassword, "fixture:password-window", "User", user.Id.ToString("D"));

        db.StepUpAuthenticationAttempts.AddRange(Enumerable.Range(0, maxFailures).SelectMany(_ => new[]
        {
            Attempt(firstSession, "InvalidCredential", failedAt),
            Attempt(firstSession, "RateLimited", failedAt.AddSeconds(1))
        }));
        await db.SaveChangesAsync();

        clock.UtcNow = deadline.AddSeconds(-1);
        actors.Current = actor with { IsInteractiveUser = false };
        Func<Task> createAssertion = () => stepUp.CreatePasswordAssertionAsync(request, default);
        await createAssertion.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*interactive session*");

        actors.Current = actor;
        await createAssertion.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*temporarily locked*");
        clock.UtcNow = deadline;
        actors.Current = actor with { AuthenticationSessionId = secondSession };
        await createAssertion.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*temporarily locked*");
        verifier.Calls.Should().Be(0);

        clock.UtcNow = deadline.AddTicks(10);
        var issued = await stepUp.CreatePasswordAssertionAsync(request, default);
        verifier.Calls.Should().Be(1);
        issued.AuthenticationMethod.Should().Be(AuthenticationMethod.Password);
        issued.AuthTime.Should().Be(clock.UtcNow);
        var proof = new StepUpProof(issued.AssertionId, issued.Nonce, issued.Revision);
        actors.Current = actor;
        (await AuthorizeAsync()).Outcome.Should().Be(StepUpRequirementOutcome.RequiresStepUp);
        actors.Current = actor with { AuthenticationSessionId = secondSession };
        (await AuthorizeAsync()).Outcome.Should().Be(StepUpRequirementOutcome.Allowed);

        var attempts = await db.StepUpAuthenticationAttempts.AsNoTracking().Where(item => item.ActorUserId == user.Id).ToListAsync();
        attempts.Count(item => item.ReasonCode == "InvalidCredential" && !item.Succeeded).Should().Be(maxFailures);
        var rateLimited = attempts.Where(item => item.ReasonCode == "RateLimited").ToArray();
        rateLimited.Should().HaveCount(maxFailures + 2).And.OnlyContain(item => !item.Succeeded);
        var firstSessionHash = SessionHash(firstSession);
        var secondSessionHash = SessionHash(secondSession);
        rateLimited.Should().ContainSingle(item => item.CreatedAt == deadline.AddSeconds(-1) && item.SessionHash == firstSessionHash);
        rateLimited.Should().ContainSingle(item => item.CreatedAt == deadline && item.SessionHash == secondSessionHash);
        attempts.Should().ContainSingle(item => item.ReasonCode == "Verified" && item.Succeeded && item.SessionHash == secondSessionHash);

        Task<StepUpAuthorizationResult> AuthorizeAsync() => stepUp.AuthorizeRequiredAssuranceAsync(AssuranceLevel.Aal1,
            request.Purpose, request.ResourceType, request.ResourceId, proof, default);
        StepUpAuthenticationAttempt Attempt(string session, string reason, DateTimeOffset time) => new()
        {
            TenantId = user.TenantId,
            ActorUserId = user.Id,
            SessionHash = SessionHash(session),
            ReasonCode = reason,
            CreatedAt = time
        };
        static string SessionHash(string session) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session)));
    }

    [DockerRequiredFact]
    public async Task Dashboard_secret_initial_version_requires_revision_bound_password_proof_and_encrypts_only_once()
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var baseFactory = environment.GetFactory();
        await using var scope = baseFactory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var user = await CreateDashboardUserAsync(services, password, TenantUserRole.Admin);
        var projectId = $"secret-初版-{Guid.NewGuid():N}";
        var wrongProject = $"{projectId}-other";
        var secret = new Memory.Domain.Secret
        {
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ProjectId = projectId,
            Name = "Initial version fixture",
            NormalizedName = "initial-version-fixture",
            Kind = SecretKind.ApiToken,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Secrets.Add(secret);
        await db.SaveChangesAsync();
        var actors = services.GetRequiredService<IRequestActorAccessor>();
        var previous = actors.Current;
        try
        {
            actors.Current = new(user.TenantId, user.Id, user.Username, user.Role, [SecurityScopes.MemoryWrite], [], true);
            await services.GetRequiredService<IPlatformFoundationStore>().UpsertExplicitGrantAsync(new(
                Guid.NewGuid(), projectId, user.Id.ToString("D"), "secret.manage", AuthorizationEffect.Allow,
                "synthetic-initial-version", 0, "Secret", secret.Id.ToString("D")), default);
        }
        finally
        {
            actors.Current = previous;
        }
        var tokens = services.GetRequiredService<ITenantSecurityService>();
        var token = await tokens.CreateTokenAsync(new(user.TenantId, user.Id, "Synthetic Dashboard initial-version token",
            Scopes: [SecurityScopes.MemoryRead, SecurityScopes.DashboardActAs, SecurityScopes.SecretsManage],
            AllowedProjectIds: [projectId, wrongProject]), default);
        var keys = new TestKeyAuthority();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = token.PlainToken }));
            builder.ConfigureServices(collection =>
            {
                collection.RemoveAll<ISecretEnvelopeKeyAuthority>();
                collection.AddSingleton<ISecretEnvelopeKeyAuthority>(keys);
            });
        });
        var cookie = Guid.NewGuid();
        using var dashboard = CreateBoundClient(factory, user, cookie);
        using var otherCookie = CreateBoundClient(factory, user, Guid.NewGuid());
        dashboard.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        otherCookie.DefaultRequestHeaders.Authorization = dashboard.DefaultRequestHeaders.Authorization;
        var initialPath = $"/api/secrets/{secret.Id:D}/dashboard/initial-version";
        var authorizePath = $"{initialPath}/authorize";
        var authorization = new { ProjectId = projectId, ExpectedRevision = secret.Revision, Password = password };
        using var invalidProject = await dashboard.PostAsJsonAsync(authorizePath, authorization with { ProjectId = wrongProject });
        AssertStatus(invalidProject, HttpStatusCode.Forbidden);
        using var staleRevision = await dashboard.PostAsJsonAsync(authorizePath, authorization with { ExpectedRevision = secret.Revision + 1 });
        AssertStatus(staleRevision, HttpStatusCode.Conflict);
        (await db.StepUpAuthenticationAttempts.AnyAsync(item => item.ActorUserId == user.Id)).Should().BeFalse();
        using var wrongPassword = await dashboard.PostAsJsonAsync(authorizePath, authorization with { Password = password + "x" });
        AssertStatus(wrongPassword, HttpStatusCode.Unauthorized);
        (await db.StepUpAuthenticationAttempts.SingleAsync(item => item.ActorUserId == user.Id)).Succeeded.Should().BeFalse();

        using var authorized = await dashboard.PostAsJsonAsync(authorizePath, authorization);
        AssertStatus(authorized, HttpStatusCode.OK);
        var proof = (await authorized.Content.ReadFromJsonAsync<StepUpAssertionResult>())!;
        proof.Purpose.Should().Be($"secret:version:create:dashboard:{secret.Revision}");
        proof.ResourceType.Should().Be("Secret");
        proof.ResourceId.Should().Be(secret.Id.ToString("D"));
        proof.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);
        proof.MaxUses.Should().Be(1);
        var assertions = db.StepUpAssertions.AsNoTracking().Where(item => item.Id == proof.AssertionId);
        (await assertions.SingleAsync()).SessionHash.Should().Be(Sha256($"dashboard:{cookie:D}"));
        var versions = db.SecretVersions.AsNoTracking().Where(item => item.SecretId == secret.Id);
        var audits = db.SecretAccessEvents.AsNoTracking().Where(item => item.SecretId == secret.Id);
        var material = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var generic = await UploadAsync(dashboard, $"/api/secrets/{secret.Id:D}/versions", secret.Revision);
            AssertStatus(generic, HttpStatusCode.PreconditionRequired);
            using var crossCookie = await UploadAsync(otherCookie, InitialPath(projectId), secret.Revision);
            AssertStatus(crossCookie, HttpStatusCode.Conflict);
            using var crossProject = await UploadAsync(dashboard, InitialPath(wrongProject), secret.Revision);
            AssertStatus(crossProject, HttpStatusCode.Forbidden);
            using var stale = await UploadAsync(dashboard, InitialPath(projectId), secret.Revision + 1);
            AssertStatus(stale, HttpStatusCode.Conflict);
            (await assertions.SingleAsync()).UsedCount.Should().Be(0);
            (await versions.AnyAsync()).Should().BeFalse();
            (await audits.AnyAsync()).Should().BeFalse();

            using var uploaded = await UploadAsync(dashboard, InitialPath(projectId), secret.Revision);
            AssertStatus(uploaded, HttpStatusCode.OK);
            var first = (await uploaded.Content.ReadFromJsonAsync<SecretVersionResult>())!;
            first.VersionNumber.Should().Be(1);
            first.SecretRevision.Should().Be(secret.Revision + 1);
            var encrypted = await versions.SingleAsync();
            encrypted.Id.Should().Be(first.VersionId);
            encrypted.Ciphertext.SequenceEqual(material).Should().BeFalse();
            var dek = keys.Unwrap(secret.Id, encrypted.Id, new(encrypted.KeyId, encrypted.WrappedDek, encrypted.WrapNonce, encrypted.WrapTag));
            var decoded = new byte[material.Length];
            try
            {
                using var cipher = new AesGcm(dek, 16);
                cipher.Decrypt(encrypted.CiphertextNonce, encrypted.Ciphertext, encrypted.CiphertextTag, decoded,
                    Encoding.UTF8.GetBytes($"ContextHub.Secret.Material|1|{secret.Id:D}|{encrypted.Id:D}"));
                decoded.SequenceEqual(material).Should().BeTrue();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(decoded);
                CryptographicOperations.ZeroMemory(dek);
            }
            var receipt = await audits.SingleAsync();
            receipt.Operation.Should().Be(SecretAccessOperation.AddVersion);
            receipt.SecretVersionId.Should().Be(first.VersionId);
            receipt.Allowed.Should().BeTrue();
            (await assertions.SingleAsync()).UsedCount.Should().Be(1);
            using var repeat = await UploadAsync(dashboard, InitialPath(projectId), secret.Revision);
            AssertStatus(repeat, HttpStatusCode.Conflict);
            using var noSecondAuthorization = await dashboard.PostAsJsonAsync(authorizePath, authorization with { ExpectedRevision = first.SecretRevision });
            AssertStatus(noSecondAuthorization, HttpStatusCode.Conflict);
            using var noSecondVersion = await UploadAsync(dashboard, InitialPath(projectId), first.SecretRevision);
            AssertStatus(noSecondVersion, HttpStatusCode.Conflict);
            (await versions.CountAsync()).Should().Be(1);
            (await audits.CountAsync()).Should().Be(1);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
        }

        string InitialPath(string project) => $"{initialPath}?projectId={Uri.EscapeDataString(project)}";

        async Task<HttpResponseMessage> UploadAsync(HttpClient client, string path, long expectedRevision)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(material) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentLength = material.Length;
            request.Headers.Add("X-Expected-Secret-Revision", expectedRevision.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.Add("X-Request-Id", Guid.NewGuid().ToString("N"));
            request.Headers.Add("X-Step-Up-Assertion-Id", proof.AssertionId.ToString("D"));
            request.Headers.Add("X-Step-Up-Nonce", proof.Nonce);
            request.Headers.Add("X-Step-Up-Revision", proof.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return await client.SendAsync(request);
        }
    }

    [DockerRequiredFact]
    public async Task Dashboard_secret_create_requires_bound_cookie_project_right_and_a_fresh_password()
    {
        const string path = "/api/secrets/dashboard/create";
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var baseFactory = environment.GetFactory();
        await using var scope = baseFactory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var user = await CreateDashboardUserAsync(services, password, TenantUserRole.Admin);
        var otherUser = await CreateDashboardMemberAsync(services, password);
        var projectId = $"secret-create-{Guid.NewGuid():N}";
        var withoutManageRight = $"{projectId}-no-right";
        var outsideScope = $"{projectId}-outside-scope";
        var name = $"Metadata {Guid.NewGuid():N}";
        var actors = services.GetRequiredService<IRequestActorAccessor>();
        var previous = actors.Current;
        try
        {
            actors.Current = new(user.TenantId, user.Id, user.Username, user.Role, [SecurityScopes.MemoryWrite], [], true);
            await services.GetRequiredService<IPlatformFoundationStore>().UpsertExplicitGrantAsync(new(
                Guid.NewGuid(), projectId, user.Id.ToString("D"), "secret.manage", AuthorizationEffect.Allow, "synthetic-create", 0), default);
        }
        finally
        {
            actors.Current = previous;
        }

        var tokenService = services.GetRequiredService<ITenantSecurityService>();
        var tokenRequest = new ApiTokenCreateRequest(user.TenantId, user.Id, "Synthetic Dashboard secret-create token",
            Scopes: [SecurityScopes.MemoryRead, SecurityScopes.DashboardActAs, SecurityScopes.SecretsManage],
            AllowedProjectIds: [projectId, withoutManageRight]);
        var token = await tokenService.CreateTokenAsync(tokenRequest, default);
        var genericToken = await tokenService.CreateTokenAsync(tokenRequest with { Name = "Synthetic non-Dashboard secret-create token" }, default);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = token.PlainToken })));
        var cookie = Guid.NewGuid();
        using var dashboard = CreateBoundClient(factory, user, cookie);
        dashboard.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        using var wrongActor = CreateBoundClient(factory, otherUser, Guid.NewGuid());
        wrongActor.DefaultRequestHeaders.Authorization = dashboard.DefaultRequestHeaders.Authorization;
        using var wrongToken = CreateBoundClient(factory, user, cookie);
        wrongToken.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", genericToken.PlainToken);
        using var noCookie = CreateBoundClient(factory, user, cookie);
        noCookie.DefaultRequestHeaders.Authorization = dashboard.DefaultRequestHeaders.Authorization;
        noCookie.DefaultRequestHeaders.Remove("X-ContextHub-Act-As-Dashboard-Session-Id");
        var body = new { ProjectId = $" {projectId} ", Name = $" {name} ", Kind = SecretKind.ApiToken, Password = password };

        using var untrusted = await wrongToken.PostAsJsonAsync(path, body);
        AssertStatus(untrusted, HttpStatusCode.Forbidden);
        using var unbound = await noCookie.PostAsJsonAsync(path, body);
        AssertStatus(unbound, HttpStatusCode.Forbidden);
        using var wrongOwner = await wrongActor.PostAsJsonAsync(path, body);
        AssertStatus(wrongOwner, HttpStatusCode.Forbidden);
        using var wrongProject = await dashboard.PostAsJsonAsync(path, body with { ProjectId = outsideScope });
        AssertStatus(wrongProject, HttpStatusCode.Forbidden);
        using var denied = await dashboard.PostAsJsonAsync(path, body with { ProjectId = withoutManageRight });
        AssertStatus(denied, HttpStatusCode.Forbidden);
        using var extra = await dashboard.PostAsJsonAsync(path,
            new { body.ProjectId, body.Name, body.Kind, body.Password, Material = "synthetic-material" });
        AssertStatus(extra, HttpStatusCode.BadRequest);
        using var undefinedKind = await dashboard.PostAsJsonAsync(path, body with { Kind = (SecretKind)int.MaxValue });
        AssertStatus(undefinedKind, HttpStatusCode.BadRequest);
        using var missingKind = await dashboard.PostAsJsonAsync(path, new { body.ProjectId, body.Name, body.Password });
        AssertStatus(missingKind, HttpStatusCode.BadRequest);
        using var tooLong = await dashboard.PostAsJsonAsync(path, body with { Name = new string('x', 301) });
        AssertStatus(tooLong, HttpStatusCode.BadRequest);

        var attempts = db.StepUpAuthenticationAttempts.AsNoTracking().Where(item => item.ActorUserId == user.Id || item.ActorUserId == otherUser.Id);
        var assertions = db.StepUpAssertions.AsNoTracking().Where(item => item.ActorUserId == user.Id || item.ActorUserId == otherUser.Id);
        var secrets = db.Secrets.AsNoTracking().Where(item => item.OwnerUserId == user.Id || item.OwnerUserId == otherUser.Id);
        (await attempts.AnyAsync()).Should().BeFalse();
        using var wrongPassword = await dashboard.PostAsJsonAsync(path, body with { Password = password + "x" });
        AssertStatus(wrongPassword, HttpStatusCode.Unauthorized);
        (await attempts.SingleAsync()).Succeeded.Should().BeFalse();
        (await assertions.AnyAsync()).Should().BeFalse();
        (await secrets.AnyAsync()).Should().BeFalse();

        using var created = await dashboard.PostAsJsonAsync(path, body);
        AssertStatus(created, HttpStatusCode.OK);
        using var response = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        response.RootElement.EnumerateObject().Select(property => property.Name)
            .Should().BeEquivalentTo(["id", "projectId", "name", "kind", "state", "currentVersion", "revision", "updatedAt"]);
        var summary = response.RootElement.Deserialize<SecretSummary>(JsonSerializerOptions.Web)!;
        summary.ProjectId.Should().Be(projectId);
        summary.Name.Should().Be(name);
        summary.Kind.Should().Be(SecretKind.ApiToken);
        summary.CurrentVersion.Should().BeNull();
        var persisted = await secrets.SingleAsync();
        persisted.Id.Should().Be(summary.Id);
        persisted.TenantId.Should().Be(user.TenantId);
        persisted.OwnerUserId.Should().Be(user.Id);
        (await db.SecretVersions.AnyAsync(item => item.SecretId == summary.Id)).Should().BeFalse();
        var proof = await assertions.SingleAsync();
        proof.SessionHash.Should().Be(Sha256($"dashboard:{cookie:D}"));
        proof.Purpose.Should().Be("secret:create");
        proof.ResourceType.Should().Be("Project");
        proof.ResourceId.Should().Be(projectId);
        proof.AuthenticationMethod.Should().Be(AuthenticationMethod.Password);
        proof.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);
        proof.MaxUses.Should().Be(1);
        proof.UsedCount.Should().Be(1);
        var audit = db.SecretAccessEvents.AsNoTracking().Where(item => item.SecretId == summary.Id);
        var receipt = await audit.SingleAsync();
        receipt.Operation.Should().Be(SecretAccessOperation.Create);
        receipt.Purpose.Should().Be("secret:create");
        receipt.ActorId.Should().Be(user.Id.ToString("D"));
        receipt.Allowed.Should().BeTrue();

        using var duplicate = await dashboard.PostAsJsonAsync(path, body with { Name = name.ToUpperInvariant() });
        AssertStatus(duplicate, HttpStatusCode.Conflict);
        (await secrets.CountAsync()).Should().Be(1);
        (await audit.CountAsync()).Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Dashboard_discoverable_passkey_verifies_owner_and_consumes_challenge_once_in_postgres()
    {
        var clock = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        using var factory = CreatePersonalUpgradeFactory(clock);
        await using var setupScope = factory.Services.CreateAsyncScope();
        var services = setupScope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var tenant = await db.Tenants.SingleAsync(item => item.Slug == "contract-tests");
        var actor = await CreateActorAsync(db, tenant);
        var user = await db.TenantUsers.SingleAsync(item => item.Id == actor.UserId);
        user.Role = TenantUserRole.Member;

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var credential = new WebAuthnCredential
        {
            TenantId = tenant.Id,
            ActorUserId = user.Id,
            UserHandle = user.Id.ToByteArray(),
            CredentialId = RandomNumberGenerator.GetBytes(32),
            PublicKey = new CredentialPublicKey(key, COSE.Algorithm.ES256).GetBytes(),
            Kind = WebAuthnCredentialKind.Passkey,
            UserVerificationRequired = true,
            IsBackupEligible = true,
            CreatedAt = clock.UtcNow,
            LastUsedAt = clock.UtcNow.AddDays(-1)
        };
        db.WebAuthnCredentials.Add(credential);
        await db.SaveChangesAsync();
        var originalLastUse = credential.LastUsedAt;

        var discoverable = await NewChallengeAsync();
        var options = AssertionOptions.FromJson(discoverable.OptionsJson);
        options.AllowCredentials.Should().BeEmpty();
        options.UserVerification.Should().Be(UserVerificationRequirement.Required);

        await RejectAsync(discoverable, BuildSignedAssertionJson(discoverable.OptionsJson, key, credential, 0,
            userHandle: Guid.NewGuid().ToByteArray()));
        await RejectAsync(discoverable, BuildSignedAssertionJson(discoverable.OptionsJson, key, credential, 0,
            includeUserHandle: false));
        await RejectAsync(discoverable, BuildSignedAssertionJson(discoverable.OptionsJson, key, credential, 0,
            origin: "https://other.example.test"));
        await RejectAsync(discoverable, BuildSignedAssertionJson(discoverable.OptionsJson, key, credential, 0,
            rpId: "other.example.test"));

        var anotherChallenge = await NewChallengeAsync();
        await RejectAsync(anotherChallenge, BuildSignedAssertionJson(discoverable.OptionsJson, key, credential, 0));

        clock.UtcNow = discoverable.ExpiresAt.AddSeconds(1);
        await RejectAsync(discoverable, BuildSignedAssertionJson(discoverable.OptionsJson, key, credential, 0));

        var signIn = await NewChallengeAsync();
        var assertion = BuildSignedAssertionJson(signIn.OptionsJson, key, credential, 0);
        user.Status = TenantUserStatus.Disabled;
        await db.SaveChangesAsync();
        await RejectAsync(signIn, assertion);
        user.Status = TenantUserStatus.Active;
        credential.State = MfaFactorState.Revoked;
        credential.RemovedAt = clock.UtcNow;
        await db.SaveChangesAsync();
        await RejectAsync(signIn, assertion);
        credential.State = MfaFactorState.Active;
        credential.RemovedAt = null;
        await db.SaveChangesAsync();

        var ceremonies = db.WebAuthnCeremonies.AsNoTracking().Where(item => item.ActorUserId == user.Id && item.State == WebAuthnCeremonyState.Used);
        var successfulAudits = db.MfaSecurityEvents.AsNoTracking().Where(item => item.TenantId == tenant.Id &&
            item.ActorUserId == user.Id && item.FactorId == credential.Id && item.Action == MfaSecurityAction.WebAuthnAuthenticated && item.Succeeded);
        var stepUpProofs = db.StepUpAssertions.AsNoTracking().Where(item => item.ActorUserId == user.Id);
        (await db.WebAuthnCredentials.AsNoTracking().SingleAsync(item => item.Id == credential.Id)).LastUsedAt.Should().Be(originalLastUse);
        (await ceremonies.AnyAsync()).Should().BeFalse();
        (await successfulAudits.AnyAsync()).Should().BeFalse();
        (await stepUpProofs.AnyAsync()).Should().BeFalse();

        // The signed authenticator counter stays at zero, so it cannot serve as replay protection.
        var results = await Task.WhenAll(AuthenticateAsync(signIn, assertion), AuthenticateAsync(signIn, assertion));
        var authenticated = results.OfType<TenantUser>().Should().ContainSingle().Which;
        authenticated.Id.Should().Be(user.Id);
        authenticated.TenantId.Should().Be(tenant.Id);
        await RejectAsync(signIn, assertion);

        var ceremony = await ceremonies.SingleAsync();
        ceremony.Id.Should().Be(signIn.Id);
        ceremony.TenantId.Should().Be(tenant.Id);
        ceremony.Kind.Should().Be(WebAuthnCeremonyKind.Authentication);
        ceremony.UsedAt.Should().Be(clock.UtcNow);
        var audit = await successfulAudits.SingleAsync();
        audit.AuthenticationMethod.Should().Be(AuthenticationMethod.Passkey);
        var persisted = await db.WebAuthnCredentials.AsNoTracking().SingleAsync(item => item.Id == credential.Id);
        persisted.SignCount.Should().Be(0);
        persisted.LastUsedAt.Should().Be(clock.UtcNow);
        (await stepUpProofs.AnyAsync()).Should().BeFalse();

        async Task<DashboardPasskeyChallenge> NewChallengeAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var requestServices = scope.ServiceProvider;
            var issuedAt = clock.UtcNow;
            var ttl = requestServices.GetRequiredService<IOptions<StepUpAuthenticationOptions>>().Value.NormalizedWebAuthnChallengeTtl;
            return new DashboardPasskeyChallenge(Guid.NewGuid(), CreateService(requestServices).CreateOptions(), issuedAt, issuedAt.Add(ttl));
        }

        async Task<TenantUser?> AuthenticateAsync(DashboardPasskeyChallenge challenge, string signedAssertion)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return await CreateService(scope.ServiceProvider).AuthenticateAsync(challenge, signedAssertion, default);
        }

        async Task RejectAsync(DashboardPasskeyChallenge challenge, string signedAssertion)
            => (await AuthenticateAsync(challenge, signedAssertion)).Should().BeNull();

        static DashboardPasskeyAuthenticationService CreateService(IServiceProvider services) => new(
            services.GetRequiredService<IApplicationDbContext>(),
            services.GetRequiredService<IWebAuthnCeremonyVerifier>(),
            services.GetRequiredService<IMfaAuthorityCoordinator>(),
            services.GetRequiredService<IClock>());
    }

    [DockerRequiredFact]
    public async Task Dashboard_passkey_http_binds_browser_state_and_issues_the_existing_member_session()
    {
        const string origin = "https://example.test";
        const string optionsPath = "/account/login/passkey/options";
        const string completePath = "/account/login/passkey/complete";
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await CreateDashboardMemberAsync(scope.ServiceProvider, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var passkey = new WebAuthnCredential
        {
            TenantId = user.TenantId,
            ActorUserId = user.Id,
            UserHandle = user.Id.ToByteArray(),
            CredentialId = RandomNumberGenerator.GetBytes(32),
            PublicKey = new CredentialPublicKey(key, COSE.Algorithm.ES256).GetBytes(),
            Kind = WebAuthnCredentialKind.Passkey,
            UserVerificationRequired = true,
            IsBackupEligible = true,
            CreatedAt = clock.UtcNow
        };
        db.WebAuthnCredentials.Add(passkey);
        await db.SaveChangesAsync();

        using var dashboardFactory = new WebApplicationFactory<dashboard::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("src/Memory.Dashboard", "ContextHub.slnx");
            builder.UseSetting("ConnectionStrings:Postgres", environment.PostgresConnectionString);
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<StepUpAuthenticationOptions>(options =>
                {
                    options.WebAuthnRpId = "example.test";
                    options.WebAuthnOrigins = [origin];
                });
                services.RemoveAll<IClock>();
                services.AddSingleton<IClock>(clock);
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
            });
        });
        using var browser = CreateBrowser(origin);
        using var otherBrowser = CreateBrowser(origin);
        using var wrongHost = CreateBrowser("https://other.example.test");

        var token = await ReadFormTokenAsync(browser, expectPasskey: true);
        var otherToken = await ReadFormTokenAsync(otherBrowser, expectPasskey: true);
        var wrongHostToken = await ReadFormTokenAsync(wrongHost, expectPasskey: false);
        using var invalidHost = await PostAsync(wrongHost, optionsPath, new { ReturnUrl = "/memories" }, wrongHostToken);
        AssertStatus(invalidHost, HttpStatusCode.Forbidden);
        using var missingToken = await PostAsync(browser, optionsPath, new { ReturnUrl = "/memories" }, null);
        AssertStatus(missingToken, HttpStatusCode.BadRequest);
        using var fakeOrigin = await PostAsync(browser, optionsPath, new { ReturnUrl = "/memories" }, token, "https://evil.example.test");
        AssertStatus(fakeOrigin, HttpStatusCode.BadRequest);
        using var started = await PostAsync(browser, optionsPath, new { ReturnUrl = "/settings" }, token);
        AssertStatus(started, HttpStatusCode.OK);
        Assert.True(started.Headers.CacheControl?.NoStore);
        var issuedCookie = started.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("__Host-ContextHub.Passkey=", StringComparison.Ordinal));
        Assert.Contains("path=/", issuedCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", issuedCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", issuedCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", issuedCookie, StringComparison.OrdinalIgnoreCase);
        using var start = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var ceremonyId = start.RootElement.GetProperty("ceremonyId").GetGuid();
        var options = start.RootElement.GetProperty("options");
        using var assertion = JsonDocument.Parse(BuildSignedAssertionJson(options.GetRawText(), key, passkey, 0));
        var body = new { CeremonyId = ceremonyId, Credential = assertion.RootElement };
        using var noCookie = await PostAsync(otherBrowser, completePath, body, otherToken);
        AssertStatus(noCookie, HttpStatusCode.Unauthorized);
        using var otherCeremony = await PostAsync(otherBrowser, optionsPath, new { ReturnUrl = "/memories" }, otherToken);
        AssertStatus(otherCeremony, HttpStatusCode.OK);
        using var wrongCookie = await PostAsync(otherBrowser, completePath, body, otherToken);
        AssertStatus(wrongCookie, HttpStatusCode.Unauthorized);

        using var signedIn = await PostAsync(browser, completePath, body, token);
        AssertStatus(signedIn, HttpStatusCode.OK);
        Assert.True(signedIn.Headers.CacheControl?.NoStore);
        Assert.Contains(signedIn.Headers.GetValues("Set-Cookie"), value => value.StartsWith("contexthub.dashboard=", StringComparison.Ordinal));
        using var signInBody = JsonDocument.Parse(await signedIn.Content.ReadAsStringAsync());
        Assert.Equal("/memories", signInBody.RootElement.GetProperty("returnUrl").GetString());
        using var session = await browser.GetAsync("/account/session/refresh");
        AssertStatus(session, HttpStatusCode.NoContent);
        using var memberBoundary = await browser.GetAsync("/settings");
        AssertStatus(memberBoundary, HttpStatusCode.Redirect);
        Assert.Equal("/forbidden", memberBoundary.Headers.Location?.OriginalString);
        (await db.StepUpAssertions.AnyAsync(item => item.ActorUserId == user.Id)).Should().BeFalse();
        (await db.WebAuthnCeremonies.CountAsync(item => item.Id == ceremonyId && item.State == WebAuthnCeremonyState.Used)).Should().Be(1);

        HttpClient CreateBrowser(string address) => dashboardFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(address),
            AllowAutoRedirect = false
        });

        static async Task<string> ReadFormTokenAsync(HttpClient client, bool expectPasskey)
        {
            using var page = await client.GetAsync("/login");
            AssertStatus(page, HttpStatusCode.OK);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Equal(expectPasskey, html.Contains("data-passkey-login-button", StringComparison.Ordinal));
            var match = System.Text.RegularExpressions.Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
            Assert.True(match.Success);
            return WebUtility.HtmlDecode(match.Groups[1].Value);
        }

        static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body, string? token, string? requestOrigin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            request.Headers.Add("Origin", requestOrigin ?? client.BaseAddress!.GetLeftPart(UriPartial.Authority));
            if (token is not null) request.Headers.Add("RequestVerificationToken", token);
            return await client.SendAsync(request);
        }
    }

    [DockerRequiredFact]
    public async Task Personal_recovery_code_rotation_requires_same_cookie_webauthn_and_invalidates_old_codes_once()
    {
        const string startPath = "/api/step-up/mfa/personal/recovery-codes/start";
        const string completePath = "/api/step-up/mfa/personal/recovery-codes/complete";
        const string verifyCodePath = "/api/step-up/recovery-code/verify";
        const string purpose = "mfa:recovery-codes:regenerate";
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using var factory = CreatePersonalUpgradeFactory(clock);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var user = await CreateDashboardMemberAsync(services, password);
        var session = Guid.NewGuid();
        using var dashboard = CreateBoundClient(factory, user, session);
        using var otherCookie = CreateBoundClient(factory, user, Guid.NewGuid());
        using var direct = factory.CreateClient();

        using var setup = await dashboard.PostAsJsonAsync("/api/step-up/mfa/personal/totp/start", new { Password = password });
        AssertStatus(setup, HttpStatusCode.OK);
        using var setupBody = JsonDocument.Parse(await setup.Content.ReadAsStringAsync());
        var factorId = setupBody.RootElement.GetProperty("factorId").GetGuid();
        var seed = Base32Decode(setupBody.RootElement.GetProperty("secret").GetString()!);
        var settings = services.GetRequiredService<IOptions<StepUpAuthenticationOptions>>().Value;
        string code;
        try
        {
            code = ComputeTotp(seed, clock.UtcNow.ToUnixTimeSeconds() / settings.NormalizedTotpPeriodSeconds);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
        using var activated = await dashboard.PostAsJsonAsync("/api/step-up/mfa/personal/totp/confirm", new { FactorId = factorId, Code = code });
        AssertStatus(activated, HttpStatusCode.OK);
        using var activatedBody = JsonDocument.Parse(await activated.Content.ReadAsStringAsync());
        var originalCode = activatedBody.RootElement.GetProperty("recoveryCodes")[0].GetString();
        var originalIds = await db.MfaRecoveryCodes.Where(item => item.TotpFactorId == factorId).Select(item => item.Id).ToArrayAsync();
        originalIds.Should().HaveCount(settings.NormalizedRecoveryCodeCount);
        using var missingWebAuthn = await dashboard.PostAsJsonAsync(startPath, new { });
        AssertStatus(missingWebAuthn, HttpStatusCode.Forbidden);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var credential = new WebAuthnCredential
        {
            TenantId = user.TenantId,
            ActorUserId = user.Id,
            UserHandle = user.Id.ToByteArray(),
            CredentialId = RandomNumberGenerator.GetBytes(32),
            PublicKey = new CredentialPublicKey(key, COSE.Algorithm.ES256).GetBytes(),
            Kind = WebAuthnCredentialKind.Passkey,
            UserVerificationRequired = true,
            IsBackupEligible = true,
            CreatedAt = clock.UtcNow
        };
        db.WebAuthnCredentials.Add(credential);
        await db.SaveChangesAsync();
        var originalRevision = credential.Revision;
        var proofs = db.StepUpAssertions.Where(item => item.ActorUserId == user.Id && item.Purpose == purpose);

        using var directStart = await direct.PostAsJsonAsync(startPath, new { });
        AssertStatus(directStart, HttpStatusCode.Forbidden);
        using var injectedTarget = await dashboard.PostAsJsonAsync(startPath, new { FactorId = factorId });
        AssertStatus(injectedTarget, HttpStatusCode.BadRequest);
        var expired = await StartRotationAsync();
        clock.UtcNow = expired.ExpiresAt.AddSeconds(1);
        using var expiredSignature = JsonDocument.Parse(BuildSignedAssertionJson(expired.Options, key, credential, 1));
        using var expiredResponse = await dashboard.PostAsJsonAsync(completePath,
            new { CeremonyId = expired.Id, Credential = expiredSignature.RootElement });
        AssertStatus(expiredResponse, HttpStatusCode.Unauthorized);

        var first = await StartRotationAsync();
        var concurrent = await StartRotationAsync();
        using var signed = JsonDocument.Parse(BuildSignedAssertionJson(first.Options, key, credential, 1));
        var request = new { CeremonyId = first.Id, Credential = signed.RootElement };
        using var wrongCookie = await otherCookie.PostAsJsonAsync(completePath, request);
        AssertStatus(wrongCookie, HttpStatusCode.Unauthorized);

        var actors = services.GetRequiredService<IRequestActorAccessor>();
        var previousActor = actors.Current;
        foreach (var (wrongPurpose, wrongTarget) in new[] { ("different-purpose", factorId), (purpose, Guid.NewGuid()) })
        {
            WebAuthnCeremonyStartResult wrong;
            try
            {
                actors.Current = new(user.TenantId, user.Id, user.Username, user.Role, [], [], true,
                    IsInteractiveUser: true, AuthenticationSessionId: $"dashboard:{session:D}");
                wrong = await services.GetRequiredService<IMultiFactorAuthenticationService>().StartWebAuthnAuthenticationAsync(
                    new(wrongPurpose, "TotpFactor", wrongTarget.ToString("D")), default);
            }
            finally
            {
                actors.Current = previousActor;
            }
            using var wrongSignature = JsonDocument.Parse(BuildSignedAssertionJson(wrong.OptionsJson, key, credential, 1));
            using var wrongCeremony = await dashboard.PostAsJsonAsync(completePath,
                new { wrong.CeremonyId, Credential = wrongSignature.RootElement });
            AssertStatus(wrongCeremony, HttpStatusCode.Unauthorized);
            (await db.WebAuthnCeremonies.AsNoTracking().SingleAsync(item => item.Id == wrong.CeremonyId))
                .State.Should().Be(WebAuthnCeremonyState.Pending);
        }

        (await proofs.AnyAsync()).Should().BeFalse();
        (await db.WebAuthnCredentials.AsNoTracking().SingleAsync(item => item.Id == credential.Id)).Revision.Should().Be(originalRevision);
        (await db.MfaRecoveryCodes.CountAsync(item => item.TotpFactorId == factorId && item.UsedAt == null)).Should().Be(originalIds.Length);
        using var rotated = await dashboard.PostAsJsonAsync(completePath, request);
        AssertStatus(rotated, HttpStatusCode.OK);
        Assert.True(rotated.Headers.CacheControl?.NoStore);
        using var rotatedBody = JsonDocument.Parse(await rotated.Content.ReadAsStringAsync());
        rotatedBody.RootElement.EnumerateObject().Select(property => property.Name).Should().Equal("recoveryCodes");
        var replacementCodes = rotatedBody.RootElement.GetProperty("recoveryCodes");
        replacementCodes.GetArrayLength().Should().Be(originalIds.Length);
        (await db.MfaRecoveryCodes.CountAsync(item => originalIds.Contains(item.Id) && item.UsedAt != null)).Should().Be(originalIds.Length);
        var proof = await proofs.AsNoTracking().SingleAsync();
        proof.ResourceId.Should().Be(factorId.ToString("D"));
        proof.AssuranceLevel.Should().Be(AssuranceLevel.Aal3);
        proof.MaxUses.Should().Be(1);
        proof.UsedCount.Should().Be(1);

        using var replay = await dashboard.PostAsJsonAsync(completePath, request);
        AssertStatus(replay, HttpStatusCode.Unauthorized);
        using var staleSignature = JsonDocument.Parse(BuildSignedAssertionJson(concurrent.Options, key, credential, 2));
        using var stale = await dashboard.PostAsJsonAsync(completePath,
            new { CeremonyId = concurrent.Id, Credential = staleSignature.RootElement });
        AssertStatus(stale, HttpStatusCode.Conflict);
        (await proofs.CountAsync()).Should().Be(1);
        (await db.WebAuthnCredentials.AsNoTracking().SingleAsync(item => item.Id == credential.Id)).SignCount.Should().Be(1);
        (await db.MfaRecoveryCodes.CountAsync(item => item.TotpFactorId == factorId && item.UsedAt == null)).Should().Be(originalIds.Length);

        using var oldCode = await dashboard.PostAsJsonAsync(verifyCodePath, VerificationBody(originalCode));
        AssertStatus(oldCode, HttpStatusCode.Unauthorized);
        var replacement = VerificationBody(replacementCodes[0].GetString());
        using var used = await dashboard.PostAsJsonAsync(verifyCodePath, replacement);
        AssertStatus(used, HttpStatusCode.OK);
        using var codeReplay = await dashboard.PostAsJsonAsync(verifyCodePath, replacement);
        AssertStatus(codeReplay, HttpStatusCode.Unauthorized);

        object VerificationBody(string? recoveryCode) => new { RecoveryCode = recoveryCode, Purpose = "test-recovery-code-use" };

        async Task<(Guid Id, string Options, DateTimeOffset ExpiresAt)> StartRotationAsync()
        {
            using var response = await dashboard.PostAsJsonAsync(startPath, new { });
            AssertStatus(response, HttpStatusCode.OK);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            body.RootElement.EnumerateObject().Select(property => property.Name)
                .Should().BeEquivalentTo(["ceremonyId", "options", "expiresAt"]);
            return (body.RootElement.GetProperty("ceremonyId").GetGuid(), body.RootElement.GetProperty("options").GetRawText(),
                body.RootElement.GetProperty("expiresAt").GetDateTimeOffset());
        }
    }

    [DockerRequiredFact]
    public async Task Personal_webauthn_upgrade_requires_fresh_totp_and_completes_in_the_same_dashboard_cookie()
    {
        const string startTotpPath = "/api/step-up/mfa/personal/totp/start";
        const string confirmTotpPath = "/api/step-up/mfa/personal/totp/confirm";
        const string startPasswordPath = "/api/step-up/mfa/personal/webauthn/start";
        const string upgradePath = "/api/step-up/mfa/personal/webauthn/start-with-totp";
        const string completePath = "/api/step-up/mfa/personal/webauthn/complete";
        const string rpId = "example.test";
        const string origin = "https://example.test";
        const WebAuthnCredentialKind kind = WebAuthnCredentialKind.Passkey;
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using var factory = CreatePersonalUpgradeFactory(clock);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var user = await CreateDashboardMemberAsync(services, password);

        var session = Guid.NewGuid();
        using var dashboard = CreateBoundClient(factory, user, session);
        using var otherCookie = CreateBoundClient(factory, user, Guid.NewGuid());
        using var direct = factory.CreateClient();
        using var unsignedUpgrade = await direct.PostAsJsonAsync(upgradePath, new { Code = "123456", Kind = kind });
        AssertStatus(unsignedUpgrade, HttpStatusCode.Forbidden);
        using var malformed = await dashboard.PostAsJsonAsync(upgradePath, new { Code = "１２３４５６", Kind = kind });
        AssertStatus(malformed, HttpStatusCode.BadRequest);
        using var unsupported = await dashboard.PostAsJsonAsync(upgradePath, new { Code = "123456", Kind = WebAuthnCredentialKind.Platform });
        AssertStatus(unsupported, HttpStatusCode.BadRequest);
        using var noTotp = await dashboard.PostAsJsonAsync(upgradePath, new { Code = "123456", Kind = kind });
        AssertStatus(noTotp, HttpStatusCode.Forbidden);

        using var totpSetup = await dashboard.PostAsJsonAsync(startTotpPath, new { Password = password });
        AssertStatus(totpSetup, HttpStatusCode.OK);
        using var setupBody = JsonDocument.Parse(await totpSetup.Content.ReadAsStringAsync());
        var factorId = setupBody.RootElement.GetProperty("factorId").GetGuid();
        var seed = Base32Decode(setupBody.RootElement.GetProperty("secret").GetString()!);
        var periodSeconds = services.GetRequiredService<IOptions<StepUpAuthenticationOptions>>().Value.NormalizedTotpPeriodSeconds;
        try
        {
            var enrollmentCode = CurrentCode();
            using var activate = await dashboard.PostAsJsonAsync(confirmTotpPath, new { FactorId = factorId, Code = enrollmentCode });
            AssertStatus(activate, HttpStatusCode.OK);
            using var passwordOnly = await dashboard.PostAsJsonAsync(startPasswordPath, new { Password = password, Kind = kind });
            AssertStatus(passwordOnly, HttpStatusCode.Forbidden);
            using var usedForEnrollment = await dashboard.PostAsJsonAsync(upgradePath, new { Code = enrollmentCode, Kind = kind });
            AssertStatus(usedForEnrollment, HttpStatusCode.Unauthorized);
            (await db.WebAuthnCeremonies.AnyAsync(item => item.ActorUserId == user.Id)).Should().BeFalse();

            clock.UtcNow = clock.UtcNow.AddSeconds(periodSeconds);
            var freshCode = CurrentCode();
            var incorrectCode = freshCode == "000000" ? "000001" : "000000";
            using var incorrect = await dashboard.PostAsJsonAsync(upgradePath, new { Code = incorrectCode, Kind = kind });
            AssertStatus(incorrect, HttpStatusCode.Unauthorized);
            using var pendingResponse = await dashboard.PostAsJsonAsync(upgradePath, new { Code = freshCode, Kind = kind });
            AssertStatus(pendingResponse, HttpStatusCode.OK);
            using var pendingBody = JsonDocument.Parse(await pendingResponse.Content.ReadAsStringAsync());
            pendingBody.RootElement.EnumerateObject().Select(property => property.Name)
                .Should().BeEquivalentTo(["ceremonyId", "options", "expiresAt"]);
            var ceremonyId = pendingBody.RootElement.GetProperty("ceremonyId").GetGuid();
            var options = pendingBody.RootElement.GetProperty("options").GetRawText();
            var ceremony = await db.WebAuthnCeremonies.AsNoTracking().SingleAsync(item => item.Id == ceremonyId);
            var proof = await db.StepUpAssertions.AsNoTracking().SingleAsync(item => item.Id == ceremony.AuthorizationAssertionId);
            proof.SessionHash.Should().Be(Sha256($"dashboard:{session:D}"));
            proof.Purpose.Should().Be("mfa:webauthn:register");
            proof.ResourceType.Should().Be("User");
            proof.ResourceId.Should().Be(user.Id.ToString("D"));
            proof.AuthenticationMethod.Should().Be(AuthenticationMethod.Totp);
            proof.AssuranceLevel.Should().Be(AssuranceLevel.Aal2);
            proof.MaxUses.Should().Be(1);
            proof.UsedCount.Should().Be(1);

            using var reusedCode = await dashboard.PostAsJsonAsync(upgradePath, new { Code = freshCode, Kind = kind });
            AssertStatus(reusedCode, HttpStatusCode.Unauthorized);
            using var attestation = JsonDocument.Parse(BuildAttestationJson(options, origin, rpId, kind));
            var complete = new { CeremonyId = ceremonyId, Credential = attestation.RootElement };
            using var wrongCookie = await otherCookie.PostAsJsonAsync(completePath, complete);
            AssertStatus(wrongCookie, HttpStatusCode.Unauthorized);
            (await db.WebAuthnCredentials.AnyAsync(item => item.ActorUserId == user.Id)).Should().BeFalse();
            using var completed = await dashboard.PostAsJsonAsync(completePath, complete);
            AssertStatus(completed, HttpStatusCode.OK);
            (await db.WebAuthnCredentials.AsNoTracking().SingleAsync(item => item.ActorUserId == user.Id)).Kind.Should().Be(kind);

            var acceptedCounter = await db.TotpFactors.Where(item => item.Id == factorId).Select(item => item.LastAcceptedCounter).SingleAsync();
            clock.UtcNow = clock.UtcNow.AddSeconds(periodSeconds);
            using var strongerRequired = await dashboard.PostAsJsonAsync(upgradePath, new { Code = CurrentCode(), Kind = kind });
            AssertStatus(strongerRequired, HttpStatusCode.Forbidden);
            (await db.TotpFactors.Where(item => item.Id == factorId).Select(item => item.LastAcceptedCounter).SingleAsync()).Should().Be(acceptedCounter);
            (await db.WebAuthnCeremonies.CountAsync(item => item.ActorUserId == user.Id)).Should().Be(1);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }

        string CurrentCode() => ComputeTotp(seed, clock.UtcNow.ToUnixTimeSeconds() / periodSeconds);
    }

    [DockerRequiredFact]
    public async Task Totp_failure_window_is_shared_between_generic_verification_and_personal_webauthn_upgrade()
    {
        const string verifyPath = "/api/step-up/totp/verify";
        const string upgradePath = "/api/step-up/mfa/personal/webauthn/start-with-totp";
        const string purpose = "mfa:webauthn:register";
        const WebAuthnCredentialKind kind = WebAuthnCredentialKind.Passkey;
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using var factory = CreatePersonalUpgradeFactory(clock, options =>
        {
            options.FailureWindowMinutes = 1;
            options.MaxFailuresPerWindow = 3;
        });
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var user = await CreateDashboardMemberAsync(services, password);
        using var generic = CreateBoundClient(factory, user, Guid.NewGuid());
        using var personal = CreateBoundClient(factory, user, Guid.NewGuid());
        var options = services.GetRequiredService<IOptions<StepUpAuthenticationOptions>>().Value;

        using var setup = await personal.PostAsJsonAsync("/api/step-up/mfa/personal/totp/start", new { Password = password });
        AssertStatus(setup, HttpStatusCode.OK);
        using var setupBody = JsonDocument.Parse(await setup.Content.ReadAsStringAsync());
        var factorId = setupBody.RootElement.GetProperty("factorId").GetGuid();
        var seed = Base32Decode(setupBody.RootElement.GetProperty("secret").GetString()!);
        try
        {
            using var activated = await personal.PostAsJsonAsync("/api/step-up/mfa/personal/totp/confirm",
                new { FactorId = factorId, Code = CurrentCode() });
            AssertStatus(activated, HttpStatusCode.OK);
            clock.UtcNow = clock.UtcNow.AddSeconds(options.NormalizedTotpPeriodSeconds);
            var validCode = CurrentCode();
            var incorrectCode = validCode == "000000" ? "000001" : "000000";
            var assertions = db.StepUpAssertions.AsNoTracking().Where(item => item.ActorUserId == user.Id);
            var factor = db.TotpFactors.AsNoTracking().Where(item => item.Id == factorId);
            var initialAssertionCount = await assertions.CountAsync();
            var activatedCounter = await factor.Select(item => item.LastAcceptedCounter).SingleAsync();

            using var firstFailure = await generic.PostAsJsonAsync(verifyPath, VerificationBody(incorrectCode));
            AssertStatus(firstFailure, HttpStatusCode.Unauthorized);
            using var secondFailure = await personal.PostAsJsonAsync(upgradePath, new { Code = incorrectCode, Kind = kind });
            AssertStatus(secondFailure, HttpStatusCode.Unauthorized);
            using var thirdFailure = await generic.PostAsJsonAsync(verifyPath, VerificationBody(incorrectCode));
            AssertStatus(thirdFailure, HttpStatusCode.Unauthorized);
            (await db.MfaSecurityEvents.CountAsync(item => item.ActorUserId == user.Id &&
                item.Action == MfaSecurityAction.TotpReplayRejected && !item.Succeeded)).Should().Be(3);

            using var blockedUpgrade = await personal.PostAsJsonAsync(upgradePath, new { Code = validCode, Kind = kind });
            AssertStatus(blockedUpgrade, HttpStatusCode.Unauthorized);
            using var blockedGeneric = await generic.PostAsJsonAsync(verifyPath, VerificationBody(validCode));
            AssertStatus(blockedGeneric, HttpStatusCode.Unauthorized);
            (await assertions.CountAsync()).Should().Be(initialAssertionCount);
            (await factor.Select(item => item.LastAcceptedCounter).SingleAsync()).Should().Be(activatedCounter);
            (await db.WebAuthnCeremonies.AnyAsync(item => item.ActorUserId == user.Id)).Should().BeFalse();

            clock.UtcNow = clock.UtcNow.Add(options.NormalizedFailureWindow).AddSeconds(1);
            using var recoveredGeneric = await generic.PostAsJsonAsync(verifyPath, VerificationBody(CurrentCode()));
            AssertStatus(recoveredGeneric, HttpStatusCode.OK);
            (await assertions.CountAsync()).Should().Be(initialAssertionCount + 1);

            clock.UtcNow = clock.UtcNow.AddSeconds(options.NormalizedTotpPeriodSeconds);
            using var recoveredUpgrade = await personal.PostAsJsonAsync(upgradePath, new { Code = CurrentCode(), Kind = kind });
            AssertStatus(recoveredUpgrade, HttpStatusCode.OK);
            (await assertions.CountAsync()).Should().Be(initialAssertionCount + 2);
            (await db.WebAuthnCeremonies.CountAsync(item => item.ActorUserId == user.Id)).Should().Be(1);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }

        string CurrentCode() => ComputeTotp(seed, clock.UtcNow.ToUnixTimeSeconds() / options.NormalizedTotpPeriodSeconds);

        object VerificationBody(string code) => new { Code = code, Purpose = purpose, ResourceType = "User", ResourceId = user.Id.ToString("D") };
    }

    [DockerRequiredTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Factor_removal_rejects_invalid_reasons_without_consuming_the_same_session_proof(bool totp)
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using var factory = CreatePersonalUpgradeFactory(clock);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var user = await CreateDashboardMemberAsync(services, password);
        var cookie = Guid.NewGuid();
        var authenticatedToken = await services.GetRequiredService<ITenantSecurityService>()
            .AuthenticateTokenAsync(MemoryApplicationFactory.TestBootstrapToken, string.Empty, string.Empty, default);
        authenticatedToken.Succeeded.Should().BeTrue();
        authenticatedToken.ApiTokenId.Should().NotBeNull();
        // The generic removal routes retain the bearer session on authorized act-as requests.
        var actor = new ContextHubRequestActor(user.TenantId, user.Id, user.Username, user.Role,
            authenticatedToken.Scopes ?? [], authenticatedToken.AllowedProjectIds ?? [], IsAuthenticated: true,
            IsInteractiveUser: true, AuthenticationSessionId: authenticatedToken.ApiTokenId!.Value.ToString("D"));
        services.GetRequiredService<IRequestActorAccessor>().Current = actor;
        var mfa = services.GetRequiredService<IMultiFactorAuthenticationService>();
        var requiredAssurance = totp ? AssuranceLevel.Aal2 : AssuranceLevel.Aal3;
        Guid factorId;
        if (totp)
        {
            var enrollmentAssertion = await services.GetRequiredService<IStepUpAuthenticationService>()
                .CreatePasswordAssertionAsync(new(password, "mfa:totp:enroll", "User", user.Id.ToString("D")), default);
            var enrollment = await mfa.StartTotpEnrollmentAsync(new(
                new(enrollmentAssertion.AssertionId, enrollmentAssertion.Nonce, enrollmentAssertion.Revision)), default);
            factorId = enrollment.FactorId;
            var seed = Base32Decode(enrollment.Secret);
            try
            {
                var period = services.GetRequiredService<IOptions<StepUpAuthenticationOptions>>().Value.NormalizedTotpPeriodSeconds;
                var code = ComputeTotp(seed, clock.UtcNow.ToUnixTimeSeconds() / period);
                await mfa.ConfirmTotpEnrollmentAsync(new(factorId, code, "fixture-enrollment"), default);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(seed);
            }
        }
        else
        {
            var credential = new WebAuthnCredential
            {
                TenantId = user.TenantId,
                ActorUserId = user.Id,
                UserHandle = user.Id.ToByteArray(),
                CredentialId = RandomNumberGenerator.GetBytes(32),
                PublicKey = RandomNumberGenerator.GetBytes(32),
                Kind = WebAuthnCredentialKind.Passkey,
                CreatedAt = clock.UtcNow,
                LastUsedAt = clock.UtcNow
            };
            db.WebAuthnCredentials.Add(credential);
            await db.SaveChangesAsync();
            factorId = credential.Id;
        }

        var kind = totp ? "totp" : "webauthn";
        var assertion = await services.GetRequiredService<IStepUpAssertionIssuer>()
            .IssueFactorAssertionAsync(totp ? AuthenticationMethod.Totp : AuthenticationMethod.Passkey,
                $"mfa:{kind}:remove", totp ? "TotpFactor" : "WebAuthnCredential", factorId.ToString("D"), 1, clock.UtcNow, default);
        assertion.AssuranceLevel.Should().Be(requiredAssurance);
        var proof = new StepUpProof(assertion.AssertionId, assertion.Nonce, assertion.Revision);
        var path = $"/api/step-up/{kind}/{factorId:D}/remove";
        var assertions = db.StepUpAssertions.AsNoTracking().Where(item => item.Id == proof.AssertionId);
        var authority = db.MfaAuthorityStates.AsNoTracking().Where(item => item.TenantId == user.TenantId && item.ActorUserId == user.Id);
        var events = db.MfaSecurityEvents.AsNoTracking().Where(item => item.TenantId == user.TenantId && item.ActorUserId == user.Id);
        var originalFactor = await ReadFactorAsync();
        var originalAuthority = await authority.SingleAsync();
        var originalEvents = await events.CountAsync();

        using var dashboard = CreateBoundClient(factory, user, cookie);
        using var serviceActor = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;
        var blank = new { StepUp = proof, Reason = "  \t  " };
        using var forbidden = await serviceActor.PostAsJsonAsync(path, blank);
        AssertStatus(forbidden, HttpStatusCode.Forbidden);
        using var unsigned = await anonymous.PostAsJsonAsync(path, blank);
        AssertStatus(unsigned, HttpStatusCode.Unauthorized);

        object[] invalidBodies = [new { StepUp = proof }, blank, new { StepUp = proof, Reason = $"  {new string('x', 501)}  " }];
        foreach (var body in invalidBodies)
        {
            using var invalid = await dashboard.PostAsJsonAsync(path, body);
            AssertStatus(invalid, HttpStatusCode.BadRequest);
            var error = await invalid.Content.ReadFromJsonAsync<JsonElement>();
            error.EnumerateObject().Select(property => property.Name).Should().Equal("code");
            error.GetProperty("code").GetString().Should().Be("InvalidMfaFactorRemovalReason");
        }

        var reason = new string('a', 500);
        using var unapproved = await dashboard.PostAsJsonAsync(path, new { Reason = reason, ExternalApprovalReference = "unverified-fixture-approval" });
        AssertStatus(unapproved, HttpStatusCode.OK);
        (await unapproved.Content.ReadFromJsonAsync<FactorMutationResult>()).Should().Be(
            new FactorMutationResult(false, StepUpRequirementOutcome.RequiresExternalApproval, requiredAssurance, "ExternalRecoveryApprovalRequired"));

        (await ReadFactorAsync()).Should().Be(originalFactor);
        (await authority.SingleAsync()).Should().BeEquivalentTo(originalAuthority);
        (await events.CountAsync()).Should().Be(originalEvents);
        (await assertions.SingleAsync()).UsedCount.Should().Be(0);
        (await assertions.SingleAsync()).Revision.Should().Be(proof.ExpectedRevision);

        var valid = new { StepUp = proof, Reason = $"  {reason}  " };
        using var removed = await dashboard.PostAsJsonAsync(path, valid);
        AssertStatus(removed, HttpStatusCode.OK);
        (await removed.Content.ReadFromJsonAsync<FactorMutationResult>()).Should().Be(
            new FactorMutationResult(true, StepUpRequirementOutcome.Allowed, requiredAssurance, "FactorRemoved"));
        using var replay = await dashboard.PostAsJsonAsync(path, valid);
        AssertStatus(replay, HttpStatusCode.OK);
        (await replay.Content.ReadFromJsonAsync<FactorMutationResult>()).Should().Be(
            new FactorMutationResult(false, StepUpRequirementOutcome.RequiresExternalApproval, requiredAssurance, "ExternalRecoveryApprovalRequired"));

        var currentFactor = await ReadFactorAsync();
        currentFactor.State.Should().Be(MfaFactorState.Removed);
        currentFactor.Revision.Should().Be(originalFactor.Revision + 1);
        (await authority.SingleAsync()).Revision.Should().Be(originalAuthority.Revision + 1);
        (await assertions.SingleAsync()).UsedCount.Should().Be(1);
        (await events.CountAsync()).Should().Be(originalEvents + 1);
        var audit = await events.SingleAsync(item => item.FactorId == factorId && item.Action == MfaSecurityAction.FactorRemoved);
        audit.ReasonCode.Should().Be(reason);

        async Task<(MfaFactorState State, long Revision, DateTimeOffset? RemovedAt)> ReadFactorAsync()
        {
            var state = totp
                ? await db.TotpFactors.AsNoTracking().Where(item => item.Id == factorId)
                    .Select(item => new { item.State, item.Revision, item.RemovedAt }).SingleAsync()
                : await db.WebAuthnCredentials.AsNoTracking().Where(item => item.Id == factorId)
                    .Select(item => new { item.State, item.Revision, item.RemovedAt }).SingleAsync();
            return (state.State, state.Revision, state.RemovedAt);
        }
    }

    [DockerRequiredFact]
    public async Task WebAuthn_removal_consumes_the_callers_http_ceremony_proof_once_and_audits_the_factor()
    {
        const string purpose = "mfa:webauthn:remove";
        const string resourceType = "WebAuthnCredential";
        const string reason = "Retiring this passkey";
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using var factory = CreatePersonalUpgradeFactory(clock);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var owner = await CreateDashboardMemberAsync(services, password);
        var otherUser = await CreateDashboardMemberAsync(services, password);
        using var dashboard = CreateBoundClient(factory, owner, Guid.NewGuid());
        using var otherDashboard = CreateBoundClient(factory, otherUser, Guid.NewGuid());
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var credential = new WebAuthnCredential
        {
            TenantId = owner.TenantId,
            ActorUserId = owner.Id,
            UserHandle = owner.Id.ToByteArray(),
            CredentialId = RandomNumberGenerator.GetBytes(32),
            PublicKey = new CredentialPublicKey(key, COSE.Algorithm.ES256).GetBytes(),
            Kind = WebAuthnCredentialKind.Passkey,
            UserVerificationRequired = true,
            IsBackupEligible = true,
            CreatedAt = clock.UtcNow
        };
        db.WebAuthnCredentials.Add(credential);
        await db.SaveChangesAsync();
        var originalRevision = credential.Revision;
        var resourceId = credential.Id.ToString("D");
        var path = $"/api/step-up/webauthn/{resourceId}/remove";
        var storedCredential = db.WebAuthnCredentials.AsNoTracking().Where(item => item.Id == credential.Id);
        var removalEvents = db.MfaSecurityEvents.AsNoTracking()
            .Where(item => item.FactorId == credential.Id && item.Action == MfaSecurityAction.FactorRemoved);

        using var optionsResponse = await dashboard.PostAsJsonAsync("/api/step-up/webauthn/authentication/options",
            new { Purpose = purpose, ResourceType = resourceType, ResourceId = resourceId });
        optionsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var options = JsonDocument.Parse(await optionsResponse.Content.ReadAsStringAsync());
        var ceremonyId = options.RootElement.GetProperty("ceremonyId").GetGuid();
        using var signed = JsonDocument.Parse(BuildSignedAssertionJson(options.RootElement.GetProperty("options").GetRawText(), key, credential, 1));
        using var completion = await dashboard.PostAsJsonAsync("/api/step-up/webauthn/authentication/complete",
            new { CeremonyId = ceremonyId, Credential = signed.RootElement, MaxUses = 1 });
        completion.StatusCode.Should().Be(HttpStatusCode.OK);
        var assertion = (await completion.Content.ReadFromJsonAsync<StepUpAssertionResult>())!;
        assertion.AssuranceLevel.Should().Be(AssuranceLevel.Aal3);
        assertion.Purpose.Should().Be(purpose);
        assertion.ResourceType.Should().Be(resourceType);
        assertion.ResourceId.Should().Be(resourceId);

        var removal = new { StepUp = new StepUpProof(assertion.AssertionId, assertion.Nonce, assertion.Revision), Reason = reason };
        var denied = new FactorMutationResult(false, StepUpRequirementOutcome.RequiresExternalApproval, AssuranceLevel.Aal3, "ExternalRecoveryApprovalRequired");
        using var foreign = await otherDashboard.PostAsJsonAsync(path, removal);
        foreign.StatusCode.Should().Be(HttpStatusCode.OK);
        (await foreign.Content.ReadFromJsonAsync<FactorMutationResult>()).Should().Be(denied);
        var stillActive = await storedCredential.SingleAsync();
        stillActive.State.Should().Be(MfaFactorState.Active);
        stillActive.Revision.Should().Be(originalRevision + 1);
        (await removalEvents.AnyAsync()).Should().BeFalse();

        using var completed = await dashboard.PostAsJsonAsync(path, removal);
        completed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await completed.Content.ReadFromJsonAsync<FactorMutationResult>()).Should().Be(
            new FactorMutationResult(true, StepUpRequirementOutcome.Allowed, AssuranceLevel.Aal3, "FactorRemoved"));
        using var replayed = await dashboard.PostAsJsonAsync(path, removal);
        replayed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await replayed.Content.ReadFromJsonAsync<FactorMutationResult>()).Should().Be(denied);

        var removed = await storedCredential.SingleAsync();
        removed.State.Should().Be(MfaFactorState.Removed);
        removed.Revision.Should().Be(originalRevision + 2);
        removed.RemovedAt.Should().NotBeNull();
        var audit = await removalEvents.SingleAsync();
        audit.TenantId.Should().Be(owner.TenantId);
        audit.ActorUserId.Should().Be(owner.Id);
        audit.Purpose.Should().Be(purpose);
        audit.Succeeded.Should().BeTrue();
        audit.ReasonCode.Should().Be(reason);
    }

    private WebApplicationFactory<Program> CreatePersonalUpgradeFactory(MutableClock clock, Action<StepUpAuthenticationOptions>? configure = null)
        => environment.GetFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = MemoryApplicationFactory.TestBootstrapToken }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IClock>();
                services.AddSingleton<IClock>(clock);
                services.RemoveAll<ISecretEnvelopeKeyAuthority>();
                services.AddSingleton<ISecretEnvelopeKeyAuthority>(new TestKeyAuthority());
                services.PostConfigure<StepUpAuthenticationOptions>(options =>
                {
                    options.WebAuthnRpId = "example.test";
                    options.WebAuthnOrigins = ["https://example.test"];
                    options.TotpAllowedDriftSteps = 0;
                    configure?.Invoke(options);
                });
            });
        });

    private static Task<TenantUser> CreateDashboardMemberAsync(IServiceProvider services, string password)
        => CreateDashboardUserAsync(services, password, TenantUserRole.Member);

    private static async Task<TenantUser> CreateDashboardUserAsync(IServiceProvider services, string password, TenantUserRole role)
    {
        var db = services.GetRequiredService<MemoryDbContext>();
        var tenant = await db.Tenants.SingleAsync(item => item.Slug == "contract-tests");
        var actor = await CreateActorAsync(db, tenant);
        var user = await db.TenantUsers.SingleAsync(item => item.Id == actor.UserId);
        user.Role = role;
        user.PasswordHash = services.GetRequiredService<IPasswordHasher<object>>().HashPassword(new object(), password);
        await db.SaveChangesAsync();
        return user;
    }

    private static HttpClient CreateBoundClient(WebApplicationFactory<Program> factory, TenantUser user, Guid cookie)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-TenantId", user.TenantId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-UserId", user.Id.ToString("D"));
        client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-Dashboard-Session-Id", cookie.ToString("D"));
        return client;
    }

    private static void AssertStatus(HttpResponseMessage response, HttpStatusCode expected)
    {
        response.StatusCode.Should().Be(expected);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [DockerRequiredTheory]
    [InlineData(WebAuthnCredentialKind.Passkey, ResidentKeyRequirement.Required)]
    [InlineData(WebAuthnCredentialKind.RoamingSecurityKey, ResidentKeyRequirement.Discouraged)]
    public async Task Personal_webauthn_registration_verifies_credential_and_requires_the_original_dashboard_cookie(
        WebAuthnCredentialKind kind, ResidentKeyRequirement residentKey)
    {
        const string startPath = "/api/step-up/mfa/personal/webauthn/start";
        const string completePath = "/api/step-up/mfa/personal/webauthn/complete";
        const string rpId = "example.test";
        const string origin = "https://example.test";
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        using var factory = environment.GetFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = MemoryApplicationFactory.TestBootstrapToken }));
            builder.ConfigureServices(services => services.PostConfigure<StepUpAuthenticationOptions>(options =>
            {
                options.WebAuthnRpId = rpId;
                options.WebAuthnOrigins = [origin];
                options.AssertionTtlMinutes = 2;
                options.WebAuthnChallengeMinutes = 5;
            }));
        });
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var tenant = await db.Tenants.SingleAsync(item => item.Slug == "contract-tests");
        var actor = await CreateActorAsync(db, tenant);
        var user = await db.TenantUsers.SingleAsync(item => item.Id == actor.UserId);
        user.Role = TenantUserRole.Member;
        user.PasswordHash = services.GetRequiredService<IPasswordHasher<object>>().HashPassword(new object(), password);
        await db.SaveChangesAsync();

        var session = Guid.NewGuid();
        using var dashboard = CreateBoundClient(session);
        using var otherCookie = CreateBoundClient(Guid.NewGuid());
        using var direct = factory.CreateClient();
        var start = new { Password = password, Kind = kind };
        using var directStart = await direct.PostAsJsonAsync(startPath, start);
        AssertStatus(directStart, HttpStatusCode.Forbidden);
        using var unsupported = await dashboard.PostAsJsonAsync(startPath, start with { Kind = WebAuthnCredentialKind.Platform });
        AssertStatus(unsupported, HttpStatusCode.BadRequest);
        using var oversizedPassword = await dashboard.PostAsJsonAsync(startPath, start with { Password = new string('x', 1025) });
        AssertStatus(oversizedPassword, HttpStatusCode.BadRequest);
        using var incorrect = await dashboard.PostAsJsonAsync(startPath, start with { Password = password + "x" });
        AssertStatus(incorrect, HttpStatusCode.Unauthorized);
        (await db.WebAuthnCeremonies.AnyAsync(ceremony => ceremony.ActorUserId == user.Id)).Should().BeFalse();

        using var pending = await dashboard.PostAsJsonAsync(startPath, start);
        AssertStatus(pending, HttpStatusCode.OK);
        using var pendingBody = JsonDocument.Parse(await pending.Content.ReadAsStringAsync());
        pendingBody.RootElement.EnumerateObject().Select(property => property.Name)
            .Should().BeEquivalentTo(["ceremonyId", "options", "expiresAt"]);
        var ceremonyId = pendingBody.RootElement.GetProperty("ceremonyId").GetGuid();
        var optionsJson = pendingBody.RootElement.GetProperty("options").GetRawText();
        var selection = CredentialCreateOptions.FromJson(optionsJson).AuthenticatorSelection;
        selection.ResidentKey.Should().Be(residentKey);
        selection.UserVerification.Should().Be(UserVerificationRequirement.Required);
        if (kind == WebAuthnCredentialKind.RoamingSecurityKey)
            selection.AuthenticatorAttachment.Should().Be(AuthenticatorAttachment.CrossPlatform);

        var ceremony = await db.WebAuthnCeremonies.AsNoTracking().SingleAsync(item => item.Id == ceremonyId);
        var assertion = await db.StepUpAssertions.AsNoTracking().SingleAsync(item => item.Id == ceremony.AuthorizationAssertionId);
        ceremony.SessionHash.Should().Be(Sha256($"dashboard:{session:D}"));
        assertion.SessionHash.Should().Be(ceremony.SessionHash);
        assertion.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);
        assertion.UsedCount.Should().Be(1);
        assertion.ExpiresAt.Should().BeBefore(ceremony.ExpiresAt);
        pendingBody.RootElement.GetProperty("expiresAt").GetDateTimeOffset().Should()
            .BeCloseTo(assertion.ExpiresAt, TimeSpan.FromMilliseconds(1));

        using var credential = JsonDocument.Parse(BuildAttestationJson(optionsJson, origin, rpId, kind));
        var complete = new { CeremonyId = ceremonyId, Credential = credential.RootElement };
        using var oversized = await dashboard.PostAsJsonAsync(completePath,
            new { CeremonyId = ceremonyId, Credential = new { Padding = new string('x', 64 * 1024) } });
        AssertStatus(oversized, HttpStatusCode.BadRequest);
        using var invalidCookie = await otherCookie.PostAsJsonAsync(completePath, complete);
        AssertStatus(invalidCookie, HttpStatusCode.Unauthorized);
        (await db.WebAuthnCeremonies.AsNoTracking().SingleAsync(item => item.Id == ceremonyId)).State
            .Should().Be(WebAuthnCeremonyState.Pending);
        (await db.WebAuthnCredentials.AnyAsync(item => item.ActorUserId == user.Id)).Should().BeFalse();

        using var completed = await dashboard.PostAsJsonAsync(completePath, complete);
        AssertStatus(completed, HttpStatusCode.OK);
        using var completedBody = JsonDocument.Parse(await completed.Content.ReadAsStringAsync());
        completedBody.RootElement.EnumerateObject().Select(property => property.Name).Should().Equal("registered");
        completedBody.RootElement.GetProperty("registered").GetBoolean().Should().BeTrue();
        (await db.WebAuthnCeremonies.AsNoTracking().SingleAsync(item => item.Id == ceremonyId)).State
            .Should().Be(WebAuthnCeremonyState.Used);
        var saved = await db.WebAuthnCredentials.AsNoTracking().SingleAsync(item => item.ActorUserId == user.Id);
        saved.Kind.Should().Be(kind);
        saved.UserVerificationRequired.Should().BeTrue();
        using var reuse = await dashboard.PostAsJsonAsync(completePath, complete);
        AssertStatus(reuse, HttpStatusCode.Unauthorized);
        using var noPasswordOnlyBypass = await dashboard.PostAsJsonAsync(startPath, start);
        AssertStatus(noPasswordOnlyBypass, HttpStatusCode.Forbidden);
        (await db.WebAuthnCeremonies.CountAsync(item => item.ActorUserId == user.Id)).Should().Be(1);
        (await db.WebAuthnCredentials.CountAsync(item => item.ActorUserId == user.Id)).Should().Be(1);

        HttpClient CreateBoundClient(Guid cookie)
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-TenantId", tenant.Id.ToString("D"));
            client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-UserId", user.Id.ToString("D"));
            client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-Dashboard-Session-Id", cookie.ToString("D"));
            return client;
        }

        static void AssertStatus(HttpResponseMessage response, HttpStatusCode expected)
        {
            response.StatusCode.Should().Be(expected);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
        }
    }

    [DockerRequiredFact]
    public async Task Personal_totp_enrollment_requires_trusted_dashboard_and_the_original_cookie_session()
    {
        const string startPath = "/api/step-up/mfa/personal/totp/start";
        const string confirmPath = "/api/step-up/mfa/personal/totp/confirm";
        var localPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        using var factory = environment.GetFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = MemoryApplicationFactory.TestBootstrapToken }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISecretEnvelopeKeyAuthority>();
                services.AddSingleton<ISecretEnvelopeKeyAuthority>(new TestKeyAuthority());
                services.PostConfigure<StepUpAuthenticationOptions>(options =>
                {
                    options.AssertionTtlMinutes = 5;
                    options.TotpEnrollmentMinutes = 10;
                });
            });
        });
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var tenant = await db.Tenants.SingleAsync(item => item.Slug == "contract-tests");
        var actor = await CreateActorAsync(db, tenant);
        var user = await db.TenantUsers.SingleAsync(item => item.Id == actor.UserId);
        var passwordHasher = services.GetRequiredService<IPasswordHasher<object>>();
        user.Role = TenantUserRole.Member;
        user.PasswordHash = passwordHasher.HashPassword(new object(), localPassword);
        await db.SaveChangesAsync();

        var delegationActor = await CreateActorAsync(db, tenant);
        var genericToken = await services.GetRequiredService<ITenantSecurityService>().CreateTokenAsync(
            new(tenant.Id, delegationActor.UserId!.Value, "Synthetic TOTP delegation token",
                Scopes: [SecurityScopes.DashboardActAs], AllowedProjectIds: [ProjectContext.AllProjectIdsSentinel]), default);
        var originalSession = Guid.NewGuid();
        using var dashboard = CreateDelegatedClient(originalSession);
        using var otherCookie = CreateDelegatedClient(Guid.NewGuid());
        using var noCookie = CreateDelegatedClient(null);
        using var generic = CreateDelegatedClient(originalSession, genericToken.PlainToken);
        using var legacy = CreateDelegatedClient(null, genericToken.PlainToken);
        using var directToken = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;

        var start = new { Password = localPassword };
        foreach (var client in new[] { directToken, noCookie, generic, legacy })
        {
            using var forbidden = await client.PostAsJsonAsync(startPath, start);
            AssertStatus(forbidden, HttpStatusCode.Forbidden);
        }
        using var unsigned = await anonymous.PostAsJsonAsync(startPath, start);
        AssertStatus(unsigned, HttpStatusCode.Unauthorized);
        using var invalidPassword = await dashboard.PostAsJsonAsync(startPath, new { Password = localPassword + "x" });
        AssertStatus(invalidPassword, HttpStatusCode.Unauthorized);
        (await db.TotpFactors.AnyAsync(factor => factor.ActorUserId == user.Id)).Should().BeFalse();

        using var legacyPasswordProof = await legacy.PostAsJsonAsync("/api/step-up/password", new
        {
            Password = localPassword,
            Purpose = "mfa:totp:enroll",
            ResourceType = "User",
            ResourceId = user.Id.ToString("D"),
            MaxUses = 1
        });
        AssertStatus(legacyPasswordProof, HttpStatusCode.OK);
        var legacyAssertion = (await legacyPasswordProof.Content.ReadFromJsonAsync<StepUpAssertionResult>())!;
        legacyAssertion.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);

        using var pendingResponse = await dashboard.PostAsJsonAsync(startPath, start);
        AssertStatus(pendingResponse, HttpStatusCode.OK);
        using var pendingBody = JsonDocument.Parse(await pendingResponse.Content.ReadAsStringAsync());
        pendingBody.RootElement.EnumerateObject().Select(property => property.Name)
            .Should().BeEquivalentTo(["factorId", "secret", "expiresAt"]);
        var factorId = pendingBody.RootElement.GetProperty("factorId").GetGuid();
        var seed = Base32Decode(pendingBody.RootElement.GetProperty("secret").GetString()!);
        var pending = await db.TotpFactors.AsNoTracking().SingleAsync(factor => factor.Id == factorId);
        var proof = await db.StepUpAssertions.AsNoTracking().SingleAsync(assertion => assertion.Id == pending.AuthorizationAssertionId);
        proof.SessionHash.Should().Be(Sha256($"dashboard:{originalSession:D}"));
        proof.AssuranceLevel.Should().Be(AssuranceLevel.Aal1);
        proof.UsedCount.Should().Be(1);
        proof.ExpiresAt.Should().BeBefore(pending.ExpiresAt);
        pendingBody.RootElement.GetProperty("expiresAt").GetDateTimeOffset().Should().BeCloseTo(proof.ExpiresAt, TimeSpan.FromMilliseconds(1));

        var clock = services.GetRequiredService<IClock>();
        var options = services.GetRequiredService<IOptions<StepUpAuthenticationOptions>>().Value;
        try
        {
            using var badShape = await dashboard.PostAsJsonAsync(confirmPath, new { FactorId = factorId, Code = "invalid" });
            AssertStatus(badShape, HttpStatusCode.BadRequest);
            using var genericConfirmation = await generic.PostAsJsonAsync(confirmPath, CurrentCode());
            AssertStatus(genericConfirmation, HttpStatusCode.Forbidden);
            using var otherConfirmation = await otherCookie.PostAsJsonAsync(confirmPath, CurrentCode());
            AssertStatus(otherConfirmation, HttpStatusCode.Conflict);
            (await db.TotpFactors.AsNoTracking().SingleAsync(factor => factor.Id == factorId)).State.Should().Be(MfaFactorState.Pending);
            (await db.MfaRecoveryCodes.CountAsync(code => code.TotpFactorId == factorId)).Should().Be(0);

            using var confirmation = await dashboard.PostAsJsonAsync(confirmPath, CurrentCode());
            AssertStatus(confirmation, HttpStatusCode.OK);
            using var confirmedBody = JsonDocument.Parse(await confirmation.Content.ReadAsStringAsync());
            confirmedBody.RootElement.EnumerateObject().Select(property => property.Name).Should().Equal("recoveryCodes");
            confirmedBody.RootElement.GetProperty("recoveryCodes").GetArrayLength().Should().Be(options.NormalizedRecoveryCodeCount);
            (await db.TotpFactors.AsNoTracking().SingleAsync(factor => factor.Id == factorId)).State.Should().Be(MfaFactorState.Active);
            (await db.MfaRecoveryCodes.CountAsync(code => code.TotpFactorId == factorId)).Should().Be(options.NormalizedRecoveryCodeCount);
            using var replay = await dashboard.PostAsJsonAsync(confirmPath, CurrentCode());
            AssertStatus(replay, HttpStatusCode.Unauthorized);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }

        using var passwordCannotReplaceActiveFactor = await dashboard.PostAsJsonAsync(startPath, start);
        AssertStatus(passwordCannotReplaceActiveFactor, HttpStatusCode.Forbidden);
        (await db.TotpFactors.CountAsync(factor => factor.ActorUserId == user.Id)).Should().Be(1);

        var passkeyActor = await CreateActorAsync(db, tenant);
        var passkeyUser = await db.TenantUsers.SingleAsync(item => item.Id == passkeyActor.UserId);
        passkeyUser.PasswordHash = passwordHasher.HashPassword(new object(), localPassword);
        db.WebAuthnCredentials.Add(new WebAuthnCredential
        {
            TenantId = tenant.Id,
            ActorUserId = passkeyUser.Id,
            UserHandle = passkeyUser.Id.ToByteArray(),
            CredentialId = RandomNumberGenerator.GetBytes(32),
            PublicKey = RandomNumberGenerator.GetBytes(32),
            Kind = WebAuthnCredentialKind.Passkey,
            State = MfaFactorState.Active,
            CreatedAt = clock.UtcNow
        });
        await db.SaveChangesAsync();
        using var passkeyCookie = CreateDelegatedClient(Guid.NewGuid(), account: passkeyUser);
        using var passwordCannotBypassPasskey = await passkeyCookie.PostAsJsonAsync(startPath, start);
        AssertStatus(passwordCannotBypassPasskey, HttpStatusCode.Forbidden);
        (await db.TotpFactors.AnyAsync(factor => factor.ActorUserId == passkeyUser.Id)).Should().BeFalse();

        object CurrentCode() => new { FactorId = factorId, Code = ComputeTotp(seed, clock.UtcNow.ToUnixTimeSeconds() / options.NormalizedTotpPeriodSeconds) };

        HttpClient CreateDelegatedClient(Guid? cookieSession, string? bearer = null, TenantUser? account = null)
        {
            var client = factory.CreateClient();
            var target = account ?? user;
            if (bearer is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-TenantId", target.TenantId.ToString("D"));
            client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-UserId", target.Id.ToString("D"));
            if (cookieSession.HasValue)
                client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-Dashboard-Session-Id", cookieSession.Value.ToString("D"));
            return client;
        }

        static void AssertStatus(HttpResponseMessage response, HttpStatusCode expected)
        {
            response.StatusCode.Should().Be(expected);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
        }
    }

    [DockerRequiredFact]
    public async Task Personal_status_returns_only_active_factors_for_the_current_interactive_account()
    {
        const string path = "/api/step-up/mfa/status";
        var factory = environment.GetFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actor = await CreateActorAsync(db);
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        var otherTenant = new Tenant
        {
            Slug = $"mfa-status-{Guid.NewGuid():N}",
            DisplayName = "Synthetic MFA status tenant",
            CreatedAt = clock.UtcNow,
            UpdatedAt = clock.UtcNow
        };
        db.Tenants.Add(otherTenant);
        await db.SaveChangesAsync();
        var otherTenantActor = await CreateActorAsync(db, otherTenant);
        otherTenant.Id.Should().NotBe(actor.TenantId!.Value);
        var peer = new TenantUser
        {
            TenantId = actor.TenantId!.Value,
            Username = $"status-peer-{Guid.NewGuid():N}",
            DisplayName = "Synthetic status peer",
            CreatedAt = clock.UtcNow,
            UpdatedAt = clock.UtcNow
        };
        db.TenantUsers.Add(peer);
        var peerCredential = new WebAuthnCredential
        {
            TenantId = peer.TenantId,
            ActorUserId = peer.Id,
            UserHandle = peer.Id.ToByteArray(),
            CredentialId = RandomNumberGenerator.GetBytes(32),
            PublicKey = RandomNumberGenerator.GetBytes(32),
            Kind = WebAuthnCredentialKind.Passkey,
            CreatedAt = clock.UtcNow,
            LastUsedAt = clock.UtcNow
        };
        db.WebAuthnCredentials.Add(peerCredential);
        await db.SaveChangesAsync();

        var accessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        accessor.Current = actor;
        var service = CreateRealService(scope.ServiceProvider, db, accessor, clock, new TestKeyAuthority(), new FakeWebAuthn());
        var proof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Password, AssuranceLevel.Aal1,
            "mfa:totp:enroll", "User", actor.UserId!.Value.ToString("D"), clock.UtcNow);
        var pending = await service.StartTotpEnrollmentAsync(new TotpEnrollmentStartRequest(proof.Proof), CancellationToken.None);
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var ordinaryToken = await security.CreateTokenAsync(new(actor.TenantId.Value, actor.UserId.Value,
            "Synthetic MFA metadata test", Scopes: [SecurityScopes.MemoryRead], AllowedProjectIds: ["ContextHub"]), CancellationToken.None);

        using var bootstrap = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;
        using var unsigned = await anonymous.GetAsync(path);
        unsigned.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        unsigned.Headers.CacheControl!.NoStore.Should().BeTrue();
        using var serviceAccount = await bootstrap.GetAsync(path);
        serviceAccount.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        serviceAccount.Headers.CacheControl!.NoStore.Should().BeTrue();

        using var ordinary = factory.CreateClient();
        ordinary.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ordinaryToken.PlainToken);
        using var ordinaryResponse = await ordinary.GetAsync(path);
        ordinaryResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var invalidDelegation = await ReadAsAsync(ordinary, peer.TenantId, peer.Id);
        invalidDelegation.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var wrongTenant = await ReadAsAsync(bootstrap, otherTenantActor.TenantId!.Value, peer.Id);
        wrongTenant.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await AssertStatusAsync(actor.TenantId.Value, actor.UserId.Value, totp: false, webAuthn: false);
        var code = ComputeTotp(Base32Decode(pending.Secret), clock.UtcNow.ToUnixTimeSeconds() / 30);
        await service.ConfirmTotpEnrollmentAsync(new TotpEnrollmentConfirmRequest(pending.FactorId, code, "test-status"), CancellationToken.None);
        var securityEvents = await db.MfaSecurityEvents.CountAsync();
        var authorities = await db.MfaAuthorityStates.CountAsync();
        var totpRevision = await db.TotpFactors.Where(x => x.Id == pending.FactorId).Select(x => x.Revision).SingleAsync();

        await AssertStatusAsync(peer.TenantId, peer.Id, totp: false, webAuthn: true);
        await AssertStatusAsync(actor.TenantId.Value, actor.UserId.Value, totp: true, webAuthn: false);
        await AssertStatusAsync(otherTenantActor.TenantId.Value, otherTenantActor.UserId!.Value, totp: false, webAuthn: false);
        (await db.MfaSecurityEvents.CountAsync()).Should().Be(securityEvents);
        (await db.MfaAuthorityStates.CountAsync()).Should().Be(authorities);
        (await db.TotpFactors.Where(x => x.Id == pending.FactorId).Select(x => x.Revision).SingleAsync()).Should().Be(totpRevision);
        (await db.WebAuthnCredentials.Where(x => x.Id == peerCredential.Id).Select(x => x.Revision).SingleAsync()).Should().Be(peerCredential.Revision);

        peer.Status = TenantUserStatus.Disabled;
        await db.SaveChangesAsync();
        using var disabled = await ReadAsAsync(bootstrap, peer.TenantId, peer.Id);
        disabled.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        disabled.Headers.CacheControl!.NoStore.Should().BeTrue();

        async Task AssertStatusAsync(Guid tenantId, Guid userId, bool totp, bool webAuthn)
        {
            using var response = await ReadAsAsync(bootstrap, tenantId, userId);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var status = body.RootElement;
            status.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(new[] { "hasActiveTotp", "hasActiveWebAuthn" });
            status.GetProperty("hasActiveTotp").GetBoolean().Should().Be(totp);
            status.GetProperty("hasActiveWebAuthn").GetBoolean().Should().Be(webAuthn);
        }

        static async Task<HttpResponseMessage> ReadAsAsync(HttpClient client, Guid tenantId, Guid userId)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-ContextHub-Act-As-TenantId", tenantId.ToString("D"));
            request.Headers.Add("X-ContextHub-Act-As-UserId", userId.ToString("D"));
            return await client.SendAsync(request);
        }
    }

    [DockerRequiredTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Completing_one_factor_must_stale_the_opposite_pending_enrollment_without_mutation(bool webAuthnFirst)
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var actor = await CreateActorAsync(db);
        actorAccessor.Current = actor;
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        var keys = new TestKeyAuthority();
        var webAuthn = new FakeWebAuthn { UserHandle = actor.UserId!.Value.ToByteArray() };
        var service = CreateRealService(scope.ServiceProvider, db, actorAccessor, clock, keys, webAuthn);
        var totpProof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Password, AssuranceLevel.Aal1,
            "mfa:totp:enroll", "User", actor.UserId.Value.ToString("D"), clock.UtcNow);
        var webAuthnProof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Password, AssuranceLevel.Aal1,
            "mfa:webauthn:register", "User", actor.UserId.Value.ToString("D"), clock.UtcNow);
        var totp = await service.StartTotpEnrollmentAsync(new TotpEnrollmentStartRequest(totpProof.Proof), CancellationToken.None);
        var registration = await service.StartWebAuthnRegistrationAsync(new WebAuthnRegistrationStartRequest(WebAuthnCredentialKind.Passkey, webAuthnProof.Proof), CancellationToken.None);
        var code = ComputeTotp(Base32Decode(totp.Secret), clock.UtcNow.ToUnixTimeSeconds() / 30);

        if (webAuthnFirst)
        {
            await service.CompleteWebAuthnRegistrationAsync(new WebAuthnRegistrationCompleteRequest(registration.CeremonyId, "{}"), CancellationToken.None);
            var beforeEvents = await db.MfaSecurityEvents.CountAsync();
            var stale = () => service.ConfirmTotpEnrollmentAsync(new TotpEnrollmentConfirmRequest(totp.FactorId, code, "secret:rotate"), CancellationToken.None);
            await stale.Should().ThrowAsync<MfaAuthorityStaleException>();
            db.ChangeTracker.Clear();
            (await db.TotpFactors.SingleAsync(x => x.Id == totp.FactorId)).State.Should().Be(MfaFactorState.Pending);
            (await db.MfaRecoveryCodes.CountAsync(x => x.TotpFactorId == totp.FactorId)).Should().Be(0);
            (await db.MfaSecurityEvents.CountAsync()).Should().Be(beforeEvents);
        }
        else
        {
            await service.ConfirmTotpEnrollmentAsync(new TotpEnrollmentConfirmRequest(totp.FactorId, code, "secret:rotate"), CancellationToken.None);
            var beforeCredentials = await db.WebAuthnCredentials.CountAsync(x => x.ActorUserId == actor.UserId);
            var beforeEvents = await db.MfaSecurityEvents.CountAsync();
            var stale = () => service.CompleteWebAuthnRegistrationAsync(new WebAuthnRegistrationCompleteRequest(registration.CeremonyId, "{}"), CancellationToken.None);
            await stale.Should().ThrowAsync<MfaAuthorityStaleException>();
            db.ChangeTracker.Clear();
            (await db.WebAuthnCredentials.CountAsync(x => x.ActorUserId == actor.UserId)).Should().Be(beforeCredentials);
            (await db.WebAuthnCeremonies.SingleAsync(x => x.Id == registration.CeremonyId)).State.Should().Be(WebAuthnCeremonyState.Pending);
            (await db.MfaSecurityEvents.CountAsync()).Should().Be(beforeEvents);
        }
    }

    [DockerRequiredFact]
    public async Task Concurrent_cross_factor_completion_must_serialize_and_allow_exactly_one_authority_mutation()
    {
        ContextHubRequestActor actor;
        TotpEnrollmentStartResult totp;
        WebAuthnCeremonyStartResult registration;
        string code;
        var sharedCredentialId = RandomNumberGenerator.GetBytes(32);
        var keys = new TestKeyAuthority();
        using (var setupScope = environment.GetFactory().Services.CreateScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var actorAccessor = setupScope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
            actor = await CreateActorAsync(db);
            actorAccessor.Current = actor;
            var clock = setupScope.ServiceProvider.GetRequiredService<IClock>();
            var webAuthn = new FakeWebAuthn(sharedCredentialId) { UserHandle = actor.UserId!.Value.ToByteArray() };
            var service = CreateRealService(setupScope.ServiceProvider, db, actorAccessor, clock, keys, webAuthn);
            var totpProof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Password, AssuranceLevel.Aal1,
                "mfa:totp:enroll", "User", actor.UserId.Value.ToString("D"), clock.UtcNow);
            var webAuthnProof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Password, AssuranceLevel.Aal1,
                "mfa:webauthn:register", "User", actor.UserId.Value.ToString("D"), clock.UtcNow);
            totp = await service.StartTotpEnrollmentAsync(new TotpEnrollmentStartRequest(totpProof.Proof), CancellationToken.None);
            registration = await service.StartWebAuthnRegistrationAsync(new WebAuthnRegistrationStartRequest(WebAuthnCredentialKind.Passkey, webAuthnProof.Proof), CancellationToken.None);
            code = ComputeTotp(Base32Decode(totp.Secret), clock.UtcNow.ToUnixTimeSeconds() / 30);
        }

        async Task<Exception?> CompleteTotpAsync()
        {
            try
            {
                using var scope = environment.GetFactory().Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
                var accessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
                accessor.Current = actor;
                var service = CreateRealService(scope.ServiceProvider, db, accessor, scope.ServiceProvider.GetRequiredService<IClock>(), keys,
                    new FakeWebAuthn(sharedCredentialId) { UserHandle = actor.UserId!.Value.ToByteArray() });
                await service.ConfirmTotpEnrollmentAsync(new TotpEnrollmentConfirmRequest(totp.FactorId, code, "secret:rotate"), CancellationToken.None);
                return null;
            }
            catch (Exception exception) { return exception; }
        }

        async Task<Exception?> CompleteWebAuthnAsync()
        {
            try
            {
                using var scope = environment.GetFactory().Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
                var accessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
                accessor.Current = actor;
                var service = CreateRealService(scope.ServiceProvider, db, accessor, scope.ServiceProvider.GetRequiredService<IClock>(), keys,
                    new FakeWebAuthn(sharedCredentialId) { UserHandle = actor.UserId!.Value.ToByteArray() });
                await service.CompleteWebAuthnRegistrationAsync(new WebAuthnRegistrationCompleteRequest(registration.CeremonyId, "{}"), CancellationToken.None);
                return null;
            }
            catch (Exception exception) { return exception; }
        }

        var outcomes = await Task.WhenAll(Task.Run(CompleteTotpAsync), Task.Run(CompleteWebAuthnAsync));
        outcomes.Count(x => x is null).Should().Be(1);
        outcomes.Count(x => x is MfaAuthorityStaleException).Should().Be(1,
            string.Join(" | ", outcomes.Select(x => x is null ? "success" : $"{x.GetType().Name}: {x.Message}")));
        using var verifyScope = environment.GetFactory().Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        (await verifyDb.MfaAuthorityStates.SingleAsync(x => x.TenantId == actor.TenantId && x.ActorUserId == actor.UserId)).Revision.Should().Be(2);
        var activeFactors = await verifyDb.TotpFactors.CountAsync(x => x.ActorUserId == actor.UserId && x.State == MfaFactorState.Active) +
            await verifyDb.WebAuthnCredentials.CountAsync(x => x.ActorUserId == actor.UserId && x.State == MfaFactorState.Active);
        activeFactors.Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Policy_revision_escalation_and_old_assertion_replay_must_fail_closed_without_factor_mutation()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var actor = await CreateActorAsync(db);
        actorAccessor.Current = actor;
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        var proof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Password, AssuranceLevel.Aal1,
            "mfa:totp:enroll", "User", actor.UserId!.Value.ToString("D"), clock.UtcNow);
        var service = CreateRealService(scope.ServiceProvider, db, actorAccessor, clock, new TestKeyAuthority(), new FakeWebAuthn());
        var enrollment = await service.StartTotpEnrollmentAsync(new TotpEnrollmentStartRequest(proof.Proof), CancellationToken.None);
        var escalatedOptions = Options.Create(new StepUpAuthenticationOptions { MfaPolicyRevision = "wave4b-v2", WebAuthnRpId = "example.test", WebAuthnOrigins = ["https://example.test"] });
        var escalatedAuthority = new MfaAuthorityCoordinator(db, clock, escalatedOptions);
        var escalated = new MultiFactorAuthenticationService(db, actorAccessor, clock,
            scope.ServiceProvider.GetRequiredService<IStepUpAuthenticationService>(), scope.ServiceProvider.GetRequiredService<IStepUpAssertionIssuer>(),
            scope.ServiceProvider.GetRequiredService<IHighAssuranceApprovalVerifier>(), new TestKeyAuthority(), new FakeWebAuthn(), escalatedOptions, escalatedAuthority);
        var code = ComputeTotp(Base32Decode(enrollment.Secret), clock.UtcNow.ToUnixTimeSeconds() / 30);
        var stale = () => escalated.ConfirmTotpEnrollmentAsync(new TotpEnrollmentConfirmRequest(enrollment.FactorId, code, "secret:rotate"), CancellationToken.None);
        await stale.Should().ThrowAsync<MfaAuthorityStaleException>();
        db.ChangeTracker.Clear();
        (await db.TotpFactors.SingleAsync(x => x.Id == enrollment.FactorId)).State.Should().Be(MfaFactorState.Pending);
        (await db.MfaRecoveryCodes.CountAsync(x => x.TotpFactorId == enrollment.FactorId)).Should().Be(0);
        (await db.MfaAuthorityStates.SingleAsync(x => x.ActorUserId == actor.UserId)).PolicyRevision.Should().Be("wave4b-v2");

        var replay = await scope.ServiceProvider.GetRequiredService<IStepUpAuthenticationService>()
            .AuthorizeRequiredAssuranceAsync(AssuranceLevel.Aal1, "mfa:totp:enroll", "User", actor.UserId.Value.ToString("D"),
                new StepUpProof(proof.Assertion.Id, proof.Proof.Nonce, proof.Proof.ExpectedRevision + 1), CancellationToken.None);
        replay.Outcome.Should().Be(StepUpRequirementOutcome.RequiresStepUp);
    }

    [DockerRequiredFact]
    public async Task Recovery_reset_must_invalidate_pending_webauthn_completion()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var accessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var actor = await CreateActorAsync(db);
        accessor.Current = actor;
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        var service = CreateRealService(scope.ServiceProvider, db, accessor, clock, new TestKeyAuthority(),
            new FakeWebAuthn { UserHandle = actor.UserId!.Value.ToByteArray() });
        var enrollProof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Password, AssuranceLevel.Aal1,
            "mfa:totp:enroll", "User", actor.UserId.Value.ToString("D"), clock.UtcNow);
        var totp = await service.StartTotpEnrollmentAsync(new TotpEnrollmentStartRequest(enrollProof.Proof), CancellationToken.None);
        var confirmed = await service.ConfirmTotpEnrollmentAsync(new TotpEnrollmentConfirmRequest(totp.FactorId,
            ComputeTotp(Base32Decode(totp.Secret), clock.UtcNow.ToUnixTimeSeconds() / 30), "secret:rotate"), CancellationToken.None);
        var webProof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Totp, AssuranceLevel.Aal2,
            "mfa:webauthn:register", "User", actor.UserId.Value.ToString("D"), clock.UtcNow);
        var registration = await service.StartWebAuthnRegistrationAsync(new WebAuthnRegistrationStartRequest(WebAuthnCredentialKind.Passkey, webProof.Proof), CancellationToken.None);
        var resetProof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Totp, AssuranceLevel.Aal2,
            "mfa:recovery-codes:regenerate", "TotpFactor", totp.FactorId.ToString("D"), clock.UtcNow);
        await service.RegenerateRecoveryCodesAsync(new RecoveryCodeRegenerationRequest(totp.FactorId, resetProof.Proof), CancellationToken.None);
        var stale = () => service.CompleteWebAuthnRegistrationAsync(new WebAuthnRegistrationCompleteRequest(registration.CeremonyId, "{}"), CancellationToken.None);
        await stale.Should().ThrowAsync<MfaAuthorityStaleException>();
        db.ChangeTracker.Clear();
        (await db.WebAuthnCredentials.CountAsync(x => x.ActorUserId == actor.UserId)).Should().Be(0);
        (await db.MfaRecoveryCodes.CountAsync(x => x.TotpFactorId == totp.FactorId && x.UsedAt == null)).Should().Be(confirmed.RecoveryCodes.Count);
    }

    [DockerRequiredFact]
    public async Task Factor_revoke_must_invalidate_pending_totp_completion()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var accessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var actor = await CreateActorAsync(db);
        accessor.Current = actor;
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        var webAuthn = new FakeWebAuthn { UserHandle = actor.UserId!.Value.ToByteArray() };
        var service = CreateRealService(scope.ServiceProvider, db, accessor, clock, new TestKeyAuthority(), webAuthn);
        var webEnrollProof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Password, AssuranceLevel.Aal1,
            "mfa:webauthn:register", "User", actor.UserId.Value.ToString("D"), clock.UtcNow);
        var registration = await service.StartWebAuthnRegistrationAsync(new WebAuthnRegistrationStartRequest(WebAuthnCredentialKind.Passkey, webEnrollProof.Proof), CancellationToken.None);
        var credential = await service.CompleteWebAuthnRegistrationAsync(new WebAuthnRegistrationCompleteRequest(registration.CeremonyId, "{}"), CancellationToken.None);
        var totpProof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Passkey, AssuranceLevel.Aal3,
            "mfa:totp:enroll", "User", actor.UserId.Value.ToString("D"), clock.UtcNow);
        var totp = await service.StartTotpEnrollmentAsync(new TotpEnrollmentStartRequest(totpProof.Proof), CancellationToken.None);
        var removeProof = await SeedAssertionAsync(db, actor, AuthenticationMethod.Passkey, AssuranceLevel.Aal3,
            "mfa:webauthn:remove", "WebAuthnCredential", credential.CredentialId.ToString("D"), clock.UtcNow);
        (await service.RemoveWebAuthnCredentialAsync(new FactorRemovalRequest(credential.CredentialId, removeProof.Proof, null, "revoked"), CancellationToken.None)).Applied.Should().BeTrue();
        var stale = () => service.ConfirmTotpEnrollmentAsync(new TotpEnrollmentConfirmRequest(totp.FactorId,
            ComputeTotp(Base32Decode(totp.Secret), clock.UtcNow.ToUnixTimeSeconds() / 30), "secret:rotate"), CancellationToken.None);
        await stale.Should().ThrowAsync<MfaAuthorityStaleException>();
        db.ChangeTracker.Clear();
        (await db.TotpFactors.SingleAsync(x => x.Id == totp.FactorId)).State.Should().Be(MfaFactorState.Pending);
        (await db.MfaRecoveryCodes.CountAsync(x => x.TotpFactorId == totp.FactorId)).Should().Be(0);
    }

    [DockerRequiredFact]
    public async Task Assurance_policy_must_reject_aal1_for_aal2_and_aal2_for_aal3_with_exact_binding()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var actor = await CreateActorAsync(db);
        actorAccessor.Current = actor;
        var service = scope.ServiceProvider.GetRequiredService<IStepUpAuthenticationService>();
        var now = DateTimeOffset.UtcNow;
        var resourceId = Guid.NewGuid().ToString("D");
        var aal1 = await SeedAssertionAsync(db, actor, AuthenticationMethod.Password, AssuranceLevel.Aal1, "credential:rotate", "Secret", resourceId, now);
        (await service.AuthorizeRequiredAssuranceAsync(AssuranceLevel.Aal2, "credential:rotate", "Secret", resourceId, aal1.Proof, CancellationToken.None))
            .Outcome.Should().Be(StepUpRequirementOutcome.RequiresStepUp);
        (await service.AuthorizeRequiredAssuranceAsync(AssuranceLevel.Aal1, "credential:rotate", "Secret", resourceId, aal1.Proof, CancellationToken.None))
            .Outcome.Should().Be(StepUpRequirementOutcome.Allowed);

        var aal2 = await SeedAssertionAsync(db, actor, AuthenticationMethod.Totp, AssuranceLevel.Aal2, "secret:export", "Secret", resourceId, now);
        (await service.AuthorizeRequiredAssuranceAsync(AssuranceLevel.Aal3, "secret:export", "Secret", resourceId, aal2.Proof, CancellationToken.None))
            .Outcome.Should().Be(StepUpRequirementOutcome.RequiresStepUp);
        (await service.AuthorizeRequiredAssuranceAsync(AssuranceLevel.Aal2, "other-purpose", "Secret", resourceId, aal2.Proof, CancellationToken.None))
            .Outcome.Should().Be(StepUpRequirementOutcome.RequiresStepUp);
        (await service.AuthorizeRequiredAssuranceAsync(AssuranceLevel.Aal2, "secret:export", "Secret", Guid.NewGuid().ToString("D"), aal2.Proof, CancellationToken.None))
            .Outcome.Should().Be(StepUpRequirementOutcome.RequiresStepUp);
        actorAccessor.Current = actor with { AuthenticationSessionId = "foreign-session" };
        (await service.AuthorizeRequiredAssuranceAsync(AssuranceLevel.Aal2, "secret:export", "Secret", resourceId, aal2.Proof, CancellationToken.None))
            .Outcome.Should().Be(StepUpRequirementOutcome.RequiresStepUp);
    }

    [DockerRequiredFact]
    public async Task Totp_enrollment_replay_recovery_regeneration_and_encrypted_storage_must_fail_closed()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var actor = await CreateActorAsync(db);
        actorAccessor.Current = actor;
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var stepUp = new AllowStepUp(db, actorAccessor, clock);
        var issuer = new CapturingIssuer(clock);
        var keys = new TestKeyAuthority();
        var service = CreateService(db, actorAccessor, clock, stepUp, issuer, keys, new FakeWebAuthn(), new AllowApproval(false));

        var enrollment = await service.StartTotpEnrollmentAsync(new TotpEnrollmentStartRequest(Proof()), CancellationToken.None);
        stepUp.LastRequiredAssurance.Should().Be(AssuranceLevel.Aal1);
        var factor = await db.TotpFactors.SingleAsync(x => x.Id == enrollment.FactorId);
        var version = await db.SecretVersions.SingleAsync(x => x.Id == factor.SeedSecretVersionId);
        var seed = Base32Decode(enrollment.Secret);
        version.Ciphertext.Should().NotEqual(seed);
        version.KeyId.Should().Be("mfa-test-kek");

        var firstCode = ComputeTotp(seed, clock.UtcNow.ToUnixTimeSeconds() / 30);
        var confirmed = await service.ConfirmTotpEnrollmentAsync(new TotpEnrollmentConfirmRequest(factor.Id, firstCode, "secret:rotate", "Secret", Guid.NewGuid().ToString("D")), CancellationToken.None);
        confirmed.Assertion.AssuranceLevel.Should().Be(AssuranceLevel.Aal2);
        confirmed.RecoveryCodes.Should().HaveCount(10).And.OnlyHaveUniqueItems();
        var storedCodes = await db.MfaRecoveryCodes.Where(x => x.TotpFactorId == factor.Id).ToArrayAsync();
        storedCodes.Should().OnlyContain(x => x.CodeHash.Length == 32 && x.Salt.Length == 16 && x.UsedAt == null);
        Encoding.UTF8.GetString(storedCodes[0].CodeHash).Should().NotContain(confirmed.RecoveryCodes[0].Replace("-", string.Empty));

        var replay = () => service.VerifyTotpAsync(new TotpVerificationRequest(firstCode, "secret:rotate"), CancellationToken.None);
        await replay.Should().ThrowAsync<UnauthorizedAccessException>();
        clock.UtcNow = clock.UtcNow.AddSeconds(30);
        var secondCode = ComputeTotp(seed, clock.UtcNow.ToUnixTimeSeconds() / 30);
        (await service.VerifyTotpAsync(new TotpVerificationRequest(secondCode, "secret:rotate"), CancellationToken.None)).AssuranceLevel.Should().Be(AssuranceLevel.Aal2);

        var recovery = confirmed.RecoveryCodes[0];
        (await service.VerifyRecoveryCodeAsync(new RecoveryCodeVerificationRequest(recovery, "secret:rotate"), CancellationToken.None)).AuthenticationMethod.Should().Be(AuthenticationMethod.RecoveryCode);
        var recoveryReplay = () => service.VerifyRecoveryCodeAsync(new RecoveryCodeVerificationRequest(recovery, "secret:rotate"), CancellationToken.None);
        await recoveryReplay.Should().ThrowAsync<UnauthorizedAccessException>();

        var oldUnusedCode = confirmed.RecoveryCodes[1];
        var regenerated = await service.RegenerateRecoveryCodesAsync(new RecoveryCodeRegenerationRequest(factor.Id, Proof()), CancellationToken.None);
        stepUp.LastRequiredAssurance.Should().Be(AssuranceLevel.Aal2);
        regenerated.RecoveryCodes.Should().HaveCount(10).And.OnlyHaveUniqueItems();
        var invalidatedOldCode = () => service.VerifyRecoveryCodeAsync(new RecoveryCodeVerificationRequest(oldUnusedCode, "secret:rotate"), CancellationToken.None);
        await invalidatedOldCode.Should().ThrowAsync<UnauthorizedAccessException>();
        (await service.VerifyRecoveryCodeAsync(new RecoveryCodeVerificationRequest(regenerated.RecoveryCodes[0], "secret:rotate"), CancellationToken.None)).AssuranceLevel.Should().Be(AssuranceLevel.Aal2);

        (await db.MfaSecurityEvents.Where(x => x.ActorUserId == actor.UserId).Select(x => x.Action).ToArrayAsync())
            .Should().Contain([MfaSecurityAction.TotpEnrolled, MfaSecurityAction.TotpReplayRejected, MfaSecurityAction.RecoveryCodeUsed, MfaSecurityAction.FactorReset]);
        CryptographicOperations.ZeroMemory(seed);
    }

    [DockerRequiredFact]
    public async Task WebAuthn_challenge_session_replay_counter_removal_and_agent_boundaries_must_fail_closed()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var actorAccessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        var actor = await CreateActorAsync(db);
        actorAccessor.Current = actor;
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var stepUp = new AllowStepUp(db, actorAccessor, clock);
        var issuer = new CapturingIssuer(clock);
        var keys = new TestKeyAuthority();
        var webAuthn = new FakeWebAuthn { UserHandle = actor.UserId!.Value.ToByteArray() };
        var service = CreateService(db, actorAccessor, clock, stepUp, issuer, keys, webAuthn, new AllowApproval(true));

        var registration = await service.StartWebAuthnRegistrationAsync(new WebAuthnRegistrationStartRequest(WebAuthnCredentialKind.Passkey, Proof()), CancellationToken.None);
        stepUp.LastRequiredAssurance.Should().Be(AssuranceLevel.Aal1);
        var registered = await service.CompleteWebAuthnRegistrationAsync(new WebAuthnRegistrationCompleteRequest(registration.CeremonyId, "{}"), CancellationToken.None);
        registered.Kind.Should().Be(WebAuthnCredentialKind.Passkey);
        var registrationReplay = () => service.CompleteWebAuthnRegistrationAsync(new WebAuthnRegistrationCompleteRequest(registration.CeremonyId, "{}"), CancellationToken.None);
        await registrationReplay.Should().ThrowAsync<UnauthorizedAccessException>();

        _ = await service.StartWebAuthnRegistrationAsync(new WebAuthnRegistrationStartRequest(WebAuthnCredentialKind.RoamingSecurityKey, Proof()), CancellationToken.None);
        stepUp.LastRequiredAssurance.Should().Be(AssuranceLevel.Aal3);

        var authentication = await service.StartWebAuthnAuthenticationAsync(new WebAuthnAuthenticationStartRequest("secret:export", "Secret", Guid.NewGuid().ToString("D")), CancellationToken.None);
        var wrongSession = actorAccessor.Current;
        actorAccessor.Current = wrongSession with { AuthenticationSessionId = "other-session" };
        var crossSession = () => service.CompleteWebAuthnAuthenticationAsync(new WebAuthnAuthenticationCompleteRequest(authentication.CeremonyId, CredentialJson(webAuthn.CredentialId)), CancellationToken.None);
        await crossSession.Should().ThrowAsync<UnauthorizedAccessException>();
        actorAccessor.Current = wrongSession;

        var authentication2 = await service.StartWebAuthnAuthenticationAsync(new WebAuthnAuthenticationStartRequest("secret:export", "Secret", Guid.NewGuid().ToString("D")), CancellationToken.None);
        var assertion = await service.CompleteWebAuthnAuthenticationAsync(new WebAuthnAuthenticationCompleteRequest(authentication2.CeremonyId, CredentialJson(webAuthn.CredentialId)), CancellationToken.None);
        assertion.AssuranceLevel.Should().Be(AssuranceLevel.Aal3);
        assertion.AuthenticationMethod.Should().Be(AuthenticationMethod.Passkey);
        var authReplay = () => service.CompleteWebAuthnAuthenticationAsync(new WebAuthnAuthenticationCompleteRequest(authentication2.CeremonyId, CredentialJson(webAuthn.CredentialId)), CancellationToken.None);
        await authReplay.Should().ThrowAsync<UnauthorizedAccessException>();

        var authentication3 = await service.StartWebAuthnAuthenticationAsync(new WebAuthnAuthenticationStartRequest("secret:export"), CancellationToken.None);
        webAuthn.SignCount = 1;
        var counterReplay = () => service.CompleteWebAuthnAuthenticationAsync(new WebAuthnAuthenticationCompleteRequest(authentication3.CeremonyId, CredentialJson(webAuthn.CredentialId)), CancellationToken.None);
        await counterReplay.Should().ThrowAsync<UnauthorizedAccessException>();

        var removal = await service.RemoveWebAuthnCredentialAsync(new FactorRemovalRequest(registered.CredentialId, null, "approved", "lost authenticator"), CancellationToken.None);
        removal.Applied.Should().BeTrue();
        var unavailable = () => service.StartWebAuthnAuthenticationAsync(new WebAuthnAuthenticationStartRequest("secret:export"), CancellationToken.None);
        await unavailable.Should().ThrowAsync<UnauthorizedAccessException>();

        actorAccessor.Current = wrongSession with { IsInteractiveUser = false, IsServiceActor = true };
        var agent = () => service.StartWebAuthnRegistrationAsync(new WebAuthnRegistrationStartRequest(WebAuthnCredentialKind.Passkey, Proof()), CancellationToken.None);
        await agent.Should().ThrowAsync<UnauthorizedAccessException>();
        (await db.MfaSecurityEvents.Where(x => x.ActorUserId == actor.UserId).Select(x => x.Action).ToArrayAsync())
            .Should().Contain([MfaSecurityAction.WebAuthnRegistered, MfaSecurityAction.WebAuthnAuthenticated, MfaSecurityAction.WebAuthnReplayRejected, MfaSecurityAction.RecoveryApproved]);
    }

    [Fact]
    public void WebAuthn_configuration_requires_exact_https_origin_and_rp_id()
    {
        var invalid = new Fido2WebAuthnCeremonyVerifier(Options.Create(new StepUpAuthenticationOptions
        {
            WebAuthnRpId = "example.test",
            WebAuthnOrigins = ["http://example.test"]
        }));
        var action = () => invalid.CreateAuthenticationOptions([]);
        action.Should().Throw<InvalidOperationException>().WithMessage("WebAuthn relying-party configuration is unavailable.");
    }

    [Theory]
    [InlineData("https://evil.example.test", "example.test")]
    [InlineData("https://example.test", "other.example.test")]
    public async Task WebAuthn_library_verification_must_reject_wrong_origin_or_rp_binding(string clientOrigin, string rpHashInput)
    {
        var verifier = new Fido2WebAuthnCeremonyVerifier(Options.Create(new StepUpAuthenticationOptions
        {
            WebAuthnRpId = "example.test",
            WebAuthnOrigins = ["https://example.test"]
        }));
        var optionsJson = verifier.CreateRegistrationOptions("user", Guid.NewGuid().ToByteArray(), WebAuthnCredentialKind.Platform, []);
        var credentialJson = BuildAttestationJson(optionsJson, clientOrigin, rpHashInput);
        var action = () => verifier.VerifyRegistrationAsync(credentialJson, optionsJson, (_, _) => Task.FromResult(true), CancellationToken.None);
        await action.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task WebAuthn_library_registration_must_accept_exact_origin_rp_challenge_and_uv_binding()
    {
        var verifier = new Fido2WebAuthnCeremonyVerifier(Options.Create(new StepUpAuthenticationOptions
        {
            WebAuthnRpId = "example.test",
            WebAuthnOrigins = ["https://example.test"]
        }));
        var userHandle = Guid.NewGuid().ToByteArray();
        var optionsJson = verifier.CreateRegistrationOptions("user", userHandle, WebAuthnCredentialKind.Platform, []);
        var result = await verifier.VerifyRegistrationAsync(BuildAttestationJson(optionsJson, "https://example.test", "example.test"), optionsJson,
            (_, _) => Task.FromResult(true), CancellationToken.None);
        result.UserHandle.Should().Equal(userHandle);
        result.PublicKey.Should().NotBeEmpty();
    }

    private static MultiFactorAuthenticationService CreateService(MemoryDbContext db, IRequestActorAccessor actorAccessor, IClock clock,
        IStepUpAuthenticationService stepUp, IStepUpAssertionIssuer issuer, ISecretEnvelopeKeyAuthority keys, IWebAuthnCeremonyVerifier webAuthn,
        IHighAssuranceApprovalVerifier approval)
        => new(db, actorAccessor, clock, stepUp, issuer, approval, keys, webAuthn, Options.Create(new StepUpAuthenticationOptions
        {
            TotpIssuer = "ContextHub Test",
            TotpAllowedDriftSteps = 1,
            RecoveryCodeCount = 10,
            WebAuthnRpId = "example.test",
            WebAuthnOrigins = ["https://example.test"]
        }), new PermissiveMfaAuthorityCoordinator(db, clock));

    private static MultiFactorAuthenticationService CreateRealService(IServiceProvider services, MemoryDbContext db,
        IRequestActorAccessor actorAccessor, IClock clock, ISecretEnvelopeKeyAuthority keys, IWebAuthnCeremonyVerifier webAuthn)
        => new(db, actorAccessor, clock, services.GetRequiredService<IStepUpAuthenticationService>(),
            services.GetRequiredService<IStepUpAssertionIssuer>(), services.GetRequiredService<IHighAssuranceApprovalVerifier>(), keys, webAuthn,
            services.GetRequiredService<IOptions<StepUpAuthenticationOptions>>(), services.GetRequiredService<IMfaAuthorityCoordinator>());

    private static async Task<ContextHubRequestActor> CreateActorAsync(MemoryDbContext db, Tenant? tenant = null)
    {
        tenant ??= await db.Tenants.FirstAsync();
        var user = new TenantUser
        {
            TenantId = tenant.Id,
            Username = $"wave4b-{Guid.NewGuid():N}",
            DisplayName = "Wave 4B",
            Role = TenantUserRole.Admin,
            Status = TenantUserStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.TenantUsers.Add(user);
        await db.SaveChangesAsync();
        return new ContextHubRequestActor(tenant.Id, user.Id, user.Username, user.Role,
            [SecurityScopes.SecurityManage, SecurityScopes.SecretsRead, SecurityScopes.SecretsUse, SecurityScopes.SecretsManage],
            ["ContextHub"], true, IsInteractiveUser: true, AuthenticationSessionId: $"session-{Guid.NewGuid():N}");
    }

    private static StepUpProof Proof() => new(Guid.NewGuid(), "proof", 1);

    private static async Task<(StepUpAssertion Assertion, StepUpProof Proof)> SeedAssertionAsync(MemoryDbContext db, ContextHubRequestActor actor,
        AuthenticationMethod method, AssuranceLevel assurance, string purpose, string resourceType, string resourceId, DateTimeOffset now)
    {
        var authority = await db.MfaAuthorityStates.SingleOrDefaultAsync(x => x.TenantId == actor.TenantId && x.ActorUserId == actor.UserId);
        if (authority is null)
        {
            authority = new MfaAuthorityState
            {
                TenantId = actor.TenantId!.Value,
                ActorUserId = actor.UserId!.Value,
                PolicyRevision = "wave4b-v1",
                UpdatedAt = now
            };
            db.MfaAuthorityStates.Add(authority);
        }
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var assertion = new StepUpAssertion
        {
            TenantId = actor.TenantId!.Value,
            ActorUserId = actor.UserId!.Value,
            SessionHash = Sha256(actor.AuthenticationSessionId!),
            AuthenticationMethod = method,
            AssuranceLevel = assurance,
            Purpose = purpose,
            ResourceType = resourceType,
            ResourceId = resourceId,
            NonceHash = Sha256(nonce),
            MfaAuthorityRevision = authority.Revision,
            MfaPolicyRevision = authority.PolicyRevision,
            MaxUses = 1,
            AuthTime = now,
            IssuedAt = now,
            ExpiresAt = now.AddMinutes(5)
        };
        db.StepUpAssertions.Add(assertion);
        await db.SaveChangesAsync();
        return (assertion, new StepUpProof(assertion.Id, nonce, assertion.Revision));
    }

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string CredentialJson(byte[] credentialId) => $$"""{"rawId":"{{Convert.ToBase64String(credentialId).TrimEnd('=').Replace('+', '-').Replace('/', '_')}}"}""";

    private static string BuildAttestationJson(string optionsJson, string origin, string rpHashInput,
        WebAuthnCredentialKind? personalKind = null)
    {
        var options = CredentialCreateOptions.FromJson(optionsJson);
        var attestedBytes = Convert.FromHexString("000000000000000000000000000000000040FE6A3263BE37D101B12E57CA966C002293E419C8CD0106230BC692E8CC771221F1DB115D410F826BDB98AC642EB1AEB5A803D1DBC147EF371CFDB1CEB048CB2CA5010203262001215820A6D109385AC78E5BF03D1C2E0874BE6DBBA40B4F2A5F2F1182456565534F672822582043E1082AF3135B40609379AC474258AAB397B8861DE441B44E83085D1C6BE0D0");
        if (personalKind.HasValue)
        {
            const int aaGuidLength = 16;
            var credentialIdLength = BinaryPrimitives.ReadUInt16BigEndian(attestedBytes.AsSpan(aaGuidLength));
            RandomNumberGenerator.Fill(attestedBytes.AsSpan(aaGuidLength + sizeof(ushort), credentialIdLength));
        }
        var attestedCredential = AttestedCredentialData.Parse(attestedBytes);
        var flags = AuthenticatorFlags.UP | AuthenticatorFlags.UV | AuthenticatorFlags.AT;
        if (personalKind == WebAuthnCredentialKind.Passkey) flags |= AuthenticatorFlags.BE;
        var authData = new AuthenticatorData(SHA256.HashData(Encoding.UTF8.GetBytes(rpHashInput)), flags, 0, attestedCredential).ToByteArray();
        var challenge = Convert.ToBase64String(options.Challenge).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var clientData = JsonSerializer.SerializeToUtf8Bytes(new { type = "webauthn.create", challenge, origin });
        var response = new AuthenticatorAttestationRawResponse
        {
            Type = PublicKeyCredentialType.PublicKey,
            Id = Convert.ToBase64String(attestedCredential.CredentialId).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            RawId = attestedCredential.CredentialId,
            Response = new AuthenticatorAttestationRawResponse.AttestationResponse
            {
                AttestationObject = new CborMap { { "fmt", "none" }, { "attStmt", new CborMap() }, { "authData", authData } }.Encode(),
                ClientDataJson = clientData,
                Transports = personalKind == WebAuthnCredentialKind.RoamingSecurityKey ? [AuthenticatorTransport.Usb] : []
            }
        };
        return JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static string BuildSignedAssertionJson(string optionsJson, ECDsa key, WebAuthnCredential credential, uint counter,
        string origin = "https://example.test", string rpId = "example.test", byte[]? userHandle = null, bool includeUserHandle = true)
    {
        var options = AssertionOptions.FromJson(optionsJson);
        var challenge = Base64Url(options.Challenge);
        var clientData = JsonSerializer.SerializeToUtf8Bytes(new { type = "webauthn.get", challenge, origin });
        var rpIdHash = SHA256.HashData(Encoding.UTF8.GetBytes(rpId));
        var flags = AuthenticatorFlags.UP | AuthenticatorFlags.UV | AuthenticatorFlags.BE;
        var authData = new AuthenticatorData(rpIdHash, flags, counter, null).ToByteArray();
        var signedData = authData.Concat(SHA256.HashData(clientData)).ToArray();
        var response = new AuthenticatorAssertionRawResponse
        {
            Type = PublicKeyCredentialType.PublicKey,
            Id = Base64Url(credential.CredentialId),
            RawId = credential.CredentialId,
            Response = new AuthenticatorAssertionRawResponse.AssertionResponse
            {
                AuthenticatorData = authData,
                ClientDataJson = clientData,
                Signature = key.SignData(signedData, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence),
                UserHandle = includeUserHandle ? userHandle ?? credential.UserHandle : null
            }
        };
        return JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string ComputeTotp(byte[] seed, long counter)
    {
        Span<byte> counterBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counterBytes, counter);
        using var hmac = new HMACSHA1(seed);
        var digest = hmac.ComputeHash(counterBytes.ToArray());
        var offset = digest[^1] & 0x0f;
        var binary = ((digest[offset] & 0x7f) << 24) | (digest[offset + 1] << 16) | (digest[offset + 2] << 8) | digest[offset + 3];
        CryptographicOperations.ZeroMemory(digest);
        return (binary % 1_000_000).ToString("D6");
    }

    private static byte[] Base32Decode(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var output = new List<byte>();
        var buffer = 0;
        var bitsLeft = 0;
        foreach (var character in value)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(character);
            bitsLeft += 5;
            if (bitsLeft < 8) continue;
            output.Add((byte)(buffer >> (bitsLeft - 8)));
            bitsLeft -= 8;
        }
        return output.ToArray();
    }

    private sealed class MutableClock(DateTimeOffset value) : IClock { public DateTimeOffset UtcNow { get; set; } = value; }

    private sealed class CountingPasswordVerifier : IPasswordCredentialVerifier
    {
        public int Calls { get; private set; }

        public bool Verify(string passwordHash, string password)
        {
            Calls++;
            return true;
        }
    }

    private sealed class PermissiveMfaAuthorityCoordinator(MemoryDbContext db, IClock clock) : IMfaAuthorityCoordinator
    {
        private readonly MfaAuthorityState state = new()
        {
            TenantId = Guid.Empty,
            ActorUserId = Guid.Empty,
            Revision = 1,
            PolicyRevision = "wave4b-v1",
            UpdatedAt = clock.UtcNow
        };

        public Task<MfaAuthoritySnapshot> LockCurrentAsync(ContextHubRequestActor actor, CancellationToken cancellationToken)
            => Task.FromResult(new MfaAuthoritySnapshot(state, state.PolicyRevision));

        public async Task<AssuranceLevel> RequiredAssuranceAsync(ContextHubRequestActor actor, AssuranceLevel policyFloor, CancellationToken cancellationToken)
        {
            var strongest = await db.WebAuthnCredentials.AnyAsync(x => x.ActorUserId == actor.UserId && x.State == MfaFactorState.Active, cancellationToken)
                ? AssuranceLevel.Aal3
                : await db.TotpFactors.AnyAsync(x => x.ActorUserId == actor.UserId && x.State == MfaFactorState.Active, cancellationToken)
                    ? AssuranceLevel.Aal2
                    : AssuranceLevel.Aal0;
            return strongest > policyFloor ? strongest : policyFloor;
        }

        public Task ValidatePendingAuthorizationAsync(ContextHubRequestActor actor, MfaAuthoritySnapshot current,
            long authorityRevisionAtStart, string policyRevisionAtStart, Guid assertionId, long assertionRevision,
            AssuranceLevel requiredAssurance, string purpose, string? resourceType, string? resourceId, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public void Advance(MfaAuthoritySnapshot current)
        {
            current.State.Revision++;
            current.State.UpdatedAt = clock.UtcNow;
        }
    }

    private sealed class AllowStepUp(MemoryDbContext db, IRequestActorAccessor actorAccessor, IClock clock) : IStepUpAuthenticationService
    {
        public AssuranceLevel LastRequiredAssurance { get; private set; }
        public Task<StepUpAssertionResult> CreatePasswordAssertionAsync(PasswordStepUpRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StepUpAuthorizationResult> AuthorizeAsync(StepUpOperationClass operation, string purpose, string? resourceType, string? resourceId, StepUpProof? proof, CancellationToken cancellationToken)
            => AuthorizeRequiredAssuranceAsync(StepUpRiskPolicy.Describe(operation).RequiredAssurance, purpose, resourceType, resourceId, proof, cancellationToken);
        public async Task<StepUpAuthorizationResult> AuthorizeRequiredAssuranceAsync(AssuranceLevel requiredAssurance, string purpose, string? resourceType, string? resourceId, StepUpProof? proof, CancellationToken cancellationToken)
        {
            LastRequiredAssurance = requiredAssurance;
            if (proof is not null && !await db.StepUpAssertions.AnyAsync(x => x.Id == proof.AssertionId, cancellationToken))
            {
                var actor = actorAccessor.Current;
                db.StepUpAssertions.Add(new StepUpAssertion
                {
                    Id = proof.AssertionId,
                    TenantId = actor.TenantId!.Value,
                    ActorUserId = actor.UserId!.Value,
                    SessionHash = Sha256(actor.AuthenticationSessionId!),
                    AuthenticationMethod = requiredAssurance switch
                    {
                        AssuranceLevel.Aal3 => AuthenticationMethod.Passkey,
                        AssuranceLevel.Aal2 => AuthenticationMethod.Totp,
                        _ => AuthenticationMethod.Password
                    },
                    AssuranceLevel = requiredAssurance,
                    Purpose = purpose,
                    ResourceType = resourceType,
                    ResourceId = resourceId,
                    NonceHash = Sha256(proof.Nonce),
                    MfaAuthorityRevision = 1,
                    MfaPolicyRevision = "wave4b-v1",
                    State = StepUpAssertionState.Exhausted,
                    MaxUses = 1,
                    UsedCount = 1,
                    Revision = checked(proof.ExpectedRevision + 1),
                    AuthTime = clock.UtcNow,
                    IssuedAt = clock.UtcNow,
                    ExpiresAt = clock.UtcNow.AddMinutes(5)
                });
                await db.SaveChangesAsync(cancellationToken);
            }
            return new StepUpAuthorizationResult(proof is null ? StepUpRequirementOutcome.RequiresStepUp : StepUpRequirementOutcome.Allowed,
                requiredAssurance, proof is null ? "TestStepUpRequired" : "TestAllowed");
        }
    }

    private sealed class CapturingIssuer(IClock clock) : IStepUpAssertionIssuer
    {
        public Task<StepUpAssertionResult> IssueFactorAssertionAsync(AuthenticationMethod authenticationMethod, string purpose, string? resourceType, string? resourceId, int maxUses, DateTimeOffset authTime, CancellationToken cancellationToken)
            => Task.FromResult(new StepUpAssertionResult(Guid.NewGuid(), "nonce", authenticationMethod,
                authenticationMethod is AuthenticationMethod.Totp or AuthenticationMethod.RecoveryCode ? AssuranceLevel.Aal2 : AssuranceLevel.Aal3,
                purpose, resourceType, resourceId, maxUses, authTime, clock.UtcNow.AddMinutes(5), 1));
    }

    private sealed class FakeWebAuthn(byte[]? credentialId = null) : IWebAuthnCeremonyVerifier
    {
        private static readonly byte[] StableChallenge = SHA256.HashData("wave4b-stable-challenge"u8.ToArray());
        public byte[] CredentialId { get; } = credentialId ?? RandomNumberGenerator.GetBytes(32);
        public byte[] UserHandle { get; set; } = [];
        public uint SignCount { get; set; } = 1;
        public string CreateRegistrationOptions(string username, byte[] userHandle, WebAuthnCredentialKind kind, IReadOnlyList<(byte[] Id, IReadOnlyList<string> Transports)> existingCredentials)
            => "{\"challenge\":\"test\"}";
        public Task<WebAuthnRegistrationVerification> VerifyRegistrationAsync(string credentialJson, string optionsJson, Func<byte[], CancellationToken, Task<bool>> isUnique, CancellationToken cancellationToken)
            => Task.FromResult(new WebAuthnRegistrationVerification(CredentialId, RandomNumberGenerator.GetBytes(77), UserHandle, 0, ["Internal", "Hybrid"], true, true, Guid.NewGuid()));
        public string CreateAuthenticationOptions(IReadOnlyList<(byte[] Id, IReadOnlyList<string> Transports)> credentials)
            => "{\"challenge\":\"test\"}";
        public Task<WebAuthnAssertionVerification> VerifyAuthenticationAsync(string credentialJson, string optionsJson, byte[] publicKey, uint storedSignCount, Func<byte[], byte[], CancellationToken, Task<bool>> isUserHandleOwner, CancellationToken cancellationToken)
            => Task.FromResult(new WebAuthnAssertionVerification(CredentialId, SignCount, true));
        public byte[] ReadRegistrationChallenge(string optionsJson) => StableChallenge;
        public byte[] ReadAuthenticationChallenge(string optionsJson) => StableChallenge;
    }

    private sealed class AllowApproval(bool allowed) : IHighAssuranceApprovalVerifier
    {
        public Task<bool> VerifyAsync(string actorId, string approvalReference, string purpose, CancellationToken cancellationToken) => Task.FromResult(allowed);
    }

    private sealed class TestKeyAuthority : ISecretEnvelopeKeyAuthority
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public WrappedSecretKey Wrap(Guid secretId, Guid versionId, ReadOnlySpan<byte> plaintextKey)
        {
            var nonce = RandomNumberGenerator.GetBytes(12); var ciphertext = new byte[plaintextKey.Length]; var tag = new byte[16];
            using var aes = new AesGcm(key, 16); aes.Encrypt(nonce, plaintextKey, ciphertext, tag, Aad(secretId, versionId));
            return new WrappedSecretKey("mfa-test-kek", ciphertext, nonce, tag);
        }
        public byte[] Unwrap(Guid secretId, Guid versionId, WrappedSecretKey wrappedKey)
        {
            var plaintext = new byte[wrappedKey.Ciphertext.Length];
            using var aes = new AesGcm(key, 16); aes.Decrypt(wrappedKey.Nonce, wrappedKey.Ciphertext, wrappedKey.Tag, plaintext, Aad(secretId, versionId));
            return plaintext;
        }
        public WrappedSecretKey Rewrap(Guid secretId, Guid versionId, WrappedSecretKey wrappedKey) => wrappedKey;
        private static byte[] Aad(Guid secretId, Guid versionId) => Encoding.UTF8.GetBytes($"contexthub-secret-kek-v1|{secretId:D}|{versionId:D}|mfa-test-kek");
    }
}
