using System.Diagnostics;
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
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit.Abstractions;

namespace Memory.IntegrationTests;

public sealed class ManagedFileLogicalDownloadHttpTests(ContainerTestEnvironment environment, ITestOutputHelper output)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Default_inline_boundary_hands_off_the_same_exact_version_to_the_transfer_gateway()
    {
        const int inlineLimit = 65_536;
        const string purpose = "synthetic boundary verification";
        const string transferRequestId = "default-boundary-gateway";
        var projectId = $"inline-boundary-{Guid.NewGuid():N}";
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
                    options.CurrentKeyId = "inline-boundary-fixture";
                    options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                });
            }));
            factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            using var seed = factory.Services.CreateScope();
            seed.ServiceProvider.GetRequiredService<IOptions<ManagedTransferOptions>>().Value.InlineMcpMaxBytes.Should().Be(inlineLimit);
            var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
            seed.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
                owner.TenantId, owner.Id, owner.Username, owner.Role,
                [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage], [projectId], IsAuthenticated: true);
            var files = seed.ServiceProvider.GetRequiredService<IManagedFileService>();
            var rights = seed.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
            var transfers = seed.ServiceProvider.GetRequiredService<IManagedTransferService>();
            var boundaryBytes = Enumerable.Range(0, inlineLimit).Select(index => (byte)(index % 251)).ToArray();
            byte[] oversizedBytes = [.. boundaryBytes, 0xce];
            var boundary = await SeedReadyAsync(boundaryBytes, "at-limit");
            var oversized = await SeedReadyAsync(oversizedBytes, "above-limit");

            using var http = factory.CreateClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp
            }, http), cancellationToken: ct);

            var inlineUri = ResourceUri(projectId, boundary.FileId, boundary.VersionId, purpose);
            var inlineStarted = Stopwatch.GetTimestamp();
            var inlineResult = await mcp.ReadResourceAsync(inlineUri, cancellationToken: ct);
            var inlineElapsed = Stopwatch.GetElapsedTime(inlineStarted);
            var inlineBlob = inlineResult.Contents.Should().ContainSingle().Which.Should().BeOfType<BlobResourceContents>().Subject;
            inlineBlob.Uri.Should().Be(inlineUri);
            inlineBlob.DecodedData.ToArray().Should().Equal(boundaryBytes);
            SHA256.HashData(inlineBlob.DecodedData.Span).Should().Equal(SHA256.HashData(boundaryBytes));

            var sessions = db.ManagedTransferSessions.AsNoTracking().Where(session =>
                session.ProjectId == projectId && session.Operation == ManagedTransferOperation.Download);
            var receipts = db.ManagedTransferOperationRecords.AsNoTracking().Where(receipt =>
                sessions.Any(session => session.Id == receipt.SessionId));
            var inlineSession = (await sessions.ToArrayAsync(ct)).Should().ContainSingle().Which;
            inlineSession.FileVersionId.Should().Be(boundary.VersionId);
            inlineSession.TenantId.Should().Be(owner.TenantId);
            inlineSession.OwnerUserId.Should().Be(owner.Id);
            inlineSession.UsedBytes.Should().Be(inlineLimit);
            var inlineReceipts = await ReadReceiptsAsync();
            inlineReceipts.Should().HaveCount(2).And.OnlyContain(receipt => receipt.RequestId.StartsWith("mcp-inline-", StringComparison.Ordinal));
            inlineReceipts.Should().ContainSingle(receipt => receipt.BytesTransferred == 0);
            inlineReceipts.Should().ContainSingle(receipt => receipt.BytesTransferred == inlineLimit);

            var oversizedUri = ResourceUri(projectId, oversized.FileId, oversized.VersionId, purpose);
            var fallbackStarted = Stopwatch.GetTimestamp();
            Func<Task> inlineOversized = async () => _ = await mcp.ReadResourceAsync(oversizedUri, cancellationToken: ct);
            await inlineOversized.Should().ThrowAsync<McpProtocolException>().WithMessage("*Use the authenticated Transfer Gateway*");
            var fallbackElapsed = Stopwatch.GetElapsedTime(fallbackStarted);
            var unchanged = (await sessions.ToArrayAsync(ct)).Should().ContainSingle().Which;
            unchanged.Id.Should().Be(inlineSession.Id);
            unchanged.Revision.Should().Be(inlineSession.Revision);
            unchanged.UsedBytes.Should().Be(inlineSession.UsedBytes);
            (await ReadReceiptsAsync()).Should().Equal(inlineReceipts);

            var transferStarted = Stopwatch.GetTimestamp();
            using var admission = await http.PostAsJsonAsync($"/api/files/{oversized.FileId:D}/versions/{oversized.VersionId:D}/downloads",
                new CreateLogicalFileDownloadRequest(projectId, purpose, transferRequestId), ct);
            admission.StatusCode.Should().Be(HttpStatusCode.OK);
            var transfer = await admission.Content.ReadFromJsonAsync<LogicalFileDownloadSessionResult>(ct)
                ?? throw new InvalidOperationException("Transfer admission was empty.");
            transfer.FileId.Should().Be(oversized.FileId);
            transfer.FileVersionId.Should().Be(oversized.VersionId);
            transfer.MaxBytes.Should().Be(oversizedBytes.Length);
            var path = FormattableString.Invariant($"{transfer.ResourcePath}/content?offset=0&length={oversizedBytes.Length}");
            using var get = new HttpRequestMessage(HttpMethod.Get, path);
            get.Headers.Add("X-ContextHub-Capability", transfer.Capability);
            get.Headers.Add("X-Transfer-Revision", transfer.Revision.ToString(CultureInfo.InvariantCulture));
            get.Headers.Add("X-Request-Id", $"{transferRequestId}-content");
            using var content = await http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct);
            content.StatusCode.Should().Be(HttpStatusCode.OK);
            await using var stream = await content.Content.ReadAsStreamAsync(ct);
            using var received = new MemoryStream(oversizedBytes.Length);
            await stream.CopyToAsync(received, ct);
            var transferElapsed = Stopwatch.GetElapsedTime(transferStarted);
            received.ToArray().Should().Equal(oversizedBytes);
            received.Position = 0;
            (await SHA256.HashDataAsync(received, ct)).Should().Equal(SHA256.HashData(oversizedBytes));

            await db.ExecuteInTransactionAsync(async transactionToken =>
            {
                // The client can finish the declared body before the range transaction commits accounting.
                await db.AcquireTransactionLockAsync(ManagedTransferService.SessionLockKey(transfer.SessionId), transactionToken);
                (await sessions.CountAsync(transactionToken)).Should().Be(2);
                var gatewaySession = await sessions.SingleAsync(session => session.Id == transfer.SessionId, transactionToken);
                gatewaySession.FileVersionId.Should().Be(oversized.VersionId);
                gatewaySession.TenantId.Should().Be(owner.TenantId);
                gatewaySession.OwnerUserId.Should().Be(owner.Id);
                gatewaySession.Revision.Should().Be(transfer.Revision + 1);
                gatewaySession.UsedBytes.Should().Be(oversizedBytes.Length);
                var gatewayReceipts = await receipts.Where(receipt => receipt.SessionId == transfer.SessionId).ToArrayAsync(transactionToken);
                gatewayReceipts.Should().HaveCount(2);
                gatewayReceipts.Should().ContainSingle(receipt => receipt.RequestId == transferRequestId && receipt.BytesTransferred == 0);
                gatewayReceipts.Should().ContainSingle(receipt => receipt.RequestId == $"{transferRequestId}-content" &&
                    receipt.BytesTransferred == oversizedBytes.Length);
                return true;
            }, ct);

            output.WriteLine(FormattableString.Invariant(
                $"Synthetic Kestrel MCP read: bytes={boundaryBytes.Length}, base64 bytes={inlineBlob.Blob.Length}, elapsed ms={inlineElapsed.TotalMilliseconds:F2}."));
            output.WriteLine(FormattableString.Invariant(
                $"Synthetic Kestrel MCP fallback: requested bytes={oversizedBytes.Length}, elapsed ms={fallbackElapsed.TotalMilliseconds:F2}."));
            output.WriteLine(FormattableString.Invariant(
                $"Synthetic Kestrel Gateway read: bytes={received.Length}, admission and transfer elapsed ms={transferElapsed.TotalMilliseconds:F2}."));

            async Task<(Guid FileId, Guid VersionId)> SeedReadyAsync(byte[] bytes, string name)
            {
                var objectId = await Upload(transfers, projectId, bytes, name);
                var created = await files.CreateAsync(new(objectId, $"{name}.bin", "application/octet-stream",
                    "fixture", $"{name}-file", projectId, ManagedFileCreateIntent.CreateNewFile), default);
                var fileId = created.FileId!.Value;
                var versionId = created.FileVersionId!.Value;
                var assessment = new FileSecurityAssessment(true, true, "boundary-fixture", "synthetic-policy", []);
                (await files.ApplySecurityAssessmentAsync(versionId, assessment, default)).Lifecycle.Should().Be(FileVersionLifecycle.Ready);
                var grant = new AuthorizationRuleUpsertRequest(Guid.NewGuid(), projectId, owner.Id.ToString("D"), "download",
                    AuthorizationEffect.Allow, "boundary-fixture", 0, "File", fileId.ToString("D"));
                await rights.UpsertExplicitGrantAsync(grant with { Id = Guid.NewGuid(), Right = "metadata" }, default);
                await rights.UpsertExplicitGrantAsync(grant, default);
                return (fileId, versionId);
            }

            async Task<BoundaryReceipt[]> ReadReceiptsAsync() => await receipts.OrderBy(receipt => receipt.RequestId)
                .Select(receipt => new BoundaryReceipt(receipt.SessionId, receipt.RequestId, receipt.BytesTransferred)).ToArrayAsync(ct);
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    private sealed record BoundaryReceipt(Guid SessionId, string RequestId, long BytesTransferred);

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
        const int maxRangeBytes = 64 * 1024;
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
                services.PostConfigure<ManagedTransferOptions>(options => options.MaxRangeBytes = maxRangeBytes);
            }));
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);

            var projectId = $"logical-download-{Guid.NewGuid():N}";
            var otherProjectId = $"{projectId}-other";
            var historicalBytes = "historical fixture content"u8.ToArray();
            var latestBytes = Enumerable.Repeat((byte)' ', maxRangeBytes + 1).ToArray();
            Guid fileId;
            Guid historicalVersionId;
            Guid latestVersionId;
            Guid historicalObjectId;
            string otherAdminToken;
            using (var seed = factory.Services.CreateScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
                var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
                var actorAccessor = seed.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
                var ownerActor = new ContextHubRequestActor(owner.TenantId, owner.Id, owner.Username, owner.Role,
                    [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage], [projectId], IsAuthenticated: true);
                actorAccessor.Current = ownerActor;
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
                latestVersionId = latest.FileVersionId!.Value;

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

                var otherAdmin = new TenantUser
                {
                    TenantId = owner.TenantId,
                    Username = $"other-download-admin-{Guid.NewGuid():N}",
                    DisplayName = "Other download test administrator",
                    Role = TenantUserRole.Admin,
                    Status = TenantUserStatus.Active
                };
                db.TenantUsers.Add(otherAdmin);
                await db.SaveChangesAsync();
                // Effective rights are stored under the actor's owner partition, including administrators.
                actorAccessor.Current = new ContextHubRequestActor(otherAdmin.TenantId, otherAdmin.Id, otherAdmin.Username,
                    otherAdmin.Role, [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [projectId], IsAuthenticated: true);
                try
                {
                    await rights.UpsertExplicitGrantAsync(new(null, projectId, otherAdmin.Id.ToString("D"), "download",
                        AuthorizationEffect.Allow, "integration-fixture", 0, "File", fileId.ToString("D")), CancellationToken.None);
                }
                finally
                {
                    actorAccessor.Current = ownerActor;
                }
                var security = seed.ServiceProvider.GetRequiredService<ITenantSecurityService>();
                var issued = await security.CreateTokenAsync(new(owner.TenantId, otherAdmin.Id, "Synthetic download boundary",
                    Scopes: [SecurityScopes.MemoryRead], AllowedProjectIds: [projectId]), CancellationToken.None);
                otherAdminToken = issued.PlainToken;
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

            using var otherClient = factory.CreateClient();
            otherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", otherAdminToken);
            using var independentlyCreated = await otherClient.PostAsJsonAsync(endpoint,
                request with { IdempotencyKey = "other-admin-download" });
            independentlyCreated.StatusCode.Should().Be(HttpStatusCode.OK);
            var otherSession = (await independentlyCreated.Content.ReadFromJsonAsync<LogicalFileDownloadSessionResult>())!;
            otherSession.SessionId.Should().NotBe(session.SessionId);
            using var otherRange = CreateRange(otherSession, "other-admin-range");
            using var otherContent = await otherClient.SendAsync(otherRange);
            otherContent.StatusCode.Should().Be(HttpStatusCode.OK);
            (await otherContent.Content.ReadAsByteArrayAsync()).Should().Equal(historicalBytes);

            using var verification = factory.Services.CreateScope();
            var database = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var ownerSession = database.ManagedTransferSessions.AsNoTracking().Where(row => row.Id == session.SessionId);
            var before = await ownerSession.SingleAsync();
            var ownerOperations = database.ManagedTransferOperationRecords.AsNoTracking()
                .Where(row => row.SessionId == session.SessionId);
            var originalReceipt = await ownerOperations.SingleAsync();

            using var crossOwnerRange = CreateRange(session, "historical-range");
            using var denied = await otherClient.SendAsync(crossOwnerRange);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            var deniedBody = await denied.Content.ReadAsStringAsync();
            deniedBody.Contains(session.Capability, StringComparison.Ordinal).Should().BeFalse();
            deniedBody.Contains(Encoding.UTF8.GetString(historicalBytes), StringComparison.Ordinal).Should().BeFalse();
            using var invalidCrossOwnerRange = CreateRange(session, "historical-range", offset: -1);
            using var invalidCrossOwner = await otherClient.SendAsync(invalidCrossOwnerRange);
            invalidCrossOwner.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            foreach (var (offset, length) in new (long Offset, int Length)[]
            {
                (-1, 1), (0, 0), (0, -1), (long.MaxValue, 1),
                (historicalBytes.LongLength, 1), (historicalBytes.LongLength - 1, 2)
            })
            {
                await AssertInvalidRangeAsync(session, "historical-range", offset, length);
            }

            var afterDenial = await ownerSession.SingleAsync();
            afterDenial.State.Should().Be(before.State);
            afterDenial.Revision.Should().Be(before.Revision);
            afterDenial.UsedBytes.Should().Be(before.UsedBytes);
            afterDenial.UpdatedAt.Should().Be(before.UpdatedAt);
            (await ownerOperations.ToArrayAsync()).Should().ContainSingle().Which.Id.Should().Be(originalReceipt.Id);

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

            var sessions = await database.ManagedTransferSessions.AsNoTracking()
                .Where(row => row.Operation == ManagedTransferOperation.Download && (row.ProjectId == projectId || row.ProjectId == otherProjectId))
                .ToArrayAsync();
            sessions.Select(row => row.Id).Should().BeEquivalentTo([session.SessionId, otherSession.SessionId]);
            var persisted = sessions.Single(row => row.Id == session.SessionId);
            persisted.FileVersionId.Should().Be(historicalVersionId);
            persisted.ManagedObjectId.Should().Be(historicalObjectId);
            persisted.UsedBytes.Should().Be(historicalBytes.Length);
            var legacyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session.Capability)));
            var versionInput = $"ContextHub.ManagedFile.PinnedDownloadCapability.v1|{historicalVersionId:D}|{session.Capability}";
            var versionHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(versionInput)));
            byte[] pinnedInput = [0xff, .. Encoding.ASCII.GetBytes(versionHash)];
            var expectedPinnedHash = Convert.ToHexStringLower(SHA256.HashData(pinnedInput));
            persisted.CapabilityHash.Should().Be(expectedPinnedHash).And.NotBe(legacyHash);

            var latestEndpoint = $"/api/files/{fileId:D}/versions/{latestVersionId:D}/downloads";
            using var limitCreated = await client.PostAsJsonAsync(latestEndpoint, request with { IdempotencyKey = "download-range-limit" });
            limitCreated.StatusCode.Should().Be(HttpStatusCode.OK);
            var limited = (await limitCreated.Content.ReadFromJsonAsync<LogicalFileDownloadSessionResult>())!;
            await AssertInvalidRangeAsync(limited, "range-limit", 0, maxRangeBytes + 1);
            var limitedAfterRejection = await database.ManagedTransferSessions.AsNoTracking().SingleAsync(row => row.Id == limited.SessionId);
            limitedAfterRejection.Revision.Should().Be(limited.Revision);
            limitedAfterRejection.UsedBytes.Should().Be(0);
            (await database.ManagedTransferOperationRecords.AsNoTracking()
                .Where(row => row.SessionId == limited.SessionId)
                .Select(row => row.RequestId).ToArrayAsync()).Should().Equal("download-range-limit");
            using var atLimit = CreateRange(limited, "range-limit", length: maxRangeBytes);
            using var atLimitResponse = await client.SendAsync(atLimit);
            atLimitResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            (await atLimitResponse.Content.ReadAsByteArrayAsync()).Should().Equal(latestBytes.Take(maxRangeBytes));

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

            async Task AssertInvalidRangeAsync(LogicalFileDownloadSessionResult download, string requestId, long offset, int length)
            {
                using var invalid = CreateRange(download, requestId, offset, length);
                using var response = await client.SendAsync(invalid);
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                response.Headers.CacheControl!.NoStore.Should().BeTrue();
                response.Headers.Location.Should().BeNull();
                response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
                var payload = await response.Content.ReadAsStringAsync();
                payload.Contains(download.Capability, StringComparison.Ordinal).Should().BeFalse();
                payload.Contains(Encoding.UTF8.GetString(historicalBytes), StringComparison.Ordinal).Should().BeFalse();
                using var problem = JsonDocument.Parse(payload);
                problem.RootElement.GetProperty("code").GetString().Should().Be("InvalidRange");
                problem.RootElement.TryGetProperty("detail", out _).Should().BeFalse();
            }

            HttpRequestMessage CreateRange(LogicalFileDownloadSessionResult download, string requestId, long offset = 0, int? length = null)
            {
                var path = FormattableString.Invariant($"{download.ResourcePath}/content?offset={offset}&length={length ?? historicalBytes.Length}");
                var message = new HttpRequestMessage(HttpMethod.Get, path);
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

    [DockerRequiredFact]
    public async Task Logical_attachment_streams_the_exact_version_and_records_each_range_without_disclosing_capability()
    {
        const int chunkBytes = 1024 * 1024;
        const int rangeBytes = 256 * 1024;
        const string fileName = "版本報告 (驗證).bin";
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
                    options.CurrentKeyId = "logical-attachment-fixture";
                    options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                });
                services.PostConfigure<ManagedTransferOptions>(options =>
                {
                    options.ChunkBytes = chunkBytes;
                    options.MaxRangeBytes = rangeBytes;
                });
            }));
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            using var seed = factory.Services.CreateScope();
            var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
            var projectId = $"logical-attachment-{Guid.NewGuid():N}";
            seed.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
                owner.TenantId, owner.Id, owner.Username, owner.Role,
                [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage], [projectId], IsAuthenticated: true);
            var transfers = seed.ServiceProvider.GetRequiredService<IManagedTransferService>();
            var files = seed.ServiceProvider.GetRequiredService<IManagedFileService>();
            var rights = seed.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();

            var historicalBytes = new byte[chunkBytes * 9 + 29];
            for (var index = 0; index < historicalBytes.Length; index++)
            {
                historicalBytes[index] = (byte)(index % 251);
            }
            var latestBytes = "latest attachment fixture"u8.ToArray();
            var historicalObjectId = await Upload(transfers, projectId, historicalBytes, "attachment-old");
            var historical = await files.CreateAsync(new(historicalObjectId, fileName, "application/octet-stream", "fixture",
                "attachment-old-file", projectId, ManagedFileCreateIntent.CreateNewFile), default);
            var fileId = historical.FileId!.Value;
            var historicalVersionId = historical.FileVersionId!.Value;
            var latestObjectId = await Upload(transfers, projectId, latestBytes, "attachment-new");
            var latest = await files.CreateAsync(new(latestObjectId, fileName, "application/octet-stream", "fixture",
                "attachment-new-file", projectId, ManagedFileCreateIntent.CreateNewVersion, fileId), default);
            var latestVersionId = latest.FileVersionId!.Value;
            latestVersionId.Should().NotBe(historicalVersionId);
            latest.FileId.Should().Be(fileId);
            latest.VersionNumber.Should().Be(2);
            var assessment = new FileSecurityAssessment(true, true, "attachment-scanner", "attachment-policy", []);
            (await files.ApplySecurityAssessmentAsync(historicalVersionId, assessment, default)).Lifecycle.Should().Be(FileVersionLifecycle.Ready);
            (await files.ApplySecurityAssessmentAsync(latestVersionId, assessment, default)).Lifecycle.Should().Be(FileVersionLifecycle.Ready);
            var downloadGrant = new AuthorizationRuleUpsertRequest(Guid.NewGuid(), projectId, owner.Id.ToString("D"), "download",
                AuthorizationEffect.Allow, "attachment-fixture", 0, "File", fileId.ToString("D"));
            await rights.UpsertExplicitGrantAsync(downloadGrant with { Id = Guid.NewGuid(), Right = "metadata" }, default);
            await rights.UpsertExplicitGrantAsync(downloadGrant, default);

            var request = new CreateLogicalFileDownloadRequest(projectId, "fixture review", "attachment-historical");
            var endpoint = $"/api/files/{fileId:D}/versions/{historicalVersionId:D}/download-content";
            using var post = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request) };
            using var response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            response.Headers.Location.Should().BeNull();
            response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
            response.Headers.Should().NotContain(header => header.Key == "X-ContextHub-Capability" || header.Key == "X-Transfer-Revision");
            response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
            response.Content.Headers.ContentDisposition.FileNameStar.Should().Be(fileName);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
            response.Content.Headers.ContentLength.Should().Be(historicalBytes.LongLength);
            await using var body = await response.Content.ReadAsStreamAsync();
            var digest = await SHA256.HashDataAsync(body);
            Convert.ToHexStringLower(digest).Should().Be(Convert.ToHexStringLower(SHA256.HashData(historicalBytes)));

            using var malformed = await client.PostAsJsonAsync(endpoint, request with { Purpose = " ", IdempotencyKey = "missing-purpose" });
            malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var wrongProject = await client.PostAsJsonAsync(endpoint,
                request with { ProjectId = projectId + "-other", IdempotencyKey = "wrong-project" });
            await AssertUnavailableAsync(wrongProject);
            using var missingPin = await client.PostAsJsonAsync($"/api/files/{fileId:D}/versions/{Guid.NewGuid():D}/download-content",
                request with { IdempotencyKey = "missing-pin" });
            await AssertUnavailableAsync(missingPin);
            await rights.UpsertExplicitGrantAsync(downloadGrant with { Effect = AuthorizationEffect.Deny, ExpectedRevision = 1 }, default);
            using var forbidden = await client.PostAsJsonAsync(endpoint, request with { IdempotencyKey = "denied-attachment" });
            await AssertUnavailableAsync(forbidden);

            var sessions = await db.ManagedTransferSessions.AsNoTracking()
                .Where(session => session.ProjectId == projectId && session.Operation == ManagedTransferOperation.Download)
                .ToListAsync();
            var persisted = sessions.Should().ContainSingle().Which;
            persisted.FileVersionId.Should().Be(historicalVersionId);
            persisted.ManagedObjectId.Should().Be(historicalObjectId);
            persisted.UsedBytes.Should().Be(historicalBytes.LongLength);
            var receipts = await db.ManagedTransferOperationRecords.AsNoTracking()
                .Where(operation => operation.SessionId == persisted.Id).ToListAsync();
            receipts.Should().ContainSingle(operation => operation.RequestId == request.IdempotencyKey && operation.BytesTransferred == 0);
            var ranges = receipts.Where(operation => operation.BytesTransferred > 0).ToArray();
            ranges.Length.Should().BeGreaterThan(1);
            ranges.Should().OnlyContain(operation => operation.BytesTransferred <= rangeBytes);
            ranges.Sum(operation => operation.BytesTransferred).Should().Be(historicalBytes.LongLength);
            ranges.Select(operation => operation.RequestId).Should().OnlyHaveUniqueItems();
            persisted.Revision.Should().Be(1 + ranges.LongLength);

            static async Task AssertUnavailableAsync(HttpResponseMessage unavailable)
            {
                unavailable.StatusCode.Should().Be(HttpStatusCode.NotFound);
                unavailable.Headers.CacheControl!.NoStore.Should().BeTrue();
                unavailable.Headers.Location.Should().BeNull();
                unavailable.Content.Headers.ContentDisposition.Should().BeNull();
                (await unavailable.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
            }
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    [DockerRequiredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Interrupted_logical_attachment_accounts_only_for_the_committed_first_range(bool cancelRequest)
        => VerifyInterruptedAttachmentAsync(cancelRequest ? AttachmentFault.LaterRangeCancelled : AttachmentFault.LaterRangeMissing);

    [DockerRequiredFact]
    public Task Unavailable_first_attachment_range_returns_an_opaque_problem_without_accounting_bytes()
        => VerifyInterruptedAttachmentAsync(AttachmentFault.FirstRangeUnavailable);

    private async Task VerifyInterruptedAttachmentAsync(AttachmentFault fault)
    {
        const int chunkBytes = 64 * 1024;
        const string requestId = "partial-attachment";
        const string fileName = "partial-attachment.bin";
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
                    options.CurrentKeyId = "partial-attachment-fixture";
                    options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                });
                services.PostConfigure<ManagedTransferOptions>(options =>
                {
                    options.ChunkBytes = chunkBytes;
                    options.MaxRangeBytes = chunkBytes;
                });
                services.AddSingleton(provider => new InterruptedRangeStore(
                    ActivatorUtilities.CreateInstance<FileSystemManagedObjectStore>(provider)));
                services.AddSingleton<IManagedObjectStore>(provider => provider.GetRequiredService<InterruptedRangeStore>());
            }));
            using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            using var seed = factory.Services.CreateScope();
            var database = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var owner = await database.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
            var projectId = $"partial-attachment-{Guid.NewGuid():N}";
            seed.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
                owner.TenantId, owner.Id, owner.Username, owner.Role,
                [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage], [projectId], IsAuthenticated: true);
            var transfers = seed.ServiceProvider.GetRequiredService<IManagedTransferService>();
            var files = seed.ServiceProvider.GetRequiredService<IManagedFileService>();
            var rights = seed.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
            var bytes = RandomNumberGenerator.GetBytes(chunkBytes + 13);
            var objectId = await Upload(transfers, projectId, bytes, requestId);
            var file = await files.CreateAsync(new(objectId, fileName, "application/octet-stream", "fixture",
                requestId, projectId, ManagedFileCreateIntent.CreateNewFile), default);
            var fileId = file.FileId!.Value;
            var versionId = file.FileVersionId!.Value;
            var assessment = new FileSecurityAssessment(true, true, "attachment-scanner", "attachment-policy", []);
            (await files.ApplySecurityAssessmentAsync(versionId, assessment, default)).Lifecycle.Should().Be(FileVersionLifecycle.Ready);
            var grant = new AuthorizationRuleUpsertRequest(Guid.NewGuid(), projectId, owner.Id.ToString("D"), "download",
                AuthorizationEffect.Allow, "attachment-fixture", 0, "File", fileId.ToString("D"));
            await rights.UpsertExplicitGrantAsync(grant with { Id = Guid.NewGuid(), Right = "metadata" }, default);
            await rights.UpsertExplicitGrantAsync(grant, default);

            var store = factory.Services.GetRequiredService<InterruptedRangeStore>();
            var storageId = await database.ManagedObjects.Where(item => item.Id == objectId)
                .Select(item => item.StorageId).SingleAsync();
            store.InterruptedStorageId = storageId;
            store.FailFirstRead = fault == AttachmentFault.FirstRangeUnavailable;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var post = new HttpRequestMessage(HttpMethod.Post, $"/api/files/{fileId:D}/versions/{versionId:D}/download-content")
            {
                Content = JsonContent.Create(new CreateLogicalFileDownloadRequest(projectId, "fixture review", requestId))
            };
            using var response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (fault == AttachmentFault.FirstRangeUnavailable)
            {
                await AssertOpaqueStorageProblemAsync(response, bytes.LongLength, fileName, storageId, storage.FullName, deadline.Token);
                store.FirstReadFailed.Should().BeTrue();
                store.SecondReadEntered.Task.IsCompleted.Should().BeFalse();
            }
            else
            {
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                response.Content.Headers.ContentLength.Should().Be(bytes.LongLength);
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                var firstRange = new byte[chunkBytes];
                await stream.ReadExactlyAsync(firstRange, deadline.Token);
                firstRange.Should().Equal(bytes.Take(chunkBytes));
                await store.SecondReadEntered.Task.WaitAsync(deadline.Token);

                if (fault == AttachmentFault.LaterRangeCancelled)
                {
                    response.Dispose();
                    await store.SecondReadCancelled.Task.WaitAsync(deadline.Token);
                }
                else
                {
                    store.ReturnMissing.TrySetResult();
                    var interruption = await Record.ExceptionAsync(() => stream.CopyToAsync(Stream.Null, deadline.Token));
                    interruption.Should().Match<Exception>(failure =>
                        failure is IOException || failure is HttpRequestException || failure is OperationCanceledException);
                    deadline.IsCancellationRequested.Should().BeFalse();
                }
            }

            var expectedCommittedRanges = fault == AttachmentFault.FirstRangeUnavailable ? 0 : 1;
            var sessionId = await database.ManagedTransferSessions.AsNoTracking()
                .Where(session => session.ProjectId == projectId && session.Operation == ManagedTransferOperation.Download)
                .Select(session => session.Id).SingleAsync(deadline.Token);
            await database.ExecuteInTransactionAsync(async ct =>
            {
                // Wait for the interrupted range's transaction to leave the session lock before reading the ledger.
                await database.AcquireTransactionLockAsync(ManagedTransferService.SessionLockKey(sessionId), ct);
                var persisted = await database.ManagedTransferSessions.AsNoTracking().SingleAsync(session => session.Id == sessionId, ct);
                persisted.FileVersionId.Should().Be(versionId);
                persisted.ManagedObjectId.Should().Be(objectId);
                persisted.UsedBytes.Should().Be(expectedCommittedRanges * chunkBytes);
                persisted.Revision.Should().Be(1 + expectedCommittedRanges);
                var receipts = await database.ManagedTransferOperationRecords.AsNoTracking()
                    .Where(operation => operation.SessionId == sessionId).ToListAsync(ct);
                receipts.Should().HaveCount(1 + expectedCommittedRanges);
                receipts.Should().ContainSingle(operation => operation.RequestId == requestId && operation.BytesTransferred == 0);
                receipts.Count(operation => operation.BytesTransferred == chunkBytes).Should().Be(expectedCommittedRanges);
                return true;
            }, deadline.Token);
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    private static async Task AssertOpaqueStorageProblemAsync(
        HttpResponseMessage response, long fileLength, string fileName, string storageId, string storagePath, CancellationToken ct)
    {
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.Pragma.Select(directive => directive.Name).Should().Equal("no-cache");
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        response.Headers.Location.Should().BeNull();
        response.Headers.Should().NotContain(header => header.Key == "X-ContextHub-Capability" || header.Key == "X-Transfer-Revision");
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        response.Content.Headers.ContentDisposition.Should().BeNull();
        response.Content.Headers.ContentLength.Should().NotBe(fileLength);
        var body = await response.Content.ReadAsStringAsync(ct);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(503);
        problem.RootElement.GetProperty("title").GetString().Should().Be("Managed file download is unavailable.");
        problem.RootElement.TryGetProperty("detail", out _).Should().BeFalse();
        body.Should().NotContain(InterruptedRangeStore.ProviderFailureDetail)
            .And.NotContain(storageId).And.NotContain(storagePath).And.NotContain(fileName);
    }

    private enum AttachmentFault
    {
        FirstRangeUnavailable,
        LaterRangeCancelled,
        LaterRangeMissing
    }

    private sealed class InterruptedRangeStore(IManagedObjectStore inner) : IManagedObjectStore
    {
        public const string ProviderFailureDetail = "synthetic provider first-range failure";
        public string? InterruptedStorageId { get; set; }
        public bool FailFirstRead { get; set; }
        public bool FirstReadFailed { get; private set; }
        public TaskCompletionSource SecondReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondReadCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReturnMissing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PutChunkAsync(string storageId, int chunkIndex, ReadOnlyMemory<byte> content, CancellationToken ct)
            => inner.PutChunkAsync(storageId, chunkIndex, content, ct);

        public Task PutChunkAsync(ManagedChunkAddress address, ReadOnlyMemory<byte> content, CancellationToken ct)
            => inner.PutChunkAsync(address, content, ct);

        public Task<int> ReadChunkAsync(string storageId, int chunkIndex, Memory<byte> destination, CancellationToken ct)
            => ReadChunkAsync(new ManagedChunkAddress(storageId, chunkIndex), destination, ct);

        public async Task<int> ReadChunkAsync(ManagedChunkAddress address, Memory<byte> destination, CancellationToken ct)
        {
            if (FailFirstRead && address.StorageId == InterruptedStorageId && address.ChunkIndex == 0)
            {
                FirstReadFailed = true;
                throw new IOException(ProviderFailureDetail);
            }

            if (address.StorageId != InterruptedStorageId || address.ChunkIndex != 1)
                return await inner.ReadChunkAsync(address, destination, ct);

            SecondReadEntered.TrySetResult();
            try
            {
                await ReturnMissing.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
                throw new FileNotFoundException();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                SecondReadCancelled.TrySetResult();
                throw;
            }
        }

        public Task<bool> ChunkExistsAsync(string storageId, int chunkIndex, CancellationToken ct)
            => inner.ChunkExistsAsync(storageId, chunkIndex, ct);

        public Task<bool> ChunkExistsAsync(ManagedChunkAddress address, CancellationToken ct)
            => inner.ChunkExistsAsync(address, ct);

        public Task DeleteObjectAsync(string storageId, CancellationToken ct)
            => inner.DeleteObjectAsync(storageId, ct);
    }

    private static async Task<Guid> Upload(IManagedTransferService transfers, string projectId, byte[] bytes, string key)
    {
        var session = await transfers.CreateUploadAsync(new(projectId, bytes.Length, "test", $"{key}-upload"), CancellationToken.None);
        var revision = session.Revision;
        for (var offset = 0; offset < bytes.Length; offset += session.ChunkBytes)
        {
            var index = offset / session.ChunkBytes;
            var part = bytes.AsMemory(offset, Math.Min(session.ChunkBytes, bytes.Length - offset)).ToArray();
            var hash = Convert.ToHexStringLower(SHA256.HashData(part));
            var chunk = await transfers.UploadChunkAsync(new(session.SessionId, session.Capability, revision, $"{key}-chunk-{index}", index,
                part, hash), CancellationToken.None);
            revision = chunk.Revision;
        }
        await transfers.CompleteUploadAsync(session.SessionId, session.Capability, revision, $"{key}-complete", CancellationToken.None);
        return session.Object.ObjectId;
    }
}
