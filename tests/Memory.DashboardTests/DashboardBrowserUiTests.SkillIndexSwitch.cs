using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Fact]
    public async Task Skill_Index_Switch_Should_Require_Confirmation_And_Read_Back_Rebuild_And_Rollback()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("skill-index-switch", 1366, 768));
        var page = await context.NewPageAsync();
        await OpenSkillIndexFixtureAsync(page, "success");

        var current = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "active-profile" });
        var previous = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "rollback-profile" });
        var rebuilt = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "skill-search-v1" });
        var rebuild = page.GetByRole(AriaRole.Button, new() { Name = "重建並啟用索引", Exact = true });
        var confirm = page.GetByRole(AriaRole.Button, new() { Name = "確認切換索引", Exact = true });
        var status = page.Locator("[data-skill-index-status]");

        await rebuild.ClickAsync();
        var preview = page.GetByRole(AriaRole.Region, new() { Name = "確認重建並啟用索引" });
        await Expect(preview).ToContainTextAsync("active-profile");
        await Expect(preview).ToContainTextAsync("skill-search-v1");
        await Expect(preview).ToContainTextAsync("skills:reindex");
        await Expect(current).ToContainTextAsync("Active");
        await Expect(rebuilt).ToHaveCountAsync(0);
        await preview.GetByRole(AriaRole.Button, new() { Name = "取消", Exact = true }).ClickAsync();
        await Expect(preview).ToHaveCountAsync(0);
        await Expect(rebuilt).ToHaveCountAsync(0);

        await rebuild.ClickAsync();
        await Expect(preview).ToContainTextAsync("active-profile");
        await confirm.ClickAsync();
        await Expect(status).ToContainTextAsync("已讀回啟用索引");
        await Expect(current).ToContainTextAsync("Retired");
        await Expect(rebuilt).ToContainTextAsync("Active");
        await page.GetByRole(AriaRole.Button, new() { Name = "關閉", Exact = true }).ClickAsync();

        await previous.GetByRole(AriaRole.Button, new() { Name = "回復此索引", Exact = true }).ClickAsync();
        var rollback = page.GetByRole(AriaRole.Region, new() { Name = "確認回復索引" });
        await Expect(rollback).ToContainTextAsync("skill-search-v1");
        await Expect(rollback).ToContainTextAsync("rollback-profile");
        var reason = rollback.GetByLabel("回復理由");
        await Expect(reason).ToHaveAttributeAsync("required", "");
        await reason.FillAsync("Synthetic rollback reason");
        await confirm.ClickAsync();
        await Expect(status).ToContainTextAsync("已讀回啟用索引");
        await Expect(previous).ToContainTextAsync("Active");
        await Expect(rebuilt).ToContainTextAsync("Retired");
    }

    [Theory]
    [InlineData("denied", "目前帳號無權執行這項索引操作。")]
    [InlineData("unknown", "目前無法確認索引狀態。")]
    [InlineData("stale", "啟用狀態或目標索引已變更。")]
    [InlineData("server-conflict", "啟用索引已變更。")]
    [InlineData("unavailable", "目前無法使用條件式索引切換。")]
    public async Task Skill_Index_Switch_Should_Report_Why_The_Change_Is_Not_Confirmed(string mode, string expectedMessage)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("skill-index-switch-outcomes", 390, 844));
        var page = await context.NewPageAsync();
        await OpenSkillIndexFixtureAsync(page, mode);

        await page.GetByRole(AriaRole.Button, new() { Name = "重建並啟用索引", Exact = true }).ClickAsync();
        var confirm = page.GetByRole(AriaRole.Button, new() { Name = "確認切換索引", Exact = true });
        await confirm.ClickAsync();
        var status = page.Locator("[data-skill-index-status]");
        await Expect(status).ToContainTextAsync(expectedMessage);
        await Expect(status).Not.ToContainTextAsync("已讀回啟用索引");
        await Expect(confirm).ToHaveCountAsync(0);
        var rebuilt = page.GetByRole(AriaRole.Row).Filter(new() { HasText = "skill-search-v1" });
        await Expect(rebuilt).ToHaveCountAsync(0);
        if (mode == "unknown")
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "重新整理", Exact = true }).ClickAsync();
            await Expect(rebuilt).ToContainTextAsync("Active");
        }
    }

    [Fact]
    public async Task Skill_Index_Switch_Should_Submit_An_Explicit_No_Active_Expectation()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("skill-index-switch-no-active", 1366, 768));
        var page = await context.NewPageAsync();
        await OpenSkillIndexFixtureAsync(page, "no-active");

        await page.GetByRole(AriaRole.Button, new() { Name = "重建並啟用索引", Exact = true }).ClickAsync();
        var preview = page.GetByRole(AriaRole.Region, new() { Name = "確認重建並啟用索引" });
        await Expect(preview).ToContainTextAsync("未啟用索引");
        await preview.GetByRole(AriaRole.Button, new() { Name = "確認切換索引", Exact = true }).ClickAsync();
        await Expect(page.Locator("[data-skill-index-status]")).ToContainTextAsync("已讀回啟用索引");
    }

    private async Task OpenSkillIndexFixtureAsync(IPage page, string mode)
    {
        await LoginAndOpenAsync(page, "/skills?skillLifecycleFixture=true");
        await page.GotoAsync(new Uri(_fixture.BaseUri, $"/skills?skillIndexFixture={mode}").ToString());
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
    }
}
