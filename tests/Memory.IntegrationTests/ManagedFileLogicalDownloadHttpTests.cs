using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Memory.IntegrationTests;

public sealed class ManagedFileLogicalDownloadHttpTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Mcp_resource_returns_only_verified_bounded_file_content_with_transfer_policy()
    {
        var storage = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "managed-storage-tests", Guid.NewGuid().ToString("N")));
        var bytes = "bounded fixture"u8.ToArray();
        var projectId = $"inline-mcp-{Guid.NewGuid():N}-{new string('測', 40)}";
        try
        {
            await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.PostConfigure<ManagedObjectStorageOptions>(options =>
                {
                    options.Enabled = true;
                    options.RootPath = storage.FullName;
                });
                services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
                {
                    options.CurrentKeyId = "inline-mcp-fixture";
                    options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                });
                services.PostConfigure<ManagedTransferOptions>(options => options.InlineMcpMaxBytes = bytes.Length);
            }));
            using var seed = factory.Services.CreateScope();
            var database = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var owner = await database.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
            seed.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
                owner.TenantId, owner.Id, owner.Username, owner.Role,
                [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage], [projectId], IsAuthenticated: true);
            var files = seed.ServiceProvider.GetRequiredService<IManagedFileService>();
            var rights = seed.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
            var transfers = seed.ServiceProvider.GetRequiredService<IManagedTransferService>();
            var scanner = new ManagedFileContentScanner();
            var small = await SeedAsync(bytes, "small");
            var large = await SeedAsync([.. bytes, 0x7e], "large");

            using var http = factory.CreateClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp
            }, http));
            var templates = await mcp.ListResourceTemplatesAsync();
            templates.Should().Contain(template => template.UriTemplate == "managed-file://{projectId}/{fileId}/{fileVersionId}{?purpose}");
            templates.Should().Contain(template => template.Name == "working_context");
            var uri = ResourceUri(projectId, small.FileId, small.VersionId, new string('查', 200));
            const int successfulReads = 5;
            for (var readIndex = 0; readIndex < successfulReads; readIndex++)
            {
                var result = await mcp.ReadResourceAsync(uri);
                var blob = result.Contents.Should().ContainSingle().Which.Should().BeOfType<BlobResourceContents>().Subject;
                blob.Uri.Should().Be(uri);
                blob.MimeType.Should().Be("application/octet-stream");
                blob.DecodedData.ToArray().Should().Equal(bytes);
            }

            await RejectAsync(ResourceUri(projectId, large.FileId, large.VersionId), "*Use the authenticated Transfer Gateway*");
            await RejectAsync(ResourceUri(projectId + "-other", small.FileId, small.VersionId), "*resource is unavailable*");
            await RejectAsync(ResourceUri(projectId, small.FileId, Guid.NewGuid()), "*resource is unavailable*");
            await RejectAsync(uri + "&purpose=duplicate", "*resource is unavailable*");
            var sessions = database.ManagedTransferSessions.AsNoTracking()
                .Where(session => session.ProjectId == projectId && session.Operation == ManagedTransferOperation.Download);
            var consumed = await sessions.ToArrayAsync();
            consumed.Should().HaveCount(successfulReads).And.OnlyContain(session =>
                session.FileVersionId == small.VersionId && session.UsedBytes == bytes.Length);

            var version = await database.FileVersions.SingleAsync(item => item.Id == small.VersionId);
            var priorSearch = version.SearchProjectionAllowed;
            var priorEmbedding = version.EmbeddingAllowed;
            version.Classification = FileClassification.Quarantined;
            version.Lifecycle = FileVersionLifecycle.Quarantined;
            version.SearchProjectionAllowed = false;
            version.EmbeddingAllowed = false;
            await database.SaveChangesAsync();
            await RejectAsync(uri, "*resource is unavailable*");
            (await sessions.CountAsync()).Should().Be(successfulReads);
            version.Classification = FileClassification.Normal;
            version.Lifecycle = FileVersionLifecycle.Ready;
            version.SearchProjectionAllowed = priorSearch;
            version.EmbeddingAllowed = priorEmbedding;
            await database.SaveChangesAsync();

            var correctDigest = version.ContentSha256;
            version.ContentSha256 = new string('0', 64);
            await database.SaveChangesAsync();
            await RejectAsync(uri, "*resource is unavailable*");
            (await sessions.Where(session => session.UsedBytes > 0).CountAsync()).Should().Be(successfulReads + 1);
            version.ContentSha256 = correctDigest;
            await database.SaveChangesAsync();

            var chunk = await database.ManagedObjectChunks.SingleAsync(item => item.ManagedObjectId == small.ObjectId);
            var correctTag = chunk.AuthenticationTag;
            var invalidTag = correctTag.ToArray();
            invalidTag[0] ^= 1;
            chunk.AuthenticationTag = invalidTag;
            await database.SaveChangesAsync();
            await RejectAsync(uri, "*resource is unavailable*");
            (await sessions.Where(session => session.UsedBytes > 0).CountAsync()).Should().Be(successfulReads + 1);

            chunk.AuthenticationTag = correctTag;
            await database.SaveChangesAsync();
            var oldSessionIds = await sessions.Select(session => session.Id).ToArrayAsync();
            var storageId = await database.ManagedObjects.Where(item => item.Id == small.ObjectId)
                .Select(item => item.StorageId).SingleAsync();
            await seed.ServiceProvider.GetRequiredService<IManagedObjectStore>().DeleteObjectAsync(storageId, CancellationToken.None);
            var missingError = await RejectAsync(uri, "*Managed file resource is unavailable.");
            missingError.Message.Should().NotContain(storageId).And.NotContain(storage.FullName);
            var missingSession = await sessions.SingleAsync(session => !oldSessionIds.Contains(session.Id));
            missingSession.FileVersionId.Should().Be(small.VersionId);
            missingSession.Revision.Should().Be(1);
            missingSession.UsedBytes.Should().Be(0);
            var missingReceipts = await database.ManagedTransferOperationRecords.AsNoTracking()
                .Where(operation => operation.SessionId == missingSession.Id).ToArrayAsync();
            // Admission writes its own receipt. The failed range must not write another.
            var admission = missingReceipts.Should().ContainSingle().Which;
            admission.RequestId.Should().StartWith("mcp-inline-");
            admission.BytesTransferred.Should().Be(0);

            var sessionCount = await sessions.CountAsync();
            for (var readIndex = 0; readIndex < 30; readIndex++)
            {
                try { _ = await mcp.ReadResourceAsync(ResourceUri(projectId, large.FileId, large.VersionId)); }
                catch (McpProtocolException exception) when (exception.Message.Contains("Retry later", StringComparison.Ordinal))
                {
                    (await sessions.CountAsync()).Should().Be(sessionCount);
                    return;
                }
                catch (McpProtocolException exception) when (exception.Message.Contains("Use the authenticated Transfer Gateway", StringComparison.Ordinal))
                {
                    continue;
                }
                throw new InvalidOperationException("Oversized content unexpectedly returned an inline payload.");
            }
            throw new InvalidOperationException("The scoped inline request rate was not enforced.");

            async Task<(Guid FileId, Guid VersionId, Guid ObjectId)> SeedAsync(byte[] content, string name)
            {
                var objectId = await Upload(transfers, projectId, content, name);
                var created = await files.CreateAsync(new(objectId, $"{name}.bin", "text/plain", "fixture", $"{name}-file", projectId,
                    ManagedFileCreateIntent.CreateNewFile), default);
                var fileId = created.FileId!.Value;
                var versionId = created.FileVersionId!.Value;
                var assessment = scanner.Scan(content, "text/plain", "inline-scanner", "inline-policy");
                (await files.ApplySecurityAssessmentAsync(versionId, assessment, default)).Lifecycle.Should().Be(FileVersionLifecycle.Ready);
                await rights.UpsertExplicitGrantAsync(new(null, projectId, owner.Id.ToString("D"), "download", AuthorizationEffect.Allow,
                    "inline-fixture", 0, "File", fileId.ToString("D")), default);
                return (fileId, versionId, objectId);
            }

            async Task<McpProtocolException> RejectAsync(string resourceUri, string error)
            {
                Func<Task> read = async () => _ = await mcp.ReadResourceAsync(resourceUri);
                var rejection = await read.Should().ThrowAsync<McpProtocolException>().WithMessage(error);
                return rejection.Which;
            }
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    private static string ResourceUri(string projectId, Guid fileId, Guid versionId, string purpose = "review")
        => $"managed-file://{Uri.EscapeDataString(projectId)}/{fileId:D}/{versionId:D}?purpose={Uri.EscapeDataString(purpose)}";

    [DockerRequiredFact]
    public async Task Logical_download_uses_the_requested_historical_version_through_the_registered_http_routes()
    {
        var storage = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "managed-storage-tests", Guid.NewGuid().ToString("N")));
        try
        {
            await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.PostConfigure<ManagedObjectStorageOptions>(options =>
                {
                    options.Enabled = true;
                    options.RootPath = storage.FullName;
                });
                services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
                {
                    options.CurrentKeyId = "logical-download-fixture";
                    options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                });
            }));
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);

            var projectId = $"logical-download-{Guid.NewGuid():N}";
            var otherProjectId = $"{projectId}-other";
            var historicalBytes = "historical fixture content"u8.ToArray();
            var latestBytes = "separate latest fixture content"u8.ToArray();
            Guid fileId;
            Guid historicalVersionId;
            Guid historicalObjectId;
            using (var seed = factory.Services.CreateScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
                var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
                seed.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
                    owner.TenantId, owner.Id, owner.Username, owner.Role,
                    [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage], [projectId], IsAuthenticated: true);
                var transfers = seed.ServiceProvider.GetRequiredService<IManagedTransferService>();
                var files = seed.ServiceProvider.GetRequiredService<IManagedFileService>();

                historicalObjectId = await Upload(transfers, projectId, historicalBytes, "old");
                var first = await files.CreateAsync(new(historicalObjectId, "versioned.txt", "text/plain", "test", "file-old", projectId,
                    ManagedFileCreateIntent.CreateNewFile), CancellationToken.None);
                first.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
                fileId = first.FileId!.Value;
                historicalVersionId = first.FileVersionId!.Value;

                var latestObjectId = await Upload(transfers, projectId, latestBytes, "new");
                var latest = await files.CreateAsync(new(latestObjectId, "versioned.txt", "text/plain", "test", "file-new", projectId,
                    ManagedFileCreateIntent.CreateNewVersion, fileId), CancellationToken.None);
                latest.Outcome.Should().Be(ManagedFileCreateOutcome.Created);
                latest.FileId.Should().Be(fileId);
                latest.VersionNumber.Should().Be(2);
                latest.FileVersionId.Should().NotBe(historicalVersionId);

                var scanner = new ManagedFileContentScanner();
                var historicalAssessment = scanner.Scan(historicalBytes, "text/plain", "fixture-scanner", "fixture-policy");
                var latestAssessment = scanner.Scan(latestBytes, "text/plain", "fixture-scanner", "fixture-policy");
                (await files.ApplySecurityAssessmentAsync(historicalVersionId, historicalAssessment, CancellationToken.None))
                    .Lifecycle.Should().Be(FileVersionLifecycle.Ready);
                (await files.ApplySecurityAssessmentAsync(latest.FileVersionId!.Value, latestAssessment, CancellationToken.None))
                    .Lifecycle.Should().Be(FileVersionLifecycle.Ready);

                var rights = seed.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
                await rights.UpsertExplicitGrantAsync(new(null, projectId, owner.Id.ToString("D"), "download", AuthorizationEffect.Allow,
                    "integration-fixture", 0, "File", fileId.ToString("D")), CancellationToken.None);
            }

            var request = new CreateLogicalFileDownloadRequest(projectId, "review", "historical-download");
            var endpoint = $"/api/files/{fileId:D}/versions/{historicalVersionId:D}/downloads";
            using var created = await client.PostAsJsonAsync(endpoint, request);
            created.StatusCode.Should().Be(HttpStatusCode.OK);
            created.Headers.CacheControl!.NoStore.Should().BeTrue();
            created.Headers.Location.Should().BeNull();
            var body = await created.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(body);
            json.RootElement.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(new[]
            {
                "fileId", "fileVersionId", "sessionId", "capabilityId", "capability", "operation", "revision",
                "chunkBytes", "maxBytes", "expiresAt", "resourcePath"
            });
            body.Contains(historicalObjectId.ToString("D"), StringComparison.OrdinalIgnoreCase).Should().BeFalse();
            body.Contains(storage.Name, StringComparison.Ordinal).Should().BeFalse();
            var session = json.RootElement.Deserialize<LogicalFileDownloadSessionResult>(JsonSerializerOptions.Web)!;
            session.FileId.Should().Be(fileId);
            session.FileVersionId.Should().Be(historicalVersionId);
            session.Operation.Should().Be(ManagedTransferOperation.Download);
            session.ResourcePath.Should().Be($"/api/transfers/{session.SessionId:D}");

            using var range = CreateRange(session, "historical-range");
            using var content = await client.SendAsync(range);
            content.StatusCode.Should().Be(HttpStatusCode.OK);
            content.Headers.CacheControl!.NoStore.Should().BeTrue();
            content.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
            (await content.Content.ReadAsByteArrayAsync()).Should().Equal(historicalBytes);

            using var wrongProject = await client.PostAsJsonAsync(endpoint, request with { ProjectId = otherProjectId, IdempotencyKey = "wrong-project" });
            wrongProject.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await wrongProject.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
            using var missingPin = await client.PostAsJsonAsync($"/api/files/{fileId:D}/versions/{Guid.NewGuid():D}/downloads",
                request with { IdempotencyKey = "missing-pin" });
            missingPin.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await missingPin.Content.ReadAsByteArrayAsync()).Should().BeEmpty();

            using var verification = factory.Services.CreateScope();
            var database = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var sessions = await database.ManagedTransferSessions.AsNoTracking()
                .Where(row => row.Operation == ManagedTransferOperation.Download && (row.ProjectId == projectId || row.ProjectId == otherProjectId))
                .ToArrayAsync();
            var persisted = sessions.Should().ContainSingle().Which;
            persisted.Id.Should().Be(session.SessionId);
            persisted.FileVersionId.Should().Be(historicalVersionId);
            persisted.ManagedObjectId.Should().Be(historicalObjectId);
            persisted.UsedBytes.Should().Be(historicalBytes.Length);
            var legacyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session.Capability)));
            var versionInput = $"ContextHub.ManagedFile.PinnedDownloadCapability.v1|{historicalVersionId:D}|{session.Capability}";
            var versionHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(versionInput)));
            byte[] pinnedInput = [0xff, .. Encoding.ASCII.GetBytes(versionHash)];
            var expectedPinnedHash = Convert.ToHexStringLower(SHA256.HashData(pinnedInput));
            persisted.CapabilityHash.Should().Be(expectedPinnedHash).And.NotBe(legacyHash);

            using var retryCreated = await client.PostAsJsonAsync(endpoint, request with { IdempotencyKey = "download-before-content-loss" });
            retryCreated.StatusCode.Should().Be(HttpStatusCode.OK);
            var retry = (await retryCreated.Content.ReadFromJsonAsync<LogicalFileDownloadSessionResult>())!;
            var storageId = await database.ManagedObjects.Where(row => row.Id == historicalObjectId)
                .Select(row => row.StorageId).SingleAsync();
            var objectStore = verification.ServiceProvider.GetRequiredService<IManagedObjectStore>();
            await objectStore.DeleteObjectAsync(storageId, CancellationToken.None);

            using var missingRange = CreateRange(retry, "missing-range");
            using var missing = await client.SendAsync(missingRange);
            missing.StatusCode.Should().Be(HttpStatusCode.Conflict);
            missing.Headers.CacheControl!.NoStore.Should().BeTrue();
            missing.Headers.Location.Should().BeNull();
            missing.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
            var missingBody = await missing.Content.ReadAsStringAsync();
            missingBody.Should().NotContain(storageId).And.NotContain(retry.Capability);
            using var missingProblem = JsonDocument.Parse(missingBody);
            missingProblem.RootElement.GetProperty("code").GetString().Should().Be("ContentMissing");
            missingProblem.RootElement.TryGetProperty("detail", out _).Should().BeFalse();
            var unchanged = await database.ManagedTransferSessions.AsNoTracking().SingleAsync(row => row.Id == retry.SessionId);
            unchanged.UsedBytes.Should().Be(0);
            unchanged.Revision.Should().Be(retry.Revision);
            (await database.ManagedTransferOperationRecords.AsNoTracking()
                .AnyAsync(row => row.SessionId == retry.SessionId && row.RequestId == "missing-range")).Should().BeFalse();

            HttpRequestMessage CreateRange(LogicalFileDownloadSessionResult download, string requestId)
            {
                var message = new HttpRequestMessage(HttpMethod.Get, $"{download.ResourcePath}/content?offset=0&length={historicalBytes.Length}");
                message.Headers.Add("X-ContextHub-Capability", download.Capability);
                message.Headers.Add("X-Transfer-Revision", download.Revision.ToString(CultureInfo.InvariantCulture));
                message.Headers.Add("X-Request-Id", requestId);
                return message;
            }
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    private static async Task<Guid> Upload(IManagedTransferService transfers, string projectId, byte[] bytes, string key)
    {
        var session = await transfers.CreateUploadAsync(new(projectId, bytes.Length, "test", $"{key}-upload"), CancellationToken.None);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var chunk = await transfers.UploadChunkAsync(new(session.SessionId, session.Capability, session.Revision, $"{key}-chunk", 0,
            bytes.ToArray(), hash), CancellationToken.None);
        await transfers.CompleteUploadAsync(session.SessionId, session.Capability, chunk.Revision, $"{key}-complete", CancellationToken.None);
        return session.Object.ObjectId;
    }
}
