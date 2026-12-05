using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class ManagedTransferUploadEndpointTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Concurrent_upload_initialization_returns_one_capability_and_one_consumed_conflict()
    {
        var barrier = new UploadInitializationLockBarrier();
        await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.ConfigureDbContext<MemoryDbContext>(options => options.AddInterceptors(barrier));
            services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
            {
                options.CurrentKeyId = "test-init-kek";
                options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            });
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var project = $"transfer-init-{Guid.NewGuid():N}";
        const string key = " exact initialization ";
        var original = new CreateManagedUploadRequest(project, 81, " test ", key);
        var retry = original with { ProjectId = project.ToUpperInvariant(), Purpose = "test" };

        var responses = await Task.WhenAll(
            client.PostAsJsonAsync("/api/transfers/uploads", original),
            client.PostAsJsonAsync("/api/transfers/uploads", retry));
        barrier.LockKeys.Should().HaveCount(2);
        barrier.LockKeys.Distinct(StringComparer.Ordinal).Should().ContainSingle();
        using var created = responses.Should().ContainSingle(response => response.StatusCode == HttpStatusCode.OK).Which;
        using var consumed = responses.Should().ContainSingle(response => response.StatusCode == HttpStatusCode.Conflict).Which;
        created.Headers.CacheControl!.NoStore.Should().BeTrue();
        consumed.Headers.CacheControl!.NoStore.Should().BeTrue();
        consumed.Headers.GetValues("CDN-Cache-Control").Should().Equal("no-store");
        var session = (await created.Content.ReadFromJsonAsync<ManagedTransferSessionResult>())!;
        session.Capability.Should().NotBeNullOrWhiteSpace();
        var body = await consumed.Content.ReadAsStringAsync();
        body.Should().NotContain(session.Capability)
            .And.NotContain(session.SessionId.ToString("D"))
            .And.NotContain(session.Object.ObjectId.ToString("D"));
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("code").GetString().Should().Be("UploadInitializationConsumed");

        using var again = await client.PostAsJsonAsync("/api/transfers/uploads", original);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var persisted = await db.ManagedTransferSessions.AsNoTracking()
            .Where(item => ProjectContext.Matches(item.ProjectId, project)).ToArrayAsync();
        persisted.Should().ContainSingle().Which.Id.Should().Be(session.SessionId);
        var objects = await db.ManagedObjects.AsNoTracking()
            .Where(item => ProjectContext.Matches(item.ProjectId, project)).ToArrayAsync();
        objects.Should().ContainSingle().Which.Id.Should().Be(session.Object.ObjectId);
        var receipts = await db.ManagedTransferOperationRecords.AsNoTracking()
            .Where(item => item.SessionId == session.SessionId).ToArrayAsync();
        receipts.Should().ContainSingle().Which.RequestId.Should().Be(key);
    }

    [DockerRequiredFact]
    public async Task Both_upload_endpoints_share_the_quota_and_preserve_rejected_request_identity()
    {
        var barrier = new UploadInitializationLockBarrier("managed-active-upload-quota:");
        await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.ConfigureDbContext<MemoryDbContext>(options => options.AddInterceptors(barrier));
            services.PostConfigure<ManagedTransferOptions>(options => options.MaxActiveUploadBytesPerOwnerProject = 100);
            services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
            {
                options.CurrentKeyId = "test-upload-quota";
                options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            });
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var project = $"upload-quota-{Guid.NewGuid():N}";
        const string transfers = "/api/transfers/uploads";
        const string files = "/api/files/uploads/admission";
        var raw = new CreateManagedUploadRequest(project, 60, "quota test", "raw");
        var file = new AdmitManagedFileUploadRequest(project.ToUpperInvariant(), "quota.bin", new string('a', 64), 60, "quota test", "file");

        var posts = await Task.WhenAll(client.PostAsJsonAsync(transfers, raw), client.PostAsJsonAsync(files, file));
        using var rawResponse = posts[0];
        using var fileResponse = posts[1];
        var rawWon = rawResponse.IsSuccessStatusCode;
        using var rejectedAgain = await (rawWon ? client.PostAsJsonAsync(files, file) : client.PostAsJsonAsync(transfers, raw));
        barrier.LockKeys.Take(2).Should().HaveCount(2).And.OnlyContain(key => key == barrier.LockKeys.First());
        await AssertQuotaAsync(rawWon ? fileResponse : rawResponse);
        await AssertQuotaAsync(rejectedAgain);

        var session = rawWon
            ? await rawResponse.Content.ReadFromJsonAsync<ManagedTransferSessionResult>()
            : (await fileResponse.Content.ReadFromJsonAsync<ManagedFileUploadAdmissionResult>())!.Upload;
        session.Should().NotBeNull();
        using var rawOver = await client.PostAsJsonAsync(transfers, raw with { IdempotencyKey = "new raw" });
        using var fileOver = await client.PostAsJsonAsync(files, file with { IdempotencyKey = "new file" });
        await AssertQuotaAsync(rawOver);
        await AssertQuotaAsync(fileOver);
        using var replay = await (rawWon ? client.PostAsJsonAsync(transfers, raw) : client.PostAsJsonAsync(files, file));
        replay.StatusCode.Should().Be(HttpStatusCode.Conflict);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var sessions = await db.ManagedTransferSessions.AsNoTracking().Where(row => ProjectContext.Matches(row.ProjectId, project)).ToArrayAsync();
        sessions.Should().ContainSingle().Which.Id.Should().Be(session!.SessionId);
        (await db.ManagedObjects.CountAsync(row => ProjectContext.Matches(row.ProjectId, project))).Should().Be(1);
        (await db.ManagedTransferOperationRecords.CountAsync(row => row.SessionId == session!.SessionId)).Should().Be(1);

        using var revoke = await client.DeleteAsync($"/api/transfers/{session!.SessionId}");
        revoke.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var acceptedRetry = await (rawWon ? client.PostAsJsonAsync(files, file) : client.PostAsJsonAsync(transfers, raw));
        acceptedRetry.StatusCode.Should().Be(HttpStatusCode.OK);

        static async Task AssertQuotaAsync(HttpResponseMessage response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
            payload.GetProperty("code").GetString().Should().Be("UploadQuotaExceeded");
            payload.TryGetProperty("capability", out _).Should().BeFalse();
            payload.TryGetProperty("sessionId", out _).Should().BeFalse();
        }
    }

    private sealed class UploadInitializationLockBarrier(string prefix = "managed-upload-initialization:") : DbCommandInterceptor
    {
        private readonly TaskCompletionSource bothReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;

        public ConcurrentQueue<string> LockKeys { get; } = new();

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("SELECT pg_advisory_xact_lock(", StringComparison.Ordinal) &&
                command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).OfType<string>()
                    .FirstOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal)) is { } key)
            {
                LockKeys.Enqueue(key);
                // Both requests reach their real database lock before either can acquire it.
                if (Interlocked.Increment(ref arrived) == 2)
                    bothReady.TrySetResult();
                await bothReady.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }

            return result;
        }
    }

    [DockerRequiredFact]
    public async Task Chunk_upload_masks_storage_write_failures_and_can_retry_after_recovery()
    {
        var directory = Directory.CreateTempSubdirectory("contexthub-transfer-http-");
        var storageRoot = Path.Combine(directory.FullName, "provider-private-root");
        try
        {
            // An existing file at the configured root makes directory creation fail on any supported host.
            await File.WriteAllTextAsync(storageRoot, "synthetic storage fault");
            await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.PostConfigure<ManagedObjectStorageOptions>(options =>
                {
                    options.Enabled = true;
                    options.RootPath = storageRoot;
                });
                services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
                {
                    options.CurrentKeyId = "test-kek";
                    options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                });
            }));
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            var payload = "synthetic-transfer-chunk"u8.ToArray();
            using var created = await client.PostAsJsonAsync("/api/transfers/uploads",
                new CreateManagedUploadRequest($"transfer-http-{Guid.NewGuid():N}", payload.Length, "test", "create"));
            created.StatusCode.Should().Be(HttpStatusCode.OK);
            var session = (await created.Content.ReadFromJsonAsync<ManagedTransferSessionResult>())!;

            using var denied = await WriteChunkAsync(client, session, payload, "invalid-capability");
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            using var failed = await WriteChunkAsync(client, session, payload, session.Capability);
            failed.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            failed.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
            failed.Headers.CacheControl!.NoStore.Should().BeTrue();
            failed.Headers.GetValues("CDN-Cache-Control").Should().Equal("no-store");
            var failureBody = await failed.Content.ReadAsStringAsync();
            failureBody.Should().NotContain("provider-private-root").And.NotContain(session.Capability);
            using var problem = JsonDocument.Parse(failureBody);
            problem.RootElement.GetProperty("status").GetInt32().Should().Be(503);
            problem.RootElement.GetProperty("title").GetString().Should().Be("Managed object storage is unavailable for writing.");
            problem.RootElement.GetProperty("code").GetString().Should().Be("StorageUnavailable");

            File.Delete(storageRoot);
            using var retried = await WriteChunkAsync(client, session, payload, session.Capability);
            retried.StatusCode.Should().Be(HttpStatusCode.OK);
            retried.Headers.CacheControl!.NoStore.Should().BeTrue();
            var result = await retried.Content.ReadFromJsonAsync<ManagedTransferMutationResult>();
            result.Should().Be(new ManagedTransferMutationResult(session.SessionId, session.Revision + 1, payload.Length, false));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Upload_status_reads_consistent_committed_pages_and_only_returns_the_finalized_digest()
    {
        const int chunkSize = 64 * 1024;
        const int totalBytes = 2 * chunkSize + 17;
        const long configuredRate = 3L * 1024 * 1024;
        var storage = Directory.CreateTempSubdirectory("contexthub-upload-status-");
        try
        {
            await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.PostConfigure<ManagedTransferOptions>(options =>
                {
                    options.ChunkBytes = chunkSize;
                    options.MaxBytesPerSecond = configuredRate;
                });
                services.PostConfigure<ManagedObjectStorageOptions>(options =>
                {
                    options.Enabled = true;
                    options.RootPath = storage.FullName;
                });
                services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
                {
                    options.CurrentKeyId = "status-kek";
                    options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                });
            }));
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            var payload = RandomNumberGenerator.GetBytes(totalBytes);
            var project = $"transfer-status-{Guid.NewGuid():N}";
            using var created = await client.PostAsJsonAsync("/api/transfers/uploads",
                new CreateManagedUploadRequest(project, payload.Length, "test", "create"));
            created.StatusCode.Should().Be(HttpStatusCode.OK);
            var session = (await created.Content.ReadFromJsonAsync<ManagedTransferSessionResult>())!;
            session.MaxBytesPerSecond.Should().Be(configuredRate);
            using var invalid = await GetStatusAsync(client, session, "?limit=129");
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var missingRevision = await GetStatusAsync(client, session, "?afterChunkIndex=0");
            missingRevision.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var wrongCapability = await GetStatusAsync(client, session, capability: "invalid-capability");
            await AssertHiddenAsync(wrongCapability);

            var initial = await ReadStatusAsync(client, session);
            initial.SessionId.Should().Be(session.SessionId);
            initial.Revision.Should().Be(session.Revision);
            initial.State.Should().Be("Active");
            initial.UsedBytes.Should().Be(0);
            initial.TotalBytes.Should().Be(totalBytes);
            initial.ExpiresAt.Should().BeCloseTo(session.ExpiresAt, TimeSpan.FromMilliseconds(1));
            initial.CommittedChunkIndexes.Should().BeEmpty();
            initial.PlaintextSha256.Should().BeNull();

            using var tail = await WriteChunkAsync(client, session, payload[(2 * chunkSize)..], session.Capability, 2);
            tail.StatusCode.Should().Be(HttpStatusCode.OK);
            var tailCommitted = await ReadStatusAsync(client, session);
            tailCommitted.UsedBytes.Should().Be(17);
            tailCommitted.CommittedChunkIndexes.Should().Equal(2);
            tailCommitted.PlaintextSha256.Should().BeNull();

            using var first = await WriteChunkAsync(client, session with { Revision = tailCommitted.Revision },
                payload[..chunkSize], session.Capability);
            first.StatusCode.Should().Be(HttpStatusCode.OK);
            using var conflict = await GetStatusAsync(client, session, $"?afterChunkIndex=0&limit=1&expectedRevision={tailCommitted.Revision}");
            conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
            using var problem = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync());
            problem.RootElement.GetProperty("code").GetString().Should().Be("UploadStatusRevisionChanged");
            conflict.Headers.CacheControl!.NoStore.Should().BeTrue();

            var pageOne = await ReadStatusAsync(client, session, "?limit=1");
            pageOne.Revision.Should().Be(tailCommitted.Revision + 1);
            pageOne.UsedBytes.Should().Be(chunkSize + 17);
            pageOne.CommittedChunkIndexes.Should().Equal(0);
            pageOne.NextAfterChunkIndex.Should().Be(0);
            var pageTwo = await ReadStatusAsync(client, session,
                $"?afterChunkIndex={pageOne.NextAfterChunkIndex}&limit=1&expectedRevision={pageOne.Revision}");
            pageTwo.Revision.Should().Be(pageOne.Revision);
            pageTwo.UsedBytes.Should().Be(pageOne.UsedBytes);
            pageTwo.CommittedChunkIndexes.Should().Equal(2);
            pageTwo.NextAfterChunkIndex.Should().BeNull();

            using var middle = await WriteChunkAsync(client, session with { Revision = pageTwo.Revision },
                payload[chunkSize..(2 * chunkSize)], session.Capability, 1);
            middle.StatusCode.Should().Be(HttpStatusCode.OK);
            using var completion = new HttpRequestMessage(HttpMethod.Post, $"{session.ResourcePath}/complete");
            completion.Headers.Add("X-ContextHub-Capability", session.Capability);
            completion.Headers.Add("X-Transfer-Revision", (pageTwo.Revision + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            completion.Headers.Add("X-Request-Id", "complete");
            using var completed = await client.SendAsync(completion);
            completed.StatusCode.Should().Be(HttpStatusCode.OK);

            var final = await ReadStatusAsync(client, session);
            final.State.Should().Be("Completed");
            final.Revision.Should().Be(session.Revision + 4);
            final.UsedBytes.Should().Be(totalBytes);
            final.CommittedChunkIndexes.Should().Equal(0, 1, 2);
            final.PlaintextSha256.Should().Be(Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant());

            await using var proofScope = factory.Services.CreateAsyncScope();
            var db = proofScope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var persisted = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(item => item.Id == session.SessionId);
            persisted.Revision.Should().Be(final.Revision);
            persisted.UsedBytes.Should().Be(final.UsedBytes);
            (await db.ManagedTransferOperationRecords.CountAsync(item => item.SessionId == session.SessionId)).Should().Be(5);
            var objectId = session.Object.ObjectId;
            await db.ManagedObjects.Where(item => item.Id == objectId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ProjectId, $"{project}-other"));
            using var wrongProject = await GetStatusAsync(client, session);
            await AssertHiddenAsync(wrongProject);
            await db.ManagedObjects.Where(item => item.Id == objectId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ProjectId, project.ToUpperInvariant()));
            var alias = await ReadStatusAsync(client, session);
            alias.PlaintextSha256.Should().Be(final.PlaintextSha256);
            await db.ManagedObjects.Where(item => item.Id == objectId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ProjectId, project)
                    .SetProperty(item => item.State, ManagedObjectState.Missing));
            using var missing = await GetStatusAsync(client, session);
            await AssertHiddenAsync(missing);
            await db.ManagedObjects.Where(item => item.Id == objectId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, ManagedObjectState.Ready));

            var claim = new ManagedObjectReclaimClaim
            {
                ManagedObjectId = objectId,
                ClaimId = Guid.NewGuid(),
                Kind = ManagedObjectReclaimKind.StagedExpiry,
                EncryptionGeneration = session.Object.Generation,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            db.ManagedObjectReclaimClaims.Add(claim);
            await db.SaveChangesAsync();
            using var claimed = await GetStatusAsync(client, session);
            await AssertHiddenAsync(claimed);
            db.ManagedObjectReclaimClaims.Remove(claim);
            await db.SaveChangesAsync();

            await db.ManagedTransferSessions.Where(item => item.Id == session.SessionId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
            using var expired = await GetStatusAsync(client, session);
            await AssertHiddenAsync(expired);
            await db.ManagedTransferSessions.Where(item => item.Id == session.SessionId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ExpiresAt, persisted.ExpiresAt));
            using var revoked = await client.DeleteAsync(session.ResourcePath);
            revoked.StatusCode.Should().Be(HttpStatusCode.NoContent);
            using var unavailable = await GetStatusAsync(client, session);
            await AssertHiddenAsync(unavailable);
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Cancel_upload_releases_reservation_once_and_masks_access_outside_the_owner_scope()
    {
        var storage = Directory.CreateTempSubdirectory("contexthub-upload-cancel-");
        try
        {
            await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                ConfigureCancellationStorage(services, storage.FullName)));
            var project = $"transfer-cancel-{Guid.NewGuid():N}";
            using var ownerClient = factory.CreateClient();
            ownerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            var upload = await CreateCancellationUploadAsync(ownerClient, project, "first");
            using var chunk = await WriteChunkAsync(ownerClient, upload, new byte[60], upload.Capability);
            chunk.StatusCode.Should().Be(HttpStatusCode.OK);
            var includedFiles = Directory.GetFiles(storage.FullName, "*", SearchOption.AllDirectories);
            includedFiles.Should().ContainSingle();

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var owner = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
            var otherAdmin = new TenantUser
            {
                TenantId = owner.TenantId,
                Username = $"other-cancel-admin-{Guid.NewGuid():N}",
                DisplayName = "Other cancellation test administrator",
                Role = TenantUserRole.Admin
            };
            db.TenantUsers.Add(otherAdmin);
            await db.SaveChangesAsync();
            scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new(owner.TenantId, owner.Id, owner.Username,
                TenantUserRole.Owner, [SecurityScopes.TokenManage, SecurityScopes.SecurityManage, SecurityScopes.MemoryWrite], [], IsAuthenticated: true);
            var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
            using var otherOwner = await ClientAsync(otherAdmin.Id, project, SecurityScopes.MemoryWrite);
            using var wrongProject = await ClientAsync(owner.Id, $"{project}-other", SecurityScopes.MemoryWrite);
            using var noWrite = await ClientAsync(owner.Id, project, SecurityScopes.MemoryRead);

            using var crossOwner = await CancelAsync(otherOwner, upload);
            await AssertHiddenAsync(crossOwner);
            using var crossProject = await CancelAsync(wrongProject, upload);
            await AssertHiddenAsync(crossProject);
            using var readOnly = await CancelAsync(noWrite, upload);
            await AssertHiddenAsync(readOnly);
            using var incorrectCapability = await CancelAsync(ownerClient, upload with { Capability = "wrong" });
            await AssertHiddenAsync(incorrectCapability);
            using var missingCapability = await CancelAsync(ownerClient, upload with { Capability = "" });
            await AssertHiddenAsync(missingCapability);
            using var unknown = await CancelAsync(ownerClient, upload with { ResourcePath = $"/api/transfers/{Guid.NewGuid():D}" });
            await AssertHiddenAsync(unknown);

            var original = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(item => item.Id == upload.SessionId);
            original.State.Should().Be(ManagedTransferSessionState.Active);
            original.Revision.Should().Be(upload.Revision + 1);
            var row = db.ManagedTransferSessions.Where(item => item.Id == upload.SessionId);
            await row.ExecuteUpdateAsync(update => update.SetProperty(item => item.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
            using var expired = await CancelAsync(ownerClient, upload);
            await AssertHiddenAsync(expired);
            (await row.AsNoTracking().SingleAsync()).Revision.Should().Be(original.Revision);
            await row.ExecuteUpdateAsync(update => update.SetProperty(item => item.ExpiresAt, original.ExpiresAt));

            using var overQuota = await ownerClient.PostAsJsonAsync("/api/transfers/uploads",
                new CreateManagedUploadRequest(project, 60, "cancel test", "second"));
            overQuota.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

            var responses = await Task.WhenAll(CancelAsync(ownerClient, upload), CancelAsync(ownerClient, upload));
            foreach (var response in responses)
            {
                using (response)
                {
                    response.StatusCode.Should().Be(HttpStatusCode.NoContent);
                    response.Headers.CacheControl!.NoStore.Should().BeTrue();
                }
            }

            var revoked = await row.AsNoTracking().SingleAsync();
            revoked.State.Should().Be(ManagedTransferSessionState.Revoked);
            revoked.Revision.Should().Be(original.Revision + 1);
            revoked.UsedBytes.Should().Be(original.UsedBytes);
            (await db.ManagedObjects.AsNoTracking().SingleAsync(item => item.Id == upload.Object.ObjectId))
                .State.Should().Be(ManagedObjectState.Staged);
            (await db.ManagedObjectChunks.CountAsync(item => item.ManagedObjectId == upload.Object.ObjectId)).Should().Be(1);
            Directory.GetFiles(storage.FullName, "*", SearchOption.AllDirectories).Should().Equal(includedFiles);
            using var hiddenStatus = await GetStatusAsync(ownerClient, upload);
            await AssertHiddenAsync(hiddenStatus);
            (await CreateCancellationUploadAsync(ownerClient, project, "second")).SessionId.Should().NotBe(upload.SessionId);

            async Task<HttpClient> ClientAsync(Guid user, string allowedProject, string tokenScope)
            {
                var token = await security.CreateTokenAsync(new(owner.TenantId, user, "Synthetic upload cancel fixture",
                    Scopes: [tokenScope], AllowedProjectIds: [allowedProject]), default);
                var client = factory.CreateClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
                return client;
            }
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Cancel_racing_with_complete_commits_only_one_terminal_transition()
    {
        var storage = Directory.CreateTempSubdirectory("contexthub-upload-cancel-race-");
        try
        {
            await using var factory = environment.GetFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                ConfigureCancellationStorage(services, storage.FullName)));
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            var project = $"transfer-cancel-race-{Guid.NewGuid():N}";
            var upload = await CreateCancellationUploadAsync(client, project, "race");
            using var chunk = await WriteChunkAsync(client, upload, new byte[60], upload.Capability);
            chunk.StatusCode.Should().Be(HttpStatusCode.OK);

            var responses = await Task.WhenAll(CancelAsync(client, upload), CompleteCancellationUploadAsync(client, upload));
            using var cancelled = responses[0];
            using var completed = responses[1];
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var actual = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(item => item.Id == upload.SessionId);
            var objectState = await db.ManagedObjects.AsNoTracking().Where(item => item.Id == upload.Object.ObjectId)
                .Select(item => item.State).SingleAsync();
            actual.Revision.Should().Be(upload.Revision + 2);
            if (cancelled.StatusCode == HttpStatusCode.NoContent)
            {
                completed.StatusCode.Should().Be(HttpStatusCode.Forbidden);
                actual.State.Should().Be(ManagedTransferSessionState.Revoked);
                objectState.Should().Be(ManagedObjectState.Staged);
            }
            else
            {
                await AssertUploadAlreadyCompletedAsync(cancelled);
                completed.StatusCode.Should().Be(HttpStatusCode.OK);
                actual.State.Should().Be(ManagedTransferSessionState.Completed);
                objectState.Should().Be(ManagedObjectState.Ready);
            }

            var finished = await CreateCancellationUploadAsync(client, project, "finish-first");
            using var finishedChunk = await WriteChunkAsync(client, finished, new byte[60], finished.Capability);
            finishedChunk.StatusCode.Should().Be(HttpStatusCode.OK);
            using var finish = await CompleteCancellationUploadAsync(client, finished);
            finish.StatusCode.Should().Be(HttpStatusCode.OK);
            using var conflict = await CancelAsync(client, finished);
            await AssertUploadAlreadyCompletedAsync(conflict);
            var persisted = await db.ManagedTransferSessions.AsNoTracking().SingleAsync(item => item.Id == finished.SessionId);
            persisted.State.Should().Be(ManagedTransferSessionState.Completed);
            persisted.Revision.Should().Be(finished.Revision + 2);

            using var downloadCreated = await client.PostAsJsonAsync("/api/transfers/downloads",
                new CreateManagedDownloadRequest(project, finished.Object.ObjectId, "cancel test", "download"));
            downloadCreated.StatusCode.Should().Be(HttpStatusCode.OK);
            (downloadCreated.Headers.CacheControl?.NoStore ?? false).Should().BeTrue();
            var download = (await downloadCreated.Content.ReadFromJsonAsync<ManagedTransferSessionResult>())!;
            using var wrongOperation = await CancelAsync(client, download);
            await AssertHiddenAsync(wrongOperation);
            (await db.ManagedTransferSessions.AsNoTracking().SingleAsync(item => item.Id == download.SessionId))
                .State.Should().Be(ManagedTransferSessionState.Active);
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    private static void ConfigureCancellationStorage(IServiceCollection services, string root)
    {
        services.PostConfigure<ManagedTransferOptions>(options => options.MaxActiveUploadBytesPerOwnerProject = 100);
        services.PostConfigure<ManagedObjectStorageOptions>(options =>
        {
            options.Enabled = true;
            options.RootPath = root;
        });
        services.PostConfigure<ManagedFileKeyAuthorityOptions>(options =>
        {
            options.CurrentKeyId = "cancel-kek";
            options.Keys[options.CurrentKeyId] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        });
    }

    private static async Task<ManagedTransferSessionResult> CreateCancellationUploadAsync(HttpClient client, string project, string key)
    {
        using var created = await client.PostAsJsonAsync("/api/transfers/uploads",
            new CreateManagedUploadRequest(project, 60, "cancel test", key));
        created.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await created.Content.ReadFromJsonAsync<ManagedTransferSessionResult>())!;
    }

    private static async Task<HttpResponseMessage> CancelAsync(HttpClient client, ManagedTransferSessionResult upload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{upload.ResourcePath}/cancel");
        if (upload.Capability.Length > 0) request.Headers.Add("X-ContextHub-Capability", upload.Capability);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> CompleteCancellationUploadAsync(HttpClient client, ManagedTransferSessionResult upload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{upload.ResourcePath}/complete");
        request.Headers.Add("X-ContextHub-Capability", upload.Capability);
        request.Headers.Add("X-Transfer-Revision", (upload.Revision + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("X-Request-Id", "complete");
        return await client.SendAsync(request);
    }

    private static async Task AssertUploadAlreadyCompletedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("code").GetString().Should().Be("UploadAlreadyCompleted");
    }

    private static async Task<ManagedUploadStatusResult> ReadStatusAsync(HttpClient client, ManagedTransferSessionResult session, string query = "")
    {
        using var response = await GetStatusAsync(client, session, query);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.GetValues("CDN-Cache-Control").Should().Equal("no-store");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(session.Capability).And.NotContain(session.Object.ObjectId.ToString("D"));
        return JsonSerializer.Deserialize<ManagedUploadStatusResult>(body, JsonSerializerOptions.Web)!;
    }

    private static async Task<HttpResponseMessage> GetStatusAsync(HttpClient client, ManagedTransferSessionResult session,
        string query = "", string? capability = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{session.ResourcePath}/status{query}");
        request.Headers.Add("X-ContextHub-Capability", capability ?? session.Capability);
        return await client.SendAsync(request);
    }

    private static async Task AssertHiddenAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
    }

    private static async Task<HttpResponseMessage> WriteChunkAsync(HttpClient client, ManagedTransferSessionResult session,
        byte[] payload, string capability, int chunkIndex = 0)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{session.ResourcePath}/chunks/{chunkIndex}")
        {
            Content = new ByteArrayContent(payload)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = payload.Length;
        request.Headers.Add("X-ContextHub-Capability", capability);
        request.Headers.Add("X-Transfer-Revision", session.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("X-Request-Id", $"chunk-{chunkIndex}");
        request.Headers.Add("X-Content-SHA256", Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant());
        return await client.SendAsync(request);
    }
}
