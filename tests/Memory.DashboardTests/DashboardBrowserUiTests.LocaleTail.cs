using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Administrative_navigation_and_graph_refresh_use_human_labels_without_changing_codes(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("admin-locale-tail", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/security", english);
        var nav = page.Locator("main .domain-surface-nav");
        await AssertLocaleTailLinkAsync(nav, "/governance", Text("治理檢查", "Governance review"), Text("治理項目、涵蓋範圍與回執", "Findings, coverage, and receipts"));
        await AssertLocaleTailLinkAsync(nav, "/security", Text("安全管理", "Security administration"), Text("角色、授權與稽核", "Roles, grants, and audit"));

        await OpenLocaleTailPageAsync(page, "/operations", english);
        await AssertLocaleTailLinkAsync(page.Locator("#logical-storage"), "/secrets", Text("密鑰、租約與 MFA", "Secrets, leases, and MFA"));

        await OpenLocaleTailPageAsync(page, "/monitoring?graphRefreshDisplayFailure=true", english);
        var refresh = page.Locator(".cache-graph-section");
        await Expect(refresh.GetByRole(AriaRole.Heading, new() { Name = Text("圖譜刷新", "Graph refresh"), Exact = true })).ToBeVisibleAsync();
        await Expect(refresh.GetByText(Text("最近一次刷新嘗試的世代編號", "Latest attempted refresh generation"), new() { Exact = true })).ToBeVisibleAsync();
        await Expect(refresh.GetByText(Text("刷新模式", "Refresh mode"), new() { Exact = true })).ToBeVisibleAsync();
        var mode = refresh.GetByText(Text("增量刷新", "Incremental"), new() { Exact = true });
        await Expect(mode).ToHaveAttributeAsync("data-graph-refresh-mode", "incremental");
        await Expect(mode).ToBeVisibleAsync();
        var scope = refresh.GetByText(Text("全域", "Global"), new() { Exact = true });
        await Expect(scope).ToHaveAttributeAsync("data-graph-refresh-scope", "global");
        await Expect(scope).ToBeVisibleAsync();
        var failure = refresh.GetByText(Text("建立圖譜逾時", "Graph build timed out"), new() { Exact = true });
        await Expect(failure).ToHaveAttributeAsync("data-graph-refresh-error", "BuildTimeout");
        await Expect(failure).ToBeVisibleAsync();
        await CaptureNamedFieldsAsync(page, failure, "locale-tail-graph-mode", width);

        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Read_only_permission_tier_labels_preserve_codes_and_keep_risky_controls_disabled(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("rights-locale-tail", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/project-tree?currentProjectRightsFixture=missing", english);
        var tree = page.GetByRole(AriaRole.Region, new() { Name = Text("專案樹", "Project tree"), Exact = true });
        var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = Text("專案檢視", "Project details"), Exact = true });
        await tree.GetByRole(AriaRole.Button).Filter(new() { Has = page.GetByText("dashboard-test", new() { Exact = true }) }).PressAsync("Enter");
        await inspector.GetByText(Text("權限繼承影響預覽", "Inheritance impact preview"), new() { Exact = true }).PressAsync("Enter");
        var input = inspector.GetByLabel(Text("要查核的權限（逗號分隔，最多 8 個）", "Permissions to check (comma-separated, up to 8)"), new() { Exact = true });
        await input.FillAsync("read, write");
        await input.PressAsync("Enter");
        var rights = inspector.GetByRole(AriaRole.Region, new() { Name = Text("目前帳號的專案權限", "Current account project permissions"), Exact = true });
        await Expect(rights.Locator("[data-permission-tier=Project]")).ToHaveTextAsync(Text("允許 · 專案", "Allowed · Project"));
        await Expect(rights.Locator("[data-permission-tier=DefaultDeny]")).ToHaveTextAsync(Text("拒絕 · 預設拒絕", "Denied · Default deny"));
        await Expect(rights.GetByText(Text("在專案層級允許。已評估 2 條政策衍生規則及 1 條明確授權規則。",
            "Allowed at Project tier. 2 policy-derived and 1 explicit rule(s) were evaluated."), new() { Exact = true })).ToBeVisibleAsync();
        await Expect(rights.GetByText(Text("在預設拒絕層級拒絕，同層級以拒絕為優先。找不到適用的規則。",
            "Denied at DefaultDeny tier; deny wins within the selected tier. No applicable rule was found."), new() { Exact = true })).ToBeVisibleAsync();
        await Expect(inspector).Not.ToContainTextAsync("synthetic-policy-anchor-hidden");

        await OpenLocaleTailPageAsync(page, "/files?fileDownloadFixture=true", english);
        await page.Locator(".dashboard-scope-bar select").SelectOptionAsync("dashboard-test");
        await page.GetByRole(AriaRole.Button, new() { Name = "release-evidence.pdf", Exact = true }).PressAsync("Enter");
        await AssertResourceTierAsync();

        await OpenLocaleTailPageAsync(page, "/secrets?secretInitialVersionFixture=true", english);
        await page.GetByRole(AriaRole.Button, new() { Name = "browser-secret-first-version", Exact = true }).PressAsync("Enter");
        await AssertResourceTierAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = Text("開始揭露", "Start reveal"), Exact = true })).ToBeDisabledAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = Text("撤銷憑證", "Revoke credential"), Exact = true })).ToBeDisabledAsync();

        async Task AssertResourceTierAsync()
        {
            var tier = page.Locator(".rights-list [data-permission-tier=Resource]").First;
            await Expect(tier).ToContainTextAsync(Text("資源 ·", "Resource ·"));
            await Expect(tier).ToBeVisibleAsync();
        }

        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Skill_labels_use_the_selected_language_in_the_visible_form_and_accessible_name(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("skills-locale-tail", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/skills?skillCanonicalTagFixture=true", english);
        await page.GetByRole(AriaRole.Button, new() { Name = "Execution audit fixture skill", Exact = true }).PressAsync("Enter");
        var bindings = page.GetByRole(AriaRole.Region, new() { Name = Text("正式標籤綁定", "Canonical tag bindings"), Exact = true });
        await Expect(bindings).ToBeVisibleAsync();
        var project = bindings.GetByRole(AriaRole.Combobox, new() { Name = Text("正式標籤專案", "Canonical tag project"), Exact = true });
        await project.SelectOptionAsync("dashboard-test");
        await Expect(project).ToHaveValueAsync("dashboard-test");
        await Expect(bindings.GetByText(Text("此專案目前沒有此技能的有效標籤綁定。",
            "This skill has no active tag bindings in this project."), new() { Exact = true })).ToBeVisibleAsync();

        await OpenLocaleTailPageAsync(page, "/skills?skillImportFixture=true", english);
        var import = page.Locator("#skill-import-panel");
        var key = import.GetByRole(AriaRole.Textbox, new() { Name = Text("固定識別鍵", "Stable key"), Exact = true });
        await Expect(key).ToHaveAttributeAsync("name", "StableKey");
        await FillSkillImportFixtureAsync(import);
        await key.FillAsync("a");
        await import.GetByRole(AriaRole.Button, new() { Name = Text("預覽", "Preview"), Exact = true }).PressAsync("Enter");
        await Expect(import.GetByText(Text("請確認固定識別鍵的長度與格式。", "Check the stable key length and format."), new() { Exact = true })).ToBeVisibleAsync();
        await Expect(import.GetByRole(AriaRole.Button, new() { Name = Text("建立草稿", "Create draft"), Exact = true })).ToBeDisabledAsync();

        await OpenLocaleTailPageAsync(page, "/skills?skillPublicationFixture=true", english);
        await page.GetByText("Publication fixture ordinary", new() { Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = Text("準備發布", "Prepare to publish"), Exact = true }).PressAsync("Enter");
        var publication = page.Locator("#skill-publish-panel");
        await publication.GetByRole(AriaRole.Checkbox, new() { Name = Text("使用既有核准證據", "Use existing approval evidence"), Exact = true }).CheckAsync();
        var reference = publication.GetByRole(AriaRole.Textbox, new() { Name = Text("試行發布參照（選填）", "Canary reference (optional)"), Exact = true });
        await Expect(reference).ToHaveAttributeAsync("name", "canaryReference");
        await Expect(reference).ToBeVisibleAsync();
        await publication.GetByRole(AriaRole.Button, new() { Name = Text("取消", "Cancel"), Exact = true }).PressAsync("Enter");
        await Expect(publication).ToHaveCountAsync(0);

        string Text(string zh, string en) => english ? en : zh;
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Secret_inventory_denial_and_unavailability_keep_the_original_safety_boundaries(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("secrets-locale-tail", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/secrets?uiProfile=InventoryPermissions", english);
        var scope = page.GetByRole(AriaRole.Combobox, new() { Name = Text("專案範圍", "Project scope"), Exact = true });
        await scope.SelectOptionAsync("dashboard-test");
        await Expect(page.Locator(".domain-list-panel tbody tr")).ToHaveCountAsync(2);

        await scope.SelectOptionAsync("dashboard-test-restricted");
        var denied = page.Locator(".dashboard-async-state-permission");
        await Expect(denied.GetByText(Text("無法存取密鑰", "Secrets access denied"), new() { Exact = true })).ToBeVisibleAsync();
        await Expect(denied).ToContainTextAsync(Text("選擇已授權的專案", "Choose a project where you have Secrets access"));
        await Expect(denied.GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
        await Expect(page.Locator(".rights-list, .high-risk-operation, .domain-detail-panel")).ToHaveCountAsync(0);

        await scope.SelectOptionAsync("dashboard-test-unavailable");
        var error = page.Locator(".dashboard-async-state-error");
        await Expect(error.GetByText(Text("無法載入密鑰", "Could not load Secrets"), new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.Locator(".rights-list, .high-risk-operation, .domain-detail-panel")).ToHaveCountAsync(0);

        string Text(string zh, string en) => english ? en : zh;
    }

    private async Task OpenLocaleTailPageAsync(IPage page, string path, bool english)
    {
        await page.GotoAsync(new Uri(_fixture.BaseUri, path).ToString());
        await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive=true]")).ToBeVisibleAsync(new() { Timeout = 20_000 });
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
    }

    private static async Task AssertLocaleTailLinkAsync(ILocator container, string href, string label, string? purpose = null)
    {
        var link = container.GetByRole(AriaRole.Link, new() { Name = label, Exact = true });
        await Expect(link).ToHaveAttributeAsync("href", href);
        await Expect(link).ToBeVisibleAsync();
        if (purpose is not null) await Expect(link).ToHaveAttributeAsync("title", purpose);
    }
}
