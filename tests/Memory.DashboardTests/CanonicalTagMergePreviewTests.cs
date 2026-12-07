using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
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

using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class CanonicalTagMergePreviewTests
{
    private static readonly Guid SourceId = Guid.Parse("b132049f-91a9-4d5f-bc66-05563d34ca95");
    private static readonly Guid TargetId = Guid.Parse("47fb349b-98ed-445c-b381-896fd8126672");

    [Fact]
    public async Task Preview_uses_an_explicit_scoped_get_and_only_renders_counts()
    {
        (HttpMethod Method, string Url)? sent = null;
        using var handler = new PreviewHandler((request, _) =>
        {
            sent = (request.Method, request.RequestUri!.OriginalString);
            return Task.FromResult(Reply());
        });
        using var http = CreateHttp(handler);
        using var services = CreateServices(http);
        await using var renderer = CreateRenderer(services);
        await renderer.MountAsync<CanonicalTagMergePreviewPanel>(Project("Team/One"));

        sent.Should().BeNull();
        await FillAsync(renderer, SourceId, TargetId);
        await SubmitAsync(renderer);

        sent.Should().Be((HttpMethod.Get, $"https://context-hub.example.test/api/canonical-tags/Team%2FOne/merge-preview?sourceId={SourceId:D}&targetId={TargetId:D}"));
        renderer.Elements().Where(element => element.Tag == "dd").Select(element => element.Text).Should().Equal("17", "3");
        renderer.Elements().Should().NotContain(element => element.Text.Contains("fixture-resource-reference", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Project_change_clears_inputs_and_discards_a_late_preview()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new PreviewHandler((_, cancellationToken) =>
        {
            started.SetResult(cancellationToken);
            return reply.Task;
        });
        using var http = CreateHttp(handler);
        using var services = CreateServices(http);
        await using var renderer = CreateRenderer(services);
        await renderer.MountAsync<CanonicalTagMergePreviewPanel>(Project("first"));
        await FillAsync(renderer, SourceId, TargetId);

        var pending = SubmitAsync(renderer);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.UpdateAsync(Project("second"));
        token.IsCancellationRequested.Should().BeTrue();
        reply.SetResult(Reply());
        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        renderer.Elements().Where(element => element.Tag == "input").Should().OnlyContain(element =>
            string.IsNullOrEmpty(element.Attribute("value") as string));
        renderer.Elements().Should().NotContain(element => element.Tag == "dd");
    }

    [Fact]
    public async Task Invalid_pair_and_permission_denial_leave_no_preview()
    {
        var calls = 0;
        using var handler = new PreviewHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("internal-only") });
        });
        using var http = CreateHttp(handler);
        using var services = CreateServices(http);
        await using var renderer = CreateRenderer(services);
        await renderer.MountAsync<CanonicalTagMergePreviewPanel>(Project("p"));

        MergeInputs(renderer).Should().OnlyContain(element =>
            Equals(element.Attribute("aria-invalid"), "false") && element.Attribute("aria-describedby") == null);
        await FillAsync(renderer, SourceId, SourceId);
        await SubmitAsync(renderer);
        calls.Should().Be(0);
        var error = renderer.Find("canonical-tag-merge-status");
        error.Text.Should().Contain("不同");
        var target = renderer.Elements().Single(element => Equals(element.Attribute("name"), "targetId"));
        target.Attribute("aria-invalid").Should().Be("true");
        target.Attribute("aria-describedby").Should().Be(error.Attribute("id"));

        await FillAsync(renderer, SourceId, TargetId);
        MergeInputs(renderer).Should().OnlyContain(element =>
            Equals(element.Attribute("aria-invalid"), "false") && element.Attribute("aria-describedby") == null);
        await SubmitAsync(renderer);
        calls.Should().Be(1);
        var status = renderer.Find("canonical-tag-merge-status").Text;
        status.Should().Contain("存取權限").And.NotContain("internal-only");
        renderer.Elements().Should().NotContain(element => element.Tag == "dd");
    }

    [Fact]
    public async Task Registry_results_fill_read_only_merge_preview_without_exposing_other_rows()
    {
        var methods = new List<(HttpMethod Method, string Path)>();
        using var handler = new PreviewHandler((request, _) =>
        {
            methods.Add((request.Method, request.RequestUri!.PathAndQuery));
            return Task.FromResult(request.RequestUri.AbsolutePath.EndsWith("/registry", StringComparison.Ordinal)
                ? RegistryReply("scope")
                : Reply());
        });
        using var http = CreateHttp(handler);
        using var services = CreateServices(http);
        await using var renderer = CreateRenderer(services);
        await renderer.MountAsync<CanonicalTagMergePreviewPanel>(Project("scope"));

        await renderer.DispatchAsync(renderer.Elements().Single(element => Equals(element.Attribute("name"), "canonicalTagSearch")),
            "onchange", new ChangeEventArgs { Value = "alpha alias" });
        await SubmitRegistryAsync(renderer);
        methods.Should().ContainSingle().Which.Should().Be((HttpMethod.Get, "/api/canonical-tags/scope/registry?search=alpha%20alias&offset=0&limit=25"));
        renderer.Elements().Should().Contain(element => element.Tag == "p" && element.Text.Contains("Alpha alias", StringComparison.Ordinal));
        await renderer.DispatchAsync(renderer.Elements().Single(element => Equals(element.Attribute("aria-label"), "將 Alpha 帶入合併來源")),
            "onclick", new MouseEventArgs());
        await renderer.DispatchAsync(renderer.Elements().Single(element => Equals(element.Attribute("aria-label"), "將 Beta 帶入合併目標")),
            "onclick", new MouseEventArgs());
        await SubmitAsync(renderer);
        methods.Last().Should().Be((HttpMethod.Get, $"/api/canonical-tags/scope/merge-preview?sourceId={SourceId:D}&targetId={TargetId:D}"));
        renderer.Elements().Where(element => element.Tag == "dd").Select(element => element.Text).Should().Equal("17", "3");
    }

    [Fact]
    public async Task Tag_lifecycle_drops_the_selected_change_when_the_same_user_signs_in_again()
    {
        var authentication = new LifecycleAuthenticationState();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var requests = new List<HttpMethod>();
        using var handler = new PreviewHandler((message, _) =>
        {
            requests.Add(message.Method);
            message.Options.TryGetValue(DashboardExportAccount.RequestOption, out var bound).Should().BeTrue();
            bound.Should().Be(account);
            if (message.RequestUri!.AbsolutePath.EndsWith("/lifecycle-preview", StringComparison.Ordinal))
            {
                message.RequestUri.PathAndQuery.Should().Be($"/api/canonical-tags/lifecycle-preview?projectId=Team%2FOne&definitionId={SourceId:D}&expectedRevision=1");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new CanonicalTagLifecyclePreviewResult(SourceId, "Team/One", "Alpha", 1, 3))
                });
            }
            message.RequestUri!.PathAndQuery.Should().Be("/api/canonical-tags/registry?projectId=Team%2FOne&search=&offset=0&limit=25");
            return Task.FromResult(RegistryReply("Team/One"));
        });
        using var http = CreateHttp(handler);
        using var services = CreateServices(http, authentication);
        await using var renderer = CreateRenderer(services);
        await renderer.MountAsync<CanonicalTagMergePreviewPanel>(Project("Team/One"));
        await SubmitRegistryAsync(renderer);
        await renderer.DispatchAsync(renderer.Elements().Single(element => Equals(element.Attribute("aria-label"), "重新命名 Alpha")),
            "onclick", new MouseEventArgs());
        renderer.Elements().Should().Contain(element => Equals(element.Attribute("name"), "canonicalTagLifecycle"));

        await renderer.Dispatcher.InvokeAsync(authentication.SignInAgain);

        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("name"), "canonicalTagLifecycle"));
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("aria-label"), "重新命名 Alpha"));
        requests.Should().Equal(HttpMethod.Get, HttpMethod.Get);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_current_retry_can_resend_the_same_request_after_an_unknown_outcome(bool switchScope)
    {
        var proof = new CanonicalTagMergeObservation(1, 2, new string('a', 64));
        var authentication = new ConfirmationAuthenticationState();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var receiptId = Guid.NewGuid();
        var writes = new List<ConfirmCanonicalTagMergeRequest>();
        var boundPreviews = 0;
        var calls = 0;
        using var handler = new PreviewHandler(async (message, token) =>
        {
            calls++;
            var route = message.RequestUri!.AbsolutePath;
            if (route.EndsWith("/registry", StringComparison.Ordinal)) return RegistryReply("scope");
            if (message.Method == HttpMethod.Get)
            {
                if (message.Options.TryGetValue(DashboardExportAccount.RequestOption, out var actual))
                {
                    actual.Should().Be(account);
                    boundPreviews++;
                }
                return Reply(writes.Count == 0 ? proof : null);
            }

            route.Should().Be("/api/canonical-tags/scope/merge/confirm");
            message.Options.TryGetValue(DashboardExportAccount.RequestOption, out var writeAccount).Should().BeTrue();
            writeAccount.Should().Be(account);
            var request = (await message.Content!.ReadFromJsonAsync<ConfirmCanonicalTagMergeRequest>(token))!;
            writes.Add(request);
            if (writes.Count == 1) throw new HttpRequestException("fixture response interrupted");
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new CanonicalTagMergeConfirmationResult(receiptId, SourceId, TargetId,
                    proof.SourceRevision, proof.TargetRevision, proof.ImpactSha256, 17, 3, DateTimeOffset.UtcNow, true))
            };
        });
        using var http = CreateHttp(handler);
        using var services = CreateServices(http, authentication);
        await using var renderer = CreateRenderer(services);
        await renderer.MountAsync<CanonicalTagMergePreviewPanel>(Project("scope"));
        await SubmitRegistryAsync(renderer);
        await ChooseAsync("將 Alpha 帶入合併來源");
        await ChooseAsync("將 Beta 帶入合併目標");
        await SubmitAsync(renderer);
        writes.Should().BeEmpty();
        var oldConfirm = renderer.Find("confirm-canonical-tag-merge");
        await renderer.ClickAsync("confirm-canonical-tag-merge");
        writes.Should().ContainSingle();
        boundPreviews.Should().Be(1);

        var stale = oldConfirm;
        if (switchScope)
        {
            stale = renderer.Find("retry-canonical-tag-merge");
            await renderer.UpdateAsync(Project("different"));
            renderer.Elements().Should().NotContain(element => element.Tag == "button" && element.Text.Contains("重試同一筆"));
            await renderer.UpdateAsync(Project("scope"));
            await FillAsync(renderer, SourceId, TargetId);
            await SubmitAsync(renderer);
        }

        var previousCalls = calls;
        var previousAuthReads = authentication.Reads;
        await InvokeCapturedClickAsync(renderer, stale);
        if (switchScope) await InvokeCapturedClickAsync(renderer, oldConfirm);

        authentication.Reads.Should().Be(previousAuthReads);
        calls.Should().Be(previousCalls);
        writes.Should().ContainSingle();
        await renderer.ClickAsync("retry-canonical-tag-merge");

        writes.Should().HaveCount(2);
        writes[1].Should().Be(writes[0]);
        boundPreviews.Should().Be(1);
        Guid.TryParse(writes[0].RequestId, out _).Should().BeTrue();
        renderer.Elements().Should().Contain(element => element.Attribute("role") as string == "status" &&
            element.Text.Contains(receiptId.ToString("D"), StringComparison.Ordinal));

        Task ChooseAsync(string name) => renderer.DispatchAsync(renderer.Elements().Single(element => Equals(element.Attribute("aria-label"), name)),
            "onclick", new MouseEventArgs());

    }

    // Invoke the captured rendered closure even if the renderer retired its event ID.
    private static Task InvokeCapturedClickAsync(WorkItemEditorTestRenderer renderer, WorkItemEditorElement element)
        => renderer.Dispatcher.InvokeAsync(() => element.Attribute("onclick") switch
        {
            EventCallback<MouseEventArgs> typed => typed.InvokeAsync(new MouseEventArgs()),
            EventCallback callback => callback.InvokeAsync(new MouseEventArgs()),
            MulticastDelegate callback => new EventCallbackWorkItem(callback).InvokeAsync(new MouseEventArgs()),
            _ => throw new InvalidOperationException("Expected a rendered click callback.")
        });

    [Fact]
    public async Task Registry_project_change_discards_late_aliases_and_merge_selection()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new PreviewHandler((_, token) =>
        {
            started.SetResult(token);
            return reply.Task;
        });
        using var http = CreateHttp(handler);
        using var services = CreateServices(http);
        await using var renderer = CreateRenderer(services);
        await renderer.MountAsync<CanonicalTagMergePreviewPanel>(Project("first"));
        var pending = SubmitRegistryAsync(renderer);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.UpdateAsync(Project("second"));
        token.IsCancellationRequested.Should().BeTrue();
        reply.SetResult(RegistryReply("first"));
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        renderer.Elements().Should().NotContain(element => element.Tag == "li" || Equals(element.Attribute("aria-label"), "將 Alpha 帶入合併來源"));
        MergeInputs(renderer).Should().OnlyContain(element => string.IsNullOrEmpty(element.Attribute("value") as string));
    }

    private static Task SubmitRegistryAsync(WorkItemEditorTestRenderer renderer)
        => renderer.DispatchAsync(renderer.Elements().Single(element => Equals(element.Attribute("name"), "canonicalTagRegistry")),
            "onsubmit", EventArgs.Empty);

    private static Task SubmitAsync(WorkItemEditorTestRenderer renderer)
        => renderer.DispatchAsync(renderer.Elements().Single(element => Equals(element.Attribute("name"), "canonicalTagMergePreview")),
            "onsubmit", EventArgs.Empty);

    private static WorkItemEditorElement[] MergeInputs(WorkItemEditorTestRenderer renderer)
        => renderer.Elements().Where(element => element.Tag == "input" &&
            element.Attribute("name") is "sourceId" or "targetId").ToArray();

    private static async Task FillAsync(WorkItemEditorTestRenderer renderer, Guid sourceId, Guid targetId)
    {
        await renderer.DispatchAsync(MergeInputs(renderer).Single(element => Equals(element.Attribute("name"), "sourceId")),
            "oninput", new ChangeEventArgs { Value = sourceId.ToString("D") });
        await renderer.DispatchAsync(MergeInputs(renderer).Single(element => Equals(element.Attribute("name"), "targetId")),
            "oninput", new ChangeEventArgs { Value = targetId.ToString("D") });
    }

    private static ParameterView Project(string projectId)
        => ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(CanonicalTagMergePreviewPanel.ProjectId)] = projectId });

    private static HttpClient CreateHttp(HttpMessageHandler handler)
        => new(handler) { BaseAddress = new Uri("https://context-hub.example.test") };

    private static ServiceProvider CreateServices(HttpClient http, AuthenticationStateProvider? authentication = null)
        => new ServiceCollection().AddLogging().AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>().AddSingleton<AuthenticationStateProvider>(authentication ?? new ConfirmationAuthenticationState()).BuildServiceProvider();

    private static WorkItemEditorTestRenderer CreateRenderer(ServiceProvider services)
        => new(services, services.GetRequiredService<ILoggerFactory>());

    private static HttpResponseMessage Reply(CanonicalTagMergeObservation? proof = null) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new CanonicalTagMergePreview(SourceId, TargetId, 17, 3, ["fixture-resource-reference"]) { Confirmation = proof })
    };

    private static HttpResponseMessage RegistryReply(string projectId) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new CanonicalTagRegistryPage(projectId, 0, false,
        [
            new(SourceId, "Alpha", CanonicalTagStatus.Active, 1, null, ["Alpha alias"], false, [], false),
            new(TargetId, "Beta", CanonicalTagStatus.Active, 2, null, [], false, [], false)
        ]))
    };

    private sealed class PreviewHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class ConfirmationAuthenticationState : AuthenticationStateProvider
    {
        private readonly ClaimsPrincipal _user = new(new ClaimsIdentity(
            [new("contexthub:tenant_id", Guid.NewGuid().ToString("D")), new("contexthub:user_id", Guid.NewGuid().ToString("D"))], "Test"));

        public int Reads { get; private set; }

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            Reads++;
            return Task.FromResult(new AuthenticationState(_user));
        }
    }

    private sealed class LifecycleAuthenticationState : AuthenticationStateProvider
    {
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _user = Guid.NewGuid();
        private Guid _session = Guid.NewGuid();

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", _tenant.ToString("D")), new("contexthub:user_id", _user.ToString("D")),
            new(DashboardExportAccount.SessionIdClaim, _session.ToString("D")), new(ClaimTypes.Role, nameof(TenantUserRole.Owner))
        ], "Test"))));

        public void SignInAgain()
        {
            _session = Guid.NewGuid();
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }
    }
}
