using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Memory.Application;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.DashboardTests;

public sealed class ManagedFileUsageClientTests
{
    private static readonly DashboardExportAccount Account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
    [
        new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
        new("contexthub:user_id", Guid.NewGuid().ToString("D"))
    ], "Synthetic")));

    [Theory]
    [InlineData(" Team/One?x=1&y=2 ", "Team/One?x=1&y=2")]
    [InlineData("*", "*")]
    public async Task Usage_request_binds_the_original_account_and_project(string project, string expectedProject)
    {
        using var handler = new UsageHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/dashboard/operations/managed-file-usage", request.RequestUri!.AbsolutePath);
            var query = Assert.Single(QueryHelpers.ParseQuery(request.RequestUri.Query));
            Assert.Equal("projectId", query.Key);
            Assert.Equal(expectedProject, Assert.Single(query.Value));
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account));
            Assert.Equal(Account, account);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new ManagedFileUsageResult { PrimaryDeletedPlaintextBytes = 9_007_199_254_740_993 })
            };
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var result = await new ContextHubApiClient(http).GetManagedFileUsageAsync(project, Account, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(0, result.ReadyObjectCount);
        Assert.Equal(9_007_199_254_740_993, result.PrimaryDeletedPlaintextBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_or_negative_usage_cannot_be_reported_as_zero(bool negative)
    {
        using var handler = new UsageHandler(_ => new(HttpStatusCode.OK)
        {
            Content = negative
                ? JsonContent.Create(new ManagedFileUsageResult { ActiveUploadReceivedBytes = -1 })
                : JsonContent.Create(new { readyObjectCount = 0 })
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        await Assert.ThrowsAsync<JsonException>(() => client.GetManagedFileUsageAsync("project", Account, CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Usage_read_preserves_denial_and_availability_status(HttpStatusCode status)
    {
        using var handler = new UsageHandler(_ => new(status));
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetManagedFileUsageAsync("project", Account, CancellationToken.None));
        Assert.Equal(status, failure.StatusCode);
    }

    private sealed class UsageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
