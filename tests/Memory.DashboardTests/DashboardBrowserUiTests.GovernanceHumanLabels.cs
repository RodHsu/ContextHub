using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Governance_finding_list_and_detail_show_human_labels_without_changing_the_original_code(int width, int height, bool english)
    {
        const string original = "ReplacementChainCandidate";
        var translated = english ? "Replacement chain candidate" : "取代關係鏈候選";
        await using var context = await _fixture.CreateContextAsync(new("governance-finding-label", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/governance?domainLoad=governance&governanceFindingTypeLabels=true", english);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");

        var button = page.GetByRole(AriaRole.Button, new() { NameRegex = new("^LOAD-FINDING-002") });
        var row = button.Locator("xpath=ancestor::article[1]");
        await Expect(row.Locator(".stack-item-copy")).ToHaveTextAsync(translated);
        await button.PressAsync("Enter");
        var detail = page.GetByRole(AriaRole.Region, new() { Name = english ? "Finding details" : "治理細節", Exact = true });
        await Expect(detail.Locator(".badge-strip")).ToContainTextAsync(translated);
        await Expect(detail.Locator(".badge-strip")).Not.ToContainTextAsync(original);
        await Expect(detail.Locator(".code-block").Last).ToHaveTextAsync("""{"fixtureMachineType":"ReplacementChainCandidate"}""");
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Security_governance_audit_outcomes_are_human_labels_but_keep_raw_codes(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("security-governance-audit-labels", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/security?securityGovernanceAuditLabels=true", english);
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        var audit = page.GetByRole(AriaRole.Region, new() { Name = english ? "Security audit" : "安全稽核", Exact = true });
        await CheckAsync("FINDING", "GovernanceFindingGovernanceUpdated", "Deferred", english ? "Deferred" : "已延後");
        await CheckAsync("INSIGHT", "ConversationInsightGovernanceUpdated", "HostBlocked", english ? "Blocked by host" : "主機阻擋");
        await CheckAsync("ITEM", "GovernanceBatchItemProcessed", "NoOp", english ? "No change" : "未變更");
        await CheckAsync("BATCH", "GovernanceBatchExecutionCompleted", "DurationLimit", english ? "Time limit reached" : "已達執行時間上限");
        await CheckAsync("ADJUDICATION", "ConversationInsightGovernanceUpdated", "ResolvedWithoutDelete", english ? "Resolved without deleting data" : "已結案，未刪除資料");
        await CheckAsync("RETENTION", "GovernanceBatchItemProcessed", "MaturedHardDelete", english ? "Permanently deleted after retention period" : "保留期已滿並永久刪除");

        async Task CheckAsync(string suffix, string eventType, string raw, string label)
        {
            var row = audit.Locator("tbody tr").Filter(new() { HasText = $"SYNTHETIC-AUDIT-{suffix}" });
            await Expect(row).ToHaveCountAsync(1);
            await Expect(row.Locator("td").Nth(1)).ToHaveAttributeAsync("title", eventType);
            var outcome = row.Locator("td").Nth(2);
            await Expect(outcome).ToHaveAttributeAsync("title", raw);
            await Expect(outcome).ToHaveTextAsync(label);
        }
    }
}
