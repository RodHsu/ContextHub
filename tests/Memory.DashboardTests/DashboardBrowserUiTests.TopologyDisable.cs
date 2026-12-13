using System.Globalization;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    private const string TopologyDisableOwnerRoute = "/project-tree?topologyDisableFixture=owner";
    private const string TopologyDisableConflictRoute = "/project-tree?topologyDisableFixture=conflict";
    private const string TopologyDisableFixtureAuditId = "43a1263e-ab3a-40fa-9b3f-48b213c0cad8";

    [Fact]
    public async Task Project_topology_permissions_and_connectivity_search_should_follow_the_selected_language()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("topology-language", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, TopologyDisableOwnerRoute);

        await FindConnectivityAsync("搜尋功能", "Agent 連線與延遲觀測");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await FindConnectivityAsync("Search features", "Agent connectivity telemetry");

        await page.GotoAsync(new Uri(_fixture.BaseUri, TopologyDisableOwnerRoute + "&currentProjectRightsFixture=missing").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        await page.GetByRole(AriaRole.Region, new() { Name = "Project tree", Exact = true }).GetByRole(AriaRole.Button)
            .Filter(new() { Has = page.GetByText("dashboard-test", new() { Exact = true }) }).ClickAsync();
        await page.GetByText("Inheritance impact preview", new() { Exact = true }).ClickAsync();
        await page.GetByLabel("Permissions to check (comma-separated, up to 8)", new() { Exact = true }).FillAsync("read, write");
        await page.GetByRole(AriaRole.Button, new() { Name = "Read current permissions", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Current account project permissions", Exact = true })).ToBeVisibleAsync();
        await Expect(page.Locator("#project-topology-rights-status")).ToHaveTextAsync("Project permissions for the current account are ready.");
        var rights = page.GetByRole(AriaRole.Region, new() { Name = "Current account project permissions", Exact = true });
        await Expect(rights.GetByText("Allowed", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(rights.GetByText("Denied", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(rights.GetByText("Allowed at Project tier. 2 policy-derived and 1 explicit rule(s) were evaluated.", new() { Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Read inheritable relationships", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Combobox, new() { Name = "Parent project and dimension", Exact = true })).ToBeVisibleAsync();
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, "project-topology-permissions-en-390.png"), FullPage = true });

        async Task FindConnectivityAsync(string buttonLabel, string description)
        {
            await page.GetByRole(AriaRole.Button, new() { Name = buttonLabel, Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Searchbox).FillAsync("/connectivity");
            await Expect(page.Locator(".command-route[href='/connectivity'] .command-route-path")).ToHaveTextAsync(description);
            await page.Keyboard.PressAsync("Escape");
        }
    }

    [Fact]
    public async Task Project_Topology_Tree_Should_Find_And_Reveal_A_Child_On_A_Narrow_Viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("topology-tree-narrow", 320, 640));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/project-tree");

        var tree = page.GetByRole(AriaRole.Region, new() { Name = "專案樹", Exact = true });
        var childId = tree.GetByText("dashboard-test-secondary", new() { Exact = true });
        await tree.GetByRole(AriaRole.Button, new() { Name = "收合 Dashboard test", Exact = true }).ClickAsync();
        await Expect(childId).ToHaveCountAsync(0);

        var search = tree.GetByRole(AriaRole.Textbox, new() { Name = "搜尋專案" });
        await search.FillAsync("dashboard-test-secondary");
        await Expect(childId).ToBeVisibleAsync();
        await Expect(tree.GetByText("dashboard-test", new() { Exact = true })).ToBeVisibleAsync();
        await search.FillAsync(string.Empty);
        await Expect(childId).ToHaveCountAsync(0);

        var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "專案檢視" });
        await SelectTopologyDisableFixtureProjectAsync(page, inspector, "dashboard-test", "Dashboard test");
        await inspector.GetByRole(AriaRole.Button, new() { Name = "Dashboard test secondary dashboard-test-secondary" }).ClickAsync();
        await Expect(childId).ToBeVisibleAsync();
        await Expect(tree.GetByRole(AriaRole.Button).Filter(new()
        {
            Has = page.GetByText("dashboard-test-secondary", new() { Exact = true })
        })).ToBeFocusedAsync();
        await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = "Dashboard test secondary" })).ToBeVisibleAsync();
        Assert.True(await tree.EvaluateAsync<bool>("tree => tree.scrollWidth <= tree.clientWidth + 1"));
    }

    [Fact]
    public async Task Project_Topology_Disable_Should_Keep_The_Edge_Until_Explicit_Confirmation_And_Show_The_Receipt()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("project-topology-disable-owner", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, TopologyDisableOwnerRoute);

        var inspector = await OpenTopologyDisableInspectorAsync(page);
        var impact = inspector.GetByRole(AriaRole.Region, new() { Name = "停用影響範圍", Exact = true });
        var confirm = inspector.GetByRole(AriaRole.Button, new() { Name = "確認停用繼承", Exact = true });
        var cancel = inspector.GetByRole(AriaRole.Button, new() { Name = "取消停用", Exact = true });

        await Expect(confirm).ToHaveCountAsync(0);
        await SelectTopologyDisableFixtureEdgeAsync(inspector);
        await ReviewTopologyDisableImpactAsync(inspector);
        await Expect(impact).ToBeVisibleAsync();
        await Expect(impact).ToContainTextAsync("dashboard-test-secondary");
        await Expect(impact).ToContainTextAsync("dependency");
        await Expect(impact.GetByText("擁有者範圍", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(impact.GetByText("租戶合併範圍", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(impact.GetByText("預覽有效期限", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(impact.GetByText("稽核回執", new() { Exact = true })).ToHaveCountAsync(0);
        Assert.DoesNotContain("synthetic-topology-proof", await inspector.InnerHTMLAsync());

        await cancel.PressAsync("Space");
        await Expect(confirm).ToHaveCountAsync(0);
        await Expect(impact).ToHaveCountAsync(0);
        await SelectTopologyDisableFixtureEdgeAsync(inspector);
        await ReviewTopologyDisableImpactAsync(inspector);

        await SelectTopologyDisableFixtureProjectAsync(page, inspector, "dashboard-test-secondary", "Dashboard test secondary");
        await Expect(impact).ToHaveCountAsync(0);
        await Expect(confirm).ToHaveCountAsync(0);
        await SelectTopologyDisableFixtureProjectAsync(page, inspector, "dashboard-test", "Dashboard test");
        await inspector.GetByText("權限繼承影響預覽", new() { Exact = true }).ClickAsync();
        await SelectTopologyDisableFixtureEdgeAsync(inspector);
        await ReviewTopologyDisableImpactAsync(inspector);

        await confirm.PressAsync("Enter");
        await Expect(inspector.GetByText("稽核回執", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(inspector.GetByText(TopologyDisableFixtureAuditId, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(inspector.GetByRole(AriaRole.Status)).ToContainTextAsync("繼承關係清單已更新。");
        await Expect(inspector.GetByRole(AriaRole.Combobox, new() { Name = "父專案與維度", Exact = true })).ToHaveCountAsync(0);
        await Expect(confirm).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Project_Topology_Disable_Should_Discard_A_Conflict_And_Require_A_New_Review()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("project-topology-disable-conflict", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, TopologyDisableConflictRoute);

        var inspector = await OpenTopologyDisableInspectorAsync(page);
        var confirm = inspector.GetByRole(AriaRole.Button, new() { Name = "確認停用繼承", Exact = true });
        var receipt = inspector.GetByText("稽核回執", new() { Exact = true });
        await SelectTopologyDisableFixtureEdgeAsync(inspector);
        await ReviewTopologyDisableImpactAsync(inspector);
        await confirm.ClickAsync();

        await Expect(inspector.GetByRole(AriaRole.Status)).ToContainTextAsync("重新");
        await Expect(confirm).ToHaveCountAsync(0);
        await Expect(receipt).ToHaveCountAsync(0);
        await SelectTopologyDisableFixtureEdgeAsync(inspector);
        await ReviewTopologyDisableImpactAsync(inspector);
        await confirm.ClickAsync();

        await Expect(receipt).ToBeVisibleAsync();
        await Expect(inspector.GetByText(TopologyDisableFixtureAuditId, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(inspector.GetByRole(AriaRole.Combobox, new() { Name = "父專案與維度", Exact = true })).ToHaveCountAsync(0);
        await Expect(confirm).ToHaveCountAsync(0);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
    }

    [Fact]
    public async Task Project_Topology_Disable_Should_Remain_Unavailable_To_A_Member()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("project-topology-disable-member", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/account/authentication");
        await page.GotoAsync(new Uri(_fixture.BaseUri, TopologyDisableOwnerRoute).ToString());

        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "無權限", Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "確認停用繼承", Exact = true })).ToHaveCountAsync(0);
        Assert.Equal("/forbidden", new Uri(page.Url).AbsolutePath);
    }

    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Topology_preview_expiry_stays_in_utc_and_cancel_leaves_the_edge_available(int width, int height, bool english)
    {
        var timezone = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var expiry = new DateTimeOffset(2032, 1, 1, 0, 15, 21, TimeSpan.Zero);
        await using var context = await _fixture.CreateContextAsync(new("topology-utc-expiry", width, height), timezone);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, TopologyDisableOwnerRoute + "&topologyUtcPreview=true", english);
        var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = Text("專案檢視", "Project details"), Exact = true });
        var tree = page.GetByRole(AriaRole.Region, new() { Name = Text("專案樹", "Project tree"), Exact = true });
        await tree.GetByRole(AriaRole.Button).Filter(new()
        {
            Has = page.GetByText("dashboard-test", new() { Exact = true })
        }).PressAsync("Enter");
        await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = "Dashboard test", Exact = true })).ToBeVisibleAsync();
        await inspector.GetByText(Text("權限繼承影響預覽", "Inheritance impact preview"), new() { Exact = true }).PressAsync("Enter");
        await inspector.GetByRole(AriaRole.Button, new()
        {
            Name = Text("讀取可繼承關係", "Read inheritable relationships"),
            Exact = true
        }).PressAsync("Enter");
        var selector = inspector.GetByRole(AriaRole.Combobox, new() { Name = Text("父專案與維度", "Parent project and dimension"), Exact = true });
        await selector.SelectOptionAsync(new SelectOptionValue { Label = "dashboard-test-secondary · dependency" });
        var review = inspector.GetByRole(AriaRole.Button, new() { Name = Text("檢視完整停用影響", "Review full disable impact"), Exact = true });
        var impact = inspector.GetByRole(AriaRole.Region, new() { Name = Text("停用影響範圍", "Disable impact scope"), Exact = true });
        var cancel = impact.GetByRole(AriaRole.Button, new() { Name = Text("取消停用", "Cancel disable"), Exact = true });
        await review.PressAsync("Enter");
        var time = impact.GetByText(Text("預覽有效期限", "Preview expiration"), new() { Exact = true }).Locator("../dd/time");
        await Expect(time).ToHaveAttributeAsync("datetime", expiry.ToString("O", CultureInfo.InvariantCulture));
        await Expect(time).ToHaveTextAsync("2032/01/01 00:15:21 UTC");
        await Expect(impact).Not.ToContainTextAsync("synthetic-topology-proof");
        await time.ScrollIntoViewIfNeededAsync();
        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"topology-utc-expiry-{width}.png") });
        await cancel.PressAsync("Enter");
        await Expect(impact).ToHaveCountAsync(0);
        await Expect(selector.GetByRole(AriaRole.Option, new() { Name = "dashboard-test-secondary · dependency", Exact = true })).ToHaveCountAsync(1);
        await Expect(inspector.GetByText(Text("稽核回執", "Audit receipt"), new() { Exact = true })).ToHaveCountAsync(0);

        string Text(string zh, string en) => english ? en : zh;
    }

    private static async Task<ILocator> OpenTopologyDisableInspectorAsync(IPage page)
    {
        var inspector = page.GetByRole(AriaRole.Complementary, new() { Name = "專案檢視", Exact = true });
        await SelectTopologyDisableFixtureProjectAsync(page, inspector, "dashboard-test", "Dashboard test");
        await inspector.GetByText("權限繼承影響預覽", new() { Exact = true }).ClickAsync();
        return inspector;
    }

    private static async Task SelectTopologyDisableFixtureProjectAsync(IPage page, ILocator inspector, string projectId, string displayName)
    {
        var projects = page.GetByRole(AriaRole.Region, new() { Name = "專案樹", Exact = true });
        await projects.GetByRole(AriaRole.Button).Filter(new()
        {
            Has = page.GetByText(projectId, new() { Exact = true })
        }).ClickAsync();
        await Expect(inspector.GetByRole(AriaRole.Heading, new() { Name = displayName, Exact = true })).ToBeVisibleAsync();
    }

    private static async Task SelectTopologyDisableFixtureEdgeAsync(ILocator inspector)
    {
        await inspector.GetByRole(AriaRole.Button, new() { Name = "讀取可繼承關係", Exact = true }).ClickAsync();
        var selector = inspector.GetByRole(AriaRole.Combobox, new() { Name = "父專案與維度", Exact = true });
        await Expect(selector).ToBeVisibleAsync();
        await selector.SelectOptionAsync(new SelectOptionValue { Label = "dashboard-test-secondary · dependency" });
    }

    private static Task ReviewTopologyDisableImpactAsync(ILocator inspector)
        => inspector.GetByRole(AriaRole.Button, new() { Name = "檢視完整停用影響", Exact = true }).ClickAsync();
}
