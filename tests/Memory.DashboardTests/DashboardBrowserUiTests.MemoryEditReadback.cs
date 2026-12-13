using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Adopted_memory_edit_reads_the_same_committed_document_after_a_detail_failure(int width, int height, bool english)
    {
        const string route = "/memories?memoryEditReadback=true";
        const string original = "Original synthetic memory body before the conflict.";
        const string comparison = "Newer synthetic comparison body from another edit.";
        const string draft = "Preserved draft that must be read back after the confirmed write.";
        await using var context = await _fixture.CreateContextAsync(new("memory-edit-readback", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, route, english);
        var row = page.GetByRole(AriaRole.Button, new() { Name = "MEMORY-READBACK-FIXTURE", Exact = true });
        await row.ClickAsync();
        var detail = page.Locator(".memory-detail-body");
        var body = detail.Locator(".memory-detail-content-block");
        var version = detail.GetByText(english ? "Version" : "版本", new() { Exact = true }).Locator("xpath=following-sibling::dd[1]");
        await Expect(version).ToHaveTextAsync("4");
        await Expect(body).ToHaveTextAsync(original);
        await Expect(detail.GetByText("dashboard-test", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(detail.GetByText("memory-readback-fixture", new() { Exact = true })).ToBeVisibleAsync();

        await page.GetByTestId("memory-edit-open").ClickAsync();
        var content = page.GetByTestId("memory-edit-content");
        var submit = page.GetByTestId("memory-edit-submit");
        var receipt = page.GetByTestId("memory-edit-status");
        await content.FillAsync(draft);
        await submit.ClickAsync();
        await Expect(receipt).ToContainTextAsync(english ? "Your draft is still available" : "草稿已保留");
        await Expect(submit).ToBeDisabledAsync();
        await Expect(content).ToHaveValueAsync(draft);
        await page.GetByTestId("memory-edit-reload").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = english ? "Reloaded memory" : "重新讀取的記憶" })).ToContainTextAsync(comparison);
        await Expect(submit).ToBeDisabledAsync();
        await page.GetByTestId("memory-edit-adopt").ClickAsync();
        await Expect(content).ToHaveValueAsync(draft);
        await Expect(submit).ToBeEnabledAsync();
        await submit.ClickAsync();

        var editConfirmed = english ? "Edit confirmed. Committed version 6." : "已確認編輯回執，提交版本 6。";
        await Expect(receipt).ToHaveTextAsync(editConfirmed);
        await Expect(submit).ToHaveCountAsync(0);
        await Expect(version).ToHaveTextAsync("4");
        await Expect(body).ToHaveTextAsync(original);
        var pending = page.GetByTestId("memory-edit-readback-status");
        await Expect(pending).ToHaveTextAsync(english
            ? "The edit is saved, but the displayed details could not be refreshed. Read again without saving."
            : "編輯已儲存，但尚未更新畫面中的內容。可以重新讀取，不必再儲存。");
        var retry = page.GetByRole(AriaRole.Button, new() { Name = english ? "Read saved memory details" : "重新讀取已儲存的記憶", Exact = true });
        await retry.FocusAsync();
        await Expect(retry).ToBeFocusedAsync();
        await retry.PressAsync("Enter");

        await Expect(pending).ToHaveCountAsync(0);
        await Expect(version).ToHaveTextAsync("6");
        await Expect(body).ToHaveTextAsync(draft);
        await Expect(detail.GetByText("dashboard-test", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(detail.GetByText("memory-readback-fixture", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(receipt).ToHaveTextAsync(editConfirmed);
        await Expect(submit).ToHaveCountAsync(0);
    }
}
