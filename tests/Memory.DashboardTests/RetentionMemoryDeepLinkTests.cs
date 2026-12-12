using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class RetentionMemoryDeepLinkTests
{
    private const string Project = "Project/子專案 & review";
    private const string Unavailable = "無法開啟指定的記憶資料。";
    private static readonly Guid MemoryId = Guid.NewGuid();

    [Fact]
    public async Task Retention_link_opens_exact_project_details_as_the_dashboard_account()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var transport = new MemoryTransport(_ => Task.FromResult(Json(Details(MemoryId, Project, "requested body"))));
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication, Memories.DetailsHref(Project, MemoryId));

        var html = await RenderAsync(services);

        html.Should().Contain("requested body").And.Contain("href=\"/memories\"").And.NotContain("memory-project-query");
        var call = transport.Requests.Should().ContainSingle().Which;
        call.Should().Be(new Request($"/api/memories/{MemoryId:D}/details", authentication.Account.TenantId.ToString("D"),
            authentication.Account.UserId.ToString("D")));
    }

    [Theory]
    [InlineData("forbidden")]
    [InlineData("missing")]
    [InlineData("wrong-project")]
    [InlineData("wrong-id")]
    public async Task An_unavailable_or_mismatched_target_never_falls_back_to_listing(string outcome)
    {
        var response = outcome switch
        {
            "forbidden" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            "missing" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "wrong-project" => Json(Details(MemoryId, Project + "/child", "unrelated-private-body")),
            _ => Json(Details(Guid.NewGuid(), Project, "unrelated-private-body"))
        };
        var transport = new MemoryTransport(_ => Task.FromResult(response));
        using var http = CreateClient(transport);
        using var services = CreateServices(http, new SkillCanonicalTagPanelTests.TagAuthenticationState(),
            Memories.DetailsHref(Project, MemoryId));

        var html = await RenderAsync(services);

        html.Should().Contain(Unavailable).And.NotContain("unrelated-private-body");
        transport.Requests.Should().ContainSingle().Which.Path.Should().Be($"/api/memories/{MemoryId:D}/details");
    }

    [Theory]
    [InlineData("/memories?projectId=Project")]
    [InlineData("/memories?projectId=Project&memoryId=")]
    [InlineData("/memories?projectId=Project&memoryId=invalid")]
    [InlineData("/memories?projectId=Project&memoryId=00000000-0000-0000-0000-000000000000")]
    [InlineData("/memories?memoryId=88d5431f-2d46-45fd-95dd-705b15dd8166")]
    [InlineData("/memories?projectId=%2A&memoryId=88d5431f-2d46-45fd-95dd-705b15dd8166")]
    public async Task Invalid_links_do_not_search_or_read(string href)
    {
        var transport = new MemoryTransport(_ => throw new InvalidOperationException("Unexpected request."));
        using var http = CreateClient(transport);
        using var services = CreateServices(http, new SkillCanonicalTagPanelTests.TagAuthenticationState(), href);

        (await RenderAsync(services)).Should().Contain(Unavailable);
        transport.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_link_requires_an_identifiable_signed_in_account()
    {
        var transport = new MemoryTransport(_ => throw new InvalidOperationException("Unexpected request."));
        using var http = CreateClient(transport);
        using var services = CreateServices(http, new AnonymousAuthentication(), Memories.DetailsHref(Project, MemoryId));

        (await RenderAsync(services)).Should().Contain(Unavailable);
        transport.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task An_older_link_response_cannot_replace_the_new_target_or_survive_an_account_change()
    {
        var freshId = Guid.NewGuid();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new MemoryTransport(path =>
        {
            if (path == $"/api/memories/{MemoryId:D}/details")
            {
                requestStarted.SetResult();
                return pending.Task;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(Details(freshId, Project, "fresh-body"), JsonSerializerOptions.Web),
                    System.Text.Encoding.UTF8, "application/json")
            });
        });
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication, "/memories");
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            var first = renderer.MountAsync<Memories>(LinkParameters(MemoryId));
            await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = renderer.UpdateAsync(LinkParameters(freshId));
            try
            {
                await renderer.FlushAsync();
                renderer.Elements().Should().Contain(element => element.Tag == "pre" && element.Text == "fresh-body");
            }
            finally
            {
                pending.TrySetResult(Json(Details(MemoryId, Project, "old-private-body")));
            }

            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            renderer.Elements().Should().NotContain(element => element.Text.Contains("old-private-body", StringComparison.Ordinal));
            renderer.Elements().Should().Contain(element => element.Tag == "pre" && element.Text == "fresh-body");

            await renderer.Dispatcher.InvokeAsync(authentication.NotifyCurrentAccount);
            renderer.Elements().Should().Contain(element => element.Tag == "pre" && element.Text == "fresh-body");
            await renderer.Dispatcher.InvokeAsync(() => authentication.ChangeAccount());
            renderer.Elements().Should().NotContain(element => element.Text.Contains("fresh-body", StringComparison.Ordinal));
            transport.Requests.Should().HaveCount(2);
        }
        finally
        {
            await renderer.DisposeRendererAsync();
        }
    }

    [Fact]
    public async Task The_normal_memories_route_still_lists_and_offers_project_selection()
    {
        var transport = new MemoryTransport(path => Task.FromResult(path switch
        {
            "/api/memories/projects" => Json(new[] { new ProjectSuggestionResult(Project, 1) }),
            "/api/memories" => Json(new PagedResult<MemoryListItemResult>([], 1, 25, 0)),
            _ => throw new InvalidOperationException("Unexpected request.")
        }));
        using var http = CreateClient(transport);
        using var services = CreateServices(http, new SkillCanonicalTagPanelTests.TagAuthenticationState(), "/memories");

        (await RenderAsync(services)).Should().Contain("memory-project-query");
        transport.Requests.Select(request => request.Path).Should().Equal("/api/memories/projects", "/api/memories");
    }

    [Fact]
    public async Task An_empty_member_search_keeps_the_query_without_requesting_admin_checkpoints()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var transport = new MemoryTransport(path => Task.FromResult(path switch
        {
            "/api/memories/projects" => Json(Array.Empty<ProjectSuggestionResult>()),
            "/api/memories" => Json(new PagedResult<MemoryListItemResult>([], 1, 25, 0)),
            _ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        }));
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication, "/memories");
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<Memories>(ParameterView.Empty);
            var keyword = renderer.Elements().Single(element => element.Tag == "input" &&
                Equals(element.Attributes.GetValueOrDefault("placeholder"), "搜尋標題 / 摘要 / 來源參照"));
            await renderer.DispatchAsync(keyword, "onchange", new ChangeEventArgs { Value = "member no matches" });
            var search = renderer.Elements().Single(element => element.Tag == "button" && element.Text == "查詢");
            await renderer.DispatchAsync(search, "onclick", new MouseEventArgs());

            renderer.Elements().Should().Contain(element => Equals(element.Attributes.GetValueOrDefault("value"), "member no matches"));
            transport.Requests.Select(request => request.Path).Should().Equal("/api/memories/projects", "/api/memories", "/api/memories");
            transport.Requests.Should().OnlyContain(request => request.User == authentication.Account.UserId.ToString("D"));
        }
        finally
        {
            await renderer.DisposeRendererAsync();
        }
    }

    [Fact]
    public async Task An_old_account_memory_list_is_discarded_even_without_an_authentication_notification()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var firstAccount = authentication.Account;
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new MemoryTransport(path =>
        {
            if (path == "/api/memories/projects") return Task.FromResult(Json(Array.Empty<ProjectSuggestionResult>()));
            path.Should().Be("/api/memories");
            requestStarted.TrySetResult();
            return pending.Task;
        });
        using var http = CreateClient(transport);
        using var services = CreateServices(http, authentication, "/memories");
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            var mounting = renderer.MountAsync<Memories>(ParameterView.Empty);
            await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            authentication.ChangeAccount(notify: false);
            pending.SetResult(Json(new PagedResult<MemoryListItemResult>(
                [new(MemoryId, Project, "old-key", MemoryScope.Project, MemoryType.Summary, "old account row", "old summary",
                    "fixture", "", [], 1, 1, 1, MemoryStatus.Active, DateTimeOffset.UtcNow)], 1, 25, 1)));
            await mounting.WaitAsync(TimeSpan.FromSeconds(5));

            renderer.Elements().Should().NotContain(element => element.Text.Contains("old account row", StringComparison.Ordinal));
            transport.Requests.Should().HaveCount(2).And.OnlyContain(request => request.User == firstAccount.UserId.ToString("D"));
        }
        finally
        {
            await renderer.DisposeRendererAsync();
        }
    }

    private static ParameterView LinkParameters(Guid id)
        => ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(Memories.LinkProjectId)] = Project,
            [nameof(Memories.LinkMemoryId)] = id.ToString("D")
        });

    private static async Task<string> RenderAsync(IServiceProvider services)
    {
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var output = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<Memories>(ParameterView.Empty));
        return WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(output.ToHtmlString));
    }

    private static ServiceProvider CreateServices(HttpClient http, AuthenticationStateProvider authentication, string href)
        => new ServiceCollection()
            .AddLogging()
            .AddSupplyValueFromQueryProvider()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<NavigationManager>(new MemoryNavigation(href))
            .AddSingleton(authentication)
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();

    private static HttpClient CreateClient(HttpMessageHandler transport)
        => new(new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport })
        {
            BaseAddress = new Uri("https://contexthub.example.test")
        };

    private static MemoryDetailsResult Details(Guid id, string project, string content)
        => new(new(id, "external", MemoryScope.Project, MemoryType.Summary, "detail title", content,
            string.Empty, "fixture", string.Empty, [], 1, 1, 1, MemoryStatus.Active, "{}", DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, project), [], []);

    private static HttpResponseMessage Json<T>(T value)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed record Request(string Path, string? Tenant, string? User);

    private sealed class MemoryTransport(Func<string, Task<HttpResponseMessage>> read) : HttpMessageHandler
    {
        public List<Request> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var tenant = request.Headers.TryGetValues("X-ContextHub-Act-As-TenantId", out var tenants) ? tenants.Single() : null;
            var user = request.Headers.TryGetValues("X-ContextHub-Act-As-UserId", out var users) ? users.Single() : null;
            Requests.Add(new(path, tenant, user));
            return read(path);
        }
    }

    private sealed class MemoryNavigation : NavigationManager
    {
        public MemoryNavigation(string href) => Initialize("https://contexthub.example.test/", $"https://contexthub.example.test{href}");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by the fixture.");
    }

    private sealed class AnonymousAuthentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }
}
