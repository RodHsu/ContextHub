using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    private static readonly DateTimeOffset NamedFieldsUtc = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Operations_shows_fixed_commit_success_and_next_run_instants(int width, int height, bool english)
    {
        var timezone = NamedFieldsZone(english);
        await using var context = await _fixture.CreateContextAsync(new("operations-named-dates", width, height), timezone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/operations?operationsNamedDates=true", english);
        var commit = TimeForTerm(page.Locator("main"), english ? "Last commit" : "最後提交");
        var projections = page.Locator("[aria-labelledby=operations-projection-title][role=region]");
        var primary = projections.GetByRole(AriaRole.Row).Filter(new()
        {
            Has = page.GetByRole(AriaRole.Cell, new() { Name = "ContextHub", Exact = true })
        });
        var secondary = projections.GetByRole(AriaRole.Row).Filter(new()
        {
            Has = page.GetByRole(AriaRole.Cell, new() { Name = "dashboard-test-secondary", Exact = true })
        });

        await VerifyAsync();
        await ReloadNamedFieldsAsync(page, english);
        await VerifyAsync();
        await CaptureNamedFieldsAsync(page, projections, "operations", width);

        async Task VerifyAsync()
        {
            await AssertFixtureTimeAsync(commit, NamedFieldsUtc.AddMinutes(-1), timezone);
            await Expect(projections.GetByRole(AriaRole.Columnheader, new() { Name = english ? "Last success" : "最後成功", Exact = true })).ToBeVisibleAsync();
            await Expect(projections.GetByRole(AriaRole.Columnheader, new() { Name = english ? "Next run" : "下次執行", Exact = true })).ToBeVisibleAsync();
            await AssertFixtureTimeAsync(primary.Locator("td").Nth(6).Locator("time"), NamedFieldsUtc.AddMinutes(-2), timezone);
            await AssertFixtureTimeAsync(primary.Locator("td").Nth(7).Locator("time"), NamedFieldsUtc.AddMinutes(13), timezone);
            await Expect(secondary.Locator("td").Nth(6)).ToHaveTextAsync("-");
            await Expect(secondary.Locator("td").Nth(7)).ToHaveTextAsync("-");
            await Expect(secondary.Locator("time")).ToHaveCountAsync(0);
        }
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Inbox_shows_each_recommendation_instant_and_does_not_invent_an_execution_time(int width, int height, bool english)
    {
        var timezone = NamedFieldsZone(english);
        await using var context = await _fixture.CreateContextAsync(new("inbox-named-dates", width, height), timezone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/inbox?domainLoad=inbox&inboxNamedDates=true", english);
        var detail = page.Locator(".inbox-split-layout .detail-panel");
        var list = page.Locator(".inbox-split-layout .review-item-button");
        var executionText = english ? "Execution time" : "執行時間";
        var executionValue = detail.GetByText(executionText, new() { Exact = true }).Locator("../dd");

        await ReadExecutedAsync();
        await ReloadNamedFieldsAsync(page, english);
        await ReadExecutedAsync();
        await CaptureNamedFieldsAsync(page, executionValue, "inbox", width);
        await list.Filter(new() { HasText = "LOAD-SUGGESTION-002" }).PressAsync("Enter");
        await Expect(detail.Locator("dl")).ToContainTextAsync("LOAD-SUGGESTION-002");
        await Expect(executionValue).ToHaveTextAsync(english ? "Not run" : "尚未執行");
        await Expect(executionValue.Locator("time")).ToHaveCountAsync(0);

        async Task ReadExecutedAsync()
        {
            await list.Filter(new() { HasText = "LOAD-SUGGESTION-001" }).PressAsync("Enter");
            await Expect(detail.Locator("dl")).ToContainTextAsync("LOAD-SUGGESTION-001");
            await AssertFixtureTimeAsync(TimeForTerm(detail, english ? "Created" : "建立時間"), NamedFieldsUtc.AddMinutes(-5), timezone);
            await AssertFixtureTimeAsync(TimeForTerm(detail, english ? "Last updated" : "最近更新"), NamedFieldsUtc.AddMinutes(4), timezone);
            await AssertFixtureTimeAsync(executionValue.Locator("time"), NamedFieldsUtc.AddMinutes(3), timezone);
        }
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Graph_shows_the_selected_nodes_update_and_revision_instants(int width, int height, bool english)
    {
        var timezone = NamedFieldsZone(english);
        await using var context = await _fixture.CreateContextAsync(new("graph-named-dates", width, height), timezone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/graph?domainLoad=graph&graphNamedDates=true", english, member: true);
        var detail = page.Locator(".graph-detail-stack");
        var search = page.Locator(".graph-view-search-field input");
        var nodes = page.Locator("[data-graph-node-id]");
        var revisions = detail.GetByText(english ? "Revisions" : "修訂紀錄", new() { Exact = true }).Locator("..");

        await VerifyAsync();
        await ReloadNamedFieldsAsync(page, english);
        await VerifyAsync();
        await CaptureNamedFieldsAsync(page, revisions, "graph", width);

        async Task VerifyAsync()
        {
            await Expect(nodes.First).ToBeVisibleAsync();
            await search.FillAsync("LOAD-MEMORY-001");
            await Expect(nodes).ToHaveCountAsync(1);
            await nodes.PressAsync("Enter");
            await Expect(detail.Locator("dl").First).ToContainTextAsync("LOAD-MEMORY-001");
            await AssertFixtureTimeAsync(TimeForTerm(detail, english ? "Updated" : "更新時間"), NamedFieldsUtc, timezone);
            await Expect(revisions.Locator(".stack-item-copy").First).ToContainTextAsync("LOAD-MEMORY-001");
            await AssertFixtureTimeAsync(revisions.Locator("time").First, NamedFieldsUtc.AddMinutes(-1), timezone);
        }
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Files_shows_catalog_scan_and_redacted_audit_instants_without_opening_content(int width, int height, bool english)
    {
        var timezone = NamedFieldsZone(english);
        await using var context = await _fixture.CreateContextAsync(new("file-named-dates", width, height), timezone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/files?fileDownloadFixture=true&fileNamedDates=true", english);
        var detail = page.Locator(".domain-detail-panel");
        var audit = page.GetByRole(AriaRole.Region, new()
        {
            Name = english ? "Redacted version audit" : "已遮罩的版本稽核",
            Exact = true
        });
        var list = page.GetByRole(AriaRole.Region, new() { Name = english ? "Managed file list" : "受管檔案清單", Exact = true });

        await VerifyAsync();
        await ReloadNamedFieldsAsync(page, english);
        await VerifyAsync();
        await CaptureNamedFieldsAsync(page, audit, "files", width);

        async Task VerifyAsync()
        {
            await page.Locator(".dashboard-scope-bar select").SelectOptionAsync("dashboard-test");
            var file = list.GetByRole(AriaRole.Button, new() { Name = "release-evidence.pdf", Exact = true });
            var selectedRow = file.Locator("xpath=ancestor::tr[1]");
            await Expect(list.GetByRole(AriaRole.Columnheader, new() { Name = english ? "Updated" : "更新時間", Exact = true })).ToBeVisibleAsync();
            await AssertFixtureTimeAsync(selectedRow.Locator("time"), NamedFieldsUtc.AddMinutes(2), timezone);
            await file.PressAsync("Enter");
            await Expect(detail.GetByRole(AriaRole.Heading, new() { Name = "release-evidence.pdf", Exact = true })).ToBeVisibleAsync();
            await AssertFixtureTimeAsync(TimeForTerm(detail, english ? "Last scan" : "上次掃描"), NamedFieldsUtc, timezone);
            var read = audit.GetByRole(AriaRole.Button, new() { Name = english ? "Read redacted audit" : "讀取已遮罩稽核", Exact = true });
            await Expect(read).ToBeEnabledAsync();
            await read.PressAsync("Enter");
            await AssertFixtureTimeAsync(audit.Locator("time"), NamedFieldsUtc.AddMinutes(5), timezone);
            var auditEntry = audit.Locator("time").Locator("..");
            await Expect(auditEntry).ToHaveAttributeAsync("data-audit-operation", "Metadata");
            await Expect(auditEntry).ToContainTextAsync(english ? "Read metadata" : "讀取中繼資料");
            await Expect(auditEntry).ToContainTextAsync(english ? "Actor: redacted · Purpose: redacted" : "操作者：已遮罩 · 用途：已遮罩");
        }
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Source_kind_labels_follow_language_while_machine_values_remain_unchanged(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("source-kind-labels", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/sources?sourceLoad=500", english);
        var select = page.Locator("#source-config-panel select");
        var options = select.Locator("option");
        var codes = new[] { "LocalRepo", "LocalDocs", "RuntimeLogRule", "GitHubPull" };
        var labels = english
            ? new[] { "Local repository", "Local documents", "Runtime log rule", "GitHub pull request" }
            : new[] { "本機儲存庫", "本機文件", "執行日誌規則", "GitHub 合併請求（PR）" };

        await VerifyAsync();
        await ReloadNamedFieldsAsync(page, english);
        await VerifyAsync();
        await select.SelectOptionAsync("GitHubPull");
        await Expect(select).ToHaveValueAsync("GitHubPull");
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
        await CaptureNamedFieldsAsync(page, select, "source-kind", width);

        async Task VerifyAsync()
        {
            await Expect(options).ToHaveTextAsync(labels);
            Assert.Equal(codes, await options.EvaluateAllAsync<string[]>("items => items.map(item => item.value)"));
            var first = page.Locator(".sources-list-scroll article").First;
            await Expect(first.Locator(".stack-item-copy")).ToContainTextAsync(labels[0]);
        }
    }

    private static string NamedFieldsZone(bool english) => english ? "Pacific/Honolulu" : "Pacific/Kiritimati";

    private static ILocator TimeForTerm(ILocator container, string label)
        => container.GetByText(label, new() { Exact = true }).Locator("../dd/time");

    private static async Task ReloadNamedFieldsAsync(IPage page, bool english)
    {
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
    }

    private async Task CaptureNamedFieldsAsync(IPage page, ILocator target, string route, int width)
    {
        await target.ScrollIntoViewIfNeededAsync();
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"named-dates-{route}-{width}.png") });
    }
}
