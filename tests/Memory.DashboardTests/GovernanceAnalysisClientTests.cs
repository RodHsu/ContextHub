using System.Net;
using Memory.Application;
using Memory.Dashboard.Services;

namespace Memory.DashboardTests;

public sealed class GovernanceAnalysisClientTests
{
    [Fact]
    public async Task Catalog_failure_preserves_http_status_after_get_retries()
    {
        using var transport = new UnavailableGovernanceTransport(HttpMethod.Get, "/api/governance/findings");
        using var http = new HttpClient(transport) { BaseAddress = new("https://governance.test") };
        var client = new ContextHubApiClient(http);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetGovernanceFindingsAsync(new GovernanceFindingListRequest(), CancellationToken.None));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.True(transport.Calls > 1);
    }

    [Theory]
    [InlineData("analyze")]
    [InlineData("accept")]
    [InlineData("dismiss")]
    public async Task Mutation_failure_preserves_http_status_without_resending(string operation)
    {
        var id = Guid.NewGuid();
        var path = operation == "analyze" ? "/api/governance/analyze" : $"/api/governance/findings/{id}/{operation}";
        using var transport = new UnavailableGovernanceTransport(HttpMethod.Post, path);
        using var http = new HttpClient(transport) { BaseAddress = new("https://governance.test") };
        var client = new ContextHubApiClient(http);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => operation switch
        {
            "analyze" => client.AnalyzeGovernanceAsync(new GovernanceAnalyzeRequest(), CancellationToken.None),
            "accept" => client.AcceptGovernanceFindingAsync(id, CancellationToken.None),
            "dismiss" => client.DismissGovernanceFindingAsync(id, CancellationToken.None),
            _ => throw new InvalidOperationException($"Unexpected governance operation {operation}.")
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(1, transport.Calls);
    }

    private sealed class UnavailableGovernanceTransport(HttpMethod method, string path) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(method, request.Method);
            Assert.Equal(path, request.RequestUri!.AbsolutePath);
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
