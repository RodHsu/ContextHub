using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class CanonicalTagSplitPanelTests
{
    private const string Scope = "Team/One";
    private const string PreviewUrl = "/api/canonical-tags/split-preview?projectId=Team%2FOne";
    private const string ConfirmUrl = "/api/canonical-tags/split/confirm?projectId=Team%2FOne";
    private const string ConfirmButton = "confirm-canonical-tag-split";
    private const string RetryButton = "retry-canonical-tag-split";
    private static readonly Guid ProposalId = Guid.Parse("f4c570fd-171c-45e2-bd52-a3174853f8d5");
    private static readonly Guid SourceId = Guid.Parse("251ac072-871b-4a2a-9547-de7a0ac56f42");
    private static readonly Guid TargetId = Guid.Parse("bf176cb8-14a4-45f4-aeff-02e78c0ca599");
    private static readonly string ReviewUrl = $"/api/canonical-tags/split-review?projectId=Team%2FOne&proposalId={ProposalId:D}&targetId={TargetId:D}";
    private static readonly CanonicalTagSplitReview Review = new(ProposalId, SourceId, TargetId, 7, 11, 5, 1, 0, new string('a', 64));
    private static readonly CanonicalTagSplitConfirmationResult Receipt = new(ProposalId, SourceId, TargetId, 8, 12, 5,
        new DateTimeOffset(2026, 12, 4, 12, 35, 0, TimeSpan.Zero), true);

    [Fact]
    public async Task Creating_a_proposal_submits_only_explicit_candidate_ids_and_never_moves_bindings()
    {
        await using var page = new SplitPage((_, _) => Task.FromResult(Reply(
            new CanonicalTagSplitPreview(SourceId, ["candidate-a", "candidate-b"], 9) { ProposalId = ProposalId, SourceRevision = 7 })));
        await page.MountAsync();
        await page.FillAsync("splitSourceId", SourceId.ToString("D"));
        await page.FillAsync("splitCandidateIds", "candidate-a\ncandidate-b");
        page.Calls.Should().BeEmpty();

        await page.PrepareAsync();

        var create = page.Calls.Should().ContainSingle().Which;
        create.Method.Should().Be(HttpMethod.Post);
        create.Url.Should().Be(PreviewUrl);
        using var body = JsonDocument.Parse(create.Body!);
        body.RootElement.GetProperty("sourceId").GetGuid().Should().Be(SourceId);
        body.RootElement.GetProperty("candidateResourceIds").EnumerateArray().Select(item => item.GetString())
            .Should().Equal("candidate-a", "candidate-b");
        create.Account.Should().Be(await DashboardExportAccount.RequireAsync(page.Authentication));
        page.HasEnabledButton(ConfirmButton).Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Review_only_gets_bound_impact_and_blocks_historical_conflicts(int historicalCount)
    {
        await using var page = new SplitPage((_, _) => Task.FromResult(Reply(Review with { BlockingHistoricalBindings = historicalCount })));
        await page.MountAsync();
        await page.FillReviewAsync();
        page.Calls.Should().BeEmpty();

        await page.ReviewAsync();

        var lookup = page.Calls.Should().ContainSingle().Which;
        lookup.Method.Should().Be(HttpMethod.Get);
        lookup.Url.Should().Be(ReviewUrl);
        lookup.Account.Should().Be(await DashboardExportAccount.RequireAsync(page.Authentication));
        page.Renderer.Elements().Should().Contain(element => element.Tag == "dd" && element.Text.Trim() == "5");
        page.HasEnabledButton(ConfirmButton).Should().Be(historicalCount == 0);
    }

    [Fact]
    public async Task Confirmation_rereads_impact_and_does_not_write_if_the_fingerprint_changed()
    {
        var reads = 0;
        await using var page = new SplitPage((_, _) =>
            Task.FromResult(Reply(++reads == 1 ? Review : Review with { ImpactSha256 = new string('b', 64) })));
        await page.MountReviewedAsync();

        await page.Renderer.ClickAsync(ConfirmButton);

        page.Calls.Select(call => (call.Method, call.Url)).Should().Equal((HttpMethod.Get, ReviewUrl), (HttpMethod.Get, ReviewUrl));
        page.HasEnabledButton(ConfirmButton).Should().BeFalse();
        page.HasEnabledButton(RetryButton).Should().BeFalse();
    }

    [Fact]
    public async Task Matching_replayed_receipt_is_required_and_unknown_outcome_reuses_the_exact_body()
    {
        var writes = 0;
        await using var page = new SplitPage((request, _) =>
        {
            if (request.Method == HttpMethod.Get) return Task.FromResult(Reply(Review));
            return ++writes switch
            {
                1 => Task.FromException<HttpResponseMessage>(new HttpRequestException("response was lost")),
                2 => Task.FromResult(Reply(Receipt with { ProposalId = Guid.NewGuid() })),
                _ => Task.FromResult(Reply(Receipt))
            };
        });
        await page.MountReviewedAsync();

        await page.Renderer.ClickAsync(ConfirmButton);
        page.HasEnabledButton(RetryButton).Should().BeTrue();

        await page.Renderer.UpdateAsync(Project("Different"));
        page.HasEnabledButton(RetryButton).Should().BeFalse();
        await page.Renderer.UpdateAsync(Project(Scope));
        await page.FillReviewAsync();
        await page.ReviewAsync();

        page.HasEnabledButton(RetryButton).Should().BeTrue();
        await page.Renderer.ClickAsync(RetryButton);
        page.HasEnabledButton(RetryButton).Should().BeTrue();
        page.Status().Should().NotContain("已取得");
        await page.Renderer.ClickAsync(RetryButton);

        page.Calls.Select(call => (call.Method, call.Url)).Should().Equal(
            (HttpMethod.Get, ReviewUrl), (HttpMethod.Get, ReviewUrl), (HttpMethod.Post, ConfirmUrl),
            (HttpMethod.Post, ConfirmUrl), (HttpMethod.Post, ConfirmUrl));
        var attempted = page.Calls.Skip(2).ToArray();
        attempted.Select(call => call.Body).Distinct(StringComparer.Ordinal).Should().ContainSingle();
        JsonSerializer.Deserialize<ConfirmCanonicalTagSplitRequest>(attempted[0].Body!, JsonSerializerOptions.Web)
            .Should().Be(new ConfirmCanonicalTagSplitRequest(ProposalId, TargetId, 7, 11, Review.ImpactSha256));
        var account = await DashboardExportAccount.RequireAsync(page.Authentication);
        page.Calls.Should().OnlyContain(call => call.Account == account);
        page.HasEnabledButton(RetryButton).Should().BeFalse();
        page.Status().Should().Contain(ProposalId.ToString("D"));
    }

    [Theory]
    [InlineData("same review")]
    [InlineData("target")]
    [InlineData("project")]
    [InlineData("session")]
    public async Task Only_the_confirmation_rendered_for_the_current_review_can_send_it(string replacement)
    {
        var review = Review;
        var receipt = Receipt;
        await using var page = new SplitPage((request, _) =>
            Task.FromResult(request.Method == HttpMethod.Get ? Reply(review) : Reply(receipt)));
        await page.MountReviewedAsync();
        var oldConfirmation = page.Renderer.Find(ConfirmButton);
        var project = Scope;
        if (replacement == "project")
        {
            project = "Team/Two";
            await page.Renderer.UpdateAsync(Project(project));
            await page.FillReviewAsync();
        }
        else if (replacement == "session")
        {
            await page.Renderer.Dispatcher.InvokeAsync(page.Authentication.SignInAgain);
            await page.Renderer.FlushAsync();
            await page.FillReviewAsync();
        }
        else if (replacement == "target")
        {
            var target = Guid.NewGuid();
            review = Review with { TargetId = target, TargetRevision = 19, ImpactSha256 = new string('b', 64) };
            receipt = Receipt with { TargetId = target, TargetRevision = 20 };
            await page.FillAsync("splitTargetId", target.ToString("D"));
        }
        await page.ReviewAsync();
        page.HasEnabledButton(ConfirmButton).Should().BeTrue();
        var afterReview = page.Calls.Count;

        await InvokeCapturedClickAsync(page, oldConfirmation);

        page.Calls.Should().HaveCount(afterReview);
        await page.Renderer.ClickAsync(ConfirmButton);
        var encodedProject = Uri.EscapeDataString(project);
        var expectedReviewUrl = $"/api/canonical-tags/split-review?projectId={encodedProject}&proposalId={review.ProposalId:D}&targetId={review.TargetId:D}";
        var expectedConfirmUrl = $"/api/canonical-tags/split/confirm?projectId={encodedProject}";
        page.Calls.Skip(afterReview).Select(call => (call.Method, call.Url)).Should()
            .Equal((HttpMethod.Get, expectedReviewUrl), (HttpMethod.Post, expectedConfirmUrl));
        var written = page.Calls.Where(call => call.Method == HttpMethod.Post).Should().ContainSingle().Which;
        written.Account.Should().Be(await DashboardExportAccount.RequireAsync(page.Authentication));
        ReadConfirmRequest(written).Should()
            .Be(new ConfirmCanonicalTagSplitRequest(review.ProposalId, review.TargetId, review.SourceRevision, review.TargetRevision, review.ImpactSha256));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_rendered_retry_for_the_current_recovery_can_resend_the_original_body(bool reopenRecovery)
    {
        var writes = 0;
        await using var page = new SplitPage((request, _) =>
        {
            if (request.Method == HttpMethod.Get) return Task.FromResult(Reply(Review));
            if (++writes == 1) return Task.FromException<HttpResponseMessage>(new HttpRequestException("response was lost"));
            return Task.FromResult(Reply(Receipt));
        });
        await page.MountReviewedAsync();
        var stale = page.Renderer.Find(ConfirmButton);
        await page.Renderer.ClickAsync(ConfirmButton);
        page.HasEnabledButton(RetryButton).Should().BeTrue();
        if (reopenRecovery)
        {
            stale = page.Renderer.Find(RetryButton);
            await page.Renderer.UpdateAsync(Project("Different"));
            await page.Renderer.UpdateAsync(Project(Scope));
            await page.FillReviewAsync();
            await page.ReviewAsync();
            page.HasEnabledButton(RetryButton).Should().BeTrue();
        }
        var beforeRetry = page.Calls.Count;

        await InvokeCapturedClickAsync(page, stale);

        page.Calls.Should().HaveCount(beforeRetry);
        await page.Renderer.ClickAsync(RetryButton);
        var retried = page.Calls.Skip(beforeRetry).Should().ContainSingle().Which;
        retried.Method.Should().Be(HttpMethod.Post);
        retried.Url.Should().Be(ConfirmUrl);
        retried.Body.Should().Be(page.Calls.First(call => call.Method == HttpMethod.Post).Body);
        retried.Account.Should().Be(await DashboardExportAccount.RequireAsync(page.Authentication));
        page.HasEnabledButton(RetryButton).Should().BeFalse();
    }

    private static ConfirmCanonicalTagSplitRequest ReadConfirmRequest(Call call)
        => JsonSerializer.Deserialize<ConfirmCanonicalTagSplitRequest>(call.Body!, JsonSerializerOptions.Web)!;

    // Invoke the original rendered closure even if the renderer retired its event ID.
    private static Task InvokeCapturedClickAsync(SplitPage page, WorkItemEditorElement button)
        => page.Renderer.Dispatcher.InvokeAsync(() => button.Attribute("onclick") switch
        {
            EventCallback<MouseEventArgs> typed => typed.InvokeAsync(new MouseEventArgs()),
            EventCallback callback => callback.InvokeAsync(new MouseEventArgs()),
            MulticastDelegate callback => new EventCallbackWorkItem(callback).InvokeAsync(new MouseEventArgs()),
            _ => throw new InvalidOperationException("Expected a rendered click callback.")
        });

    [Fact]
    public async Task Changing_project_cancels_a_review_and_discards_its_late_result()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var page = new SplitPage((_, token) =>
        {
            started.SetResult(token);
            return reply.Task;
        });
        await page.MountAsync();
        await page.FillReviewAsync();
        var pending = page.ReviewAsync();
        var requestToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await page.Renderer.UpdateAsync(Project("Different"));
        requestToken.IsCancellationRequested.Should().BeTrue();
        reply.SetResult(Reply(Review));
        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        page.HasEnabledButton(ConfirmButton).Should().BeFalse();
        page.Renderer.Elements().Should().NotContain(element => element.Tag == "dd");
        page.Calls.Should().ContainSingle().Which.Url.Should().Be(ReviewUrl);
    }

    [Fact]
    public async Task Signing_in_again_does_not_allow_the_previous_session_to_confirm()
    {
        await using var page = new SplitPage((_, _) => Task.FromResult(Reply(Review)));
        await page.MountReviewedAsync();

        await page.Renderer.Dispatcher.InvokeAsync(page.Authentication.SignInAgain);
        if (page.HasEnabledButton(ConfirmButton))
            await page.Renderer.ClickAsync(ConfirmButton);

        page.Calls.Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Get);
        page.HasEnabledButton(ConfirmButton).Should().BeFalse();
    }

    private static ParameterView Project(string id)
        => ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(CanonicalTagSplitPanel.ProjectId)] = id });

    private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed record Call(HttpMethod Method, string Url, string? Body, DashboardExportAccount? Account);

    private sealed class SplitPage : IAsyncDisposable
    {
        private readonly HttpClient _http;
        private readonly ServiceProvider _services;

        public SplitPage(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
        {
            _http = new HttpClient(new DelegateHandler(async (request, token) =>
            {
                request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
                var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(token);
                Calls.Add(new(request.Method, request.RequestUri!.PathAndQuery, body, account));
                return await reply(request, token);
            }))
            { BaseAddress = new Uri("https://context-hub.example.test") };
            _services = new ServiceCollection().AddLogging().AddSingleton<IContextHubApiClient>(new ContextHubApiClient(_http))
                .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>().AddSingleton<AuthenticationStateProvider>(Authentication).BuildServiceProvider();
            Renderer = new WorkItemEditorTestRenderer(_services, _services.GetRequiredService<ILoggerFactory>());
        }

        public SplitAuthenticationState Authentication { get; } = new();
        public List<Call> Calls { get; } = [];
        public WorkItemEditorTestRenderer Renderer { get; }

        public Task MountAsync() => Renderer.MountAsync<CanonicalTagSplitPanel>(Project(Scope));

        public async Task MountReviewedAsync()
        {
            await MountAsync();
            await FillReviewAsync();
            await ReviewAsync();
            HasEnabledButton(ConfirmButton).Should().BeTrue();
        }

        public async Task FillReviewAsync()
        {
            await FillAsync("splitProposalId", ProposalId.ToString("D"));
            await FillAsync("splitTargetId", TargetId.ToString("D"));
        }

        public Task FillAsync(string name, string value)
        {
            var input = Renderer.Elements().Single(element => Equals(element.Attribute("name"), name));
            return Renderer.DispatchAsync(input, input.Events.ContainsKey("oninput") ? "oninput" : "onchange",
                new ChangeEventArgs { Value = value });
        }

        public Task PrepareAsync() => SubmitAsync("canonicalTagSplitPrepare");
        public Task ReviewAsync() => SubmitAsync("canonicalTagSplitReview");

        public bool HasEnabledButton(string testId)
            => Renderer.Elements().Any(element => element.Tag == "button" && Equals(element.Attribute("data-testid"), testId) && !element.Disabled);

        public string Status() => Renderer.Find("canonical-tag-split-status").Text;

        private Task SubmitAsync(string name) => Renderer.DispatchAsync(
            Renderer.Elements().Single(element => Equals(element.Attribute("name"), name)), "onsubmit", EventArgs.Empty);

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeRendererAsync();
            await _services.DisposeAsync();
            _http.Dispose();
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class SplitAuthenticationState : AuthenticationStateProvider
    {
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _user = Guid.NewGuid();
        private Guid _session = Guid.NewGuid();

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", _tenant.ToString("D")),
            new("contexthub:user_id", _user.ToString("D")),
            new(DashboardExportAccount.SessionIdClaim, _session.ToString("D"))
        ], "Test"))));

        public void SignInAgain()
        {
            _session = Guid.NewGuid();
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }
    }
}

internal sealed class TagSplitInputFileJavaScript : IJSRuntime
{
    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        => identifier == "Blazor._internal.InputFile.init"
            ? ValueTask.FromResult(default(TValue)!)
            : ValueTask.FromException<TValue>(new InvalidOperationException($"Unexpected JavaScript call: {identifier}"));
}
