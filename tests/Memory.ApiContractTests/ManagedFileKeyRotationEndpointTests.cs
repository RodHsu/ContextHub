using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Memory.ApiContractTests;

public sealed class ManagedFileKeyRotationEndpointTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    private const string Old = "rotation-fixture-v1";
    private const string Current = "rotation-fixture-v2";
    private const string Endpoint = "/api/files/key-rotation";

    [DockerRequiredFact]
    public async Task Rotation_respects_the_project_domain_and_claim_and_replays_one_committed_batch()
    {
        var oldKey = SyntheticKey();
        var newKey = SyntheticKey();
        await using var oldFactory = Factory(Old, oldKey, newKey);
        await using var newFactory = Factory(Current, oldKey, newKey);
        using var writer = Client(oldFactory);
        using var operatorClient = Client(newFactory);
        var project = $"rotation-{Guid.NewGuid():N}";
        var first = await CreateUploadAsync(writer, project);
        var second = await CreateUploadAsync(writer, project);
        var claimed = await CreateUploadAsync(writer, project);
        var otherProject = await CreateUploadAsync(writer, $"{project}-other");

        await using var scope = newFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var baseline = await db.ManagedObjects.AsNoTracking().SingleAsync(item => item.Id == first);
        var differentTenant = new Tenant { Slug = $"rotation-isolation-{Guid.NewGuid():N}", DisplayName = "Rotation isolation fixture" };
        db.Tenants.Add(differentTenant);
        await db.SaveChangesAsync();
        var foreign = CloneObjectForScope(baseline, differentTenant.Id, ManagedObjectSecurityDomain.ManagedFile);
        var secret = CloneObjectForScope(baseline, baseline.TenantId, ManagedObjectSecurityDomain.Secret);
        db.ManagedObjects.AddRange(foreign, secret);
        var now = DateTimeOffset.UtcNow;
        db.ManagedObjectReclaimClaims.Add(new()
        {
            ManagedObjectId = claimed,
            ClaimId = Guid.NewGuid(),
            Kind = ManagedObjectReclaimKind.StagedExpiry,
            EncryptionGeneration = baseline.EncryptionGeneration,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        using var preview = await operatorClient.PostAsJsonAsync($"{Endpoint}/preview",
            new ManagedFileKeyRotationRequest(project.ToUpperInvariant(), Old, Current));
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        preview.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await preview.Content.ReadFromJsonAsync<ManagedFileKeyRotationCounts>()).Should().Be(new ManagedFileKeyRotationCounts(3, 2));
        using var wrongTarget = await writer.PostAsJsonAsync(Endpoint,
            new ApplyManagedFileKeyRotationRequest(project, Old, Current, Guid.NewGuid()));
        wrongTarget.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using var reader = await ScopedClientAsync(newFactory, operatorClient, baseline, SecurityScopes.MemoryRead, project);
        var request = new ApplyManagedFileKeyRotationRequest(project, Old, Current, Guid.NewGuid(), Limit: 1);
        using var denied = await reader.PostAsJsonAsync(Endpoint, request);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var otherOperator = await ScopedClientAsync(newFactory, operatorClient, baseline, SecurityScopes.SecurityManage, $"{project}-other");
        using var outsideProject = await otherOperator.PostAsJsonAsync(Endpoint, request);
        outsideProject.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var receipts = await Task.WhenAll(ApplyAsync(operatorClient, request),
            ApplyAsync(operatorClient, request with { ProjectId = project.ToUpperInvariant() }));
        var committed = receipts.Single(receipt => !receipt.Replayed);
        receipts.Single(receipt => receipt.Replayed).Should().Be(committed with { Replayed = true });
        committed.Rewrapped.Should().Be(1);
        committed.Remaining.Should().Be(2);
        committed.Eligible.Should().Be(1);
        using var changedIntent = await operatorClient.PostAsJsonAsync(Endpoint, request with { Limit = 2 });
        changedIntent.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var next = await ApplyAsync(operatorClient, request with { RequestId = Guid.NewGuid() });
        next.Rewrapped.Should().Be(1);
        next.Remaining.Should().Be(1);
        next.Eligible.Should().Be(0);
        var ids = new[] { first, second, claimed, otherProject, foreign.Id, secret.Id };
        var stored = await db.ManagedObjects.AsNoTracking().Where(item => ids.Contains(item.Id)).ToDictionaryAsync(item => item.Id);
        stored[first].KeyId.Should().Be(Current);
        stored[second].KeyId.Should().Be(Current);
        foreach (var id in new[] { claimed, otherProject, foreign.Id, secret.Id })
            stored[id].KeyId.Should().Be(Old);
        stored[first].EncryptionGeneration.Should().Be(baseline.EncryptionGeneration);
        stored[first].StorageId.Should().Be(baseline.StorageId);
        VerifySameDataKey(baseline, stored[first], oldKey, newKey);
        var audit = await db.AuthorityOutboxEvents.AsNoTracking()
            .Where(item => ProjectContext.Matches(item.ProjectId, project) && item.EventType == "KeyRewrapBatch").ToArrayAsync();
        audit.Select(item => item.Id).Should().BeEquivalentTo(new[] { committed.AuditId, next.AuditId });
        audit.Should().OnlyContain(item => item.SecurityCritical && item.TenantId == baseline.TenantId);
        audit.Select(item => item.PayloadJson).Should().OnlyContain(payload => !payload.Contains(oldKey) && !payload.Contains(newKey));
    }

    [DockerRequiredFact]
    public async Task An_invalid_wrapper_rolls_back_the_entire_batch_and_the_same_request_can_retry_after_repair()
    {
        var oldKey = SyntheticKey();
        var newKey = SyntheticKey();
        await using var oldFactory = Factory(Old, oldKey, newKey);
        await using var newFactory = Factory(Current, oldKey, newKey);
        using var writer = Client(oldFactory);
        using var operatorClient = Client(newFactory);
        var project = $"rotation-rollback-{Guid.NewGuid():N}";
        Guid[] ids = [await CreateUploadAsync(writer, project), await CreateUploadAsync(writer, project)];
        Array.Sort(ids);
        await using var scope = newFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var corrupt = await db.ManagedObjects.SingleAsync(item => item.Id == ids[1]);
        var originalTag = corrupt.WrapTag.ToArray();
        var wrongTag = originalTag.ToArray();
        wrongTag[0] ^= 1;
        corrupt.WrapTag = wrongTag;
        await db.SaveChangesAsync();

        var request = new ApplyManagedFileKeyRotationRequest(project, Old, Current, Guid.NewGuid());
        using var failed = await operatorClient.PostAsJsonAsync(Endpoint, request);
        failed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await db.ManagedObjects.AsNoTracking().Where(item => ids.Contains(item.Id)).Select(item => item.KeyId).ToArrayAsync())
            .Should().OnlyContain(key => key == Old);
        (await db.AuthorityOutboxEvents.AnyAsync(item => item.ProjectId == project && item.EventType == "KeyRewrapBatch"))
            .Should().BeFalse();

        corrupt.WrapTag = originalTag;
        await db.SaveChangesAsync();
        var recovered = await ApplyAsync(operatorClient, request);
        recovered.Replayed.Should().BeFalse();
        recovered.Rewrapped.Should().Be(2);
        recovered.Remaining.Should().Be(0);
    }

    private WebApplicationFactory<global::Program> Factory(string current, string oldKey, string newKey) =>
        environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
            {
                options.CurrentKeyId = current;
                options.Keys[Old] = oldKey;
                options.Keys[Current] = newKey;
            })));

    private static HttpClient Client(WebApplicationFactory<global::Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        return client;
    }

    private static async Task<Guid> CreateUploadAsync(HttpClient client, string project)
    {
        using var response = await client.PostAsJsonAsync("/api/transfers/uploads",
            new CreateManagedUploadRequest(project, 81, "rotation fixture", Guid.NewGuid().ToString("N")));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ManagedTransferSessionResult>())!.Object.ObjectId;
    }

    private static async Task<HttpClient> ScopedClientAsync(WebApplicationFactory<global::Program> factory, HttpClient admin,
        ManagedObject owner, string permission, string project)
    {
        using var response = await admin.PostAsJsonAsync($"/api/security/tenants/{owner.TenantId:D}/tokens",
            new
            {
                ownerUserId = owner.OwnerUserId,
                name = $"rotation-fixture-{Guid.NewGuid():N}",
                scopes = new[] { permission },
                allowedProjectIds = new[] { project }
            });
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<ApiTokenCreatedResult>())!.PlainToken;
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private static async Task<ManagedFileKeyRotationReceipt> ApplyAsync(HttpClient client, ApplyManagedFileKeyRotationRequest request)
    {
        using var response = await client.PostAsJsonAsync(Endpoint, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("wrappedDek").And.NotContain("storageId").And.NotContain("keyId");
        return (await response.Content.ReadFromJsonAsync<ManagedFileKeyRotationReceipt>())!;
    }

    private static ManagedObject CloneObjectForScope(ManagedObject baseline, Guid? tenantId, ManagedObjectSecurityDomain domain) =>
        new()
        {
            TenantId = tenantId,
            ProjectId = baseline.ProjectId,
            SecurityDomain = domain,
            StorageId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            PlaintextLength = baseline.PlaintextLength,
            ChunkSize = baseline.ChunkSize,
            ChunkCount = baseline.ChunkCount,
            KeyId = baseline.KeyId,
            WrappedDek = baseline.WrappedDek.ToArray(),
            WrapNonce = baseline.WrapNonce.ToArray(),
            WrapTag = baseline.WrapTag.ToArray(),
            StagedUntil = baseline.StagedUntil,
            CreatedAt = baseline.CreatedAt,
            UpdatedAt = baseline.UpdatedAt
        };

    private static string SyntheticKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static void VerifySameDataKey(ManagedObject before, ManagedObject after, string oldKey, string newKey)
    {
        var original = new AesGcmManagedFileKeyAuthority(Options.Create(new ManagedFileKeyAuthorityOptions { CurrentKeyId = Old, Keys = { [Old] = oldKey } }));
        var rotated = new AesGcmManagedFileKeyAuthority(Options.Create(new ManagedFileKeyAuthorityOptions { CurrentKeyId = Current, Keys = { [Current] = newKey } }));
        var left = original.Unwrap(before.Id, before.EncryptionGeneration, new(before.KeyId, before.WrappedDek, before.WrapNonce, before.WrapTag));
        try
        {
            var right = rotated.Unwrap(after.Id, after.EncryptionGeneration, new(after.KeyId, after.WrappedDek, after.WrapNonce, after.WrapTag));
            try { CryptographicOperations.FixedTimeEquals(left, right).Should().BeTrue(); }
            finally { CryptographicOperations.ZeroMemory(right); }
        }
        finally { CryptographicOperations.ZeroMemory(left); }
    }
}
