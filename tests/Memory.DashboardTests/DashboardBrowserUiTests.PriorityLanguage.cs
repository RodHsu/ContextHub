using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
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
