using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Governance_shows_existing_finding_times_without_running_analysis(int width, int height, bool english)
    {
        var timezone = NamedFieldsZone(english);
        await using var context = await _fixture.CreateContextAsync(new("governance-named-dates", width, height), timezone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/governance?domainLoad=governance&governanceNamedDates=true", english);

        var detail = page.GetByRole(AriaRole.Region, new() { Name = Text("治理細節", "Finding details"), Exact = true });
        var finding = page.Locator(".review-item-button").Filter(new() { HasText = "LOAD-FINDING-002" });
        await VerifyAsync();
        await ReloadNamedFieldsAsync(page, english);
        await VerifyAsync();
        await CaptureNamedFieldsAsync(page, detail, "governance", width);

        async Task VerifyAsync()
        {
            await finding.PressAsync("Enter");
            await Expect(finding).ToHaveAttributeAsync("aria-current", "true");
            await Expect(detail.Locator("dd").First).ToContainTextAsync("LOAD-FINDING-002");
            await AssertFixtureTimeAsync(TimeForTerm(detail, Text("建立時間", "Created")), NamedFieldsUtc.AddMinutes(-2), timezone);
            await AssertFixtureTimeAsync(TimeForTerm(detail, Text("最近更新", "Last updated")), NamedFieldsUtc.AddMinutes(3), timezone);
        }

        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Project_information_reads_a_stored_future_eligibility_date_without_changing_lifecycle(int width, int height, bool english)
    {
        var timezone = NamedFieldsZone(english);
        var day = DateOnly.FromDateTime(DateTimeOffset.UtcNow.UtcDateTime).AddDays(-1);
        var archivedAt = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 5, 13, TimeSpan.Zero);
        var date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var context = await _fixture.CreateContextAsync(new("project-lifecycle-named-dates", width, height), timezone);
        var page = await context.NewPageAsync();
        const string archivedRoute = "/project-information?projectId=project-load-001";
        const string optedInRoute = archivedRoute + "&includeInactive=true";
        var fixtureQuery = $"&domainLoad=projects&projectLifecycleNamedDate={date}";
        var archiveUrl = new Uri(_fixture.BaseUri, optedInRoute).ToString();
        await OpenInventoryLoadAsync(page, archivedRoute + fixtureQuery, english);
        var project = page.GetByRole(AriaRole.Combobox, new() { Name = Text("選擇專案", "Select project"), Exact = true });
        var showInactive = page.GetByRole(AriaRole.Checkbox,
            new() { Name = Text("顯示已隱藏或封存項目", "Show hidden and archived projects"), Exact = true });
        var status = page.Locator(".lifecycle-inspector .lifecycle-status");
        var eligibility = page.Locator(".lifecycle-inspector .lifecycle-rule small");
        var archivedOption = project.Locator("option[value=project-load-001]");

        await VerifyNotArchivedAsync();
        await Expect(archivedOption).ToHaveCountAsync(0);
        await Expect(showInactive).Not.ToBeCheckedAsync();
        await showInactive.CheckAsync();
        await Expect(archivedOption).ToHaveCountAsync(1);
        await project.SelectOptionAsync("project-load-001");
        await page.WaitForURLAsync(archiveUrl);

        // Replace only the test fixture inputs stripped by normal navigation. The real route and opt-in were just verified.
        await page.GotoAsync(new Uri(_fixture.BaseUri, optedInRoute + fixtureQuery).ToString());
        await VerifyArchivedAsync();
        await ReloadNamedFieldsAsync(page, english);
        await VerifyArchivedAsync();
        await CaptureNamedFieldsAsync(page, eligibility, "project-lifecycle", width);

        await showInactive.UncheckAsync();
        await page.WaitForURLAsync(new Uri(_fixture.BaseUri, "/project-information").ToString());
        await ReloadNamedFieldsAsync(page, english);
        await Expect(showInactive).Not.ToBeCheckedAsync();
        await Expect(eligibility).ToHaveTextAsync(Text("尚未封存", "Not archived"));
        await Expect(eligibility.Locator("time")).ToHaveCountAsync(0);

        // A project never returned by the directory must resolve to an existing visible project, not be read directly.
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/project-information?projectId=outside-directory" + fixtureQuery).ToString());
        await VerifyNotArchivedAsync();
        await Expect(archivedOption).ToHaveCountAsync(0);

        async Task VerifyNotArchivedAsync()
        {
            await Expect(project).ToHaveValueAsync("project-load-002");
            await Expect(eligibility).ToHaveTextAsync(Text("尚未封存", "Not archived"));
            await Expect(eligibility.Locator("time")).ToHaveCountAsync(0);
        }

        async Task VerifyArchivedAsync()
        {
            await Expect(showInactive).ToBeCheckedAsync();
            await Expect(project).ToHaveValueAsync("project-load-001");
            await Expect(status).ToHaveTextAsync(Text("已封存", "Archived"));
            await Expect(eligibility).ToContainTextAsync(Text("符合資格時間", "Eligible from"));
            await AssertFixtureTimeAsync(eligibility.Locator("time"), archivedAt.AddDays(7), timezone);
            await AssertFixtureTimeAsync(TimeForTerm(page.Locator(".project-facts"), Text("最後更新", "Last updated")), archivedAt, timezone);
        }

        string Text(string zh, string en) => english ? en : zh;
    }

    [Fact]
    public async Task Project_information_does_not_reuse_inactive_directory_if_active_read_fails()
    {
        var day = DateOnly.FromDateTime(DateTimeOffset.UtcNow.UtcDateTime).AddDays(-1);
        var date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var context = await _fixture.CreateContextAsync(new("project-lifecycle-filter-recovery", 375, 812));
        var page = await context.NewPageAsync();
        const string route = "/project-information?projectId=project-load-001&includeInactive=true";
        await OpenInventoryLoadAsync(page, route + $"&domainLoad=projects&projectLifecycleNamedDate={date}&projectLifecycleInactiveListFailure=true", false);
        var picker = page.GetByRole(AriaRole.Combobox, new() { Name = "選擇專案", Exact = true });
        var showInactive = page.GetByRole(AriaRole.Checkbox, new() { Name = "顯示已隱藏或封存項目", Exact = true });
        var editor = page.Locator(".project-editor");
        var eligibility = page.Locator(".lifecycle-inspector .lifecycle-rule small");
        var reload = page.GetByRole(AriaRole.Button, new() { Name = "重新載入", Exact = true });

        await Expect(picker).ToHaveValueAsync("project-load-001");
        await Expect(editor.Locator("textarea")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^LOAD-PROJECT-DETAIL-001"));
        await Expect(eligibility.Locator("time")).ToBeVisibleAsync();
        await showInactive.UncheckAsync();
        await page.WaitForURLAsync(new Uri(_fixture.BaseUri, "/project-information").ToString());
        // Reopen the same opt-out route with only test switches to simulate a failure of its new active directory.
        var optOutFixture = $"/project-information?domainLoad=projects&projectLifecycleNamedDate={date}&projectLifecycleInactiveListFailure=true";
        await page.GotoAsync(new Uri(_fixture.BaseUri, optOutFixture).ToString());
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        var urlBefore = page.Url;

        await Expect(editor.GetByRole(AriaRole.Status)).ToHaveTextAsync("無法確認專案操作結果，請重新載入查核。");
        await Expect(picker).ToHaveValueAsync(string.Empty);
        await Expect(picker.Locator("option")).ToHaveCountAsync(1);
        await Expect(showInactive).Not.ToBeCheckedAsync();
        await Expect(editor.Locator("textarea")).ToHaveValueAsync(string.Empty);
        await Expect(eligibility.Locator("time")).ToHaveCountAsync(0);
        await Expect(page.Locator(".tag-quality-panel").GetByRole(AriaRole.Status)).ToHaveTextAsync("請先選擇專案。");
        Assert.Equal(urlBefore, page.Url);

        await page.ReloadAsync();
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();
        await Expect(editor.GetByRole(AriaRole.Status)).ToHaveTextAsync("無法確認專案操作結果，請重新載入查核。");
        await Expect(showInactive).Not.ToBeCheckedAsync();
        await Expect(picker).ToHaveValueAsync(string.Empty);
        await reload.PressAsync("Enter");
        await Expect(picker).ToHaveValueAsync("project-load-002");
        await Expect(editor.Locator("textarea")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^LOAD-PROJECT-DETAIL-002"));
        await Expect(eligibility).ToHaveTextAsync("尚未封存");
        await Expect(eligibility.Locator("time")).ToHaveCountAsync(0);
        await Expect(showInactive).Not.ToBeCheckedAsync();
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Security_shows_tenant_and_audit_instants_without_rendering_event_details(int width, int height, bool english)
    {
        var timezone = NamedFieldsZone(english);
        await using var context = await _fixture.CreateContextAsync(new("security-named-dates", width, height), timezone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/security?securityNamedDates=true", english);
        var tenants = page.GetByRole(AriaRole.Region, new() { Name = Text("租戶", "Tenants"), Exact = true });
        var tenant = tenants.GetByRole(AriaRole.Button, new() { Name = "context-team", Exact = true });
        var audit = page.GetByRole(AriaRole.Region, new() { Name = Text("安全稽核", "Security audit"), Exact = true });
        var row = audit.Locator("tbody tr").Filter(new() { HasText = "Synthetic audit browser" });

        await VerifyAsync();
        await ReloadNamedFieldsAsync(page, english);
        await VerifyAsync();
        await CaptureNamedFieldsAsync(page, audit, "security", width);

        async Task VerifyAsync()
        {
            await Expect(tenants.GetByRole(AriaRole.Columnheader, new() { Name = Text("更新時間", "Updated"), Exact = true })).ToBeVisibleAsync();
            await Expect(tenant).ToHaveAttributeAsync("aria-current", "true");
            await AssertFixtureTimeAsync(tenant.Locator("xpath=ancestor::tr[1]").Locator("time"), NamedFieldsUtc.AddMinutes(5), timezone);
            await Expect(audit.GetByRole(AriaRole.Columnheader, new() { Name = Text("時間", "Time"), Exact = true })).ToBeVisibleAsync();
            await AssertFixtureTimeAsync(row.Locator("time"), NamedFieldsUtc.AddMinutes(-4), timezone);
            var eventLabel = row.GetByRole(AriaRole.Cell, new() { Name = Text("已更新租戶帳戶", "Tenant account updated"), Exact = true });
            await Expect(eventLabel).ToHaveAttributeAsync("title", "TenantUserCreated");
            await Expect(row.GetByRole(AriaRole.Cell, new() { Name = Text("已更新", "Updated"), Exact = true })).ToHaveAttributeAsync("title", "Updated");
            await Expect(row.GetByRole(AriaRole.Cell, new() { Name = "203.0.113.42", Exact = true })).ToBeVisibleAsync();
            Assert.DoesNotContain("SYNTHETIC-AUDIT-DETAIL-NOT-IN-TABLE", await audit.InnerHTMLAsync());
        }

        string Text(string zh, string en) => english ? en : zh;
    }
}
