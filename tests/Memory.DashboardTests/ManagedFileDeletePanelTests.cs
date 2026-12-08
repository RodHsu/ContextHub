using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class ManagedFileDeletePanelTests
{
    private static readonly ManagedFileInventoryResult Source = new(Guid.NewGuid(), Guid.NewGuid(), "evidence.pdf", "Team/One",
        FileAssetState.Active, 3, FileVersionLifecycle.Ready, FileClassification.Normal, 7, false, null, 0, null, 0,
        DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task Only_the_open_confirmation_can_submit_its_deletion_reason()
    {
        await using var fixture = new DeletePanelFixture();
        await fixture.MountAsync();
        await fixture.ClickAsync("準備刪除");
        await fixture.FillReasonAsync("Cancelled reason");
        var previousForm = fixture.Form;

        await fixture.ClickAsync("取消");
        await fixture.ClickAsync("準備刪除");
        await fixture.FillReasonAsync("Current reason");
        var accountReads = fixture.Authentication.Reads;

        await fixture.InvokeCapturedSubmitAsync(previousForm);

        fixture.Authentication.Reads.Should().Be(accountReads);
        fixture.Calls.Should().BeEmpty();
        fixture.Recovery.Should().BeEmpty();
        await fixture.SubmitAsync();

        var call = fixture.Calls.Should().ContainSingle().Which;
        call.Url.Should().Be($"/api/files/{Source.FileId:D}/delete");
        var request = fixture.Confirmed.Should().ContainSingle().Which;
        request.Reason.Should().Be("Current reason");
        request.Target.Should().Be(new FileDeleteTarget(Source.ProjectId, Source.FileVersionId, Source.ClassificationRevision));
        call.Body.GetProperty("requestId").GetString().Should().Be(request.RequestId);
        call.Body.GetProperty("reason").GetString().Should().Be(request.Reason);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Only_the_retry_action_can_replay_the_original_deletion_after_an_unknown_outcome(
        bool loseFirstResponse, bool contradictFirstResponse)
    {
        await using var fixture = new DeletePanelFixture(loseFirstResponse, contradictFirstResponse);
        await fixture.MountAsync();
        await fixture.ClickAsync("準備刪除");
        await fixture.FillReasonAsync("Original reason");
        var previousForm = fixture.Form;
        await fixture.SubmitAsync();

        var original = fixture.Calls.Should().ContainSingle().Which;
        var pending = fixture.Recovery.Should().ContainSingle().Which;
        pending.Keep.Should().BeTrue();
        fixture.Confirmed.Should().BeEmpty();
        var accountReads = fixture.Authentication.Reads;

        await fixture.InvokeCapturedSubmitAsync(previousForm);

        fixture.Authentication.Reads.Should().Be(accountReads);
        fixture.Recovery.Should().ContainSingle();
        fixture.Calls.Should().ContainSingle();
        await fixture.ClickAsync("重試同一筆刪除");

        fixture.Calls.Should().HaveCount(2);
        fixture.Calls[1].Url.Should().Be(original.Url);
        fixture.Calls[1].Body.GetRawText().Should().Be(original.Body.GetRawText());
        fixture.Confirmed.Should().ContainSingle().Which.Should().Be(pending.Request);
        fixture.Recovery.Should().Equal(pending, (pending.Request, true), (pending.Request, false));
    }

    [Fact]
    public async Task A_receipt_declined_by_the_parent_keeps_the_original_recovery()
    {
        await using var fixture = new DeletePanelFixture(publishReceipt: false);
        await fixture.MountAsync();
        await fixture.ClickAsync("準備刪除");
        await fixture.FillReasonAsync("Original reason");
        await fixture.SubmitAsync();

        fixture.Confirmed.Should().BeEmpty();
        var pending = fixture.Recovery.Should().ContainSingle().Which;
        pending.Keep.Should().BeTrue();
        fixture.Calls.Should().ContainSingle().Which.Body.GetProperty("requestId").GetString().Should().Be(pending.Request.RequestId);
        await fixture.ClickAsync("重試同一筆刪除");
        fixture.Calls.Should().HaveCount(2);
        fixture.Calls[1].Body.GetRawText().Should().Be(fixture.Calls[0].Body.GetRawText());
    }

    private sealed class DeletePanelFixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly HttpClient _http;
        private readonly WorkItemEditorTestRenderer _renderer;

        public DeletePanelFixture(bool loseFirstResponse = false, bool contradictFirstResponse = false, bool publishReceipt = true)
        {
            PublishReceipt = publishReceipt;
            _http = new HttpClient(new DeleteHandler(async (request, token) =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Calls.Add((request.RequestUri!.PathAndQuery, body.RootElement.Clone()));
                if (loseFirstResponse && Calls.Count == 1) throw new HttpRequestException("Response was lost.");

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        requestId = body.RootElement.GetProperty("requestId").GetString(),
                        requiresUserDecision = false,
                        state = FileDeletionState.LogicalDeleted,
                        records = new[]
                        {
                            new
                            {
                                deletionId = Guid.NewGuid(),
                                fileAssetId = Source.FileId,
                                state = FileDeletionState.LogicalDeleted,
                                legalHold = contradictFirstResponse && Calls.Count == 1
                            }
                        }
                    })
                };
            }))
            { BaseAddress = new Uri("https://context-hub.example.test") };
            _services = new ServiceCollection().AddLogging().AddSingleton<AuthenticationStateProvider>(Authentication)
                .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(_http)).BuildServiceProvider();
            _renderer = new WorkItemEditorTestRenderer(_services, _services.GetRequiredService<ILoggerFactory>());
        }

        public DeleteAuthenticationState Authentication { get; } = new();
        public List<(string Url, JsonElement Body)> Calls { get; } = [];
        public List<(FileDeleteRequest Request, bool Keep)> Recovery { get; } = [];
        public List<FileDeleteRequest> Confirmed { get; } = [];
        private bool PublishReceipt { get; }
        public WorkItemEditorElement Form => _renderer.Elements().Single(element => element.Tag == "form");

        public Task MountAsync() => _renderer.MountAsync<ManagedFileDeletePanel>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                [nameof(ManagedFileDeletePanel.Source)] = Source,
                [nameof(ManagedFileDeletePanel.IsCurrentSource)] = (Func<bool>)(() => true),
                [nameof(ManagedFileDeletePanel.FindRecovery)] = (Func<DashboardExportAccount, FileDeleteRequest?>)(
                    _ => Recovery.LastOrDefault() is { Keep: true } pending ? pending.Request : null),
                [nameof(ManagedFileDeletePanel.UpdateRecovery)] =
                    (Action<DashboardExportAccount, FileDeleteRequest, bool>)((_, request, keep) => Recovery.Add((request, keep))),
                [nameof(ManagedFileDeletePanel.OnConfirmed)] = EventCallback.Factory.Create<(
                    DashboardExportAccount Account, FileDeleteRequest Request, FileDeleteResult Result)>(this, result =>
                    {
                        if (!PublishReceipt) return;
                        Confirmed.Add(result.Request);
                        Recovery.Add((result.Request, false));
                    })
            }));

        public Task ClickAsync(string label) => _renderer.DispatchAsync(
            _renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == label),
            "onclick", new MouseEventArgs());

        public Task FillReasonAsync(string reason) => _renderer.DispatchAsync(
            _renderer.Elements().Single(element => element.Tag == "textarea"), "oninput", new ChangeEventArgs { Value = reason });

        public Task SubmitAsync() => _renderer.DispatchAsync(Form, "onsubmit", EventArgs.Empty);

        // Invoke the captured rendered callback after the renderer retires its event ID.
        public Task InvokeCapturedSubmitAsync(WorkItemEditorElement form)
            => _renderer.Dispatcher.InvokeAsync(() => form.Attribute("onsubmit") switch
            {
                EventCallback<EventArgs> typed => typed.InvokeAsync(EventArgs.Empty),
                EventCallback callback => callback.InvokeAsync(EventArgs.Empty),
                MulticastDelegate callback => new EventCallbackWorkItem(callback).InvokeAsync(EventArgs.Empty),
                _ => throw new InvalidOperationException("Expected a rendered submit callback.")
            });

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeRendererAsync();
            await _services.DisposeAsync();
            _http.Dispose();
        }
    }

    private sealed class DeleteAuthenticationState : AuthenticationStateProvider
    {
        private readonly AuthenticationState _state = new(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D")),
            new(DashboardExportAccount.SessionIdClaim, Guid.NewGuid().ToString("D"))
        ], "Synthetic")));

        public int Reads { get; private set; }

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            Reads++;
            return Task.FromResult(_state);
        }
    }

    private sealed class DeleteHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
