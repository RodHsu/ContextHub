using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Playwright;
using Xunit.Abstractions;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests : IClassFixture<DashboardBrowserFixture>
{
    private static readonly DashboardTheme[] Themes =
    [
        DashboardTheme.Dark,
        DashboardTheme.Light,
        DashboardTheme.Black
    ];

    private static readonly DashboardViewport[] Viewports =
    [
        new("1080p", 1920, 1080),
        new("wide-2k", 2560, 1440),
        new("desktop", 1366, 768),
        new("tab-s7-landscape", 1280, 800),
        new("compact-browser", 1024, 768),
        new("tab-s7-portrait", 800, 1280),
        new("mobile", 390, 844)
    ];

    private static readonly DashboardViewport[] RwdBaselineViewports =
    [
        new("1080p", 1920, 1080),
        new("desktop", 1366, 768),
        new("compact-browser", 1024, 768),
        new("tab-s7-portrait", 800, 1280),
        new("tab-s7-landscape", 1280, 800),
        new("mobile", 390, 844)
    ];

    private static readonly DashboardViewport[] ThemeSmokeViewports =
    [
        new("desktop", 1366, 768),
        new("tab-s7-portrait", 800, 1280),
        new("mobile", 390, 844)
    ];

    private static readonly DashboardRouteSpec[] Routes =
    [
        new("overview", "/", "工作總覽", [".operations-desk-summary", ".operations-desk-workspace", ".overview-work-panel", ".overview-release-strip"], [".page-header", ".operations-desk-summary", ".operations-desk-workspace", ".overview-release-strip"], [".content"]),
        new("operations", "/operations", "營運中心", [".dashboard-scope-bar", ".operations-authority-grid", ".operations-path-grid", ".operations-projection-table", ".high-risk-operation"], [".page-header", ".dashboard-scope-bar", ".operations-authority-grid", ".operations-path-grid"], [".content", ".table-scroll-shell"]),
        new("runtime", "/runtime", "執行參數", [".runtime-page-stack", ".runtime-main-panel", ".runtime-parameters-panel"], [".page-header", ".runtime-main-panel", ".runtime-parameters-panel"], [".content", ".runtime-page-stack"]),
        new("monitoring", "/monitoring", "狀態監控", [".monitoring-page-stack", ".monitoring-top-grid", ".monitoring-context-savings-panel", ".monitoring-telemetry-grid"], [".page-header", ".monitoring-top-grid", ".monitoring-context-savings-panel", ".monitoring-telemetry-grid"], [".content", ".monitoring-page-stack"]),
        new("memories", "/memories", "記憶資料", [".page-actions-secondary .info-popover", ".filter-panel", ".split-layout"], [".page-header", ".filter-panel", ".split-layout"], [".content", ".split-layout"]),
        new("files", "/files", "受管檔案", [".domain-surface-nav", ".domain-summary-grid", ".domain-workspace-grid", ".high-risk-operation"], [".page-header", ".domain-surface-nav", ".domain-summary-grid", ".domain-workspace-grid"], [".content", ".table-scroll-shell"]),
        new("graph", "/graph", "記憶圖譜", [".graph-workspace", ".graph-filter-panel", ".graph-scroll-shell"], [".page-header", ".graph-workspace"], [".content", ".graph-detail-panel"]),
        new("project-information", "/project-information", "專案工作區", [".project-studio", ".project-identity", ".project-editor", ".lifecycle-inspector"], [".page-header", ".project-identity", ".project-editor", ".lifecycle-inspector"], [".content", ".project-studio"]),
        new("project-tree", "/project-tree", "專案樹狀圖", [".project-tree-metrics", ".project-tree-workspace", ".project-tree-panel", ".project-tree-inspector"], [".page-header", ".project-tree-metrics", ".project-tree-workspace"], [".content", ".project-tree-list"]),
        new("discussions", "/discussions", "跨專案討論", [".discussions-workspace", ".discussion-list-panel", ".discussion-thread-panel", ".discussion-message-stream"], [".page-header", ".discussion-list-panel", ".discussion-thread-panel"], [".content", ".discussion-list-scroll", ".discussion-message-stream"]),
        new("sources", "/sources", "資料來源", [".sources-page-stack", ".sources-setup-grid", ".sources-workspace-section"], [".page-header", ".sources-setup-grid", ".sources-workspace-section"], [".content", ".sources-page-stack", ".panel-scroll-body"]),
        new("governance", "/governance", "治理檢查", [".governance-page-stack", ".metric-grid", ".governance-workspace-section"], [".page-header", ".metric-grid", ".governance-workspace-section"], [".content", ".governance-page-stack", ".panel-scroll-body"]),
        new("evaluation", "/evaluation", "評估驗證", [".evaluation-page-stack", ".filter-panel", ".evaluation-workspace-section"], [".page-header", ".filter-panel", ".evaluation-workspace-section"], [".content", ".evaluation-page-stack", ".panel-scroll-body"]),
        new("inbox", "/inbox", "治理建議", [".inbox-page-stack", ".metric-grid", ".inbox-workspace-section"], [".page-header", ".metric-grid", ".inbox-workspace-section"], [".content", ".inbox-page-stack", ".panel-scroll-body"]),
        new("chatgpt-proposals", "/chatgpt-proposals", "ChatGPT 寫入審核", [".chatgpt-proposals-filter", ".chatgpt-proposals-summary", ".chatgpt-proposals-workspace", ".chatgpt-proposals-list-panel", ".chatgpt-proposals-detail-panel"], [".page-header", ".chatgpt-proposals-filter", ".chatgpt-proposals-workspace"], [".content", ".panel-scroll-body"]),
        new("preferences", "/preferences", "使用者偏好", [".split-layout", ".preferences-list-panel"], [".page-header", ".split-layout"], [".content", ".preferences-list-scroll-shell"]),
        new("account-tokens", "/account/tokens", "我的存取權杖", [".settings-form-grid", ".security-token-table", ".table-scroll-shell"], [".page-header", ".panel"], [".content", ".table-scroll-shell"]),
        new("logs", "/logs", "日誌", [".logs-filter-grid", ".split-layout", ".table-scroll-shell"], [".filter-panel", ".split-layout"], [".content", ".table-scroll-shell"]),
        new("jobs", "/jobs", "工作佇列", [".jobs-operations-panel", ".jobs-list-panel", ".jobs-table", ".detail-panel"], [".page-header", ".jobs-operations-panel", ".jobs-page-body > .split-layout"], [".content", ".jobs-table-shell", ".panel-scroll-body"]),
        new("storage", "/storage", "資料庫檢視", [".storage-layout", ".storage-table-panel", ".storage-detail-panel"], [".storage-table-panel", ".storage-detail-panel"], [".content", ".storage-table-list", ".table-scroll-shell"]),
        new("security", "/security", "安全管理", [".security-layout", ".settings-form-grid", ".table-scroll-shell"], [".page-header", ".security-layout"], [".content", ".security-layout"]),
        new("secrets", "/secrets", "密鑰與 MFA", [".domain-surface-nav", ".domain-summary-grid", ".domain-workspace-grid", ".high-risk-grid"], [".page-header", ".domain-surface-nav", ".domain-summary-grid", ".domain-workspace-grid"], [".content", ".table-scroll-shell"]),
        new("mcp-tools", "/mcp-tools", "功能與 MCP API", [".mcp-tools-page-stack", ".mcp-capabilities-panel", ".mcp-capability-grid", ".mcp-tools-overview-panel", ".mcp-tools-table-shell"], [".page-header", ".mcp-capabilities-panel", ".mcp-tools-overview-panel", ".mcp-tools-table-shell"], [".content", ".mcp-tools-page-stack", ".table-scroll-shell"]),
        new("performance", "/performance", "效能", [".performance-form-grid", ".performance-config-footer", ".empty-inline"], [".page-header", ".performance-page-body"], [".content", ".performance-results-shell"]),
        new("settings", "/settings", "系統設定", [".settings-layout", ".settings-form-grid", ".settings-transfer-panel"], [".settings-info-panel", ".settings-auth-panel"], [".content", ".settings-layout"]),
        new("forbidden", "/forbidden", "無權限", [".panel", ".empty-inline"], [".page-header", ".panel"], [".content", ".panel"]),
        new("not-found", "/not-found", "找不到頁面", [".boundary-panel", ".empty-inline"], [".page-header", ".boundary-panel"], [".login-shell", ".boundary-panel"]),
        new("error", "/Error", "主控台發生錯誤", [".boundary-panel", ".empty-inline"], [".page-header", ".boundary-panel"], [".login-shell", ".boundary-panel"])
    ];

    private static readonly DashboardPublicRouteSpec[] PublicRoutes =
    [
        new("login", "/login", "登入 ContextHub", [".login-scene", ".login-card", ".login-brand-panel"], [".login-brand-panel", ".login-card"])
    ];

    private static readonly DashboardRouteSpec[] DenseRoutes =
    [
        Routes.Single(route => route.Name == "overview"),
        Routes.Single(route => route.Name == "operations"),
        Routes.Single(route => route.Name == "runtime"),
        Routes.Single(route => route.Name == "monitoring"),
        Routes.Single(route => route.Name == "memories"),
        Routes.Single(route => route.Name == "files"),
        Routes.Single(route => route.Name == "graph"),
        Routes.Single(route => route.Name == "project-information"),
        Routes.Single(route => route.Name == "project-tree"),
        Routes.Single(route => route.Name == "discussions"),
        Routes.Single(route => route.Name == "logs"),
        Routes.Single(route => route.Name == "jobs"),
        Routes.Single(route => route.Name == "storage"),
        Routes.Single(route => route.Name == "performance"),
        Routes.Single(route => route.Name == "secrets")
    ];

    private static readonly DashboardRouteSpec[] EmptyRoutes =
    [
        Routes.Single(route => route.Name == "sources"),
        Routes.Single(route => route.Name == "governance"),
        Routes.Single(route => route.Name == "evaluation"),
        Routes.Single(route => route.Name == "inbox"),
        Routes.Single(route => route.Name == "graph"),
        Routes.Single(route => route.Name == "memories"),
        new("files", "/files", "受管檔案", [".domain-surface-nav", ".dashboard-async-state-empty"], [".page-header", ".domain-surface-nav", ".dashboard-async-state-empty"], [".content"]),
        new("secrets", "/secrets", "密鑰與 MFA", [".domain-surface-nav", ".dashboard-async-state-empty"], [".page-header", ".domain-surface-nav", ".dashboard-async-state-empty"], [".content"]),
        Routes.Single(route => route.Name == "preferences"),
        Routes.Single(route => route.Name == "logs"),
        Routes.Single(route => route.Name == "jobs"),
        Routes.Single(route => route.Name == "storage")
    ];

    private readonly DashboardBrowserFixture _fixture;
    private readonly ITestOutputHelper _output;
    private long _generalLoginDiagnosticSequence;
    private int _generalLoginDropReported;

    public DashboardBrowserUiTests(DashboardBrowserFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        fixture.BindTestClass(DashboardFixtureTestClass.DashboardBrowserUiTests);
    }

    [Fact]
    public async Task Dashboard_Pages_Should_Render_Cleanly_Across_Themes_Desktop_Tablet_And_Mobile()
    {
        var failures = new List<string>();

        foreach (var theme in Themes)
        {
            foreach (var viewport in ThemeSmokeViewports)
            {
                foreach (var route in Routes)
                {
                    try
                    {
                        await ValidateRouteAsync(route, DashboardUiProfile.Normal, viewport, theme);
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{theme.Name} / {viewport.Name} / {route.Name}: {ex}");
                    }
                }
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task Cache_Telemetry_Should_Keep_Periods_Populations_And_Keyboard_Usable_In_Compact_Layouts()
    {
        DashboardViewport[] viewports = [new("cache-desktop", 1366, 768), new("cache-short", 1024, 600), new("cache-mobile", 390, 844)];
        await _fixture.EnsureDashboardRunningAsync();
        foreach (var viewport in viewports)
        {
            await using var context = await _fixture.CreateContextAsync(viewport);
            var page = await context.NewPageAsync();
            await LoginAndOpenAsync(page, "/monitoring?uiProfile=normal");
            await page.EvaluateAsync("document.documentElement.style.fontSize = '150%'");
            var panel = page.Locator(".cache-telemetry-panel");
            await panel.WaitForAsync();
            await panel.Locator("[data-testid='interactive-cache-rate']").WaitForAsync();
            (await panel.Locator("[data-testid='interactive-cache-rate']").InnerTextAsync()).Should().Contain("1.5%");
            (await panel.InnerTextAsync()).Should().Contain("圖譜");
            var originLoad = panel.Locator("[data-testid='cache-origin-load']");
            (await originLoad.InnerTextAsync()).Should().Contain("搜尋回源").And.Contain("42");
            var reconciliation = panel.GetByTestId("rights-reconciliation");
            await Expect(reconciliation.GetByRole(AriaRole.Heading, new() { Name = "有效權限快取對帳" })).ToBeVisibleAsync();
            await ExpectReconciliationAsync("12", "2", "4");
            (await reconciliation.InnerTextAsync()).Should().Contain("已落盤的完整分鐘").And.Contain("已觀測副本");
            (await panel.Locator(".cache-series-card").AllInnerTextsAsync()).Should().NotContain(x => x.Contains("effective-rights-reconciliation"));
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"{viewport.Name}-summary-150percent.png"), FullPage = true });
            foreach (var period in new[] { "24H", "3D", "7D", "14D", "30D" })
            {
                var button = panel.GetByRole(AriaRole.Button, new() { Name = period, Exact = true });
                await button.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await page.WaitForFunctionAsync("period => document.querySelector('.cache-periods button[aria-pressed=true]')?.textContent === period", period);
                var bounds = await button.BoundingBoxAsync();
                bounds!.Width.Should().BeGreaterThanOrEqualTo(44);
                bounds.Height.Should().BeGreaterThanOrEqualTo(44);
            }
            await ExpectReconciliationAsync("360", "60", "120");
            (await panel.InnerTextAsync()).Should().Contain("部分資料");
            await panel.Locator("summary").FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            (await panel.Locator("details").GetAttributeAsync("open")).Should().NotBeNull();
            await panel.Locator(".cache-instance-scroll").FocusAsync();
            (await page.EvaluateAsync<bool>("document.activeElement.classList.contains('cache-instance-scroll')")).Should().BeTrue();
            var overflow = await page.EvaluateAsync<bool>("document.documentElement.scrollWidth > innerWidth + 1");
            overflow.Should().BeFalse($"{viewport.Name} at 150% font should keep horizontal scrolling inside the instance table");
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"{viewport.Name}-150percent.png"), FullPage = true });
            await panel.Locator(".cache-graph-section").ScrollIntoViewIfNeededAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"{viewport.Name}-graph-150percent.png"), FullPage = true });
            await originLoad.ScrollIntoViewIfNeededAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"{viewport.Name}-origin-150percent.png"), FullPage = true });

            async Task ExpectReconciliationAsync(string succeeded, string failed, string idle)
            {
                await Expect(Count("權威查詢成功")).ToHaveTextAsync(succeeded);
                await Expect(Count("對帳查詢失敗")).ToHaveTextAsync(failed);
                await Expect(Count("空快取略過")).ToHaveTextAsync(idle);
            }

            ILocator Count(string label) => reconciliation.Locator(".cache-summary-card")
                .Filter(new() { Has = page.GetByText(label, new() { Exact = true }) })
                .Locator("dd");
        }
    }

    [Fact]
    public async Task Cache_Telemetry_Should_Report_Unobserved_Rights_Reconciliation_As_Unknown()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("cache-without-reconciliation", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/monitoring?uiProfile=empty");

        var reconciliation = page.GetByTestId("rights-reconciliation");
        await Expect(reconciliation.GetByText("對帳狀態未知，目前期間沒有可用樣本。")).ToBeVisibleAsync();
        await Expect(reconciliation.Locator("dd")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Cache_Telemetry_Should_Not_Reuse_Rights_Reconciliation_From_A_Mismatched_Period()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("cache-reconciliation-mismatched-period", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/monitoring?cachePeriodMismatchFixture=true");

        var panel = page.Locator(".cache-telemetry-panel");
        var reconciliation = panel.GetByTestId("rights-reconciliation");
        await Expect(reconciliation.Locator("dd")).ToHaveCountAsync(3);

        var newPeriod = panel.GetByRole(AriaRole.Button, new() { Name = "30D", Exact = true });
        await newPeriod.PressAsync("Enter");
        await Expect(newPeriod).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(panel.GetByRole(AriaRole.Status).GetByText("期間統計的回應期間不符，請稍後刷新。")).ToBeVisibleAsync();
        await Expect(reconciliation.GetByText("對帳狀態未知，目前期間沒有可用樣本。")).ToBeVisibleAsync();
        await Expect(reconciliation.Locator("dd")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Wave6A_Overview_And_Operations_Should_Remain_Provider_Opaque_Responsive_And_Keyboard_Usable()
    {
        DashboardViewport[] viewports =
        [
            new("high-dpi-equivalent", 1920, 1080),
            new("desktop", 1366, 768),
            new("tablet", 800, 1280),
            new("mobile", 390, 844)
        ];

        await _fixture.EnsureDashboardRunningAsync();
        foreach (var viewport in viewports)
        {
            await using var context = await _fixture.CreateContextAsync(viewport);
            var page = await context.NewPageAsync();
            await LoginAndOpenAsync(page, "/operations?uiProfile=dense");
            await page.EvaluateAsync("() => document.documentElement.style.fontSize = '125%'");
            await page.WaitForTimeoutAsync(100);

            await page.Locator(".operations-authority-grid").WaitForAsync();
            await page.Locator(".operations-projection-table").WaitForAsync();
            (await page.Locator(".high-risk-operation button").IsDisabledAsync()).Should().BeTrue();

            var bodyText = await page.Locator("body").InnerTextAsync();
            bodyText.Should().Contain("正式資料");
            bodyText.Should().Contain("監控同步");
            bodyText.Should().Contain("操作保持停用");
            bodyText.ToLowerInvariant().Should().NotContain("intfloat/");
            bodyText.Should().NotContain("CPUExecutionProvider");
            bodyText.ToLowerInvariant().Should().NotContain("s3://");
            bodyText.ToLowerInvariant().Should().NotContain("https://storage");

            var scope = page.Locator(".dashboard-scope-field select");
            await scope.FocusAsync();
            (await scope.EvaluateAsync<bool>("element => element === document.activeElement")).Should().BeTrue();
            await page.Keyboard.PressAsync("Tab");
            (await page.Locator(".dashboard-scope-search input").EvaluateAsync<bool>("element => element === document.activeElement")).Should().BeTrue();

            var layout = await AnalyzeLayoutAsync(
                page,
                [".page-header", ".dashboard-scope-bar", ".operations-authority-grid", ".operations-path-grid"],
                [".content", ".table-scroll-shell"]);
            layout.DocumentScrollWidth.Should().BeLessThanOrEqualTo(layout.ViewportWidth + 1);
            layout.BodyScrollWidth.Should().BeLessThanOrEqualTo(layout.ViewportWidth + 1);
            layout.OverlapWarnings.Should().BeEmpty();

            await page.Locator(".command-button").ClickAsync();
            await page.Locator(".command-palette").WaitForAsync();
            (await page.Locator(".command-route[href='/operations']").IsVisibleAsync()).Should().BeTrue();
        }
    }

    [Fact]
    public async Task Wave6B_Files_And_Secrets_Should_Remain_Provider_Opaque_Responsive_And_Keyboard_Usable()
    {
        DashboardViewport[] viewports =
        [
            new("desktop", 1366, 768),
            new("tablet", 800, 1280),
            new("mobile", 390, 844)
        ];
        string[] routes = ["/files?uiProfile=dense", "/secrets?uiProfile=dense"];

        await _fixture.EnsureDashboardRunningAsync();
        foreach (var viewport in viewports)
        {
            foreach (var route in routes)
            {
                await using var context = await _fixture.CreateContextAsync(viewport);
                var page = await context.NewPageAsync();
                await LoginAndOpenAsync(page, route);
                await page.EvaluateAsync("() => document.documentElement.style.fontSize = '125%'");
                await page.WaitForTimeoutAsync(100);

                await page.Locator(".domain-workspace-grid").WaitForAsync();
                var highRiskButtons = page.Locator(".high-risk-operation button");
                (await highRiskButtons.CountAsync()).Should().BeGreaterThan(0);
                for (var index = 0; index < await highRiskButtons.CountAsync(); index++)
                {
                    (await highRiskButtons.Nth(index).IsDisabledAsync()).Should().BeTrue("server assurance has not been completed");
                }

                var bodyText = (await page.Locator("body").InnerTextAsync()).ToLowerInvariant();
                string[] forbiddenMarkers =
                [
                    "amazonaws.com", "blob.core.windows.net", "storage.googleapis.com",
                    "cloudflarestorage.com", "s3://", "gs://", "x-amz-", "cpuExecutionProvider"
                ];
                foreach (var marker in forbiddenMarkers)
                {
                    bodyText.Should().NotContain(marker.ToLowerInvariant());
                }

                var firstDomainLink = page.Locator(".domain-surface-nav a").First;
                await firstDomainLink.FocusAsync();
                (await firstDomainLink.EvaluateAsync<bool>("element => element === document.activeElement")).Should().BeTrue();
                var fileRoute = route.StartsWith("/files?", StringComparison.Ordinal);
                var selectors = page.Locator(fileRoute ? ".domain-list-panel tbody .file-select-button" : ".domain-list-panel tbody .credential-name-button");
                var firstSelection = selectors.First;
                await firstSelection.FocusAsync();
                (await firstSelection.EvaluateAsync<bool>("element => element === document.activeElement")).Should().BeTrue();

                var secondSelection = selectors.Nth(1);
                var name = await secondSelection.InnerTextAsync();
                await secondSelection.PressAsync("Enter");
                await Assertions.Expect(page.Locator(".domain-detail-panel .panel-title")).ToHaveTextAsync(name);
                if (!fileRoute)
                {
                    var use = page.Locator(".rights-list article").Filter(new() { Has = page.GetByText("secret.use", new() { Exact = true }) });
                    var reveal = page.Locator(".rights-list article").Filter(new() { Has = page.GetByText("secret.reveal", new() { Exact = true }) });
                    await Assertions.Expect(use.Locator(".status-badge")).ToHaveTextAsync("Foundation 允許");
                    await Assertions.Expect(reveal.Locator(".status-badge")).ToHaveTextAsync("Foundation 拒絕");
                }

                var layout = await AnalyzeLayoutAsync(
                    page,
                    [".domain-summary-grid", ".domain-list-panel", ".domain-detail-panel", ".high-risk-operation"],
                    [".content", ".table-scroll-shell"]);
                layout.DocumentScrollWidth.Should().BeLessThanOrEqualTo(layout.ViewportWidth + 1);
                layout.BodyScrollWidth.Should().BeLessThanOrEqualTo(layout.ViewportWidth + 1);
                layout.OverlapWarnings.Should().BeEmpty();
                var usability = await AnalyzeRwdUsabilityAsync(page, [".content", ".table-scroll-shell"]);
                usability.ScrollTrapWarnings.Should().BeEmpty(usability.RawJson);
                usability.BadScrollbarWarnings.Should().BeEmpty(usability.RawJson);
                usability.DoubleScrollbarWarnings.Should().BeEmpty(usability.RawJson);
            }
        }
    }

    [Fact]
    public async Task Dense_Data_Pages_Should_Stay_Usable_After_Real_Interactions()
    {
        var failures = new List<string>();
        var viewport = Viewports[0];

        foreach (var route in DenseRoutes)
        {
            try
            {
                await ValidateRouteAsync(route, DashboardUiProfile.Dense, viewport, DashboardTheme.Dark, enableInteractions: true);
            }
            catch (Exception ex)
            {
                failures.Add($"dense / {route.Name}: {ex}");
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task Empty_State_Pages_Should_Remain_Readable_Without_Broken_Layout()
    {
        var failures = new List<string>();
        var viewport = Viewports[2];

        foreach (var route in EmptyRoutes)
        {
            try
            {
                await ValidateRouteAsync(route, DashboardUiProfile.Empty, viewport, DashboardTheme.Dark);
            }
            catch (Exception ex)
            {
                failures.Add($"empty / {route.Name}: {ex}");
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task Personal_authentication_requires_login_and_supports_keyboard_status_refresh()
    {
        const string path = "/account/authentication";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("personal-authentication", 390, 844));
        var page = await context.NewPageAsync();

        await page.GotoAsync(new Uri(_fixture.BaseUri, path).ToString());
        new Uri(page.Url).AbsolutePath.Should().Be("/login");
        await LoginAndOpenAsync(page, path);
        await page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "個人驗證", Exact = true }).WaitForAsync();
        (await page.Locator("a[href='/security']").CountAsync()).Should().Be(0);

        var notice = page.GetByRole(AriaRole.Status).Filter(new() { HasText = "無法確認目前帳號的驗證狀態" });
        await notice.WaitForAsync();
        var refresh = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "重新讀取驗證狀態", Exact = true });
        await refresh.FocusAsync();
        await refresh.PressAsync("Enter");

        await page.GetByRole(AriaRole.Status).Filter(new() { HasText = "已更新驗證狀態" }).WaitForAsync();
        await Assertions.Expect(refresh).ToBeFocusedAsync();
        (await page.GetByText("已啟用", new PageGetByTextOptions { Exact = true }).CountAsync()).Should().Be(1);
        (await page.GetByText("未啟用", new PageGetByTextOptions { Exact = true }).CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Member_can_open_the_project_and_file_workspace_but_not_platform_management()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("member-workspace-routes", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/account/authentication");

        foreach (var route in new[] { "/project-information", "/project-work-items", "/discussions", "/files" })
        {
            await Expect(page.Locator($"aside.sidebar a.nav-item[href='{route}']")).ToHaveCountAsync(1);
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
            Assert.Equal(route, new Uri(page.Url).AbsolutePath);
            await Expect(page.Locator(".dashboard-shell")).ToBeVisibleAsync();
        }

        foreach (var route in new[] { "/settings", "/security", "/project-tree", "/secrets" })
        {
            await Expect(page.Locator($"a[href='{route}']")).ToHaveCountAsync(0);
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
            Assert.Equal("/forbidden", new Uri(page.Url).AbsolutePath);
        }
    }

    [Fact]
    public async Task Project_Information_Should_Restore_Selected_Project_After_Browser_Reload()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("project-information-selection", 1366, 768));
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/project-information");
        var projectSelect = page.Locator("select[aria-label='選擇專案']");
        await projectSelect.SelectOptionAsync("dashboard-test-secondary");
        await page.WaitForURLAsync("**/project-information?projectId=dashboard-test-secondary");
        await page.WaitForFunctionAsync(
            "() => document.querySelector(\"select[aria-label='選擇專案']\")?.value === 'dashboard-test-secondary'");
        await page.ReloadAsync();

        (await projectSelect.InputValueAsync()).Should().Be("dashboard-test-secondary");
    }

    [Fact]
    public async Task Project_Information_Workspace_Should_Not_Have_Covered_Panels_Across_Common_Viewports()
    {
        var failures = new List<string>();
        DashboardViewport[] viewports =
        [
            new("desktop", 1366, 768),
            new("tab-s7-landscape", 1280, 800),
            new("reported-high-dpi", 1205, 1216),
            new("compact-browser", 1024, 768),
            new("tab-s7-portrait", 800, 1280),
            new("mobile", 390, 844)
        ];
        string[] selectors =
        [
            ".project-identity",
            ".project-editor",
            ".lifecycle-inspector",
            ".child-projects-picker-options",
            ".description-field textarea",
            ".tag-quality-panel",
            ".tag-quality-controls"
        ];

        foreach (var viewport in viewports)
        {
            await _fixture.EnsureDashboardRunningAsync();
            await using var context = await _fixture.CreateContextAsync(viewport);
            var page = await context.NewPageAsync();

            await LoginAndOpenAsync(page, "/project-information");
            await page.GetByRole(AriaRole.Heading, new() { Name = "專案工作區" }).WaitForAsync();

            var contained = await page.EvaluateAsync<bool>(@"() => {
                const studio = document.querySelector('.project-studio').getBoundingClientRect();
                const tag = document.querySelector('.tag-quality-panel').getBoundingClientRect();
                return tag.top >= studio.bottom - 1 &&
                    [...document.querySelector('.project-studio').children].every(element => {
                        const rect = element.getBoundingClientRect();
                        return rect.top >= studio.top - 1 && rect.bottom <= studio.bottom + 1;
                    });
            }");
            if (!contained)
                failures.Add($"{viewport.Name}: project studio must contain its panels before the tag quality panel starts");

            foreach (var selector in selectors)
            {
                var locator = page.Locator(selector).First;
                await locator.WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Visible,
                    Timeout = 15000
                });
                await locator.ScrollIntoViewIfNeededAsync();

                var hitTestJson = await locator.EvaluateAsync<string>(
                    @"element => {
                        const rect = element.getBoundingClientRect();
                        const visibleLeft = Math.max(rect.left, 0);
                        const visibleRight = Math.min(rect.right, window.innerWidth);
                        const visibleTop = Math.max(rect.top, 0);
                        const visibleBottom = Math.min(rect.bottom, window.innerHeight);
                        const x = Math.round((visibleLeft + visibleRight) / 2);
                        const y = Math.round((visibleTop + visibleBottom) / 2);
                        const hit = document.elementFromPoint(x, y);
                        return JSON.stringify({
                            width: rect.width,
                            height: rect.height,
                            visibleWidth: Math.max(0, visibleRight - visibleLeft),
                            visibleHeight: Math.max(0, visibleBottom - visibleTop),
                            x,
                            y,
                            hitTag: hit?.tagName ?? '',
                            hitClass: typeof hit?.className === 'string' ? hit.className : '',
                            covered: !(hit === element || element.contains(hit))
                        });
                    }");

                using var hitTestDocument = JsonDocument.Parse(hitTestJson);
                var hitTest = hitTestDocument.RootElement;
                var width = hitTest.GetProperty("width").GetDouble();
                var height = hitTest.GetProperty("height").GetDouble();
                if (width < 8 || height < 8)
                {
                    failures.Add($"{viewport.Name} / {selector}: element has tiny visible rect {width}x{height}; {hitTestJson}");
                    continue;
                }

                if (hitTest.GetProperty("covered").GetBoolean())
                {
                    failures.Add($"{viewport.Name} / {selector}: center point is covered by {hitTest.GetProperty("hitTag").GetString()}.{hitTest.GetProperty("hitClass").GetString()}; {hitTestJson}");
                }
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task Discussions_Should_Keep_Unread_Messages_When_Thread_Is_Opened()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("discussions-unread", 1366, 768));
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/discussions");
        await page.Locator(".discussion-list-item.unread").First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });

        var unreadThread = page.Locator(".discussion-list-item.unread").First;
        await unreadThread.ClickAsync();

        await page.WaitForFunctionAsync(
            "() => document.querySelector('.discussion-message-stream')?.dataset.discussionScrollTarget === 'unread'");
        await page.Locator(".discussion-list-item.selected.unread").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        (await page.Locator(".discussion-message.unread").CountAsync()).Should().BeGreaterThan(0);
        (await page.Locator(".discussion-message-unread").CountAsync()).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Discussions_Should_Advance_Read_Cursor_Only_After_User_Reaches_The_End()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("discussions-read-cursor", 1366, 768));
        var page = await context.NewPageAsync();
        const string threadId = "77000000-0000-0000-0000-000000000005";
        var stream = page.Locator(".discussion-message-stream");
        var messages = stream.Locator($".discussion-message[data-thread-id='{threadId}']");
        var unreadMessages = messages.And(page.Locator(".unread"));
        var unreadThread = page.GetByRole(AriaRole.Button, new() { Name = "API contract 5 對齊，24 則未讀", Exact = true });

        await LoginAndOpenAsync(page, "/discussions");
        await unreadThread.ClickAsync();
        await Assertions.Expect(unreadMessages).ToHaveCountAsync(24);
        await Assertions.Expect(unreadThread.And(page.Locator(".selected.unread"))).ToBeVisibleAsync();
        var firstUnreadMessageId = await unreadMessages.First.GetAttributeAsync("data-message-id");
        await Assertions.Expect(stream).ToHaveAttributeAsync("data-last-discussion-scroll", firstUnreadMessageId!);
        (await stream.EvaluateAsync<double>("element => element.scrollHeight - element.clientHeight - element.scrollTop"))
            .Should().BeGreaterThan(2);

        await stream.EvaluateAsync(
            "element => { element.scrollTop = element.scrollHeight; element.dispatchEvent(new Event('scroll', { bubbles: true })); }");

        await Assertions.Expect(page.Locator(".discussion-list-item.selected:not(.unread)")).ToBeVisibleAsync();
        await Assertions.Expect(messages).ToHaveCountAsync(24);
        await Assertions.Expect(unreadMessages).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Discussions_Should_Allow_The_Host_Project_To_Close_An_Open_Thread()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("discussions-close", 1366, 768));
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/discussions");
        await page.GetByLabel("讀取身分").SelectOptionAsync("Vital_AirMeet_BackEnd");
        await page.Locator(".discussion-list-item").First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByRole(AriaRole.Button, new() { Name = "關閉討論" }).ClickAsync();

        await page.Locator(".discussion-thread-heading .status-badge:has-text('已關閉')").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        (await page.Locator(".discussion-reply textarea").IsDisabledAsync()).Should().BeTrue();
        (await page.Locator(".discussion-reply button").IsDisabledAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task Discussions_Should_Show_Thread_Status_And_Explain_Close_Permission()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("discussions-status", 1366, 768));
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/discussions");
        await page.Locator(".discussion-list-status:has-text('已關閉')").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.Locator(".discussion-close-permission").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        (await page.Locator(".discussion-close-permission").InnerTextAsync()).Should().Contain("僅主責專案");

        await page.Locator(".discussion-list-item", new PageLocatorOptions { HasTextString = "API contract 6 對齊" }).ClickAsync();
        await page.Locator(".discussion-thread-heading .status-badge:has-text('已關閉')").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        (await page.Locator(".discussion-reply textarea").IsDisabledAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task Discussions_Should_Scroll_To_Latest_Message_When_Selected_Thread_Has_No_Unread_Messages()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("discussions-latest", 1366, 768));
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/discussions");
        await page.GetByRole(AriaRole.Button, new() { Name = "API contract 4 對齊，已讀" }).ClickAsync();

        await page.WaitForFunctionAsync(
            "() => document.querySelector('.discussion-message-stream')?.dataset.discussionScrollTarget === 'latest'");
        (await page.Locator(".discussion-message.unread").CountAsync()).Should().Be(0);

        var expectedMessageId = await page.Locator(".discussion-message").Last.GetAttributeAsync("data-message-id");
        var actualMessageId = await page.Locator(".discussion-message-stream").GetAttributeAsync("data-last-discussion-scroll");
        actualMessageId.Should().Be(expectedMessageId);
    }

    [Fact]
    public async Task Project_Work_Items_Should_Show_Project_Checklists_And_Guarded_Completion()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("project-work-items", 1366, 768));
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/project-work-items");
        await page.Locator(".project-work-items-workspace").WaitForAsync();
        (await page.Locator(".project-work-item-list-item").CountAsync()).Should().BeGreaterThan(0);
        var checklist = page.Locator(".project-work-item-checklist");
        await Assertions.Expect(checklist.Locator("input[type='checkbox']:checked")).ToHaveCountAsync(1);
        var incomplete = checklist.Locator("input[type='checkbox']:not(:checked)");
        await Assertions.Expect(incomplete).ToHaveCountAsync(1);
        await Assertions.Expect(incomplete).ToBeEnabledAsync();

        var complete = page.GetByTestId("editor-complete");
        await Assertions.Expect(complete).ToHaveTextAsync("完成待辦");
        await Assertions.Expect(complete).ToBeDisabledAsync();
    }

    [Fact]
    public async Task Public_Boundary_Pages_Should_Render_Cleanly_Across_Key_Viewports()
    {
        var failures = new List<string>();

        foreach (var theme in Themes)
        {
            foreach (var viewport in ThemeSmokeViewports)
            {
                foreach (var route in PublicRoutes)
                {
                    try
                    {
                        await ValidatePublicRouteAsync(route, viewport, theme);
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{theme.Name} / {viewport.Name} / {route.Name}: {ex}");
                    }
                }
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task McpTools_Should_Keep_Capability_Cards_And_Api_Tables_Within_The_Viewport()
    {
        var route = Routes.Single(candidate => candidate.Name == "mcp-tools");
        DashboardViewport[] viewports =
        [
            new("desktop", 1366, 768),
            new("high-dpi-equivalent", 1205, 1216),
            new("mobile", 390, 844)
        ];

        foreach (var viewport in viewports)
        {
            await ValidateRouteAsync(route, DashboardUiProfile.Normal, viewport, DashboardTheme.Dark);
        }
    }

    [Fact]
    public async Task Workspace_Should_Keep_Header_Fixed_And_Use_Full_Available_Content_Height()
    {
        foreach (var viewport in new[] { new DashboardViewport("desktop", 1366, 768), new DashboardViewport("mobile", 390, 844) })
        {
            await using var context = await _fixture.CreateContextAsync(viewport);
            var page = await context.NewPageAsync();
            await LoginAndOpenAsync(page, "/memories?uiProfile=dense");
            var headerBefore = await page.Locator(".topbar").BoundingBoxAsync();
            await page.Locator(".content").EvaluateAsync("element => element.scrollTop = element.scrollHeight");
            var content = await page.Locator(".content").BoundingBoxAsync();
            var headerAfter = await page.Locator(".topbar").BoundingBoxAsync();
            content.Should().NotBeNull();
            (content!.Y + content.Height).Should().BeApproximately(viewport.Height, 1);
            headerAfter!.Y.Should().BeApproximately(headerBefore!.Y, 1);
            (await page.Locator(".dashboard-footer").CountAsync()).Should().Be(0);
        }
    }

    [Fact]
    public async Task ChatGpt_Proposals_Should_Render_As_Review_Workbench()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/chatgpt-proposals?uiProfile=dense");

        await page.Locator(".chatgpt-proposals-workspace").WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        await page.Locator(".chatgpt-proposal-card").First.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        var detailText = await page.Locator(".chatgpt-proposals-detail-panel").InnerTextAsync();
        detailText.Should().Contain("尚未寫入 ContextHub");
        detailText.Should().Contain("內容 JSON");
        detailText.Should().Contain("批准寫入");
        detailText.Should().Contain("拒絕");

        (await page.Locator(".chatgpt-proposals-table").CountAsync()).Should().Be(0);

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const payload = document.querySelector('.chatgpt-proposals-payload');
                const workspace = document.querySelector('.chatgpt-proposals-split-layout');
                return JSON.stringify({
                    viewportWidth: window.innerWidth,
                    bodyScrollWidth: document.body.scrollWidth,
                    documentScrollWidth: document.documentElement.scrollWidth,
                    workspaceScrollWidth: workspace?.scrollWidth ?? 0,
                    workspaceClientWidth: workspace?.clientWidth ?? 0,
                    payloadUserSelect: payload ? getComputedStyle(payload).userSelect : '',
                    payloadText: payload?.textContent ?? ''
                });
            }");

        using var document = JsonDocument.Parse(layoutJson);
        var root = document.RootElement;
        root.GetProperty("bodyScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, layoutJson);
        root.GetProperty("documentScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, layoutJson);
        root.GetProperty("workspaceScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("workspaceClientWidth").GetInt32() + 1, layoutJson);
        root.GetProperty("payloadUserSelect").GetString().Should().NotBe("none", layoutJson);
        root.GetProperty("payloadText").GetString().Should().Contain("externalKey", layoutJson);
    }

    [Fact]
    public async Task Dashboard_Pages_Should_Remain_Usable_At_1080P_And_TabS7_Viewports()
    {
        var failures = new List<string>();

        foreach (var viewport in RwdBaselineViewports)
        {
            foreach (var route in Routes)
            {
                try
                {
                    await ValidateRouteAsync(
                        route,
                        DashboardUiProfile.Normal,
                        viewport,
                        DashboardTheme.Dark,
                        enableRwdUsabilityChecks: true);
                }
                catch (Exception ex)
                {
                    failures.Add($"{viewport.Name} / {route.Name}: {ex}");
                }
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task Dashboard_Pages_Should_Remain_Usable_At_High_Dpi_2k_Equivalent_Width()
    {
        var failures = new List<string>();
        var viewport = new DashboardViewport("high-dpi-2k", 1205, 1216);

        foreach (var route in Routes)
        {
            try
            {
                await ValidateRouteAsync(
                    route,
                    DashboardUiProfile.Dense,
                    viewport,
                    DashboardTheme.Dark,
                    enableRwdUsabilityChecks: true);
            }
            catch (Exception ex)
            {
                failures.Add($"{route.Name}: {ex}");
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task Dense_Data_Pages_Should_Handle_Window_Resize_Without_Scroll_Traps()
    {
        var failures = new List<string>();
        var resizeViewports = new[]
        {
            new DashboardViewport("1080p", 1920, 1080),
            new DashboardViewport("desktop-fluid", 1600, 900),
            new DashboardViewport("desktop", 1366, 768),
            new DashboardViewport("tab-s7-landscape", 1280, 800),
            new DashboardViewport("reported-1205", 1205, 1216),
            new DashboardViewport("compact-browser", 1024, 768),
            new DashboardViewport("reported-1011", 1011, 1216),
            new DashboardViewport("reported-950", 950, 1216),
            new DashboardViewport("tab-s7-portrait", 800, 1280),
            new DashboardViewport("narrow-tablet", 768, 1024),
            new DashboardViewport("mobile", 390, 844)
        };
        var routes = Routes;

        foreach (var route in routes)
        {
            try
            {
                await ValidateRouteResizeAsync(route, resizeViewports);
            }
            catch (Exception ex)
            {
                failures.Add($"{route.Name}: {ex}");
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task Reported_Tablet_Widths_Should_Preserve_Grids_Scroll_And_Navigation_Flyouts()
    {
        await _fixture.EnsureDashboardRunningAsync();

        await using (var context = await _fixture.CreateContextAsync(new DashboardViewport("reported-1011", 1011, 1216)))
        {
            var page = await context.NewPageAsync();
            await LoginAndOpenAsync(page, "/monitoring?uiProfile=dense");
            await page.Locator(".monitoring-page-stack").WaitForAsync();

            var monitoringJson = await page.EvaluateAsync<string>(
                @"() => {
                    const columns = selector => getComputedStyle(document.querySelector(selector)).gridTemplateColumns
                        .split(' ').filter(Boolean).length;
                    const infoElement = document.querySelector('.metric-label-with-info .info-popover');
                    const info = infoElement?.getBoundingClientRect();
                    return JSON.stringify({
                        trendColumns: columns('.monitoring-page-body .resource-chart-grid'),
                        kpiColumns: columns('.monitoring-telemetry-panel .runtime-dependency-kpi-grid'),
                        infoWidth: info?.width ?? 0,
                        infoHeight: info?.height ?? 0,
                        infoRadius: infoElement ? getComputedStyle(infoElement).borderRadius : ''
                    });
                }");
            using var monitoringDocument = JsonDocument.Parse(monitoringJson);
            var monitoring = monitoringDocument.RootElement;
            monitoring.GetProperty("trendColumns").GetInt32().Should().Be(2);
            monitoring.GetProperty("kpiColumns").GetInt32().Should().BeGreaterThanOrEqualTo(2);
            monitoring.GetProperty("infoWidth").GetDouble().Should().BeApproximately(
                monitoring.GetProperty("infoHeight").GetDouble(), 0.5);
            monitoring.GetProperty("infoRadius").GetString().Should().Be("50%");

            await LoginAndOpenAsync(page, "/jobs?uiProfile=dense");
            var table = page.Locator(".jobs-list-panel .jobs-table-shell");
            await InteractWithStableLocatorAsync(
                table,
                locator => locator.ScrollIntoViewIfNeededAsync());
            await InteractWithStableLocatorAsync(
                table,
                locator => locator.HoverAsync(new LocatorHoverOptions { Position = new Position { X = 40, Y = 80 } }));
            var before = await page.Locator(".content").EvaluateAsync<double>("element => element.scrollTop");
            await page.Mouse.WheelAsync(0, 600);
            await page.WaitForTimeoutAsync(150);
            var after = await page.Locator(".content").EvaluateAsync<double>("element => element.scrollTop");
            after.Should().BeGreaterThan(before, "vertical wheel input over the jobs table must reach the page scroll owner");

            await page.Locator(".mobile-nav-button").ClickAsync();
            var drawer = page.Locator("#workspace-mobile-nav");
            await drawer.GetByRole(AriaRole.Button, new() { Name = "設定與帳戶" }).ClickAsync();
            var settingsLink = drawer.Locator(".nav-item[href='/settings']");
            await settingsLink.ScrollIntoViewIfNeededAsync();
            (await settingsLink.IsVisibleAsync()).Should().BeTrue();
            await settingsLink.FocusAsync();
            (await settingsLink.EvaluateAsync<bool>("element => element === document.activeElement")).Should().BeTrue();
            await page.Keyboard.PressAsync("Escape");
        }

        await using (var context = await _fixture.CreateContextAsync(new DashboardViewport("reported-1205", 1205, 1216)))
        {
            var page = await context.NewPageAsync();
            await LoginAndOpenAsync(page, "/memories?uiProfile=dense");
            await page.Locator(".memories-workspace-layout").WaitForAsync();
            var memoryTable = page.Locator(".memories-table-scroll-shell");
            await page.WaitForFunctionAsync(
                @"() => {
                    const element = document.querySelector('.memories-table-scroll-shell');
                    return element !== null &&
                        element.clientHeight > 400 &&
                        element.scrollHeight > element.clientHeight;
                }",
                null,
                new PageWaitForFunctionOptions { Timeout = 15000 });
            var memoryTableMetrics = await memoryTable.EvaluateAsync<string>(
                @"element => JSON.stringify({
                    clientHeight: element.clientHeight,
                    scrollHeight: element.scrollHeight,
                    overflowY: getComputedStyle(element).overflowY
                })");
            using var memoryTableDocument = JsonDocument.Parse(memoryTableMetrics);
            memoryTableDocument.RootElement.GetProperty("clientHeight").GetDouble().Should().BeGreaterThan(400);
            memoryTableDocument.RootElement.GetProperty("scrollHeight").GetDouble().Should().BeGreaterThan(
                memoryTableDocument.RootElement.GetProperty("clientHeight").GetDouble());
            memoryTableDocument.RootElement.GetProperty("overflowY").GetString().Should().Be("auto");

            var content = page.Locator(".content");
            await content.EvaluateAsync("element => element.scrollTop = 0");
            await InteractWithStableLocatorAsync(
                memoryTable,
                async locator =>
                {
                    await locator.EvaluateAsync("element => element.scrollTop = element.scrollHeight");
                    await locator.HoverAsync(new LocatorHoverOptions { Position = new Position { X = 80, Y = 180 } });
                });
            var pageScrollRange = await content.EvaluateAsync<double>("element => element.scrollHeight - element.clientHeight");
            pageScrollRange.Should().BeGreaterThan(0, "the page scroll owner needs available range for scroll chaining");
            var pageScrollBefore = await content.EvaluateAsync<double>("element => element.scrollTop");
            pageScrollBefore.Should().BeLessThan(pageScrollRange, "downward scroll chaining needs remaining ancestor range");
            await page.Mouse.WheelAsync(0, 600);
            await page.WaitForFunctionAsync(
                "before => (document.querySelector('.content')?.scrollTop ?? 0) > before",
                pageScrollBefore,
                new PageWaitForFunctionOptions { Timeout = 15000 });
            var pageScrollAfter = await content.EvaluateAsync<double>("element => element.scrollTop");
            pageScrollAfter.Should().BeGreaterThan(pageScrollBefore,
                "wheel input at the end of the memory table must chain to the page scroll owner");

            await page.Locator(".memories-table tbody tr").First.ClickAsync();
            await page.Locator(".memory-detail-list-scroll-shell").First.WaitForAsync();
            await page.Locator(".memory-detail-body .subpanel-title", new() { HasTextString = "來源脈絡" }).WaitForAsync();
            await page.Locator(".memory-detail-body .subpanel-title", new() { HasTextString = "版本紀錄" }).WaitForAsync();
            await page.Locator(".memory-detail-body .subpanel-title", new() { HasTextString = "內容片段" }).WaitForAsync();
            (await page.Locator(".memory-detail-body").GetByText("Revisions").CountAsync()).Should().Be(0);
            (await page.Locator(".memory-detail-body").GetByText("Chunks").CountAsync()).Should().Be(0);
            var detailShells = page.Locator(".memory-detail-list-scroll-shell");
            (await detailShells.CountAsync()).Should().BeGreaterThanOrEqualTo(2);
            foreach (var index in Enumerable.Range(0, await detailShells.CountAsync()))
            {
                var height = await detailShells.Nth(index).EvaluateAsync<double>("element => element.clientHeight");
                height.Should().BeGreaterThanOrEqualTo(220, "revision and chunk collections need stable reader frames");
            }

            var chunkShell = page.Locator(".memory-chunk-scroll-shell");
            var chunkLayoutJson = await chunkShell.EvaluateAsync<string>(
                @"element => {
                    const cards = Array.from(element.querySelectorAll('.memory-chunk-card'));
                    const firstCard = cards[0];
                    const firstHeader = firstCard?.querySelector('.chunk-reader-header');
                    const firstBody = firstCard?.querySelector('.chunk-reader-body');
                    return JSON.stringify({
                        cardCount: cards.length,
                        clientHeight: element.clientHeight,
                        scrollHeight: element.scrollHeight,
                        firstCardHeight: firstCard?.getBoundingClientRect().height ?? 0,
                        firstHeaderHeight: firstHeader?.getBoundingClientRect().height ?? 0,
                        firstBodyHeight: firstBody?.getBoundingClientRect().height ?? 0
                    });
                }");
            using var chunkLayoutDocument = JsonDocument.Parse(chunkLayoutJson);
            var chunkLayout = chunkLayoutDocument.RootElement;
            chunkLayout.GetProperty("cardCount").GetInt32().Should().BeGreaterThan(3, chunkLayoutJson);
            chunkLayout.GetProperty("scrollHeight").GetDouble().Should().BeGreaterThan(
                chunkLayout.GetProperty("clientHeight").GetDouble(), chunkLayoutJson);
            chunkLayout.GetProperty("firstCardHeight").GetDouble().Should().BeGreaterThan(120, chunkLayoutJson);
            chunkLayout.GetProperty("firstHeaderHeight").GetDouble().Should().BeGreaterThan(40, chunkLayoutJson);
            chunkLayout.GetProperty("firstBodyHeight").GetDouble().Should().BeGreaterThan(60, chunkLayoutJson);

            await chunkShell.ScrollIntoViewIfNeededAsync();
            await chunkShell.EvaluateAsync("element => element.scrollTop = 0");
            await chunkShell.HoverAsync(new LocatorHoverOptions { Position = new Position { X = 80, Y = 160 } });
            var detailPageScrollBefore = await page.Locator(".content").EvaluateAsync<double>("element => element.scrollTop");
            var detailShellScrollBefore = await page.Locator(".memory-detail-shell").EvaluateAsync<double>("element => element.scrollTop");
            await page.Mouse.WheelAsync(0, -600);
            await page.WaitForTimeoutAsync(150);
            var detailPageScrollAfter = await page.Locator(".content").EvaluateAsync<double>("element => element.scrollTop");
            var detailShellScrollAfter = await page.Locator(".memory-detail-shell").EvaluateAsync<double>("element => element.scrollTop");
            (detailPageScrollAfter < detailPageScrollBefore || detailShellScrollAfter < detailShellScrollBefore)
                .Should()
                .BeTrue("wheel input at the start of the chunk reader must chain to an ancestor scroll owner");

            var overlap = await page.Locator(".memories-workspace-layout").EvaluateAsync<bool>(
                @"element => {
                    const panels = Array.from(element.children).filter(child => child.getBoundingClientRect().height > 0);
                    return panels.some((panel, index) => {
                        if (index === 0) return false;
                        const previous = panels[index - 1].getBoundingClientRect();
                        const current = panel.getBoundingClientRect();
                        return current.top < previous.bottom - 1;
                    });
                }");
            overlap.Should().BeFalse("memory list and detail panels must stack without overlap at the reported width");

            var workspaceLayoutJson = await page.Locator(".memories-workspace-layout").EvaluateAsync<string>(
                @"element => {
                    const [list, detail] = Array.from(element.children);
                    const listRect = list.getBoundingClientRect();
                    const detailRect = detail.getBoundingClientRect();
                    return JSON.stringify({
                        columns: getComputedStyle(element).display === 'grid'
                            ? getComputedStyle(element).gridTemplateColumns.split(' ').filter(Boolean).length
                            : 1,
                        detailTop: detailRect.top,
                        listBottom: listRect.bottom
                    });
                }");
            using var workspaceLayoutDocument = JsonDocument.Parse(workspaceLayoutJson);
            var workspaceLayout = workspaceLayoutDocument.RootElement;
            workspaceLayout.GetProperty("columns").GetInt32().Should().Be(1,
                "a 2K display at 200% scaling uses this CSS-width range and needs a sequential reader layout");
            workspaceLayout.GetProperty("detailTop").GetDouble().Should().BeGreaterThanOrEqualTo(
                workspaceLayout.GetProperty("listBottom").GetDouble() - 1,
                "the detail panel must begin after the bounded memory list");
        }
    }

    [Fact]
    public async Task Memories_Should_Use_A_Sequential_Bounded_Workspace_On_High_Dpi_Desktop_Width()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("high-dpi-2k", 1205, 1216));
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/memories?uiProfile=dense");
        await page.Locator(".memories-workspace-layout").WaitForAsync();
        await page.Locator(".memories-table tbody tr").First.ClickAsync();
        await page.Locator(".memory-detail-body").WaitForAsync();

        var layoutJson = await page.Locator(".memories-workspace-layout").EvaluateAsync<string>(
            @"element => {
                const [list, detail] = Array.from(element.children);
                const listRect = list.getBoundingClientRect();
                const detailRect = detail.getBoundingClientRect();
                const table = element.querySelector('.memories-table-scroll-shell');
                return JSON.stringify({
                    columns: getComputedStyle(element).display === 'grid'
                        ? getComputedStyle(element).gridTemplateColumns.split(' ').filter(Boolean).length
                        : 1,
                    detailTop: detailRect.top,
                    listBottom: listRect.bottom,
                    tableClientHeight: table?.clientHeight ?? 0,
                    tableScrollHeight: table?.scrollHeight ?? 0,
                    tableOverflowY: table ? getComputedStyle(table).overflowY : ''
                });
            }");
        using var layoutDocument = JsonDocument.Parse(layoutJson);
        var layout = layoutDocument.RootElement;
        layout.GetProperty("columns").GetInt32().Should().Be(1);
        layout.GetProperty("detailTop").GetDouble().Should().BeGreaterThanOrEqualTo(
            layout.GetProperty("listBottom").GetDouble() - 1);
        layout.GetProperty("tableClientHeight").GetDouble().Should().BeGreaterThanOrEqualTo(320);
        layout.GetProperty("tableScrollHeight").GetDouble().Should().BeGreaterThan(
            layout.GetProperty("tableClientHeight").GetDouble());
        layout.GetProperty("tableOverflowY").GetString().Should().Be("auto");
    }

    [Fact]
    public async Task Preferences_Should_Page_Loaded_Records_And_Use_One_Scroller_On_Narrow_Screens()
    {
        foreach (var viewport in new[] { new DashboardViewport("desktop", 1920, 1080), new DashboardViewport("tablet", 800, 1280), new DashboardViewport("mobile", 390, 844) })
        {
            await using var context = await _fixture.CreateContextAsync(viewport);
            var page = await context.NewPageAsync();
            await LoginAndOpenAsync(page, "/preferences?uiProfile=dense");
            var cards = page.Locator(".preferences-list-scroll-shell .stack-item");
            await cards.First.WaitForAsync();
            (await cards.CountAsync()).Should().Be(10);
            var firstTitle = await cards.First.Locator(".stack-item-title").InnerTextAsync();
            var editorKey = await page.GetByPlaceholder("preferred-language").InputValueAsync();
            var next = page.GetByRole(AriaRole.Button, new() { Name = "下一頁偏好", Exact = true });
            var previous = page.GetByRole(AriaRole.Button, new() { Name = "上一頁偏好", Exact = true });
            await next.ClickAsync();
            await page.WaitForFunctionAsync("first => document.querySelector('.preferences-list-scroll-shell .stack-item-title').textContent !== first", firstTitle);
            (await page.GetByPlaceholder("preferred-language").InputValueAsync()).Should().Be(editorKey, "paging must preserve the active editor");
            await previous.ClickAsync();
            await page.WaitForFunctionAsync("first => document.querySelector('.preferences-list-scroll-shell .stack-item-title').textContent === first", firstTitle);
            for (var i = 0; i < 4; i++)
            {
                await next.ClickAsync();
                await page.WaitForFunctionAsync("page => document.querySelector('.preferences-pagination').textContent.includes('第 ' + page + ' /')", i + 2);
            }
            await Assertions.Expect(next).ToBeDisabledAsync();
            await page.Locator(".preference-filter-button").First.ClickAsync();
            await page.WaitForFunctionAsync("() => document.querySelector('[aria-label=\"上一頁偏好\"]').disabled");
            (await previous.IsDisabledAsync()).Should().BeTrue();
            var list = page.Locator(".preferences-list-scroll-shell");
            if (viewport.Width > 1360)
            {
                (await list.EvaluateAsync<string>("element => getComputedStyle(element).overflowY")).Should().Be("auto");
            }
            else
            {
                (await list.EvaluateAsync<string>("element => getComputedStyle(element).overflowY")).Should().Be("visible");
                await list.ScrollIntoViewIfNeededAsync();
                await page.Locator(".content").EvaluateAsync("element => element.scrollTop = Math.max(0, element.scrollHeight - element.clientHeight - 160)");
                var bounds = await list.BoundingBoxAsync();
                await page.Mouse.MoveAsync(bounds!.X + 50, Math.Clamp(bounds.Y + 100, 90, viewport.Height - 10));
                var before = await page.Locator(".content").EvaluateAsync<double>("element => element.scrollTop");
                await page.Mouse.WheelAsync(0, 700);
                await page.WaitForFunctionAsync("before => document.querySelector('.content').scrollTop > before", before);
            }
            await CaptureScreenshotAsync(page, "preferences-pagination", DashboardUiProfile.Dense, viewport, DashboardTheme.Dark);
        }
    }

    [Fact]
    public async Task Theme_Selector_Should_Support_Native_Keyboard_And_All_Appearances()
    {
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("app-browser-1031", 1031, 1270));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/preferences");
        var selector = page.GetByRole(AriaRole.Combobox, new() { Name = "主題", Exact = true });
        await selector.FocusAsync();
        await selector.SelectOptionAsync("light");
        await page.WaitForFunctionAsync("() => document.documentElement.dataset.theme === 'light'");
        await page.Keyboard.PressAsync("ArrowDown");
        await page.WaitForFunctionAsync("() => document.documentElement.dataset.theme === 'dark'");
        await selector.SelectOptionAsync("black");
        await page.WaitForFunctionAsync("() => document.documentElement.dataset.theme === 'black'");
        await page.ReloadAsync();
        await page.WaitForFunctionAsync("() => document.documentElement.dataset.theme === 'black'");
        await selector.SelectOptionAsync("system");
        await page.WaitForFunctionAsync("() => document.documentElement.dataset.themePreference === 'system'");
    }

    [Fact]
    public async Task Tablet_Width_Should_Use_Drawer_And_Content_Scroll_Host()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("narrow-desktop", 1000, 768));
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/jobs?uiProfile=dense");
        await page.Locator(".jobs-page-body").WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const sidebar = document.querySelector('.sidebar');
                const content = document.querySelector('.content');
                const navLabel = document.querySelector('.nav-label');
                const sidebarRect = sidebar?.getBoundingClientRect();
                const contentBefore = content?.scrollTop ?? 0;
                if (content) {
                    content.scrollTop = 240;
                }

                return JSON.stringify({
                    viewportWidth: window.innerWidth,
                    viewportHeight: window.innerHeight,
                    documentScrollWidth: document.documentElement.scrollWidth,
                    bodyScrollWidth: document.body.scrollWidth,
                    documentScrollHeight: document.documentElement.scrollHeight,
                    sidebarWidth: Math.round(sidebarRect?.width ?? 0),
                    sidebarRight: Math.round(sidebarRect?.right ?? 0),
                    sidebarHeight: Math.round(sidebarRect?.height ?? 0),
                    sidebarOverflowY: sidebar ? getComputedStyle(sidebar).overflowY : '',
                    navLabelDisplay: navLabel ? getComputedStyle(navLabel).display : '',
                    contentOverflowY: content ? getComputedStyle(content).overflowY : '',
                    contentOverflowX: content ? getComputedStyle(content).overflowX : '',
                    contentClientWidth: content?.clientWidth ?? 0,
                    contentScrollWidth: content?.scrollWidth ?? 0,
                    contentClientHeight: content?.clientHeight ?? 0,
                    contentScrollHeight: content?.scrollHeight ?? 0,
                    contentScrollTopBefore: contentBefore,
                    contentScrollTopAfter: content?.scrollTop ?? 0
                });
            }");

        using var document = JsonDocument.Parse(layoutJson);
        var root = document.RootElement;
        root.GetProperty("documentScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, layoutJson);
        root.GetProperty("bodyScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, layoutJson);
        root.GetProperty("documentScrollHeight").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportHeight").GetInt32() + 1, layoutJson);
        root.GetProperty("sidebarWidth").GetInt32().Should().Be(0, layoutJson);
        root.GetProperty("sidebarRight").GetInt32().Should().Be(0, layoutJson);
        root.GetProperty("sidebarHeight").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportHeight").GetInt32(), layoutJson);
        (await page.Locator(".mobile-nav-button").IsVisibleAsync()).Should().BeTrue();
        root.GetProperty("contentOverflowX").GetString().Should().BeOneOf("hidden", "clip");
        root.GetProperty("contentScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("contentClientWidth").GetInt32() + 1, layoutJson);
        root.GetProperty("contentOverflowY").GetString().Should().Be("auto", layoutJson);
        root.GetProperty("contentScrollHeight").GetInt32().Should().BeGreaterThan(root.GetProperty("contentClientHeight").GetInt32(), layoutJson);
        root.GetProperty("contentScrollTopAfter").GetInt32().Should().BeGreaterThan(root.GetProperty("contentScrollTopBefore").GetInt32(), layoutJson);
    }

    [Fact]
    public async Task Workspace_Shell_Should_Support_Search_Keyboard_Drawer_And_Theme_Persistence()
    {
        foreach (var viewport in new[] { new DashboardViewport("desktop", 1440, 1024), new DashboardViewport("tablet", 800, 1280), new DashboardViewport("mobile", 390, 844) })
        {
            await using var context = await _fixture.CreateContextAsync(viewport);
            var page = await context.NewPageAsync();
            await LoginAndOpenAsync(page, "/?uiProfile=dense");
            var command = page.Locator(".command-button");
            await command.FocusAsync();
            await page.Keyboard.PressAsync("Control+k");
            var dialog = page.Locator("#workspace-command");
            await dialog.WaitForAsync();
            (await dialog.EvaluateAsync<bool>("element => element.matches(':modal')")).Should().BeTrue();
            var search = page.Locator("#workspace-route-query");
            (await search.EvaluateAsync<bool>("element => element === document.activeElement")).Should().BeTrue();
            await search.FillAsync("/monitoring");
            await page.Locator(".command-route[href='/monitoring']").WaitForAsync();
            await page.WaitForFunctionAsync("() => document.querySelectorAll('.command-route').length === 1");
            await search.FillAsync("no-such-feature-123");
            await page.Locator(".workspace-command-empty").WaitForAsync();
            await search.FillAsync("");
            await page.Locator(".command-route[href='/jobs']").WaitForAsync();
            await search.FillAsync("監控");
            await page.Locator(".command-route[href='/monitoring']").WaitForAsync();
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(dialog).Not.ToBeVisibleAsync();
            (await command.EvaluateAsync<bool>("element => element === document.activeElement")).Should().BeTrue();
            if (viewport.Width <= 1024)
            {
                var trigger = page.Locator(".mobile-nav-button");
                await trigger.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                var drawer = page.Locator("#workspace-mobile-nav");
                await drawer.WaitForAsync();
                (await drawer.EvaluateAsync<bool>("element => element.matches(':modal')")).Should().BeTrue();
                (await trigger.GetAttributeAsync("aria-expanded")).Should().Be("true");
                await page.Keyboard.PressAsync("Escape");
                await page.WaitForFunctionAsync("() => document.querySelector('.mobile-nav-button').getAttribute('aria-expanded') === 'false'");
                (await trigger.GetAttributeAsync("aria-expanded")).Should().Be("false");
                (await trigger.EvaluateAsync<bool>("element => element === document.activeElement")).Should().BeTrue();
                await trigger.ClickAsync();
                await drawer.GetByRole(AriaRole.Button, new() { Name = "營運與監控" }).ClickAsync();
                await drawer.Locator("a[href='/monitoring']").ClickAsync();
                await page.WaitForURLAsync("**/monitoring");
                (await drawer.EvaluateAsync<bool>("element => element.open")).Should().BeFalse();
                await trigger.ClickAsync();
                await page.SetViewportSizeAsync(1440, 1024);
                await page.WaitForFunctionAsync("() => !document.getElementById('workspace-mobile-nav').open");
                await page.SetViewportSizeAsync(viewport.Width, viewport.Height);
            }
            await page.Locator(".theme-switcher-toggle").SelectOptionAsync("black");
            await page.ReloadAsync();
            await page.WaitForFunctionAsync("() => document.documentElement.dataset.theme === 'black'");
            (await page.EvaluateAsync<string>("() => getComputedStyle(document.documentElement).getPropertyValue('--bg').trim()")).Should().Be("#000000");
            var geometry = await page.EvaluateAsync<int[]>("() => [innerWidth, document.documentElement.scrollWidth, document.body.scrollWidth]");
            geometry[1].Should().BeLessThanOrEqualTo(geometry[0] + 1);
            geometry[2].Should().BeLessThanOrEqualTo(geometry[0] + 1);
            await CaptureScreenshotAsync(page, "workspace-shell", DashboardUiProfile.Dense, viewport, DashboardTheme.Black);
        }
    }

    [Fact]
    public async Task Work_Items_Should_Keep_Filters_List_And_Detail_In_Separate_Regions()
    {
        foreach (var viewport in new[] { new DashboardViewport("desktop", 1440, 1024), new DashboardViewport("tablet", 800, 1280), new DashboardViewport("mobile", 390, 844) })
        {
            await using var context = await _fixture.CreateContextAsync(viewport);
            var page = await context.NewPageAsync();
            await LoginAndOpenAsync(page, "/project-work-items?uiProfile=dense");
            await page.Locator(".project-work-item-list-item").First.WaitForAsync();
            (await page.Locator("main").CountAsync()).Should().Be(1);
            var layout = await page.EvaluateAsync<double[]>(@"() => {
                const filter = document.querySelector('.project-work-items-filter-toolbar').getBoundingClientRect();
                const list = document.querySelector('.project-work-items-list-scroll').getBoundingClientRect();
                const panel = document.querySelector('.project-work-items-list-panel').getBoundingClientRect();
                const detail = document.querySelector('.project-work-item-detail-panel').getBoundingClientRect();
                return [filter.bottom, list.top, panel.bottom, detail.top, document.documentElement.scrollWidth, innerWidth];
            }");
            layout[0].Should().BeLessThanOrEqualTo(layout[1] + 1, "filters must not cover list items");
            layout[4].Should().BeLessThanOrEqualTo(layout[5] + 1);
            if (viewport.Width <= 960)
            {
                var detail = page.GetByTestId("work-items-detail-scroll");
                var items = page.GetByTestId("work-items-list-scroll");
                await Assertions.Expect(detail).ToBeHiddenAsync();
                await page.Locator(".project-work-item-list-item").First.ClickAsync();
                await Assertions.Expect(detail).ToBeVisibleAsync();
                await Assertions.Expect(items).ToBeHiddenAsync();
                await Assertions.Expect(page.Locator("#work-items-detail-heading")).ToBeFocusedAsync();
                await page.GetByTestId("work-items-back").ClickAsync();
                await Assertions.Expect(items).ToBeVisibleAsync();
                await Assertions.Expect(page.Locator(".project-work-item-list-item").First).ToBeFocusedAsync();
            }
            var search = page.GetByRole(AriaRole.Searchbox, new() { Name = "搜尋待辦" });
            await search.FillAsync("no-matching-work-item");
            await search.PressAsync("Enter");
            await page.Locator(".project-work-items-list-panel .empty-inline").WaitForAsync();
            await search.FillAsync("");
            await page.GetByRole(AriaRole.Button, new() { Name = "搜尋", Exact = true }).ClickAsync();
            await page.Locator(".project-work-item-list-item").First.WaitForAsync();
            await CaptureScreenshotAsync(page, "work-items-layout", DashboardUiProfile.Dense, viewport, DashboardTheme.Dark);
        }
    }

    [Fact]
    public async Task Operations_Desk_Overview_Should_Keep_Readable_Hierarchy_At_Design_Viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("operations-desk-design", 1487, 1058);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/?uiProfile=dense");
        await AssertOperationsDeskLayoutAsync(page, viewport.Width);
        await AssertOperationsDeskTypographyAndContrastAsync(page);
        await CaptureScreenshotAsync(page, "operations-desk-design", DashboardUiProfile.Dense, viewport, DashboardTheme.Dark);
    }

    [Fact]
    public async Task Storage_Should_Stack_Table_And_Detail_Without_Page_Horizontal_Scroll_On_Tablet()
    {
        var failures = new List<string>();
        var viewports = new[]
        {
            new DashboardViewport("tab-s7-landscape", 1280, 800),
            new DashboardViewport("tab-s7-portrait", 800, 1280),
            new DashboardViewport("narrow-desktop", 1000, 768)
        };

        foreach (var viewport in viewports)
        {
            try
            {
                await _fixture.EnsureDashboardRunningAsync();
                await using var context = await _fixture.CreateContextAsync(viewport);
                var page = await context.NewPageAsync();

                await LoginAndOpenAsync(page, "/storage?uiProfile=dense");
                await page.Locator(".storage-table-panel").WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Visible,
                    Timeout = 15000
                });

                var screenshotPath = await CaptureScreenshotAsync(page, "storage-stack", DashboardUiProfile.Dense, viewport, DashboardTheme.Dark);
                var layoutJson = await page.EvaluateAsync<string>(
                    @"() => {
                        const tablePanel = document.querySelector('.storage-table-panel');
                        const detailPanel = document.querySelector('.storage-detail-panel');
                        const tableList = document.querySelector('.storage-table-list');
                        const content = document.querySelector('.content');
                        const tableRect = tablePanel?.getBoundingClientRect();
                        const detailRect = detailPanel?.getBoundingClientRect();
                        const listRect = tableList?.getBoundingClientRect();
                        const shellMetrics = Array.from(document.querySelectorAll('.storage-detail-panel .table-scroll-shell')).map(shell => ({
                            clientWidth: shell.clientWidth,
                            scrollWidth: shell.scrollWidth,
                            overflowX: getComputedStyle(shell).overflowX
                        }));

                        return JSON.stringify({
                            viewportWidth: window.innerWidth,
                            documentScrollWidth: document.documentElement.scrollWidth,
                            bodyScrollWidth: document.body.scrollWidth,
                            contentClientWidth: content?.clientWidth ?? 0,
                            contentScrollWidth: content?.scrollWidth ?? 0,
                            tableBottom: Math.round(tableRect?.bottom ?? 0),
                            detailTop: Math.round(detailRect?.top ?? 0),
                            listBottom: Math.round(listRect?.bottom ?? 0),
                            shellMetrics
                        });
                    }");

                using var document = JsonDocument.Parse(layoutJson);
                var root = document.RootElement;
                root.GetProperty("documentScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, $"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                root.GetProperty("bodyScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, $"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                root.GetProperty("contentScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("contentClientWidth").GetInt32() + 1, $"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                root.GetProperty("detailTop").GetInt32().Should().BeGreaterThanOrEqualTo(root.GetProperty("tableBottom").GetInt32() - 1, $"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                root.GetProperty("detailTop").GetInt32().Should().BeGreaterThanOrEqualTo(root.GetProperty("listBottom").GetInt32() - 1, $"screenshot: {screenshotPath}; snapshot: {layoutJson}");

                foreach (var shell in root.GetProperty("shellMetrics").EnumerateArray())
                {
                    shell.GetProperty("overflowX").GetString().Should().Be("auto", $"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                    shell.GetProperty("scrollWidth").GetInt32().Should().BeGreaterThanOrEqualTo(shell.GetProperty("clientWidth").GetInt32(), $"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{viewport.Name}: {ex}");
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task Table_Frames_Should_Not_Create_Nested_Vertical_Scrollbars_Or_Overflow_Panels()
    {
        var failures = new List<string>();
        var tableRoutes = Routes
            .Where(route => route.RequiredSelectors.Concat(route.ScrollSelectors).Any(selector => selector.Contains("table", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var viewports = new[]
        {
            new DashboardViewport("desktop", 1366, 768),
            new DashboardViewport("tab-s7-landscape", 1280, 800),
            new DashboardViewport("narrow-desktop", 1000, 768),
            new DashboardViewport("tab-s7-portrait", 800, 1280),
            new DashboardViewport("mobile", 390, 844)
        };

        foreach (var route in tableRoutes)
        {
            foreach (var viewport in viewports)
            {
                try
                {
                    await _fixture.EnsureDashboardRunningAsync();
                    await using var context = await _fixture.CreateContextAsync(viewport);
                    await context.AddInitScriptAsync(
                        @"(() => {
                            localStorage.setItem('contextHub.dashboard.theme', 'dark');
                            document.documentElement.dataset.themePreference = 'dark';
                            document.documentElement.dataset.theme = 'dark';
                            document.documentElement.style.colorScheme = 'dark';
                        })();");
                    var page = await context.NewPageAsync();

                    await LoginAndOpenAsync(page, BuildRouteUrl(route.Route, DashboardUiProfile.Dense));
                    await page.GetByRole(AriaRole.Heading, new() { Name = route.Title })
                        .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });

                    if (route.Name == "jobs")
                    {
                        await page.Locator(".jobs-table tbody tr").First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
                    }
                    else if (route.Name == "storage")
                    {
                        await page.Locator(".storage-row-table tbody tr").First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
                        await page.WaitForFunctionAsync(
                            "() => (document.querySelector('.storage-detail-panel .table-scroll-shell')?.clientHeight ?? 0) > 120",
                            new PageWaitForFunctionOptions { Timeout = 15000 });
                    }

                    var screenshotPath = await CaptureScreenshotAsync(page, $"{route.Name}-table-frame", DashboardUiProfile.Dense, viewport, DashboardTheme.Dark);
                    var layoutJson = await page.EvaluateAsync<string>(
                        @"() => {
                            const warnings = [];
                            const visibleVerticalScrollbars = [];
                            const shellMetrics = Array.from(document.querySelectorAll('.table-scroll-shell')).map((shell, index) => {
                                const rect = shell.getBoundingClientRect();
                                const owner = shell.closest('.panel, .detail-panel, .filter-panel, .storage-table-panel, .storage-detail-panel');
                                const ownerRect = owner?.getBoundingClientRect();
                                const style = getComputedStyle(shell);
                                const hasVerticalScrollbar =
                                    shell.scrollHeight > shell.clientHeight + 2 &&
                                    ['auto', 'scroll', 'overlay'].includes(style.overflowY) &&
                                    shell.offsetWidth > shell.clientWidth + 2 &&
                                    style.scrollbarWidth !== 'none';

                                if (hasVerticalScrollbar) {
                                    visibleVerticalScrollbars.push(`table-scroll-shell[${index}]`);
                                }

                                if (ownerRect && rect.bottom > ownerRect.bottom + 2) {
                                    warnings.push(`table-scroll-shell[${index}] escapes owner panel by ${Math.round(rect.bottom - ownerRect.bottom)}px`);
                                }

                                return {
                                    index,
                                    width: Math.round(rect.width),
                                    height: Math.round(rect.height),
                                    scrollWidth: shell.scrollWidth,
                                    clientWidth: shell.clientWidth,
                                    scrollHeight: shell.scrollHeight,
                                    clientHeight: shell.clientHeight,
                                    overflowX: style.overflowX,
                                    overflowY: style.overflowY,
                                    hasVerticalScrollbar
                                };
                            });

                            const workspace = document.querySelector('.jobs-workspace-layout');
                            const retention = document.querySelector('.jobs-retention-panel');
                            if (workspace && retention) {
                                const workspaceRect = workspace.getBoundingClientRect();
                                const retentionRect = retention.getBoundingClientRect();
                                if (retentionRect.top < workspaceRect.bottom - 2) {
                                    warnings.push(`jobs retention overlaps workspace by ${Math.round(workspaceRect.bottom - retentionRect.top)}px`);
                                }
                            }

                            return JSON.stringify({
                                viewportWidth: window.innerWidth,
                                bodyScrollWidth: document.body.scrollWidth,
                                documentScrollWidth: document.documentElement.scrollWidth,
                                shellCount: shellMetrics.length,
                                warnings,
                                visibleVerticalScrollbars,
                                shellMetrics
                            });
                        }");

                    using var document = JsonDocument.Parse(layoutJson);
                    var root = document.RootElement;
                    root.GetProperty("documentScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, $"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                    root.GetProperty("bodyScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, $"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                    root.GetProperty("shellCount").GetInt32().Should().BeGreaterThan(0, $"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                    root.GetProperty("warnings").EnumerateArray().Should().BeEmpty($"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                    root.GetProperty("visibleVerticalScrollbars").EnumerateArray().Should().BeEmpty($"screenshot: {screenshotPath}; snapshot: {layoutJson}");
                }
                catch (Exception ex)
                {
                    failures.Add($"{route.Name} / {viewport.Name}: {ex}");
                }
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task Long_Content_Readers_Should_Remain_Contained_Selectable_And_Scrollable_Across_Routes()
    {
        var failures = new List<string>();
        var routes = Routes
            .Where(route => route.Name is "chatgpt-proposals" or "governance" or "inbox" or "jobs" or "logs" or "memories" or "sources" or "storage" or "graph")
            .ToArray();
        var viewports = new[]
        {
            new DashboardViewport("desktop", 1366, 768),
            new DashboardViewport("tab-s7-portrait", 800, 1280)
        };

        foreach (var route in routes)
        {
            foreach (var viewport in viewports)
            {
                try
                {
                    await _fixture.EnsureDashboardRunningAsync();
                    await using var context = await _fixture.CreateContextAsync(viewport);
                    await context.AddInitScriptAsync(
                        @"(() => {
                            localStorage.setItem('contextHub.dashboard.theme', 'dark');
                            document.documentElement.dataset.themePreference = 'dark';
                            document.documentElement.dataset.theme = 'dark';
                            document.documentElement.style.colorScheme = 'dark';
                        })();");
                    var page = await context.NewPageAsync();

                    await LoginAndOpenAsync(page, BuildRouteUrl(route.Route, DashboardUiProfile.Dense));
                    await page.GetByRole(AriaRole.Heading, new() { Name = route.Title })
                        .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
                    await RevealRouteLongContentAsync(page, route.Name);

                    var screenshotPath = await CaptureScreenshotAsync(page, $"{route.Name}-long-content-reader", DashboardUiProfile.Dense, viewport, DashboardTheme.Dark);
                    var readerJson = await page.EvaluateAsync<string>(
                        @"() => {
                            const issues = [];
                            const readerSelector = '.code-block, .payload-preview, .detail-reader-body, .chunk-reader-body';
                            const visibleReaders = Array.from(document.querySelectorAll(readerSelector))
                                .filter(element => {
                                    const rect = element.getBoundingClientRect();
                                    return rect.width > 0 && rect.height > 0 && (element.textContent || '').trim().length > 0;
                                });

                            const viewportWidth = window.innerWidth;
                            if (document.documentElement.scrollWidth > viewportWidth + 1) {
                                issues.push(`document horizontal overflow ${document.documentElement.scrollWidth}/${viewportWidth}`);
                            }

                            if (document.body.scrollWidth > viewportWidth + 1) {
                                issues.push(`body horizontal overflow ${document.body.scrollWidth}/${viewportWidth}`);
                            }

                            const readers = visibleReaders.map((element, index) => {
                                const rect = element.getBoundingClientRect();
                                const style = getComputedStyle(element);
                                const scrollableX = element.scrollWidth > element.clientWidth + 1;
                                const scrollableY = element.scrollHeight > element.clientHeight + 1;
                                const selector = element.className || element.tagName.toLowerCase();

                                if (rect.right > viewportWidth + 1 || rect.left < -1) {
                                    issues.push(`${selector}[${index}] escapes viewport (${Math.round(rect.left)}..${Math.round(rect.right)} / ${viewportWidth})`);
                                }

                                if (style.userSelect === 'none' || style.webkitUserSelect === 'none') {
                                    issues.push(`${selector}[${index}] is not selectable`);
                                }

                                if ((scrollableX || scrollableY) && style.scrollbarWidth === 'none') {
                                    issues.push(`${selector}[${index}] hides scrollbar while scrollable`);
                                }

                                if ((scrollableX || scrollableY) && !['auto', 'scroll', 'overlay'].includes(style.overflowX) && !['auto', 'scroll', 'overlay'].includes(style.overflowY)) {
                                    issues.push(`${selector}[${index}] is scrollable but overflow is ${style.overflowX}/${style.overflowY}`);
                                }

                                if ((element.matches('.code-block, .payload-preview, .detail-reader-body, .chunk-reader-body')) &&
                                    (scrollableX || scrollableY) &&
                                    !style.scrollbarGutter.includes('stable')) {
                                    issues.push(`${selector}[${index}] does not reserve stable scrollbar gutter`);
                                }

                                return {
                                    selector,
                                    width: Math.round(rect.width),
                                    height: Math.round(rect.height),
                                    scrollWidth: element.scrollWidth,
                                    clientWidth: element.clientWidth,
                                    scrollHeight: element.scrollHeight,
                                    clientHeight: element.clientHeight,
                                    overflowX: style.overflowX,
                                    overflowY: style.overflowY,
                                    scrollbarWidth: style.scrollbarWidth,
                                    scrollbarGutter: style.scrollbarGutter,
                                    userSelect: style.userSelect
                                };
                            });

                            return JSON.stringify({
                                viewportWidth,
                                readerCount: readers.length,
                                issues,
                                readers
                            });
                        }");

                    using var document = JsonDocument.Parse(readerJson);
                    var root = document.RootElement;
                    root.GetProperty("readerCount").GetInt32().Should().BeGreaterThan(0, $"screenshot: {screenshotPath}; snapshot: {readerJson}");
                    root.GetProperty("issues").EnumerateArray().Should().BeEmpty($"screenshot: {screenshotPath}; snapshot: {readerJson}");
                }
                catch (Exception ex)
                {
                    failures.Add($"{route.Name} / {viewport.Name}: {ex}");
                }
            }
        }

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task Overview_Action_Surfaces_Should_Not_Overlap_At_App_Browser_Size()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("app-browser-999", 999, 1270);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/?uiProfile=dense");
        await AssertOperationsDeskLayoutAsync(page, viewport.Width);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overview_Snapshot_Warning_Popover_Should_Not_Be_Clipped_By_Refresh_Status(bool english)
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("app-browser-999", 999, 1270);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await OpenInventoryLoadAsync(page, "/?uiProfile=empty", english);
        var trigger = page.GetByLabel(english ? "Show data delay information" : "顯示資料延遲說明");
        await trigger.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });
        await trigger.HoverAsync();

        await page.Locator(".refresh-status-shell .info-popover-panel").WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 5000
        });
        await page.WaitForFunctionAsync(
            "() => Number(getComputedStyle(document.querySelector('.refresh-status-shell .info-popover-panel')).opacity) > 0.9");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const shell = document.querySelector('.refresh-status-shell');
                const panel = document.querySelector('.refresh-status-shell .info-popover-panel');
                const panelRect = panel?.getBoundingClientRect();
                const shellRect = shell?.getBoundingClientRect();
                const sampleX = panelRect ? Math.round(panelRect.left + panelRect.width / 2) : 0;
                const sampleY = panelRect ? Math.round(Math.min(panelRect.bottom - 4, panelRect.top + panelRect.height / 2)) : 0;
                const hit = panelRect ? document.elementFromPoint(sampleX, sampleY) : null;
                return JSON.stringify({
                    shellContain: shell ? getComputedStyle(shell).contain : '',
                    shellOverflow: shell ? getComputedStyle(shell).overflow : '',
                    panelVisible: panel ? getComputedStyle(panel).visibility : '',
                    panelOpacity: panel ? Number(getComputedStyle(panel).opacity) : 0,
                    shellBottom: Math.round(shellRect?.bottom ?? 0),
                    panelBottom: Math.round(panelRect?.bottom ?? 0),
                    hitPopoverPanel: !!hit?.closest('.info-popover-panel'),
                    hitClass: hit?.className?.toString() ?? '',
                    panelText: panel?.textContent?.trim() ?? ''
                });
            }");

        using var document = JsonDocument.Parse(layoutJson);
        var root = document.RootElement;
        root.GetProperty("shellContain").GetString().Should().NotContain("paint", $"refresh status must not paint-clip the warning popover: {layoutJson}");
        root.GetProperty("shellOverflow").GetString().Should().Be("visible", $"warning popover must be allowed to overflow refresh status: {layoutJson}");
        root.GetProperty("panelVisible").GetString().Should().Be("visible", $"warning popover should be visible: {layoutJson}");
        root.GetProperty("panelOpacity").GetDouble().Should().BeGreaterThan(0.9, $"warning popover should be opaque while hovered: {layoutJson}");
        root.GetProperty("panelBottom").GetInt32().Should().BeGreaterThan(root.GetProperty("shellBottom").GetInt32(), $"test must cover overflow outside the refresh status shell: {layoutJson}");
        root.GetProperty("hitPopoverPanel").GetBoolean().Should().BeTrue($"warning popover must receive hit tests outside the refresh status shell: {layoutJson}");
        root.GetProperty("panelText").GetString().Should().Contain(english ? "Overview data is delayed" : "總覽資料有延遲", $"warning popover should expose the stale details: {layoutJson}");
    }

    [Fact]
    public async Task Reconnect_Modal_Status_Text_Should_Be_Centered()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("app-browser-1196", 1196, 1270);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/security?uiProfile=normal");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const modal = document.querySelector('#components-reconnect-modal');
                modal.className = 'components-reconnect-retrying';
                if (!modal.open) {
                    modal.showModal();
                }

                const body = modal.querySelector('.components-reconnect-body');
                const visibleParagraphs = Array.from(body.querySelectorAll('p'))
                    .filter(item => getComputedStyle(item).display !== 'none')
                    .map(item => {
                        const rect = item.getBoundingClientRect();
                        const bodyRect = body.getBoundingClientRect();
                        return {
                            text: item.textContent?.trim() ?? '',
                            textAlign: getComputedStyle(item).textAlign,
                            leftOffset: Math.round(rect.left - bodyRect.left),
                            rightOffset: Math.round(bodyRect.right - rect.right)
                        };
                    });

                return JSON.stringify({
                    bodyTextAlign: getComputedStyle(body).textAlign,
                    bodyJustifyItems: getComputedStyle(body).justifyItems,
                    visibleParagraphs
                });
            }");

        using var document = JsonDocument.Parse(layoutJson);
        var root = document.RootElement;
        root.GetProperty("bodyTextAlign").GetString().Should().Be("center", $"reconnect modal body should center status copy: {layoutJson}");
        root.GetProperty("bodyJustifyItems").GetString().Should().Be("center", $"reconnect modal body should center paragraph blocks: {layoutJson}");

        var paragraphs = root.GetProperty("visibleParagraphs").EnumerateArray().ToArray();
        paragraphs.Should().NotBeEmpty();
        paragraphs.Select(item => item.GetProperty("textAlign").GetString()).Should().OnlyContain(value => value == "center");
    }

    [Theory]
    [InlineData(1920, 1080, null, true)]
    [InlineData(1920, 1080, 617, true)]
    [InlineData(390, 844, null, false)]
    public async Task Evaluation_Create_Suite_Form_Should_Adapt_Without_Horizontal_Overflow(
        int width,
        int height,
        int? maxFormWidth,
        bool expectSharedRow)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("evaluation", width, height));
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/evaluation?uiProfile=normal");
        if (maxFormWidth is int formWidth)
        {
            // The Linux desktop pane left 617 CSS pixels for the form.
            await page.Locator(".evaluation-create-stack").EvaluateAsync(
                "(element, width) => element.style.maxInlineSize = width + 'px'", formWidth);
        }

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const form = document.querySelector('.evaluation-form-grid');
                const fields = Array.from(form.querySelectorAll(':scope > label'));
                const bounds = fields.map(field => field.getBoundingClientRect());
                return JSON.stringify({
                    fieldCount: bounds.length,
                    fieldsShareRow: bounds.length > 0 &&
                        Math.max(...bounds.map(item => item.top)) < Math.min(...bounds.map(item => item.bottom)),
                    fieldsFit: fields.every(field => field.scrollWidth <= field.clientWidth + 1),
                    columns: getComputedStyle(form).gridTemplateColumns,
                    fieldRows: bounds.map(item => item.top),
                    formScrollWidth: form.scrollWidth,
                    formClientWidth: form.clientWidth,
                    caseScrollWidth: document.querySelector('.evaluation-case-grid')?.scrollWidth ?? 0,
                    caseClientWidth: document.querySelector('.evaluation-case-grid')?.clientWidth ?? 0,
                    workspaceScrollWidth: document.querySelector('.evaluation-split-layout')?.scrollWidth ?? 0,
                    workspaceClientWidth: document.querySelector('.evaluation-split-layout')?.clientWidth ?? 0
                });
            }");

        using var document = JsonDocument.Parse(layoutJson);
        document.RootElement.GetProperty("fieldCount").GetInt32().Should().Be(4);
        document.RootElement.GetProperty("fieldsShareRow").GetBoolean().Should().Be(expectSharedRow, layoutJson);
        document.RootElement.GetProperty("fieldsFit").GetBoolean().Should().BeTrue(layoutJson);
        if (maxFormWidth is int expectedWidth)
        {
            document.RootElement.GetProperty("formClientWidth").GetInt32().Should().Be(expectedWidth, layoutJson);
        }
        document.RootElement.GetProperty("formScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("formClientWidth").GetInt32() + 1);
        document.RootElement.GetProperty("caseScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("caseClientWidth").GetInt32() + 1);
        document.RootElement.GetProperty("workspaceScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("workspaceClientWidth").GetInt32() + 1);
    }

    [Fact]
    public async Task Sources_Create_Panel_Should_Finish_Before_Workspace_Section_Starts()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/sources?uiProfile=normal");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                panelBottom: Math.round(document.querySelector('#source-config-panel')?.getBoundingClientRect().bottom ?? 0),
                actionBottom: Math.round(document.querySelector('#source-config-panel .inline-actions')?.getBoundingClientRect().bottom ?? 0),
                workspaceTop: Math.round(document.querySelector('.sources-workspace-section')?.getBoundingClientRect().top ?? 0)
            })");

        using var document = JsonDocument.Parse(layoutJson);
        var panelBottom = document.RootElement.GetProperty("panelBottom").GetInt32();
        var actionBottom = document.RootElement.GetProperty("actionBottom").GetInt32();
        var workspaceTop = document.RootElement.GetProperty("workspaceTop").GetInt32();

        panelBottom.Should().BeGreaterThanOrEqualTo(actionBottom - 1);
        workspaceTop.Should().BeGreaterThanOrEqualTo(panelBottom - 1);
    }

    [Fact]
    public async Task Evaluation_Create_Form_Should_Finish_Before_Workspace_Section_Starts()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/evaluation?uiProfile=normal");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                formBottom: Math.round(document.querySelector('#evaluation-suite-form')?.getBoundingClientRect().bottom ?? 0),
                actionBottom: Math.round(document.querySelector('#evaluation-suite-form .inline-actions')?.getBoundingClientRect().bottom ?? 0),
                workspaceTop: Math.round(document.querySelector('.evaluation-workspace-section')?.getBoundingClientRect().top ?? 0)
            })");

        using var document = JsonDocument.Parse(layoutJson);
        var formBottom = document.RootElement.GetProperty("formBottom").GetInt32();
        var actionBottom = document.RootElement.GetProperty("actionBottom").GetInt32();
        var workspaceTop = document.RootElement.GetProperty("workspaceTop").GetInt32();

        formBottom.Should().BeGreaterThanOrEqualTo(actionBottom - 1);
        workspaceTop.Should().BeGreaterThanOrEqualTo(formBottom - 1);
    }

    [Fact]
    public async Task Evaluation_Create_Suite_Should_Show_Client_Validation_For_Missing_Required_Fields()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/evaluation?uiProfile=normal");

        await page.GetByRole(AriaRole.Button, new() { Name = "建立評測集" }).ClickAsync();

        var summary = page.Locator(".validation-summary");
        await summary.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        var text = await summary.InnerTextAsync();
        text.Should().Contain("請填寫評測組名稱");
        text.Should().Contain("請填寫案例標籤");
        text.Should().Contain("請填寫查詢字串");
        text.Should().Contain("請提供至少一個預期外部鍵");
    }

    [Fact]
    public async Task Copy_Action_Should_Show_Resolved_Toast_Message()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        await context.GrantPermissionsAsync(new[] { "clipboard-write" }, new BrowserContextGrantPermissionsOptions
        {
            Origin = _fixture.BaseUri.GetLeftPart(UriPartial.Authority)
        });
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/logs?uiProfile=normal");
        await page.Locator(".data-table-clickable tbody tr").First.ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "複製 JSON" }).ClickAsync();

        try
        {
            var toast = page.Locator(".toast").First;
            await toast.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = 15000
            });

            var text = await toast.InnerTextAsync();
            text.Should().Contain("已複製日誌 #");
            text.Should().NotContain("_message");
        }
        catch
        {
            await RecordClipboardFailureCapabilityAsync(page);
            throw;
        }
    }

    [Fact]
    public async Task Login_Page_Display_Copy_Should_Not_Be_User_Selectable()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await page.GotoAsync(new Uri(_fixture.BaseUri, "/login?error=invalid").ToString());
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        var stylesJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                title: getComputedStyle(document.querySelector('.login-title') ?? document.body).userSelect,
                cardTitle: getComputedStyle(document.querySelector('.login-card-title') ?? document.body).userSelect,
                chip: getComputedStyle(document.querySelector('.login-chip') ?? document.body).userSelect,
                footer: getComputedStyle(document.querySelector('.login-footer') ?? document.body).userSelect,
                usernameInput: getComputedStyle(document.querySelector('input[name=""Username""]') ?? document.body).userSelect,
                error: getComputedStyle(document.querySelector('#login-error') ?? document.body).userSelect
            })");

        using var document = JsonDocument.Parse(stylesJson);
        document.RootElement.GetProperty("title").GetString().Should().Be("none");
        document.RootElement.GetProperty("cardTitle").GetString().Should().Be("none");
        document.RootElement.GetProperty("chip").GetString().Should().Be("none");
        document.RootElement.GetProperty("footer").GetString().Should().Be("none");
        document.RootElement.GetProperty("usernameInput").GetString().Should().NotBe("none");
        document.RootElement.GetProperty("error").GetString().Should().NotBe("none");

        var footerVersion = await page.Locator(".login-footer-version").InnerTextAsync();
        footerVersion.Should().StartWith("UI v");
        footerVersion.Should().NotContain("vv");
    }

    [Fact]
    public async Task Login_Page_Highlights_Should_Stack_And_Center_In_Narrow_Desktop()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("login-narrow-desktop", 1031, 1270);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await page.GotoAsync(new Uri(_fixture.BaseUri, "/login").ToString());
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const viewportWidth = window.innerWidth;
                const scene = document.querySelector('.login-scene')?.getBoundingClientRect();
                const brand = document.querySelector('.login-brand-panel')?.getBoundingClientRect();
                const card = document.querySelector('.login-card')?.getBoundingClientRect();
                const chipRow = document.querySelector('.login-chip-row')?.getBoundingClientRect();
                const title = document.querySelector('.login-title');
                const highlights = Array.from(document.querySelectorAll('.login-highlight')).map(item => {
                    const rect = item.getBoundingClientRect();
                    return {
                        left: Math.round(rect.left),
                        top: Math.round(rect.top),
                        bottom: Math.round(rect.bottom),
                        width: Math.round(rect.width)
                    };
                });

                return JSON.stringify({
                    viewportWidth,
                    scene: scene ? {
                        left: Math.round(scene.left),
                        right: Math.round(scene.right),
                        width: Math.round(scene.width)
                    } : null,
                    brand: brand ? {
                        left: Math.round(brand.left),
                        right: Math.round(brand.right),
                        width: Math.round(brand.width)
                    } : null,
                    card: card ? {
                        left: Math.round(card.left),
                        right: Math.round(card.right),
                        width: Math.round(card.width)
                    } : null,
                    chipRow: chipRow ? {
                        left: Math.round(chipRow.left),
                        right: Math.round(chipRow.right),
                        width: Math.round(chipRow.width)
                    } : null,
                    titleTextAlign: title ? getComputedStyle(title).textAlign : '',
                    highlights
                });
            }");

        using var document = JsonDocument.Parse(layoutJson);
        var root = document.RootElement;
        var scene = root.GetProperty("scene");
        var brand = root.GetProperty("brand");
        var card = root.GetProperty("card");
        var chipRow = root.GetProperty("chipRow");
        var highlights = root.GetProperty("highlights").EnumerateArray().ToArray();

        highlights.Should().HaveCount(2);
        highlights[1].GetProperty("top").GetInt32().Should().BeGreaterThan(highlights[0].GetProperty("bottom").GetInt32());
        Math.Abs(highlights[1].GetProperty("left").GetInt32() - highlights[0].GetProperty("left").GetInt32()).Should().BeLessThanOrEqualTo(2);
        Math.Abs(highlights[1].GetProperty("width").GetInt32() - highlights[0].GetProperty("width").GetInt32()).Should().BeLessThanOrEqualTo(2);

        var viewportCenter = root.GetProperty("viewportWidth").GetInt32() / 2d;
        var sceneCenter = (scene.GetProperty("left").GetInt32() + scene.GetProperty("right").GetInt32()) / 2d;
        var brandCenter = (brand.GetProperty("left").GetInt32() + brand.GetProperty("right").GetInt32()) / 2d;
        var cardCenter = (card.GetProperty("left").GetInt32() + card.GetProperty("right").GetInt32()) / 2d;
        var chipRowCenter = (chipRow.GetProperty("left").GetInt32() + chipRow.GetProperty("right").GetInt32()) / 2d;
        Math.Abs(sceneCenter - viewportCenter).Should().BeLessThanOrEqualTo(2d);
        Math.Abs(brandCenter - sceneCenter).Should().BeLessThanOrEqualTo(2d);
        Math.Abs(cardCenter - sceneCenter).Should().BeLessThanOrEqualTo(2d);
        Math.Abs(chipRowCenter - brandCenter).Should().BeLessThanOrEqualTo(2d);
        scene.GetProperty("width").GetInt32().Should().BeLessThan(root.GetProperty("viewportWidth").GetInt32());
        card.GetProperty("width").GetInt32().Should().BeLessThan(scene.GetProperty("width").GetInt32());
        root.GetProperty("titleTextAlign").GetString().Should().Be("left");
    }

    [Fact]
    public async Task Login_Page_Should_Keep_Form_And_Footer_Reachable_In_Short_Desktop()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("login-short-desktop", 1188, 761);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await page.GotoAsync(new Uri(_fixture.BaseUri, "/login").ToString());

        var username = page.Locator(".login-form input[name='Username']");
        var password = page.Locator(".login-form input[name='Password']");
        var submit = page.Locator(".login-form button[type='submit']");
        await Expect(username).ToBeFocusedAsync();
        await Expect(username).ToBeInViewportAsync(new() { Ratio = 1 });
        await page.Keyboard.PressAsync("Tab");
        await Expect(password).ToBeFocusedAsync();
        await Expect(password).ToBeInViewportAsync(new() { Ratio = 1 });
        await page.Keyboard.PressAsync("Tab");
        await Expect(submit).ToBeFocusedAsync();
        await Expect(submit).ToBeInViewportAsync(new() { Ratio = 1 });

        await page.Keyboard.PressAsync("Control+End");
        await Expect(page.Locator(".login-footer")).ToBeInViewportAsync(new() { Ratio = 1 });
        await CaptureScreenshotAsync(page, "login-footer", DashboardUiProfile.Normal, viewport, DashboardTheme.Dark);
        var hasHorizontalOverflow = await page.EvaluateAsync<bool>(
            "() => document.documentElement.scrollWidth > window.innerWidth + 1");
        hasHorizontalOverflow.Should().BeFalse();
    }

    [Fact]
    public async Task Memories_Project_Suggestions_Should_Hide_When_Field_Loses_Focus()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/memories?uiProfile=normal");

        var projectInput = page.GetByPlaceholder("搜尋專案識別碼（支援部分文字）");
        var queryInput = page.GetByPlaceholder("搜尋標題 / 摘要 / 來源參照");
        var suggestionList = page.Locator(".project-suggestion-list");

        await projectInput.ClickAsync();
        await suggestionList.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        await queryInput.ClickAsync();
        await suggestionList.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Hidden,
            Timeout = 15000
        });
    }

    [Fact]
    public async Task Memories_Return_To_Current_Project_Should_Not_Backfill_Project_Input_When_No_Explicit_Project_Was_Selected()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/memories?uiProfile=normal");

        var projectInput = page.GetByPlaceholder("搜尋專案識別碼（支援部分文字）");
        projectInput.Should().NotBeNull();

        (await projectInput.InputValueAsync()).Should().BeEmpty();

        await page.GetByRole(AriaRole.Button, new() { Name = "查看共用綜合層" }).ClickAsync();
        await page.WaitForTimeoutAsync(400);

        await page.GetByRole(AriaRole.Button, new() { Name = "回到目前專案" }).ClickAsync();
        await page.WaitForTimeoutAsync(400);

        (await projectInput.InputValueAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Memories_Return_To_Current_Project_Should_Restore_Explicit_Project_Filter_When_One_Was_Selected()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/memories?uiProfile=normal");

        var projectInput = page.GetByPlaceholder("搜尋專案識別碼（支援部分文字）");
        await projectInput.ClickAsync();
        await page.Locator(".project-suggestion-item").First.ClickAsync();
        await page.WaitForTimeoutAsync(400);
        var selectedProjectId = await projectInput.InputValueAsync();
        selectedProjectId.Should().NotBeNullOrWhiteSpace();

        await page.GetByRole(AriaRole.Button, new() { Name = "查看共用綜合層" }).ClickAsync();
        await page.WaitForTimeoutAsync(400);

        await page.GetByRole(AriaRole.Button, new() { Name = "回到目前專案" }).ClickAsync();
        await page.WaitForTimeoutAsync(400);

        (await projectInput.InputValueAsync()).Should().Be(selectedProjectId);
    }

    [Fact]
    public async Task Memories_Scope_Shortcuts_Should_Be_Mutually_Exclusive()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/memories?uiProfile=normal");

        var viewSharedButton = page.GetByRole(AriaRole.Button, new() { Name = "查看共用綜合層" });
        var returnButton = page.GetByRole(AriaRole.Button, new() { Name = "回到目前專案" });

        (await viewSharedButton.CountAsync()).Should().Be(1);
        (await returnButton.CountAsync()).Should().Be(0);

        await viewSharedButton.ClickAsync();
        await page.WaitForTimeoutAsync(400);

        (await page.GetByRole(AriaRole.Button, new() { Name = "查看共用綜合層" }).CountAsync()).Should().Be(0);
        (await page.GetByRole(AriaRole.Button, new() { Name = "回到目前專案" }).CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Memories_Project_Suggestion_Field_Should_Not_Overflow_On_Fhd_Viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("fhd-1080p", 1920, 1080);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/memories?uiProfile=dense");

        var projectInput = page.GetByPlaceholder("搜尋專案識別碼（支援部分文字）");
        var suggestionList = page.Locator(".project-suggestion-list");

        await projectInput.ClickAsync();
        await suggestionList.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                fieldWidth: Math.round(document.querySelector('.project-suggestion-field')?.getBoundingClientRect().width ?? 0),
                listWidth: Math.round(document.querySelector('.project-suggestion-list')?.getBoundingClientRect().width ?? 0),
                fieldRight: Math.round(document.querySelector('.project-suggestion-field')?.getBoundingClientRect().right ?? 0),
                listRight: Math.round(document.querySelector('.project-suggestion-list')?.getBoundingClientRect().right ?? 0),
                gridScrollWidth: document.querySelector('.memories-filter-grid')?.scrollWidth ?? 0,
                gridClientWidth: document.querySelector('.memories-filter-grid')?.clientWidth ?? 0
            })");

        using var document = JsonDocument.Parse(layoutJson);
        document.RootElement.GetProperty("fieldWidth").GetInt32().Should().BeGreaterThan(0);
        document.RootElement.GetProperty("listWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("fieldWidth").GetInt32() + 1);
        document.RootElement.GetProperty("listRight").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("fieldRight").GetInt32() + 1);
        document.RootElement.GetProperty("gridScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("gridClientWidth").GetInt32() + 1);
    }

    [Fact]
    public async Task Memories_Filter_Should_Keep_Quick_And_Advanced_Rows_Inside_Fhd_Viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("fhd-1080p", 1920, 1080);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/memories?uiProfile=dense");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                quickRows: [...new Set(Array.from(document.querySelectorAll('.memories-filter-grid > *'))
                    .map(node => Math.round(node.getBoundingClientRect().top)))].length,
                gridScrollWidth: document.querySelector('.memories-filter-grid')?.scrollWidth ?? 0,
                gridClientWidth: document.querySelector('.memories-filter-grid')?.clientWidth ?? 0,
                advancedOpen: document.querySelector('.memories-filter-panel .filter-advanced')?.open ?? false,
                advancedScrollWidth: document.querySelector('.memories-advanced-filter-grid')?.scrollWidth ?? 0,
                advancedClientWidth: document.querySelector('.memories-advanced-filter-grid')?.clientWidth ?? 0
            })");

        using var document = JsonDocument.Parse(layoutJson);
        document.RootElement.GetProperty("quickRows").GetInt32().Should().BeLessThanOrEqualTo(2);
        document.RootElement.GetProperty("advancedOpen").GetBoolean().Should().BeFalse();
        await page.Locator(".filter-advanced summary").ClickAsync();
        (await page.GetByLabel("來源類型", new() { Exact = true }).IsVisibleAsync()).Should().BeTrue();
        document.RootElement.GetProperty("gridScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("gridClientWidth").GetInt32() + 1);
        document.RootElement.GetProperty("advancedScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("advancedClientWidth").GetInt32() + 1);
    }

    [Fact]
    public async Task Memories_Table_Should_Keep_Localized_Timestamps_And_Compact_Row_Height_After_Reload()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/memories?uiProfile=dense");

        var firstUpdatedCell = page.Locator(".memories-table tbody tr td:last-child").First;
        await firstUpdatedCell.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        var initialUpdatedText = (await firstUpdatedCell.InnerTextAsync()).Trim();
        initialUpdatedText.Should().NotBeNullOrWhiteSpace();
        initialUpdatedText.Should().NotContain("UTC");
        initialUpdatedText.Should().NotContain("GMT");
        initialUpdatedText.Should().MatchRegex(@"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}$");

        await page.GetByRole(AriaRole.Button, new() { Name = "查看共用綜合層" }).ClickAsync();
        await page.WaitForTimeoutAsync(500);

        var refreshedUpdatedText = (await firstUpdatedCell.InnerTextAsync()).Trim();
        refreshedUpdatedText.Should().NotBeNullOrWhiteSpace();
        refreshedUpdatedText.Should().NotContain("UTC");
        refreshedUpdatedText.Should().NotContain("GMT");
        refreshedUpdatedText.Should().MatchRegex(@"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}$");

        var rowHeights = await page.EvaluateAsync<double[]>(
            "() => Array.from(document.querySelectorAll('.memories-table tbody tr')).slice(0, 4).map(row => row.getBoundingClientRect().height)");

        rowHeights.Should().NotBeEmpty();
        rowHeights.Max().Should().BeLessThan(140d);
    }

    [Fact]
    public async Task Discussions_Should_Keep_Filterable_Paginated_List_And_Independent_Scrollable_Detail()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/discussions?uiProfile=dense");
        var listItems = page.Locator(".discussion-list-item");
        await listItems.First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
        (await page.GetByText("我的專案", new() { Exact = true }).CountAsync()).Should().Be(0);
        (await listItems.CountAsync()).Should().Be(15);

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                listOverflowY: getComputedStyle(document.querySelector('.discussion-list-scroll')).overflowY,
                detailOverflowY: getComputedStyle(document.querySelector('.discussion-message-stream')).overflowY,
                listScrollHeight: document.querySelector('.discussion-list-scroll').scrollHeight,
                listClientHeight: document.querySelector('.discussion-list-scroll').clientHeight,
                detailScrollHeight: document.querySelector('.discussion-message-stream').scrollHeight,
                detailClientHeight: document.querySelector('.discussion-message-stream').clientHeight
            })");
        using (var document = JsonDocument.Parse(layoutJson))
        {
            var root = document.RootElement;
            root.GetProperty("listOverflowY").GetString().Should().Be("auto", layoutJson);
            root.GetProperty("detailOverflowY").GetString().Should().Be("auto", layoutJson);
            root.GetProperty("listScrollHeight").GetInt32().Should().BeGreaterThan(root.GetProperty("listClientHeight").GetInt32(), layoutJson);
            root.GetProperty("detailScrollHeight").GetInt32().Should().BeGreaterThan(root.GetProperty("detailClientHeight").GetInt32(), layoutJson);
        }

        await page.GetByRole(AriaRole.Button, new() { Name = "下一頁" }).ClickAsync();
        await Expect(listItems).ToHaveCountAsync(3);
        await page.GetByLabel("搜尋討論").FillAsync("API contract 18");
        await Expect(listItems).ToHaveCountAsync(1);
        await Expect(listItems.First).ToContainTextAsync("API contract 18");
    }

    [Fact]
    public async Task Memories_Should_Open_Exact_Historical_Body_And_Clear_It_On_Scope_Change()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("desktop", 1440, 900));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/memories?uiProfile=dense");

        await page.Locator(".memories-select-button").First.ClickAsync();
        var history = page.GetByRole(AriaRole.Region, new() { Name = "版本紀錄", Exact = true });
        await history.GetByRole(AriaRole.Button, new() { Name = "下一頁", Exact = true }).ClickAsync();
        await history.GetByText("第 2 頁，共 7 筆", new() { Exact = true }).WaitForAsync();
        var readers = history.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^讀取版本 ") });
        (await readers.CountAsync()).Should().Be(2);
        await readers.First.ClickAsync();
        var body = page.GetByRole(AriaRole.Region, new() { Name = "歷史版本內容" });
        await body.WaitForAsync();
        (await body.InnerTextAsync()).Should().Contain("歷史版本內容 ");
        await body.GetByRole(AriaRole.Button, new() { Name = "關閉歷史內容" }).ClickAsync();
        await body.WaitForAsync(new() { State = WaitForSelectorState.Detached });

        await history.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^讀取版本 ") }).First.ClickAsync();
        await body.WaitForAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "查看共用綜合層", Exact = true }).ClickAsync();
        await body.WaitForAsync(new() { State = WaitForSelectorState.Detached });
    }

    [Fact]
    public async Task Memories_Detail_Readers_Should_Frame_Long_Content_And_Keep_Copyable_Text_On_Desktop_And_TabS7()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewports = new[]
        {
            new DashboardViewport("1080p", 1920, 1080),
            new DashboardViewport("reported-desktop", 1668, 792),
            new DashboardViewport("tab-s7-portrait", 800, 1280)
        };

        await using var context = await _fixture.CreateContextAsync(viewports[0]);
        await context.GrantPermissionsAsync(new[] { "clipboard-write" }, new BrowserContextGrantPermissionsOptions
        {
            Origin = _fixture.BaseUri.GetLeftPart(UriPartial.Authority)
        });
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/memories?uiProfile=dense");
        await page.Locator(".memories-table tbody tr").First.ClickAsync();
        await page.Locator(".memory-detail-content-reader .detail-reader-body").WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });
        await page.Locator(".memory-chunk-card .chunk-reader-body").First.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        foreach (var viewport in viewports)
        {
            await page.SetViewportSizeAsync(viewport.Width, viewport.Height);
            await page.WaitForTimeoutAsync(250);

            var layoutJson = await page.EvaluateAsync<string>(
                @"() => {
                    const root = document.documentElement;
                    const detailShell = document.querySelector('.memory-detail-shell');
                    const contentReader = document.querySelector('.memory-detail-content-reader .detail-reader-body');
                    const chunkReader = document.querySelector('.memory-chunk-card .chunk-reader-body');
                    const revisionSection = Array.from(document.querySelectorAll('.memory-detail-section'))
                        .find(section => section.textContent?.includes('版本紀錄'));
                    const chunkSection = Array.from(document.querySelectorAll('.memory-detail-section'))
                        .find(section => section.textContent?.includes('內容片段'));
                    const rectOf = element => {
                        const rect = element?.getBoundingClientRect();
                        return rect ? {
                            top: Math.round(rect.top),
                            bottom: Math.round(rect.bottom),
                            height: Math.round(rect.height),
                            width: Math.round(rect.width)
                        } : null;
                    };

                    return JSON.stringify({
                        viewportWidth: window.innerWidth,
                        documentScrollWidth: root.scrollWidth,
                        bodyScrollWidth: document.body.scrollWidth,
                        detailShell: {
                            scrollHeight: detailShell?.scrollHeight ?? 0,
                            clientHeight: detailShell?.clientHeight ?? 0,
                            overflowY: detailShell ? getComputedStyle(detailShell).overflowY : '',
                            scrollbarGutter: detailShell ? getComputedStyle(detailShell).scrollbarGutter : ''
                        },
                        contentReader: {
                            scrollWidth: contentReader?.scrollWidth ?? 0,
                            clientWidth: contentReader?.clientWidth ?? 0,
                            scrollHeight: contentReader?.scrollHeight ?? 0,
                            clientHeight: contentReader?.clientHeight ?? 0,
                            overflowX: contentReader ? getComputedStyle(contentReader).overflowX : '',
                            overflowY: contentReader ? getComputedStyle(contentReader).overflowY : '',
                            userSelect: contentReader ? getComputedStyle(contentReader).userSelect : '',
                            scrollbarGutter: contentReader ? getComputedStyle(contentReader).scrollbarGutter : '',
                            maxHeight: contentReader ? getComputedStyle(contentReader).maxHeight : ''
                        },
                        chunkReader: {
                            scrollHeight: chunkReader?.scrollHeight ?? 0,
                            clientHeight: chunkReader?.clientHeight ?? 0,
                            overflowY: chunkReader ? getComputedStyle(chunkReader).overflowY : '',
                            userSelect: chunkReader ? getComputedStyle(chunkReader).userSelect : '',
                            maxHeight: chunkReader ? getComputedStyle(chunkReader).maxHeight : ''
                        },
                        revisionRect: rectOf(revisionSection),
                        chunkRect: rectOf(chunkSection)
                    });
                }");

            using var document = JsonDocument.Parse(layoutJson);
            var root = document.RootElement;
            root.GetProperty("documentScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, layoutJson);
            root.GetProperty("bodyScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, layoutJson);

            if (viewport.Width > 1024)
            {
                var detailShell = root.GetProperty("detailShell");
                detailShell.GetProperty("overflowY").GetString().Should().Be("auto", layoutJson);
                detailShell.GetProperty("scrollbarGutter").GetString().Should().Contain("stable", layoutJson);
                detailShell.GetProperty("scrollHeight").GetInt32().Should().BeGreaterThan(
                    detailShell.GetProperty("clientHeight").GetInt32(),
                    "the full memory detail must remain reachable by scrolling its visible panel at {0}",
                    viewport.Name);
            }

            var contentReader = root.GetProperty("contentReader");
            contentReader.GetProperty("overflowX").GetString().Should().Be("auto", layoutJson);
            contentReader.GetProperty("overflowY").GetString().Should().Be("auto", layoutJson);
            contentReader.GetProperty("userSelect").GetString().Should().NotBe("none", layoutJson);
            contentReader.GetProperty("scrollbarGutter").GetString().Should().Contain("stable", layoutJson);
            contentReader.GetProperty("maxHeight").GetString().Should().NotBe("none", layoutJson);
            contentReader.GetProperty("clientHeight").GetInt32().Should().BeGreaterThan(120, layoutJson);
            contentReader.GetProperty("scrollWidth").GetInt32().Should().BeGreaterThanOrEqualTo(contentReader.GetProperty("clientWidth").GetInt32(), layoutJson);

            var chunkReader = root.GetProperty("chunkReader");
            chunkReader.GetProperty("overflowY").GetString().Should().Be("auto", layoutJson);
            chunkReader.GetProperty("userSelect").GetString().Should().NotBe("none", layoutJson);
            chunkReader.GetProperty("maxHeight").GetString().Should().NotBe("none", layoutJson);
            chunkReader.GetProperty("clientHeight").GetInt32().Should().BeGreaterThan(80, layoutJson);

            var revisionBottom = root.GetProperty("revisionRect").GetProperty("bottom").GetInt32();
            var chunkTop = root.GetProperty("chunkRect").GetProperty("top").GetInt32();
            revisionBottom.Should().BeLessThanOrEqualTo(chunkTop, layoutJson);
        }

        await page.GetByRole(AriaRole.Button, new() { Name = "複製內容" }).ClickAsync();
        try
        {
            var toast = page.Locator(".toast").First;
            await toast.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = 15000
            });
            (await toast.InnerTextAsync()).Should().Be("已複製記憶內容。");
        }
        catch
        {
            await RecordClipboardFailureCapabilityAsync(page);
            throw;
        }
    }

    [Fact]
    public async Task Retention_Workspace_Should_Stack_And_Keep_Table_Scroll_Ownership_When_Sidebar_Reduces_Content_Width()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewports = new[]
        {
            new DashboardViewport("high-dpi-desktop", 1440, 900),
            new DashboardViewport("reported-mid-width", 1225, 768),
            new DashboardViewport("tab-s7-landscape", 1280, 800),
            new DashboardViewport("tab-s7-portrait", 800, 1280)
        };

        await using var context = await _fixture.CreateContextAsync(viewports[0]);
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/retention?uiProfile=dense");
        await page.GetByRole(AriaRole.Heading, new() { Name = "記憶整理" })
            .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
        if (await page.Locator(".retention-table-shell").CountAsync() == 0)
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "產生整理清單" }).ClickAsync();
            await page.Locator(".retention-table-shell").WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = 20000
            });
        }

        foreach (var viewport in viewports)
        {
            await page.SetViewportSizeAsync(viewport.Width, viewport.Height);
            await page.WaitForTimeoutAsync(250);

            var layoutJson = await page.EvaluateAsync<string>(
                @"() => {
                    const root = document.documentElement;
                    const workspace = document.querySelector('.retention-workspace-layout');
                    const tableShell = document.querySelector('.retention-table-shell');
                    const detail = document.querySelector('.retention-detail-panel');
                    const list = document.querySelector('.retention-list-panel');
                    const detailScroll = document.querySelector('.retention-detail-scroll-shell');
                    const textarea = document.querySelector('.retention-note-field textarea');
                    const rectOf = element => {
                        const rect = element?.getBoundingClientRect();
                        return rect ? {
                            left: Math.round(rect.left),
                            right: Math.round(rect.right),
                            top: Math.round(rect.top),
                            bottom: Math.round(rect.bottom),
                            width: Math.round(rect.width),
                            height: Math.round(rect.height)
                        } : null;
                    };

                    return JSON.stringify({
                        viewportWidth: window.innerWidth,
                        bodyScrollWidth: document.body.scrollWidth,
                        documentScrollWidth: root.scrollWidth,
                        workspaceScrollWidth: workspace?.scrollWidth ?? 0,
                        workspaceClientWidth: workspace?.clientWidth ?? 0,
                        workspaceColumns: workspace ? getComputedStyle(workspace).gridTemplateColumns : '',
                        list: rectOf(list),
                        detail: rectOf(detail),
                        tableShell: {
                            scrollHeight: tableShell?.scrollHeight ?? 0,
                            clientHeight: tableShell?.clientHeight ?? 0,
                            scrollWidth: tableShell?.scrollWidth ?? 0,
                            clientWidth: tableShell?.clientWidth ?? 0,
                            overflowX: tableShell ? getComputedStyle(tableShell).overflowX : '',
                            overflowY: tableShell ? getComputedStyle(tableShell).overflowY : '',
                            scrollbarGutter: tableShell ? getComputedStyle(tableShell).scrollbarGutter : ''
                        },
                        detailScroll: {
                            overflowY: detailScroll ? getComputedStyle(detailScroll).overflowY : '',
                            scrollbarGutter: detailScroll ? getComputedStyle(detailScroll).scrollbarGutter : ''
                        },
                        textarea: {
                            height: Math.round(textarea?.getBoundingClientRect().height ?? 0),
                            overflowY: textarea ? getComputedStyle(textarea).overflowY : ''
                        }
                    });
                }");

            using var document = JsonDocument.Parse(layoutJson);
            var root = document.RootElement;
            root.GetProperty("documentScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, layoutJson);
            root.GetProperty("bodyScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, layoutJson);
            root.GetProperty("workspaceScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("workspaceClientWidth").GetInt32() + 1, layoutJson);

            var list = root.GetProperty("list");
            var detail = root.GetProperty("detail");
            list.GetProperty("right").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, layoutJson);
            detail.GetProperty("right").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1, layoutJson);
            list.GetProperty("bottom").GetInt32().Should().BeLessThanOrEqualTo(detail.GetProperty("top").GetInt32(), layoutJson);

            var tableShell = root.GetProperty("tableShell");
            tableShell.GetProperty("overflowX").GetString().Should().Be("auto", layoutJson);
            tableShell.GetProperty("overflowY").GetString().Should().Be("auto", layoutJson);
            tableShell.GetProperty("scrollbarGutter").GetString().Should().Contain("stable", layoutJson);
            tableShell.GetProperty("clientHeight").GetInt32().Should().BeGreaterThan(240, layoutJson);

            var detailScroll = root.GetProperty("detailScroll");
            detailScroll.GetProperty("overflowY").GetString().Should().Be("auto", layoutJson);
            detailScroll.GetProperty("scrollbarGutter").GetString().Should().Contain("stable", layoutJson);

            var textarea = root.GetProperty("textarea");
            textarea.GetProperty("height").GetInt32().Should().BeLessThan(220, layoutJson);
            textarea.GetProperty("overflowY").GetString().Should().Be("auto", layoutJson);
        }
    }

    [Fact]
    public async Task Graph_Node_Selection_Should_Update_Detail_Panel()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=dense");

        var nodes = page.Locator(".graph-view-node");
        await nodes.Nth(1).WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        var expectedTitle = await nodes.Nth(1).Locator(".graph-node-title").TextContentAsync();
        expectedTitle.Should().NotBeNullOrWhiteSpace();
        await nodes.Nth(1).Locator("circle").ClickAsync();
        await page.WaitForFunctionAsync(
            "(title) => document.querySelector('.graph-detail-panel')?.innerText?.includes(title) === true",
            expectedTitle);

        var detailPanel = page.Locator(".graph-detail-panel");
        var detailText = await detailPanel.InnerTextAsync();
        detailText.Should().Contain(expectedTitle);

        var className = await nodes.Nth(1).GetAttributeAsync("class");
        className.Should().NotBeNull();
        className.Should().MatchRegex("selected");
    }

    [Fact]
    public async Task Graph_Dense_Layout_Should_Avoid_Node_Overlap_On_Desktop()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=dense");
        await page.WaitForFunctionAsync("() => (document.querySelectorAll('.graph-view-node').length ?? 0) >= 4");

        var overlapJson = await page.EvaluateAsync<string>(
            @"() => {
                const nodes = Array.from(document.querySelectorAll('.graph-view-node circle')).map(node => {
                    const rect = node.getBoundingClientRect();
                    return {
                        left: rect.left,
                        top: rect.top,
                        right: rect.right,
                        bottom: rect.bottom,
                        width: rect.width,
                        height: rect.height
                    };
                });

                let maxIntersectionArea = 0;
                for (let i = 0; i < nodes.length; i += 1) {
                    for (let j = i + 1; j < nodes.length; j += 1) {
                        const left = Math.max(nodes[i].left, nodes[j].left);
                        const right = Math.min(nodes[i].right, nodes[j].right);
                        const top = Math.max(nodes[i].top, nodes[j].top);
                        const bottom = Math.min(nodes[i].bottom, nodes[j].bottom);
                        if (right > left && bottom > top) {
                            maxIntersectionArea = Math.max(maxIntersectionArea, (right - left) * (bottom - top));
                        }
                    }
                }

                return JSON.stringify({
                    count: nodes.length,
                    maxIntersectionArea
                });
            }");

        using var document = JsonDocument.Parse(overlapJson);
        document.RootElement.GetProperty("count").GetInt32().Should().BeGreaterThanOrEqualTo(4);
        document.RootElement.GetProperty("maxIntersectionArea").GetDouble().Should().BeLessThan(8);
    }

    [Fact]
    public async Task Graph_Filter_Toggles_Should_Keep_Checkbox_And_Text_On_One_Line()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=graphdemo");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const labels = ['顯示相似關聯', '一併讀取綜合層'].map(text => {
                    const label = Array.from(document.querySelectorAll('.graph-filter-stack > .toggle-field'))
                        .find(item => item.textContent?.includes(text));
                    const input = label?.querySelector('input[type=""checkbox""]')?.getBoundingClientRect();
                    const captionElement = label?.querySelector('span');
                    const caption = captionElement?.getBoundingClientRect();
                    const range = document.createRange();
                    if (captionElement) range.selectNodeContents(captionElement);
                    const textRects = Array.from(range.getClientRects()).filter(rect => rect.width > 0 && rect.height > 0);
                    return {
                        text,
                        display: label ? getComputedStyle(label).display : '',
                        inputCenterY: input ? input.top + (input.height / 2) : 0,
                        captionCenterY: caption ? caption.top + (caption.height / 2) : 0,
                        inputRight: input?.right ?? 0,
                        captionLeft: caption?.left ?? 0,
                        captionFitsOnOneLine: textRects.length > 0 &&
                            Math.max(...textRects.map(rect => rect.top)) < Math.min(...textRects.map(rect => rect.bottom)) &&
                            textRects.every(rect => rect.right <= caption.right + 1)
                    };
                });

                return JSON.stringify(labels);
            }");

        using var document = JsonDocument.Parse(layoutJson);
        var labels = document.RootElement.EnumerateArray().ToArray();
        labels.Should().HaveCount(2);

        foreach (var label in labels)
        {
            label.GetProperty("display").GetString().Should().Be("flex", $"toggle layout was {layoutJson}");
            Math.Abs(label.GetProperty("inputCenterY").GetDouble() - label.GetProperty("captionCenterY").GetDouble())
                .Should().BeLessThanOrEqualTo(3d, $"toggle layout was {layoutJson}");
            label.GetProperty("captionLeft").GetDouble().Should().BeGreaterThan(label.GetProperty("inputRight").GetDouble());
            label.GetProperty("captionFitsOnOneLine").GetBoolean().Should().BeTrue(layoutJson);
        }
    }

    [Fact]
    public async Task Graph_Project_Dropdown_Should_Support_AllProjects_Integrated_View()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=dense");

        var projectSelect = page.Locator("select[aria-label='專案檢視']");
        await projectSelect.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        var optionTexts = await projectSelect.Locator("option").AllInnerTextsAsync();
        optionTexts.Should().Contain(text => text.Contains("全部專案整合視圖", StringComparison.Ordinal));
        (await projectSelect.InputValueAsync()).Should().Be("__all__");

        await projectSelect.SelectOptionAsync(AllProjectsSelectionValue());
        await page.GetByRole(AriaRole.Button, new() { Name = "更新圖譜" }).ClickAsync();

        var statusStrip = page.Locator(".graph-status-strip");
        await statusStrip.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        var statusText = await statusStrip.InnerTextAsync();
        statusText.Should().Contain("全部專案整合視圖");
    }

    [Fact]
    public async Task Graph_Mode_Info_Popover_Should_Render_Above_Graph_Panels()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=graphdemo&selected=10000000-0000-0000-0000-000000000003");

        var trigger = page.GetByRole(AriaRole.Button, new() { Name = "顯示圖譜模式說明" });
        await trigger.FocusAsync();
        await page.WaitForFunctionAsync(
            "() => getComputedStyle(document.querySelector('.page-actions .info-popover-panel')).visibility === 'visible'");
        await page.WaitForFunctionAsync(
            "() => Number(getComputedStyle(document.querySelector('.page-actions .info-popover-panel')).opacity) > 0.95");

        var overlayJson = await page.EvaluateAsync<string>(
            @"() => {
                const panel = document.querySelector('.page-actions .info-popover-panel');
                const rect = panel?.getBoundingClientRect();
                const x = Math.round((rect?.left ?? 0) + ((rect?.width ?? 0) / 2));
                const y = Math.round((rect?.top ?? 0) + ((rect?.height ?? 0) / 2));
                const topElement = document.elementFromPoint(x, y);
                const header = document.querySelector('.page-header');
                const actions = document.querySelector('.page-actions');
                const popover = document.querySelector('.page-actions .info-popover');

                return JSON.stringify({
                    visible: panel ? getComputedStyle(panel).visibility : '',
                    opacity: panel ? Number(getComputedStyle(panel).opacity) : 0,
                    panelTop: Math.round(rect?.top ?? 0),
                    panelBottom: Math.round(rect?.bottom ?? 0),
                    panelHeight: Math.round(rect?.height ?? 0),
                    topElementClass: topElement?.className?.toString() ?? '',
                    topElementTag: topElement?.tagName ?? '',
                    isPanelOnTop: !!topElement?.closest?.('.info-popover-panel'),
                    headerZIndex: header ? getComputedStyle(header).zIndex : '',
                    actionsZIndex: actions ? getComputedStyle(actions).zIndex : '',
                    popoverZIndex: popover ? getComputedStyle(popover).zIndex : '',
                    graphWorkspaceTop: Math.round(document.querySelector('.graph-workspace')?.getBoundingClientRect().top ?? 0)
                });
            }");

        using var document = JsonDocument.Parse(overlayJson);
        var root = document.RootElement;
        root.GetProperty("visible").GetString().Should().Be("visible", $"popover layout was {overlayJson}");
        root.GetProperty("opacity").GetDouble().Should().BeGreaterThan(0.95d, $"popover layout was {overlayJson}");
        root.GetProperty("panelHeight").GetInt32().Should().BeGreaterThan(80, $"popover layout was {overlayJson}");
        root.GetProperty("panelBottom").GetInt32().Should().BeGreaterThan(root.GetProperty("graphWorkspaceTop").GetInt32());
        root.GetProperty("isPanelOnTop").GetBoolean().Should().BeTrue($"popover should not be covered by graph panels: {overlayJson}");
        var headerZIndex = int.Parse(root.GetProperty("headerZIndex").GetString()!, CultureInfo.InvariantCulture);
        var actionsZIndex = int.Parse(root.GetProperty("actionsZIndex").GetString()!, CultureInfo.InvariantCulture);
        var popoverZIndex = int.Parse(root.GetProperty("popoverZIndex").GetString()!, CultureInfo.InvariantCulture);
        headerZIndex.Should().BeGreaterThan(0);
        actionsZIndex.Should().BeGreaterThan(headerZIndex);
        popoverZIndex.Should().BeGreaterThan(actionsZIndex);
    }

    [Fact]
    public async Task Graph_Integrated_View_Should_Render_Project_Overview_Without_Initial_Focus_Clipping()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=dense");
        await page.WaitForFunctionAsync("() => (document.querySelectorAll('.graph-view-node').length ?? 0) >= 8");
        await page.WaitForFunctionAsync("() => Number(document.querySelector('.graph-scroll-shell')?.dataset.scale ?? 0) > 0");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const shell = document.querySelector('.graph-scroll-shell')?.getBoundingClientRect();
                const nodes = Array.from(document.querySelectorAll('.graph-view-node circle')).map(node => {
                    const rect = node.getBoundingClientRect();
                    return {
                        left: rect.left,
                        top: rect.top,
                        right: rect.right,
                        bottom: rect.bottom
                    };
                });
                const clippedCount = shell
                    ? nodes.filter(node =>
                        node.left < shell.left - 1 ||
                        node.top < shell.top - 1 ||
                        node.right > shell.right + 1 ||
                        node.bottom > shell.bottom + 1).length
                    : nodes.length;

                return JSON.stringify({
                    count: nodes.length,
                    clippedCount,
                    scale: Number(document.querySelector('.graph-scroll-shell')?.dataset.scale ?? 0),
                    statusText: document.querySelector('.graph-status-strip')?.textContent ?? '',
                    focusText: document.querySelector('.graph-detail-actions .ghost-button')?.textContent ?? ''
                });
            }");

        using var document = JsonDocument.Parse(layoutJson);
        document.RootElement.GetProperty("count").GetInt32().Should().BeGreaterThanOrEqualTo(8);
        document.RootElement.GetProperty("clippedCount").GetInt32().Should().BeLessThanOrEqualTo(2);
        document.RootElement.GetProperty("scale").GetDouble().Should().BeGreaterThan(0.48d);
        document.RootElement.GetProperty("statusText").GetString().Should().Contain("專案全圖模式");
        document.RootElement.GetProperty("focusText").GetString().Should().Contain("聚焦此節點");
        await Assertions.Expect(page.Locator("select option[value=ProjectFull]")).ToHaveTextAsync("專案全圖");
    }

    [Fact]
    public async Task Graph_Viewport_Should_Support_Wheel_Zoom_And_Pan_Commands()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=dense");
        var shell = page.Locator(".graph-scroll-shell");
        await shell.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });
        await page.WaitForFunctionAsync("() => Number(document.querySelector('.graph-scroll-shell')?.dataset.scale ?? 0) > 0");

        var box = await shell.BoundingBoxAsync();
        box.Should().NotBeNull();

        var beforeJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                scale: Number(document.querySelector('.graph-scroll-shell')?.dataset.scale ?? 0),
                panX: Number(document.querySelector('.graph-scroll-shell')?.dataset.panX ?? 0),
                panY: Number(document.querySelector('.graph-scroll-shell')?.dataset.panY ?? 0)
            })");

        await shell.EvaluateAsync(
            @"element => {
                const rect = element.getBoundingClientRect();
                element.dispatchEvent(new WheelEvent('wheel', {
                    bubbles: true,
                    cancelable: true,
                    clientX: rect.left + (rect.width / 2),
                    clientY: rect.top + (rect.height / 2),
                    deltaY: -720
                }));
            }");
        await page.WaitForTimeoutAsync(180);

        var afterZoomJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                scale: Number(document.querySelector('.graph-scroll-shell')?.dataset.scale ?? 0),
                panX: Number(document.querySelector('.graph-scroll-shell')?.dataset.panX ?? 0),
                panY: Number(document.querySelector('.graph-scroll-shell')?.dataset.panY ?? 0)
            })");

        using var beforeDocument = JsonDocument.Parse(beforeJson);
        using var afterZoomDocument = JsonDocument.Parse(afterZoomJson);
        var beforeScale = beforeDocument.RootElement.GetProperty("scale").GetDouble();
        var afterZoomScale = afterZoomDocument.RootElement.GetProperty("scale").GetDouble();
        afterZoomScale.Should().BeGreaterThan(beforeScale + 0.05d);

        await shell.EvaluateAsync("element => { window.contextHubGraph.panLeft(element); window.contextHubGraph.panDown(element); }");
        await page.WaitForTimeoutAsync(120);

        var afterPanJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                scale: Number(document.querySelector('.graph-scroll-shell')?.dataset.scale ?? 0),
                panX: Number(document.querySelector('.graph-scroll-shell')?.dataset.panX ?? 0),
                panY: Number(document.querySelector('.graph-scroll-shell')?.dataset.panY ?? 0)
            })");

        using var afterPanDocument = JsonDocument.Parse(afterPanJson);
        var afterZoomPanX = afterZoomDocument.RootElement.GetProperty("panX").GetDouble();
        var afterZoomPanY = afterZoomDocument.RootElement.GetProperty("panY").GetDouble();
        var afterPanPanX = afterPanDocument.RootElement.GetProperty("panX").GetDouble();
        var afterPanPanY = afterPanDocument.RootElement.GetProperty("panY").GetDouble();

        Math.Abs(afterPanPanX - afterZoomPanX).Should().BeGreaterThan(40);
        Math.Abs(afterPanPanY - afterZoomPanY).Should().BeGreaterThan(24);

        await shell.EvaluateAsync("element => { window.contextHubGraph.panRight(element); window.contextHubGraph.panUp(element); }");
        await page.WaitForTimeoutAsync(120);

        var afterNodePanJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                panX: Number(document.querySelector('.graph-scroll-shell')?.dataset.panX ?? 0),
                panY: Number(document.querySelector('.graph-scroll-shell')?.dataset.panY ?? 0)
            })");

        using var afterNodePanDocument = JsonDocument.Parse(afterNodePanJson);
        var afterNodePanX = afterNodePanDocument.RootElement.GetProperty("panX").GetDouble();
        var afterNodePanY = afterNodePanDocument.RootElement.GetProperty("panY").GetDouble();

        Math.Abs(afterNodePanX - afterPanPanX).Should().BeGreaterThan(32);
        Math.Abs(afterNodePanY - afterPanPanY).Should().BeGreaterThan(20);
    }

    [Fact]
    public async Task Graph_Normal_View_Should_Keep_Small_Graphs_Readable_On_First_Render()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=normal");
        await page.Locator(".graph-view-node").First.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });
        await page.WaitForFunctionAsync("() => Number(document.querySelector('.graph-scroll-shell')?.dataset.scale ?? 0) > 0");

        // The published target scale precedes the 220ms CSS paint transition.
        await page.EvaluateAsync("() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
        await page.WaitForFunctionAsync("() => { const content = document.querySelector('.graph-pan-content'); return content && content.getAnimations().every(animation => animation.playState !== 'running' && !animation.pending); }");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                scale: Number(document.querySelector('.graph-scroll-shell')?.dataset.scale ?? 0),
                nodeWidth: Math.round(document.querySelector('.graph-view-node')?.getBoundingClientRect().width ?? 0),
                nodeHeight: Math.round(document.querySelector('.graph-view-node')?.getBoundingClientRect().height ?? 0),
                circleRadius: Number(document.querySelector('.graph-view-node circle')?.getAttribute('r') ?? 0),
                titleWidth: Math.round(document.querySelector('.graph-view-node .graph-node-title')?.getBoundingClientRect().width ?? 0),
                legacyLabelCount: document.querySelectorAll('.graph-view-node-label').length,
                nodeTagName: document.querySelector('.graph-view-node')?.tagName ?? '',
                shellWidth: Math.round(document.querySelector('.graph-scroll-shell')?.getBoundingClientRect().width ?? 0),
                shellHeight: Math.round(document.querySelector('.graph-scroll-shell')?.getBoundingClientRect().height ?? 0),
                contentWidth: Math.round(document.querySelector('.graph-pan-content')?.offsetWidth ?? 0),
                contentHeight: Math.round(document.querySelector('.graph-pan-content')?.offsetHeight ?? 0),
                paintedNodes: [...document.querySelectorAll('.graph-view-node')].map(node => {
                    const circle=node.querySelector('circle'), label=node.querySelector('.graph-node-title'), hit=node.querySelector('.graph-view-node-hit');
                    const c=circle.getBoundingClientRect(), t=label.getBoundingClientRect(), h=hit.getBoundingClientRect();
                    const matrix=circle.getScreenCTM(), scale=Math.hypot(matrix.a,matrix.b);
                    const stroke=parseFloat(getComputedStyle(circle).strokeWidth)*scale;
                    const shell=document.querySelector('.graph-scroll-shell').getBoundingClientRect();
                    const contained=[c,t].every(r=>r.left-stroke/2>=shell.left-1 && r.top-stroke/2>=shell.top-1 && r.right+stroke/2<=shell.right+1 && r.bottom+stroke/2<=shell.bottom+1);
                    return {circleWidth:c.width+stroke,circleHeight:c.height+stroke,labelWidth:t.width,labelHeight:t.height,effectiveFont:parseFloat(getComputedStyle(label).fontSize)*scale,hitWidth:h.width,hitHeight:h.height,contained};
                })
            })");

        await File.WriteAllTextAsync(Path.Combine(_fixture.ArtifactDirectory, "graph-normal-painted-measurements.json"), layoutJson);
        using var document = JsonDocument.Parse(layoutJson);
        document.RootElement.GetProperty("scale").GetDouble().Should().BeGreaterThan(0.58d, $"layout was {layoutJson}");
        document.RootElement.GetProperty("nodeWidth").GetInt32().Should().BeGreaterThanOrEqualTo(28);
        document.RootElement.GetProperty("nodeHeight").GetInt32().Should().BeGreaterThanOrEqualTo(18);
        // The anchor also contains the invisible hit target; measure painted content separately.
        foreach (var node in document.RootElement.GetProperty("paintedNodes").EnumerateArray())
        {
            node.GetProperty("circleHeight").GetDouble().Should().BeInRange(18, 64);
            node.GetProperty("effectiveFont").GetDouble().Should().BeGreaterThanOrEqualTo(14);
            node.GetProperty("hitWidth").GetDouble().Should().BeGreaterThanOrEqualTo(24);
            node.GetProperty("hitHeight").GetDouble().Should().BeGreaterThanOrEqualTo(24);
            node.GetProperty("contained").GetBoolean().Should().BeTrue($"painted content was {layoutJson}");
        }
        document.RootElement.GetProperty("circleRadius").GetDouble().Should().BeGreaterThanOrEqualTo(9d);
        document.RootElement.GetProperty("titleWidth").GetInt32().Should().BeGreaterThanOrEqualTo(40);
        document.RootElement.GetProperty("legacyLabelCount").GetInt32().Should().Be(0);
        document.RootElement.GetProperty("nodeTagName").GetString().Should().Be("a");
        document.RootElement.GetProperty("shellWidth").GetInt32().Should().BeGreaterThan(360);
    }

    [Fact]
    public async Task Graph_Canvas_Should_Follow_Vital_Document_Relation_Presentation()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=graphdemo&selected=10000000-0000-0000-0000-000000000001");
        await page.WaitForFunctionAsync("() => document.querySelectorAll('.graph-view-node').length >= 8");
        await page.WaitForFunctionAsync("() => Number(document.querySelector('.graph-scroll-shell')?.dataset.scale ?? 0) > 0");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const shell = document.querySelector('.graph-scroll-shell')?.getBoundingClientRect();
                const circles = Array.from(document.querySelectorAll('.graph-view-node circle')).map(node => {
                    const rect = node.getBoundingClientRect();
                    return {
                        left: rect.left,
                        top: rect.top,
                        right: rect.right,
                        bottom: rect.bottom
                    };
                });
                const clippedCircleCount = shell
                    ? circles.filter(node =>
                        node.left < shell.left - 1 ||
                        node.top < shell.top - 1 ||
                        node.right > shell.right + 1 ||
                        node.bottom > shell.bottom + 1).length
                    : circles.length;
                const firstLine = document.querySelector('.graph-edge');

                return JSON.stringify({
                    nodeCount: document.querySelectorAll('.graph-view-node').length,
                    circleCount: document.querySelectorAll('.graph-view-node circle').length,
                    nodeTextCount: document.querySelectorAll('.graph-view-node .graph-node-title').length,
                    edgeCount: document.querySelectorAll('.graph-edge').length,
                    edgeLabelCount: document.querySelectorAll('.graph-edge-label').length,
                    markerCount: document.querySelectorAll('marker').length,
                    markerEnd: firstLine ? getComputedStyle(firstLine).markerEnd : '',
                    clippedCircleCount,
                    scale: Number(document.querySelector('.graph-scroll-shell')?.dataset.scale ?? 0)
                });
            }");

        using var document = JsonDocument.Parse(layoutJson);
        var root = document.RootElement;
        root.GetProperty("nodeCount").GetInt32().Should().BeGreaterThanOrEqualTo(8);
        root.GetProperty("circleCount").GetInt32().Should().Be(root.GetProperty("nodeCount").GetInt32());
        root.GetProperty("nodeTextCount").GetInt32().Should().Be(root.GetProperty("nodeCount").GetInt32());
        root.GetProperty("edgeCount").GetInt32().Should().BeGreaterThan(0);
        root.GetProperty("edgeLabelCount").GetInt32().Should().Be(0, $"Vital-style graph keeps relation labels in the details panel, layout was {layoutJson}");
        root.GetProperty("markerCount").GetInt32().Should().Be(0, $"Vital-style graph uses plain relationship lines, layout was {layoutJson}");
        root.GetProperty("markerEnd").GetString().Should().Be("none");
        root.GetProperty("clippedCircleCount").GetInt32().Should().BeLessThanOrEqualTo(3, $"layout was {layoutJson}");
        root.GetProperty("scale").GetDouble().Should().BeGreaterThan(0.24d);
    }

    [Fact]
    public async Task Graph_Demo_Should_Render_Precomputed_Relationship_Examples()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=graphdemo");
        await page.WaitForFunctionAsync(
            "() => document.querySelectorAll('.graph-view-node').length >= 12 && document.querySelectorAll('.graph-edge-explicit').length >= 25");

        var graphJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                nodeCount: document.querySelectorAll('.graph-view-node').length,
                edgeCount: document.querySelectorAll('.graph-edge').length,
                explicitEdgeCount: document.querySelectorAll('.graph-edge-explicit').length,
                similarEdgeCount: document.querySelectorAll('.graph-edge-similar').length,
                edgeLabelCount: document.querySelectorAll('.graph-edge-label').length,
                toolbarText: document.querySelector('.graph-toolbar')?.innerText ?? ''
            })");

        using var document = JsonDocument.Parse(graphJson);
        var root = document.RootElement;
        root.GetProperty("nodeCount").GetInt32().Should().BeGreaterThanOrEqualTo(12);
        root.GetProperty("edgeCount").GetInt32().Should().Be(25, $"demo graph should read the precomputed browser-test graph index, layout was {graphJson}");
        root.GetProperty("explicitEdgeCount").GetInt32().Should().Be(25);
        root.GetProperty("similarEdgeCount").GetInt32().Should().Be(0);
        root.GetProperty("edgeLabelCount").GetInt32().Should().Be(0);
        root.GetProperty("toolbarText").GetString().Should().Contain("25 邊");
    }

    [Fact]
    public async Task Graph_Demo_Selected_Node_Url_Should_Load_Demo_Profile_Without_Profile_Query()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?selected=10000000-0000-0000-0000-000000000003");
        await page.WaitForFunctionAsync(
            "() => document.querySelectorAll('.graph-view-node').length >= 12 && document.querySelectorAll('.graph-edge-explicit').length >= 25");

        var graphJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                nodeCount: document.querySelectorAll('.graph-view-node').length,
                edgeCount: document.querySelectorAll('.graph-edge').length,
                selectedCount: document.querySelectorAll('.graph-view-node.selected').length,
                selectedLabel: document.querySelector('.graph-view-node.selected')?.getAttribute('aria-label') ?? ''
            })");

        using var document = JsonDocument.Parse(graphJson);
        var root = document.RootElement;
        root.GetProperty("nodeCount").GetInt32().Should().BeGreaterThanOrEqualTo(12);
        root.GetProperty("edgeCount").GetInt32().Should().Be(25, $"selected demo URL should not fall back to the one-node normal profile, layout was {graphJson}");
        root.GetProperty("selectedCount").GetInt32().Should().Be(1);
        root.GetProperty("selectedLabel").GetString().Should().Contain("Memory Graph API contract");
    }

    [Fact]
    public async Task Graph_View_Toolbar_Should_Filter_And_Switch_Display_Mode()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=dense");
        await page.WaitForFunctionAsync("() => document.querySelectorAll('.graph-view-node').length >= 4");

        var initialNodeCount = await page.Locator(".graph-view-node").CountAsync();
        initialNodeCount.Should().BeGreaterThan(3);

        await page.Locator(".graph-view-search-field input").FillAsync("Dense Memory Item 05");
        await page.WaitForFunctionAsync("() => document.querySelectorAll('.graph-view-node').length === 1");

        var toolbarText = await page.Locator(".graph-view-toolbar").InnerTextAsync();
        toolbarText.Should().Contain("搜尋");
        toolbarText.Should().Contain("顯示");
        toolbarText.Should().Contain("關聯節點");

        await page.Locator(".graph-view-mode-field select").SelectOptionAsync("all");
        await page.Locator(".graph-view-search-field input").FillAsync(string.Empty);
        await page.WaitForFunctionAsync(
            "(count) => document.querySelectorAll('.graph-view-node').length >= count",
            initialNodeCount);
    }

    [Fact]
    public async Task Graph_Should_Support_Fullscreen_Expansion()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=dense");
        await page.WaitForFunctionAsync("() => document.querySelectorAll('.graph-view-node').length >= 4");

        var panel = page.Locator(".graph-canvas-panel");
        await panel.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        var beforeBox = await panel.BoundingBoxAsync();
        beforeBox.Should().NotBeNull();

        await page.GetByRole(AriaRole.Button, new() { Name = "全螢幕", Exact = true }).ClickAsync();
        await page.WaitForFunctionAsync("() => document.querySelector('.graph-canvas-panel')?.classList.contains('graph-canvas-panel-expanded') === true");

        var expandedBox = await panel.BoundingBoxAsync();
        expandedBox.Should().NotBeNull();
        var viewportJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                width: window.innerWidth,
                height: window.innerHeight
            })");
        using var viewportDocument = JsonDocument.Parse(viewportJson);
        var viewportWidth = viewportDocument.RootElement.GetProperty("width").GetDouble();
        var viewportHeight = viewportDocument.RootElement.GetProperty("height").GetDouble();

        expandedBox!.X.Should().BeLessThan(24);
        expandedBox.Y.Should().BeLessThan(24);
        expandedBox!.Width.Should().BeGreaterThan(beforeBox!.Width + 120);
        expandedBox.Width.Should().BeGreaterThan((float)(viewportWidth * 0.95d));
        expandedBox.Height.Should().BeGreaterThan((float)(viewportHeight * 0.92d));

        await page.GetByRole(AriaRole.Button, new() { Name = "收合圖表" }).ClickAsync();
        await page.WaitForFunctionAsync("() => document.querySelector('.graph-canvas-panel')?.classList.contains('graph-canvas-panel-expanded') === false");
    }

    [Fact]
    public async Task Graph_Should_Background_Refresh_Without_Resetting_Selected_Node()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=graphdemo");
        await page.WaitForFunctionAsync("() => document.querySelectorAll('.graph-view-node').length >= 8");

        var secondNode = page.Locator(".graph-view-node").Nth(1);
        await secondNode.Locator("circle").ClickAsync();
        var selectedNodeId = await secondNode.GetAttributeAsync("data-graph-node-id");
        selectedNodeId.Should().NotBeNullOrWhiteSpace();
        var firstRefreshTimestamp = await page.Locator(".refresh-status-time .client-local-time").GetAttributeAsync("data-local-iso");
        firstRefreshTimestamp.Should().NotBeNullOrWhiteSpace();

        await page.WaitForFunctionAsync(
            @"({ selectedNodeId, firstRefreshTimestamp }) => {
                const selected = document.querySelector('.graph-view-node.selected');
                const refreshedAt = document.querySelector('.refresh-status-time .client-local-time')?.getAttribute('data-local-iso');
                return selected?.getAttribute('data-graph-node-id') === selectedNodeId &&
                    refreshedAt &&
                    refreshedAt !== firstRefreshTimestamp;
            }",
            new { selectedNodeId, firstRefreshTimestamp },
            new PageWaitForFunctionOptions { Timeout = 5000 });
    }

    [Theory]
    [InlineData("app-browser-1092", 1092, 1270, true)]
    [InlineData("comment-retina-2182", 2182, 2538, false)]
    public async Task Graph_Responsive_Layout_Should_Not_Overlap_When_Focused_And_Expanded_At_App_Browser_Sizes(
        string viewportName,
        int width,
        int height,
        bool expectSingleColumn)
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport(viewportName, width, height);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/graph?uiProfile=graphdemo");
        await page.WaitForFunctionAsync("() => document.querySelectorAll('.graph-view-node').length >= 8");

        await page.Locator(".graph-view-node").First.Locator("circle").ClickAsync();
        var focusButton = page.GetByRole(AriaRole.Button, new() { Name = "聚焦此節點" });
        try
        {
            await focusButton.ClickAsync(new LocatorClickOptions { Timeout = 3000 });
        }
        catch (TimeoutException ex)
        {
            var diagnosticJson = await page.EvaluateAsync<string>(
                @"() => {
                    const rectOf = selector => {
                        const element = document.querySelector(selector);
                        if (!element) {
                            return null;
                        }

                        const rect = element.getBoundingClientRect();
                        return {
                            left: Math.round(rect.left),
                            top: Math.round(rect.top),
                            right: Math.round(rect.right),
                            bottom: Math.round(rect.bottom),
                            width: Math.round(rect.width),
                            height: Math.round(rect.height)
                        };
                    };
                    const workspace = document.querySelector('.graph-workspace');
                    const style = workspace ? getComputedStyle(workspace) : null;
                    const button = Array.from(document.querySelectorAll('button')).find(item => item.textContent?.trim() === '聚焦此節點');
                    const buttonRect = button?.getBoundingClientRect();
                    const centerX = buttonRect ? Math.round(buttonRect.left + (buttonRect.width / 2)) : 0;
                    const centerY = buttonRect ? Math.round(buttonRect.top + (buttonRect.height / 2)) : 0;
                    const blocker = document.elementFromPoint(centerX, centerY);

                    return JSON.stringify({
                        viewportWidth: window.innerWidth,
                        areas: style?.gridTemplateAreas ?? '',
                        columns: style?.gridTemplateColumns ?? '',
                        rows: style?.gridTemplateRows ?? '',
                        alignContent: style?.alignContent ?? '',
                        workspace: rectOf('.graph-workspace'),
                        filter: rectOf('.graph-filter-panel'),
                        canvas: rectOf('.graph-canvas-panel'),
                        detail: rectOf('.graph-detail-panel'),
                        shell: rectOf('.graph-scroll-shell'),
                        button: button ? rectOf('button.ghost-button') : null,
                        centerX,
                        centerY,
                        blockerTag: blocker?.tagName ?? '',
                        blockerClass: blocker?.className?.toString() ?? '',
                        blockerPanelClass: blocker?.closest('section')?.className?.toString() ?? ''
                    });
                }");
            throw new InvalidOperationException($"Graph focus action is visually blocked at {viewportName}: {diagnosticJson}", ex);
        }
        await page.GetByRole(AriaRole.Button, new() { Name = "展開二階鄰居" }).ClickAsync();
        await page.WaitForTimeoutAsync(350);

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const rectOf = selector => {
                    const element = document.querySelector(selector);
                    if (!element) {
                        return null;
                    }

                    const rect = element.getBoundingClientRect();
                    return {
                        left: Math.round(rect.left),
                        top: Math.round(rect.top),
                        right: Math.round(rect.right),
                        bottom: Math.round(rect.bottom),
                        width: Math.round(rect.width),
                        height: Math.round(rect.height)
                    };
                };
                const overlapArea = (a, b) => {
                    if (!a || !b) {
                        return 0;
                    }

                    const width = Math.max(0, Math.min(a.right, b.right) - Math.max(a.left, b.left));
                    const height = Math.max(0, Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top));
                    return Math.round(width * height);
                };

                const workspace = document.querySelector('.graph-workspace');
                const root = document.documentElement;
                const body = document.body;
                const filter = rectOf('.graph-filter-panel');
                const canvas = rectOf('.graph-canvas-panel');
                const detail = rectOf('.graph-detail-panel');
                const shell = rectOf('.graph-scroll-shell');
                const style = workspace ? getComputedStyle(workspace) : null;

                return JSON.stringify({
                    viewportWidth: window.innerWidth,
                    documentScrollWidth: root.scrollWidth,
                    bodyScrollWidth: body.scrollWidth,
                    contentScrollWidth: document.querySelector('.content')?.scrollWidth ?? 0,
                    contentClientWidth: document.querySelector('.content')?.clientWidth ?? 0,
                    areas: style?.gridTemplateAreas ?? '',
                    columns: style?.gridTemplateColumns ?? '',
                    filter,
                    canvas,
                    detail,
                    shell,
                    filterCanvasOverlap: overlapArea(filter, canvas),
                    canvasDetailOverlap: overlapArea(canvas, detail),
                    filterDetailOverlap: overlapArea(filter, detail),
                    visibleNodeCount: document.querySelectorAll('.graph-view-node').length
                });
            }");

        using var document = JsonDocument.Parse(layoutJson);
        var root = document.RootElement;
        root.GetProperty("documentScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1);
        root.GetProperty("bodyScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1);
        root.GetProperty("contentScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("contentClientWidth").GetInt32() + 1);
        root.GetProperty("visibleNodeCount").GetInt32().Should().BeGreaterThanOrEqualTo(5);
        root.GetProperty("filterCanvasOverlap").GetInt32().Should().Be(0);
        root.GetProperty("canvasDetailOverlap").GetInt32().Should().Be(0);
        root.GetProperty("filterDetailOverlap").GetInt32().Should().Be(0);
        root.GetProperty("shell").GetProperty("width").GetInt32().Should().BeGreaterThan(420);
        root.GetProperty("shell").GetProperty("right").GetInt32().Should().BeLessThanOrEqualTo(root.GetProperty("viewportWidth").GetInt32() + 1);

        if (expectSingleColumn)
        {
            root.GetProperty("areas").GetString().Should().Contain("\"filter\"");
            root.GetProperty("areas").GetString().Should().Contain("\"canvas\"");
            root.GetProperty("areas").GetString().Should().Contain("\"detail\"");
            root.GetProperty("columns").GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(1);
            root.GetProperty("canvas").GetProperty("top").GetInt32().Should().BeGreaterThan(root.GetProperty("filter").GetProperty("bottom").GetInt32());
            root.GetProperty("detail").GetProperty("top").GetInt32().Should().BeGreaterThan(root.GetProperty("canvas").GetProperty("top").GetInt32());
        }
    }

    private static string[] AllProjectsSelectionValue()
        => ["__all__"];

    [Fact]
    public async Task Sources_Page_Should_Not_Overflow_On_Fhd_Viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("fhd-1080p", 1920, 1080);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/sources?uiProfile=dense");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                metricScrollWidth: document.querySelector('.sources-metric-grid')?.scrollWidth ?? 0,
                metricClientWidth: document.querySelector('.sources-metric-grid')?.clientWidth ?? 0,
                setupScrollWidth: document.querySelector('.sources-setup-grid')?.scrollWidth ?? 0,
                setupClientWidth: document.querySelector('.sources-setup-grid')?.clientWidth ?? 0,
                filterScrollWidth: document.querySelector('.sources-filter-grid')?.scrollWidth ?? 0,
                filterClientWidth: document.querySelector('.sources-filter-grid')?.clientWidth ?? 0,
                textareaScrollWidth: document.querySelector('.sources-textarea-grid')?.scrollWidth ?? 0,
                textareaClientWidth: document.querySelector('.sources-textarea-grid')?.clientWidth ?? 0,
                splitScrollWidth: document.querySelector('.sources-split-layout')?.scrollWidth ?? 0,
                splitClientWidth: document.querySelector('.sources-split-layout')?.clientWidth ?? 0,
                sectionTops: Array.from(document.querySelectorAll('.sources-page-stack > *'))
                    .map(node => Math.round(node.getBoundingClientRect().top))
            })");

        using var document = JsonDocument.Parse(layoutJson);
        document.RootElement.GetProperty("metricScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("metricClientWidth").GetInt32() + 1);
        document.RootElement.GetProperty("setupScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("setupClientWidth").GetInt32() + 1);
        document.RootElement.GetProperty("filterScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("filterClientWidth").GetInt32() + 1);
        document.RootElement.GetProperty("textareaScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("textareaClientWidth").GetInt32() + 1);
        document.RootElement.GetProperty("splitScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("splitClientWidth").GetInt32() + 1);

        var sectionTops = document.RootElement.GetProperty("sectionTops")
            .EnumerateArray()
            .Select(static value => value.GetInt32())
            .ToArray();

        sectionTops.Should().HaveCountGreaterThanOrEqualTo(3);
        sectionTops.Should().BeInAscendingOrder();
    }

    [Theory]
    [InlineData("/sources?uiProfile=normal", ".sources-page-stack", ".sources-page-stack > .metric-grid", ".sources-page-stack > .sources-setup-grid", ".sources-page-stack > .sources-workspace-section")]
    [InlineData("/governance?uiProfile=normal", ".governance-page-stack", ".governance-page-stack > .metric-grid", ".governance-page-stack > .governance-workspace-section")]
    [InlineData("/evaluation?uiProfile=normal", ".evaluation-page-stack", ".evaluation-page-stack > .metric-grid", ".evaluation-page-stack > #evaluation-suite-form", ".evaluation-page-stack > .evaluation-workspace-section")]
    [InlineData("/inbox?uiProfile=normal", ".inbox-page-stack", ".inbox-page-stack > .metric-grid", ".inbox-page-stack > .inbox-workspace-section")]
    public async Task Workspace_Pages_Should_Flow_From_Summary_To_Workspace_Without_Section_Overlap(string route, string stackSelector, params string[] sectionSelectors)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, route);

        await page.Locator(stackSelector).WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });

        var layoutJson = await page.EvaluateAsync<string>(
            @"selectors => JSON.stringify(selectors.map(selector => {
                const element = document.querySelector(selector);
                if (!element) {
                    return { selector, exists: false, top: 0, bottom: 0 };
                }

                const rect = element.getBoundingClientRect();
                return {
                    selector,
                    exists: true,
                    top: Math.round(rect.top),
                    bottom: Math.round(rect.bottom)
                };
            }))",
            sectionSelectors);

        using var document = JsonDocument.Parse(layoutJson);
        var sections = document.RootElement.EnumerateArray().ToArray();
        sections.Should().NotBeEmpty();
        sections.All(section => section.GetProperty("exists").GetBoolean()).Should().BeTrue();

        var previousBottom = 0;
        foreach (var section in sections)
        {
            var top = section.GetProperty("top").GetInt32();
            var bottom = section.GetProperty("bottom").GetInt32();
            top.Should().BeGreaterThanOrEqualTo(previousBottom - 1, $"{section.GetProperty("selector").GetString()} should not overlap the previous section");
            bottom.Should().BeGreaterThan(top);
            previousBottom = bottom;
        }
    }

    [Fact]
    public async Task Monitoring_Workspace_Should_Render_Divider_Between_Summary_And_Scroll_Section()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/monitoring?uiProfile=normal");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                borderTopWidth: getComputedStyle(document.querySelector('.monitoring-workspace-section') ?? document.body).borderTopWidth,
                paddingTop: getComputedStyle(document.querySelector('.monitoring-workspace-section') ?? document.body).paddingTop
            })");

        using var document = JsonDocument.Parse(layoutJson);
        document.RootElement.GetProperty("borderTopWidth").GetString().Should().NotBeNullOrWhiteSpace().And.NotBe("0px");
        document.RootElement.GetProperty("paddingTop").GetString().Should().NotBeNullOrWhiteSpace().And.NotBe("0px");
    }

    [Fact]
    public async Task Overview_Chrome_Text_Should_Be_NonSelectable_While_Log_Content_Remains_Selectable()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/?uiProfile=normal");

        var selectionJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                panelTitle: getComputedStyle(document.querySelector('main h1')).userSelect,
                signalLabel: getComputedStyle(document.querySelector('.operations-desk-metric span')).userSelect,
                errorCopy: getComputedStyle(document.querySelector('.operations-desk-risk-item details p')).userSelect
            })");

        using var document = JsonDocument.Parse(selectionJson);
        document.RootElement.GetProperty("panelTitle").GetString().Should().Be("none");
        document.RootElement.GetProperty("signalLabel").GetString().Should().Be("none");
        document.RootElement.GetProperty("errorCopy").GetString().Should().NotBe("none");
    }

    [Fact]
    public async Task Runtime_Chrome_Text_Should_Be_NonSelectable_While_Parameter_Values_Remain_Selectable()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/runtime?uiProfile=dense");

        var selectionJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                panelTitle: getComputedStyle(document.querySelector('.panel-title')).userSelect,
                pageTitle: getComputedStyle(document.querySelector('.page-header h1')).userSelect,
                parameterValue: getComputedStyle(document.querySelector('.runtime-parameters-panel tbody td:last-child')).userSelect
            })");

        using var document = JsonDocument.Parse(selectionJson);
        document.RootElement.GetProperty("panelTitle").GetString().Should().Be("none");
        document.RootElement.GetProperty("pageTitle").GetString().Should().Be("none");
        document.RootElement.GetProperty("parameterValue").GetString().Should().NotBe("none");
    }

    [Fact]
    public async Task Runtime_Page_Should_Only_Show_Runtime_Panels_And_Sidebar_Should_Show_Dashboard_Build_Metadata()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/runtime?uiProfile=dense");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                sidebarFooterTop: document.querySelector('.sidebar-footer')?.getBoundingClientRect().top ?? 0,
                sidebarBuildTop: document.querySelector('.sidebar-build')?.getBoundingClientRect().top ?? 0,
                sidebarBuildLabel: document.querySelector('.sidebar-build-label')?.textContent?.trim() ?? '',
                sidebarBuildValue: document.querySelector('.sidebar-build-value')?.textContent?.trim() ?? '',
                sidebarBuildTime: document.querySelector('.sidebar-build-time')?.textContent?.trim() ?? '',
                sidebarBuildAlign: getComputedStyle(document.querySelector('.sidebar-build') ?? document.body).textAlign,
                sidebarInnerBottom: document.querySelector('.sidebar-inner')?.getBoundingClientRect().bottom ?? 0,
                sidebarBuildBottom: document.querySelector('.sidebar-build')?.getBoundingClientRect().bottom ?? 0,
                refreshBuildExists: !!document.querySelector('.refresh-status-build'),
                mainTop: document.querySelector('.runtime-main-panel')?.getBoundingClientRect().top ?? 0,
                parametersTop: document.querySelector('.runtime-parameters-panel')?.getBoundingClientRect().top ?? 0,
                mainWidth: document.querySelector('.runtime-main-panel')?.getBoundingClientRect().width ?? 0,
                parametersWidth: document.querySelector('.runtime-parameters-panel')?.getBoundingClientRect().width ?? 0,
                hostExists: !!document.querySelector('.runtime-host-panel'),
                dependenciesExists: !!document.querySelector('.runtime-dependencies-panel'),
                healthExists: !!document.querySelector('.runtime-health-panel')
            })");

        using var document = JsonDocument.Parse(layoutJson);
        var sidebarFooterTop = document.RootElement.GetProperty("sidebarFooterTop").GetDouble();
        var sidebarBuildTop = document.RootElement.GetProperty("sidebarBuildTop").GetDouble();
        document.RootElement.GetProperty("sidebarBuildLabel").GetString().Should().Be("管理介面");
        document.RootElement.GetProperty("sidebarBuildValue").GetString().Should().NotBeNullOrWhiteSpace();
        document.RootElement.GetProperty("sidebarBuildTime").GetString().Should().NotBeNullOrWhiteSpace();
        document.RootElement.GetProperty("sidebarBuildAlign").GetString().Should().Be("start");
        var sidebarInnerBottom = document.RootElement.GetProperty("sidebarInnerBottom").GetDouble();
        var sidebarBuildBottom = document.RootElement.GetProperty("sidebarBuildBottom").GetDouble();
        sidebarFooterTop.Should().BeLessThan(sidebarBuildTop);
        (sidebarInnerBottom - sidebarBuildBottom).Should().BeLessThanOrEqualTo(24d);
        document.RootElement.GetProperty("refreshBuildExists").GetBoolean().Should().BeFalse();
        var mainTop = document.RootElement.GetProperty("mainTop").GetDouble();
        var parametersTop = document.RootElement.GetProperty("parametersTop").GetDouble();
        var mainWidth = document.RootElement.GetProperty("mainWidth").GetDouble();
        var parametersWidth = document.RootElement.GetProperty("parametersWidth").GetDouble();
        parametersTop.Should().BeApproximately(mainTop, 2d);
        Math.Abs(mainWidth - parametersWidth).Should().BeLessThan(40d);
        document.RootElement.GetProperty("hostExists").GetBoolean().Should().BeFalse();
        document.RootElement.GetProperty("dependenciesExists").GetBoolean().Should().BeFalse();
        document.RootElement.GetProperty("healthExists").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Refresh_Status_Shell_Should_Not_Shift_When_Page_Is_Refreshing()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(Viewports[0]);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/?uiProfile=normal");

        const string rectScript = @"() => {
            const shell = document.querySelector('.refresh-status-shell');
            const live = document.querySelector('.refresh-status-live');
            const rect = shell?.getBoundingClientRect();
            return JSON.stringify({
                width: rect ? Math.round(rect.width) : 0,
                height: rect ? Math.round(rect.height) : 0,
                liveExists: !!live,
                buildExists: !!document.querySelector('.refresh-status-build')
            });
        }";

        var beforeJson = await page.EvaluateAsync<string>(rectScript);
        await page.GetByRole(AriaRole.Button, new() { Name = "刷新" }).ClickAsync();
        await page.WaitForTimeoutAsync(150);
        var duringJson = await page.EvaluateAsync<string>(rectScript);
        await page.WaitForFunctionAsync("() => !document.querySelector('button.primary-button[disabled]')");
        var afterJson = await page.EvaluateAsync<string>(rectScript);

        using var before = JsonDocument.Parse(beforeJson);
        using var during = JsonDocument.Parse(duringJson);
        using var after = JsonDocument.Parse(afterJson);

        before.RootElement.GetProperty("width").GetInt32().Should().Be(during.RootElement.GetProperty("width").GetInt32());
        before.RootElement.GetProperty("height").GetInt32().Should().Be(during.RootElement.GetProperty("height").GetInt32());
        during.RootElement.GetProperty("liveExists").GetBoolean().Should().BeTrue();
        during.RootElement.GetProperty("buildExists").GetBoolean().Should().BeFalse();
        after.RootElement.GetProperty("width").GetInt32().Should().Be(before.RootElement.GetProperty("width").GetInt32());
        after.RootElement.GetProperty("height").GetInt32().Should().Be(before.RootElement.GetProperty("height").GetInt32());
    }

    [Fact]
    public async Task Runtime_Dense_Page_Should_Stay_Stable_On_Wide_2k_Viewport()
    {
        var wideViewport = Viewports.Single(viewport => viewport.Name == "wide-2k");
        await ValidateRouteAsync(Routes.Single(route => route.Name == "runtime"), DashboardUiProfile.Dense, wideViewport, DashboardTheme.Dark);
    }

    [Fact]
    public async Task Runtime_Page_Should_Stack_On_1080_Width_While_Logs_Table_Keeps_Compact_Wrapping()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("notebook-1080", 1080, 1080);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/runtime?uiProfile=dense");

        var runtimeLayoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                mainTop: Math.round(document.querySelector('.runtime-main-panel')?.getBoundingClientRect().top ?? 0),
                parametersTop: Math.round(document.querySelector('.runtime-parameters-panel')?.getBoundingClientRect().top ?? 0),
                mainWidth: Math.round(document.querySelector('.runtime-main-panel')?.getBoundingClientRect().width ?? 0),
                parametersWidth: Math.round(document.querySelector('.runtime-parameters-panel')?.getBoundingClientRect().width ?? 0)
            })");

        using (var runtimeLayout = JsonDocument.Parse(runtimeLayoutJson))
        {
            runtimeLayout.RootElement.GetProperty("parametersTop").GetInt32()
                .Should().BeGreaterThan(runtimeLayout.RootElement.GetProperty("mainTop").GetInt32());
            Math.Abs(runtimeLayout.RootElement.GetProperty("mainWidth").GetInt32() -
                     runtimeLayout.RootElement.GetProperty("parametersWidth").GetInt32())
                .Should().BeLessThan(8);
        }

        await LoginAndOpenAsync(page, "/logs?uiProfile=dense");

        var logsLayoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                timeHeights: Array.from(document.querySelectorAll('.logs-time-cell .client-local-time')).slice(0, 4).map(item => Math.round(item.getBoundingClientRect().height))
            })");

        using var logsLayout = JsonDocument.Parse(logsLayoutJson);
        logsLayout.RootElement.GetProperty("timeHeights").EnumerateArray().All(item => item.GetInt32() < 70).Should().BeTrue();
    }

    [Fact]
    public async Task Monitoring_Telemetry_Panels_Should_Stay_On_A_Single_Row_On_Wide_2k_Viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = Viewports.Single(candidate => candidate.Name == "wide-2k");
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/monitoring?uiProfile=dense");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify(Array.from(document.querySelectorAll('.monitoring-telemetry-panel')).map(card => ({
                top: Math.round(card.getBoundingClientRect().top),
                width: Math.round(card.getBoundingClientRect().width)
            })))");

        using var document = JsonDocument.Parse(layoutJson);
        var cards = document.RootElement.EnumerateArray().ToArray();
        cards.Should().HaveCount(2);
        cards.Select(card => card.GetProperty("top").GetInt32()).Distinct().Should().HaveCount(1);
        cards.All(card => card.GetProperty("width").GetInt32() > 200).Should().BeTrue();
    }

    [Theory]
    [InlineData("/monitoring", "核心狀態")]
    [InlineData("/service-resources", "Docker 主機")]
    public async Task Monitoring_and_service_resources_have_their_own_full_width_top_panel(string route, string title)
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = Viewports.Single(candidate => candidate.Name == "wide-2k");
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, route + "?uiProfile=dense");

        var top = page.Locator(".monitoring-top-grid");
        var panel = top.Locator(":scope > .panel");
        await Expect(panel).ToHaveCountAsync(1);
        await Expect(panel.GetByText(title, new() { Exact = true })).ToBeVisibleAsync();
        var availableWidth = await top.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
        var panelWidth = await panel.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
        panelWidth.Should().BeApproximately(availableWidth, 2);
    }

    [Fact]
    public async Task Service_Resources_Docker_Host_Cards_Should_Stay_On_A_Single_Row_On_Wide_2k_Viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = Viewports.Single(candidate => candidate.Name == "wide-2k");
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/service-resources?uiProfile=dense");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify(Array.from(document.querySelectorAll('.runtime-host-card')).map(card => ({
                top: Math.round(card.getBoundingClientRect().top),
                width: Math.round(card.getBoundingClientRect().width)
            })))");

        using var document = JsonDocument.Parse(layoutJson);
        var cards = document.RootElement.EnumerateArray().ToArray();
        cards.Should().HaveCount(4);
        cards.Select(card => card.GetProperty("top").GetInt32()).Distinct().Should().HaveCount(1);
        cards.All(card => card.GetProperty("width").GetInt32() > 150).Should().BeTrue();
    }

    [Fact]
    public async Task Settings_Transfer_Cards_Should_Stay_On_A_Single_Row_And_Behavior_Groups_Should_Render_Cleanly_On_Wide_2k_Viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = Viewports.Single(candidate => candidate.Name == "wide-2k");
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/settings?uiProfile=dense");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                transferCards: Array.from(document.querySelectorAll('.settings-transfer-card')).map(card => ({
                    top: Math.round(card.getBoundingClientRect().top),
                    width: Math.round(card.getBoundingClientRect().width)
                })),
                behaviorCards: Array.from(document.querySelectorAll('.settings-behavior-card')).map(card => ({
                    width: Math.round(card.getBoundingClientRect().width),
                    height: Math.round(card.getBoundingClientRect().height)
                })),
                ingestionToggles: Array.from(document.querySelectorAll('.settings-toggle-grid-4 > .toggle-field')).map(item => Math.round(item.getBoundingClientRect().top)),
                queryFields: Array.from(document.querySelectorAll('.settings-query-grid > label, .settings-query-grid > .settings-checkbox-field')).map(item => Math.round(item.getBoundingClientRect().top))
            })");

        using var document = JsonDocument.Parse(layoutJson);
        var transferCards = document.RootElement.GetProperty("transferCards").EnumerateArray().ToArray();
        transferCards.Should().HaveCount(2);
        transferCards.Select(card => card.GetProperty("top").GetInt32()).Distinct().Should().HaveCount(1);
        transferCards.All(card => card.GetProperty("width").GetInt32() > 180).Should().BeTrue();

        var behaviorCards = document.RootElement.GetProperty("behaviorCards").EnumerateArray().ToArray();
        behaviorCards.Should().HaveCount(2);
        behaviorCards.All(card => card.GetProperty("width").GetInt32() > 400).Should().BeTrue();
        behaviorCards.All(card => card.GetProperty("height").GetInt32() > 120).Should().BeTrue();

        document.RootElement.GetProperty("ingestionToggles").EnumerateArray().Select(item => item.GetInt32()).Distinct().Should().HaveCount(1);
        document.RootElement.GetProperty("queryFields").EnumerateArray().Select(item => item.GetInt32()).Distinct().Should().HaveCount(1);
    }

    [Fact]
    public async Task Security_Form_Controls_Should_Use_Consistent_Field_Heights_On_App_Browser_Viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("app-browser-1196", 1196, 1270);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/security?uiProfile=normal");

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify(Array.from(document.querySelectorAll('.security-layout .settings-form-grid')).map((grid, gridIndex) => {
                const controls = Array.from(grid.children).map((field, fieldIndex) => {
                    const control = field.matches('.toggle-field')
                        ? field
                        : field.querySelector(':scope > input, :scope > select, :scope > .toggle-field');
                    if (!control || field.matches('.settings-field-span')) {
                        return null;
                    }

                    const rect = control.getBoundingClientRect();
                    const fieldRect = field.getBoundingClientRect();
                    if (rect.width <= 0 || rect.height <= 0 || fieldRect.width <= 0 || fieldRect.height <= 0) {
                        return null;
                    }

                    return {
                        gridIndex,
                        fieldIndex,
                        tag: control.tagName.toLowerCase(),
                        className: control.className,
                        height: Math.round(rect.height),
                        top: Math.round(rect.top),
                        fieldTop: Math.round(fieldRect.top)
                    };
                }).filter(Boolean);

                return { gridIndex, controls };
            }).filter(group => group.controls.length > 1))");

        using var document = JsonDocument.Parse(layoutJson);
        var groups = document.RootElement.EnumerateArray().ToArray();
        groups.Should().NotBeEmpty();

        foreach (var group in groups)
        {
            var controls = group.GetProperty("controls").EnumerateArray().ToArray();
            var heights = controls.Select(control => control.GetProperty("height").GetInt32()).ToArray();

            heights.Should().OnlyContain(height => height >= 46 && height <= 50, $"security controls should stay near the 48px field baseline: {layoutJson}");
            (heights.Max() - heights.Min()).Should().BeLessThanOrEqualTo(1, $"security controls in the same form row should have matching heights: {layoutJson}");
        }
    }

    [Fact]
    public async Task Security_My_Token_Panel_Should_Not_Overlap_Next_Panel_And_Reload_Should_Sit_Next_To_Status()
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport("app-browser-1196", 1196, 1270);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/security?uiProfile=normal");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "重新讀取", Exact = true })).ToBeVisibleAsync();

        var layoutJson = await page.EvaluateAsync<string>(
            @"() => {
                const rectOf = selector => {
                    const element = document.querySelector(selector);
                    if (!element) {
                        return null;
                    }

                    const rect = element.getBoundingClientRect();
                    return {
                        left: Math.round(rect.left),
                        top: Math.round(rect.top),
                        right: Math.round(rect.right),
                        bottom: Math.round(rect.bottom),
                        width: Math.round(rect.width),
                        height: Math.round(rect.height)
                    };
                };

                return JSON.stringify({
                    myTokenPanel: rectOf('.security-layout > .security-my-token-panel'),
                    myTokenTable: rectOf('.security-my-token-table-shell'),
                    tenantPanel: rectOf('.security-layout > .panel:nth-of-type(2)'),
                    refreshStatus: rectOf('.security-header-actions .refresh-status-shell'),
                    reloadButton: rectOf('.page-actions .scoped-action-primary .ghost-button')
                });
            }");

        using var document = JsonDocument.Parse(layoutJson);
        var root = document.RootElement;
        var myTokenPanel = root.GetProperty("myTokenPanel");
        var myTokenTable = root.GetProperty("myTokenTable");
        var tenantPanel = root.GetProperty("tenantPanel");
        var refreshStatus = root.GetProperty("refreshStatus");
        var reloadButton = root.GetProperty("reloadButton");

        myTokenPanel.GetProperty("bottom").GetInt32().Should().BeLessThanOrEqualTo(tenantPanel.GetProperty("top").GetInt32(), $"my token panel must not overlap the tenant panel: {layoutJson}");
        myTokenTable.GetProperty("bottom").GetInt32().Should().BeLessThanOrEqualTo(myTokenPanel.GetProperty("bottom").GetInt32(), $"my token table must stay inside its panel: {layoutJson}");
        reloadButton.GetProperty("left").GetInt32().Should().BeGreaterThan(refreshStatus.GetProperty("right").GetInt32() - 1, $"reload button should sit to the right of refresh status: {layoutJson}");
        Math.Abs(reloadButton.GetProperty("top").GetInt32() - refreshStatus.GetProperty("top").GetInt32()).Should().BeLessThanOrEqualTo(2, $"reload button should align with refresh status: {layoutJson}");
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(1080)]
    [InlineData(1360)]
    [InlineData(1361)]
    [InlineData(1366)]
    public async Task Settings_Transfer_Scope_Chips_Should_Stay_Three_Columns_And_Not_Collapse_At_1080_Width(int width)
    {
        await _fixture.EnsureDashboardRunningAsync();
        var viewport = new DashboardViewport($"notebook-{width}", width, 1080);
        await using var context = await _fixture.CreateContextAsync(viewport);
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, "/settings?uiProfile=dense");

        await CaptureScreenshotAsync(page, "settings-transfer-scope", DashboardUiProfile.Dense, viewport, DashboardTheme.Dark);
        var layoutJson = await page.EvaluateAsync<string>(
            @"() => JSON.stringify({
                chipTops: Array.from(document.querySelectorAll('.transfer-scope-chip')).map(item => Math.round(item.getBoundingClientRect().top)),
                chipWidths: Array.from(document.querySelectorAll('.transfer-scope-chip')).map(item => Math.round(item.getBoundingClientRect().width)),
                titleHeights: Array.from(document.querySelectorAll('.transfer-scope-chip > span')).map(item => Math.round(item.getBoundingClientRect().height)),
                gridScrollWidth: document.querySelector('.transfer-scope-grid')?.scrollWidth ?? 0,
                gridClientWidth: document.querySelector('.transfer-scope-grid')?.clientWidth ?? 0
            })");

        using var document = JsonDocument.Parse(layoutJson);
        document.RootElement.GetProperty("chipTops").EnumerateArray().Select(item => item.GetInt32()).Distinct().Should().HaveCount(1);
        document.RootElement.GetProperty("chipWidths").EnumerateArray().Should().HaveCount(3);
        document.RootElement.GetProperty("titleHeights").EnumerateArray().Select(item => item.GetInt32()).All(height => height < 56).Should().BeTrue(layoutJson);
        document.RootElement.GetProperty("gridScrollWidth").GetInt32().Should().BeLessThanOrEqualTo(document.RootElement.GetProperty("gridClientWidth").GetInt32() + 1);
    }

    private async Task ValidateRouteAsync(
        DashboardRouteSpec route,
        DashboardUiProfile profile,
        DashboardViewport viewport,
        DashboardTheme theme,
        bool enableInteractions = false,
        bool expectScrollableOverflow = false,
        bool enableRwdUsabilityChecks = false)
    {
        await _fixture.EnsureDashboardRunningAsync();
        var context = await _fixture.CreateContextAsync(viewport);
        try
        {
            await context.AddInitScriptAsync(
                $@"(() => {{
                localStorage.setItem('contextHub.dashboard.theme', '{theme.PreferenceValue}');
                document.documentElement.dataset.themePreference = '{theme.PreferenceValue}';
                document.documentElement.dataset.theme = '{theme.PreferenceValue}';
                document.documentElement.style.colorScheme = '{theme.PreferenceValue}';
            }})();");
            var page = await context.NewPageAsync();

            var targetUrl = BuildRouteUrl(route.Route, profile);
            await LoginAndOpenAsync(page, targetUrl);

            var heading = page.GetByRole(AriaRole.Heading, new() { Name = route.Title });
            await heading.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });

            foreach (var selector in route.RequiredSelectors)
            {
                await page.Locator(selector).First.WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Visible,
                    Timeout = 15000
                });
            }

            if (enableInteractions)
            {
                await PerformInteractiveChecksAsync(page, route.Name);
            }

            var screenshotPath = await CaptureScreenshotAsync(page, route.Name, profile, viewport, theme);
            var snapshot = await AnalyzeLayoutAsync(page, route.OverlapSelectors, route.ScrollSelectors);

            snapshot.ResolvedTheme.Should().Be(theme.PreferenceValue,
                $"theme mismatch on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");

            snapshot.DocumentScrollWidth.Should().BeLessThanOrEqualTo(snapshot.ViewportWidth + 1,
                $"unexpected horizontal overflow on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");
            snapshot.BodyScrollWidth.Should().BeLessThanOrEqualTo(snapshot.ViewportWidth + 1,
                $"body width overflow on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");

            snapshot.MissingSelectors.Should().BeEmpty($"missing expected selectors on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");
            snapshot.OverlapWarnings.Should().BeEmpty($"detected overlapping panels on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");
            snapshot.VisibleRectCount.Should().BeGreaterThan(0, $"no visible key panels detected on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");

            if (expectScrollableOverflow)
            {
                snapshot.ScrollTargets.Any(target => target.CanScrollY).Should().BeTrue(
                    $"expected at least one scrollable container with vertical overflow on {route.Name}; screenshot: {screenshotPath}");
            }
            else
            {
                snapshot.ScrollTargets.Should().NotBeEmpty($"missing scroll targets on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");
            }

            if (enableRwdUsabilityChecks)
            {
                var usability = await AnalyzeRwdUsabilityAsync(page, route.ScrollSelectors);
                usability.ScrollTrapWarnings.Should().BeEmpty(
                    $"scroll traps on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}; snapshot: {usability.RawJson}");
                usability.BadScrollbarWarnings.Should().BeEmpty(
                    $"expected visible or usable scrollbars on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}; snapshot: {usability.RawJson}");
                usability.DoubleScrollbarWarnings.Should().BeEmpty(
                    $"unexpected double vertical scrollbars on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}; snapshot: {usability.RawJson}");
            }
        }
        finally
        {
            await context.CloseAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private async Task ValidateRouteResizeAsync(DashboardRouteSpec route, IReadOnlyList<DashboardViewport> viewports)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(viewports[0]);
        await context.AddInitScriptAsync(
            @"(() => {
                localStorage.setItem('contextHub.dashboard.theme', 'dark');
                document.documentElement.dataset.themePreference = 'dark';
                document.documentElement.dataset.theme = 'dark';
                document.documentElement.style.colorScheme = 'dark';
            })();");
        var page = await context.NewPageAsync();

        await LoginAndOpenAsync(page, BuildRouteUrl(route.Route, DashboardUiProfile.Dense));
        await page.GetByRole(AriaRole.Heading, new() { Name = route.Title })
            .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });

        foreach (var viewport in viewports)
        {
            await page.SetViewportSizeAsync(viewport.Width, viewport.Height);
            await page.WaitForTimeoutAsync(250);

            var screenshotPath = await CaptureScreenshotAsync(page, route.Name, DashboardUiProfile.Dense, viewport, DashboardTheme.Dark);
            var snapshot = await AnalyzeLayoutAsync(page, route.OverlapSelectors, route.ScrollSelectors);
            snapshot.DocumentScrollWidth.Should().BeLessThanOrEqualTo(snapshot.ViewportWidth + 1,
                $"unexpected horizontal overflow after resize on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");
            snapshot.BodyScrollWidth.Should().BeLessThanOrEqualTo(snapshot.ViewportWidth + 1,
                $"body width overflow after resize on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");
            snapshot.OverlapWarnings.Should().BeEmpty(
                $"detected overlapping panels after resize on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");

            var usability = await AnalyzeRwdUsabilityAsync(page, route.ScrollSelectors);
            usability.ScrollTrapWarnings.Should().BeEmpty(
                $"scroll traps after resize on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}; snapshot: {usability.RawJson}");
            usability.BadScrollbarWarnings.Should().BeEmpty(
                $"expected visible or usable scrollbars after resize on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}; snapshot: {usability.RawJson}");
            usability.DoubleScrollbarWarnings.Should().BeEmpty(
                $"unexpected double vertical scrollbars after resize on {route.Name} / {viewport.Name}; screenshot: {screenshotPath}; snapshot: {usability.RawJson}");
        }
    }

    private async Task ValidatePublicRouteAsync(DashboardPublicRouteSpec route, DashboardViewport viewport, DashboardTheme theme)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(viewport);
        await context.AddInitScriptAsync(
            $@"(() => {{
                localStorage.setItem('contextHub.dashboard.theme', '{theme.PreferenceValue}');
                document.documentElement.dataset.themePreference = '{theme.PreferenceValue}';
                document.documentElement.dataset.theme = '{theme.PreferenceValue}';
                document.documentElement.style.colorScheme = '{theme.PreferenceValue}';
            }})();");
        var page = await context.NewPageAsync();

        var navigation = DashboardNavigationDiagnostics.TryAttach(page, _fixture.BaseUri, theme.Name, viewport.Name, route.Route);
        try
        {
            const float readinessBudgetMilliseconds = 15000;
            var readinessStarted = Stopwatch.GetTimestamp();
            var gotoSucceeded = false;
            try
            {
                await page.GotoAsync(new Uri(_fixture.BaseUri, route.Route).ToString(), new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.Load,
                    Timeout = readinessBudgetMilliseconds
                });
                gotoSucceeded = true;
            }
            finally
            {
                navigation?.Detach(gotoSucceeded);
            }
            var remainingReadinessMilliseconds = readinessBudgetMilliseconds
                - Stopwatch.GetElapsedTime(readinessStarted).TotalMilliseconds;
            if (remainingReadinessMilliseconds <= 0)
                throw new TimeoutException("PUBLIC_ROUTE_VISUAL_READINESS_BUDGET_EXHAUSTED");
            await page.WaitForFunctionAsync("""
                async () => {
                    if (document.readyState !== 'complete' || !document.fonts)
                        return false;
                    const stylesheets = Array.from(document.querySelectorAll('head link[rel="stylesheet"]'));
                    if (stylesheets.length === 0 || stylesheets.some(link => link.sheet === null))
                        return false;
                    await document.fonts.ready;
                    return document.fonts.status === 'loaded'
                        && Array.from(document.fonts).every(face => face.status !== 'error');
                }
                """, null, new PageWaitForFunctionOptions
            {
                Timeout = (float)remainingReadinessMilliseconds
            });

            await page.GetByRole(AriaRole.Heading, new() { Name = route.Title })
                .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });

            foreach (var selector in route.RequiredSelectors)
            {
                await page.Locator(selector).First.WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Visible,
                    Timeout = 15000
                });
            }

            var screenshotPath = await CaptureScreenshotAsync(page, route.Name, DashboardUiProfile.Normal, viewport, theme);
            var snapshot = await AnalyzePublicLayoutAsync(page, route.OverlapSelectors);

            snapshot.DocumentScrollWidth.Should().BeLessThanOrEqualTo(snapshot.ViewportWidth + 1,
                $"unexpected horizontal overflow on public route {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");
            snapshot.BodyScrollWidth.Should().BeLessThanOrEqualTo(snapshot.ViewportWidth + 1,
                $"body width overflow on public route {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");
            snapshot.MissingSelectors.Should().BeEmpty($"missing expected selectors on public route {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");
            snapshot.OverlapWarnings.Should().BeEmpty($"detected overlapping panels on public route {route.Name} / {viewport.Name}; screenshot: {screenshotPath}");
        }
        finally
        {
            navigation?.Detach();
            navigation?.TryPersist();
        }
    }

    private async Task RecordClipboardFailureCapabilityAsync(IPage page)
    {
        const string unavailable = """{"schemaVersion":1,"kind":"ClipboardWriteFailureCapability","outcome":"Unavailable"}""";
        var diagnostic = unavailable;
        try
        {
            var task = page.EvaluateAsync<JsonElement>("""
                async () => {
                    let permission='Unavailable',queryError='None';
                    try {
                        if (navigator.permissions && typeof navigator.permissions.query==='function') {
                            const result=await navigator.permissions.query({name:'clipboard-write'});
                            permission=['granted','denied','prompt'].includes(result.state) ? result.state : 'Unavailable';
                        } else queryError='Unsupported';
                    } catch (error) {
                        queryError=['NotAllowedError','SecurityError','TypeError','NotSupportedError','InvalidStateError'].includes(error?.name) ? error.name : 'Other';
                    }
                    return {secureContext:window.isSecureContext,
                        writeTextAvailable:typeof navigator.clipboard?.writeText==='function',
                        visibility:['visible','hidden'].includes(document.visibilityState) ? document.visibilityState : 'Unavailable',
                        hasFocus:document.hasFocus(),activationActive:navigator.userActivation?.isActive ?? null,
                        activationEver:navigator.userActivation?.hasBeenActive ?? null,
                        permission:permission,queryError:queryError};
                }
                """);
            // A timed-out diagnostic RPC can finish later; observe faults without writing late output.
            _ = task.ContinueWith(static completed => { _ = completed.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var observed = await task.WaitAsync(TimeSpan.FromSeconds(2));
            var projected = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                kind = "ClipboardWriteFailureCapability",
                outcome = "Observed",
                secureContext = ClipboardProbeBoolean(observed, "secureContext"),
                writeTextAvailable = ClipboardProbeBoolean(observed, "writeTextAvailable"),
                visibility = ClipboardProbeEnum(observed, "visibility", "visible", "hidden"),
                hasFocus = ClipboardProbeBoolean(observed, "hasFocus"),
                activationActive = ClipboardProbeBoolean(observed, "activationActive"),
                activationEver = ClipboardProbeBoolean(observed, "activationEver"),
                permission = ClipboardProbeEnum(observed, "permission", "granted", "denied", "prompt"),
                queryError = ClipboardProbeEnum(observed, "queryError", "None", "Unsupported", "NotAllowedError", "SecurityError", "TypeError", "NotSupportedError", "InvalidStateError", "Other")
            });
            if (Encoding.UTF8.GetByteCount(projected) <= 4 * 1024) diagnostic = projected;
        }
        catch
        {
            // Diagnostic failures never replace the original test failure or publish exception payloads.
        }
        WriteBoundedDiagnostic(diagnostic, 4 * 1024);
    }

    private static bool? ClipboardProbeBoolean(JsonElement snapshot, string property)
        => snapshot.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;

    private static string ClipboardProbeEnum(JsonElement snapshot, string property, params string[] allowed)
    {
        if (!snapshot.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String) return "Unavailable";
        var candidate = value.GetString();
        foreach (var item in allowed)
            if (string.Equals(candidate, item, StringComparison.Ordinal)) return item;
        return "Unavailable";
    }

    private (long Sequence, DateTimeOffset? StartedAtUtc, long? StartedTimestamp) BeginGeneralLoginDiagnostic()
    {
        var sequence = Interlocked.Increment(ref _generalLoginDiagnosticSequence);
        try { return (sequence, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp()); }
        catch { return (sequence, null, null); }
    }

    private static string ClassifyGeneralLoginFailure(Exception exception)
    {
        if (exception is TimeoutException) return "Timeout";
        try
        {
            if (exception is PlaywrightException && exception.Message.Contains("net::ERR_NETWORK_CHANGED", StringComparison.Ordinal))
                return "NetworkChanged";
        }
        catch { }
        return "Other";
    }

    private void RecordGeneralLoginDiagnostic(
        (long Sequence, DateTimeOffset? StartedAtUtc, long? StartedTimestamp) started, string outcome)
    {
        try
        {
            if (started.Sequence > 2047)
            {
                // Reserve the final output slot for the first drop; later totals remain explicitly unknown.
                if (Interlocked.CompareExchange(ref _generalLoginDropReported, 1, 0) == 0)
                    WriteBoundedDiagnostic(JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1,
                        kind = "GeneralLoginNavigation",
                        sequence = started.Sequence,
                        diagnosticStatus = "Dropped",
                        outcome = "Other",
                        droppedAtLeast = 1,
                        additionalDroppedCount = "Unknown"
                    }), 1024);
                return;
            }
            var endedAtUtc = DateTimeOffset.UtcNow;
            var elapsed = started.StartedTimestamp.HasValue
                ? (double?)Stopwatch.GetElapsedTime(started.StartedTimestamp.Value).TotalMilliseconds : null;
            WriteBoundedDiagnostic(JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                kind = "GeneralLoginNavigation",
                sequence = started.Sequence,
                diagnosticStatus = started.StartedAtUtc.HasValue && elapsed.HasValue ? "Observed" : "Unavailable",
                startedAtUtc = started.StartedAtUtc,
                endedAtUtc,
                elapsedMilliseconds = elapsed.HasValue && double.IsFinite(elapsed.Value) ? elapsed : null,
                outcome = outcome is "Completed" or "NetworkChanged" or "Timeout" ? outcome : "Other",
                clockQualification = "Unverified"
            }), 1024);
        }
        catch { }
    }

    private void WriteBoundedDiagnostic(string diagnostic, int maximumBytes)
    {
        try
        {
            if (Encoding.UTF8.GetByteCount(diagnostic) <= maximumBytes) _output.WriteLine(diagnostic);
        }
        catch { }
    }

    private async Task LoginAndOpenAsync(IPage page, string relativeUrlWithProfile)
    {
        var targetUrl = new Uri(_fixture.BaseUri, relativeUrlWithProfile).ToString();
        for (var loginAttempt = 0; loginAttempt < 2; loginAttempt++)
        {
            var loginUrl = new Uri(_fixture.BaseUri, $"/login?returnUrl={Uri.EscapeDataString(relativeUrlWithProfile)}");
            var navigationDiagnostic = BeginGeneralLoginDiagnostic();
            var navigationOutcome = "Other";
            try
            {
                await page.GotoAsync(loginUrl.ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
                navigationOutcome = "Completed";
            }
            catch (Exception exception)
            {
                navigationOutcome = ClassifyGeneralLoginFailure(exception);
                throw;
            }
            finally
            {
                RecordGeneralLoginDiagnostic(navigationDiagnostic, navigationOutcome);
            }
            await page.WaitForTimeoutAsync(350);
            await page.Locator("input[name='Username']").FillAsync("admin");
            await page.Locator("input[name='Password']").FillAsync("ContextHub!123");
            await page.Locator(".login-form").EvaluateAsync("form => form.requestSubmit()");

            try
            {
                await page.WaitForURLAsync(url => !url.Contains("/login", StringComparison.OrdinalIgnoreCase), new PageWaitForURLOptions
                {
                    Timeout = 5000,
                    WaitUntil = WaitUntilState.DOMContentLoaded
                });
            }
            catch (TimeoutException)
            {
                await page.WaitForTimeoutAsync(500);
            }

            if (!page.Url.Contains("/login", StringComparison.OrdinalIgnoreCase))
            {
                var currentUri = new Uri(page.Url);
                var targetUri = new Uri(targetUrl);
                if (!string.Equals(currentUri.PathAndQuery, targetUri.PathAndQuery, StringComparison.Ordinal))
                {
                    await page.GotoAsync(targetUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Load });
                }

                await page.Locator(".dashboard-shell[data-dashboard-interactive='true']").WaitForAsync(new LocatorWaitForOptions
                {
                    State = WaitForSelectorState.Visible,
                    Timeout = 15000
                });
                return;
            }
        }

        await page.GotoAsync(targetUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Load });
        await page.Locator(".dashboard-shell[data-dashboard-interactive='true']").WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15000
        });
    }

    private static async Task InteractWithStableLocatorAsync(
        ILocator locator,
        Func<ILocator, Task> interaction)
    {
        for (var attempt = 0; ; attempt++)
        {
            await locator.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
            try
            {
                await interaction(locator);
                return;
            }
            catch (PlaywrightException ex) when (
                attempt < 2 &&
                ex.Message.Contains("not attached to the DOM", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(100);
            }
        }
    }

    private static string BuildRouteUrl(string route, DashboardUiProfile profile)
        => route.Contains('?', StringComparison.Ordinal)
            ? $"{route}&uiProfile={profile.ToString().ToLowerInvariant()}"
            : $"{route}?uiProfile={profile.ToString().ToLowerInvariant()}";

    private async Task<string> CaptureScreenshotAsync(IPage page, string routeName, DashboardUiProfile profile, DashboardViewport viewport, DashboardTheme theme)
    {
        var fileName = $"{Sanitize(routeName)}-{profile.ToString().ToLowerInvariant()}-{theme.Name}-{viewport.Name}.png";
        var path = Path.Combine(_fixture.ArtifactDirectory, fileName);
        await page.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = path,
            FullPage = false
        });
        return path;
    }

    private static string Sanitize(string value)
        => Regex.Replace(value, "[^a-zA-Z0-9_-]+", "-");

    private static async Task PerformInteractiveChecksAsync(IPage page, string routeName)
    {
        switch (routeName)
        {
            case "memories":
                await page.Locator(".data-table-clickable tbody tr").First.ClickAsync();
                await page.Locator(".memory-detail-body").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
                break;

            case "logs":
                await page.Locator(".data-table-clickable tbody tr").First.ClickAsync();
                await page.Locator(".detail-actions").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
                break;

            case "jobs":
                await page.Locator(".jobs-table tbody tr").First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
                await page.Locator(".job-detail-id").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
                break;

            case "storage":
                await page.Locator(".storage-row-table tbody tr").First.ClickAsync();
                await page.Locator(".storage-inspector-panel .code-block").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
                break;

            case "performance":
                await page.GetByRole(AriaRole.Button, new() { Name = "開始量測" }).ClickAsync();
                await page.Locator(".performance-results-panel").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
                break;
        }

        await page.WaitForTimeoutAsync(350);
    }

    private static async Task RevealRouteLongContentAsync(IPage page, string routeName)
    {
        await PerformInteractiveChecksAsync(page, routeName);

        if (routeName is "chatgpt-proposals" or "governance" or "inbox" or "sources" or "graph")
        {
            var selectableItems = page.Locator(".stack-item-selectable");
            if (await selectableItems.CountAsync() > 0)
            {
                await selectableItems.First.ClickAsync();
            }
        }

        if (routeName == "graph")
        {
            var graphNodes = page.Locator(".graph-node");
            if (await graphNodes.CountAsync() > 0)
            {
                await graphNodes.First.ClickAsync();
            }
        }

        await page.WaitForFunctionAsync(
            @"() => Array.from(document.querySelectorAll('.code-block, .payload-preview, .detail-reader-body, .chunk-reader-body'))
                .some(element => {
                    const rect = element.getBoundingClientRect();
                    return rect.width > 0 && rect.height > 0 && (element.textContent || '').trim().length > 0;
                })",
            new PageWaitForFunctionOptions { Timeout = 15000 });
        await page.WaitForTimeoutAsync(350);
    }

    private static async Task<LayoutSnapshot> AnalyzeLayoutAsync(IPage page, IReadOnlyList<string> overlapSelectors, IReadOnlyList<string> scrollSelectors)
    {
        var snapshotJson = await page.EvaluateAsync<string>(
            @"({ overlapSelectors, scrollSelectors }) => {
                const root = document.documentElement;
                const body = document.body;
                const content = document.querySelector('.content');
                const overlaps = [];
                const missingSelectors = [];
                const rects = overlapSelectors.map(selector => {
                    const element = document.querySelector(selector);
                    if (!element) {
                        missingSelectors.push(selector);
                        return null;
                    }

                    const rect = element.getBoundingClientRect();
                    if (rect.width <= 0 || rect.height <= 0) {
                        return { selector, visible: false, left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom };
                    }

                    return { selector, visible: true, left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom };
                }).filter(Boolean);

                for (let i = 0; i < rects.length; i++) {
                    for (let j = i + 1; j < rects.length; j++) {
                        const a = rects[i];
                        const b = rects[j];
                        if (!a.visible || !b.visible) {
                            continue;
                        }

                        const intersectionWidth = Math.min(a.right, b.right) - Math.max(a.left, b.left);
                        const intersectionHeight = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
                        if (intersectionWidth > 2 && intersectionHeight > 2) {
                            overlaps.push(`${a.selector} overlaps ${b.selector}`);
                        }
                    }
                }

                const scrollTargets = scrollSelectors.map(selector => {
                    const element = document.querySelector(selector);
                    if (!element) {
                        return { selector, exists: false, canScrollY: false };
                    }

                    return {
                        selector,
                        exists: true,
                        clientHeight: element.clientHeight,
                        scrollHeight: element.scrollHeight,
                        clientWidth: element.clientWidth,
                        scrollWidth: element.scrollWidth,
                        canScrollY: element.scrollHeight > element.clientHeight + 1
                    };
                });

                return JSON.stringify({
                    viewportWidth: window.innerWidth,
                    documentScrollWidth: root.scrollWidth,
                    bodyScrollWidth: body.scrollWidth,
                    contentClientWidth: content ? content.clientWidth : 0,
                    contentScrollWidth: content ? content.scrollWidth : 0,
                    resolvedTheme: root.dataset.theme || '',
                    visibleRectCount: rects.filter(rect => rect.visible).length,
                    overlapWarnings: overlaps,
                    missingSelectors,
                    scrollTargets
                });
            }",
            new { overlapSelectors, scrollSelectors });

        var snapshot = JsonSerializer.Deserialize<LayoutSnapshot>(snapshotJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new LayoutSnapshot();
        snapshot.OverlapWarnings ??= [];
        snapshot.MissingSelectors ??= [];
        snapshot.ScrollTargets ??= [];
        return snapshot;
    }

    private static async Task<LayoutSnapshot> AnalyzePublicLayoutAsync(IPage page, IReadOnlyList<string> overlapSelectors)
    {
        var snapshotJson = await page.EvaluateAsync<string>(
            @"({ overlapSelectors }) => {
                const root = document.documentElement;
                const body = document.body;
                const overlaps = [];
                const missingSelectors = [];
                const rects = overlapSelectors.map(selector => {
                    const element = document.querySelector(selector);
                    if (!element) {
                        missingSelectors.push(selector);
                        return null;
                    }

                    const rect = element.getBoundingClientRect();
                    if (rect.width <= 0 || rect.height <= 0) {
                        return { selector, visible: false, left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom };
                    }

                    return { selector, visible: true, left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom };
                }).filter(Boolean);

                for (let i = 0; i < rects.length; i++) {
                    for (let j = i + 1; j < rects.length; j++) {
                        const a = rects[i];
                        const b = rects[j];
                        if (!a.visible || !b.visible) {
                            continue;
                        }

                        const intersectionWidth = Math.min(a.right, b.right) - Math.max(a.left, b.left);
                        const intersectionHeight = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
                        if (intersectionWidth > 2 && intersectionHeight > 2) {
                            overlaps.push(`${a.selector} overlaps ${b.selector}`);
                        }
                    }
                }

                return JSON.stringify({
                    viewportWidth: window.innerWidth,
                    documentScrollWidth: root.scrollWidth,
                    bodyScrollWidth: body.scrollWidth,
                    overlapWarnings: overlaps,
                    missingSelectors
                });
            }",
            new { overlapSelectors });

        var snapshot = JsonSerializer.Deserialize<LayoutSnapshot>(snapshotJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new LayoutSnapshot();
        snapshot.OverlapWarnings ??= [];
        snapshot.MissingSelectors ??= [];
        return snapshot;
    }

    private static async Task<RwdUsabilitySnapshot> AnalyzeRwdUsabilityAsync(IPage page, IReadOnlyList<string> routeScrollSelectors)
    {
        var snapshotJson = await page.EvaluateAsync<string>(
            @"({ routeScrollSelectors }) => {
                const uniqueSelectors = Array.from(new Set([
                    '.content',
                    '.page-scroll-host',
                    '.table-scroll-shell',
                    '.panel-scroll-body',
                    '.stack-scroll-shell',
                    ...routeScrollSelectors
                ]));
                const scrollTrapWarnings = [];
                const badScrollbarWarnings = [];
                const doubleScrollbarWarnings = [];
                const targets = [];
                const isScrollableOverflow = overflow => ['auto', 'scroll', 'overlay'].includes(overflow);
                const isBlockedOverflow = overflow => ['hidden', 'clip'].includes(overflow);
                const allowedDesktopVerticalScrollbarSelectors = new Set(['.content']);
                const visibleVerticalScrollbars = [];

                for (const selector of uniqueSelectors) {
                    const elements = Array.from(document.querySelectorAll(selector));
                    elements.forEach((element, index) => {
                        const rect = element.getBoundingClientRect();
                        if (rect.width <= 0 || rect.height <= 0) {
                            return;
                        }

                        const style = getComputedStyle(element);
                        const overflowY = style.overflowY;
                        const overflowX = style.overflowX;
                        const needsY = element.scrollHeight > element.clientHeight + 2;
                        const canScrollY = element.scrollTop < element.scrollHeight - element.clientHeight || element.scrollTop > 0;
                        const needsX = element.scrollWidth > element.clientWidth + 2;
                        const visibleVerticalScrollbar = needsY &&
                            isScrollableOverflow(overflowY) &&
                            element.offsetWidth > element.clientWidth + 2 &&
                            style.scrollbarWidth !== 'none';
                        const identity = `${selector}[${index}]`;

                        targets.push({
                            selector: identity,
                            clientHeight: element.clientHeight,
                            scrollHeight: element.scrollHeight,
                            clientWidth: element.clientWidth,
                            scrollWidth: element.scrollWidth,
                            overflowY,
                            overflowX,
                            needsY,
                            canScrollY,
                            visibleVerticalScrollbar
                        });

                        if (needsY && isBlockedOverflow(overflowY)) {
                            scrollTrapWarnings.push(`${identity} needs vertical scroll but overflow-y is ${overflowY}`);
                        }

                        if (needsY && !isScrollableOverflow(overflowY) && overflowY !== 'visible') {
                            badScrollbarWarnings.push(`${identity} has vertical overflow with non-scroll overflow-y ${overflowY}`);
                        }

                        if (needsX && isBlockedOverflow(overflowX)) {
                            scrollTrapWarnings.push(`${identity} needs horizontal scroll but overflow-x is ${overflowX}`);
                        }

                        if (visibleVerticalScrollbar) {
                            visibleVerticalScrollbars.push({
                                selector,
                                identity,
                                intentional: element.matches('[data-scroll-viewport=""true""]')
                            });
                        }
                    });
                }

                const content = document.querySelector('.content');
                const bodyStyle = getComputedStyle(document.body);
                const rootStyle = getComputedStyle(document.documentElement);
                const contentNeedsY = content ? content.scrollHeight > content.clientHeight + 2 : false;
                const documentNeedsY = document.documentElement.scrollHeight > window.innerHeight + 2 ||
                    document.body.scrollHeight > window.innerHeight + 2;
                const hasUsablePageScroll =
                    (contentNeedsY && isScrollableOverflow(getComputedStyle(content).overflowY)) ||
                    (documentNeedsY && (isScrollableOverflow(bodyStyle.overflowY) || isScrollableOverflow(rootStyle.overflowY)));

                const overflowRightDiagnostics = content
                    ? Array.from(content.querySelectorAll('*'))
                        .map((element) => {
                            const rect = element.getBoundingClientRect();
                            const parent = element.parentElement?.getBoundingClientRect();
                            return {
                                tag: element.tagName.toLowerCase(),
                                className: typeof element.className === 'string' ? element.className : '',
                                left: Math.round(rect.left),
                                right: Math.round(rect.right),
                                width: Math.round(rect.width),
                                parentWidth: parent ? Math.round(parent.width) : 0,
                                delta: Math.round(rect.right - content.getBoundingClientRect().right)
                            };
                        })
                        .filter(item => item.width > 0 && item.delta > 2)
                        .sort((left, right) => right.delta - left.delta)
                        .slice(0, 12)
                    : [];

                if (documentNeedsY && !hasUsablePageScroll && bodyStyle.overflowY !== 'visible' && rootStyle.overflowY !== 'visible') {
                    scrollTrapWarnings.push(`document needs vertical scroll but html/body/content do not expose a usable scroll host`);
                }

                const desktopShell = window.innerWidth >= 1025;
                if (desktopShell) {
                    const unexpected = visibleVerticalScrollbars
                        .filter(item => !item.intentional && !allowedDesktopVerticalScrollbarSelectors.has(item.selector))
                        .map(item => item.identity);
                    if (unexpected.length > 0) {
                        doubleScrollbarWarnings.push(`desktop shell exposes nested vertical scrollbars: ${unexpected.join(', ')}`);
                    }

                    const content = visibleVerticalScrollbars.filter(item => item.selector === '.content');
                    if (content.length > 1) {
                        doubleScrollbarWarnings.push(`desktop shell exposes multiple content vertical scrollbars: ${content.map(item => item.identity).join(', ')}`);
                    }
                }

                return JSON.stringify({
                    viewportWidth: window.innerWidth,
                    viewportHeight: window.innerHeight,
                    documentNeedsY,
                    contentNeedsY,
                    scrollTrapWarnings,
                    badScrollbarWarnings,
                    doubleScrollbarWarnings,
                    overflowRightDiagnostics,
                    targets
                });
            }",
            new { routeScrollSelectors });

        var snapshot = JsonSerializer.Deserialize<RwdUsabilitySnapshot>(snapshotJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new RwdUsabilitySnapshot();
        snapshot.ScrollTrapWarnings ??= [];
        snapshot.BadScrollbarWarnings ??= [];
        snapshot.DoubleScrollbarWarnings ??= [];
        snapshot.RawJson = snapshotJson;
        return snapshot;
    }

    private sealed class LayoutSnapshot
    {
        public int ViewportWidth { get; set; }
        public int DocumentScrollWidth { get; set; }
        public int BodyScrollWidth { get; set; }
        public int ContentClientWidth { get; set; }
        public int ContentScrollWidth { get; set; }
        public string ResolvedTheme { get; set; } = string.Empty;
        public int VisibleRectCount { get; set; }
        public List<string> OverlapWarnings { get; set; } = [];
        public List<string> MissingSelectors { get; set; } = [];
        public List<ScrollTargetSnapshot> ScrollTargets { get; set; } = [];
    }

    private sealed class ScrollTargetSnapshot
    {
        public string Selector { get; set; } = string.Empty;
        public bool Exists { get; set; }
        public bool CanScrollY { get; set; }
        public int ClientHeight { get; set; }
        public int ScrollHeight { get; set; }
        public int ClientWidth { get; set; }
        public int ScrollWidth { get; set; }
    }

    private sealed class RwdUsabilitySnapshot
    {
        public string RawJson { get; set; } = string.Empty;
        public List<string> ScrollTrapWarnings { get; set; } = [];
        public List<string> BadScrollbarWarnings { get; set; } = [];
        public List<string> DoubleScrollbarWarnings { get; set; } = [];
    }
}

internal enum DashboardUiProfile
{
    Normal,
    Empty,
    Dense,
    GraphDemo
}

internal sealed record DashboardRouteSpec(
    string Name,
    string Route,
    string Title,
    string[] RequiredSelectors,
    string[] OverlapSelectors,
    string[] ScrollSelectors);

internal sealed record DashboardPublicRouteSpec(
    string Name,
    string Route,
    string Title,
    string[] RequiredSelectors,
    string[] OverlapSelectors);

internal sealed record DashboardViewport(string Name, int Width, int Height);

internal sealed record DashboardTheme(string Name, string PreferenceValue)
{
    public static readonly DashboardTheme Dark = new("dark", "dark");
    public static readonly DashboardTheme Light = new("light", "light");
    public static readonly DashboardTheme Black = new("black", "black");
}

public sealed partial class DashboardBrowserFixture : IAsyncLifetime
{
    private readonly Uri? _apiBaseUri;
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private Process? _process;
    private string? _dataProtectionPath;
    private int _listeningPort;
    private readonly int _port = GetFreeTcpPort();
    private readonly TimeSpan _dashboardReadinessTimeout = ReadDashboardReadinessTimeout();
    private readonly List<DashboardProcessStartupDiagnostics> _startupDiagnostics = [];
    private DashboardProcessStartupDiagnostics? _currentStartupDiagnostics;
    private DashboardFixtureTestClass? _fixtureTestClass;

    public DashboardBrowserFixture()
    {
    }

    internal DashboardBrowserFixture(Uri apiBaseUri)
    {
        ArgumentNullException.ThrowIfNull(apiBaseUri);
        if (!apiBaseUri.IsAbsoluteUri || apiBaseUri.Scheme != Uri.UriSchemeHttp || !apiBaseUri.IsLoopback)
            throw new ArgumentException("Browser test API must use loopback HTTP.", nameof(apiBaseUri));
        _apiBaseUri = apiBaseUri;
    }

    internal DashboardBrowserFixture(Process ownedProcess)
    {
        ArgumentNullException.ThrowIfNull(ownedProcess);
        _process = ownedProcess;
    }

    internal void BindTestClass(DashboardFixtureTestClass testClass)
    {
        lock (_startupDiagnostics)
        {
            _fixtureTestClass = _fixtureTestClass is null || _fixtureTestClass == testClass
                ? testClass : DashboardFixtureTestClass.Unknown;
            foreach (var diagnostics in _startupDiagnostics)
                diagnostics.RecordFixtureTestClass(_fixtureTestClass.Value);
        }
    }

    internal void RegisterStartupDiagnostics(DashboardProcessStartupDiagnostics diagnostics)
    {
        lock (_startupDiagnostics)
        {
            if (_startupDiagnostics.Count >= DashboardProcessStartupDiagnostics.MaximumAttempts)
            {
                _startupDiagnostics[^1].RecordOmittedAttempt();
                return;
            }
            if (_fixtureTestClass is { } testClass) diagnostics.RecordFixtureTestClass(testClass);
            _startupDiagnostics.Add(diagnostics);
        }
    }

    public Uri BaseUri => new($"http://127.0.0.1:{_port}/");

    public string ArtifactDirectory { get; } = CreateRepoTestDataPath("browser-artifacts", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));

    public async Task InitializeAsync()
    {
        try
        {
            Directory.CreateDirectory(ArtifactDirectory);
            StartDashboardProcess();
            await WaitForDashboardAsync();

            var executablePath = FindBrowserExecutable()
                ?? throw new InvalidOperationException("No Chromium-based browser executable was found for dashboard browser tests.");

            _playwright = await Playwright.CreateAsync();
            _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                ExecutablePath = executablePath
            });
            _currentStartupDiagnostics?.RecordInitializationCompleted();
        }
        catch
        {
            _currentStartupDiagnostics?.RecordInitializationFailed();
            _currentStartupDiagnostics?.ObserveProcessExit(_process);
            _currentStartupDiagnostics?.TryPersist(ArtifactDirectory);
            throw;
        }
    }

    internal async Task EnsureDashboardRunningAsync()
    {
        if (_process is not null && !_process.HasExited)
        {
            return;
        }

        if (_process is not null)
        {
            _currentStartupDiagnostics?.ObserveProcessExit(_process);
            _process.Dispose();
            _process = null;
        }

        try
        {
            StartDashboardProcess();
            await WaitForDashboardAsync();
        }
        catch
        {
            _currentStartupDiagnostics?.RecordInitializationFailed();
            _currentStartupDiagnostics?.ObserveProcessExit(_process);
            _currentStartupDiagnostics?.TryPersist(ArtifactDirectory);
            throw;
        }
    }

    internal async Task RestartOwnedDashboardAsync()
    {
        if (_process is not { HasExited: false } process || _dataProtectionPath is null)
            throw new InvalidOperationException("A running Dashboard started by this fixture is required.");

        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Interlocked.Exchange(ref _listeningPort, 0);
        await EnsureDashboardRunningAsync();
    }

    public async Task DisposeAsync()
    {
        var disposalCompleted = false;
        Task? closeTask = null;
        try
        {
            try
            {
                if (_browser is { } browser)
                {
                    _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.BrowserClose, DashboardTeardownOutcome.Started);
                    _currentStartupDiagnostics?.ObserveBrowserCloseStart(() => browser.IsConnected);
                    try
                    {
                        closeTask = browser.CloseAsync();
                        await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
                        _browser = null;
                        _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.BrowserClose, DashboardTeardownOutcome.Completed);
                    }
                    catch (Exception exception)
                    {
                        if (exception is TimeoutException)
                            _currentStartupDiagnostics?.ObserveBrowserCloseTimeout(() => browser.IsConnected, closeTask);
                        _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.BrowserClose,
                            DashboardTeardownOutcome.Failed, DashboardProcessStartupDiagnostics.ClassifyTeardownFailure(exception));
                        throw;
                    }
                }
                else
                {
                    _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.BrowserClose, DashboardTeardownOutcome.Skipped);
                }
            }
            finally
            {
                try
                {
                    if (_process is not null && !_process.HasExited)
                    {
                        _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.HostKill, DashboardTeardownOutcome.Started);
                        try
                        {
                            _process.Kill(entireProcessTree: true);
                            _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.HostKill, DashboardTeardownOutcome.Completed);
                        }
                        catch (Exception exception)
                        {
                            _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.HostKill,
                                DashboardTeardownOutcome.Failed, DashboardProcessStartupDiagnostics.ClassifyTeardownFailure(exception));
                            throw;
                        }
                        _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.HostWait, DashboardTeardownOutcome.Started);
                        try
                        {
                            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                            _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.HostWait, DashboardTeardownOutcome.Completed);
                        }
                        catch (Exception exception)
                        {
                            _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.HostWait,
                                DashboardTeardownOutcome.Failed, DashboardProcessStartupDiagnostics.ClassifyTeardownFailure(exception));
                            throw;
                        }
                        _currentStartupDiagnostics?.ObserveProcessExit(_process);
                        _process.Dispose();
                        _process = null;
                    }
                    else
                    {
                        _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.HostKill, DashboardTeardownOutcome.Skipped);
                        _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.HostWait, DashboardTeardownOutcome.Skipped);
                        if (_process is { } process)
                        {
                            _currentStartupDiagnostics?.ObserveProcessExit(process);
                            process.Dispose();
                            _process = null;
                        }
                    }
                }
                finally
                {
                    _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.PlaywrightDispose,
                        _playwright is null ? DashboardTeardownOutcome.Skipped : DashboardTeardownOutcome.Started);
                    try
                    {
                        _playwright?.Dispose();
                        if (_playwright is not null)
                            _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.PlaywrightDispose, DashboardTeardownOutcome.Completed);
                    }
                    catch (Exception exception)
                    {
                        _currentStartupDiagnostics?.RecordTeardownStep(DashboardTeardownStep.PlaywrightDispose,
                            DashboardTeardownOutcome.Failed, DashboardProcessStartupDiagnostics.ClassifyTeardownFailure(exception));
                        throw;
                    }
                }
            }
            disposalCompleted = true;
        }
        catch (Exception exception)
        {
            _currentStartupDiagnostics?.RecordTeardownOuterFailure(DashboardProcessStartupDiagnostics.ClassifyTeardownFailure(exception));
            throw;
        }
        finally
        {
            if (closeTask is not null) _currentStartupDiagnostics?.ObserveBrowserCloseAfterCleanup(closeTask);
            _currentStartupDiagnostics?.ObserveProcessExit(_process);
            foreach (var diagnostics in _startupDiagnostics) diagnostics.RecordDisposal(disposalCompleted);
            PersistStartupDiagnostics();
        }
    }

    internal async Task<IBrowserContext> CreateContextAsync(DashboardViewport viewport, string timezoneId = "Asia/Taipei")
    {
        if (_browser is null)
        {
            throw new InvalidOperationException("Browser fixture was not initialized.");
        }

        return await _browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize
            {
                Width = viewport.Width,
                Height = viewport.Height
            },
            TimezoneId = timezoneId
        });
    }

    private static string? FindBrowserExecutable()
    {
        var configuredPath = Environment.GetEnvironmentVariable("CONTEXTHUB_TEST_BROWSER_EXECUTABLE");
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            if (!Path.IsPathFullyQualified(configuredPath) || !File.Exists(configuredPath))
                throw new InvalidOperationException("The explicitly selected test browser must be an existing absolute executable path.");
            return configuredPath;
        }

        var candidates = new[]
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            "/usr/bin/microsoft-edge",
            "/usr/bin/google-chrome",
            "/usr/bin/chromium-browser",
            "/usr/bin/chromium",
            "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
            "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private void StartDashboardProcess()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var dashboardProject = Path.Combine(repoRoot, "src", "Memory.Dashboard", "Memory.Dashboard.csproj");
        if (!File.Exists(dashboardProject))
        {
            throw new FileNotFoundException("Dashboard project for browser tests was not found.", dashboardProject);
        }

        var dataProtectionPath = _dataProtectionPath ??= CreateRepoTestDataPath("browser-dataprotection", Guid.NewGuid().ToString("N"));

        var configuration = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        var dashboardDirectory = Path.GetDirectoryName(dashboardProject)!;
        var targetFramework = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        if (targetFramework != "net10.0")
            throw new NotSupportedException("DASHBOARD_BUILT_LAUNCH_TARGET_FRAMEWORK_UNSUPPORTED");
        var outputDirectory = Path.Combine(dashboardDirectory, "bin", configuration, targetFramework);
        var dashboardAssembly = Path.Combine(outputDirectory, "Memory.Dashboard.dll");
        foreach (var fileName in new[]
        {
            "Memory.Dashboard.dll", "Memory.Dashboard.deps.json", "Memory.Dashboard.runtimeconfig.json",
            "Memory.Dashboard.staticwebassets.runtime.json", "Memory.Dashboard.staticwebassets.endpoints.json",
            "appsettings.json"
        })
        {
            var artifactPath = Path.Combine(outputDirectory, fileName);
            if (!File.Exists(artifactPath))
                throw new FileNotFoundException("DASHBOARD_BUILT_LAUNCH_ARTIFACT_MISSING", artifactPath);
        }
        if (!Directory.Exists(Path.Combine(dashboardDirectory, "wwwroot")))
            throw new DirectoryNotFoundException("DASHBOARD_BUILT_LAUNCH_WEB_ROOT_MISSING");
        var startInfo = new ProcessStartInfo("dotnet", $"\"{dashboardAssembly}\" --urls {BaseUri.AbsoluteUri.TrimEnd('/')}")
        {
            WorkingDirectory = dashboardDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        _currentStartupDiagnostics = null;
        if (_startupDiagnostics.Count < DashboardProcessStartupDiagnostics.MaximumAttempts)
        {
            _currentStartupDiagnostics = DashboardProcessStartupDiagnostics.TryCreate(dashboardAssembly, configuration, BaseUri, _port);
            if (_currentStartupDiagnostics is not null)
                RegisterStartupDiagnostics(_currentStartupDiagnostics);
        }
        else
        {
            _startupDiagnostics[^1].RecordOmittedAttempt();
        }
        var diagnostics = _currentStartupDiagnostics;

        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
        startInfo.Environment["Dashboard__UseBrowserTestDoubles"] = _apiBaseUri is null ? "true" : "false";
        startInfo.Environment["ContextHub__InstanceId"] = "browser-test-instance";
        startInfo.Environment["Dashboard__BaseUrl"] = _apiBaseUri?.AbsoluteUri ?? "http://fake-context-hub";
        if (_apiBaseUri is not null)
            startInfo.Environment["ConnectionStrings__Postgres"] = string.Empty;
        startInfo.Environment["Dashboard__ApiToken"] = "browser-test-dashboard-token";
        startInfo.Environment["Dashboard__AdminUsername"] = "admin";
        startInfo.Environment["Dashboard__AdminPasswordHash"] = "AQAAAAIAAYagAAAAEIbguUQEApMQehlC51gjy+uGulsE4ahRI7UtbdAlSsGMynNrNM3J3KfsJL+3IuBUxQ==";
        startInfo.Environment["Dashboard__SessionTimeoutMinutes"] = "720";
        startInfo.Environment["Dashboard__ComposeProject"] = "contexthub";
        startInfo.Environment["Dashboard__DataProtectionPath"] = dataProtectionPath;
        startInfo.Environment["Dashboard__Polling__GraphSeconds"] = "1";
        startInfo.Environment["Dashboard__Polling__JobsSeconds"] = "300";
        startInfo.Environment["Memory__Namespace"] = "context-hub-browser";

        _process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start dashboard process for browser tests.");
        diagnostics?.ObserveStartedProcess(_process);
        _process.OutputDataReceived += (_, entry) =>
        {
            const string marker = "Now listening on: ";
            var line = entry.Data;
            var offset = line?.IndexOf(marker, StringComparison.Ordinal) ?? -1;
            if (offset >= 0 && Uri.TryCreate(line![(offset + marker.Length)..].Trim(), UriKind.Absolute, out var address) && address.IsLoopback)
                Interlocked.Exchange(ref _listeningPort, address.Port);
        };
        _process.OutputDataReceived += (_, entry) => diagnostics?.ObserveOutput(entry.Data, standardError: false);
        _process.OutputDataReceived += (_, entry) => ObservePreferenceMetadataRequest(entry.Data);
        _process.ErrorDataReceived += (_, entry) => diagnostics?.ObserveOutput(entry.Data, standardError: true);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    private void PersistStartupDiagnostics()
    {
        foreach (var diagnostics in _startupDiagnostics) diagnostics.TryPersist(ArtifactDirectory);
    }

    private static string CreateRepoTestDataPath(params string[] segments)
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var pathSegments = new[] { repoRoot, ".agent", "local", "test-results", "dashboard-tests" }
            .Concat(segments)
            .ToArray();
        var path = Path.Combine(pathSegments);
        Directory.CreateDirectory(path);
        return path;
    }

    private async Task WaitForDashboardAsync()
    {
        _currentStartupDiagnostics?.RecordReadinessStarted();
        using var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(3)
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "browser-test-dashboard-token");

        var deadline = DateTime.UtcNow.Add(_dashboardReadinessTimeout);
        int? lastStatus = null;
        string? lastFailure = null;
        while (DateTime.UtcNow < deadline)
        {
            if (_process is not null && _process.HasExited)
            {
                _currentStartupDiagnostics?.ObserveProcessExit(_process);
                throw new InvalidOperationException($"Dashboard process exited early with code {_process.ExitCode}.");
            }

            try
            {
                _currentStartupDiagnostics?.RecordHttpAttempt();
                using var response = await client.GetAsync(new Uri(BaseUri, "/health/live"));
                lastStatus = (int)response.StatusCode;
                _currentStartupDiagnostics?.RecordHttpStatus((int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    _currentStartupDiagnostics?.RecordListeningPort(_listeningPort);
                    _currentStartupDiagnostics?.RecordReady();
                    return;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                lastFailure = exception.GetType().Name;
                _currentStartupDiagnostics?.RecordHttpFailure(exception is TaskCanceledException);
            }

            await Task.Delay(500);
        }

        _currentStartupDiagnostics?.RecordListeningPort(_listeningPort);
        throw new TimeoutException($"Dashboard browser test host readiness failed: listeningPort={_listeningPort}, expectedPort={_port}, lastStatus={lastStatus}, lastFailure={lastFailure}.");
    }

    private static TimeSpan ReadDashboardReadinessTimeout()
    {
        const string settingName = "CONTEXTHUB_TEST_DASHBOARD_READINESS_SECONDS";
        var configuredValue = Environment.GetEnvironmentVariable(settingName);
        if (configuredValue is null)
        {
            return TimeSpan.FromSeconds(30);
        }

        if (!int.TryParse(configuredValue, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds is < 30 or > 180)
        {
            throw new InvalidOperationException($"{settingName} must be an integer from 30 through 180.");
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
