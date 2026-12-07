using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Fact]
    public async Task Project_Work_Item_Recovers_The_Exact_Receipt_After_A_Hard_Reload()
    {
        const string text = "Saved once before a hard reload";
        const string storedKeys = "Object.keys(sessionStorage).filter(key => key.startsWith('contexthub:workitem-recovery:v1:'))";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("project-work-item-hard-reload", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, $"/project-work-items?checklistEditFixture=hard-reload&checklistRun={Guid.NewGuid():N}");
        var add = page.GetByTestId("editor-checklist-add");
        var recover = page.GetByTestId("editor-recover");
        await add.ClickAsync();
        await page.GetByTestId("editor-checklist-input").FillAsync(text);
        await page.GetByTestId("editor-checklist-input").PressAsync("Tab");
        await page.GetByTestId("editor-checklist-submit").ClickAsync();
        await Expect(recover).ToBeEnabledAsync();

        var recoveryInfo = page.GetByText("查看核對資訊", new() { Exact = true });
        var receiptMetadata = page.GetByTestId("editor-unknown").Locator("dd");
        await recoveryInfo.ClickAsync();
        var original = await receiptMetadata.AllInnerTextsAsync();
        original.Should().HaveCount(3).And.OnlyContain(value => !string.IsNullOrWhiteSpace(value));
        var ciphertext = await page.EvaluateAsync<string>($"sessionStorage.getItem(({storedKeys})[0])");
        ciphertext.Should().NotBeNullOrWhiteSpace().And.NotContain(text).And.NotContain(original[0]);
        await page.ReloadAsync();
        (await page.EvaluateAsync<string>("performance.getEntriesByType('navigation')[0].type")).Should().Be("reload");
        await Expect(recover).ToBeEnabledAsync();
        await Expect(add).ToBeDisabledAsync();
        await recoveryInfo.ClickAsync();
        (await receiptMetadata.AllInnerTextsAsync()).Should().Equal(original);
        (await page.EvaluateAsync<string>($"sessionStorage.getItem(({storedKeys})[0])")).Should().Be(ciphertext);

        await recover.ClickAsync();
        await Expect(recover).ToHaveCountAsync(0);
        await Expect(add).ToBeEnabledAsync();
        await Expect(page.GetByTestId("editor-original-revision")).ToHaveTextAsync("原讀取版本：2");
        await Expect(page.GetByText(text, new() { Exact = true })).ToHaveCountAsync(1);
        (await page.EvaluateAsync<int>($"({storedKeys}).length")).Should().Be(0);
    }

    [Fact]
    public async Task Project_Work_Item_Recovers_The_Original_Receipt_After_Route_Navigation()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("project-work-item-route-recovery", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/project-work-items?checklistEditFixture=lost-response");
        var add = page.GetByTestId("editor-checklist-add");
        var recover = page.GetByTestId("editor-recover");
        await add.ClickAsync();
        await page.GetByTestId("editor-checklist-input").FillAsync("Remain recoverable after navigation");
        await page.GetByTestId("editor-checklist-input").PressAsync("Tab");
        await page.GetByTestId("editor-checklist-submit").ClickAsync();
        await Expect(recover).ToBeEnabledAsync();

        var documentNavigations = 0;
        page.Request += (_, request) =>
        {
            if (request.IsNavigationRequest && request.ResourceType == "document")
                Interlocked.Increment(ref documentNavigations);
        };
        await page.GetByRole(AriaRole.Link, new() { Name = "ContextHub 首頁", Exact = true }).ClickAsync();
        await Expect(recover).ToHaveCountAsync(0);
        await page.GoBackAsync();

        await Expect(recover).ToBeEnabledAsync();
        await Expect(add).ToBeDisabledAsync();
        await recover.ClickAsync();
        await Expect(recover).ToHaveCountAsync(0);
        await Expect(add).ToBeEnabledAsync();
        await Expect(page.Locator("[data-testid^='editor-checklist-item-']")).ToHaveCountAsync(3);
        await Expect(page.GetByText("Remain recoverable after navigation", new() { Exact = true })).ToHaveCountAsync(1);
        await Expect(page.GetByTestId("editor-original-revision")).ToHaveTextAsync("原讀取版本：2");
        documentNavigations.Should().Be(0, "leaving and returning must use the same interactive circuit");
    }

    [Fact]
    public async Task Project_Work_Item_Checklist_Can_Add_Rename_Reorder_And_Confirm_Removal()
    {
        const string completedId = "54000000000000000000000000000001";
        const string remainingId = "54000000000000000000000000000002";
        const string originalText = "Verify deployment receipt";
        const string editedText = "Verify deployment and rollback receipts\nKeep the original audit URL";
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("project-work-item-checklist-edit", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/project-work-items?checklistEditFixture=1");

        var rows = page.Locator("[data-testid^='editor-checklist-item-']");
        var add = page.GetByTestId("editor-checklist-add");
        var input = page.GetByTestId("editor-checklist-input");
        var submit = page.GetByTestId("editor-checklist-submit");
        var cancel = page.GetByTestId("editor-checklist-cancel");
        var firstRowUp = page.GetByTestId($"editor-checklist-up-{completedId}");
        var lastRowDown = page.GetByTestId($"editor-checklist-down-{remainingId}");

        await Expect(rows).ToHaveCountAsync(2);
        await Expect(rows.Nth(0)).ToHaveAttributeAsync("data-testid", $"editor-checklist-item-{completedId}");
        await Expect(rows.Nth(1)).ToHaveAttributeAsync("data-testid", $"editor-checklist-item-{remainingId}");
        await Expect(firstRowUp).ToBeDisabledAsync();
        await Expect(lastRowDown).ToBeDisabledAsync();

        await Expect(add).ToBeEnabledAsync();
        await add.PressAsync("Enter");
        await Expect(submit).ToBeDisabledAsync();
        await input.FillAsync(originalText);
        await input.PressAsync("Tab");
        await Expect(submit).ToBeEnabledAsync();
        await submit.PressAsync("Enter");
        await Expect(rows).ToHaveCountAsync(3);
        var added = rows.Nth(2);
        await Expect(added).ToContainTextAsync(originalText);
        var addedTestId = await added.GetAttributeAsync("data-testid")
            ?? throw new InvalidOperationException("The new checklist row has no stable test identifier.");
        var addedId = addedTestId["editor-checklist-item-".Length..];
        Guid.TryParseExact(addedId, "N", out var parsedId).Should().BeTrue();
        parsedId.Should().NotBeEmpty();

        var sameRow = page.GetByTestId(addedTestId);
        await page.GetByTestId($"editor-checklist-edit-{addedId}").ClickAsync();
        await Expect(input).ToHaveValueAsync(originalText);
        await input.FillAsync(editedText);
        await input.PressAsync("Tab");
        await submit.ClickAsync();
        await Expect(sameRow).ToContainTextAsync(editedText);
        await Expect(rows).ToHaveCountAsync(3);
        await page.GetByTestId($"editor-checklist-edit-{addedId}").ClickAsync();
        await Expect(input).ToHaveValueAsync(editedText);
        await cancel.ClickAsync();
        await Expect(cancel).ToHaveCountAsync(0);

        await Expect(page.GetByTestId($"editor-checklist-down-{addedId}")).ToBeDisabledAsync();
        var moveUp = page.GetByTestId($"editor-checklist-up-{addedId}");
        await Expect(moveUp).ToBeEnabledAsync();
        await moveUp.PressAsync("Enter");
        await Expect(rows.Nth(1)).ToHaveAttributeAsync("data-testid", addedTestId);
        await Expect(rows.Nth(2)).ToHaveAttributeAsync("data-testid", $"editor-checklist-item-{remainingId}");
        await Expect(page.GetByTestId($"editor-leaf-{completedId}")).ToBeCheckedAsync();
        await Expect(page.GetByTestId($"editor-leaf-{addedId}")).Not.ToBeCheckedAsync();

        var remove = page.GetByTestId($"editor-checklist-remove-{addedId}");
        await remove.ClickAsync();
        await Expect(submit).ToBeEnabledAsync();
        await Expect(rows).ToHaveCountAsync(3);
        await cancel.ClickAsync();
        await Expect(submit).ToHaveCountAsync(0);
        await Expect(sameRow).ToContainTextAsync(editedText);
        await Expect(rows.Nth(1)).ToHaveAttributeAsync("data-testid", addedTestId);

        await remove.ClickAsync();
        await submit.ClickAsync();
        await Expect(sameRow).ToHaveCountAsync(0);
        await Expect(rows).ToHaveCountAsync(2);
        await Expect(rows.Nth(0)).ToHaveAttributeAsync("data-testid", $"editor-checklist-item-{completedId}");
        await Expect(rows.Nth(1)).ToHaveAttributeAsync("data-testid", $"editor-checklist-item-{remainingId}");
        await Expect(page.GetByTestId($"editor-leaf-{completedId}")).ToBeCheckedAsync();
        await Expect(page.GetByTestId($"editor-leaf-{remainingId}")).Not.ToBeCheckedAsync();
        await Expect(page.GetByTestId("editor-original-revision")).ToHaveTextAsync("原讀取版本：5");
    }
}
