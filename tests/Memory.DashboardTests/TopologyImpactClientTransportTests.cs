using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Memory.Application;
using Memory.Dashboard.Services;

namespace Memory.DashboardTests;

public sealed class TopologyImpactClientTransportTests
{
    private const string PreviewRoute = "/api/projects/hierarchy/impact-preview/coverage";
    private const string ApplyRoute = "/api/projects/hierarchy/impact-preview/apply";
    private const string SyntheticProof = "synthetic-preview-proof";
    private static readonly DashboardExportAccount Account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
    [
        new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
        new("contexthub:user_id", Guid.NewGuid().ToString("D"))
    ], "Synthetic")));
    private static readonly TopologyImpactApplyRequest ApplyRequest = new("parent/one", "child/two", "repository", 4, SyntheticProof);

    [Fact]
    public async Task Preview_reads_coverage_and_apply_returns_authoritative_receipt_for_the_original_account()
    {
        var preview = new TopologyImpactCoverageRequest(ApplyRequest.ParentProjectId, ApplyRequest.ChildProjectId,
            ApplyRequest.Dimension, ApplyRequest.ExpectedRevision);
        var coverage = new TopologyImpactCoverageResult(preview.ExpectedRevision, new(2, 2, 0, 2), new(2, 2, 0, 0))
        {
            PreviewToken = SyntheticProof,
            PreviewExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        var receipt = new TopologyImpactApplyResult(5, false, Guid.NewGuid());
        using var handler = new TopologyTransport(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account));
            Assert.Equal(Account, account);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequireCookieSessionOption, out var requireCookieSession));
            Assert.True(requireCookieSession);
            if (request.RequestUri!.AbsolutePath == PreviewRoute)
            {
                Assert.Equal(preview, await request.Content!.ReadFromJsonAsync<TopologyImpactCoverageRequest>(cancellationToken));
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(coverage) };
            }

            Assert.Equal(ApplyRoute, request.RequestUri!.AbsolutePath);
            Assert.Equal(ApplyRequest, await request.Content!.ReadFromJsonAsync<TopologyImpactApplyRequest>(cancellationToken));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(receipt) };
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://topology.test") };
        var client = new ContextHubApiClient(http);

        Assert.Equal(coverage, await client.PreviewTopologyImpactCoverageAsync(preview, Account, default));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(receipt, await client.ApplyTopologyImpactAsync(ApplyRequest, Account, default));
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task Apply_preserves_failure_status_without_resending_or_disclosing_the_proof(HttpStatusCode status)
    {
        using var handler = new TopologyTransport((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            ReasonPhrase = SyntheticProof,
            Content = JsonContent.Create(new { diagnostic = SyntheticProof })
        }));
        using var http = new HttpClient(handler) { BaseAddress = new("https://topology.test") };
        var client = new ContextHubApiClient(http);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.ApplyTopologyImpactAsync(ApplyRequest, Account, default));
        Assert.Equal(status, error.StatusCode);
        Assert.DoesNotContain(SyntheticProof, error.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class TopologyTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return respond(request, cancellationToken);
        }
    }
}
