using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Memory.Application;
using Memory.Dashboard.Services;
using Memory.Domain;

namespace Memory.DashboardTests;

public sealed class SkillLifecycleClientTests
{
    private static readonly DashboardExportAccount Account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
    [
        new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
        new("contexthub:user_id", Guid.NewGuid().ToString("D"))
    ], "Synthetic")));
    private static readonly Guid SkillId = Guid.NewGuid();
    private static readonly Guid VersionId = Guid.NewGuid();
    private static readonly Guid ExistingDefaultId = Guid.NewGuid();
    private static readonly string Hash = new('a', 64);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scoped_writes_keep_the_account_and_reviewed_version_fields(bool setDefault)
    {
        using var handler = new RequestHandler(async (request, ct) =>
        {
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account));
            Assert.Equal(Account, account);
            Assert.Equal(setDefault ? HttpMethod.Put : HttpMethod.Post, request.Method);
            Assert.Equal(setDefault ? $"/api/skills/{SkillId:D}/default" : $"/api/skills/versions/{VersionId:D}/lifecycle",
                request.RequestUri!.AbsolutePath);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = document.RootElement;
            Assert.Equal("synthetic-reviewed-version", body.GetProperty("idempotencyKey").GetString());
            Assert.Equal(VersionId, body.GetProperty("skillVersionId").GetGuid());
            if (setDefault)
            {
                Assert.Equal(SkillId, body.GetProperty("skillId").GetGuid());
                Assert.Equal(7, body.GetProperty("expectedMetadataVersion").GetInt64());
                Assert.Equal(Hash, body.GetProperty("expectedContentHash").GetString());
            }
            else
            {
                Assert.Equal("Synthetic retirement reason", body.GetProperty("reason").GetString());
                var target = body.GetProperty("target");
                Assert.Equal(SkillId, target.GetProperty("skillId").GetGuid());
                Assert.Equal(ExistingDefaultId, target.GetProperty("defaultVersionId").GetGuid());
                Assert.Equal(7, target.GetProperty("metadataVersion").GetInt64());
                Assert.Equal((int)SkillLifecycleStatus.Published, target.GetProperty("status").GetInt32());
                Assert.Equal(Hash, target.GetProperty("contentHash").GetString());
            }
            return new(HttpStatusCode.Conflict);
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            if (setDefault)
                await client.SetSkillDefaultVersionAsync(new(SkillId, VersionId, 7, "synthetic-reviewed-version", Hash), Account, CancellationToken.None);
            else
                await client.ChangeSkillVersionLifecycleAsync(new(VersionId, SkillLifecycleStatus.Revoked, "Synthetic retirement reason",
                    "synthetic-reviewed-version", new(SkillId, Hash, SkillLifecycleStatus.Published, 7, ExistingDefaultId)),
                    Account, CancellationToken.None);
        });
        Assert.Equal(HttpStatusCode.Conflict, failure.StatusCode);
    }

    [Fact]
    public async Task Readback_is_account_bound_and_preserves_missing_skill()
    {
        using var handler = new RequestHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/skills/{SkillId:D}", request.RequestUri!.AbsolutePath);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account));
            Assert.Equal(Account, account);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        Assert.Null(await new ContextHubApiClient(http).GetBoundSkillAsync(SkillId, Account, CancellationToken.None));
    }

    [Theory]
    [InlineData("rebuild")]
    [InlineData("rollback")]
    [InlineData("readback")]
    public async Task Index_switch_transport_carries_the_preview_account(string operation)
    {
        using var handler = new RequestHandler(async (request, ct) =>
        {
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account));
            Assert.Equal(Account, account);
            var expectedPath = operation switch
            {
                "rebuild" => "/api/skills/reindex",
                "rollback" => $"/api/skills/search-generations/{VersionId:D}/activate",
                _ => "/api/skills/search-generations"
            };
            Assert.Equal(expectedPath, request.RequestUri!.AbsolutePath);
            Assert.Equal(operation == "readback" ? HttpMethod.Get : HttpMethod.Post, request.Method);
            if (operation != "readback")
            {
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var body = document.RootElement;
                Assert.Equal("synthetic-index-switch", body.GetProperty("idempotencyKey").GetString());
                if (operation == "rebuild")
                {
                    Assert.True(body.GetProperty("fullRebuild").GetBoolean());
                    Assert.True(body.GetProperty("activate").GetBoolean());
                }
                else
                {
                    Assert.Equal(VersionId, body.GetProperty("generationId").GetGuid());
                    Assert.Equal("Synthetic rollback reason", body.GetProperty("reason").GetString());
                }
            }
            return new(HttpStatusCode.Forbidden);
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            if (operation == "rebuild")
                await client.ReindexSkillsAsync(new("skill-search-v1", "default", "1", 0.35m, true, true, "synthetic-index-switch"),
                    Account, CancellationToken.None);
            else if (operation == "rollback")
                await client.ActivateSkillSearchGenerationAsync(new(VersionId, "Synthetic rollback reason", "synthetic-index-switch"),
                    Account, CancellationToken.None);
            else
                await client.GetSkillSearchGenerationsAsync(Account, CancellationToken.None);
        });
        Assert.Equal(HttpStatusCode.Forbidden, failure.StatusCode);
    }

    [Theory]
    [InlineData("rebuild")]
    [InlineData("rollback")]
    [InlineData("no-active")]
    public async Task Conditional_index_switch_sends_the_exact_active_expectation_to_the_conditional_route(string operation)
    {
        var activatedAt = new DateTimeOffset(2026, 12, 6, 4, 10, 8, TimeSpan.Zero).AddTicks(1_023_450);
        var expectation = operation == "no-active"
            ? new SkillSearchGenerationExpectation(null, null)
            : new SkillSearchGenerationExpectation(ExistingDefaultId, activatedAt);
        using var handler = new RequestHandler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(operation == "rollback" ? $"/api/skills/search-generations/{VersionId:D}/activate/conditional"
                : "/api/skills/reindex/conditional", request.RequestUri!.AbsolutePath);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account));
            Assert.Equal(Account, account);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var expectedActive = document.RootElement.GetProperty("expectedActive");
            if (operation == "no-active")
            {
                Assert.Equal(JsonValueKind.Null, expectedActive.GetProperty("generationId").ValueKind);
                Assert.Equal(JsonValueKind.Null, expectedActive.GetProperty("activatedAt").ValueKind);
            }
            else
            {
                Assert.Equal(ExistingDefaultId, expectedActive.GetProperty("generationId").GetGuid());
                Assert.Equal(activatedAt, expectedActive.GetProperty("activatedAt").GetDateTimeOffset());
            }

            return new(HttpStatusCode.Forbidden);
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            if (operation == "rollback")
                await client.ActivateSkillSearchGenerationConditionallyAsync(
                    new(VersionId, "Synthetic rollback reason", "synthetic-index-switch") { ExpectedActive = expectation },
                    Account, CancellationToken.None);
            else
                await client.ReindexSkillsConditionallyAsync(
                    new("skill-search-v1", "default", "1", 0.35m, true, true, "synthetic-index-switch") { ExpectedActive = expectation },
                    Account, CancellationToken.None);
        });
        Assert.Equal(HttpStatusCode.Forbidden, failure.StatusCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.MethodNotAllowed, false)]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.MethodNotAllowed, true)]
    public async Task Conditional_index_switch_does_not_fall_back_to_the_old_route(HttpStatusCode statusCode, bool rollback)
    {
        var requests = new List<string>();
        using var handler = new RequestHandler((request, _) =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(statusCode));
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        var request = new SkillReindexRequest("skill-search-v1", "default", "1", 0.35m, true, true, "synthetic-index-switch")
        {
            ExpectedActive = new(null, null)
        };
        var error = await Assert.ThrowsAsync<ConditionalSkillIndexUnavailableException>(() => rollback
            ? client.ActivateSkillSearchGenerationConditionallyAsync(
                new(VersionId, "Synthetic rollback reason", "synthetic-index-switch") { ExpectedActive = new(null, null) },
                Account, CancellationToken.None)
            : client.ReindexSkillsConditionallyAsync(request, Account, CancellationToken.None));
        Assert.Equal(statusCode, error.StatusCode);
        Assert.Equal(rollback ? $"/api/skills/search-generations/{VersionId:D}/activate/conditional" : "/api/skills/reindex/conditional",
            Assert.Single(requests));
    }

    [Fact]
    public async Task Conditional_index_switch_recognizes_the_stable_conflict_code()
    {
        using var handler = new RequestHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent("""{"code":"skill-search-generation-conflict"}""")
        }));
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        await Assert.ThrowsAsync<ConditionalSkillIndexConflictException>(() => client.ActivateSkillSearchGenerationConditionallyAsync(
            new(VersionId, "Synthetic rollback reason", "synthetic-index-switch") { ExpectedActive = new(null, null) },
            Account, CancellationToken.None));
    }

    private sealed class RequestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
