using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Http;

namespace Memory.DashboardTests;

public sealed class WorkItemEditingClientTests
{
    private static readonly Guid Id = Guid.NewGuid();
    private static WorkItemEditCommand Command() => new("ContextHub", Id, 7, "original-key", WorkItemEditOperation.Update, new(Title: "draft"));
    private static ProjectWorkItemResult Item() => new(Id, "ContextHub", "title", "", [], [], ProjectWorkItemStatus.Pending,
        0, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null)
    { Revision = 7 };
    private static ContextHubApiClient Client(Handler handler) => new(new HttpClient(handler) { BaseAddress = new("https://synthetic.invalid") });

    [Fact]
    public async Task Account_bound_editing_preserves_the_signed_in_actor_without_an_ambient_http_request()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
            [new("contexthub:tenant_id", tenantId.ToString("D")), new("contexthub:user_id", userId.ToString("D"))], "synthetic-cookie")));
        var handler = new Handler(request =>
        {
            request.Headers.GetValues("X-ContextHub-Act-As-TenantId").Should().Equal(tenantId.ToString("D"));
            request.Headers.GetValues("X-ContextHub-Act-As-UserId").Should().Equal(userId.ToString("D"));
            return new(HttpStatusCode.NotFound);
        });
        using var transport = new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = handler };
        using var httpClient = new HttpClient(transport) { BaseAddress = new("https://synthetic.invalid") };
        IWorkItemEditingApi client = new ContextHubApiClient(httpClient);

        (await client.GetWorkItemForEditAsync("ContextHub", Id, account, default)).Should().BeNull();
        handler.Path.Should().Contain("projectId=ContextHub");
        var command = Command();
        var rejected = await FluentActions.Awaiting(() => client.ApplyWorkItemEditAsync(command, account, default))
            .Should().ThrowAsync<HttpRequestException>();
        rejected.Which.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var recovery = new WorkItemEditRecoveryRequest(command.ProjectId, Id, command.RequestId, WorkItemEditContract.Hash(command));
        (await client.RecoverWorkItemEditAsync(recovery, account, default)).Should().BeNull();
        handler.Calls.Should().Be(3);
    }

    [Fact]
    public async Task Legacy_work_item_list_retains_the_unavailable_status_at_the_requested_offset()
    {
        var handler = new Handler(_ => new(HttpStatusCode.ServiceUnavailable));
        using var http = new HttpClient(handler) { BaseAddress = new("https://synthetic.invalid") };
        var client = new ContextHubApiClient(http);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetProjectWorkItemsAsync(
            new("Team/ContextHub", Limit: 101, Offset: 400), CancellationToken.None));

        ContextHubApiClient.GetInventoryHttpFailure(failure)?.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        handler.Calls.Should().BeGreaterThan(1);
        handler.Path.Should().Contain("projectId=Team%2FContextHub").And.Contain("offset=400");
    }

    [Fact]
    public async Task Read_list_forwards_the_page_boundary_with_the_original_project_and_filters()
    {
        var handler = new Handler(_ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { Item() }) });
        var client = Client(handler);
        await client.GetProjectWorkItemsAsync(new("Team/ContextHub", Status: ProjectWorkItemStatus.InProgress,
            Limit: 101, IncludeArchived: true, Offset: 100, DefinitionState: ProjectWorkItemDefinitionState.Draft)
        { Query = "tag_% & draft" }, default);
        handler.Path.Should().StartWith("/api/work-items?").And.Contain("projectId=Team%2FContextHub")
            .And.Contain("status=InProgress").And.Contain("definitionState=Draft").And.Contain("limit=101")
            .And.Contain("offset=100").And.Contain("query=tag_%25%20%26%20draft").And.Contain("includeArchived=True");

        await client.GetProjectWorkItemsAsync(new("Team/ContextHub", Limit: 101), default);
        handler.Path.Should().NotContain("offset=").And.NotContain("query=");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_update_omits_unspecified_dueAt_and_explicit_clear_is_typed(bool clear)
    {
        var handler = new Handler(_ => new(HttpStatusCode.OK) { Content = JsonContent.Create(Item()) });
        var request = new ProjectWorkItemUpdateRequest(Id, Title: clear ? null : "draft", ExpectedRevision: 7, RequestId: "key",
            Edit: clear ? new(DueAt: new(EditDueAtMode.Clear)) : null);
        await Client(handler).UpdateProjectWorkItemAsync(request, default);
        using var json = JsonDocument.Parse(handler.Body!);
        json.RootElement.TryGetProperty("dueAt", out _).Should().BeFalse();
        if (clear) json.RootElement.GetProperty("edit").GetProperty("dueAt").GetProperty("mode").GetInt32().Should().Be((int)EditDueAtMode.Clear);
        json.RootElement.GetProperty("expectedRevision").GetInt64().Should().Be(7);
    }

    [Fact]
    public async Task Read_response_must_match_the_original_project_and_target()
    {
        var handler = new Handler(_ => new(HttpStatusCode.OK) { Content = JsonContent.Create(Item() with { ProjectId = "Other" }) });
        await FluentActions.Awaiting(() => Client(handler).GetWorkItemForEditAsync("ContextHub", Id, default))
            .Should().ThrowAsync<InvalidDataException>();
        handler.Path.Should().Contain("projectId=ContextHub").And.Contain("includeArchived=true");
    }

    [Theory]
    [InlineData("{\"code\":\"MissingReadVersion\",\"currentRevision\":null}", true)]
    [InlineData("{\"code\":\"StaleReadVersion\",\"currentRevision\":9}", true)]
    [InlineData("{\"code\":\"unrecognized\"}", false)]
    public async Task Known_conflicts_are_definite_but_unknown_payloads_are_not_discarded_as_known_rejections(string body, bool known)
    {
        var handler = new Handler(_ => new(HttpStatusCode.Conflict) { Content = new StringContent(body) });
        var error = await Record.ExceptionAsync(() => Client(handler).ApplyWorkItemEditAsync(Command(), default));
        if (known) error.Should().BeOfType<SafeEditConflictException>();
        else error.Should().BeOfType<InvalidDataException>();
    }

    [Fact]
    public async Task Unsupported_response_after_submission_remains_unknown_in_the_real_draft_controller()
    {
        var handler = new Handler(request => request.Method == HttpMethod.Get
            ? new(HttpStatusCode.OK) { Content = JsonContent.Create(Item()) }
            : throw new NotSupportedException("synthetic encoding failure after dispatch"));
        using var state = new WorkItemEditDraftState(Client(handler), () => "retained-key");
        state.Bind("ContextHub", Id, "subject"); await state.LoadAsync(); state.SetDraft(new(Title: "draft"));
        await state.ApplyAsync();
        state.OutcomeUnknown.Should().BeTrue(); state.CaptureCheckpoint()!.RequestId.Should().Be("retained-key");
        state.HasDraft.Should().BeTrue(); handler.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Recovery_404_is_null_not_an_authority_to_resubmit_and_keeps_the_exact_fingerprint()
    {
        var handler = new Handler(_ => new(HttpStatusCode.NotFound));
        var command = Command(); var request = new WorkItemEditRecoveryRequest(command.ProjectId, Id, command.RequestId, WorkItemEditContract.Hash(command));
        (await Client(handler).RecoverWorkItemEditAsync(request, default)).Should().BeNull();
        handler.Method.Should().Be(HttpMethod.Get); handler.Path.Should().Contain("edit-receipts").And.Contain("requestId=original-key")
            .And.Contain("expectedRequestHash=" + request.ExpectedRequestHash).And.Contain("hashVersion=WorkItemEditIntent%2Fv2");
        handler.Calls.Should().Be(1);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public string Path { get; private set; } = "";
        public HttpMethod? Method { get; private set; }
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++; Path = request.RequestUri!.PathAndQuery; Method = request.Method;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return response(request);
        }
    }
}
