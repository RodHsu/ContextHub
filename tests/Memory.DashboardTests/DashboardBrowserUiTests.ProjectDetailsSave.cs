using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(375, 812, false, "ack")]
    [InlineData(1440, 900, true, "ack")]
    [InlineData(1440, 900, true, "unknown")]
    [InlineData(375, 812, false, "rejected")]
    [InlineData(375, 812, false, "missing")]
    [InlineData(1440, 900, true, "ack-missing")]
    [InlineData(1440, 900, true, "existing-missing")]
    [InlineData(375, 812, false, "mismatch")]
    [InlineData(1440, 900, true, "newer")]
    public async Task Project_details_saving_distinguishes_write_receipts_from_independent_same_scope_readback(
        int width, int height, bool english, string mode)
    {
        const string originalName = "Original synthetic project name";
        const string originalDescription = "Original synthetic project description.";
        const string updatedName = "Updated synthetic workspace name";
        const string updatedDescription = "Updated synthetic workspace detail used for exact readback.";
        var submittedName = mode == "ack" ? $"  {updatedName}  " : updatedName;
        var submittedDescription = mode == "ack" ? $"  {updatedDescription}  " : updatedDescription;
        await using var context = await _fixture.CreateContextAsync(new("project-details-save", width, height));
        var page = await context.NewPageAsync();
        await OpenInventoryLoadAsync(page, $"/project-information?projectId=dashboard-test&projectDetailsSave={mode}", english);
        var selected = page.GetByRole(AriaRole.Combobox, new() { Name = Text("選擇專案", "Select project"), Exact = true });
        var editor = page.GetByRole(AriaRole.Region, new() { Name = Text("工作區背景", "Project background"), Exact = true });
        var name = editor.GetByLabel(Text("顯示名稱", "Display name"), new() { Exact = true });
        var description = editor.GetByRole(AriaRole.Textbox).Nth(1);
        var displayTime = page.Locator(".project-facts time");
        var edit = page.GetByRole(AriaRole.Button, new() { Name = Text("編輯內容", "Edit details"), Exact = true });
        var save = page.GetByRole(AriaRole.Button, new() { Name = Text("儲存變更", "Save changes"), Exact = true });
        var feedback = editor.GetByRole(AriaRole.Status);
        var current = editor.GetByRole(AriaRole.Region, new() { Name = Text("目前讀回的專案資料", "Project details read back"), Exact = true });
        var retry = editor.GetByRole(AriaRole.Button, new() { Name = Text("查核專案資料", "Check project details"), Exact = true });
        var abandon = editor.GetByRole(AriaRole.Button, new() { Name = Text("停止查核並保留草稿", "Stop checking and keep the draft"), Exact = true });
        var parked = editor.GetByRole(AriaRole.Region, new() { Name = Text("先前草稿（僅供複製）", "Previous draft (copy only)"), Exact = true });
        var restart = parked.GetByRole(AriaRole.Button, new() { Name = Text("以目前資料重新開始編輯", "Start editing from current details"), Exact = true });
        var previousName = parked.GetByLabel(Text("先前的顯示名稱", "Previous display name"), new() { Exact = true });
        var previousDescription = parked.GetByRole(AriaRole.Textbox, new() { Name = Text("先前的專案描述", "Previous project description"), Exact = true });
        var ackFailed = Text("變更已收到儲存確認，但目前無法讀回。請查核專案資料，不必再儲存。",
            "The save was acknowledged, but project details could not be read back. Check the project without saving again.");
        var unknown = Text("尚未確認這次是否儲存。請先查核目前的專案資料，不要再次儲存。",
            "The result of this save is unknown. Check the current project details before saving again.");
        var checkedUnknown = Text("已重新讀取目前專案資料，無法判定是否由原儲存請求寫入。",
            "The current project details were reloaded. The original save could not be confirmed.");

        await Expect(selected).ToHaveValueAsync("dashboard-test");
        await Expect(name).ToHaveValueAsync(mode == "missing" ? "dashboard-test" : originalName);
        await Expect(description).ToHaveValueAsync(mode == "missing" ? string.Empty : originalDescription);
        await edit.ClickAsync();
        await name.FillAsync(submittedName);
        await description.FillAsync(submittedDescription);
        await save.ClickAsync();

        if (mode == "rejected")
        {
            await Expect(feedback).ToHaveTextAsync(Text("這次變更未儲存，原編輯內容仍在。", "These changes were not saved. The draft remains available."));
            await Expect(name).ToHaveValueAsync(submittedName);
            await Expect(description).ToHaveValueAsync(submittedDescription);
            await Expect(save).ToBeEnabledAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = Text("重新載入", "Reload"), Exact = true }).ClickAsync();
            await Expect(name).ToHaveValueAsync(originalName);
            await Expect(description).ToHaveValueAsync(originalDescription);
            return;
        }

        await Expect(save).ToBeDisabledAsync();
        if (mode == "newer")
        {
            await Expect(feedback).ToHaveTextAsync(Text("目前資料較新，但內容與原草稿不同，無法核對原儲存結果。",
                "The current project details are newer and differ from the draft. The original save could not be verified."));
            await Expect(current).ToContainTextAsync("Later authoritative project name");
            await Expect(current).ToContainTextAsync("Later authoritative project description.");
            await Expect(displayTime).ToHaveAttributeAsync("datetime", new Regex("^2026-12-01T00:12:09"));
            await Expect(name).ToHaveValueAsync(submittedName);
            await Expect(description).ToHaveValueAsync(submittedDescription);
            await Expect(abandon).ToBeVisibleAsync();
            await CaptureAsync("newer-authoritative");
            await StopAndCheckCopyAsync("Later authoritative project name", "Later authoritative project description.");
            await restart.ClickAsync();
            await Expect(feedback).ToHaveTextAsync("The current details could not be read, so editing has not started. The previous draft is copy only.");
            await Expect(name).ToHaveValueAsync("Later authoritative project name");
            await Expect(description).ToHaveValueAsync("Later authoritative project description.");
            await Expect(name).ToBeDisabledAsync();
            await Expect(save).ToBeDisabledAsync();
            await restart.ClickAsync();
            await ExpectRestartedDraftAsync("Fresh project name before restarting edit", "Fresh project description before restarting edit.");
            await Expect(displayTime).ToHaveAttributeAsync("datetime", new Regex("^2026-12-01T00:13:09"));
            await CaptureAsync("fresh-edit-with-copy");
            return;
        }

        await Expect(feedback).ToHaveTextAsync(mode is "ack" or "ack-missing" ? ackFailed : unknown);
        if (mode == "missing") await Expect(displayTime).ToHaveCountAsync(0);
        else await ExpectOriginalTimeAsync();
        await ReadUsingKeyboardAsync();

        switch (mode)
        {
            case "ack":
                // The first manual read returns a strictly older microsecond; the next returns different data in the same bucket.
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await Expect(feedback).ToHaveTextAsync(ackFailed);
                    await ExpectOriginalTimeAsync();
                    await Expect(current).ToHaveCountAsync(0);
                    await ReadUsingKeyboardAsync();
                }

                // This read matches the canonical draft, and the saved timestamp retains seven sub-microsecond ticks.
                await Expect(displayTime).ToHaveAttributeAsync("datetime", "2026-12-01T00:10:09.0000000+00:00");
                await Expect(feedback).ToHaveTextAsync(Text("專案變更已儲存，並已讀回相同專案的資料。", "The project change was saved and read back from the same project."));
                await Expect(name).ToHaveValueAsync(updatedName);
                await Expect(description).ToHaveValueAsync(updatedDescription);
                await Expect(editor.GetByRole(AriaRole.Heading)).ToBeFocusedAsync();
                await Expect(retry).ToHaveCountAsync(0);
                await CaptureAsync("verified");
                break;
            case "missing":
                await Expect(feedback).ToHaveTextAsync(Text("目前沒有已存的專案資料，原儲存請求仍未確認。",
                    "No project details are currently saved. The original save is still unconfirmed."));
                await Expect(displayTime).ToHaveCountAsync(0);
                await Expect(abandon).ToBeVisibleAsync();
                await CaptureAsync("empty-readback");
                await ReadUsingKeyboardAsync();
                await Expect(abandon).ToBeVisibleAsync();
                await StopAndCheckCopyAsync("dashboard-test", string.Empty);
                await Expect(displayTime).ToHaveCountAsync(0);
                await restart.ClickAsync();
                await ExpectRestartedDraftAsync("dashboard-test", string.Empty);
                break;
            case "ack-missing":
            case "existing-missing":
                await Expect(feedback).ToHaveTextAsync(mode == "ack-missing" ? ackFailed : unknown);
                await Expect(abandon).ToHaveCountAsync(0);
                await Expect(current).ToHaveCountAsync(0);
                await ExpectOriginalTimeAsync();
                break;
            case "unknown":
            case "mismatch":
                await Expect(feedback).ToHaveTextAsync(checkedUnknown);
                await Expect(current).ToContainTextAsync(mode == "mismatch" ? originalName : updatedName);
                await Expect(current).ToContainTextAsync(mode == "mismatch" ? originalDescription : updatedDescription);
                await Expect(name).ToHaveValueAsync(submittedName);
                await Expect(description).ToHaveValueAsync(submittedDescription);
                if (mode == "mismatch") await ExpectOriginalTimeAsync();
                else await Expect(displayTime).ToHaveAttributeAsync("datetime", new Regex("^2026-12-01T00:11:09"));
                await Expect(abandon).ToBeVisibleAsync();
                await CaptureAsync("separate-readback");
                break;
        }

        await Expect(selected).ToHaveValueAsync("dashboard-test");

        string Text(string zh, string en) => english ? en : zh;
        Task ExpectOriginalTimeAsync() => Expect(displayTime).ToHaveAttributeAsync("datetime", new Regex("^2026-11-30T23:10:09"));
        Task<byte[]> CaptureAsync(string state)
        {
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            return editor.ScreenshotAsync(new()
            {
                Path = Path.Combine(_fixture.ArtifactDirectory, $"project-details-save-{mode}-{width}-{state}.png")
            });
        }

        async Task StopAndCheckCopyAsync(string currentName, string currentDescription)
        {
            await abandon.ClickAsync();
            await Expect(feedback).ToHaveTextAsync(Text("已停止查核，原草稿仍保留。", "Checking stopped. The draft is still available."));
            await Expect(name).ToHaveValueAsync(currentName);
            await Expect(description).ToHaveValueAsync(currentDescription);
            await Expect(name).ToBeDisabledAsync();
            await Expect(edit).ToBeDisabledAsync();
            await Expect(save).ToBeDisabledAsync();
            await Expect(retry).ToHaveCountAsync(0);
            await Expect(previousName).ToHaveAttributeAsync("readonly", "");
            await Expect(previousDescription).ToHaveAttributeAsync("readonly", "");
            await Expect(previousName).ToBeEnabledAsync();
            await Expect(previousDescription).ToBeEnabledAsync();
            await Expect(previousName).Not.ToBeEditableAsync();
            await Expect(previousDescription).Not.ToBeEditableAsync();
            await Expect(previousName).ToHaveValueAsync(submittedName);
            await Expect(previousDescription).ToHaveValueAsync(submittedDescription);
            await CaptureAsync("parked-read-only-draft");
        }

        async Task ExpectRestartedDraftAsync(string currentName, string currentDescription)
        {
            await Expect(feedback).ToHaveTextAsync(Text("已從目前資料開始編輯；先前草稿只供複製。",
                "Editing started from the current details. The previous draft is copy only."));
            await Expect(name).ToHaveValueAsync(currentName);
            await Expect(description).ToHaveValueAsync(currentDescription);
            await Expect(name).ToBeEnabledAsync();
            await Expect(save).ToBeDisabledAsync();
            await Expect(previousName).ToHaveValueAsync(submittedName);
            await Expect(previousDescription).ToHaveValueAsync(submittedDescription);
            await name.FillAsync("Explicit new draft from latest values");
            await Expect(save).ToBeEnabledAsync();
            await Expect(previousName).ToHaveValueAsync(submittedName);
        }

        async Task ReadUsingKeyboardAsync()
        {
            await retry.FocusAsync();
            await Expect(retry).ToBeFocusedAsync();
            await retry.PressAsync("Enter");
        }
    }
}
