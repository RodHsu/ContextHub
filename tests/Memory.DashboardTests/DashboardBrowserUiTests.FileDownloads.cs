using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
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
