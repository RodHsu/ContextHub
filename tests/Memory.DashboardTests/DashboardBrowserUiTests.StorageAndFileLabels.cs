using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Storage_uses_localized_tool_table_description_without_translating_schema_ids(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("storage-mcp-label", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/storage?storageMcpLabel=true", english);
        var table = page.GetByRole(AriaRole.Button, new() { Name = "mcp_tool_call_events", Exact = true });
        var description = Text("MCP 與 ChatGPT 閘道的工具呼叫紀錄", "MCP and ChatGPT Gateway tool calls");
        await Expect(table.Locator("..").Locator(".stack-item-copy")).ToHaveTextAsync(description);
        await table.PressAsync("Enter");
        await Expect(table).ToHaveAttributeAsync("aria-current", "true");
        await Expect(page.Locator(".storage-info-title")).ToHaveTextAsync(description);
        var type = page.GetByLabel(Text("關鍵字", "Keyword"), new() { Exact = true });
        var rows = page.Locator(".storage-row-table tbody tr");
        await type.FillAsync("NO-MATCH");
        await type.PressAsync("Enter");
        await Expect(page.Locator(".storage-content-stack > .empty-inline")).ToContainTextAsync(Text("目前查詢沒有命中任何資料列", "No rows matched."));
        await Expect(rows).ToHaveCountAsync(0);
        await type.FillAsync("SYNTHETIC-CONTEXT");
        await type.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows.First).ToContainTextAsync("SYNTHETIC-CONTEXT-TOOL");
        await rows.First.GetByRole(AriaRole.Button, new() { Name = "78741000-0000-0000-0000-000000000001", Exact = true }).PressAsync("Enter");
        var inspector = page.GetByRole(AriaRole.Region, new() { Name = Text("資料列檢視器", "Row inspector"), Exact = true });
        await Expect(inspector).ToContainTextAsync("tool_name");
        await Expect(inspector).ToContainTextAsync("SYNTHETIC-CONTEXT-TOOL");
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
        await inspector.ScrollIntoViewIfNeededAsync();
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"storage-mcp-label-{width}.png") });

        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task File_size_label_applies_after_a_successful_metadata_read_and_not_on_failure(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("file-size-label", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/files?fileNameSearchFixture=load&fileSizeLabel=true", english);
        await page.Locator(".dashboard-scope-bar select").SelectOptionAsync("dashboard-test");
        var search = page.GetByLabel(Text("專案檔名", "Project file name"), new() { Exact = true });
        await search.FillAsync("LOAD-FILE-500");
        await search.PressAsync("Enter");
        var row = page.GetByRole(AriaRole.Region, new() { Name = Text("受管檔案清單", "Managed file list"), Exact = true }).Locator("tbody tr");
        await Expect(row).ToHaveCountAsync(1);
        await Expect(row).ToContainTextAsync("LOAD-FILE-500");
        await row.GetByRole(AriaRole.Button).PressAsync("Enter");
        var panel = page.GetByRole(AriaRole.Region, new()
        {
            Name = Text("受下載權限保護的大小與雜湊", "Download-protected size and hash"),
            Exact = true
        });
        var read = panel.GetByRole(AriaRole.Button, new() { Name = Text("查核下載授權並讀取", "Check download access and read"), Exact = true });
        var purpose = panel.GetByLabel(Text("查核用途（不要輸入秘密）", "Verification purpose (do not enter secrets)"), new() { Exact = true });
        await purpose.FillAsync("SYNTHETIC-SIZE-CHECK");
        await Expect(panel.Locator("dl")).ToHaveCountAsync(0);
        await read.PressAsync("Enter");
        await Expect(panel.GetByRole(AriaRole.Alert)).ToContainTextAsync(Text("大小與雜湊讀取未完成", "Could not read size and hash"));
        await Expect(panel.GetByRole(AriaRole.Alert)).Not.ToContainTextAsync("SYNTHETIC-CONTENT-METADATA-UNAVAILABLE");
        await Expect(panel.Locator("dl")).ToHaveCountAsync(0);
        await Expect(purpose).ToHaveValueAsync("SYNTHETIC-SIZE-CHECK");

        await Expect(read).ToBeEnabledAsync();
        await read.PressAsync("Enter");
        await Expect(panel.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        await Expect(panel.Locator("dt")).ToHaveTextAsync([Text("大小（位元組）", "Size (bytes)"), "SHA-256"]);
        await Expect(panel.Locator("dd")).ToHaveTextAsync(["4096", new string('a', 64)]);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
        await panel.ScrollIntoViewIfNeededAsync();
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"file-size-label-{width}.png") });

        string Text(string zh, string en) => english ? en : zh;
    }
}
