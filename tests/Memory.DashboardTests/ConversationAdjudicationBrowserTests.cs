using System.Text.RegularExpressions;
using Memory.Application;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Governance_adjudication_localizes_preview_and_exact_recovered_receipt(int width, int height, bool english)
    {
        const string route = "/governance?adjudicationLabelRecovery=true", project = "dashboard-test";
        const string title = "SYNTHETIC-ADJUDICATION-RECONCILE";
        const string outcome = "ResolvedWithoutDelete";
        await using var context = await _fixture.CreateContextAsync(new("adjudication-language", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/operations?fileUsageFixture=true");
        if (english)
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", "en");
        }
        await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();

        var panel = page.GetByRole(AriaRole.Region, new() { Name = Text("人工裁決", "Manual adjudication"), Exact = true });
        await Button("載入可裁決專案", "Load eligible projects").PressAsync("Enter");
        await panel.GetByRole(AriaRole.Combobox, new() { Name = Text("專案", "Project"), Exact = true }).SelectOptionAsync(project);
        var preview = Button("預覽裁決清單", "Preview adjudication queue");
        var selection = panel.GetByRole(AriaRole.Button, new() { Name = title, Exact = true });
        var receipt = panel.Locator(".adjudication-receipt");
        await Expect(receipt).ToHaveAttributeAsync("role", "status");
        await Expect(receipt).ToBeEmptyAsync();

        await preview.PressAsync("Enter");
        await Expect(selection).ToBeVisibleAsync();
        await Expect(panel.GetByText(Text("已有未刪除的處置證據", "Evidence of resolution without deletion"), new() { Exact = true })).ToBeVisibleAsync();
        await preview.PressAsync("Enter");
        await Expect(panel).ToContainTextAsync(Text("無法核對裁決預覽，請重新讀取。", "The preview could not be verified. Reload it and try again."));
        await Expect(panel).Not.ToContainTextAsync("SYNTHETIC-PREVIEW-PRIVATE-DETAIL");
        await Expect(selection).ToHaveCountAsync(0);
        await CaptureAsync("preview-rejected");

        await preview.PressAsync("Enter");
        await selection.PressAsync("Enter");
        await panel.GetByRole(AriaRole.Combobox, new() { Name = Text("裁決動作", "Decision"), Exact = true })
            .SelectOptionAsync(nameof(ConversationAdjudicationAction.Reconcile));
        await panel.GetByLabel(Text("稽核關聯 ID", "Audit correlation ID")).FillAsync("synthetic-audit");
        await panel.GetByLabel(Text("裁決理由", "Reason for the decision")).FillAsync("Synthetic receipt test only.");
        await Button("確認裁決", "Confirm decision").PressAsync("Enter");
        var lookup = Button("查詢裁決回執", "Look up adjudication receipt");
        await Expect(lookup).ToBeVisibleAsync();
        await Expect(receipt).ToBeEmptyAsync();

        await lookup.PressAsync("Enter");
        await Expect(panel).ToContainTextAsync(Text("無法核對裁決回執。", "The adjudication receipt could not be verified."));
        await Expect(receipt).ToBeEmptyAsync();
        await Expect(Button("重送同一裁決請求", "Retry the same adjudication request")).ToHaveCountAsync(0);

        await lookup.PressAsync("Enter");
        await Expect(receipt).ToContainTextAsync(Text("已結案，未刪除資料", "Resolved without deleting data"));
        await Expect(receipt).Not.ToContainTextAsync(outcome);
        await Expect(lookup).ToHaveCountAsync(0);
        await Expect(receipt.Locator("code")).ToHaveTextAsync(new Regex(
            @"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$"));
        await CaptureAsync("receipt-verified");

        ILocator Button(string zh, string en)
            => panel.GetByRole(AriaRole.Button, new() { Name = Text(zh, en), Exact = true });

        async Task CaptureAsync(string scene)
        {
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
            await panel.ScreenshotAsync(new()
            {
                Path = Path.Combine(_fixture.ArtifactDirectory, $"governance-adjudication-{scene}-{width}-{Text("zh-Hant", "en")}.png")
            });
        }

        string Text(string zh, string en) => english ? en : zh;
    }
}
