extern alias dashboard;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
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
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class DashboardManagedFileResumeTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Dashboard_upload_recovers_a_committed_chunk_and_downloads_the_registered_exact_version()
    {
        const int chunkBytes = 64 * 1024;
        const string fileName = "broker-resume.bin";
        const string purpose = "synthetic broker resume verification";
        var projectId = $"broker-resume-{Guid.NewGuid():N}";
        var storage = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "managed-storage-tests", projectId));
        try
        {
            await using var backend = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.PostConfigure<ManagedObjectStorageOptions>(options =>
                {
                    options.Enabled = true;
                    options.RootPath = storage.FullName;
                });
                services.PostConfigure<ManagedTransferOptions>(options => options.ChunkBytes = chunkBytes);
                services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
                {
                    options.CurrentKeyId = "broker-resume-fixture";
                    options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                });
            }));
            backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            using var backendHttp = backend.CreateClient();
            using var seed = backend.Services.CreateScope();
            var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var ct = timeout.Token;
            var serviceUser = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin", ct);
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var now = DateTimeOffset.UtcNow;
            var owner = new TenantUser
            {
                TenantId = serviceUser.TenantId,
                Username = projectId,
                DisplayName = "Synthetic upload owner",
                Email = $"{projectId}@example.test",
                PasswordHash = new PasswordHasher<object>().HashPassword(new object(), password),
                Role = TenantUserRole.Admin,
                Status = TenantUserStatus.Active,
                CreatedAt = now,
                UpdatedAt = now
            };
            var otherPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var other = new TenantUser
            {
                TenantId = serviceUser.TenantId,
                Username = $"{projectId}-other",
                DisplayName = "Synthetic ungranted tenant administrator",
                Email = $"{projectId}-other@example.test",
                PasswordHash = new PasswordHasher<object>().HashPassword(new object(), otherPassword),
                Role = TenantUserRole.Admin,
                Status = TenantUserStatus.Active,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.TenantUsers.AddRange(owner, other);
            await db.SaveChangesAsync(ct);

            await using var dashboardFactory = new WebApplicationFactory<dashboard::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSolutionRelativeContentRoot("src/Memory.Dashboard", "ContextHub.slnx");
                builder.UseSetting("ConnectionStrings:Postgres", environment.PostgresConnectionString);
                builder.UseSetting("Dashboard:BaseUrl", backendHttp.BaseAddress!.AbsoluteUri);
                builder.UseSetting("Dashboard:ApiToken", MemoryApplicationFactory.TestBootstrapToken);
                builder.ConfigureServices(services => services.AddDataProtection().UseEphemeralDataProtectionProvider());
            });
            using var browser = dashboardFactory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://dashboard.test"),
                AllowAutoRedirect = false
            });

            using var otherBrowser = dashboardFactory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://dashboard.test"),
                AllowAutoRedirect = false
            });
            var tenantSlug = await db.Tenants.AsNoTracking().Where(tenant => tenant.Id == owner.TenantId)
                .Select(tenant => tenant.Slug).SingleAsync(ct);
            var token = await SignInAsync(browser, owner.Username, password, tenantSlug, ct);
            var otherToken = await SignInAsync(otherBrowser, other.Username, otherPassword, tenantSlug, ct);

            var bytes = Enumerable.Range(0, chunkBytes + 17).Select(index => (byte)(index % 251)).ToArray();
            var sha256 = Digest(bytes);
            using var admit = CreateUploadRequest(HttpMethod.Post, "/files/uploads/admit", token);
            admit.Content = JsonContent.Create(new
            {
                projectId,
                fileName,
                contentType = "application/octet-stream",
                purpose,
                plaintextSha256 = sha256,
                plaintextLength = bytes.Length,
                requestId = Guid.NewGuid().ToString("N"),
                intent = nameof(ManagedFileCreateIntent.CreateNewFile)
            });
            using var admittedResponse = await browser.SendAsync(admit, ct);
            var admitted = await ReadReceiptAsync<AdmissionReceipt>(admittedResponse, ct);
            admitted.Outcome.Should().Be(nameof(ManagedFileUploadAdmissionOutcome.UploadRequired));
            admitted.Ticket.Should().NotBeNullOrWhiteSpace();
            admitted.ChunkBytes.Should().Be(chunkBytes);
            admittedResponse.Headers.CacheControl!.NoStore.Should().BeTrue();

            using var firstChunk = CreateChunkRequest(0, bytes[..chunkBytes], token, admitted.Ticket, admitted.Revision);
            var lostResponse = await Assert.ThrowsAsync<HttpRequestException>(() => LoseSuccessfulResponseAsync(browser, firstChunk, ct));
            lostResponse.HttpRequestError.Should().Be(HttpRequestError.ResponseEnded);

            // Verify the server's committed state independently before asking the broker to recover.
            var uploads = db.ManagedTransferSessions.AsNoTracking().Where(session =>
                session.ProjectId == projectId && session.Operation == ManagedTransferOperation.Upload);
            var committed = await uploads.SingleAsync(ct);
            committed.TenantId.Should().Be(owner.TenantId);
            committed.OwnerUserId.Should().Be(owner.Id);
            committed.UsedBytes.Should().Be(chunkBytes);
            committed.Revision.Should().Be(admitted.Revision + 1);
            var receipts = db.ManagedTransferOperationRecords.AsNoTracking().Where(receipt => receipt.SessionId == committed.Id);
            (await receipts.Where(receipt => receipt.BytesTransferred > 0).ToArrayAsync(ct))
                .Should().ContainSingle().Which.BytesTransferred.Should().Be(chunkBytes);

            using var statusRequest = CreateUploadRequest(HttpMethod.Post, "/files/uploads/status", token, admitted.Ticket);
            using var statusResponse = await browser.SendAsync(statusRequest, ct);
            var status = await ReadReceiptAsync<StatusReceipt>(statusResponse, ct);
            status.Should().Be(new StatusReceipt(nameof(ManagedTransferSessionState.Active), committed.Revision, chunkBytes, bytes.Length));

            using var secondChunk = CreateChunkRequest(1, bytes[(int)status.UsedBytes..], token, admitted.Ticket, status.Revision);
            using var secondResponse = await browser.SendAsync(secondChunk, ct);
            var second = await ReadReceiptAsync<ChunkReceipt>(secondResponse, ct);
            second.Should().Be(new ChunkReceipt(status.Revision + 1, bytes.Length - chunkBytes));

            var registered = await CompleteAsync(browser, token, admitted.Ticket, second.Revision, ct);
            registered.Outcome.Should().Be(nameof(ManagedFileCreateOutcome.Created));
            registered.FileId.Should().NotBeEmpty();
            registered.FileVersionId.Should().NotBeEmpty();
            var completed = await uploads.SingleAsync(ct);
            completed.Id.Should().Be(committed.Id);
            completed.State.Should().Be(ManagedTransferSessionState.Completed);
            completed.Revision.Should().Be(second.Revision + 1);
            completed.UsedBytes.Should().Be(bytes.Length);
            (await receipts.OrderBy(receipt => receipt.BytesTransferred).Select(receipt => receipt.BytesTransferred).ToArrayAsync(ct))
                .Should().Equal(0, 0, bytes.Length - chunkBytes, chunkBytes);

            var asset = await db.FileAssets.AsNoTracking().SingleAsync(file => file.ProjectId == projectId, ct);
            asset.Id.Should().Be(registered.FileId);
            asset.OwnerUserId.Should().Be(owner.Id);
            var version = await db.FileVersions.AsNoTracking().SingleAsync(item => item.FileAssetId == asset.Id, ct);
            version.Id.Should().Be(registered.FileVersionId);
            version.ContentSha256.Should().Be(sha256);

            // Complete the synthetic scan and grant explicit reads on this test file only.
            seed.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
                owner.TenantId, owner.Id, owner.Username, owner.Role,
                [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SecurityManage], [projectId], IsAuthenticated: true);
            var files = seed.ServiceProvider.GetRequiredService<IManagedFileService>();
            var assessment = new FileSecurityAssessment(true, true, "broker-resume-fixture", "synthetic-policy", []);
            (await files.ApplySecurityAssessmentAsync(version.Id, assessment, ct)).Lifecycle.Should().Be(FileVersionLifecycle.Ready);
            var rights = seed.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
            var grant = new AuthorizationRuleUpsertRequest(Guid.NewGuid(), projectId, owner.Id.ToString("D"), "download",
                AuthorizationEffect.Allow, "broker-resume-fixture", 0, "File", asset.Id.ToString("D"));
            await rights.UpsertExplicitGrantAsync(grant with { Id = Guid.NewGuid(), Right = "metadata" }, ct);
            await rights.UpsertExplicitGrantAsync(grant, ct);
            (await CompleteAsync(browser, token, admitted.Ticket, second.Revision, ct)).Should().Be(registered);
            (await db.FileAccessEvents.AsNoTracking().CountAsync(item => item.FileAssetId == asset.Id &&
                item.FileVersionId == version.Id && item.ReasonCode.StartsWith("Created:dashboard-file-upload-register-"), ct)).Should().Be(1);

            const string latestPurpose = "synthetic latest file verification";
            var latestBytes = "synthetic second version, distinct from the historical bytes"u8.ToArray();
            var latestDigest = Digest(latestBytes);
            using var append = CreateUploadRequest(HttpMethod.Post, "/files/uploads/admit", token);
            append.Content = JsonContent.Create(new
            {
                projectId,
                fileName,
                contentType = "application/octet-stream",
                purpose = latestPurpose,
                plaintextSha256 = latestDigest,
                plaintextLength = latestBytes.Length,
                requestId = Guid.NewGuid().ToString("N"),
                intent = nameof(ManagedFileCreateIntent.CreateNewVersion),
                existingFileId = asset.Id
            });
            using var appendResponse = await browser.SendAsync(append, ct);
            var admittedVersion = await ReadReceiptAsync<AdmissionReceipt>(appendResponse, ct);
            admittedVersion.Outcome.Should().Be(nameof(ManagedFileUploadAdmissionOutcome.UploadRequired));
            admittedVersion.Ticket.Should().NotBeNullOrWhiteSpace();

            using var appendChunk = CreateChunkRequest(0, latestBytes, token, admittedVersion.Ticket, admittedVersion.Revision);
            using var appendChunkResponse = await browser.SendAsync(appendChunk, ct);
            var appendedChunk = await ReadReceiptAsync<ChunkReceipt>(appendChunkResponse, ct);
            appendedChunk.Should().Be(new ChunkReceipt(admittedVersion.Revision + 1, latestBytes.Length));

            using var appendComplete = CreateUploadRequest(HttpMethod.Post, "/files/uploads/complete", token,
                admittedVersion.Ticket, appendedChunk.Revision);
            var lostAppendResponse = await Assert.ThrowsAsync<HttpRequestException>(() =>
                LoseSuccessfulResponseAsync(browser, appendComplete, ct));
            lostAppendResponse.HttpRequestError.Should().Be(HttpRequestError.ResponseEnded);

            var fileVersions = db.FileVersions.AsNoTracking().Where(item => item.FileAssetId == asset.Id);
            var latestVersion = await fileVersions.SingleAsync(item => item.Id != version.Id, ct);
            latestVersion.VersionNumber.Should().Be(2);
            latestVersion.ContentSha256.Should().Be(latestDigest);
            (await CompleteAsync(browser, token, admittedVersion.Ticket, appendedChunk.Revision, ct))
                .Should().Be(new RegistrationReceipt(nameof(ManagedFileCreateOutcome.Created), asset.Id, latestVersion.Id));
            (await db.FileAssets.AsNoTracking().CountAsync(file => file.ProjectId == projectId, ct)).Should().Be(1);
            (await fileVersions.CountAsync(ct)).Should().Be(2);
            (await db.FileAccessEvents.AsNoTracking().CountAsync(item => item.FileAssetId == asset.Id &&
                item.FileVersionId == latestVersion.Id && item.ReasonCode.StartsWith("Created:dashboard-file-upload-register-"), ct)).Should().Be(1);
            var latestId = latestVersion.Id;
            (await files.ApplySecurityAssessmentAsync(latestId, assessment, ct)).Lifecycle.Should().Be(FileVersionLifecycle.Ready);

            await AssertDownloadAsync(browser, token, version.Id, purpose, bytes);
            await AssertDownloadAsync(browser, token, latestId, latestPurpose, latestBytes);

            var downloads = db.ManagedTransferSessions.AsNoTracking().Where(session =>
                session.ProjectId == projectId && session.Operation == ManagedTransferOperation.Download);
            var successful = await downloads.ToArrayAsync(ct);
            successful.Should().HaveCount(2).And.OnlyContain(download => download.OwnerUserId == owner.Id && download.TenantId == owner.TenantId);
            successful.Should().ContainSingle(download =>
                download.FileVersionId == version.Id && download.Purpose == purpose && download.UsedBytes == bytes.Length);
            successful.Should().ContainSingle(download =>
                download.FileVersionId == latestId && download.Purpose == latestPurpose && download.UsedBytes == latestBytes.Length);
            var operationCount = await db.ManagedTransferOperationRecords.CountAsync(record =>
                downloads.Any(download => download.Id == record.SessionId), ct);
            operationCount.Should().BeGreaterThan(0);

            using var denial = await DownloadVersionAsync(otherBrowser, otherToken, asset.Id, version.Id, projectId, purpose, ct);
            denial.StatusCode.Should().Be(HttpStatusCode.Redirect);
            denial.Headers.Location!.OriginalString.Should().Be("/files?downloadStatus=unavailable");
            denial.Headers.CacheControl!.NoStore.Should().BeTrue();
            denial.Content.Headers.ContentDisposition.Should().BeNull();
            (await denial.Content.ReadAsByteArrayAsync(ct)).Should().BeEmpty();
            (await downloads.Select(download => download.Id).ToArrayAsync(ct)).Should().BeEquivalentTo(successful.Select(download => download.Id));
            (await db.ManagedTransferOperationRecords.CountAsync(record =>
                downloads.Any(download => download.Id == record.SessionId), ct)).Should().Be(operationCount);

            async Task AssertDownloadAsync(HttpClient client, string formToken, Guid versionId, string use, byte[] expected)
            {
                using var response = await DownloadVersionAsync(client, formToken, asset.Id, versionId, projectId, use, ct);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                response.Headers.CacheControl!.NoStore.Should().BeTrue();
                response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
                response.Content.Headers.ContentLength.Should().Be(expected.Length);
                var received = await response.Content.ReadAsByteArrayAsync(ct);
                received.Should().Equal(expected);
                Digest(received).Should().Be(Digest(expected));
            }
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    private static async Task<string> SignInAsync(HttpClient client, string username, string password, string tenantSlug, CancellationToken ct)
    {
        var loginToken = await ReadFormTokenAsync(client, "/login", ct);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginToken,
            ["TenantSlug"] = tenantSlug,
            ["Username"] = username,
            ["Password"] = password,
            ["ReturnUrl"] = "/files"
        });
        using var login = await client.PostAsync("/account/login", form, ct);
        login.StatusCode.Should().Be(HttpStatusCode.Redirect);
        login.Headers.Location!.OriginalString.Should().Be("/files");
        return await ReadFormTokenAsync(client, "/files", ct);
    }

    private static async Task<HttpResponseMessage> DownloadVersionAsync(HttpClient client, string token, Guid fileId, Guid versionId,
        string projectId, string purpose, CancellationToken ct)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["ProjectId"] = projectId,
            ["Purpose"] = purpose
        });
        return await client.PostAsync($"/files/{fileId:D}/versions/{versionId:D}/download", form, ct);
    }

    private static async Task<string> ReadFormTokenAsync(HttpClient browser, string path, CancellationToken ct)
    {
        var html = await browser.GetStringAsync(path, ct);
        var match = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
        match.Success.Should().BeTrue();
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static HttpRequestMessage CreateUploadRequest(HttpMethod method, string path, string token, string? ticket = null, long? revision = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("RequestVerificationToken", token);
        if (ticket is not null) request.Headers.Add("X-Upload-Ticket", ticket);
        if (revision.HasValue) request.Headers.Add("X-Upload-Revision", revision.Value.ToString(CultureInfo.InvariantCulture));
        return request;
    }

    private static HttpRequestMessage CreateChunkRequest(int index, byte[] bytes, string token, string ticket, long revision)
    {
        var request = CreateUploadRequest(HttpMethod.Put, $"/files/uploads/chunks/{index}", token, ticket, revision);
        request.Headers.Add("X-Content-SHA256", Digest(bytes));
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return request;
    }

    private static async Task LoseSuccessfulResponseAsync(HttpClient browser, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await browser.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        throw new HttpRequestException(HttpRequestError.ResponseEnded, "Synthetic response loss after the broker accepted the chunk.");
    }

    private static async Task<RegistrationReceipt> CompleteAsync(HttpClient browser, string token, string ticket, long revision, CancellationToken ct)
    {
        using var request = CreateUploadRequest(HttpMethod.Post, "/files/uploads/complete", token, ticket, revision);
        using var response = await browser.SendAsync(request, ct);
        return await ReadReceiptAsync<RegistrationReceipt>(response, ct);
    }

    private static async Task<T> ReadReceiptAsync<T>(HttpResponseMessage response, CancellationToken ct) where T : class
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<T>(ct)
            ?? throw new InvalidDataException("Dashboard upload returned an empty receipt.");
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed record AdmissionReceipt(string Outcome, string Ticket, int ChunkBytes, long Revision);
    private sealed record StatusReceipt(string State, long Revision, long UsedBytes, long TotalBytes);
    private sealed record ChunkReceipt(long Revision, long BytesTransferred);
    private sealed record RegistrationReceipt(string Outcome, Guid FileId, Guid FileVersionId);
}
