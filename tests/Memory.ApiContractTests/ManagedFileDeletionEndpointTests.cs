using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class ManagedFileDeletionEndpointTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Scoped_delete_requires_current_authorized_target_and_replays_its_public_receipt()
    {
        var factory = environment.GetFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var project = $"delete-target-{Guid.NewGuid():N}";
        var adjacent = $"{project}-other";
        var now = DateTimeOffset.UtcNow;
        var file = AddFile("ordinary");
        var prior = AddVersion(file, 1, 2);
        var latest = AddVersion(file, 2, 7, prior.ManagedObject);
        var heldFile = AddFile("held");
        var held = AddVersion(heldFile, 1, 3);
        var deniedFile = AddFile("denied");
        var denied = AddVersion(deniedFile, 1, 5);
        var legacyFile = AddFile("legacy");
        AddVersion(legacyFile, 1, 1);
        db.FileRelations.Add(new FileRelation
        {
            FileAsset = heldFile,
            Kind = FileRelationKind.LegalHold,
            TargetProjectId = project,
            TargetId = "synthetic-retention-hold",
            Purpose = "synthetic retention",
            CreatedAt = now
        });
        await db.SaveChangesAsync();

        var accessor = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
        accessor.Current = new(owner.TenantId, owner.Id, owner.Username, TenantUserRole.Owner,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [project], IsAuthenticated: true);
        var foundation = scope.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
        foreach (var asset in new[] { file, heldFile, deniedFile })
        {
            await SetRightAsync(asset, "metadata", AuthorizationEffect.Allow);
            await SetRightAsync(asset, "delete", asset == deniedFile ? AuthorizationEffect.Deny : AuthorizationEffect.Allow);
        }

        using var client = await ClientAsync(project);
        using var wrongProjectClient = await ClientAsync(adjacent);
        var requestId = Guid.NewGuid().ToString("N");
        const string reason = "Synthetic deletion confirmation\nwith an explicit second line.";
        var pin = new FileDeleteTarget(project, latest.Id, latest.ClassificationRevision);
        await AssertStatusAsync(client, file, pin with { LatestVersionId = prior.Id, ClassificationRevision = prior.ClassificationRevision },
            HttpStatusCode.Conflict, "FileDeleteConflict");
        await AssertStatusAsync(client, file, pin with { ClassificationRevision = latest.ClassificationRevision - 1 },
            HttpStatusCode.Conflict, "FileDeleteConflict");
        await AssertStatusAsync(client, file, pin with { ProjectId = " " }, HttpStatusCode.BadRequest, "InvalidFileDeleteRequest");
        await AssertStatusAsync(wrongProjectClient, file, pin, HttpStatusCode.Forbidden);
        await AssertStatusAsync(client, deniedFile, new(project, denied.Id, denied.ClassificationRevision), HttpStatusCode.Forbidden);
        var fixtureFiles = new[] { file.Id, heldFile.Id, deniedFile.Id, legacyFile.Id };
        (await db.FileDeletionRecords.AsNoTracking().AnyAsync(record => fixtureFiles.Contains(record.FileAssetId))).Should().BeFalse();

        var heldRequestId = Guid.NewGuid().ToString("N");
        using var heldResponse = await PostAsync(client, heldFile, new(project, held.Id, held.ClassificationRevision), heldRequestId, reason);
        var blocked = await AssertReceiptAsync(heldResponse, heldFile, heldRequestId, FileDeletionState.DeleteRequested);
        blocked.GetProperty("legalHold").GetBoolean().Should().BeTrue();
        (await db.FileAssets.AsNoTracking().SingleAsync(asset => asset.Id == heldFile.Id)).State.Should().Be(FileAssetState.Active);

        using var detachedResponse = await PostAsync(client, file, pin, requestId, reason);
        var detached = await AssertReceiptAsync(detachedResponse, file, requestId, FileDeletionState.PhysicalDeletePending);
        using var replayResponse = await PostAsync(client, file, pin with { ProjectId = project.ToUpperInvariant() }, requestId, reason);
        var replay = await AssertReceiptAsync(replayResponse, file, requestId, FileDeletionState.PhysicalDeletePending);
        replay.GetProperty("deletionId").GetGuid().Should().Be(detached.GetProperty("deletionId").GetGuid());
        await AssertStatusAsync(client, file, pin, HttpStatusCode.Conflict, "FileDeleteConflict", requestId, reason + " changed");
        (await db.FileVersions.AsNoTracking().Where(version => version.FileAssetId == file.Id)
            .AllAsync(version => version.Lifecycle == FileVersionLifecycle.LogicalDeleted && !version.SearchProjectionAllowed && !version.EmbeddingAllowed)).Should().BeTrue();
        (await db.FileDeletionRecords.AsNoTracking().CountAsync(record => record.FileAssetId == file.Id)).Should().Be(1);

        using var legacyResponse = await client.PostAsJsonAsync($"/api/files/{legacyFile.Id:D}/delete",
            new { reason, requestId = Guid.NewGuid().ToString("N") });
        legacyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var legacyJson = JsonDocument.Parse(await legacyResponse.Content.ReadAsStringAsync());
        legacyJson.RootElement.TryGetProperty("requestId", out _).Should().BeFalse();

        FileAsset AddFile(string name) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            LogicalFileName = name,
            NormalizedFileName = name,
            State = FileAssetState.Active,
            CreatedByActorId = owner.Id.ToString("D"),
            CreatedAt = now,
            UpdatedAt = now
        };

        FileVersion AddVersion(FileAsset asset, int number, long revision, ManagedObject? existingContent = null)
        {
            var content = existingContent ?? new ManagedObject
            {
                TenantId = owner.TenantId,
                OwnerUserId = owner.Id,
                ProjectId = project,
                State = ManagedObjectState.Ready,
                StorageId = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                PlaintextLength = 1,
                PlaintextSha256 = new string('a', 64),
                ChunkSize = 65536,
                ChunkCount = 1,
                KeyId = "synthetic-storage-key",
                WrappedDek = new byte[32],
                WrapNonce = new byte[12],
                WrapTag = new byte[16],
                CreatedAt = now,
                UpdatedAt = now,
                StagedUntil = now
            };
            var version = new FileVersion
            {
                FileAsset = asset,
                ManagedObject = content,
                VersionNumber = number,
                ContentSha256 = content.PlaintextSha256!,
                DeduplicationScopeKey = $"{asset.Id:D}:{number}",
                Classification = FileClassification.Normal,
                ClassificationRevision = revision,
                Lifecycle = FileVersionLifecycle.Ready,
                SearchProjectionAllowed = true,
                EmbeddingAllowed = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.FileVersions.Add(version);
            return version;
        }

        Task<AuthorizationRule> SetRightAsync(FileAsset asset, string right, AuthorizationEffect effect)
            => foundation.UpsertExplicitGrantAsync(new(Guid.NewGuid(), project, owner.Id.ToString("D"), right, effect,
                "synthetic deletion authority", 0, "File", asset.Id.ToString("D")), default);

        async Task<HttpClient> ClientAsync(string allowedProject)
        {
            var token = await security.CreateTokenAsync(new(owner.TenantId, owner.Id, "Synthetic file deletion",
                Scopes: [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], AllowedProjectIds: [allowedProject]), default);
            var http = factory.CreateClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
            return http;
        }
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, FileAsset asset, FileDeleteTarget target, string requestId, string reason)
        => client.PostAsJsonAsync($"/api/files/{asset.Id:D}/delete", new { reason, requestId, target });

    private static async Task AssertStatusAsync(HttpClient client, FileAsset asset, FileDeleteTarget target, HttpStatusCode expected,
        string? code = null, string? requestId = null, string reason = "Synthetic deletion confirmation")
    {
        using var response = await PostAsync(client, asset, target, requestId ?? Guid.NewGuid().ToString("N"), reason);
        response.StatusCode.Should().Be(expected);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        if (code is not null)
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("code").GetString().Should().Be(code);
        }
    }

    private static async Task<JsonElement> AssertReceiptAsync(HttpResponseMessage response, FileAsset file, string requestId, FileDeletionState state)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("requestId").GetString().Should().Be(requestId);
        root.GetProperty("state").GetInt32().Should().Be((int)state);
        root.GetProperty("requiresUserDecision").GetBoolean().Should().Be(state == FileDeletionState.DeleteRequested);
        var records = root.GetProperty("records");
        records.GetArrayLength().Should().Be(1);
        var receipt = records[0];
        receipt.GetProperty("fileAssetId").GetGuid().Should().Be(file.Id);
        receipt.EnumerateObject().Select(property => property.Name).Should().NotContain(["requestId", "reason", "managedObjectId"]);
        return receipt.Clone();
    }
}
