using System.Text;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Fact]
    public async Task Canonical_Tag_Split_Should_Require_Separate_Confirmation_And_Recover_The_Exact_Receipt()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("canonical-tag-split-owner", 390, 844));
        var page = await context.NewPageAsync();
        const string proposal = "38d962cc-18cc-4f30-a5de-6e07ff7c7510";
        await LoginAndOpenAsync(page, "/project-information?projectId=dashboard-test&tagSplitFixture=owner");

        var registry = TagLifecycleRegistry(page);
        var split = page.GetByRole(AriaRole.Region, new() { Name = "標籤拆分", Exact = true });
        var confirm = split.GetByTestId("confirm-canonical-tag-split");
        var retry = split.GetByTestId("retry-canonical-tag-split");
        var status = split.GetByTestId("canonical-tag-split-status");

        await QueryTagLifecycleRegistryAsync(registry);
        await registry.GetByRole(AriaRole.Button, new() { Name = "將 Release documentation 帶入拆分來源", Exact = true }).PressAsync("Enter");
        await registry.GetByRole(AriaRole.Button, new() { Name = "將 Release evidence 帶入拆分目標", Exact = true }).ClickAsync();
        await split.GetByRole(AriaRole.Textbox, new() { Name = "候選資源 ID（每行一個）", Exact = true }).FillAsync("split-fixture-resource");
        await split.GetByTestId("prepare-canonical-tag-split").PressAsync("Enter");
        await Expect(split.GetByRole(AriaRole.Textbox, new() { Name = "拆分提案 ID", Exact = true })).ToHaveValueAsync(proposal);
        await Expect(confirm).ToHaveCountAsync(0);

        await split.GetByTestId("review-canonical-tag-split").PressAsync("Enter");
        await Expect(split.GetByText("受影響的來源綁定", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(split.GetByText("Release documentation · 7", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(split.GetByText("Release evidence · 4", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(split.GetByText("稽核回執", new() { Exact = true })).ToHaveCountAsync(0);
        await confirm.PressAsync("Enter");
        await Expect(status).ToContainTextAsync("尚未取得拆分回執");
        await Expect(confirm).ToHaveCountAsync(0);

        await retry.PressAsync("Space");
        await Expect(status).ToContainTextAsync(proposal);
        await Expect(split.GetByText("已搬移綁定", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(retry).ToHaveCountAsync(0);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));

        await page.GetByRole(AriaRole.Combobox, new() { Name = "選擇專案", Exact = true }).SelectOptionAsync("dashboard-test-secondary");
        await page.WaitForURLAsync("**/project-information?projectId=dashboard-test-secondary");
        await Expect(split.GetByText("稽核回執", new() { Exact = true })).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Canonical_Tag_Split_Should_Load_The_Maximum_Candidate_Set_Through_A_Background_File_Stream()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("canonical-tag-split-large", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/project-information?projectId=dashboard-test&tagSplitFixture=owner");

        var candidateIds = Enumerable.Range(0, 5000).Select(index => $"split-{new string('x', 60)}-{index:D4}");
        var bytes = Encoding.UTF8.GetBytes(string.Join('\n', candidateIds));
        Assert.True(bytes.Length > 256 * 1024);

        var registry = TagLifecycleRegistry(page);
        await QueryTagLifecycleRegistryAsync(registry);
        await registry.GetByRole(AriaRole.Button, new() { Name = "將 Release documentation 帶入拆分來源", Exact = true }).ClickAsync();
        var split = page.GetByRole(AriaRole.Region, new() { Name = "標籤拆分", Exact = true });
        var file = split.GetByTestId("split-candidate-file");
        var status = split.GetByTestId("canonical-tag-split-status");

        await file.SetInputFilesAsync(new FilePayload { Name = "candidates.txt", MimeType = "text/plain", Buffer = bytes });
        await Expect(status).ToContainTextAsync("5,000");
        await split.GetByTestId("prepare-canonical-tag-split").ClickAsync();
        await Expect(split.GetByRole(AriaRole.Textbox, new() { Name = "拆分提案 ID", Exact = true }))
            .ToHaveValueAsync("38d962cc-18cc-4f30-a5de-6e07ff7c7510");
    }
}
