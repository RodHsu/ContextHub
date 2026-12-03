using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData("ContextHub", "沒有檢視目前範圍檔案用量的權限。", 1366, 768)]
    [InlineData("dashboard-usage-unavailable", "無法載入受管檔案用量，請刷新後再試。", 390, 844)]
    public async Task File_Usage_Should_Show_Current_Project_Metrics_Without_Reusing_Values_On_Zero_Or_Failure(
        string unavailableProject, string unavailableMessage, int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-usage", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/operations?fileUsageFixture=true");

        var project = page.Locator(".dashboard-scope-bar select");
        var panel = page.Locator("#managed-file-usage");
        var metrics = panel.Locator("[data-usage-metric]");
        var readyCount = panel.Locator("[data-usage-metric=readyObjectCount]");

        await project.SelectOptionAsync("dashboard-test");
        await Expect(readyCount).ToHaveTextAsync("6");
        await Expect(metrics).ToHaveCountAsync(11);
        await Expect(panel.Locator("[data-usage-metric=readyObjectPlaintextBytes]")).ToHaveTextAsync("8 KiB");
        await Expect(panel.Locator("[data-usage-metric=liveVersionCount]")).ToHaveTextAsync("9");
        await Expect(panel.Locator("[data-usage-metric=liveVersionLogicalBytes]")).ToHaveTextAsync("12 KiB");
        await Expect(panel.Locator("[data-usage-metric=activeUploadCount]")).ToHaveTextAsync("2");
        await Expect(panel.Locator("[data-usage-metric=activeUploadDeclaredBytes]")).ToHaveTextAsync("4 KiB");
        await Expect(panel.Locator("[data-usage-metric=activeUploadReceivedBytes]")).ToHaveTextAsync("2 KiB");
        await Expect(panel.Locator("[data-usage-metric=pendingPrimaryDeletionObjectCount]")).ToHaveTextAsync("3");
        await Expect(panel.Locator("[data-usage-metric=pendingPrimaryDeletionPlaintextBytes]")).ToHaveTextAsync("1.5 KiB");
        await Expect(panel.Locator("[data-usage-metric=primaryDeletedObjectCount]")).ToHaveTextAsync("4");
        await Expect(panel.Locator("[data-usage-metric=primaryDeletedPlaintextBytes]")).ToHaveTextAsync("3 KiB");

        await project.SelectOptionAsync("dashboard-test-secondary");
        await Expect(panel).ToContainTextAsync("正在載入受管檔案用量。");
        await Expect(readyCount).ToHaveCountAsync(0);
        await Expect(readyCount).ToHaveTextAsync("0");
        await Expect(metrics).ToHaveCountAsync(11);
        await Expect(panel.Locator("[data-usage-metric=readyObjectPlaintextBytes]")).ToHaveTextAsync("0 B");

        await project.SelectOptionAsync("dashboard-test");
        await Expect(readyCount).ToHaveTextAsync("6");
        await project.SelectOptionAsync(unavailableProject);
        await Expect(panel.GetByRole(AriaRole.Status)).ToContainTextAsync(unavailableMessage);
        await Expect(metrics).ToHaveCountAsync(0);
        await Expect(panel).Not.ToContainTextAsync("Synthetic usage");
    }
}
