using FluentAssertions;
using Memory.Application;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> McpReferenceViewports =>
        from viewport in DomainLoadViewports
        from english in new[] { false, true }
        from member in new[] { false, true }
        select new object[] { viewport[0], viewport[1], english, member };

    [Theory]
    [MemberData(nameof(McpReferenceViewports))]
    public async Task Mcp_reference_scrolls_its_tables_by_keyboard_and_describes_the_registered_surfaces(int width, int height, bool english, bool member)
    {
        await using var context = await _fixture.CreateContextAsync(new("mcp-reference", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/mcp-tools", english, member);
        string Label(string zh, string en) => english ? en : zh;
        if (member)
        {
            new Uri(page.Url).AbsolutePath.Should().Be("/forbidden");
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = Label("無權限", "Access denied"), Exact = true })).ToBeVisibleAsync();
            await Expect(page.Locator(".mcp-tools-table-shell")).ToHaveCountAsync(0);
            var memberOverflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
            memberOverflow.Should().BeInRange(0, 1);
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var artifact = $"mcp-reference-denied-{width}-{(english ? "en" : "zh-Hant")}-member.png";
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, artifact) });
            return;
        }

        var direct = page.Locator("[aria-labelledby=direct-mcp-table-title]");
        var gateway = page.Locator("[aria-labelledby=chat-gateway-table-title]");
        var rest = page.Locator("[aria-labelledby=rest-api-table-title]");
        var leaseRow = direct.GetByRole(AriaRole.Row).Filter(new() { HasText = "agent_execution_heartbeat / agent_execution_checkpoint" });
        await Expect(leaseRow).ToContainTextAsync(Label(
            "租約已失效或不屬於目前執行者時，會拒絕更新。執行結束後，待辦事項狀態仍需另外更新。",
            "Expired or foreign leases are rejected. Work item status is tracked separately."));
        var relationshipRow = direct.GetByRole(AriaRole.Row).Filter(new() { HasText = "project_hierarchy_get_children / project_hierarchy_set_children" });
        await Expect(relationshipRow).ToContainTextAsync(Label(
            "專案關係只供組織用途。各專案保有獨立的授權、記憶與討論成員。",
            "Relationships organize projects while their access rules remain independent."));
        var oauthRow = rest.GetByRole(AriaRole.Row).Filter(new() { HasText = "/.well-known/*, /oauth/chat/*, /userinfo" });
        await Expect(oauthRow).ToContainTextAsync(Label(
            "提供 /mcp-chat 所需的 OAuth/OIDC 中繼資料，以及用戶端註冊、授權、權杖與使用者資訊端點。",
            "Read OAuth/OIDC metadata and use registration, authorization, token, and user information endpoints."));
        await CheckTableAsync(direct, McpPublishedToolCatalog.BackendToolNames, "direct");
        await CheckTableAsync(gateway, McpPublishedToolCatalog.RestrictedToolNames, "gateway");
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = Label("直連 MCP 工具範例", "Direct MCP tool examples"), Exact = true })).ToHaveCountAsync(1);
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = Label("ChatGPT 閘道工具範例", "ChatGPT gateway tool examples"), Exact = true })).ToHaveCountAsync(1);
        await Expect(rest).ToContainTextAsync("/api/user/preferences");
        await Expect(rest).Not.ToContainTextAsync("/api/user-preferences");
        await CheckScrollAsync(rest, "rest", requireVerticalScroll: false);
        await Expect(page.Locator(".mcp-capabilities-panel .mcp-capability-card").Last.Locator("dd").First)
            .ToHaveTextAsync(Label("Agent 執行", "Agent executions"));
        var overflow = await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        overflow.Should().BeInRange(0, 1);

        await page.ReloadAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(page.GetByText(McpPublishedToolCatalog.AppFacingCatalogVersion, new() { Exact = true })).ToBeVisibleAsync();

        async Task CheckTableAsync(ILocator region, IReadOnlySet<string> registeredNames, string name)
        {
            await CheckScrollAsync(region, name, requireVerticalScroll: true);
            var identifiers = (await region.Locator("tbody td:first-child code").AllTextContentsAsync())
                .SelectMany(row => row.Split(" / ", StringSplitOptions.TrimEntries)).Distinct(StringComparer.Ordinal).ToArray();
            identifiers.Should().NotBeEmpty();
            identifiers.Should().OnlyContain(identifier => registeredNames.Contains(identifier));
        }

        async Task CheckScrollAsync(ILocator region, string name, bool requireVerticalScroll)
        {
            await region.ScrollIntoViewIfNeededAsync();
            await region.FocusAsync();
            await Expect(region).ToBeFocusedAsync();
            var canScroll = await region.EvaluateAsync<bool>("region => region.scrollHeight > region.clientHeight + 1");
            try
            {
                if (requireVerticalScroll || canScroll)
                {
                    await region.PressAsync("Control+End");
                    await page.WaitForFunctionAsync("""
                        label => {
                            const region = document.querySelector("[aria-labelledby='" + label + "']");
                            const lastRow = region.querySelector("tbody tr:last-child").getBoundingClientRect();
                            const regionBounds = region.getBoundingClientRect();
                            return region.scrollTop > 0 && lastRow.top < regionBounds.bottom && lastRow.bottom > regionBounds.top;
                        }
                        """, await region.GetAttributeAsync("aria-labelledby"), new() { Timeout = 2_500 });
                }
                if (await region.EvaluateAsync<bool>("region => region.scrollWidth > region.clientWidth + 1"))
                {
                    await region.PressAsync("ArrowRight");
                    await page.WaitForFunctionAsync("""
                        label => document.querySelector("[aria-labelledby='" + label + "']").scrollLeft > 0
                        """, await region.GetAttributeAsync("aria-labelledby"), new() { Timeout = 2_500 });
                }
            }
            finally
            {
                Directory.CreateDirectory(_fixture.ArtifactDirectory);
                var artifact = $"mcp-reference-{name}-{width}-{(english ? "en" : "zh-Hant")}-admin.png";
                await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, artifact) });
            }
            await Expect(region.Locator("thead th[scope=col]")).ToHaveCountAsync(3);
        }
    }
}
