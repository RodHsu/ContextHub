using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.DashboardTests;

public sealed class DashboardFileUploadEndpointTests
{
    private static readonly Guid TenantId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid UserId = Guid.Parse("10000000-0000-0000-0000-000000000005");
    private static readonly byte[] FixtureBytes = [3, 7, 9, 100];
    private static readonly string FixtureHash = Convert.ToHexStringLower(SHA256.HashData(FixtureBytes));
    private const string Project = "review-files";
    private const string FileName = "經辦報告.bin";

    [Fact]
    public async Task An_upload_keeps_its_provider_capability_server_side_and_registers_a_verified_object()
    {
        var upstream = new FixtureUploadClient();
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var auth = await ReadTokenAsync(client, UserId);
        var ticket = await AdmitAsync(client, auth);

        using var chunk = await WriteChunkAsync(client, auth, ticket);
        chunk.StatusCode.Should().Be(HttpStatusCode.OK);
        using var complete = await CompleteAsync(client, auth, ticket);
        complete.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await complete.Content.ReadFromJsonAsync<JsonElement>();

        payload.GetProperty("outcome").GetString().Should().Be("Created");
        payload.GetProperty("fileId").GetGuid().Should().Be(upstream.FileId);
        AssertNoProviderData(payload.GetRawText());
        upstream.Registered.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            ProjectId = Project,
            FileName,
            Purpose = "核對報表",
            ManagedObjectId = upstream.ObjectId,
            Intent = ManagedFileCreateIntent.CreateNewFile
        });

        using var replay = await CompleteAsync(client, auth, ticket);
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        upstream.CompletedCount.Should().Be(1);
        upstream.Registered.Should().HaveCount(2);
        upstream.Registered.Select(request => request.IdempotencyKey).Distinct().Should().ContainSingle();
    }

    [Theory]
    [InlineData(ManagedFileCreateOutcome.Created)]
    [InlineData(ManagedFileCreateOutcome.ExactDuplicate)]
    public async Task Append_upload_requires_a_created_receipt_for_its_original_file(ManagedFileCreateOutcome firstOutcome)
    {
        var selectedFileId = Guid.NewGuid();
        var upstream = new FixtureUploadClient { RegistrationOutcome = firstOutcome };
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var auth = await ReadTokenAsync(client, UserId);
        var ticket = await AdmitAsync(client, auth, selectedFileId);
        using var chunk = await WriteChunkAsync(client, auth, ticket);
        chunk.EnsureSuccessStatusCode();

        using var first = await CompleteAsync(client, auth, ticket);
        var originalRequest = upstream.Registered.Should().ContainSingle().Which;
        originalRequest.ProjectId.Should().Be(Project);
        originalRequest.Intent.Should().Be(ManagedFileCreateIntent.CreateNewVersion);
        originalRequest.ExistingFileId.Should().Be(selectedFileId);

        if (firstOutcome == ManagedFileCreateOutcome.ExactDuplicate)
        {
            first.StatusCode.Should().Be(HttpStatusCode.OK);
            var duplicate = await first.Content.ReadFromJsonAsync<JsonElement>();
            duplicate.GetProperty("outcome").GetString().Should().Be("ExactDuplicate");
            duplicate.GetProperty("fileId").GetGuid().Should().Be(upstream.FileId);
            AssertNoProviderData(duplicate.GetRawText());
            return;
        }

        await AssertOpaqueUnavailableAsync(first);
        upstream.RegisteredFileId = selectedFileId;
        using var replay = await CompleteAsync(client, auth, ticket);
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        replay.Headers.CacheControl!.NoStore.Should().BeTrue();
        var confirmed = await replay.Content.ReadFromJsonAsync<JsonElement>();
        confirmed.GetProperty("outcome").GetString().Should().Be("Created");
        confirmed.GetProperty("fileId").GetGuid().Should().Be(selectedFileId);
        confirmed.GetProperty("fileVersionId").GetGuid().Should().NotBeEmpty();
        AssertNoProviderData(confirmed.GetRawText());
        upstream.CompletedCount.Should().Be(1);
        upstream.Registered.Should().Equal(originalRequest, originalRequest);
    }

    [Fact]
    public async Task Dashboard_upload_requires_an_explicit_registration_outcome_before_confirming_the_original_ticket()
    {
        var sessionId = Guid.NewGuid();
        var objectId = Guid.NewGuid();
        var fileId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        var transferPath = $"/api/transfers/{sessionId:D}";
        var completed = false;
        var registrations = new List<CreateManagedFileRequest>();
        var backend = new UploadTransport(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/files/uploads/admission")
            {
                var session = new ManagedTransferSessionResult(sessionId, Guid.NewGuid(), "fixture-transfer-bearer",
                    new(objectId, 1), ManagedTransferOperation.Upload, 1, 64 * 1024, FixtureBytes.Length, expires, "/fixture-storage-locator")
                {
                    MaxBytesPerSecond = 32L * 1024 * 1024
                };
                return BackendJson(new ManagedFileUploadAdmissionResult(ManagedFileUploadAdmissionOutcome.UploadRequired, Upload: session));
            }

            if (path == $"{transferPath}/status")
                return BackendJson(new ManagedUploadStatusResult(sessionId, completed ? "Completed" : "Active", completed ? 3 : 2,
                    FixtureBytes.Length, FixtureBytes.Length, expires, [0], null, completed ? FixtureHash : null));
            if (path == $"{transferPath}/complete")
            {
                completed = true;
                return BackendJson(new ManagedTransferMutationResult(sessionId, 3, 0, false));
            }

            path.Should().Be("/api/files");
            var registration = await request.Content!.ReadFromJsonAsync<CreateManagedFileRequest>(cancellationToken: ct);
            registrations.Add(registration!);
            if (registrations.Count == 1)
                return BackendJson(new
                {
                    fileId,
                    fileVersionId = versionId,
                    versionNumber = 1,
                    classification = (string?)null,
                    lifecycle = (string?)null,
                    candidateFileIds = Array.Empty<Guid>(),
                    binaryReused = false
                });

            return BackendJson(new ManagedFileCreateResult(ManagedFileCreateOutcome.Created,
                fileId, versionId, 1, null, null, [], false));
        });
        using var upstreamHttp = new HttpClient(backend) { BaseAddress = new("https://upload-backend.example.test") };
        await using var app = await CreateAppAsync(new DashboardFileUploadClient(upstreamHttp));
        using var client = app.GetTestClient();
        var actor = await ReadTokenAsync(client, UserId);
        var ticket = await AdmitAsync(client, actor, fileId);

        using var first = await CompleteAsync(client, actor, ticket);
        await AssertOpaqueUnavailableAsync(first);
        var originalRequest = registrations.Should().ContainSingle().Which;
        originalRequest.ExistingFileId.Should().Be(fileId);

        using var replay = await CompleteAsync(client, actor, ticket);
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        var receipt = await replay.Content.ReadFromJsonAsync<JsonElement>();
        receipt.GetProperty("outcome").GetString().Should().Be("Created");
        receipt.GetProperty("fileId").GetGuid().Should().Be(fileId);
        receipt.GetProperty("fileVersionId").GetGuid().Should().Be(versionId);
        registrations.Should().Equal(originalRequest, originalRequest);
        backend.Paths.Count(path => path == $"{transferPath}/complete").Should().Be(1);
    }

    [Fact]
    public async Task Dashboard_upload_can_resume_after_the_upstream_commits_a_chunk_but_returns_malformed_json()
    {
        var sessionId = Guid.NewGuid();
        var objectId = Guid.NewGuid();
        var expectedFileId = Guid.NewGuid();
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        var usedBytes = 0;
        var revision = 1L;
        var state = "Active";
        var backend = new UploadTransport(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/files/uploads/admission")
            {
                var session = new ManagedTransferSessionResult(sessionId, Guid.NewGuid(), "fixture-transfer-bearer",
                    new(objectId, 1), ManagedTransferOperation.Upload, 1, 64 * 1024, FixtureBytes.Length, expires, "/fixture-storage-locator")
                {
                    MaxBytesPerSecond = 32L * 1024 * 1024
                };
                return BackendJson(new ManagedFileUploadAdmissionResult(ManagedFileUploadAdmissionOutcome.UploadRequired, Upload: session));
            }

            var transferPath = $"/api/transfers/{sessionId:D}";
            if (path == $"{transferPath}/chunks/0")
            {
                var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
                bytes.Should().Equal(FixtureBytes);
                usedBytes = bytes.Length;
                revision++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"fixture-storage-locator\":") };
            }

            if (path == $"{transferPath}/status")
                return BackendJson(new ManagedUploadStatusResult(sessionId, state, revision, usedBytes, FixtureBytes.Length,
                    expires, [0], null, state == "Completed" ? FixtureHash : null));
            if (path == $"{transferPath}/complete")
            {
                state = "Completed";
                return BackendJson(new ManagedTransferMutationResult(sessionId, ++revision, 0, false));
            }

            path.Should().Be("/api/files");
            var registration = await request.Content!.ReadFromJsonAsync<CreateManagedFileRequest>(cancellationToken: ct);
            registration!.ManagedObjectId.Should().Be(objectId);
            return BackendJson(new ManagedFileCreateResult(ManagedFileCreateOutcome.Created,
                expectedFileId, Guid.NewGuid(), 1, null, null, [], false));
        });
        using var upstreamHttp = new HttpClient(backend) { BaseAddress = new("https://upload-backend.example.test") };
        await using var app = await CreateAppAsync(new DashboardFileUploadClient(upstreamHttp));
        using var client = app.GetTestClient();
        var actor = await ReadTokenAsync(client, UserId);
        var ticket = await AdmitAsync(client, actor);

        using var chunk = await WriteChunkAsync(client, actor, ticket);
        await AssertOpaqueUnavailableAsync(chunk);

        using var statusRequest = CreateRequest(HttpMethod.Post, "/files/uploads/status", actor, ticket);
        using var status = await client.SendAsync(statusRequest);
        status.StatusCode.Should().Be(HttpStatusCode.OK);
        var latest = await status.Content.ReadFromJsonAsync<JsonElement>();
        latest.GetProperty("usedBytes").GetInt64().Should().Be(FixtureBytes.Length);
        latest.GetProperty("revision").GetInt64().Should().Be(2);
        AssertNoProviderData(latest.GetRawText());

        using var completion = await CompleteAsync(client, actor, ticket);
        completion.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await completion.Content.ReadFromJsonAsync<JsonElement>();
        result.GetProperty("fileId").GetGuid().Should().Be(expectedFileId);
        AssertNoProviderData(result.GetRawText());
        backend.Paths.Count(path => path.EndsWith("/chunks/0", StringComparison.Ordinal)).Should().Be(1);
        backend.Paths.Count(path => path == "/api/files").Should().Be(1);
    }

    [Theory]
    [InlineData("{\"fixture-storage-locator\":", "utf-8")]
    [InlineData("null", "utf-8")]
    [InlineData("{}", "invalid-fixture-charset")]
    public async Task Dashboard_upload_admission_treats_an_unreadable_upstream_result_as_opaque_unavailability(string body, string charset)
    {
        var backend = new UploadTransport((_, _) =>
        {
            var content = new StringContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = charset };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var upstreamHttp = new HttpClient(backend) { BaseAddress = new("https://upload-backend.example.test") };
        await using var app = await CreateAppAsync(new DashboardFileUploadClient(upstreamHttp));
        using var client = app.GetTestClient();
        var actor = await ReadTokenAsync(client, UserId);

        using var response = await SendAdmissionAsync(client, actor);

        await AssertOpaqueUnavailableAsync(response);
        backend.Paths.Should().Equal("/api/files/uploads/admission");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dashboard_upload_requires_explicit_admission_and_transfer_discriminators(bool omitTransferOperation)
    {
        var session = new ManagedTransferSessionResult(Guid.NewGuid(), Guid.NewGuid(), "fixture-transfer-bearer",
            new(Guid.NewGuid(), 1), ManagedTransferOperation.Upload, 1, 64 * 1024, FixtureBytes.Length,
            DateTimeOffset.UtcNow.AddMinutes(5), "/fixture-storage-locator")
        {
            MaxBytesPerSecond = 32L * 1024 * 1024
        };
        var admission = JsonSerializer.SerializeToNode(new ManagedFileUploadAdmissionResult(
            ManagedFileUploadAdmissionOutcome.UploadRequired, Upload: session), JsonSerializerOptions.Web)!.AsObject();
        if (omitTransferOperation)
            admission["upload"]!.AsObject().Remove("operation").Should().BeTrue();
        else
            admission.Remove("outcome").Should().BeTrue();

        var backend = new UploadTransport((_, _) => Task.FromResult(BackendJson(admission)));
        using var upstreamHttp = new HttpClient(backend) { BaseAddress = new("https://upload-backend.example.test") };
        await using var app = await CreateAppAsync(new DashboardFileUploadClient(upstreamHttp));
        using var client = app.GetTestClient();
        var actor = await ReadTokenAsync(client, UserId);

        using var response = await SendAdmissionAsync(client, actor);

        await AssertOpaqueUnavailableAsync(response);
        backend.Paths.Should().Equal("/api/files/uploads/admission");
    }

    [Fact]
    public async Task A_different_authenticated_account_cannot_use_an_existing_upload_ticket()
    {
        var upstream = new FixtureUploadClient();
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var ticket = await AdmitAsync(client, await ReadTokenAsync(client, UserId));
        var other = await ReadTokenAsync(client, Guid.NewGuid());

        using var response = await WriteChunkAsync(client, other, ticket);

        ((int)response.StatusCode).Should().BeOneOf(400, 403, 404);
        upstream.ChunksWritten.Should().Be(0);
    }

    [Fact]
    public async Task The_authoritative_completed_digest_must_match_the_admitted_identity()
    {
        var upstream = new FixtureUploadClient { CompletedDigest = new string('a', 64) };
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var auth = await ReadTokenAsync(client, UserId);
        var ticket = await AdmitAsync(client, auth);
        using var chunk = await WriteChunkAsync(client, auth, ticket);
        chunk.EnsureSuccessStatusCode();

        using var completed = await CompleteAsync(client, auth, ticket);

        completed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        upstream.Registered.Should().BeEmpty();
    }

    [Fact]
    public async Task Upload_admission_preserves_capacity_rejection_without_a_ticket()
    {
        var upstream = new FixtureUploadClient { AdmissionLimited = true };
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var actor = await ReadTokenAsync(client, UserId);

        using var response = await SendAdmissionAsync(client, actor);

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        result.GetProperty("code").GetString().Should().Be("UploadAdmissionLimited");
        result.TryGetProperty("ticket", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Cancellation_and_retry_use_the_same_protected_ticket_and_return_only_the_state()
    {
        var upstream = new FixtureUploadClient();
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var auth = await ReadTokenAsync(client, UserId);
        var ticket = await AdmitAsync(client, auth);

        for (var retry = 0; retry < 2; retry++)
        {
            using var request = CreateRequest(HttpMethod.Post, "/files/uploads/cancel", auth, ticket);
            using var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
            payload.EnumerateObject().Select(property => property.Name).Should().Equal("state");
            payload.GetProperty("state").GetString().Should().Be("Revoked");
            AssertNoProviderData(payload.GetRawText());
        }
        upstream.Cancellations.Should().Be(2);
        upstream.Registered.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancellation_requires_antiforgery_and_the_original_account()
    {
        var upstream = new FixtureUploadClient();
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var auth = await ReadTokenAsync(client, UserId);
        var ticket = await AdmitAsync(client, auth);
        var other = await ReadTokenAsync(client, Guid.NewGuid());

        using var noVerification = CreateRequest(HttpMethod.Post, "/files/uploads/cancel", auth, ticket);
        noVerification.Headers.Remove("RequestVerificationToken");
        using var invalid = await client.SendAsync(noVerification);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var crossAccount = CreateRequest(HttpMethod.Post, "/files/uploads/cancel", other, ticket);
        using var unavailable = await client.SendAsync(crossAccount);
        unavailable.StatusCode.Should().Be(HttpStatusCode.NotFound);
        upstream.Cancellations.Should().Be(0);
    }

    [Fact]
    public async Task Cancellation_preserves_the_completed_upload_conflict()
    {
        var upstream = new FixtureUploadClient();
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var auth = await ReadTokenAsync(client, UserId);
        var ticket = await AdmitAsync(client, auth);
        using var chunk = await WriteChunkAsync(client, auth, ticket);
        chunk.EnsureSuccessStatusCode();
        using var completed = await CompleteAsync(client, auth, ticket);
        completed.EnsureSuccessStatusCode();

        using var request = CreateRequest(HttpMethod.Post, "/files/uploads/cancel", auth, ticket);
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("code").GetString().Should().Be("UploadStateConflict");
        upstream.CompletedCount.Should().Be(1);
        upstream.Registered.Should().ContainSingle();
    }

    private static async Task<WebApplication> CreateAppAsync(IDashboardFileUploadClient upstream)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        builder.Services.AddAntiforgery();
        builder.Services.AddSingleton<IDashboardFileUploadClient>(upstream);
        var app = builder.Build();
        app.UseRouting();
        app.Use(async (context, next) =>
        {
            var user = context.Request.Headers["X-Fixture-User"].FirstOrDefault() ?? UserId.ToString("D");
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.Name, "fixture-admin"), new("contexthub:tenant_id", TenantId.ToString("D")), new("contexthub:user_id", user)],
                "fixture"));
            await next();
        });
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapGet("/fixture-token", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Text(antiforgery.GetAndStoreTokens(context).RequestToken!));
        app.MapDashboardFileUploads();
        await app.StartAsync();
        return app;
    }

    private static async Task<UploadActor> ReadTokenAsync(HttpClient client, Guid user)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/fixture-token");
        request.Headers.Add("X-Fixture-User", user.ToString("D"));
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return new(user, await response.Content.ReadAsStringAsync(), response.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0]);
    }

    private static async Task<string> AdmitAsync(HttpClient client, UploadActor actor, Guid? existingFileId = null)
    {
        using var response = await SendAdmissionAsync(client, actor, existingFileId);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        result.GetProperty("outcome").GetString().Should().Be("UploadRequired");
        AssertNoProviderData(result.GetRawText());
        return result.GetProperty("ticket").GetString()!;
    }

    private static async Task<HttpResponseMessage> SendAdmissionAsync(HttpClient client, UploadActor actor, Guid? existingFileId = null)
    {
        using var request = CreateRequest(HttpMethod.Post, "/files/uploads/admit", actor);
        request.Content = JsonContent.Create(new
        {
            projectId = Project,
            fileName = FileName,
            contentType = "application/octet-stream",
            purpose = "核對報表",
            plaintextSha256 = FixtureHash,
            plaintextLength = FixtureBytes.Length,
            requestId = Guid.NewGuid().ToString("N"),
            intent = existingFileId.HasValue ? "CreateNewVersion" : "CreateNewFile",
            existingFileId
        });
        return await client.SendAsync(request);
    }

    private static void AssertNoProviderData(string response)
        => response.Should().NotContain("fixture-transfer-bearer").And.NotContain("fixture-storage-locator");

    private static async Task AssertOpaqueUnavailableAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.EnumerateObject().Select(item => item.Name).Should().Equal("code");
        payload.GetProperty("code").GetString().Should().Be("UploadUnavailable");
        AssertNoProviderData(payload.GetRawText());
    }

    private static HttpResponseMessage BackendJson<T>(T response)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(response) };

    private sealed class UploadTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            return reply(request, cancellationToken);
        }
    }

    private static async Task<HttpResponseMessage> WriteChunkAsync(HttpClient client, UploadActor actor, string ticket)
    {
        using var request = CreateRequest(HttpMethod.Put, "/files/uploads/chunks/0", actor, ticket, revision: 1);
        request.Headers.Add("X-Content-SHA256", FixtureHash);
        request.Content = new ByteArrayContent(FixtureBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = FixtureBytes.Length;
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> CompleteAsync(HttpClient client, UploadActor actor, string ticket)
    {
        using var request = CreateRequest(HttpMethod.Post, "/files/uploads/complete", actor, ticket, revision: 2);
        return await client.SendAsync(request);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path, UploadActor actor, string? ticket = null, long? revision = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Fixture-User", actor.UserId.ToString("D"));
        request.Headers.Add("RequestVerificationToken", actor.Token);
        request.Headers.Add("Cookie", actor.Cookie);
        if (ticket is not null) request.Headers.Add("X-Upload-Ticket", ticket);
        if (revision.HasValue) request.Headers.Add("X-Upload-Revision", revision.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return request;
    }

    private sealed record UploadActor(Guid UserId, string Token, string Cookie);

    private sealed class FixtureUploadClient : IDashboardFileUploadClient
    {
        private readonly Guid _sessionId = Guid.NewGuid();
        private readonly DateTimeOffset _expiresAt = DateTimeOffset.UtcNow.AddMinutes(15);
        private long _revision = 1;
        private const string Bearer = "fixture-transfer-bearer";
        public Guid FileId { get; } = Guid.NewGuid();
        public Guid ObjectId { get; } = Guid.NewGuid();
        public int ChunksWritten { get; private set; }
        public int CompletedCount { get; private set; }
        public int Cancellations { get; private set; }
        public string CompletedDigest { get; init; } = FixtureHash;
        public bool AdmissionLimited { get; init; }
        public ManagedFileCreateOutcome RegistrationOutcome { get; init; } = ManagedFileCreateOutcome.Created;
        public Guid? RegisteredFileId { get; set; }
        public List<CreateManagedFileRequest> Registered { get; } = [];

        public Task<ManagedFileUploadAdmissionResult> AdmitAsync(AdmitManagedFileUploadRequest request, DashboardExportAccount account,
            CancellationToken ct)
        {
            account.TenantId.Should().Be(TenantId);
            account.UserId.Should().Be(UserId);
            request.ProjectId.Should().Be(Project);
            request.PlaintextSha256.Should().Be(FixtureHash);
            if (AdmissionLimited) throw new HttpRequestException("Admission limited.", null, HttpStatusCode.TooManyRequests);
            var session = new ManagedTransferSessionResult(_sessionId, Guid.NewGuid(), Bearer, new(ObjectId, 1),
                ManagedTransferOperation.Upload, _revision, 64 * 1024, FixtureBytes.Length, _expiresAt, "/fixture-storage-locator")
            {
                MaxBytesPerSecond = 32L * 1024 * 1024
            };
            return Task.FromResult(new ManagedFileUploadAdmissionResult(ManagedFileUploadAdmissionOutcome.UploadRequired, Upload: session));
        }

        public async Task<ManagedTransferMutationResult> WriteChunkAsync(Guid sessionId, string capability, long revision, string requestId,
            int index, string sha256, Stream content, int length, DashboardExportAccount account, CancellationToken ct)
        {
            sessionId.Should().Be(_sessionId);
            capability.Should().Be(Bearer);
            revision.Should().Be(_revision);
            index.Should().Be(0);
            sha256.Should().Be(FixtureHash);
            length.Should().Be(FixtureBytes.Length);
            var bytes = new byte[length];
            await content.ReadExactlyAsync(bytes, ct);
            bytes.Should().Equal(FixtureBytes);
            ChunksWritten++;
            return new(sessionId, ++_revision, length, false);
        }

        public Task<ManagedUploadStatusResult> ReadStatusAsync(Guid sessionId, string capability, DashboardExportAccount account, CancellationToken ct)
        {
            capability.Should().Be(Bearer);
            var result = new ManagedUploadStatusResult(_sessionId, CompletedCount == 0 ? "Active" : "Completed", _revision,
                ChunksWritten == 0 ? 0 : FixtureBytes.Length, FixtureBytes.Length, _expiresAt, ChunksWritten == 0 ? [] : [0], null,
                CompletedCount == 0 ? null : CompletedDigest);
            return Task.FromResult(result);
        }

        public Task<ManagedTransferMutationResult> CompleteAsync(Guid sessionId, string capability, long revision, string requestId,
            DashboardExportAccount account, CancellationToken ct)
        {
            capability.Should().Be(Bearer);
            revision.Should().Be(_revision);
            CompletedCount++;
            return Task.FromResult(new ManagedTransferMutationResult(sessionId, ++_revision, 0, false));
        }

        public Task CancelAsync(Guid sessionId, string capability, DashboardExportAccount account, CancellationToken ct)
        {
            sessionId.Should().Be(_sessionId);
            capability.Should().Be(Bearer);
            account.UserId.Should().Be(UserId);
            Cancellations++;
            if (CompletedCount != 0)
                throw new HttpRequestException("Upload already completed.", null, HttpStatusCode.Conflict);
            return Task.CompletedTask;
        }

        public Task<ManagedFileCreateResult> RegisterAsync(CreateManagedFileRequest request, DashboardExportAccount account, CancellationToken ct)
        {
            Registered.Add(request);
            return Task.FromResult(new ManagedFileCreateResult(RegistrationOutcome, RegisteredFileId ?? FileId, VersionId,
                1, FileClassification.Restricted, FileVersionLifecycle.IntegrityVerified, [], false));
        }

        private Guid VersionId { get; } = Guid.NewGuid();
    }
}
