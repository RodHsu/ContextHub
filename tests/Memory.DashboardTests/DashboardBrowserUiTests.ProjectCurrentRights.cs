using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(1366, 768, "missing")]
    [InlineData(390, 844, "forbidden")]
    public async Task Project_Current_Rights_Should_Read_Before_Edges_And_Clear_On_Project_Change(int width, int height, string mode)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("project-current-rights", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/files?fileDownloadFixture=true");
        await page.GotoAsync(new Uri(_fixture.BaseUri, $"/project-tree?currentProjectRightsFixture={mode}").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

        var projects = page.GetByRole(AriaRole.Region, new() { Name = "專案樹", Exact = true });
        var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "專案檢視", Exact = true });
        var summary = inspector.GetByText("權限繼承影響預覽", new() { Exact = true });
        var input = inspector.GetByLabel("要查核的權限（逗號分隔，最多 8 個）", new() { Exact = true });
        var read = inspector.GetByRole(AriaRole.Button, new() { Name = "讀取目前權限", Exact = true });
        var edgeSelector = inspector.GetByLabel("父專案與維度", new() { Exact = true });
        var result = inspector.GetByRole(AriaRole.Region, new() { Name = "目前帳號的專案權限", Exact = true });

        await SelectProjectAsync("dashboard-test", "Dashboard test");
        await summary.ClickAsync();
        await Expect(input).ToHaveValueAsync("read");
        await Expect(read).ToBeEnabledAsync();
        await Expect(edgeSelector).ToHaveCountAsync(0);
        await Expect(result).ToHaveCountAsync(0);

        await input.FillAsync("read, write");
        await input.PressAsync("Enter");
        await Expect(result).ToBeVisibleAsync();
        await Expect(result.GetByText("read", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(result.GetByText("允許 · Project", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(result.GetByText("在 Project 層級允許。已評估 2 條政策衍生規則及 1 條明確授權規則。", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(result.GetByText("write", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(result.GetByText("拒絕 · DefaultDeny", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(result.GetByText("在 DefaultDeny 層級拒絕，同層級以拒絕為優先。找不到適用的規則。", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(result.GetByText("拓樸修訂 41 · 政策修訂 57 · 授權修訂 69 · 標籤修訂 83", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(inspector).Not.ToContainTextAsync("synthetic-policy-anchor-hidden");
        await Expect(edgeSelector).ToHaveCountAsync(0);

        await SelectProjectAsync("dashboard-test-secondary", "Dashboard test secondary");
        await Expect(result).ToHaveCountAsync(0);
        await summary.ClickAsync();
        await Expect(input).ToHaveValueAsync("read");
        await read.ClickAsync();
        await Expect(inspector.GetByRole(AriaRole.Status).GetByText("目前無法讀取專案權限。", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(result).ToHaveCountAsync(0);

        async Task SelectProjectAsync(string projectId, string heading)
        {
            await projects.GetByRole(AriaRole.Button).Filter(new()
            {
                Has = page.GetByText(projectId, new() { Exact = true })
            }).ClickAsync();
            await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = heading, Exact = true })).ToBeVisibleAsync();
        }
    }
}
