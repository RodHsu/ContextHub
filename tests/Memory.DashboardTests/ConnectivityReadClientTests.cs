using System.Net;
using Memory.Dashboard.Services;

namespace Memory.DashboardTests;

public sealed class ConnectivityReadClientTests
{
    public static IEnumerable<object[]> ConnectivityFailures =>
        from path in new[] { "settings", "status", "summaries", "recent" }
        from status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.ServiceUnavailable }
        select new object[] { path, status };

    [Theory]
    [MemberData(nameof(ConnectivityFailures))]
    public async Task Connectivity_client_retains_http_status_without_retrying_access_denials(string path, HttpStatusCode status)
    {
        using var transport = new ConnectivityTransport(path, status);
        using var http = new HttpClient(transport) { BaseAddress = new("https://connectivity.test") };
        var client = new ContextHubApiClient(http);

        var error = await Record.ExceptionAsync(() => path switch
        {
            "settings" => client.GetAgentConnectivitySettingsAsync(CancellationToken.None),
            "status" => client.GetAgentConnectivityStatusAsync("test", CancellationToken.None),
            "summaries" => client.GetAgentConnectivitySummariesAsync(new(ProjectId: "test"), CancellationToken.None),
            "recent" => client.GetRecentAgentConnectivityObservationsAsync("test", null, 100, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(path))
        });

        Assert.NotNull(error);
        Assert.Equal(status, ContextHubApiClient.GetInventoryHttpFailure(error)?.StatusCode);
        if (status == HttpStatusCode.ServiceUnavailable)
            Assert.True(transport.Calls > 1);
        else
            Assert.Equal(1, transport.Calls);
    }

    private sealed class ConnectivityTransport(string path, HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/agent-connectivity/{path}", request.RequestUri!.AbsolutePath);
            Calls++;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}
