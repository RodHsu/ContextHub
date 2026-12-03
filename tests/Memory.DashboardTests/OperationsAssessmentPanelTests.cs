using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class OperationsAssessmentPanelTests
{
    private const string SelectionText = "選擇專案以查看近 24 小時的評估紀錄。";
    private const string LoadingText = "正在載入檔案安全評估。";
    private const string DeniedText = "沒有檢視此專案檔案安全評估的權限。";
    private const string UnavailableText = "目前無法取得此專案的檔案安全評估。";
    private const string ErrorText = "無法載入檔案安全評估，請刷新後再試。";
    private const string Primary = "ContextHub";
    private const string Secondary = "dashboard-test-secondary";
    private static readonly DateTimeOffset EndUtc = new(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Refresh_and_scope_changes_clear_previous_counts_and_discard_late_results()
    {
        var pendingRefresh = new TaskCompletionSource<ManagedFileAssessmentMonitorResult>();
        var api = new OperationsApi();
        api.Read = (project, _) => project == Secondary ? Task.FromResult(Result(0, 0, 0))
            : api.AssessmentProjects.Count == 1 ? Task.FromResult(Result(91, 27, 13)) : pendingRefresh.Task;
        using var services = Services(api.Client);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();

        Panel(renderer).Text.Should().Contain(SelectionText).And.NotContain("已套用");
        api.AssessmentProjects.Should().BeEmpty();

        await SelectProjectAsync(renderer, Primary);
        AssertCounts(renderer, applied: 91, unavailable: 27, unsupported: 13);

        var refresh = RefreshAsync(renderer);
        try
        {
            await renderer.FlushAsync();
            Panel(renderer).Text.Should().Contain(LoadingText).And.NotContain("91").And.NotContain("已套用");

            await SelectProjectAsync(renderer, Secondary);
            AssertCounts(renderer, applied: 0, unavailable: 0, unsupported: 0);

            await renderer.Dispatcher.InvokeAsync(() => pendingRefresh.SetResult(Result(81, 61, 41)));
            await refresh;
            await renderer.FlushAsync();
            AssertCounts(renderer, applied: 0, unavailable: 0, unsupported: 0);
            Panel(renderer).Text.Should().NotContain("81").And.NotContain(LoadingText);
        }
        finally
        {
            await renderer.Dispatcher.InvokeAsync(() => pendingRefresh.TrySetResult(Result(81, 61, 41)));
            await refresh;
        }

        await RefreshAsync(renderer);
        AssertCounts(renderer, applied: 0, unavailable: 0, unsupported: 0);
        await SelectProjectAsync(renderer, ProjectContext.AllProjectIdsSentinel);
        Panel(renderer).Text.Should().Contain(SelectionText).And.NotContain("已套用");
        api.AssessmentProjects.Should().Equal(Primary, Primary, Secondary, Secondary);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, DeniedText)]
    [InlineData(HttpStatusCode.Forbidden, DeniedText)]
    [InlineData(HttpStatusCode.NotFound, UnavailableText)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ErrorText)]
    [InlineData(null, ErrorText)]
    public async Task Refresh_failure_hides_prior_values_and_reports_the_correct_state(HttpStatusCode? status, string message)
    {
        var api = new OperationsApi();
        using var services = Services(api.Client);
        await using var renderer = Renderer(services);
        await renderer.MountAsync<Operations>();
        await SelectProjectAsync(renderer, Primary);
        AssertCounts(renderer, applied: 45, unavailable: 23, unsupported: 17);

        const string privateDetail = "synthetic-private-detail";
        Exception failure = status is HttpStatusCode code ? new HttpRequestException(privateDetail, null, code) : new JsonException(privateDetail);
        api.Read = (_, _) => Task.FromException<ManagedFileAssessmentMonitorResult>(failure);
        await RefreshAsync(renderer);

        Panel(renderer).Text.Should().Contain(message).And.NotContain("45").And.NotContain(privateDetail).And.NotContain("已套用");
        api.AssessmentProjects.Should().Equal(Primary, Primary);
    }

    [Fact]
    public async Task Typed_client_escapes_the_project_and_preserves_a_valid_zero_summary()
    {
        const string payload = """
            {"fromUtc":"2026-12-02T08:00:00Z","toUtc":"2026-12-03T08:00:00Z","appliedCount":0,"scannerUnavailableCount":0,"parserUnsupportedCount":0}
            """;
        using var handler = new AssessmentHandler(HttpStatusCode.OK, payload);
        using var http = new HttpClient(handler) { BaseAddress = new("https://context-hub.example.test/") };

        var result = await new ContextHubApiClient(http).GetManagedFileAssessmentMonitorAsync("Team/One & Two", CancellationToken.None);

        result.Should().Be(Result(0, 0, 0));
        handler.Paths.Should().Equal("/api/dashboard/operations/managed-file-assessments?projectId=Team%2FOne%20%26%20Two");
    }

    [Fact]
    public async Task Typed_client_rejects_a_missing_required_count()
    {
        const string payload = """
            {"fromUtc":"2026-12-02T08:00:00Z","toUtc":"2026-12-03T08:00:00Z","appliedCount":0,"scannerUnavailableCount":0}
            """;
        using var handler = new AssessmentHandler(HttpStatusCode.OK, payload);
        using var http = new HttpClient(handler) { BaseAddress = new("https://context-hub.example.test/") };

        var read = () => new ContextHubApiClient(http).GetManagedFileAssessmentMonitorAsync("Team/One", CancellationToken.None);
        await read.Should().ThrowAsync<JsonException>();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Typed_client_preserves_the_direct_http_status(HttpStatusCode status)
    {
        using var handler = new AssessmentHandler(status, "{}");
        using var http = new HttpClient(handler) { BaseAddress = new("https://context-hub.example.test/") };

        var read = () => new ContextHubApiClient(http).GetManagedFileAssessmentMonitorAsync("Team/One", CancellationToken.None);
        var exception = await read.Should().ThrowAsync<HttpRequestException>();
        exception.Which.StatusCode.Should().Be(status);
        handler.Paths.Should().NotBeEmpty().And.OnlyContain(path =>
            path == "/api/dashboard/operations/managed-file-assessments?projectId=Team%2FOne");
    }

    private static ManagedFileAssessmentMonitorResult Result(long applied, long unavailable, long unsupported)
        => new(EndUtc.AddHours(-24), EndUtc, applied, unavailable, unsupported);

    private static void AssertCounts(WorkItemEditorTestRenderer renderer, long applied, long unavailable, long unsupported)
    {
        Regex.Replace(Panel(renderer).Text, "<[^>]+>", " ").Should().Contain("檔案安全評估")
            .And.MatchRegex($@"已套用\s+{applied}\b")
            .And.MatchRegex($@"掃描器不可用\s+{unavailable}\b")
            .And.MatchRegex($@"解析器不支援\s+{unsupported}\b");
    }

    private static WorkItemEditorElement Panel(WorkItemEditorTestRenderer renderer)
        => renderer.Elements().Single(element => Equals(element.Attribute("id"), "managed-file-assessments"));

    private static Task SelectProjectAsync(WorkItemEditorTestRenderer renderer, string project)
    {
        var select = renderer.Elements().Single(element => element.Tag == "select" && element.Events.ContainsKey("onchange"));
        return renderer.DispatchAsync(select, "onchange", new ChangeEventArgs { Value = project });
    }

    private static Task RefreshAsync(WorkItemEditorTestRenderer renderer)
    {
        var button = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "刷新");
        return renderer.DispatchAsync(button, "onclick", new MouseEventArgs());
    }

    private static ServiceProvider Services(IContextHubApiClient api)
        => new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider, ReadOnlyFixtureAuthentication>()
            .AddSingleton<NavigationManager>(new TestNavigationManager()).BuildServiceProvider();

    private static WorkItemEditorTestRenderer Renderer(ServiceProvider services)
        => new(services, services.GetRequiredService<ILoggerFactory>());

    private sealed class ReadOnlyFixtureAuthentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    private sealed class AssessmentHandler(HttpStatusCode status, string payload) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Method.Should().Be(HttpMethod.Get);
            Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/operations");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private sealed class OperationsApi
    {
        private readonly FakeContextHubApiClient _fallback = new();
        public Func<string, CancellationToken, Task<ManagedFileAssessmentMonitorResult>> Read { get; set; }
            = (_, _) => Task.FromResult(Result(45, 23, 17));
        public List<string> AssessmentProjects { get; } = [];
        public IContextHubApiClient Client { get; }

        public OperationsApi()
        {
            Client = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            ((FileMetadataReadTests.FileReadApiProxy)(object)Client).Handler = (name, args) => name switch
            {
                nameof(IContextHubApiClient.GetOperationsAsync) => ReadOperationsAsync((string?)args[0], (CancellationToken)args[1]!),
                nameof(IContextHubApiClient.GetManagedFileAssessmentMonitorAsync) => ReadAssessmentsAsync((string)args[0]!, (CancellationToken)args[1]!),
                _ => throw new InvalidOperationException($"Unexpected Operations client method {name}.")
            };
        }

        private async Task<DashboardOperationsResult> ReadOperationsAsync(string? project, CancellationToken cancellationToken)
            => (await _fallback.GetOperationsAsync(project, cancellationToken)) with { KnownProjectIds = [Primary, Secondary] };

        private Task<ManagedFileAssessmentMonitorResult> ReadAssessmentsAsync(string project, CancellationToken cancellationToken)
        {
            AssessmentProjects.Add(project);
            return Read(project, cancellationToken);
        }
    }
}
