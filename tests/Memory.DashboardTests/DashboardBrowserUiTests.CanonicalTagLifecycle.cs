using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    private const string TagLifecycleOwnerRoute = "/project-information?projectId=dashboard-test&tagLifecycleFixture=owner";
    private const string TagLifecycleConflictRoute = "/project-information?projectId=dashboard-test&tagLifecycleFixture=conflict";
    private const string TagLifecycleOriginalName = "Release checklist";
    private const string TagLifecycleNewName = "Release readiness";
    private const string TagLifecycleRenameAuditId = "86efab4f-09e8-4de4-bbd2-82bf5f8118b0";
    private const string TagLifecycleDeprecateAuditId = "a8c790cf-53bc-42d8-998b-1dca570f4a65";

    [Fact]
    public async Task Canonical_Tag_Lifecycle_Should_Cancel_Rename_Then_Deprecate_And_Show_Both_Receipts()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("canonical-tag-lifecycle-owner", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, TagLifecycleOwnerRoute);

        var registry = TagLifecycleRegistry(page);
        var confirmRename = registry.GetByRole(AriaRole.Button, new() { Name = "確認重新命名", Exact = true });
        var confirmDeprecate = registry.GetByRole(AriaRole.Button, new() { Name = "確認停用", Exact = true });
        var cancel = registry.GetByRole(AriaRole.Button, new() { Name = "取消變更", Exact = true });
        var nameInput = registry.GetByRole(AriaRole.Textbox, new() { Name = "新標籤名稱", Exact = true });

        await QueryTagLifecycleRegistryAsync(registry);
        await TagLifecycleAction(registry, "重新命名", TagLifecycleOriginalName).PressAsync("Enter");
        await ExpectTagLifecycleImpactAsync(registry, "重新命名標籤");
        await nameInput.FillAsync(TagLifecycleNewName);
        await cancel.PressAsync("Space");
        await Expect(confirmRename).ToHaveCountAsync(0);
        await Expect(registry.GetByText("目前有效綁定", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(registry.GetByText("稽核回執", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(TagLifecycleRow(registry, TagLifecycleOriginalName)).ToBeVisibleAsync();

        await TagLifecycleAction(registry, "重新命名", TagLifecycleOriginalName).ClickAsync();
        await ExpectTagLifecycleImpactAsync(registry, "重新命名標籤");
        await nameInput.FillAsync(TagLifecycleNewName);
        await confirmRename.PressAsync("Enter");
        await Expect(registry.GetByText("稽核回執", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(registry.GetByText(TagLifecycleRenameAuditId, new() { Exact = true })).ToBeVisibleAsync();
        var renamed = TagLifecycleRow(registry, TagLifecycleNewName);
        await Expect(renamed).ToContainTextAsync(TagLifecycleOriginalName);
        await Expect(renamed.GetByText("使用中", new() { Exact = true })).ToBeVisibleAsync();

        await TagLifecycleAction(registry, "停用", TagLifecycleNewName).ClickAsync();
        await ExpectTagLifecycleImpactAsync(registry, "停用標籤");
        await confirmDeprecate.ClickAsync();
        await Expect(registry.GetByText(TagLifecycleDeprecateAuditId, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(renamed).ToContainTextAsync(TagLifecycleOriginalName);
        await Expect(renamed.GetByText("已停用", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(TagLifecycleAction(registry, "重新命名", TagLifecycleNewName)).ToHaveCountAsync(0);
        await Expect(TagLifecycleAction(registry, "停用", TagLifecycleNewName)).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Canonical_Tag_Lifecycle_Should_Require_A_Fresh_Read_After_Conflict_On_Mobile()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("canonical-tag-lifecycle-conflict", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, TagLifecycleConflictRoute);

        var registry = TagLifecycleRegistry(page);
        var openRename = TagLifecycleAction(registry, "重新命名", TagLifecycleOriginalName);
        var confirmRename = registry.GetByRole(AriaRole.Button, new() { Name = "確認重新命名", Exact = true });
        var name = registry.GetByRole(AriaRole.Textbox, new() { Name = "新標籤名稱", Exact = true });
        await QueryTagLifecycleRegistryAsync(registry);
        await openRename.ClickAsync();
        await ExpectTagLifecycleImpactAsync(registry, "重新命名標籤");
        await name.FillAsync(TagLifecycleNewName);
        await confirmRename.ClickAsync();

        await Expect(registry.GetByRole(AriaRole.Status)).ToContainTextAsync("重新");
        await Expect(registry.GetByText("稽核回執", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(confirmRename).ToHaveCountAsync(0);
        await Expect(registry.GetByText("目前有效綁定", new() { Exact = true })).ToHaveCountAsync(0);
        await QueryTagLifecycleRegistryAsync(registry);
        await openRename.ClickAsync();
        await ExpectTagLifecycleImpactAsync(registry, "重新命名標籤");
        await name.FillAsync(TagLifecycleNewName);
        await confirmRename.ClickAsync();

        await Expect(registry.GetByText(TagLifecycleRenameAuditId, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(TagLifecycleRow(registry, TagLifecycleNewName)).ToBeVisibleAsync();
        await Expect(confirmRename).ToHaveCountAsync(0);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));

        await TagLifecycleAction(registry, "停用", TagLifecycleNewName).ClickAsync();
        await ExpectTagLifecycleImpactAsync(registry, "停用標籤");
        await page.GetByRole(AriaRole.Combobox, new() { Name = "選擇專案", Exact = true }).SelectOptionAsync("dashboard-test-secondary");
        await page.WaitForURLAsync("**/project-information?projectId=dashboard-test-secondary");
        await Expect(TagLifecycleRegistry(page).GetByRole(AriaRole.Button, new() { Name = "確認停用", Exact = true })).ToHaveCountAsync(0);
        await Expect(TagLifecycleRegistry(page).GetByText(TagLifecycleRenameAuditId, new() { Exact = true })).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Canonical_Tag_Lifecycle_Should_Keep_Management_Outside_The_Member_Workspace()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("canonical-tag-lifecycle-member", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/account/authentication");
        await page.GotoAsync(new Uri(_fixture.BaseUri, TagLifecycleOwnerRoute).ToString());

        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "專案工作區", Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Combobox, new() { Name = "選擇專案", Exact = true })).ToBeVisibleAsync();
        await Expect(TagLifecycleRegistry(page)).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = "標籤合併影響預覽", Exact = true })).ToHaveCountAsync(0);
        await Expect(page.Locator("a[href='/project-tree'], a[href='/secrets'], a[href='/settings']")).ToHaveCountAsync(0);
        Assert.Equal("/project-information", new Uri(page.Url).AbsolutePath);
    }

    private static ILocator TagLifecycleRegistry(IPage page)
        => page.GetByRole(AriaRole.Region, new() { Name = "專案標籤清單", Exact = true });

    private static ILocator TagLifecycleAction(ILocator registry, string action, string tagName)
        => registry.GetByRole(AriaRole.Button, new() { Name = $"{action} {tagName}", Exact = true });

    private static ILocator TagLifecycleRow(ILocator registry, string tagName)
        => registry.GetByRole(AriaRole.Listitem).Filter(new() { HasText = tagName });

    private static Task QueryTagLifecycleRegistryAsync(ILocator registry)
        => registry.GetByRole(AriaRole.Button, new() { Name = "查詢標籤", Exact = true }).ClickAsync();

    private static async Task ExpectTagLifecycleImpactAsync(ILocator registry, string title)
    {
        var review = registry.GetByRole(AriaRole.Region, new() { Name = title, Exact = true });
        await Expect(review.GetByText("目前有效綁定", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(review.GetByText("3", new() { Exact = true })).ToBeVisibleAsync();
    }
}
