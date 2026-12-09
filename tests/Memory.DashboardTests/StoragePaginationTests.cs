using System.Net;
using System.Reflection;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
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

    private sealed class StorageNavigation : NavigationManager
    {
        public StorageNavigation() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/storage");
    }
}
