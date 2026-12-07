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
            db.TenantUsers.Add(owner);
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

            var loginToken = await ReadFormTokenAsync(browser, "/login", ct);
            using var loginForm = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = loginToken,
                ["Username"] = owner.Username,
                ["Password"] = password,
                ["ReturnUrl"] = "/files"
            });
            using var login = await browser.PostAsync("/account/login", loginForm, ct);
            login.StatusCode.Should().Be(HttpStatusCode.Redirect);
            login.Headers.Location!.OriginalString.Should().Be("/files");
            var token = await ReadFormTokenAsync(browser, "/files", ct);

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

            using var downloadForm = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["ProjectId"] = projectId,
                ["Purpose"] = purpose
            });
            using var download = await browser.PostAsync($"/files/{asset.Id:D}/versions/{version.Id:D}/download", downloadForm, ct);
            download.StatusCode.Should().Be(HttpStatusCode.OK);
            download.Headers.CacheControl!.NoStore.Should().BeTrue();
            download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
            download.Content.Headers.ContentLength.Should().Be(bytes.Length);
            var received = await download.Content.ReadAsByteArrayAsync(ct);
            received.Should().Equal(bytes);
            Digest(received).Should().Be(sha256);
        }
        finally
        {
            storage.Delete(recursive: true);
        }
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
