using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class SkillPublicationPanelTests
{
    private const string ApprovalNeeded = "此版本需要核准證據。";
    private const string Denied = "目前帳號無法發布此版本。";
    private const string Unconfirmed = "尚未確認發布結果，可重試同一筆請求。";
    private const string ReadbackPending = "已收到發布回執，尚未核對發布版本。";

    [Fact]
    public async Task Ordinary_publish_sends_no_approval_and_pins_the_current_version_hash_and_account()
    {
        await using var fixture = new Fixture();
        await fixture.MountAsync();

        await fixture.ClickAsync("發布版本");

        var sent = fixture.Requests.Should().ContainSingle().Subject;
        sent.Account.Should().Be(fixture.Authentication.Account);
        sent.Path.Should().Be($"/api/skills/versions/{fixture.Version.Id:D}/publish");
        sent.Body.SkillVersionId.Should().Be(fixture.Version.Id);
        sent.Body.ExpectedContentHash.Should().Be(fixture.Version.ContentHash);
        sent.Body.IdempotencyKey.Should().NotBeNullOrWhiteSpace();
        sent.Body.ApprovalGranted.Should().BeFalse();
        sent.Body.ApprovalEvidence.Should().BeNull();
        fixture.Published.Should().BeEquivalentTo(new[] { fixture.ConfirmedVersion });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Evidence_is_sent_only_after_current_version_review_is_explicitly_selected(bool proactivelySelect)
    {
        await using var fixture = new Fixture();
        fixture.Reply = (sent, _) => Task.FromResult(sent.Body.ApprovalEvidence is null
            ? Problem(HttpStatusCode.Conflict, "SkillPublishApprovalRequired")
            : Ok(fixture.ConfirmedVersion));
        await fixture.MountAsync();

        if (proactivelySelect)
        {
            await fixture.ChangeAsync("skill-publish-approved", true);
            fixture.Requests.Should().BeEmpty();
        }
        else
        {
            await fixture.ClickAsync("發布版本");
            fixture.PageText.Should().Contain(ApprovalNeeded);
            fixture.Requests.Should().ContainSingle().Which.Body.ApprovalGranted.Should().BeFalse();
            fixture.Published.Should().BeEmpty();
        }

        await fixture.ChangeAsync("skill-publish-reference", "  synthetic-review-reference  ");
        await fixture.ChangeAsync("skill-publish-reason", "  synthetic review reason  ");
        await fixture.ChangeAsync("skill-publish-canary", "  synthetic-canary  ");
        await fixture.ClickAsync("發布版本");

        var reviewed = fixture.Requests.Last();
        fixture.Requests.Should().HaveCount(proactivelySelect ? 1 : 2);
        reviewed.Account.Should().Be(fixture.Authentication.Account);
        reviewed.Body.ApprovalGranted.Should().BeTrue();
        reviewed.Body.ApprovalEvidence.Should().Be(new SkillPublishApprovalEvidence(
            "synthetic-review-reference", "synthetic review reason", SelfTestWaiverGranted: false, CanaryReference: "synthetic-canary"));
        reviewed.Body.SkillVersionId.Should().Be(fixture.Version.Id);
        reviewed.Body.ExpectedContentHash.Should().Be(fixture.Version.ContentHash);
        if (!proactivelySelect)
            reviewed.Body.IdempotencyKey.Should().NotBe(fixture.Requests[0].Body.IdempotencyKey);
        fixture.Published.Should().BeEquivalentTo(new[] { fixture.ConfirmedVersion });
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_known_permission_denial_hides_raw_error_detail_and_never_confirms_publication(HttpStatusCode status)
    {
        await using var fixture = new Fixture();
        fixture.Reply = (_, _) => Task.FromResult(Problem(status, "SyntheticDenied"));
        await fixture.MountAsync();
        await fixture.ChangeAsync("skill-publish-approved", true);
        await fixture.ChangeAsync("skill-publish-reference", "synthetic-reference");
        await fixture.ChangeAsync("skill-publish-reason", "synthetic review");
        await fixture.ChangeAsync("skill-publish-self-test-waiver", true);

        await fixture.ClickAsync("發布版本");

        fixture.Requests.Should().ContainSingle().Which.Body.ApprovalEvidence!.SelfTestWaiverGranted.Should().BeTrue();
        fixture.PageText.Should().Contain(Denied).And.NotContain("synthetic private problem detail").And.NotContain(Unconfirmed);
        fixture.Published.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unknown_result_retries_the_identical_request_only_for_the_current_account(bool switchAccount)
    {
        await using var fixture = new Fixture();
        fixture.Reply = (_, _) => fixture.Requests.Count == 1
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException("synthetic private lost response"))
            : Task.FromResult(Ok(fixture.ConfirmedVersion));
        await fixture.MountAsync();
        await fixture.ChangeAsync("skill-publish-approved", true);
        await fixture.ChangeAsync("skill-publish-reference", "synthetic-original-reference");
        await fixture.ChangeAsync("skill-publish-reason", "synthetic original reason");
        await fixture.ChangeAsync("skill-publish-self-test-waiver", true);
        var initialForm = fixture.Form;
        await fixture.ClickAsync("發布版本");

        fixture.PageText.Should().Contain(Unconfirmed).And.NotContain("synthetic private lost response");
        fixture.Requests.Should().ContainSingle().Which.Body.ApprovalEvidence!.SelfTestWaiverGranted.Should().BeTrue();
        fixture.Published.Should().BeEmpty();
        await fixture.AssertInertAsync(initialForm);

        if (switchAccount)
            fixture.Authentication.ChangeAccount(notify: false);
        await fixture.ClickAsync("重試發布");

        if (switchAccount)
        {
            fixture.Requests.Should().ContainSingle();
            fixture.Published.Should().BeEmpty();
        }
        else
        {
            fixture.Requests.Should().HaveCount(2);
            fixture.Requests[1].Should().Be(fixture.Requests[0]);
            fixture.Published.Should().BeEquivalentTo(new[] { fixture.ConfirmedVersion });
        }
    }

    [Fact]
    public async Task Initial_form_cannot_submit_approval_evidence_entered_after_that_render()
    {
        await using var fixture = new Fixture();
        await fixture.MountAsync();
        await fixture.ChangeAsync("skill-publish-approved", true);
        await fixture.ChangeAsync("skill-publish-reference", "earlier reference");
        await fixture.ChangeAsync("skill-publish-reason", "earlier reason");
        var previousForm = fixture.Form;

        await fixture.ChangeAsync("skill-publish-reference", "current reference");
        await fixture.ChangeAsync("skill-publish-reason", "current reason");
        await fixture.ChangeAsync("skill-publish-canary", "current canary");
        await fixture.ChangeAsync("skill-publish-self-test-waiver", true);
        await fixture.AssertInertAsync(previousForm);

        await fixture.ClickAsync("發布版本");
        var submission = fixture.Requests.Should().ContainSingle().Which;
        submission.Account.Should().Be(fixture.Authentication.Account);
        submission.Body.SkillVersionId.Should().Be(fixture.Version.Id);
        submission.Body.ExpectedContentHash.Should().Be(fixture.Version.ContentHash);
        submission.Body.ApprovalEvidence.Should().Be(new SkillPublishApprovalEvidence("current reference", "current reason",
            SelfTestWaiverGranted: true, CanaryReference: "current canary"));
        fixture.Readbacks.Should().ContainSingle();
        fixture.Published.Should().BeEquivalentTo(new[] { fixture.ConfirmedVersion });
    }

    [Fact]
    public async Task Retired_retry_and_recheck_forms_cannot_recheck_the_accepted_publication()
    {
        await using var fixture = new Fixture();
        fixture.Reply = (_, _) => fixture.Requests.Count == 1
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException("Synthetic first response lost."))
            : Task.FromResult(Ok(fixture.ConfirmedVersion));
        fixture.ReadbackReply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await fixture.MountAsync();
        await fixture.ClickAsync("發布版本");
        var retryForm = fixture.Form;
        await fixture.ClickAsync("重試發布");
        fixture.Requests.Should().HaveCount(2);
        fixture.Requests[1].Should().Be(fixture.Requests[0]);
        fixture.Readbacks.Should().ContainSingle();
        await fixture.AssertInertAsync(retryForm);

        var readbackForm = fixture.Form;
        await fixture.ClickAsync("重新核對發布版本");
        fixture.Readbacks.Should().HaveCount(2);
        await fixture.AssertInertAsync(readbackForm);

        fixture.ReadbackReply = (_, _) => Task.FromResult(Ok(fixture.ReadbackSkill(fixture.ConfirmedVersion)));
        await fixture.ClickAsync("重新核對發布版本");
        fixture.Requests.Should().HaveCount(2);
        fixture.Readbacks.Should().HaveCount(3);
        fixture.Published.Should().BeEquivalentTo(new[] { fixture.ConfirmedVersion });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_inflight_success_is_not_applied_after_the_selected_version_or_account_changes(bool switchAccount)
    {
        await using var fixture = new Fixture();
        var reply = new TaskCompletionSource<HttpResponseMessage>();
        fixture.Reply = (_, _) => reply.Task;
        await fixture.MountAsync();

        var submit = fixture.ClickAsync("發布版本");
        try
        {
            await fixture.Renderer.FlushAsync();
            fixture.Requests.Should().ContainSingle();
            if (switchAccount)
                fixture.Authentication.ChangeAccount(notify: false);
            else
                fixture.IsCurrentSource = false;

            await fixture.Renderer.Dispatcher.InvokeAsync(() => reply.SetResult(Ok(fixture.ConfirmedVersion)));
            await submit;
            await fixture.Renderer.FlushAsync();

            fixture.Published.Should().BeEmpty();
            fixture.PageText.Should().NotContain("已確認發布版本");
        }
        finally
        {
            if (!reply.Task.IsCompleted)
                reply.TrySetResult(Ok(fixture.ConfirmedVersion));
            await submit;
        }
    }

    [Fact]
    public async Task Blank_evidence_is_not_submitted()
    {
        await using var fixture = new Fixture();
        await fixture.MountAsync();
        await fixture.ChangeAsync("skill-publish-approved", true);
        await fixture.ChangeAsync("skill-publish-reference", "synthetic-reference");
        await fixture.ChangeAsync("skill-publish-reason", "   ");

        await fixture.ClickAsync("發布版本");

        fixture.PageText.Should().Contain("請填寫核准參照與理由，並確認欄位長度。");
        fixture.Requests.Should().BeEmpty();
        fixture.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_success_response_for_a_different_hash_never_confirms_publication()
    {
        await using var fixture = new Fixture();
        fixture.Reply = (_, _) => Task.FromResult(Ok(fixture.ConfirmedVersion with { ContentHash = new string('b', 64) }));
        await fixture.MountAsync();

        await fixture.ClickAsync("發布版本");

        fixture.Published.Should().BeEmpty();
        fixture.PageText.Should().Contain(Unconfirmed).And.NotContain("已確認發布版本");
        fixture.Readbacks.Should().BeEmpty();
    }

    public enum ReadbackMismatch { Unavailable, Draft, WrongPublishedTime }

    [Theory]
    [InlineData(ReadbackMismatch.Unavailable, false)]
    [InlineData(ReadbackMismatch.Draft, true)]
    [InlineData(ReadbackMismatch.WrongPublishedTime, false)]
    public async Task Accepted_publication_can_only_be_rechecked_until_the_exact_version_is_read(
        ReadbackMismatch mismatch, bool reopenPanel)
    {
        await using var fixture = new Fixture();
        var saved = fixture.ConfirmedVersion with
        {
            PublishEvidence = new("fixture", fixture.Version.ContentHash, true, false, false, false, [], [],
                PublishApprovalGranted: true, ApprovalActor: "fixture reviewer", ApprovalReference: "review-1",
                ApprovalReason: "synthetic approval", SelfTestWaiverGranted: true)
        };
        fixture.Reply = (_, _) => Task.FromResult(Ok(saved with { PublishedAt = saved.PublishedAt!.Value.AddTicks(3) }));
        fixture.ReadbackReply = (_, _) => Task.FromResult(mismatch switch
        {
            ReadbackMismatch.Unavailable => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            ReadbackMismatch.Draft => Ok(fixture.ReadbackSkill(fixture.Version)),
            _ => Ok(fixture.ReadbackSkill(saved with { PublishedAt = saved.PublishedAt!.Value.AddSeconds(1) }))
        });
        await fixture.MountAsync();
        var initialForm = fixture.Form;
        await fixture.ClickAsync("發布版本");
        fixture.Requests.Should().ContainSingle();
        fixture.Readbacks.Should().ContainSingle().Which.Should().Be(new ReadbackRequest(
            $"/api/skills/{fixture.Version.SkillId:D}", fixture.Authentication.Account));
        fixture.Published.Should().BeEmpty();
        fixture.PageText.Should().Contain(ReadbackPending).And.NotContain("已確認發布版本")
            .And.NotContain("回執載有沙箱自我測試豁免");
        fixture.PageText.Should().NotContain("重試發布");
        await fixture.AssertInertAsync(initialForm);

        fixture.ReadbackReply = (_, _) => Task.FromResult(Ok(fixture.ReadbackSkill(saved)));
        if (reopenPanel)
        {
            await fixture.Renderer.RemoveAsync();
            await fixture.MountAsync(fixture.Accepted.Should().ContainSingle().Which);
        }
        await fixture.ClickAsync("重新核對發布版本");

        fixture.Requests.Should().ContainSingle();
        fixture.Readbacks.Should().HaveCount(2).And.OnlyContain(read => read.Account == fixture.Authentication.Account);
        fixture.Published.Should().ContainSingle().Which.Should().BeEquivalentTo(saved);
        fixture.Verified.Should().ContainSingle().Which.SelfTestWaiverVerified.Should().BeTrue();
        fixture.PageText.Should().Contain("已確認發布版本");
    }

    [Fact]
    public async Task Publication_confirmation_does_not_report_a_waiver_when_observed_evidence_disagrees()
    {
        await using var fixture = new Fixture();
        var evidence = new SkillPublishEvidenceResult("fixture", fixture.Version.ContentHash, true, false, false, false, [], [],
            PublishApprovalGranted: true, ApprovalActor: "fixture reviewer", ApprovalReference: "review-1",
            ApprovalReason: "synthetic approval", SelfTestWaiverGranted: true);
        fixture.Reply = (_, _) => Task.FromResult(Ok(fixture.ConfirmedVersion with { PublishEvidence = evidence }));
        fixture.ReadbackReply = (_, _) => Task.FromResult(Ok(fixture.ReadbackSkill(fixture.ConfirmedVersion with
        {
            PublishEvidence = evidence with { SelfTestWaiverGranted = false }
        })));
        await fixture.MountAsync();
        await fixture.ClickAsync("發布版本");

        var verified = fixture.Verified.Should().ContainSingle().Which;
        verified.ApprovalVerified.Should().BeTrue();
        verified.SelfTestWaiverVerified.Should().BeFalse();
        fixture.PageText.Should().Contain("已確認發布版本");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_verification_is_ignored_after_the_selected_version_or_account_changes(bool changeAccount)
    {
        await using var fixture = new Fixture();
        var enteredReadback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.ReadbackReply = (_, _) =>
        {
            enteredReadback.TrySetResult();
            return reply.Task;
        };
        await fixture.MountAsync();
        var submit = fixture.ClickAsync("發布版本");
        try
        {
            await enteredReadback.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (changeAccount)
                fixture.Authentication.ChangeAccount(notify: false);
            else
                fixture.IsCurrentSource = false;
        }
        finally
        {
            reply.TrySetResult(Ok(fixture.ReadbackSkill(fixture.ConfirmedVersion)));
            await submit;
        }
        fixture.Requests.Should().ContainSingle();
        fixture.Readbacks.Should().ContainSingle();
        fixture.Verified.Should().BeEmpty();
        fixture.PageText.Should().NotContain("已確認發布版本");
    }

    private static HttpResponseMessage Problem(HttpStatusCode status, string code)
        => new(status) { Content = JsonContent.Create(new { code, title = "synthetic private problem detail" }) };

    private static HttpResponseMessage Ok<T>(T result)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };

    private sealed record Submission(string Path, DashboardExportAccount? Account, SkillPublishRequest Body);
    private sealed record ReadbackRequest(string Path, DashboardExportAccount? Account);

    private sealed class PublishHandler(Func<Submission, CancellationToken, Task<HttpResponseMessage>> send,
        Func<ReadbackRequest, CancellationToken, Task<HttpResponseMessage>> read) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
                return await read(new(path, account), cancellationToken);

            request.Method.Should().Be(HttpMethod.Post);
            var body = await request.Content!.ReadFromJsonAsync<SkillPublishRequest>(cancellationToken);
            return await send(new(path, account, body!), cancellationToken);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly HttpClient _http;
        public WorkItemEditorTestRenderer Renderer { get; }
        public CountingAuthenticationState Authentication { get; } = new();
        public List<Submission> Requests { get; } = [];
        public List<ReadbackRequest> Readbacks { get; } = [];
        public List<SkillPublishPanel.AcceptedPublication> Accepted { get; } = [];
        public List<SkillPublishPanel.VerifiedPublication> Verified { get; } = [];
        public SkillVersionSummaryResult[] Published => Verified.Select(receipt => receipt.Version).ToArray();
        public Func<Submission, CancellationToken, Task<HttpResponseMessage>> Reply { get; set; }
        public Func<ReadbackRequest, CancellationToken, Task<HttpResponseMessage>> ReadbackReply { get; set; }
        public bool IsCurrentSource { get; set; } = true;
        public SkillVersionSummaryResult Version { get; } = new(
            Guid.NewGuid(), Guid.NewGuid(), "1.0.0", SkillLifecycleStatus.Draft, new string('a', 64),
            [], [], [], SkillSourceKind.LocalUpload, "synthetic-skill", "fixture", SkillTrustLevel.Unverified,
            false, DateTimeOffset.UnixEpoch, null, null, null, null);
        public SkillVersionSummaryResult ConfirmedVersion => Version with
        {
            Status = SkillLifecycleStatus.Published,
            PublishedAt = DateTimeOffset.UnixEpoch.AddMinutes(1)
        };
        public SkillSummaryResult ReadbackSkill(SkillVersionSummaryResult version)
            => new(Version.SkillId, "synthetic", "Synthetic release", "", "", [], [], "", [], default, 2, "", version.Id,
                [], [version], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

        public string PageText => string.Join(" ", Renderer.Elements().Select(element => element.Text));
        public WorkItemEditorElement Form => Renderer.Elements().Single(element => element.Tag == "form" && element.Events.ContainsKey("onsubmit"));

        public Fixture()
        {
            Reply = (_, _) => Task.FromResult(Ok(ConfirmedVersion));
            ReadbackReply = (_, _) => Task.FromResult(Ok(ReadbackSkill(ConfirmedVersion)));
            _http = new HttpClient(new PublishHandler((submission, token) =>
            {
                Requests.Add(submission);
                return Reply(submission, token);
            }, (request, token) =>
            {
                Readbacks.Add(request);
                return ReadbackReply(request, token);
            }))
            { BaseAddress = new("https://context-hub.example.test/") };
            _services = new ServiceCollection().AddLogging()
                .AddSingleton<AuthenticationStateProvider>(Authentication)
                .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(_http))
                .BuildServiceProvider();
            Renderer = new WorkItemEditorTestRenderer(_services, _services.GetRequiredService<ILoggerFactory>());
        }

        public Task MountAsync(SkillPublishPanel.AcceptedPublication? pending = null)
            => Renderer.MountAsync<SkillPublishPanel>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(SkillPublishPanel.SkillName)] = "Synthetic release",
                [nameof(SkillPublishPanel.Version)] = Version,
                [nameof(SkillPublishPanel.IsCurrentSource)] = (Func<bool>)(() => IsCurrentSource),
                [nameof(SkillPublishPanel.PendingReadback)] = pending,
                [nameof(SkillPublishPanel.OnAccepted)] = EventCallback.Factory.Create<SkillPublishPanel.AcceptedPublication>(this, Accepted.Add),
                [nameof(SkillPublishPanel.OnPublished)] = EventCallback.Factory.Create<SkillPublishPanel.VerifiedPublication>(this, Verified.Add)
            }));

        public Task ClickAsync(string text)
        {
            var button = Renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == text);
            button.Disabled.Should().BeFalse();
            return Renderer.DispatchAsync(Form, "onsubmit", EventArgs.Empty);
        }

        public async Task AssertInertAsync(WorkItemEditorElement form)
        {
            var calls = (Authentication.Reads, Requests.Count, Readbacks.Count);
            // Invoke the captured rendered closure even if the renderer retired its event ID.
            await Renderer.Dispatcher.InvokeAsync(() => form.Attribute("onsubmit") switch
            {
                EventCallback<EventArgs> typed => typed.InvokeAsync(EventArgs.Empty),
                EventCallback callback => callback.InvokeAsync(EventArgs.Empty),
                MulticastDelegate callback => new EventCallbackWorkItem(callback).InvokeAsync(EventArgs.Empty),
                _ => throw new InvalidOperationException("Expected a captured rendered callback.")
            });
            (Authentication.Reads, Requests.Count, Readbacks.Count).Should().Be(calls);
        }

        public Task ChangeAsync(string fieldId, object value)
        {
            var field = Renderer.Elements().Single(element => Equals(element.Attribute("id"), fieldId));
            var eventName = field.Events.ContainsKey("onchange") ? "onchange" : "oninput";
            return Renderer.DispatchAsync(field, eventName, new ChangeEventArgs { Value = value });
        }

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeRendererAsync();
            await _services.DisposeAsync();
            _http.Dispose();
        }
    }

    private sealed class CountingAuthenticationState : AuthenticationStateProvider
    {
        private readonly SkillCanonicalTagPanelTests.TagAuthenticationState _inner = new();
        public DashboardExportAccount Account => _inner.Account;
        public int Reads { get; private set; }

        public void ChangeAccount(bool notify = true)
        {
            _inner.ChangeAccount(notify: false);
            if (notify) NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            Reads++;
            return _inner.GetAuthenticationStateAsync();
        }
    }
}
