using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Services;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Components.Shared;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class CanonicalTagQualityTests
{
    [Theory]
    [InlineData(7)]
    [InlineData(30)]
    [InlineData(90)]
    public async Task Client_should_use_read_only_scoped_quality_window(int days)
    {
        using var handler = new QualityHandler(HttpStatusCode.OK, [Row(days)]);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var result = await new ContextHubApiClient(http).GetCanonicalTagQualityAsync("Team/One", days, CancellationToken.None);
        handler.Method.Should().Be(HttpMethod.Get);
        handler.Uri!.OriginalString.Should().Contain("/api/canonical-tags/Team%2FOne/quality");
        handler.Uri.Query.Should().Contain($"days={days}").And.Contain("minimumSamples=20");
        result.Should().ContainSingle().Which.DefinitionId.Should().Be(Row().DefinitionId);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task Missing_surface_should_remain_unknown(HttpStatusCode status)
    {
        using var http = new HttpClient(new QualityHandler(status)) { BaseAddress = new Uri("https://context-hub.example.test") };
        (await new ContextHubApiClient(http).GetCanonicalTagQualityAsync("p", 7, CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Permission_and_service_failures_should_not_become_empty_or_unsupported(HttpStatusCode status)
    {
        using var http = new HttpClient(new QualityHandler(status)) { BaseAddress = new Uri("https://context-hub.example.test") };
        var action = () => new ContextHubApiClient(http).GetCanonicalTagQualityAsync("p", 7, CancellationToken.None);
        await action.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Client_should_reject_missing_scope_and_unapproved_window_before_request()
    {
        using var handler = new QualityHandler(HttpStatusCode.OK, []);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var client = new ContextHubApiClient(http);
        var noScope = () => client.GetCanonicalTagQualityAsync(" ", 7, CancellationToken.None);
        var wrongWindow = () => client.GetCanonicalTagQualityAsync("p", 14, CancellationToken.None);
        await noScope.Should().ThrowAsync<ArgumentException>();
        await wrongWindow.Should().ThrowAsync<ArgumentOutOfRangeException>();
        handler.Uri.Should().BeNull();
    }

    [Fact]
    public async Task Scope_or_window_change_should_cancel_old_request_and_ignore_late_success()
    {
        using var state = new CanonicalTagQualityState();
        var old = new TaskCompletionSource<IReadOnlyList<CanonicalTagQualityWindow>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        var first = state.LoadAsync("old-project", 7, (_, _, token) => { oldToken = token; return old.Task; });
        state.Loading.Should().BeTrue();
        await state.LoadAsync("new-project", 90, (_, days, _) =>
        {
            days.Should().Be(90);
            return Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>?>([]);
        });
        oldToken.IsCancellationRequested.Should().BeTrue();
        old.SetResult([Row()]);
        await first;
        state.Rows.Should().BeEmpty();
        state.Loading.Should().BeFalse();
        state.Error.Should().BeNull();
    }

    [Fact]
    public async Task Clearing_scope_should_clear_data_cancel_request_and_ignore_late_failure()
    {
        using var state = new CanonicalTagQualityState();
        await state.LoadAsync("p", 7, (_, _, _) => Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>?>([Row()]));
        var old = new TaskCompletionSource<IReadOnlyList<CanonicalTagQualityWindow>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = state.LoadAsync("p", 30, (_, _, _) => old.Task);
        state.Rows.Should().BeEmpty("previous scope/window data cannot appear during loading");
        var called = false;
        await state.LoadAsync("", 30, (_, _, _) => { called = true; return Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>?>([Row()]); });
        old.SetException(new InvalidOperationException("private diagnostic detail"));
        await first;
        called.Should().BeFalse();
        state.Rows.Should().BeEmpty();
        state.Error.Should().BeNull();
        state.Loading.Should().BeFalse();
    }

    [Fact]
    public async Task Current_errors_should_be_safe_and_unsupported_should_be_distinct_from_empty()
    {
        using var state = new CanonicalTagQualityState();
        await state.LoadAsync("p", 7, (_, _, _) => Task.FromException<IReadOnlyList<CanonicalTagQualityWindow>?>(new Exception("private diagnostic detail")));
        state.Error.Should().NotBeNull().And.NotContain("private diagnostic detail");
        state.Rows.Should().BeEmpty();
        await state.LoadAsync("p", 7, (_, _, _) => Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>?>(null));
        state.Unsupported.Should().BeTrue();
        state.Error.Should().BeNull();
        await state.LoadAsync("p", 7, (_, _, _) => Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>?>([]));
        state.Unsupported.Should().BeFalse();
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData("mixed")]
    [InlineData("null-row")]
    public async Task Current_response_with_invalid_window_rows_should_fail_without_publishing_any_rows(string shape)
    {
        const int days = 90;
        var valid = Row(days);
        IReadOnlyList<CanonicalTagQualityWindow> invalid = shape switch
        {
            "wrong" => [Row(7)],
            "mixed" => [valid, Row(30)],
            "null-row" => [valid, null!],
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        using var state = new CanonicalTagQualityState();
        await state.LoadAsync("p", days, (_, _, _) => Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>?>([valid]));
        state.Rows.Should().ContainSingle().Which.Should().Be(valid);

        await state.LoadAsync("p", days, (_, _, _) => Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>?>(invalid));

        state.Rows.Should().BeEmpty();
        state.Error.Should().Be("無法載入標籤品質；請確認存取權限或稍後重試。");
        state.Unsupported.Should().BeFalse();
        state.Loading.Should().BeFalse();
    }

    [Fact]
    public async Task Disposal_should_cancel_active_read_and_reject_late_results()
    {
        var state = new CanonicalTagQualityState();
        var result = new TaskCompletionSource<IReadOnlyList<CanonicalTagQualityWindow>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        var pending = state.LoadAsync("p", 7, (_, _, cancellation) => { token = cancellation; return result.Task; });
        state.Dispose();
        token.IsCancellationRequested.Should().BeTrue();
        result.SetResult([Row()]);
        await pending;
        state.Rows.Should().BeEmpty();
        state.Loading.Should().BeFalse();
    }

    [Fact]
    public void No_samples_should_be_unknown_instead_of_zero_or_healthy()
    {
        CanonicalTagQualityState.Rate(0, 0).Should().Contain("未知");
        CanonicalTagQualityState.Rate(.5m, 20).Should().Contain("50");
    }

    [Fact]
    public async Task Rendered_panel_should_keep_read_only_controls_and_accessible_window_and_table()
    {
        var html = await RenderAsync(HttpStatusCode.OK, [Row(30)]);
        html.Should().Contain("value=\"7\"").And.Contain("value=\"30\"").And.Contain("value=\"90\"");
        html.Should().Contain("scope=\"col\"").And.Contain("scope=\"row\"");
        html.Should().MatchRegex(@"<caption(?:\s[^>]*)?>");
        html.Should().Contain("b132049f-91a9-4d5f-bc66-05563d34ca95");
        html.Should().NotContain("merge-preview").And.NotContain("onclick=\"merge");
    }

    [Fact]
    public async Task Rendered_panel_should_label_rows_with_the_canonical_name_and_keep_the_id_fallback()
    {
        var named = Row(30) with { DefinitionId = Guid.Parse("349dedd8-f78a-4ed3-ba2b-bf9ae8cda440"), CanonicalName = "Archive & Search" };
        var html = await RenderAsync(HttpStatusCode.OK, [named, Row(30)]);
        html.Should().MatchRegex(@"<th scope=""row""(?:\s[^>]*)?>\s*Archive &amp; Search\s*</th>");
        html.Should().NotContain(named.DefinitionId.ToString());
        html.Should().MatchRegex(@"<th scope=""row""(?:\s[^>]*)?>\s*<code(?:\s[^>]*)?>b132049f-91a9-4d5f-bc66-05563d34ca95</code>\s*</th>");
    }

    [Fact]
    public async Task Rendered_empty_unsupported_and_error_states_should_be_distinct()
    {
        var empty = await RenderAsync(HttpStatusCode.OK, []);
        var unsupported = await RenderAsync(HttpStatusCode.NotFound, null);
        var denied = await RenderAsync(HttpStatusCode.Forbidden, null);
        // HTML encodes localized text, so assert the semantic state and visible row absence.
        empty.Should().Contain("role=\"status\"").And.NotContain("<tbody>");
        unsupported.Should().Contain("role=\"status\"").And.NotBe(empty);
        denied.Should().Contain("role=\"alert\"").And.NotContain("<tbody>");
    }

    private static async Task<string> RenderAsync(HttpStatusCode status, IReadOnlyList<CanonicalTagQualityWindow>? rows)
    {
        using var http = new HttpClient(new QualityHandler(status, rows)) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var client = new ContextHubApiClient(http);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<CanonicalTagQualityPanel>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(CanonicalTagQualityPanel.ProjectId)] = "p",
                    [nameof(CanonicalTagQualityPanel.ReadQualityAsync)] =
                        (Func<int, CancellationToken, Task<IReadOnlyList<CanonicalTagQualityWindow>?>>)((days, token) =>
                            client.GetCanonicalTagQualityAsync("p", days, token))
                }));
            return output.ToHtmlString();
        });
    }

    private static CanonicalTagQualityWindow Row(int days = 7) => new(Guid.Parse("b132049f-91a9-4d5f-bc66-05563d34ca95"), days, 20, 0, 10, 0, 0, .5m, 0, 0, .5m, [], true);

    [Theory]
    [InlineData(7)]
    [InlineData(30)]
    [InlineData(90)]
    public async Task Quality_get_sends_the_current_account_without_an_ambient_http_context(int days)
    {
        var account = new SkillCanonicalTagPanelTests.TagAuthenticationState().Account;
        using var transport = new WorkspaceQualityTransport(_ => Task.FromResult(Json([Row(days)])));
        using var http = QualityClient(transport);

        var result = await new ContextHubApiClient(http).GetBoundCanonicalTagQualityAsync("Team/One", days, account, CancellationToken.None);

        result.Should().ContainSingle().Which.Days.Should().Be(days);
        var sent = transport.Requests.Should().ContainSingle().Subject;
        sent.Uri.OriginalString.Should().Contain("/api/canonical-tags/Team%2FOne/quality");
        sent.Uri.Query.Should().Contain($"days={days}").And.Contain("minimumSamples=20");
        sent.Tenant.Should().Be(account.TenantId.ToString("D"));
        sent.User.Should().Be(account.UserId.ToString("D"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_preserves_quality_rows_on_revalidation_of_the_same_account(bool legacy)
    {
        await using var fixture = new WorkspaceQualityFixture(
            _ => Task.FromResult(Json([Row(30) with { CanonicalName = "visible quality row" }])), legacy);

        await fixture.MountAsync();
        fixture.HasText("visible quality row").Should().BeTrue();
        await fixture.Renderer.Dispatcher.InvokeAsync(fixture.Authentication.Revalidate);
        await fixture.Renderer.FlushAsync();
        fixture.HasText("visible quality row").Should().BeTrue();

        var sent = fixture.Transport.Requests.Should().ContainSingle().Subject;
        sent.Uri.AbsolutePath.Should().Be("/api/canonical-tags/quality-one/quality");
        sent.Tenant.Should().Be(fixture.Authentication.Account?.TenantId.ToString("D"));
        sent.User.Should().Be(fixture.Authentication.Account?.UserId.ToString("D"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Workspace_discards_late_quality_rows_after_account_or_project_change(bool changeAccount)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRead = true;
        await using var fixture = new WorkspaceQualityFixture(_ =>
        {
            if (!firstRead) return Task.FromResult(Json([Row(30) with { CanonicalName = "current quality row" }]));
            firstRead = false;
            started.SetResult();
            return pending.Task;
        });
        var previous = fixture.Authentication.Account!;
        var initial = fixture.MountAsync();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (changeAccount)
            {
                await fixture.Renderer.Dispatcher.InvokeAsync(fixture.Authentication.ChangeAccount);
                await fixture.Renderer.FlushAsync();
                fixture.Transport.Requests.Should().ContainSingle().Which.Token.IsCancellationRequested.Should().BeTrue();
                pending.SetResult(Json([Row(30) with { CanonicalName = "previous private quality row" }]));
                await initial.WaitAsync(TimeSpan.FromSeconds(5));
                fixture.HasText("previous private quality row").Should().BeFalse();
                await fixture.ReloadAsync();
            }
            else
            {
                var switched = fixture.SelectSecondProjectAsync();
                await switched.WaitAsync(TimeSpan.FromSeconds(5));
                await fixture.Renderer.FlushAsync();
                fixture.Transport.Requests[0].Token.IsCancellationRequested.Should().BeTrue();
                pending.SetResult(Json([Row(30) with { CanonicalName = "previous private quality row" }]));
                await initial.WaitAsync(TimeSpan.FromSeconds(5));
            }

            fixture.HasText("current quality row").Should().BeTrue();
            fixture.HasText("previous private quality row").Should().BeFalse();
            fixture.Transport.Requests.Select(call => call.User).Should().Equal(
                previous.UserId.ToString("D"), fixture.Authentication.Account!.UserId.ToString("D"));
            fixture.Transport.Requests.Select(call => call.Uri.AbsolutePath).Should().Equal(
                "/api/canonical-tags/quality-one/quality",
                changeAccount ? "/api/canonical-tags/quality-one/quality" : "/api/canonical-tags/quality-two/quality");
        }
        finally
        {
            pending.TrySetCanceled();
        }
    }

    private static HttpResponseMessage Json(IReadOnlyList<CanonicalTagQualityWindow> rows)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(rows) };

    private static HttpClient QualityClient(HttpMessageHandler transport)
        => new(new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport })
        {
            BaseAddress = new Uri("https://context-hub.example.test")
        };

    private sealed class WorkspaceQualityTransport(Func<Uri, Task<HttpResponseMessage>> read) : HttpMessageHandler
    {
        public List<(Uri Uri, string? Tenant, string? User, CancellationToken Token)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var tenant = request.Headers.TryGetValues("X-ContextHub-Act-As-TenantId", out var tenants) ? tenants.Single() : null;
            var user = request.Headers.TryGetValues("X-ContextHub-Act-As-UserId", out var users) ? users.Single() : null;
            Requests.Add((uri, tenant, user, cancellationToken));
            return read(uri);
        }
    }

    [Fact]
    public async Task Workspace_keeps_account_bound_project_information_but_removes_governance_after_a_role_downgrade()
    {
        await using var fixture = new WorkspaceQualityFixture(_ => Task.FromResult(Json(Array.Empty<CanonicalTagQualityWindow>())));
        fixture.Authentication.ChangeRole(TenantUserRole.Admin);
        await fixture.MountAsync();

        fixture.HasText("標籤合併影響預覽").Should().BeTrue();
        fixture.Renderer.Elements().Should().Contain(element => Equals(element.Attribute("href"), "/project-tree"));

        await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeRole(TenantUserRole.Member));

        fixture.HasText("標籤合併影響預覽").Should().BeFalse();
        fixture.Renderer.Elements().Should().NotContain(element =>
            Equals(element.Attribute("href"), "/project-tree") || Equals(element.Attribute("href"), "/secrets"));
        fixture.Renderer.Elements().Should().Contain(element => Equals(element.Attribute("href"), "/project-work-items"));
        fixture.Renderer.Elements().Should().Contain(element => element.Tag == "button" && element.Text == "編輯內容" && !element.Disabled);
        fixture.Transport.Requests.Should().ContainSingle().Which.User.Should().Be(fixture.Authentication.Account!.UserId.ToString("D"));
    }

    private sealed class WorkspaceQualityAuthentication(bool legacy) : AuthenticationStateProvider
    {
        private readonly Guid tenant = Guid.NewGuid();
        private Guid user = Guid.NewGuid();
        private TenantUserRole role = TenantUserRole.Member;
        public DashboardExportAccount? Account => legacy ? null : DashboardExportAccount.Require(Principal());

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(Principal()));

        public void Revalidate() => NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());

        public void ChangeAccount()
        {
            user = Guid.NewGuid();
            Revalidate();
        }

        public void ChangeRole(TenantUserRole role)
        {
            this.role = role;
            Revalidate();
        }

        private ClaimsPrincipal Principal()
            => new(new ClaimsIdentity(legacy
                ? [new(ClaimTypes.Name, "LegacyOwner"), new(ClaimTypes.Role, TenantUserRole.Owner.ToString())]
                : [new("contexthub:tenant_id", tenant.ToString("D")), new("contexthub:user_id", user.ToString("D")),
                    new(ClaimTypes.Role, role.ToString())], "Cookies"));
    }

    private sealed class WorkspaceQualityFixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly HttpClient http;
        private readonly QualityWorkspaceActivator activator;
        public WorkspaceQualityTransport Transport { get; }
        public WorkspaceQualityAuthentication Authentication { get; }
        public WorkItemEditorTestRenderer Renderer { get; }

        public WorkspaceQualityFixture(Func<Uri, Task<HttpResponseMessage>> read, bool legacy = false)
        {
            Transport = new WorkspaceQualityTransport(read);
            Authentication = new WorkspaceQualityAuthentication(legacy);
            http = QualityClient(Transport);
            var client = new ContextHubApiClient(http);
            var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
            {
                nameof(IContextHubApiClient.GetCanonicalTagQualityAsync) =>
                    client.GetCanonicalTagQualityAsync((string)args[0]!, (int)args[1]!, (CancellationToken)args[2]!),
                nameof(IContextHubApiClient.GetBoundCanonicalTagQualityAsync) =>
                    client.GetBoundCanonicalTagQualityAsync((string)args[0]!, (int)args[1]!,
                        (DashboardExportAccount)args[2]!, (CancellationToken)args[3]!),
                nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) =>
                    Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([new(Information("quality-one"), 1), new(Information("quality-two"), 2)]),
                nameof(IContextHubApiClient.GetProjectInformationAsync) =>
                    Task.FromResult<ProjectInformationResult?>(Information((string)args[0]!)),
                nameof(IContextHubApiClient.GetProjectChildrenAsync) =>
                    Task.FromResult(new ProjectHierarchyResult((string)args[0]!, [], DateTimeOffset.UnixEpoch)),
                _ => throw new InvalidOperationException(method)
            };
            services = new ServiceCollection().AddLogging()
                .AddSingleton(api)
                .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
                .AddSingleton<NavigationManager, QualityWorkspaceNavigation>()
                .AddSingleton<AuthenticationStateProvider>(Authentication)
                .AddSingleton<QualityWorkspaceActivator>()
                .AddSingleton<IComponentActivator>(provider => provider.GetRequiredService<QualityWorkspaceActivator>())
                .BuildServiceProvider();
            activator = services.GetRequiredService<QualityWorkspaceActivator>();
            Renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        }

        public Task MountAsync() => Renderer.MountAsync<ProjectInformation>();

        public bool HasText(string value) => Renderer.Elements().Any(element => element.Text.Contains(value, StringComparison.Ordinal));

        public Task ReloadAsync() => Renderer.DispatchAsync(
            Renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "重新載入"),
            "onclick", new MouseEventArgs());

        public Task SelectSecondProjectAsync() => Renderer.Dispatcher.InvokeAsync(() =>
        {
            var workspace = activator.Workspace!;
            workspace.ProjectIdQuery = "quality-two";
            var update = typeof(ProjectInformation).GetMethod("OnParametersSetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var callback = EventCallback.Factory.Create(workspace, () => (Task)update.Invoke(workspace, null)!);
            return callback.InvokeAsync();
        });

        private static ProjectInformationResult Information(string project)
            => new(Guid.Empty, project, project, string.Empty, DateTimeOffset.UnixEpoch);

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeRendererAsync();
            services.Dispose();
            http.Dispose();
        }
    }

    private sealed class QualityWorkspaceActivator(IServiceProvider provider) : IComponentActivator
    {
        public ProjectInformation? Workspace { get; private set; }

        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)ActivatorUtilities.CreateInstance(provider, componentType);
            if (component is ProjectInformation workspace) Workspace = workspace;
            return component;
        }
    }

    private sealed class QualityWorkspaceNavigation : NavigationManager
    {
        public QualityWorkspaceNavigation() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/project-information");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private sealed class QualityHandler(HttpStatusCode status, IReadOnlyList<CanonicalTagQualityWindow>? payload = null) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Uri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(status) { Content = payload is null ? new StringContent(string.Empty) : JsonContent.Create(payload) });
        }
    }
}
