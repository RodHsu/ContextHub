using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false, false)]
    [InlineData(1440, 900, true, false)]
    [InlineData(375, 812, false, true)]
    [InlineData(1440, 900, true, true)]
    public async Task Source_configuration_edit_confirms_the_secret_contract_through_catalog_readback(
        int width, int height, bool english, bool provideFixtureValue)
    {
        var scenario = provideFixtureValue ? "provided" : "keep";
        await using var context = await _fixture.CreateContextAsync(new("source-edit-contract", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, $"/sources?sourceSecretContract={scenario}", english);
        var rows = page.Locator(".sources-list-scroll article");
        var source = rows.Filter(new() { HasText = "SYNTHETIC-CONFIG-ORIGINAL" });
        var panel = page.Locator("#source-config-panel");
        var name = panel.Locator("input").First;
        var secret = panel.Locator("textarea").Nth(1);
        var detail = page.Locator(".sources-split-layout .detail-panel");
        var strip = detail.Locator(".sources-detail-strip");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = Text("重新整理", "Refresh"), Exact = true });
        var changedName = "SYNTHETIC-CONFIG-UPDATED";

        await Expect(rows).ToHaveCountAsync(1);
        await source.GetByRole(AriaRole.Button, new() { Name = Text("編輯", "Edit"), Exact = true }).PressAsync("Enter");
        await Expect(name).ToHaveValueAsync("SYNTHETIC-CONFIG-ORIGINAL");
        await Expect(secret).ToHaveValueAsync(string.Empty);
        await Expect(strip.GetByText(provideFixtureValue ? Text("未設定機密", "No secret configured") : Text("已設定機密", "Secret configured"),
            new() { Exact = true })).ToBeVisibleAsync();

        await name.FillAsync(changedName);
        if (provideFixtureValue)
            await secret.FillAsync("""{"fixtureMarker":"not-a-credential"}""");
        else if (english)
            await secret.FillAsync("   ");
        await panel.GetByRole(AriaRole.Button, new() { Name = Text("儲存來源", "Save source"), Exact = true }).PressAsync("Enter");
        await VerifyCatalogAsync();
        await refresh.PressAsync("Enter");
        await VerifyCatalogAsync();
        await Expect(secret).ToHaveValueAsync(string.Empty);
        if (!provideFixtureValue)
            await Expect(name).ToHaveAttributeAsync("placeholder",
                Text("例如：本機儲存庫、執行日誌或 GitHub PR", "For example: Local repo, runtime logs, or GitHub PR"));

        async Task VerifyCatalogAsync()
        {
            await Expect(rows).ToHaveCountAsync(1);
            await Expect(source).ToHaveCountAsync(0);
            await Expect(rows.GetByRole(AriaRole.Button, new() { Name = changedName, Exact = true })).ToBeVisibleAsync();
            await Expect(detail.GetByText(changedName, new() { Exact = true }).First).ToBeVisibleAsync();
            await Expect(strip.GetByText(Text("已設定機密", "Secret configured"), new() { Exact = true })).ToBeVisibleAsync();
            await Expect(strip.GetByText(Text("停用", "Disabled"), new() { Exact = true })).ToBeVisibleAsync();
            await Expect(detail.Locator(".code-block").First).ToContainTextAsync("/isolated-dashboard-fixtures/source-contract");
        }

        string Text(string zh, string en) => english ? en : zh;
    }

    [Fact]
    public async Task Source_configuration_creation_keeps_the_existing_blank_input_contract()
    {
        await using var context = await _fixture.CreateContextAsync(new("source-create-contract", 375, 812));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/sources?sourceSecretContract=create", false);
        var panel = page.Locator("#source-config-panel");
        var rows = page.Locator(".sources-list-scroll article");
        await Expect(rows).ToHaveCountAsync(1);
        await panel.Locator("input").First.FillAsync("SYNTHETIC-NEW-LOCAL-DOCUMENTS");
        await panel.Locator("select").SelectOptionAsync("LocalDocs");
        await panel.GetByRole(AriaRole.Checkbox, new() { Name = "啟用此來源", Exact = true }).UncheckAsync();
        await panel.Locator("textarea").First.FillAsync("""{"rootPath":"/isolated-dashboard-fixtures/source-contract"}""");
        await Expect(panel.Locator("textarea").Nth(1)).ToHaveValueAsync(string.Empty);
        await panel.GetByRole(AriaRole.Button, new() { Name = "儲存來源", Exact = true }).PressAsync("Enter");

        await Expect(rows).ToHaveCountAsync(2);
        await Expect(rows.GetByRole(AriaRole.Button, new() { Name = "SYNTHETIC-CONFIG-ORIGINAL", Exact = true })).ToBeVisibleAsync();
        await Expect(rows.GetByRole(AriaRole.Button, new() { Name = "SYNTHETIC-NEW-LOCAL-DOCUMENTS", Exact = true })).ToBeVisibleAsync();
        var strip = page.Locator(".sources-detail-strip");
        await Expect(strip.GetByText("本機文件", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(strip.GetByText("未設定機密", new() { Exact = true })).ToBeVisibleAsync();
    }
}
