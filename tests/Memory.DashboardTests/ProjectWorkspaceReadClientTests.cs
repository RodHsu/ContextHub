using System.Net;
using Memory.Dashboard.Services;

namespace Memory.DashboardTests;

public sealed class ProjectWorkspaceReadClientTests
{
    [Theory]
    [InlineData("information")]
    [InlineData("hierarchy")]
    public async Task Legacy_project_workspace_read_retains_the_service_failure_status(string resource)
    {
        using var handler = new ProjectReadTransport(resource, HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler) { BaseAddress = new("https://project-workspace.test") };
        var client = new ContextHubApiClient(http);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => resource == "information"
            ? client.GetProjectInformationAsync("test-project", CancellationToken.None)
            : (Task)client.GetProjectChildrenAsync("test-project", CancellationToken.None));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ContextHubApiClient.GetInventoryHttpFailure(error)?.StatusCode);
    }

    [Fact]
    public async Task Missing_project_description_remains_distinct_from_an_unavailable_read()
    {
        using var handler = new ProjectReadTransport("information", HttpStatusCode.NotFound);
        using var http = new HttpClient(handler) { BaseAddress = new("https://project-workspace.test") };
        var client = new ContextHubApiClient(http);

        Assert.Null(await client.GetProjectInformationAsync("test-project", CancellationToken.None));
    }

    private sealed class ProjectReadTransport(string resource, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/projects/{resource}/test-project", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}
