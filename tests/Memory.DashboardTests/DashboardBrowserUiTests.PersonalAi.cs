using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(320)]
    [InlineData(1440)]
    public async Task Personal_ai_member_configures_schedule_reviews_and_restores(int width)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("personal-ai", width, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/account/authentication");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/account/personal-ai").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        page.SetDefaultTimeout(6000);
        ILocator Button(string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
        ILocator Field(string label) => page.GetByLabel(label, new() { Exact = true });
        var panel = page.Locator(".personal-ai");
        await Expect(Field("模型名稱")).ToBeVisibleAsync();
        await Expect(Button("儲存設定")).ToBeDisabledAsync();
        await Field("模型名稱").FillAsync("synthetic-model");
        var key = Field("API 金鑰");
        await Expect(key).ToHaveAttributeAsync("type", "password");
        await key.FillAsync("synthetic-value");
        await key.BlurAsync();
        await Button("測試連線").ClickAsync();
        await Expect(panel).ToContainTextAsync("連線已驗證");
        await Field("個人跨專案知識（shared）").CheckAsync();
        await panel.Locator("summary").First.ClickAsync();
        await Field("dashboard-test").CheckAsync();
        await Field("頻率").SelectOptionAsync("Weekly");
        await Button("預覽下三次").ClickAsync();
        await Expect(panel).ToContainTextAsync("請確認專案、日期、時區與用量上限。");
        await panel.Locator("input[type=checkbox][value='3']").CheckAsync();
        await Button("預覽下三次").ClickAsync();
        await Expect(panel).ToContainTextAsync("2030-01-02 03:00 +08:00");
        await Expect(panel).ToContainTextAsync("2030-01-09 03:00 +08:00");
        await Expect(panel).ToContainTextAsync("2030-01-16 03:00 +08:00");
        await Field("啟用平台排程（離線時仍會執行）").CheckAsync();
        await Field("我同意上述傳送範圍與治理模式").CheckAsync();
        await Button("儲存設定").ClickAsync();
        await Expect(key).ToHaveValueAsync("");
        await Expect(panel).Not.ToContainTextAsync("synthetic-value");
        Assert.True(await page.Locator("main").EvaluateAsync<bool>("el => el.scrollWidth <= el.clientWidth + 2"));

        await Button("立即執行").ClickAsync();
        await Button("執行報告與審核 · 待審核 3").ClickAsync();
        await Expect(panel).ToContainTextAsync("USD 0.02");
        await Expect(panel).ToContainTextAsync("連線測試");
        await Expect(panel).ToContainTextAsync("含預留費用 USD 0.04");
        await Expect(panel).ToContainTextAsync("已取消這次排程。");
        await panel.Locator("summary").Filter(new() { HasText = "Example" }).ClickAsync();
        await panel.Locator("summary").Filter(new() { HasText = "Review" }).ClickAsync();
        await panel.Locator("summary").Filter(new() { HasText = "Dispute" }).ClickAsync();
        await Expect(panel).ToContainTextAsync("個人跨專案知識僅供參考，無法在此套用。");
        await Expect(Button("核准")).ToHaveCountAsync(1);
        await Button("忽略").ClickAsync();
        await Expect(panel).ToContainTextAsync("已忽略");
        await Button("核准").ClickAsync();
        await Button("確認套用").ClickAsync();
        await Button("復原").ClickAsync();
        await Button("確認復原").ClickAsync();
        await Expect(panel).ToContainTextAsync("已復原");
        await Button("拒絕").ClickAsync();
        await Expect(panel).ToContainTextAsync("已拒絕");
        Assert.True(await page.Locator("main").EvaluateAsync<bool>("el => el.scrollWidth <= el.clientWidth + 2"));
        await Button("暫停排程").ClickAsync();
        await Expect(Button("暫停排程")).ToHaveCountAsync(0);
        await Expect(Button("立即執行")).ToBeVisibleAsync();
        await Button("恢復排程").ClickAsync();
        await Expect(Field("啟用平台排程（離線時仍會執行）")).ToBeCheckedAsync();
        await Field("我同意上述傳送範圍與治理模式").CheckAsync();
        await Button("儲存設定").ClickAsync();
        await Expect(Button("暫停排程")).ToBeVisibleAsync();
        await Button("撤銷金鑰").ClickAsync();
        await Button("確認撤銷").ClickAsync();
        await Expect(Button("撤銷金鑰")).ToHaveCountAsync(0);
    }
}
