using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Memory.Application;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.DashboardTests;

public sealed class CanonicalTagSplitClientTransportTests
{
    private const string Project = "Team/One & Two+";
    private const string Route = "/api/canonical-tags/";
    private static readonly Guid ProposalId = Guid.NewGuid();
    private static readonly Guid SourceId = Guid.NewGuid();
    private static readonly Guid TargetId = Guid.NewGuid();
    private static readonly ConfirmCanonicalTagSplitRequest Confirmation = new(ProposalId, TargetId, 4, 5, new string('a', 64));
    private static readonly DashboardExportAccount Account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
    [
        new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
        new("contexthub:user_id", Guid.NewGuid().ToString("D"))
    ], "Synthetic")));

    [Fact]
    public async Task Split_routes_are_account_bound_and_preserve_the_reviewed_confirmation()
    {
        string[] candidates = ["resource:one", "resource/two"];
        var preview = new CanonicalTagSplitPreview(SourceId, candidates, 3) { ProposalId = ProposalId, SourceRevision = 4 };
        var review = new CanonicalTagSplitReview(ProposalId, SourceId, TargetId, 4, 5, 2, 1, 0, Confirmation.ImpactSha256);
        var receipt = new CanonicalTagSplitConfirmationResult(ProposalId, SourceId, TargetId, 4, 5, 2,
            new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero), false);
        using var handler = new SplitTransport(async (message, token) =>
        {
            Assert.True(message.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account));
            Assert.Equal(Account, account);
            var uri = message.RequestUri!;
            var query = QueryHelpers.ParseQuery(uri.Query);
            Assert.Equal(Project, Assert.Single(query["projectId"]));
            switch (uri.AbsolutePath)
            {
                case Route + "split-preview":
                    Assert.Equal(HttpMethod.Post, message.Method);
                    Assert.Single(query);
                    using (var document = await JsonDocument.ParseAsync(await message.Content!.ReadAsStreamAsync(token), cancellationToken: token))
                    {
                        var body = document.RootElement;
                        Assert.Equal(2, body.EnumerateObject().Count());
                        Assert.Equal(SourceId, body.GetProperty("sourceId").GetGuid());
                        Assert.Equal(candidates, body.GetProperty("candidateResourceIds").Deserialize<string[]>());
                    }
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(preview) };
                case Route + "split-review":
                    Assert.Equal(HttpMethod.Get, message.Method);
                    Assert.Null(message.Content);
                    Assert.Equal(3, query.Count);
                    Assert.Equal(ProposalId.ToString("D"), Assert.Single(query["proposalId"]));
                    Assert.Equal(TargetId.ToString("D"), Assert.Single(query["targetId"]));
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(review) };
                case Route + "split/confirm":
                    Assert.Equal(HttpMethod.Post, message.Method);
                    Assert.Single(query);
                    Assert.Equal(Confirmation, await message.Content!.ReadFromJsonAsync<ConfirmCanonicalTagSplitRequest>(token));
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(receipt) };
                default:
                    throw new InvalidOperationException($"Unexpected request path {uri.AbsolutePath}.");
            }
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://split.test") };
        IContextHubApiClient client = new ContextHubApiClient(http);

        var observed = await client.PreviewCanonicalTagSplitAsync($" {Project} ", SourceId, candidates, Account, default);
        Assert.Equal(preview.ProposalId, observed.ProposalId);
        Assert.Equal(preview.SourceId, observed.SourceId);
        Assert.Equal(preview.SourceRevision, observed.SourceRevision);
        Assert.Equal(preview.TotalBindings, observed.TotalBindings);
        Assert.Equal(candidates, observed.CandidateResourceIds);
        Assert.Equal(review, await client.ReviewCanonicalTagSplitAsync(Project, ProposalId, TargetId, Account, default));
        Assert.Equal(receipt, await client.ConfirmCanonicalTagSplitAsync(Project, Confirmation, Account, default));
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData("preview", HttpStatusCode.BadRequest)]
    [InlineData("review", HttpStatusCode.NotFound)]
    [InlineData("review", HttpStatusCode.Conflict)]
    [InlineData("confirm", HttpStatusCode.Conflict)]
    [InlineData("confirm", HttpStatusCode.ServiceUnavailable)]
    public async Task Split_preserves_HTTP_failures_without_automatically_resending(string action, HttpStatusCode status)
    {
        using var handler = new SplitTransport((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = JsonContent.Create(new { code = "SyntheticFailure" })
        }));
        using var http = new HttpClient(handler) { BaseAddress = new("https://split.test") };
        var client = new ContextHubApiClient(http);
        Task Send() => action switch
        {
            "preview" => client.PreviewCanonicalTagSplitAsync(Project, SourceId, ["resource"], Account, default),
            "review" => client.ReviewCanonicalTagSplitAsync(Project, ProposalId, TargetId, Account, default),
            "confirm" => client.ConfirmCanonicalTagSplitAsync(Project, Confirmation, Account, default),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        var failure = await Assert.ThrowsAsync<HttpRequestException>(Send);
        Assert.Equal(status, failure.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class SplitTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return respond(request, cancellationToken);
        }
    }
}
