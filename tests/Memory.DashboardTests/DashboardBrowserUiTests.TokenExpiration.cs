using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    public static IEnumerable<object[]> TokenExpirationCases =>
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        from personal in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, english, personal };

    [Theory]
    [MemberData(nameof(TokenExpirationCases))]
    public async Task Token_expiration_preserves_the_instant_and_keeps_the_current_value_when_blank(int width, int height, bool english, bool personal)
    {
        const string iso = "2031-04-25T23:48:59.123456+05:45";
        const string formatted = "2031/04/25 18:03:59.123456 +00:00";
        const string updated = "2031/04/26 04:10:11.5 -09:30";
        const string updatedUtc = "2031/04/26 13:40:11.5 +00:00";
        await using var context = await _fixture.CreateContextAsync(new("token-expiration", width, height), "Pacific/Honolulu");
        var page = await context.NewPageAsync();
        var route = personal ? "/account/tokens?domainLoad=tokens&accountTokenEditRecovery=true"
            : "/security?domainLoad=security&securityTokenReadbackFailure=true";
        await OpenInventoryLoadAsync(page, route, english, member: personal);

        var editorTitle = personal ? Text("編輯存取權杖權限", "Edit access token permissions") : Text("編輯 Token metadata", "Edit token details");
        var editor = page.Locator(personal ? ".account-tokens-panel .storage-info-panel" : "section.storage-info-panel")
            .Filter(new() { HasText = editorTitle });
        var save = editor.GetByRole(AriaRole.Button, new()
        {
            Name = Text(personal ? "儲存存取權杖" : "儲存 Token", personal ? "Save access token" : "Save token"),
            Exact = true
        });
        var edit = Text("編輯", "Edit");
        var error = page.Locator(".toast-error");
        var createPanel = page.Locator(".security-my-token-panel");
        var rows = personal ? page.Locator(".account-tokens-panel .security-token-table tbody tr")
            : page.GetByRole(AriaRole.Region, new() { Name = Text("Token 管理", "Token management"), Exact = true }).Locator("tbody tr");
        var expiration = editor.GetByLabel(Text("到期時間（留空保留原值）", "Expiration (leave blank to keep current value)"), new() { Exact = true });

        await Expect(rows).ToHaveCountAsync(50);
        if (personal)
        {
            await rows.First.GetByRole(AriaRole.Button, new() { Name = edit, Exact = true }).PressAsync("Enter");
            await expiration.FillAsync(iso);
            await save.PressAsync("Enter");
            await Expect(error).ToContainTextAsync("409");
            await save.PressAsync("Enter");
            await Expect(editor).ToHaveCountAsync(0);
        }
        else
        {
            await createPanel.GetByLabel(Text("Token 名稱", "Token name"), new() { Exact = true }).FillAsync("EXPIRATION-FIXTURE");
            await createPanel.GetByLabel(Text("到期時間（可留空）", "Expiration (optional)"), new() { Exact = true }).FillAsync(iso);
            await createPanel.GetByRole(AriaRole.Button, new() { Name = Text("建立我的 Token", "Create my token"), Exact = true }).PressAsync("Enter");
            await Expect(error).ToContainTextAsync(Text("變更已儲存", "The change was saved"));
            await page.GetByRole(AriaRole.Button, new() { Name = Text("重新讀取", "Reload"), Exact = true }).PressAsync("Enter");
            await Expect(rows.First).ToContainTextAsync("EXPIRATION-FIXTURE");
        }

        await rows.First.GetByRole(AriaRole.Button, new() { Name = edit, Exact = true }).PressAsync("Enter");
        await CaptureAsync("legacy-readback");
        await Expect(expiration).ToHaveValueAsync(formatted, new() { Timeout = 2_000 });

        await expiration.FillAsync("2031/02/30 04:10:11 -09:30");
        await save.PressAsync("Enter");
        await Expect(error).ToContainTextAsync("yyyy/mm/dd");
        await Expect(expiration).ToHaveValueAsync("2031/02/30 04:10:11 -09:30");

        await expiration.FillAsync(updated);
        await save.PressAsync("Enter");
        await Expect(editor).ToHaveCountAsync(0);
        await rows.First.GetByRole(AriaRole.Button, new() { Name = edit, Exact = true }).PressAsync("Enter");
        await Expect(expiration).ToHaveValueAsync(updatedUtc);
        await CaptureAsync("updated-readback");

        await expiration.ClearAsync();
        await save.PressAsync("Enter");
        await Expect(editor).ToHaveCountAsync(0);
        await rows.First.GetByRole(AriaRole.Button, new() { Name = edit, Exact = true }).PressAsync("Enter");
        await Expect(expiration).ToHaveValueAsync(updatedUtc);
        await CaptureAsync("blank-preserved");

        string Text(string zh, string en) => english ? en : zh;

        async Task CaptureAsync(string scene)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            var fileName = $"token-expiration-{width}-{(english ? "en" : "zh-Hant")}-{(personal ? "personal" : "security")}-{scene}.png";
            await editor.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, fileName) });
            (await expiration.EvaluateAsync<bool>("""
                input => {
                    const style = getComputedStyle(input);
                    const context = document.createElement('canvas').getContext('2d');
                    context.font = style.font;
                    const available = input.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
                    return context.measureText(input.value).width <= available + 1;
                }
                """)).Should().BeTrue("the whole date and offset must fit in the field");
            (await page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")).Should().BeInRange(0, 1);
        }
    }
}
