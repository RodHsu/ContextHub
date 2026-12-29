using System.Net;
using Memory.Application;
using Memory.Dashboard.Services;

namespace Memory.DashboardTests;

public sealed class SourceSyncClientTests
{
    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task SourceSync_submission_preserves_failure_status_without_retrying(HttpStatusCode status)
    {
        var sourceId = Guid.NewGuid();
        using var transport = new SourceTransport(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"/api/sources/{sourceId}/sync", request.RequestUri!.AbsolutePath);
            return new(status);
        });
        using var http = new HttpClient(transport) { BaseAddress = new("https://sources.test") };
        var client = new ContextHubApiClient(http);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.SyncSourceAsync(sourceId, new(sourceId), CancellationToken.None));
        Assert.Equal(status, failure.StatusCode);
        Assert.Equal(1, transport.Calls);
    }

    [Fact]
    public async Task SourceSync_catalog_preserves_unavailable_status_after_get_retries()
    {
        using var transport = new SourceTransport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/sources", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.ServiceUnavailable);
        });
        using var http = new HttpClient(transport) { BaseAddress = new("https://sources.test") };
        var client = new ContextHubApiClient(http);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetSourcesAsync(new SourceListRequest(), CancellationToken.None));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        Assert.True(transport.Calls > 1);
    }

    private sealed class SourceTransport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }
}
