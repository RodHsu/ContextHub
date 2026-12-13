using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    private static readonly (int Width, int Height, bool English)[] DomainLoadViewportCases =
    [
        (320, 700, false), (390, 844, true), (768, 1024, false), (1024, 768, true), (1440, 900, true)
    ];

    public static IEnumerable<object[]> DomainLoadViewports =>
        DomainLoadViewportCases.Select(viewport => new object[] { viewport.Width, viewport.Height, viewport.English });

    public static IEnumerable<object[]> DiagnosticLocalTimestampCases =>
        from viewport in DomainLoadViewportCases
        from executions in new[] { false, true }
        select new object[] { viewport.Width, viewport.Height, viewport.English, executions };

    [Theory]
    [MemberData(nameof(DiagnosticLocalTimestampCases))]
    public async Task Diagnostic_Timestamps_Use_Browser_Date_And_Keep_The_Original_Instant(int width, int height, bool english, bool executions)
    {
        var zoneId = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var route = executions ? "agent-executions" : "connectivity";
        var fixture = executions ? "executions" : "connectivity";
        await using var context = await _fixture.CreateContextAsync(new("diagnostic-local-time", width, height), zoneId);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, $"/{route}?domainLoad={fixture}&diagnosticLocalTime=true", english);
        Assert.Equal(zoneId, await page.EvaluateAsync<string>("Intl.DateTimeFormat().resolvedOptions().timeZone"));

        var region = executions ? english ? "Recent executions" : "近期執行" : english ? "Recent observations" : "最近觀測";
        var rows = page.GetByRole(AriaRole.Region, new() { Name = region, Exact = true }).Locator("tbody tr");
        DateTimeOffset expectedAfterReload;
        if (executions)
        {
            var leaseAt = await AssertTimestampAsync(rows.First.Locator("td").Nth(3).Locator("time"));
            var updated = rows.Last.Locator("td").Nth(4).Locator("time");
            var updatedAt = await AssertTimestampAsync(updated);
            expectedAfterReload = updatedAt;
            Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 15, 0, TimeSpan.Zero), leaseAt);
            Assert.Equal(new DateTimeOffset(2026, 11, 30, 23, 35, 0, TimeSpan.Zero), updatedAt);
            var acrossMidnight = english ? leaseAt : updatedAt;
            Assert.NotEqual(acrossMidnight.UtcDateTime.Date, TimeZoneInfo.ConvertTime(acrossMidnight, zone).Date);
            await rows.Last.GetByRole(AriaRole.Button).PressAsync("Enter");
            var audit = page.GetByRole(AriaRole.Region, new() { Name = english ? "Execution audit details" : "執行稽核明細", Exact = true });
            Assert.Equal(DateTimeOffset.UnixEpoch.AddDays(20_000), await AssertTimestampAsync(audit.Locator("time").First));
            await RecordInventoryLoadAsync(page, route, width, english, 25, "browser-local-audit-time");
        }
        else
        {
            var summary = page.GetByRole(AriaRole.Region, new() { Name = english ? "Summary trends" : "摘要趨勢", Exact = true });
            await AssertTimestampAsync(summary.Locator("time").First);
            await Expect(rows.Last).ToContainTextAsync("browser-test-100");
            expectedAfterReload = await AssertTimestampAsync(rows.Last.Locator("time"));
            await RecordInventoryLoadAsync(page, route, width, english, 100, "browser-local-observation-time");
        }

        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        Assert.Equal(expectedAfterReload, await AssertTimestampAsync(rows.Last.Locator("time").Last));

        async Task<DateTimeOffset> AssertTimestampAsync(ILocator timestamp)
        {
            await Expect(timestamp).ToBeVisibleAsync();
            var raw = await timestamp.GetAttributeAsync("datetime");
            Assert.True(DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant));
            Assert.Equal(TimeSpan.Zero, instant.Offset);
            var expected = TimeZoneInfo.ConvertTime(instant, zone).ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
            await Expect(timestamp).ToHaveTextAsync(expected);
            return instant;
        }
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Domain_500_skill_commands_preserve_selection_and_recover_readback(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("skill-command-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/skills?domainLoad=skills&skillCommandRecovery=true", english);
        var skills = page.Locator(".credential-name-button");
        await Expect(skills).ToHaveCountAsync(500);
        await skills.Last.PressAsync("Enter");
        await Expect(skills.Last).ToHaveAttributeAsync("aria-current", "true");
        var scope = page.GetByLabel(english ? "Scope value" : "範圍值", new() { Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Upsert binding" : "儲存綁定", Exact = true });
        var error = page.GetByRole(AriaRole.Alert);
        var scopeMenu = page.GetByRole(AriaRole.Combobox, new() { Name = english ? "Binding scope" : "綁定範圍", Exact = true });
        await Expect(scopeMenu.GetByRole(AriaRole.Option, new() { Name = english ? "Project" : "專案", Exact = true }))
            .ToHaveAttributeAsync("value", "Project");
        var modeMenu = page.GetByRole(AriaRole.Combobox, new() { Name = english ? "Mode" : "模式", Exact = true });
        await Expect(modeMenu.GetByRole(AriaRole.Option, new() { Name = english ? "Recommended" : "建議使用", Exact = true }))
            .ToHaveAttributeAsync("value", "Recommended");
        await scope.FillAsync("fixture-project-recovery");
        await save.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english
            ? "Saving the binding failed. An unexpected error occurred."
            : "儲存綁定失敗：發生未預期錯誤。");
        await Expect(scope).ToHaveValueAsync("fixture-project-recovery");
        await error.ScrollIntoViewIfNeededAsync();
        await RecordInventoryLoadAsync(page, "skills", width, english, 500, "binding-conflict");

        await save.PressAsync("Enter");
        await Expect(page.Locator(".status-badge").Filter(new() { HasText = "fixture-project-recovery" })).ToBeVisibleAsync();
        await Expect(error).ToHaveCountAsync(0);

        var revision = page.GetByLabel(english ? "Observed revision" : "觀測到的修訂版", new() { Exact = true });
        var hash = page.GetByLabel(english ? "Observed hash" : "觀測到的雜湊", new() { Exact = true });
        var record = page.GetByRole(AriaRole.Button, new() { Name = english ? "Record source observation" : "記錄來源觀測", Exact = true });
        await revision.FillAsync("phase2-revision");
        await hash.FillAsync(new string('a', 64));
        await record.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english
            ? "The source observation was recorded. Refresh to confirm the latest results."
            : "來源觀測已記錄。請重新整理確認最新結果。");
        var observation = page.Locator(".status-badge[title=InSync]").Filter(new() { HasText = "phase2-revision" });
        await Expect(observation).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh" : "重新整理", Exact = true }).PressAsync("Enter");
        await Expect(observation).ToBeVisibleAsync();
        await Expect(observation).ToContainTextAsync(english ? "In sync" : "一致");
        await Expect(error).ToHaveCountAsync(0);
        await record.PressAsync("Enter");
        var success = page.GetByRole(AriaRole.Status).Filter(new()
        {
            HasText = english ? "The new source observation was verified." : "已核對新增的來源觀測。"
        });
        await Expect(success).ToHaveCountAsync(1);
        await skills.First.PressAsync("Enter");
        await Expect(observation).ToHaveCountAsync(0);
        await Expect(success).ToHaveCountAsync(0);
        await Expect(revision).ToHaveValueAsync(string.Empty);
        await Expect(hash).ToHaveValueAsync(string.Empty);
    }

    [Theory]
    [InlineData(320, 700, false)]
    [InlineData(390, 844, true)]
    public async Task Security_token_receipt_remains_copyable_if_the_list_refresh_fails(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("security-token-receipt", width, height));
        await context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/security?domainLoad=security&securityTokenReadbackFailure=true", english);
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = english ? "My tokens" : "我的權杖", Exact = true })).ToBeVisibleAsync();
        var create = page.GetByRole(AriaRole.Button, new() { Name = english ? "Create my token" : "建立我的權杖", Exact = true });
        await create.PressAsync("Enter");
        var error = page.Locator(".toast-error");
        var receipt = page.Locator(".security-token-secret-panel");
        var plaintext = receipt.Locator("textarea");
        await Expect(error).ToContainTextAsync(english ? "The change was saved." : "變更已儲存。");
        await Expect(receipt).ToBeVisibleAsync();
        var expected = await plaintext.InputValueAsync();
        Assert.NotEmpty(expected);
        await receipt.GetByRole(AriaRole.Button, new() { Name = english ? "Copy token" : "複製權杖", Exact = true }).PressAsync("Enter");
        await Expect(page.Locator(".toast:not(.toast-error)")).ToHaveTextAsync(english ? "Full token copied." : "已複製完整權杖。");
        Assert.Equal(expected, await page.EvaluateAsync<string>("navigator.clipboard.readText()"));

        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Reload" : "重新讀取", Exact = true }).PressAsync("Enter");
        await Expect(create).ToBeEnabledAsync();
        await Expect(plaintext).ToHaveValueAsync(expected);
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = english ? "My tokens" : "我的權杖", Exact = true })
            .Locator("tbody tr").First).ToContainTextAsync("admin MCP");
        await page.GetByRole(AriaRole.Button, new() { Name = "unavailable-security-tenant", Exact = true }).PressAsync("Enter");
        await Expect(receipt).ToHaveCountAsync(0);
    }

    [Theory]
    [MemberData(nameof(ConfirmationLanguageViewports))]
    public async Task Domain_500_security_commands_keep_input_and_recover_readback(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("security-command-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/security?domainLoad=security&securityCommandRecovery=true", english);
        var users = page.GetByRole(AriaRole.Region, new() { Name = english ? "Account management" : "帳戶管理", Exact = true });
        var grants = page.GetByRole(AriaRole.Region, new() { Name = english ? "Project grants" : "專案授權", Exact = true });
        var error = page.Locator(".toast-error");
        var project = page.GetByLabel(english ? "ProjectId" : "專案 ID", new() { Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = english ? "Save grant" : "儲存授權", Exact = true });
        await Expect(users.Locator("tbody tr")).ToHaveCountAsync(50);
        await project.FillAsync("phase2-grant-recovery");
        await save.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english
            ? "Confirming the security operation failed. The API returned 409 Conflict."
            : "確認安全管理操作失敗：API 回應 409 Conflict。");
        await Expect(project).ToHaveValueAsync("phase2-grant-recovery");
        await Expect(grants.GetByText("phase2-grant-recovery", new() { Exact = true })).ToHaveCountAsync(0);
        await RecordInventoryLoadAsync(page, "security", width, english, 50, "grant-conflict");

        await save.PressAsync("Enter");
        await Expect(page.Locator(".toast:not(.toast-error)")).ToContainTextAsync("phase2-grant-recovery");
        await Expect(error).ToHaveTextAsync(english
            ? "The change was saved. Reload security data to see the latest results."
            : "變更已儲存。請重新讀取安全管理資料以查看最新結果。");
        await AssertTokenFeedbackIsStackedAsync(page, english);
        await RecordInventoryLoadAsync(page, "security", width, english, 50, "grant-feedback-stacked");
        await Expect(save).ToBeDisabledAsync();
        var tokenTable = page.GetByRole(AriaRole.Region, new() { Name = english ? "Token management" : "權杖管理", Exact = true });
        await Expect(tokenTable.GetByRole(AriaRole.Button, new() { Name = english ? "Edit" : "編輯", Exact = true }).First).ToBeDisabledAsync();
        await Expect(grants.GetByText("phase2-grant-recovery", new() { Exact = true })).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Reload" : "重新讀取", Exact = true }).PressAsync("Enter");
        await Expect(grants.GetByText("phase2-grant-recovery", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.Locator("select option[value='phase2-grant-recovery']")).ToHaveCountAsync(2);
        await Expect(save).ToBeEnabledAsync();
        await Expect(tokenTable.GetByRole(AriaRole.Button, new() { Name = english ? "Edit" : "編輯", Exact = true }).First).ToBeEnabledAsync();

        var username = page.GetByLabel(english ? "Username" : "帳號", new() { Exact = true });
        var add = page.GetByRole(AriaRole.Button, new() { Name = english ? "Add account" : "新增帳戶", Exact = true });
        await username.FillAsync("admin");
        await page.GetByLabel(english ? "Display name" : "顯示名稱", new() { Exact = true }).Last.FillAsync("Recovery member");
        await add.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english ? "This username already exists in the tenant." : "此帳號已存在於租戶中。");
        await Expect(username).ToHaveValueAsync("admin");
        await username.FillAsync("000-recovery-user");
        await add.PressAsync("Enter");
        await Expect(users.Locator("tbody tr").First).ToContainTextAsync("000-recovery-user");
        await Expect(error).ToHaveCountAsync(0);
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Domain_500_skill_export_recovers_at_the_selected_version(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("skill-export-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/skills?domainLoad=skills&skillExportRecovery=true", english);
        var skills = page.Locator(".credential-name-button");
        await Expect(skills).ToHaveCountAsync(500);
        await skills.Last.PressAsync("Enter");
        await Expect(skills.Last).ToHaveAttributeAsync("aria-current", "true");
        await Expect(skills.Last).ToContainTextAsync("LOAD-SKILL-500");
        var export = page.GetByRole(AriaRole.Button, new() { Name = english ? "Export" : "匯出", Exact = true });
        var error = page.GetByRole(AriaRole.Alert);
        var bundle = page.Locator(".code-block").Filter(new() { HasText = "SKILL.md" });
        await export.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english
            ? "Exporting the skill package failed. An unexpected error occurred. Export again."
            : "匯出技能套件失敗：發生未預期錯誤。 請重新匯出。");
        await Expect(bundle).ToHaveCountAsync(0);
        await error.ScrollIntoViewIfNeededAsync();
        await RecordInventoryLoadAsync(page, "skills", width, english, 500, "export-error");

        await skills.First.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        await skills.Last.PressAsync("Enter");
        await export.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        await Expect(bundle).ToContainTextAsync(Convert.ToBase64String("Synthetic export recovery fixture"u8));
        await Expect(skills.Last).ToHaveAttributeAsync("aria-current", "true");
        await skills.First.PressAsync("Enter");
        await Expect(bundle).ToHaveCountAsync(0);
    }

    [Theory]
    [MemberData(nameof(ConfirmationLanguageViewports))]
    public async Task Domain_500_personal_token_edit_recovers_from_a_localized_conflict(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("personal-token-edit-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/account/tokens?domainLoad=tokens&accountTokenEditRecovery=true&accountTokenEditReadbackFailure=true", english, member: true);
        var rows = page.Locator(".security-token-table tbody tr");
        await Expect(rows).ToHaveCountAsync(50);
        await rows.First.GetByRole(AriaRole.Button, new() { Name = english ? "Edit" : "編輯", Exact = true }).PressAsync("Enter");

        var editor = page.Locator(".storage-info-panel");
        var name = editor.GetByLabel(english ? "Name" : "名稱", new() { Exact = true });
        await name.FillAsync("LOAD-TOKEN-001 renamed");
        var save = editor.GetByRole(AriaRole.Button, new() { Name = english ? "Save access token" : "儲存存取權杖", Exact = true });
        var error = page.Locator(".toast-error");
        var expiration = editor.GetByLabel(english ? "Expiration (leave blank to keep current value)" : "到期時間（留空保留原值）", new() { Exact = true });
        await expiration.FillAsync("invalid expiration");
        await save.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english
            ? "Enter yyyy/mm/dd HH:mm:ss and a UTC offset (for example, +08:00), or paste ISO 8601."
            : "請輸入 yyyy/mm/dd HH:mm:ss 及時差（例如 +08:00），或貼上 ISO 8601。");
        await expiration.ClearAsync();
        await save.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english
            ? "Confirming the access token operation failed. The API returned 409 Conflict."
            : "確認存取權杖操作失敗：API 回應 409 Conflict。");
        await Expect(name).ToHaveValueAsync("LOAD-TOKEN-001 renamed");
        await Expect(rows.First).Not.ToContainTextAsync("LOAD-TOKEN-001 renamed");
        await RecordInventoryLoadAsync(page, "account-tokens", width, english, 50, "edit-conflict");

        await save.PressAsync("Enter");
        await Expect(editor).ToHaveCountAsync(0);
        await Expect(page.Locator(".toast:not(.toast-error)")).ToHaveTextAsync(english
            ? "Updated token LOAD-TOKEN-001 renamed."
            : "已更新權杖 LOAD-TOKEN-001 renamed。");
        await Expect(error).ToContainTextAsync(english ? "Reload the list to confirm the change." : "請重新讀取清單以確認變更結果。");
        await AssertTokenFeedbackIsStackedAsync(page, english);
        await RecordInventoryLoadAsync(page, "account-tokens", width, english, 50, "edit-feedback-stacked");
        await Expect(rows.First).Not.ToContainTextAsync("LOAD-TOKEN-001 renamed");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Reload" : "重新讀取", Exact = true }).PressAsync("Enter");
        await Expect(rows.First).ToContainTextAsync("LOAD-TOKEN-001 renamed");
        await Expect(rows).ToHaveCountAsync(50);
        await Expect(error).ToHaveCountAsync(0);
    }

    private static async Task AssertTokenFeedbackIsStackedAsync(IPage page, bool english)
    {
        var notifications = page.GetByRole(AriaRole.Region, new() { Name = english ? "Operation notifications" : "操作通知", Exact = true });
        await Expect(notifications.Locator(".dashboard-toast-messages")).ToHaveAttributeAsync("aria-live", "polite");
        await notifications.ScrollIntoViewIfNeededAsync();
        Assert.True(await notifications.EvaluateAsync<bool>("""
            region => region.getBoundingClientRect().bottom <= region.nextElementSibling.getBoundingClientRect().top
            """), "Operation notifications must leave room for the page controls.");
        var visibleWithoutOverlap = await notifications.Locator(".toast").EvaluateAllAsync<bool>("""
            elements => {
                if (elements.length !== 2) return false;
                const [message, warning] = elements.map(element => element.getBoundingClientRect());
                return message.bottom <= warning.top && message.top >= 0 && warning.bottom <= innerHeight &&
                    message.left >= 0 && warning.left >= 0 && message.right <= innerWidth && warning.right <= innerWidth;
            }
            """);
        Assert.True(visibleWithoutOverlap, "Both operation notifications must fit and appear without overlap.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_long_token_confirmation_can_be_scrolled_in_a_short_viewport(bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("short-token-feedback", 320, 256));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/account/tokens?domainLoad=tokens&accountTokenEditRecovery=true&accountTokenEditReadbackFailure=true", english, member: true);
        var rows = page.Locator(".security-token-table tbody tr");
        await Expect(rows).ToHaveCountAsync(50);
        await rows.First.GetByRole(AriaRole.Button, new() { Name = english ? "Edit" : "編輯", Exact = true }).PressAsync("Enter");
        var editor = page.Locator(".account-tokens-panel .storage-info-panel");
        var longName = "LOAD-TOKEN-001 長名稱 " + new string('W', 800);
        await editor.GetByLabel(english ? "Name" : "名稱", new() { Exact = true }).FillAsync(longName);
        var save = editor.GetByRole(AriaRole.Button, new() { Name = english ? "Save access token" : "儲存存取權杖", Exact = true });
        await save.PressAsync("Enter");
        await Expect(page.Locator(".toast-error")).ToContainTextAsync("409");
        await save.PressAsync("Enter");

        var notifications = page.GetByRole(AriaRole.Region, new() { Name = english ? "Operation notifications" : "操作通知", Exact = true });
        await Expect(notifications.Locator(".toast:not(.toast-error)")).ToContainTextAsync(longName);
        await Expect(notifications.Locator(".toast-error")).ToContainTextAsync(english ? "Reload the list" : "請重新讀取清單");
        var reload = page.GetByRole(AriaRole.Button, new() { Name = english ? "Reload" : "重新讀取", Exact = true });
        await reload.FocusAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(notifications).ToBeFocusedAsync();
        var geometry = await notifications.EvaluateAsync<double[]>("""
            region => {
                const bounds = region.getBoundingClientRect();
                return [bounds.top, innerHeight - bounds.bottom, region.scrollHeight - region.clientHeight,
                    region.scrollWidth - region.clientWidth, document.documentElement.scrollWidth - innerWidth];
            }
            """);
        Assert.True(geometry[0] >= 0 && geometry[1] >= 0 && geometry[2] > 0 && geometry[3] <= 1 && geometry[4] <= 1,
            $"Expected a bounded, vertically scrollable region. Geometry: {string.Join(", ", geometry)}");
        // Keep focus beyond the previous notification dismissal delay.
        await Task.Delay(TimeSpan.FromSeconds(3.2));
        await page.Keyboard.PressAsync("End");
        await Expect(notifications.Locator(".toast-error")).ToBeInViewportAsync(new() { Ratio = 0.99f });
        await RecordInventoryLoadAsync(page, "account-tokens", 320, english, 50, "long-feedback-keyboard-scrolled");
        await page.Keyboard.PressAsync("Tab");
        await Expect(notifications.GetByRole(AriaRole.Button, new() { Name = english ? "Dismiss notifications" : "關閉通知", Exact = true })).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(notifications.Locator(".toast")).ToHaveCountAsync(0);
        await Expect(reload).ToBeFocusedAsync();
    }

    public static IEnumerable<object[]> RevokedTokenFilterCases =>
        from member in new[] { true, false }
        from viewport in DomainLoadViewportCases
        from english in new[] { false, true }
        select new object[] { member, viewport.Width, viewport.Height, english };

    [Theory]
    [MemberData(nameof(RevokedTokenFilterCases))]
    public async Task Domain_500_revoked_token_filter_updates_and_recovers(bool member, int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("revoked-token-filter", width, height));
        var page = await context.NewPageAsync();
        var route = member ? "account/tokens" : "security";
        var artifactRoute = member ? "account-tokens" : "security";
        await OpenInventoryLoadAsync(page, $"/{route}?revokedTokenFilter=true", english, member);
        var rows = member
            ? page.Locator(".security-token-table tbody tr")
            : page.GetByRole(AriaRole.Region, new() { Name = english ? "Token management" : "權杖管理" }).Locator("tbody tr");
        var next = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "Token pagination" : "權杖分頁", Exact = true })
            .GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        var filter = page.GetByRole(AriaRole.Checkbox, new() { Name = english ? "Include revoked tokens" : "顯示已撤銷", Exact = true });
        var error = page.Locator(".toast-error");
        var editor = page.GetByRole(AriaRole.Button, new()
        {
            Name = member ? (english ? "Save access token" : "儲存存取權杖") : (english ? "Save token" : "儲存權杖"),
            Exact = true
        });

        await Expect(rows.First).ToContainTextAsync("LOAD-TOKEN-002");
        await next.PressAsync("Enter");
        await Expect(rows.First).ToContainTextAsync("LOAD-TOKEN-052");
        await rows.First.GetByRole(AriaRole.Button, new() { Name = english ? "Edit" : "編輯", Exact = true }).PressAsync("Enter");
        await Expect(editor).ToBeVisibleAsync();
        await filter.PressAsync("Space");
        await RecordInventoryLoadAsync(page, artifactRoute, width, english, 50, "after-first-filter-activation");
        await Expect(error).ToContainTextAsync("503");
        await Expect(filter).Not.ToBeCheckedAsync();
        await Expect(filter).ToBeFocusedAsync();
        await Expect(rows.First).ToContainTextAsync("LOAD-TOKEN-052");
        await Expect(editor).ToBeVisibleAsync();
        await RecordInventoryLoadAsync(page, artifactRoute, width, english, 50, "filter-retry-ready");

        await page.Keyboard.PressAsync("Space");
        await Expect(rows.First).ToContainTextAsync("LOAD-TOKEN-001");
        await Expect(filter).ToBeCheckedAsync();
        await Expect(error).ToHaveCountAsync(0);
        await Expect(editor).ToHaveCountAsync(0);
        await Expect(rows.First.GetByRole(AriaRole.Button, new() { Name = english ? "Edit" : "編輯", Exact = true })).ToBeDisabledAsync();
        await RecordInventoryLoadAsync(page, artifactRoute, width, english, 50, "revoked-row-readback");
        await ReadInventoryPagesAsync(rows, next, "LOAD-TOKEN", 50);
        await Expect(rows.Last).ToContainTextAsync("LOAD-TOKEN-500");

        await filter.ClickAsync();
        await Expect(filter).Not.ToBeCheckedAsync();
        await Expect(rows.First).ToContainTextAsync("LOAD-TOKEN-002");
        await RecordInventoryLoadAsync(page, artifactRoute, width, english, 50, "active-filter-restored");
    }

    [Theory]
    [InlineData(true, 320, 700, false)]
    [InlineData(true, 390, 844, true)]
    [InlineData(false, 320, 700, false)]
    [InlineData(false, 390, 844, true)]
    public async Task Domain_500_revoked_token_filter_denial_clears_the_previous_snapshot(bool member, int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("revoked-token-filter-denial", width, height));
        var page = await context.NewPageAsync();
        var route = member ? "account/tokens" : "security";
        var artifactRoute = member ? "account-tokens" : "security";
        await OpenInventoryLoadAsync(page, $"/{route}?revokedTokenFilter=forbidden", english, member);
        var rows = member
            ? page.Locator(".security-token-table tbody tr")
            : page.GetByRole(AriaRole.Region, new() { Name = english ? "Token management" : "權杖管理" }).Locator("tbody tr");
        var filter = page.GetByRole(AriaRole.Checkbox, new() { Name = english ? "Include revoked tokens" : "顯示已撤銷", Exact = true });
        var create = page.GetByRole(AriaRole.Button, new()
        {
            Name = member ? (english ? "Create access token" : "建立存取權杖") : (english ? "Create my token" : "建立我的權杖"),
            Exact = true
        });
        var receipt = page.Locator(".security-token-secret-panel");
        await create.PressAsync("Enter");
        await Expect(receipt).ToBeVisibleAsync();
        await Expect(rows.First).ToContainTextAsync("LOAD-TOKEN-002");

        await filter.PressAsync("Space");
        await Expect(page.Locator(".toast-error")).ToContainTextAsync("403");
        await Expect(rows).ToHaveCountAsync(0);
        await Expect(receipt).ToHaveCountAsync(0);
        if (member)
            await Expect(create).ToBeDisabledAsync();
        else
        {
            await Expect(create).ToHaveCountAsync(0);
            await Expect(page.GetByRole(AriaRole.Button, new() { Name = english ? "Create token" : "建立權杖", Exact = true })).ToBeDisabledAsync();
        }
        await Expect(filter).ToBeDisabledAsync();
        await Expect(filter).Not.ToBeCheckedAsync();
        await RecordInventoryLoadAsync(page, artifactRoute, width, english, 0, "filter-denied-cleared");

        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Reload" : "重新讀取", Exact = true }).PressAsync("Enter");
        await Expect(rows.First).ToContainTextAsync("LOAD-TOKEN-002");
        await Expect(receipt).ToHaveCountAsync(0);
        await Expect(create).ToBeEnabledAsync();
        await RecordInventoryLoadAsync(page, artifactRoute, width, english, 50, "filter-authorized-reload");
    }

    public static IEnumerable<object[]> DomainReadRecoveryCases =>
        from fixture in new[] { "tokens", "skills" }
        from viewport in DomainLoadViewportCases
        select new object[] { fixture, viewport.Width, viewport.Height, viewport.English };

    [Theory]
    [MemberData(nameof(DomainReadRecoveryCases))]
    public async Task Domain_500_tokens_and_skills_recover_from_a_localized_read_failure(string fixture, int width, int height, bool english)
    {
        var tokens = fixture == "tokens";
        var route = tokens ? "/account/tokens" : "/skills";
        await using var context = await _fixture.CreateContextAsync(new($"{fixture}-read-recovery", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, $"{route}?domainLoad={fixture}&dashboardReadRecovery={fixture}", english, member: tokens);

        var error = page.Locator(tokens ? ".toast-error" : ".skills-page-body > [role=alert]");
        var title = tokens
            ? (english ? "My access tokens" : "我的存取權杖")
            : (english ? "Agent skills" : "Agent 技能");
        await Expect(error).ToHaveTextAsync(english
            ? $"{title} could not be loaded. An unexpected error occurred."
            : $"{title} 載入失敗。 發生未預期錯誤。");
        await RecordInventoryLoadAsync(page, fixture, width, english, 0, "first-read-failure");

        var retry = page.GetByRole(AriaRole.Button, new()
        {
            Name = tokens ? (english ? "Reload" : "重新讀取") : (english ? "Refresh" : "重新整理"),
            Exact = true
        });
        await retry.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        var rows = page.Locator(tokens ? ".security-token-table tbody tr" : ".credential-name-button")
            .Filter(new() { HasTextRegex = new Regex(tokens ? "LOAD-TOKEN-" : "^LOAD-SKILL-") });
        await Expect(rows).ToHaveCountAsync(tokens ? 50 : 500);
        await Expect(rows.Last).ToContainTextAsync(tokens ? "LOAD-TOKEN-050" : "LOAD-SKILL-500");
        await RecordInventoryLoadAsync(page, fixture, width, english, tokens ? 50 : 500, "retry-readback");

        await retry.PressAsync("Enter");
        await Expect(error).ToHaveTextAsync(english
            ? $"{title} could not be refreshed. Showing the last available data. An unexpected error occurred."
            : $"{title} 刷新失敗，保留最後一份可用資料。 發生未預期錯誤。");
        await Expect(rows).ToHaveCountAsync(tokens ? 50 : 500);
        await retry.PressAsync("Enter");
        await Expect(error).ToHaveCountAsync(0);
        await Expect(rows.Last).ToContainTextAsync(tokens ? "LOAD-TOKEN-050" : "LOAD-SKILL-500");
    }

    public static IEnumerable<object[]> DomainLoadQueues =>
        from queue in new[]
        {
            (Route: "/governance", Fixture: "governance", Marker: "FINDING"),
            (Route: "/inbox", Fixture: "inbox", Marker: "SUGGESTION"),
            (Route: "/chatgpt-proposals", Fixture: "proposals", Marker: "PROPOSAL")
        }
        from viewport in DomainLoadViewportCases
        select new object[] { queue.Route, queue.Fixture, queue.Marker, viewport.Width, viewport.Height, viewport.English };

    public static IEnumerable<object[]> DomainLoadRegistries =>
        from registry in new[]
        {
            (Route: "/skills", Fixture: "skills", Marker: "SKILL", List: ".credential-name-button", Detail: ".subpanel-title"),
            (Route: "/evaluation", Fixture: "evaluation", Marker: "SUITE", List: ".review-item-button", Detail: ".detail-scroll-shell dd"),
            (Route: "/secrets", Fixture: "secrets", Marker: "SECRET", List: ".credential-name-button", Detail: ".domain-detail-panel .panel-title")
        }
        from viewport in DomainLoadViewportCases
        select new object[]
        {
            registry.Route, registry.Fixture, registry.Marker, registry.List, registry.Detail,
            viewport.Width, viewport.Height, viewport.English
        };

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Domain_500_preferences_reaches_last_page_and_edits_the_last_entry(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("preference-domain-load", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/preferences?domainLoad=preferences", english, member: true);
        var pagination = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "Preference pagination" : "偏好分頁" });
        await Expect(pagination).ToContainTextAsync("500");
        await pagination.GetByRole(AriaRole.Button, new() { Name = english ? "Last page" : "最後一頁" }).PressAsync("Enter");
        var rows = page.Locator(".preferences-list-scroll-shell article.stack-item");
        await Expect(rows).ToHaveCountAsync(10);
        await Expect(rows.Last).ToContainTextAsync("LOAD-PREFERENCE-500");
        await rows.Last.GetByRole(AriaRole.Button, new() { Name = english ? "Edit preference-load-500" : "編輯 preference-load-500", Exact = true }).PressAsync("Enter");
        await Expect(page.GetByLabel(english ? "Key" : "鍵值", new() { Exact = true })).ToHaveValueAsync("preference-load-500");
        await RecordInventoryLoadAsync(page, "preferences", width, english, 10, "edit-last");
    }

    [Theory]
    [MemberData(nameof(ConfirmationLanguageViewports))]
    [InlineData(375, 800, false)]
    [InlineData(375, 800, true)]
    public async Task Graph_Refresh_Failure_Preserves_The_Localized_Graph_And_Can_Be_Retried(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("graph-refresh-failure", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/graph?domainLoad=graph&graphRefreshFailure=true", english, member: !english);
        var nodes = page.Locator("[data-graph-node-id]");
        var limit = page.GetByLabel(english ? "Node limit" : "節點上限");
        var project = page.GetByLabel(english ? "Project view" : "專案檢視", new() { Exact = true });
        var status = page.Locator(".graph-status-strip");
        var timestamp = page.Locator(".refresh-status-time .client-local-time");
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh graph" : "更新圖譜", Exact = true });
        var banner = page.GetByRole(AriaRole.Alert).Filter(new() { HasText = english ? "Could not refresh the memory graph" : "無法更新記憶圖譜" });
        await Expect(nodes.First).ToBeVisibleAsync();
        var originalNode = await nodes.First.GetAttributeAsync("data-graph-node-id");

        await project.SelectOptionAsync("ContextHub");
        await Expect(timestamp).ToBeVisibleAsync();
        var previousRefresh = await timestamp.GetAttributeAsync("data-local-iso");
        await Expect(timestamp).Not.ToHaveAttributeAsync("data-local-iso", previousRefresh!);
        await Expect(status).ToContainTextAsync(english ? "Integrated view of all projects" : "全部專案整合視圖");
        await limit.FillAsync("119");
        await Expect(refresh).ToBeEnabledAsync();
        await limit.PressAsync("Enter");
        await Expect(banner).ToHaveTextAsync(english ? "Could not refresh the memory graph. Try refreshing again." : "無法更新記憶圖譜，請再試一次。");
        var fitsInBanner = await banner.EvaluateAsync<bool>("""
            element => {
                const content = document.createRange();
                content.selectNodeContents(element);
                const text = content.getBoundingClientRect();
                const frame = element.getBoundingClientRect();
                const workspace = element.nextElementSibling.getBoundingClientRect();
                return text.bottom <= frame.bottom + 1 && text.right <= frame.right + 1 && frame.bottom <= workspace.top;
            }
            """);
        fitsInBanner.Should().BeTrue("the localized message and its alert should fit above the graph workspace");
        await Expect(nodes.First).ToHaveAttributeAsync("data-graph-node-id", originalNode!);
        await Expect(status).ToContainTextAsync(english ? "Integrated view of all projects" : "全部專案整合視圖");
        await Expect(project).ToHaveValueAsync("ContextHub");
        await Expect(limit).ToHaveValueAsync("119");
        await Expect(page.GetByText("GRAPH_FIXTURE_UNAVAILABLE", new() { Exact = false })).ToHaveCountAsync(0);
        var failedRefresh = await timestamp.GetAttributeAsync("data-local-iso");
        await Expect(timestamp).Not.ToHaveAttributeAsync("data-local-iso", failedRefresh!);
        await Expect(banner).ToBeVisibleAsync();
        await RecordInventoryLoadAsync(page, "graph", width, english, await nodes.CountAsync(), "refresh-failure");

        await limit.FillAsync("120");
        await Expect(refresh).ToBeEnabledAsync();
        await limit.PressAsync("Enter");
        await Expect(banner).ToHaveCountAsync(0);
        await Expect(status).ToContainTextAsync(english ? "Project · ContextHub" : "專案 · ContextHub");
        await Expect(page.Locator(".graph-alert")).ToHaveTextAsync(english
            ? "Loaded 120 nodes. Refine the filters to see more relevant relationships."
            : "已載入 120 個節點。請調整篩選條件，查看更相關的關係。");
        await RecordInventoryLoadAsync(page, "graph", width, english, await nodes.CountAsync(), "refresh-recovered");

        var filters = page.GetByRole(AriaRole.Search, new() { Name = english ? "Graph scope" : "圖譜範圍", Exact = true });
        var advanced = filters.Locator(".graph-advanced-filter");
        await Expect(advanced.Locator("summary small")).ToHaveTextAsync(english
            ? "Referenced projects, tags, source, scope, type, and status"
            : "參考專案、標籤、來源、範圍、類型與狀態");
        await advanced.Locator("summary").PressAsync("Enter");
        var tag = advanced.GetByRole(AriaRole.Textbox, new() { Name = english ? "Tag" : "標籤", Exact = true });
        var source = advanced.GetByRole(AriaRole.Textbox, new() { Name = english ? "Source type" : "來源類型", Exact = true });
        const string noMatch = "合成-graph-no-match";
        await CheckEmptyThenRestoreAsync(tag, "tag");
        await CheckEmptyThenRestoreAsync(source, "source");

        async Task CheckEmptyThenRestoreAsync(ILocator field, string filter)
        {
            await field.FillAsync(noMatch);
            await Expect(refresh).ToBeEnabledAsync();
            await field.PressAsync("Enter");
            await Expect(page.Locator(".graph-empty-kicker")).ToHaveTextAsync(english ? "No nodes to display" : "目前沒有可繪製節點");
            await Expect(nodes).ToHaveCountAsync(0);
            var emptyState = page.Locator(".graph-empty-state");
            await Expect(emptyState).ToHaveAttributeAsync("role", "status");
            if (width == 320 && filter == "tag")
            {
                var search = page.Locator(".graph-view-search-field input");
                await search.FillAsync(new string('W', 960));
                await Expect(emptyState.Locator(".graph-empty-actions")).ToContainTextAsync(new string('W', 960));
                await Expect(page.Locator(".graph-scroll-shell")).ToHaveCSSAsync("touch-action", "auto");
                await emptyState.HoverAsync();
                await page.Mouse.WheelAsync(0, 200);
                await page.WaitForFunctionAsync("() => document.querySelector('.graph-empty-state')?.scrollTop > 0",
                    null, new() { Timeout = 3_000 });
                (await emptyState.EvaluateAsync<int>("el => el.scrollWidth - el.clientWidth")).Should().BeInRange(0, 1);
                await search.ClearAsync();
            }
            await Expect(field).ToHaveValueAsync(noMatch);
            await RecordInventoryLoadAsync(page, "graph", width, english, 0, $"keyboard-{filter}-empty");
            await field.ClearAsync();
            await refresh.ClickAsync();
            await Expect(nodes.First).ToBeVisibleAsync();
        }
    }

    [Theory]
    [MemberData(nameof(ConfirmationLanguageViewports))]
    [InlineData(375, 800, false)]
    [InlineData(375, 800, true)]
    public async Task Graph_search_distinguishes_no_matches_from_a_node_without_edges(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("graph-local-search", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/graph?domainLoad=graph", english, member: true);
        var search = page.Locator(".graph-view-search-field input");
        var nodes = page.Locator("[data-graph-node-id]");
        var empty = page.Locator(".graph-empty-state");
        var zoom = page.Locator(".graph-toolbar").GetByRole(AriaRole.Button, new() { Name = english ? "Zoom out" : "縮小圖譜", Exact = true });
        await Expect(nodes.First).ToBeVisibleAsync();
        await search.FillAsync("LOAD-MEMORY-001");
        await Expect(nodes).ToHaveCountAsync(1);
        await Expect(page.Locator(".graph-edge")).ToHaveCountAsync(0);
        await Expect(empty).ToHaveCountAsync(0);
        await Expect(zoom).ToBeEnabledAsync();
        var details = page.Locator(".graph-detail-stack");
        await nodes.PressAsync("Enter");
        await Expect(details).ToContainTextAsync("LOAD-MEMORY-001");
        await search.FillAsync("LOAD-MEMORY-002");
        await Expect(nodes).ToHaveCountAsync(1);
        await Expect(nodes).ToHaveAccessibleNameAsync(new Regex("LOAD-MEMORY-002"));
        await Expect(details).ToHaveCountAsync(0);
        await nodes.PressAsync("Enter");
        await Expect(details).ToContainTextAsync("LOAD-MEMORY-002");
        await search.FillAsync("not-in-this-graph-" + new string('W', 160));
        await Expect(nodes).ToHaveCountAsync(0);
        await Expect(empty).ToHaveAttributeAsync("role", "status");
        await Expect(empty).ToContainTextAsync(english ? "No nodes match this view" : "目前檢視沒有符合的節點");
        await Expect(details).ToHaveCountAsync(0);
        await Expect(zoom).ToBeDisabledAsync();
        await empty.ScrollIntoViewIfNeededAsync();
        var isReadable = await empty.EvaluateAsync<bool>("""
            el => {
                const frame = el.closest('.graph-scroll-shell').getBoundingClientRect();
                const message = el.querySelector('.graph-empty-kicker').getBoundingClientRect();
                return message.left >= frame.left && message.right <= frame.right &&
                    message.top >= frame.top && message.bottom <= frame.bottom &&
                    el.scrollWidth <= el.clientWidth + 1;
            }
            """);
        isReadable.Should().BeTrue("the empty result must fit the graph viewport after a local filter change");
        await RecordInventoryLoadAsync(page, "graph", width, english, 0, "local-search-empty");
        await search.ClearAsync();
        await Expect(empty).ToHaveCountAsync(0);
        await Expect(nodes.First).ToBeVisibleAsync();
        await Expect(zoom).ToBeEnabledAsync();
        await Expect(details).ToContainTextAsync("LOAD-MEMORY-002");
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Domain_500_diagnostics_respect_graph_observation_and_execution_windows(int width, int height, bool english)
    {
        await using var memberContext = await _fixture.CreateContextAsync(new("graph-domain-load", width, height));
        var page = await memberContext.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/graph?domainLoad=graph", english, member: true);
        await page.GetByLabel(english ? "Node limit" : "節點上限").FillAsync("120");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Refresh graph" : "更新圖譜" }).ClickAsync();
        await page.GetByLabel(english ? "Isolated nodes" : "孤立節點", new() { Exact = true }).CheckAsync();
        var nodes = page.Locator("[data-graph-node-id]");
        await Expect(nodes.First).ToBeVisibleAsync();
        var drawnNodes = await nodes.CountAsync();
        drawnNodes.Should().BeInRange(1, 120);
        await page.Locator(".graph-view-search-field input").FillAsync("LOAD-MEMORY-001");
        var firstNode = page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("LOAD-MEMORY-001") });
        await firstNode.PressAsync("Enter");
        await Expect(page.Locator(".graph-detail-stack")).ToContainTextAsync("LOAD-MEMORY-001");
        await RecordInventoryLoadAsync(page, "graph", width, english, drawnNodes, "bounded-canvas-keyboard-select");

        await using var adminContext = await _fixture.CreateContextAsync(new("diagnostics-domain-load", width, height));
        page = await adminContext.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/connectivity?domainLoad=connectivity", english);
        var observations = page.GetByRole(AriaRole.Region, new() { Name = english ? "Recent observations" : "最近觀測" }).Locator("tbody tr");
        await Expect(observations).ToHaveCountAsync(100);
        await Expect(observations.Last).ToContainTextAsync("browser-test-100");
        await RecordInventoryLoadAsync(page, "connectivity", width, english, 100, "latest-window");

        await page.GotoAsync(new Uri(_fixture.BaseUri, "/agent-executions?domainLoad=executions").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        var executions = page.GetByRole(AriaRole.Region, new() { Name = english ? "Recent executions" : "近期執行" }).Locator("tbody tr");
        await Expect(executions).ToHaveCountAsync(25);
        await Expect(executions.Last).ToContainTextAsync("LOAD-EXECUTION-025");
        await executions.Last.GetByRole(AriaRole.Button).PressAsync("Enter");
        await Expect(page.GetByText("789c0000-0000-0000-0000-000000000025", new() { Exact = true })).ToBeVisibleAsync();
        await RecordInventoryLoadAsync(page, "agent-executions", width, english, 25, "latest-window-audit-last");
    }

    [Theory]
    [MemberData(nameof(DomainLoadQueues))]
    public async Task Domain_500_governance_and_review_queues_page_to_last_item(string route, string fixture, string marker,
        int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new($"{fixture}-domain-queue", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, $"{route}?domainLoad={fixture}", english);
        if (fixture == "proposals")
        {
            await page.GetByLabel(english ? "Status" : "狀態", new() { Exact = true }).SelectOptionAsync(string.Empty);
            await page.GetByRole(AriaRole.Button, new() { Name = english ? "Apply filters" : "套用" }).PressAsync("Enter");
        }
        var rows = page.Locator(".review-item-button").Filter(new() { HasTextRegex = new Regex($"^LOAD-{marker}-") });
        var next = page.GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        await ReadInventoryPagesAsync(rows, next, $"LOAD-{marker}", 100);
        await rows.Last.PressAsync("Enter");
        await Expect(rows.Last).ToHaveAttributeAsync("aria-current", "true");
        await RecordInventoryLoadAsync(page, fixture, width, english, 100, "select-last-page");

        var lastTitle = new Regex($"^LOAD-{marker}-500");
        var decide = fixture == "proposals" ? (english ? "Reject" : "拒絕") : (english ? "Dismiss" : "忽略");
        await page.GetByRole(AriaRole.Button, new() { Name = decide, Exact = true }).PressAsync("Enter");
        await Expect(rows.Filter(new() { HasTextRegex = lastTitle })).ToHaveCountAsync(0);
        var confirmation = fixture == "proposals"
            ? page.Locator("main [role=status]").Filter(new() { HasText = "78980000-0000-0000-0000-000000000500" })
            : page.GetByRole(AriaRole.Button, new() { Name = decide, Exact = true });
        if (fixture == "proposals")
            await Expect(confirmation).ToContainTextAsync(english ? "Rejected" : "已拒絕");
        else
            await Expect(confirmation).ToBeDisabledAsync();
        await RecordInventoryLoadAsync(page, fixture, width, english, 100, "last-page-decision-readback");
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Domain_500_discussions_loads_older_batches_and_reads_the_last_thread(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("discussion-domain-load", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/discussions?domainLoad=discussions", english, member: true);
        var more = page.GetByRole(AriaRole.Button, new() { Name = english ? "Load more discussions" : "載入更多討論" });
        for (var count = 100; count < 500; count += 100)
        {
            await Expect(page.Locator(".discussion-pagination")).ToContainTextAsync(count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await more.PressAsync("Enter");
        }
        await Expect(page.Locator(".discussion-pagination")).ToContainTextAsync("500");
        await more.PressAsync("Enter");
        await Expect(more).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Page 34" : "第 34 頁", Exact = true }).PressAsync("Enter");
        var last = page.Locator(".discussion-list-item").Filter(new() { HasText = "LOAD-DISCUSSION-500" });
        await last.PressAsync("Enter");
        await Expect(page.Locator(".discussion-thread-panel")).ToContainTextAsync("DETAIL LOAD-DISCUSSION-500");
        await RecordInventoryLoadAsync(page, "discussions", width, english, 5, "load-older-last-thread");
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Domain_500_project_information_and_tree_locate_the_last_project(int width, int height, bool english)
    {
        var zoneId = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var lastUpdatedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        await using var context = await _fixture.CreateContextAsync(new("project-domain-load", width, height), zoneId);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/project-information?domainLoad=projects", english, member: true);
        var projects = page.GetByLabel(english ? "Select project" : "選擇專案", new() { Exact = true });
        await Expect(projects.Locator("option[value^='project-load-']")).ToHaveCountAsync(500);
        await projects.SelectOptionAsync("project-load-500");
        await Expect(page.GetByLabel(english ? "Project description" : "專案描述")).ToHaveValueAsync(new Regex("^LOAD-PROJECT-DETAIL-500"));
        var informationDate = page.Locator(".project-facts time");
        Assert.Equal(lastUpdatedAt, await CheckProjectDateAsync(informationDate));
        await page.ReloadAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", english ? "en" : "zh-Hant");
        await Expect(projects).ToHaveValueAsync("project-load-500");
        Assert.Equal(lastUpdatedAt, await CheckProjectDateAsync(informationDate));
        await RecordInventoryLoadAsync(page, "project-information", width, english, 500, "select-last");

        await using var adminContext = await _fixture.CreateContextAsync(new("project-tree-domain-load", width, height), zoneId);
        page = await adminContext.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/project-tree?domainLoad=projects", english);
        var branch = page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex(english ? "^Collapse LOAD-PROJECT-001" : "^收合 LOAD-PROJECT-001") });
        await branch.PressAsync("Enter");
        var last = page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^LOAD-PROJECT-500") });
        await Expect(last).ToHaveCountAsync(0);
        var search = page.GetByLabel(english ? "Search projects" : "搜尋專案");
        await search.FillAsync("project-load-500");
        await Expect(last).ToBeVisibleAsync();
        await last.PressAsync("Enter");
        await Expect(page.Locator(".project-tree-inspector h2")).ToContainTextAsync("LOAD-PROJECT-500");
        Assert.Equal(lastUpdatedAt, await CheckProjectDateAsync(page.Locator(".project-tree-facts time")));
        await RecordInventoryLoadAsync(page, "project-tree", width, english, 1, "locate-last-after-collapse");

        await page.GotoAsync(new Uri(_fixture.BaseUri, "/project-information?projectId=project-load-500").ToString());
        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        var archive = page.GetByRole(AriaRole.Button, new() { Name = english ? "Archive project" : "封存專案", Exact = true });
        await Expect(archive).ToBeEnabledAsync();
        var beforeArchive = DateTimeOffset.UtcNow;
        await archive.PressAsync("Enter");
        var eligibility = await CheckProjectDateAsync(page.Locator(".lifecycle-rule time"));
        Assert.InRange(eligibility, beforeArchive.AddDays(7), DateTimeOffset.UtcNow.AddDays(7));
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Restore project" : "還原專案", Exact = true }).PressAsync("Enter");
        await Expect(page.Locator(".lifecycle-rule time")).ToHaveCountAsync(0);
        await Expect(archive).ToBeEnabledAsync();

        async Task<DateTimeOffset> CheckProjectDateAsync(ILocator timestamp)
        {
            await Expect(timestamp).ToBeVisibleAsync();
            var raw = await timestamp.GetAttributeAsync("datetime");
            Assert.True(DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant));
            var expected = TimeZoneInfo.ConvertTime(instant, zone).ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
            await Expect(timestamp).ToHaveTextAsync(expected);
            return instant;
        }
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Domain_500_retention_classifies_filters_and_opens_the_last_candidate(int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new("retention-domain-load", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/retention?domainLoad=retention", english);
        await page.GetByLabel(english ? "Candidate limit per group" : "每類候選上限").SelectOptionAsync("500");
        await page.GetByRole(AriaRole.Button, new() { Name = english ? "Generate retention list" : "產生整理清單" }).PressAsync("Enter");
        var table = page.Locator(".retention-table-shell tbody");
        await Expect(table.GetByRole(AriaRole.Row)).ToHaveCountAsync(501);
        await page.GetByLabel(english ? "Search retention candidates" : "搜尋整理候選").FillAsync("LOAD-RETENTION-500");
        await Expect(table.GetByRole(AriaRole.Row)).ToHaveCountAsync(1);
        await table.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^LOAD-RETENTION-500") }).PressAsync("Enter");
        var note = page.GetByLabel(english ? "Review note" : "審核備註", new() { Exact = false });
        await note.FillAsync("Synthetic review plan");
        await Expect(note).ToHaveValueAsync("Synthetic review plan");
        var limit = page.GetByLabel(english ? "Candidate limit per group" : "每類候選上限");
        var generate = page.GetByRole(AriaRole.Button, new() { Name = english ? "Generate retention list" : "產生整理清單" });
        await limit.SelectOptionAsync("50");
        await generate.PressAsync("Enter");
        await Expect(table.GetByRole(AriaRole.Row)).ToHaveCountAsync(0);
        await limit.SelectOptionAsync("500");
        await generate.PressAsync("Enter");
        await Expect(table.GetByRole(AriaRole.Row)).ToHaveCountAsync(1);
        await table.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^LOAD-RETENTION-500") }).PressAsync("Enter");
        await Expect(note).ToHaveValueAsync("Synthetic review plan");
        await RecordInventoryLoadAsync(page, "retention", width, english, 1, "filter-last-and-fill-note");
    }

    [Theory]
    [MemberData(nameof(DomainLoadRegistries))]
    public async Task Domain_500_admin_registries_open_the_last_record(string route, string fixture, string marker, string listSelector, string detailSelector,
        int width, int height, bool english)
    {
        await using var context = await _fixture.CreateContextAsync(new($"{fixture}-domain-load", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, $"{route}?domainLoad={fixture}", english);
        var rows = page.Locator(listSelector).Filter(new() { HasTextRegex = new Regex($"^LOAD-{marker}-") });
        await Expect(rows).ToHaveCountAsync(500);
        await Expect(rows.First).ToContainTextAsync($"LOAD-{marker}-001");
        await Expect(rows.Last).ToContainTextAsync($"LOAD-{marker}-500");
        await rows.Last.PressAsync("Enter");
        await Expect(page.Locator(detailSelector).Filter(new() { HasText = $"LOAD-{marker}-500" })).ToBeVisibleAsync();
        await RecordInventoryLoadAsync(page, fixture, width, english, 500, "select-last");
    }

    [Theory]
    [MemberData(nameof(DomainLoadViewports))]
    public async Task Domain_500_security_users_and_personal_token_actions_are_reachable(int width, int height, bool english)
    {
        var zoneId = english ? "Pacific/Honolulu" : "Pacific/Kiritimati";
        var instant = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var browserDate = TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(zoneId))
            .ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
        await using var context = await _fixture.CreateContextAsync(new("security-domain-load", width, height), zoneId);
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/security?domainLoad=security", english);
        var users = page.GetByRole(AriaRole.Region, new() { Name = english ? "Account management" : "帳戶管理" });
        var nextAccountPage = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "Account pagination" : "帳戶分頁" })
            .GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        await ReadInventoryPagesAsync(users.Locator("tbody tr"), nextAccountPage, "LOAD-USER", 50);
        await users.FocusAsync();
        await users.PressAsync("End");
        await RecordInventoryLoadAsync(page, "security", width, english, 50, "account-table-last-page");

        var audit = page.GetByRole(AriaRole.Region, new() { Name = english ? "Security audit" : "安全稽核" });
        var events = audit.Locator("tbody tr");
        await Expect(events).ToHaveCountAsync(100);
        await Expect(events.First).ToContainTextAsync(english ? "Tenant account updated" : "已更新租戶帳戶");
        await Expect(events.Nth(1).GetByText(english ? "Token expired" : "權杖已到期", new() { Exact = true }))
            .ToHaveAttributeAsync("title", "TokenExpired");
        await Expect(events.Last).ToContainTextAsync("LOAD-AUDIT-100");
        await Expect(events.Last).ToContainTextAsync(english ? "API token authenticated" : "API 權杖驗證成功");
        await audit.FocusAsync();
        await audit.PressAsync("End");
        await RecordInventoryLoadAsync(page, "security-audit", width, english, 100, "latest-audit-window");

        var managedTokenRows = page.GetByRole(AriaRole.Region, new() { Name = english ? "Token management" : "權杖管理" })
            .Locator("tbody tr");
        var nextManagedTokenPage = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "Token pagination" : "權杖分頁", Exact = true })
            .GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        await ReadInventoryPagesAsync(managedTokenRows, nextManagedTokenPage, "LOAD-TOKEN", 50);
        await CheckLastTokenUsesAsync(managedTokenRows);

        var summaryRows = page.GetByRole(AriaRole.Region, new() { Name = english ? "My tokens" : "我的權杖" }).Locator("tbody tr");
        var nextSummaryPage = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "My token pagination" : "我的權杖分頁" })
            .GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        await ReadInventoryPagesAsync(summaryRows, nextSummaryPage, "LOAD-TOKEN", 50);
        await CheckLastTokenUsesAsync(summaryRows);

        await page.GetByRole(AriaRole.Button, new() { Name = "unavailable-security-tenant", Exact = true }).PressAsync("Enter");
        await Expect(page.GetByText(english ? "Tenant data is unavailable. Reload to try again." : "無法載入租戶資料。請重新讀取。",
            new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.Locator(".toast-error")).ToHaveTextAsync(english
            ? "Could not load security data. Try again."
            : "無法讀取安全管理資料，請重試。");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = english ? "Save grant" : "儲存授權", Exact = true })).ToBeDisabledAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = english ? "Create my account" : "建立我的帳戶", Exact = true })).ToHaveCountAsync(0);
        await Expect(users.Locator("tbody tr")).ToHaveCountAsync(0);
        await Expect(managedTokenRows).ToHaveCountAsync(0);
        await Expect(events).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { Name = "context-team", Exact = true }).PressAsync("Enter");
        await Expect(users.Locator("tbody tr").First).ToContainTextAsync("LOAD-USER-001");
        await Expect(managedTokenRows.First).ToContainTextAsync("LOAD-TOKEN-001");
        await Expect(summaryRows.First).ToContainTextAsync("LOAD-TOKEN-001");
        await RecordInventoryLoadAsync(page, "security", width, english, 50, "tenant-failure-then-reset");

        await using var memberContext = await _fixture.CreateContextAsync(new("token-domain-load", width, height), zoneId);
        page = await memberContext.NewPageAsync();
        await OpenInventoryLoadAsync(page, "/account/tokens?domainLoad=tokens", english, member: true);
        var nextTokenPage = page.GetByRole(AriaRole.Navigation, new() { Name = english ? "Token pagination" : "權杖分頁", Exact = true })
            .GetByRole(AriaRole.Button, new() { Name = english ? "Next page" : "下一頁", Exact = true });
        var personalRows = page.Locator(".security-token-table tbody tr");
        await ReadInventoryPagesAsync(personalRows, nextTokenPage, "LOAD-TOKEN", 50);
        await CheckLastTokenUsesAsync(personalRows);
        var more = page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("LOAD-TOKEN-500") });
        await more.PressAsync("Enter");
        await Expect(more).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = english ? "Regenerate access token" : "重新產生存取權杖", Exact = true })).ToBeVisibleAsync();
        await RecordInventoryLoadAsync(page, "account-tokens", width, english, 50, "open-last-action-menu");

        async Task CheckLastTokenUsesAsync(ILocator rows)
        {
            var lastUse = rows.Last.Locator("td").Nth(4);
            var date = lastUse.Locator("time");
            await Expect(date).ToHaveAttributeAsync("datetime", instant.ToString("O", CultureInfo.InvariantCulture));
            await Expect(date).ToHaveTextAsync(browserDate);
            await Expect(lastUse.GetByText("2001:0db8:0123:4567:89ab:cdef:1234:5678", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(rows.Last.Locator("td").Nth(1)).ToHaveTextAsync("test-500...FA00");
            await Expect(rows.Last.Locator("td").Nth(2)).ToHaveTextAsync("memory:read");
            await Expect(rows.Nth(48).Locator("td").Nth(4)).ToHaveTextAsync(browserDate);
            await Expect(rows.Nth(47).Locator("td").Nth(4)).ToHaveTextAsync(english ? "Never used" : "尚未使用");
            var contentFits = await lastUse.EvaluateAsync<bool>("""
                element => {
                    const range = document.createRange();
                    range.selectNodeContents(element);
                    const text = range.getBoundingClientRect();
                    const cell = element.getBoundingClientRect();
                    const style = getComputedStyle(element);
                    return style.whiteSpace === 'normal' && style.overflowWrap === 'anywhere' &&
                        text.left >= cell.left - 1 && text.right <= cell.right + 1 && text.bottom <= cell.bottom + 1;
                }
                """);
            Assert.True(contentFits, "the complete date and long IP address should fit within the last-use cell");
        }
    }
}
