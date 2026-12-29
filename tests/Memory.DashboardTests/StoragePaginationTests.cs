using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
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

public sealed class StoragePaginationTests
{
    [Fact]
    public async Task An_unavailable_page_can_be_retried_without_skipping_the_failed_page()
    {
        var pages = new List<int>();
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, arguments) => method switch
        {
            nameof(IContextHubApiClient.GetStorageTablesAsync) =>
                Task.FromResult<IReadOnlyList<StorageTableSummaryResult>>([new("memory_items", "Rows", 100, ["id"])]),
            nameof(IContextHubApiClient.GetStorageRowsAsync) => Read((StorageRowsRequest)arguments[0]!),
            _ => throw new InvalidOperationException($"Unexpected storage method {method}.")
        };
        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider, StorageAuthentication>()
            .AddSingleton<NavigationManager, StorageNavigation>().BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Storage>();

        await NextAsync();
        pages.Should().Equal(1, 2);
        renderer.Elements().Should().Contain(element => element.Text.Contains("刷新失敗"));
        renderer.Elements().Should().Contain(element => element.Tag == "button" && element.Text == "Row from page 1");

        await NextAsync();
        pages.Should().Equal(1, 2, 2);
        renderer.Elements().Should().Contain(element => element.Tag == "button" && element.Text == "Row from page 2");

        Task NextAsync()
            => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text == "下一頁"),
                "onclick", new MouseEventArgs());

        Task<StorageTableRowsResult> Read(StorageRowsRequest request)
        {
            pages.Add(request.Page);
            if (pages.Count == 2)
                return Task.FromException<StorageTableRowsResult>(new HttpRequestException("Fixture unavailable", null, HttpStatusCode.ServiceUnavailable));

            var row = new StorageRowResult(new Dictionary<string, string?> { ["id"] = $"Row from page {request.Page}" });
            return Task.FromResult(new StorageTableRowsResult(request.Table, "Rows", ["id"], ["id"], null, null,
                new PagedResult<StorageRowResult>([row], request.Page, request.PageSize, 100)));
        }
    }

    [Fact]
    public async Task Retry_requests_the_corrected_page_that_failed_when_the_table_shrank()
    {
        var pages = new List<int>();
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, arguments) => method switch
        {
            nameof(IContextHubApiClient.GetStorageTablesAsync) =>
                Task.FromResult<IReadOnlyList<StorageTableSummaryResult>>([new("memory_items", "Rows", 500, ["id"])]),
            nameof(IContextHubApiClient.GetStorageRowsAsync) => Read((StorageRowsRequest)arguments[0]!),
            _ => throw new InvalidOperationException($"Unexpected storage method {method}.")
        };
        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider, StorageAuthentication>()
            .AddSingleton<NavigationManager, StorageNavigation>().BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Storage>();

        await ClickAsync(renderer, "最後頁");
        pages.Should().Equal(1, 20, 19);
        renderer.Elements().Should().Contain(element => element.Tag == "button" && element.Text.Trim() == "PAGE-1");
        await ClickAsync(renderer, "重試資料列查詢");
        pages.Should().Equal(1, 20, 19, 19);
        renderer.Elements().Should().Contain(element => element.Tag == "button" && element.Text.Trim() == "PAGE-19");

        Task<StorageTableRowsResult> Read(StorageRowsRequest request)
        {
            pages.Add(request.Page);
            if (pages.Count == 3)
                return Task.FromException<StorageTableRowsResult>(new HttpRequestException("Fixture unavailable", null, HttpStatusCode.ServiceUnavailable));
            var rows = Rows(request.Page, $"PAGE-{request.Page}");
            return Task.FromResult(request.Page == 20
                ? rows with { Rows = rows.Rows with { TotalCount = 475, Items = [] } } : rows);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Protected_storage_discards_cached_rows_after_a_refusal_or_silent_account_switch(bool switchAccount)
    {
        var authentication = new StorageAuthentication();
        var initialAccount = await DashboardExportAccount.RequireAsync(authentication);
        var rowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var handler = new StorageTransport((request, account) =>
        {
            account.Should().Be(initialAccount);
            if (request.RequestUri!.AbsolutePath.EndsWith("/tables", StringComparison.Ordinal))
                return Task.FromResult(Json(new StorageTableSummaryResult[] { new("memory_items", "Private catalogue text", 500, ["id", "title"]) }));
            if (++calls == 1)
                return Task.FromResult(Json(Rows(1, "PRIVATE-1")));
            rowStarted.TrySetResult();
            return pending.Task;
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<NavigationManager, StorageNavigation>()
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Storage>();
        await ClickAsync(renderer, "PRIVATE-1");
        renderer.Elements().Should().Contain(element => element.Text.Contains("Private inspector value"));
        var paging = ClickAsync(renderer, "下一頁");
        try
        {
            await rowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (switchAccount) authentication.SwitchAccount();
            pending.SetResult(switchAccount ? Json(Rows(2, "PRIVATE-LATE")) : new HttpResponseMessage(HttpStatusCode.Forbidden));
            await paging.WaitAsync(TimeSpan.FromSeconds(10));
            renderer.Elements().Should().NotContain(element => element.Text.Contains("PRIVATE-1") ||
                element.Text.Contains("PRIVATE-LATE") || element.Text.Contains("Private inspector value") ||
                element.Text.Contains("memory_items"));
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "alert"));
        }
        finally
        {
            pending.TrySetCanceled();
            await paging;
        }
    }

    [Fact]
    public async Task Large_table_preview_exposes_search_without_offering_a_rejected_unfiltered_page()
    {
        var requests = new List<StorageRowsRequest>();
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
        {
            nameof(IContextHubApiClient.GetStorageTablesAsync) =>
                Task.FromResult<IReadOnlyList<StorageTableSummaryResult>>([new("retrieval_events", "Rows", 500, ["id"], IsLarge: true)]),
            nameof(IContextHubApiClient.GetStorageRowsAsync) => Read((StorageRowsRequest)args[0]!),
            _ => throw new InvalidOperationException($"Unexpected storage method {method}.")
        };
        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider, StorageAuthentication>()
            .AddSingleton<NavigationManager, StorageNavigation>().BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Storage>();

        renderer.Elements().Single(element => element.Tag == "button" && element.Text == "下一頁").Disabled.Should().BeTrue();
        renderer.Elements().Should().Contain(element => element.Text.Contains("近期預覽"));
        await renderer.DispatchAsync(renderer.Elements().Single(element => Equals(element.Attribute("aria-label"), "關鍵字")),
            "oninput", new ChangeEventArgs { Value = "keyword" });
        await renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "form" &&
            Equals(element.Attribute("aria-label"), "查詢資料列")), "onsubmit", EventArgs.Empty);
        renderer.Elements().Single(element => element.Tag == "button" && element.Text == "下一頁").Disabled.Should().BeTrue();
        renderer.Elements().Should().Contain(element => element.Text.Contains("已套用查詢"));
        requests.Should().Equal(new StorageRowsRequest("retrieval_events", PageSize: 25),
            new StorageRowsRequest("retrieval_events", "keyword", PageSize: 25));

        Task<StorageTableRowsResult> Read(StorageRowsRequest request)
        {
            requests.Add(request);
            var rows = Rows(request.Page, "ROW");
            return Task.FromResult(rows with
            {
                Table = request.Table,
                AppliedQuery = request.Query,
                Rows = rows.Rows with { TotalCount = request.Query is null ? 500 : rows.Rows.Items.Count }
            });
        }
    }

    private static Task ClickAsync(WorkItemEditorTestRenderer renderer, string label)
        => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == label),
            "onclick", new MouseEventArgs());

    private static StorageTableRowsResult Rows(int page, string id)
    {
        var row = new StorageRowResult(new Dictionary<string, string?> { ["id"] = id, ["title"] = "Private inspector value" });
        return new("memory_items", "Rows", ["id", "title"], ["title"], null, null,
            new PagedResult<StorageRowResult>([row], page, 25, 500));
    }

    private static HttpResponseMessage Json<T>(T result) => new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };

    private sealed class StorageTransport(Func<HttpRequestMessage, DashboardExportAccount?, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            return send(request, account);
        }
    }

    private sealed class StorageNavigation : NavigationManager
    {
        public StorageNavigation() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/storage");
    }

    private sealed class StorageAuthentication : AuthenticationStateProvider
    {
        private ClaimsPrincipal _user = Admin();

        public void SwitchAccount() => _user = Admin();

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(_user));

        private static ClaimsPrincipal Admin() => new(new ClaimsIdentity(
            [new(ClaimTypes.Role, "Admin"), new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
             new("contexthub:user_id", Guid.NewGuid().ToString("D"))], "test"));
    }
}
