using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_Forms_Should_Keep_The_Topbar_Visible_After_Scrolling_In_A_Short_Viewport(bool english)
    {
        const string route = "/files?fileDownloadFixture=true";
        var purpose = string.Concat(Enumerable.Repeat("跨部門資料審核 English operations review ", 5)).Trim();
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("short-files", 350, 396));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, route);
        if (english)
        {
            await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
            await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
            await Expect(page.Locator(".page-viewport")).ToHaveAttributeAsync("lang", "en");
            await page.GotoAsync(new Uri(_fixture.BaseUri, route).ToString());
        }

        await Expect(page.Locator(".dashboard-shell")).ToHaveAttributeAsync("data-dashboard-interactive", "true");
        await page.Locator(".dashboard-scope-bar select").SelectOptionAsync("dashboard-test");
        var file = page.GetByRole(AriaRole.Button, new() { Name = "release-evidence.pdf", Exact = true });
        await Expect(file).ToBeVisibleAsync();
        var filter = page.Locator(".dashboard-scope-bar input");
        await filter.FillAsync(english ? "Sensitive" : "敏感");
        await Expect(page.Locator(".file-select-button")).ToHaveCountAsync(1);
        await file.PressAsync("Enter");

        var upload = page.Locator("#managed-file-upload-purpose");
        var download = page.Locator("#managed-file-download-purpose");
        await upload.FillAsync(purpose);
        await download.FillAsync(purpose);
        await download.EvaluateAsync("element => element.scrollIntoView({ block: 'center' })");
        await Expect(upload).ToHaveValueAsync(purpose);
        await Expect(download).ToHaveValueAsync(purpose);
        await Expect(download).ToBeInViewportAsync(new() { Ratio = 1 });
        await Expect(page.Locator(".topbar [data-mobile-nav-open]")).ToBeInViewportAsync(new() { Ratio = 1 });
        await Expect(page.Locator(".topbar form button")).ToBeInViewportAsync(new() { Ratio = 1 });
        Assert.Equal(0, await page.EvaluateAsync<int>("window.scrollY"));
    }

    [Fact]
    public async Task File_Download_Should_Save_The_Selected_Historical_Version_Using_The_Native_Form()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-version-download", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/files?fileDownloadFixture=true");

        var project = page.Locator(".dashboard-scope-bar select");
        await project.SelectOptionAsync("dashboard-test");
        await Expect(project).ToHaveValueAsync("dashboard-test");

        var form = page.Locator("#managed-file-download");
        await Expect(form).ToHaveAttributeAsync("action",
            "/files/aaaaaaaa-1000-0000-0000-000000000001/versions/aaaaaaaa-2000-0000-0000-000000000001/download");
        var ready = page.GetByRole(AriaRole.Button, new() { Name = "release-evidence.pdf", Exact = true });
        var quarantined = page.GetByRole(AriaRole.Button, new() { Name = "security-review.zip", Exact = true });
        await quarantined.ClickAsync();
        await Expect(form).ToHaveCountAsync(0);

        await ready.ClickAsync();
        var purpose = form.GetByLabel("下載用途（不要輸入秘密）");
        await Expect(purpose).ToBeVisibleAsync();
        await purpose.FillAsync("Only applies to the latest version.");

        var historical = page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^檢視 v1 ") });
        await historical.ClickAsync();
        await Expect(form).ToHaveAttributeAsync("method", "post");
        await Expect(form).ToHaveAttributeAsync("action",
            "/files/aaaaaaaa-1000-0000-0000-000000000001/versions/aaaaaaaa-2000-0000-0000-000000000011/download");
        await Expect(form.Locator("input[name=ProjectId]")).ToHaveValueAsync("dashboard-test");
        await Expect(form.Locator("input[name=__RequestVerificationToken]")).ToHaveCountAsync(1);
        await Expect(purpose).ToHaveValueAsync(string.Empty);
        await Expect(purpose).ToHaveAttributeAsync("maxlength", "200");

        var submit = form.GetByRole(AriaRole.Button, new() { Name = "下載此版本", Exact = true });
        await submit.ClickAsync();
        await Expect(purpose).ToBeFocusedAsync();
        await purpose.FillAsync("Validate the historical attachment.");
        var download = await page.RunAndWaitForDownloadAsync(() => purpose.PressAsync("Enter"));
        Assert.Equal("release-evidence-v1.txt", download.SuggestedFilename);
        Assert.Equal("Synthetic historical file version.", await File.ReadAllTextAsync(await download.PathAsync()));

        await project.SelectOptionAsync("dashboard-test-secondary");
        await Expect(project).ToHaveValueAsync("dashboard-test-secondary");
        await Expect(form).ToHaveCountAsync(0);
    }
}
