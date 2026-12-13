using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> ConfirmationLanguageViewports =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(ConfirmationLanguageViewports))]
    public async Task Credential_navigation_and_skill_import_should_follow_the_interface_language(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("credentials-and-import-language", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/security", english);
        var credentialsName = english ? "Secrets and MFA" : "密鑰與 MFA";
        var link = page.Locator("main .domain-surface-nav").GetByRole(AriaRole.Link, new() { Name = credentialsName, Exact = true });
        await Expect(link).ToHaveAttributeAsync("title", english ? "Credential assurance and security evidence" : "憑證驗證強度與安全證據");
        await link.PressAsync("Enter");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = credentialsName, Exact = true })).ToBeVisibleAsync();
        await Expect(page.Locator("main .domain-surface-nav").GetByRole(AriaRole.Link, new() { Name = credentialsName, Exact = true }))
            .ToHaveAttributeAsync("aria-current", "page");
        await CaptureAsync("credentials");

        await page.GotoAsync(new Uri(_fixture.BaseUri, "/secrets?domainLoad=secrets").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true", new() { Timeout = 20_000 });
        var inventory = page.GetByRole(AriaRole.Region, new() { Name = english ? "Credential inventory" : "憑證清冊", Exact = true });
        var rows = inventory.Locator("tbody tr");
        await Expect(rows).ToHaveCountAsync(500);
        await page.Locator(".dashboard-scope-search input").FillAsync("LOAD-SECRET-500");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows.Locator("time")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
        await rows.GetByRole(AriaRole.Button, new() { NameRegex = new System.Text.RegularExpressions.Regex(@"^LOAD-SECRET-500\b") }).PressAsync("Enter");
        await Expect(page.Locator(".domain-detail-panel .panel-title")).ToContainTextAsync("LOAD-SECRET-500");
        await CaptureAsync("credential-last");

        foreach (var route in new[] { "/governance", "/project-information" })
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
            await Expect(page.Locator("main .domain-surface-nav").GetByRole(AriaRole.Link, new() { Name = credentialsName, Exact = true }))
                .ToHaveAttributeAsync("href", "/secrets");
        }

        await page.GotoAsync(new Uri(_fixture.BaseUri, "/skills?skillImportFixture=true").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true", new() { Timeout = 20_000 });
        var panel = page.Locator("#skill-import-panel");
        await Expect(panel.GetByRole(AriaRole.Group, new() { Name = english ? "Skill import details" : "技能匯入資料", Exact = true })).ToBeVisibleAsync();
        await FillSkillImportFixtureAsync(panel);
        await panel.GetByRole(AriaRole.Button, new() { Name = english ? "Preview" : "預覽", Exact = true }).PressAsync("Enter");
        var details = panel.Locator("#skill-import-preview");
        await Expect(details).ToContainTextAsync("synthetic-draft");
        await Expect(details).ToContainTextAsync("1.0.0");
        await CaptureAsync("import-preview");

        await panel.GetByRole(AriaRole.Button, new() { Name = english ? "Create draft" : "建立草稿", Exact = true }).PressAsync("Enter");
        var status = panel.GetByRole(AriaRole.Status);
        await Expect(status).ToContainTextAsync(english ? "The import result is unconfirmed" : "尚未確認匯入結果");
        await panel.GetByRole(AriaRole.Button, new() { Name = english ? "Retry the same import" : "重試同一筆匯入", Exact = true }).PressAsync("Enter");
        await Expect(status).ToContainTextAsync(english ? "version 1.0.0 (Draft)" : "版本 1.0.0（草稿）");
        await Expect(page.GetByRole(AriaRole.Row).Filter(new() { HasText = "1.0.0" })).ToContainTextAsync(english ? "Draft" : "草稿");
        await CaptureAsync("import-recovered");

        async Task CaptureAsync(string scene)
        {
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new()
            {
                Path = Path.Combine(_fixture.ArtifactDirectory, $"credential-import-locale-{scene}-{width}-{(english ? "en" : "zh-Hant")}.png")
            });
        }
    }

    [Theory]
    [MemberData(nameof(ConfirmationLanguageViewports))]
    public async Task Graph_modes_and_confirmation_fields_should_follow_the_interface_language(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("graph-and-confirmation-language", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/graph?domainLoad=graph", english);

        var mode = page.GetByRole(AriaRole.Combobox, new() { Name = english ? "Graph mode" : "圖譜模式", Exact = true });
        await Expect(mode.Locator("option[value=Seeded]")).ToHaveTextAsync(english ? "Seeded expansion" : "種子展開");
        await Expect(mode.Locator("option[value=ProjectFull]")).ToHaveTextAsync(english ? "Full project" : "專案全圖");
        await mode.SelectOptionAsync("ProjectFull");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh graph" : "更新圖譜", Exact = true }).PressAsync("Enter");
        await Expect(page.Locator(".graph-status-strip")).ToContainTextAsync(english ? "Full project mode" : "專案全圖模式");
        await CaptureAsync("graph-mode");
        await page.ReloadAsync();
        await Expect(mode).ToBeVisibleAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");

        await OpenAsync("/secrets?secretInitialVersionFixture=true");
        const string secretName = "browser-secret-first-version";
        await page.GetByRole(AriaRole.Button, new() { Name = secretName, Exact = true }).PressAsync("Enter");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Upload initial version" : "上傳第一版", Exact = true }).PressAsync("Enter");
        await page.Locator("#secret-initial-version-file").SetInputFilesAsync(new FilePayload
        {
            Name = "synthetic-language-fixture.bin",
            MimeType = "application/octet-stream",
            Buffer = [0x01, 0x02]
        });
        var reviewImport = page.GetByRole(AriaRole.Button, new() { Name = english ? "Review import" : "確認匯入資料", Exact = true });
        await Expect(reviewImport).ToBeEnabledAsync();
        await reviewImport.PressAsync("Enter");
        var secretForm = page.Locator("form[aria-labelledby=secret-initial-version-heading]");
        await CheckDefinitionAsync(secretForm, english ? "Secret" : "密鑰", secretName);
        await Expect(secretForm.GetByRole(AriaRole.Heading, new() { Name = english ? "Review import" : "確認匯入資料" })).ToBeFocusedAsync();
        await CaptureAsync("secret-confirmation");
        await secretForm.GetByRole(AriaRole.Button, new() { Name = english ? "Cancel" : "取消", Exact = true }).PressAsync("Enter");
        await Expect(secretForm).ToHaveCountAsync(0);

        await OpenAsync("/skills?skillLifecycleFixture=true");
        const string skillName = "Lifecycle fixture alpha";
        await page.GetByRole(AriaRole.Button, new() { Name = skillName, Exact = true }).PressAsync("Enter");
        await page.GetByRole(AriaRole.Row).Filter(new() { HasText = "1.0.0" })
            .GetByRole(AriaRole.Button, new() { Name = english ? "Revoke" : "撤銷", Exact = true }).PressAsync("Enter");
        var skillPanel = page.Locator("#skill-version-change-panel");
        await CheckDefinitionAsync(skillPanel, english ? "Agent skill" : "Agent 技能", skillName);
        await CaptureAsync("skill-confirmation");
        await skillPanel.GetByRole(AriaRole.Button, new() { Name = english ? "Cancel" : "取消", Exact = true }).PressAsync("Enter");
        await Expect(skillPanel).ToHaveCountAsync(0);

        async Task OpenAsync(string route)
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
            await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
            await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        }

        async Task CheckDefinitionAsync(ILocator panel, string label, string value)
        {
            var term = panel.Locator("dt").And(page.GetByText(label, new() { Exact = true }));
            await Expect(term).ToBeVisibleAsync();
            await Expect(term.Locator("..").Locator("dd")).ToHaveTextAsync(value);
        }

        async Task CaptureAsync(string scene)
        {
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new()
            {
                Path = Path.Combine(_fixture.ArtifactDirectory, $"confirmation-locale-{scene}-{width}-{(english ? "en" : "zh-Hant")}.png")
            });
        }
    }

    [Theory]
    [InlineData(320, 900)]
    [InlineData(390, 900)]
    [InlineData(768, 900)]
    [InlineData(1024, 900)]
    [InlineData(1440, 900)]
    public async Task Operations_labels_should_match_the_interface_language(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("operations-labels", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/jobs?uiProfile=dense");

        await CheckAsync(false);
        await OpenAsync("/preferences");
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await CheckAsync(true);
        await page.ReloadAsync();
        await Expect(page.GetByRole(AriaRole.Navigation, new() { Name = "Projects and work drill-down", Exact = true })).ToBeVisibleAsync();

        async Task CheckAsync(bool english)
        {
            await OpenAsync("/jobs?uiProfile=dense");
            await Expect(page.GetByText(english ? "Run ID" : "執行識別碼", new() { Exact = true }).First).ToBeVisibleAsync();
            await Expect(page.GetByText(english ? "Active leases" : "有效租約數", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(page.Locator("main time").First).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\d{4}/\d{2}/\d{2}"));
            await RecordAsync("jobs", english);

            await OpenAsync("/mcp-tools");
            await Expect(page.GetByText(english ? "Proposal-gated" : "須經提案審核", new() { Exact = true })).ToBeVisibleAsync();
            await RecordAsync("mcp-tools", english);

            await OpenAsync("/secrets");
            await Expect(page.GetByRole(AriaRole.Navigation, new()
            {
                Name = english ? "Secrets and credentials drill-down" : "密鑰與憑證導覽",
                Exact = true
            })).ToBeVisibleAsync();
            await RecordAsync("secrets", english);

            await OpenAsync("/project-information");
            await Expect(page.GetByRole(AriaRole.Navigation, new()
            {
                Name = english ? "Projects and work drill-down" : "專案與工作導覽",
                Exact = true
            })).ToBeVisibleAsync();
        }

        async Task OpenAsync(string route)
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
            await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        }

        async Task RecordAsync(string route, bool english)
        {
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
            await page.ScreenshotAsync(new()
            {
                Path = Path.Combine(_fixture.ArtifactDirectory, $"operations-labels-{route}-{width}-{(english ? "en" : "zh-Hant")}.png"),
                FullPage = true
            });
        }
    }

    [Theory]
    [InlineData(1366, 768)]
    [InlineData(390, 844)]
    public async Task Priority_operations_pages_should_keep_the_selected_language_after_navigation_and_reload(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("priority-language", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/agent-executions");
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");

        await OpenAsync("/", "Workspace overview");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Risks and errors", Exact = true })).ToBeVisibleAsync();

        await OpenAsync("/operations", "Operations center");
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Data and monitoring synchronization", Exact = true }))
            .ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Managed file usage", Exact = true })).ToBeVisibleAsync();

        await OpenAsync("/monitoring", "Live monitoring");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Layered cache metrics", Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Img, new() { Name = "Monitoring net context saving percent trend", Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "About database size", Exact = true }).ClickAsync();
        await Expect(page.GetByText("Current size of the ContextHub PostgreSQL database.", new() { Exact = false })).ToBeVisibleAsync();

        await OpenAsync("/runtime", "Runtime parameters");
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Public parameters", Exact = true })
            .GetByRole(AriaRole.Columnheader, new() { Name = "Value", Exact = true })).ToBeVisibleAsync();

        await OpenAsync("/logs", "Logs");
        await Expect(page.GetByLabel("Start time", new() { Exact = true })).ToBeVisibleAsync();
        await page.Locator(".logs-select-button").First.PressAsync("Enter");
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Log details", Exact = true })
            .GetByRole(AriaRole.Button, new() { Name = "Copy JSON", Exact = true })).ToBeVisibleAsync();

        await OpenAsync("/memories", "Memories");
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Memory entries", Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByLabel("Keyword", new() { Exact = true })).ToBeVisibleAsync();

        await OpenAsync("/sources", "Data sources");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Save source", Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText("Local Repo", new() { Exact = true }).First).ToBeVisibleAsync();

        await OpenAsync("/governance", "Governance checks");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Manual adjudication" })).ToHaveCountAsync(0);
        await Expect(page.GetByText("Finding details", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Run governance analysis", Exact = true }).First).ToBeVisibleAsync();

        await OpenAsync("/inbox", "Governance recommendations");
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "Open project work items" })).ToBeVisibleAsync();

        await OpenAsync("/connectivity", "Agent connectivity");
        var recent = page.GetByRole(AriaRole.Region, new() { Name = "Recent observations" });
        await Expect(recent.GetByRole(AriaRole.Columnheader, new() { Name = "Correlation ID" })).ToBeVisibleAsync();

        await OpenAsync("/retention", "Memory retention");
        await page.GetByRole(AriaRole.Button, new() { Name = "Generate retention list", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Columnheader, new() { Name = "Signals and reasons" })).ToBeVisibleAsync();
        await Expect(page.GetByLabel("Review note", new() { Exact = true })).ToBeVisibleAsync();

        await page.ReloadAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Memory retention", Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Sign in to ContextHub", Exact = true })).ToBeVisibleAsync();

        async Task OpenAsync(string route, string heading)
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
            await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
            await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = heading, Exact = true })).ToBeVisibleAsync();
        }
    }

    [Fact]
    public async Task Personal_authentication_setup_should_follow_the_selected_interface_language()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("personal-auth-language", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/account/authentication");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "中文（繁體）", Exact = true })).ToBeVisibleAsync();
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/account/authentication?totpFixture=true").ToString());

        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Personal authentication", Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Set up authenticator", Exact = true }).ClickAsync();
        await Expect(page.GetByLabel("Current account password", new() { Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Cancel setup", Exact = true }).ClickAsync();
        await Expect(page.GetByLabel("Current account password", new() { Exact = true })).ToHaveCountAsync(0);
    }
}
