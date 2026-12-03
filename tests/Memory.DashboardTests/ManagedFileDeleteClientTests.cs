using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Memory.Application;
using Memory.Dashboard.Services;
using Memory.Domain;

namespace Memory.DashboardTests;

public sealed class ManagedFileDeleteClientTests
{
    private static readonly FileDeleteRequest Request = new(Guid.NewGuid(), "Synthetic deletion", Guid.NewGuid().ToString("D"),
        new("Team/One", Guid.NewGuid(), 7));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Deletion_client_checks_the_account_bound_request_and_redacted_receipt(bool wrongRequest, bool wrongFile)
    {
        var account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D"))
        ], "Synthetic")));
        var deletionId = Guid.NewGuid();
        var state = FileDeletionState.PhysicalDeletePending;
        using var handler = new DeleteHandler(async (sent, ct) =>
        {
            Assert.Equal(HttpMethod.Post, sent.Method);
            Assert.Equal($"/api/files/{Request.FileId:D}/delete", sent.RequestUri!.PathAndQuery);
            Assert.True(sent.Options.TryGetValue(DashboardExportAccount.RequestOption, out var bound));
            Assert.Equal(account, bound);
            using var json = JsonDocument.Parse(await sent.Content!.ReadAsStringAsync(ct));
            var body = json.RootElement;
            Assert.Equal(Request.RequestId, body.GetProperty("requestId").GetString());
            Assert.Equal(Request.Reason, body.GetProperty("reason").GetString());
            var target = body.GetProperty("target");
            Assert.Equal(Request.Target!.ProjectId, target.GetProperty("projectId").GetString());
            Assert.Equal(Request.Target.LatestVersionId, target.GetProperty("latestVersionId").GetGuid());
            Assert.Equal(Request.Target.ClassificationRevision, target.GetProperty("classificationRevision").GetInt64());

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    requestId = wrongRequest ? Guid.NewGuid().ToString("D") : Request.RequestId,
                    requiresUserDecision = false,
                    state,
                    records = new[] { new { deletionId, fileAssetId = wrongFile ? Guid.NewGuid() : Request.FileId, state } }
                })
            };
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var api = new ContextHubApiClient(http);
        if (wrongRequest || wrongFile)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => api.RequestManagedFileDeleteAsync(Request, account));
            return;
        }

        var reply = await api.RequestManagedFileDeleteAsync(Request, account);
        Assert.Equal(state, reply.State);
        var record = Assert.Single(reply.Records);
        Assert.Equal(deletionId, record.Id);
        Assert.Equal(Request.RequestId, record.RequestId);
        Assert.Equal(Guid.Empty, record.ManagedObjectId);
    }

    private sealed class DeleteHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
