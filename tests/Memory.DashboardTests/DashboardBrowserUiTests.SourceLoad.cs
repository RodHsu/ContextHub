using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(320, 700)]
    [InlineData(390, 844)]
    [InlineData(768, 1024)]
    [InlineData(1024, 768)]
    [InlineData(1440, 900)]
    public async Task Sources_500_backing_records_should_keep_list_actions_usable(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport($"source-load-{width}", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/sources?sourceLoad=500");

        await CheckAsync("zh-Hant", "編輯", "立即同步");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/sources?sourceLoad=500").ToString());
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await CheckAsync("en", "Edit", "Sync now");

        async Task CheckAsync(string language, string editLabel, string syncLabel)
        {
            var toggle = page.Locator(".sources-toggle-shell");
            await Expect(toggle).ToBeVisibleAsync();
            var availability = await toggle.EvaluateAsync<double[]>(
                """
                box => {
                    const control = box.querySelector('.toggle-field');
                    const outer = box.getBoundingClientRect();
                    const inner = control.getBoundingClientRect();
                    return [outer.left, outer.right, inner.left, inner.right, control.scrollWidth, control.clientWidth];
                }
                """);
            availability[2].Should().BeGreaterThanOrEqualTo(availability[0] - 1);
            availability[3].Should().BeLessThanOrEqualTo(availability[1] + 1);
            availability[4].Should().BeLessThanOrEqualTo(availability[5] + 1);
            var list = page.Locator(".sources-list-scroll");
            var rows = list.Locator("article");
            await Expect(rows).ToHaveCountAsync(500);
            await Expect(rows.First).ToContainTextAsync("LOAD-SOURCE-001");
            var last = rows.Last;
            await Expect(last).ToContainTextAsync("LOAD-SOURCE-500");
            await Expect(list).ToBeVisibleAsync();
            await last.EvaluateAsync("row => row.scrollIntoView({ block: 'center' })");
            await page.EvaluateAsync("() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
            var edit = last.GetByRole(AriaRole.Button, new() { Name = editLabel, Exact = true });
            var sync = last.GetByRole(AriaRole.Button, new() { Name = syncLabel, Exact = true });
            await Expect(edit).ToBeVisibleAsync();
            await Expect(sync).ToBeVisibleAsync();
            var controls = await last.EvaluateAsync<double[]>(
                """
                row => {
                    const [a, b] = Array.from(row.querySelectorAll('button')).map(button => button.getBoundingClientRect());
                    const card = row.getBoundingClientRect();
                    const within = rect => rect.left >= card.left - 1 && rect.right <= card.right + 1 && rect.width > 0 && rect.height > 0;
                    const overlap = a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top;
                    return [within(a) && within(b) && !overlap ? 1 : 0, card.left, card.right, a.left, a.right, a.top, a.bottom, b.left, b.right, b.top, b.bottom];
                }
                """);
            if (controls[0] != 1)
            {
                Directory.CreateDirectory(_fixture.ArtifactDirectory);
                await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"source-load-{width}-{language}-overlap.png") });
            }
            controls[0].Should().Be(1, "both source actions should be inside the card; bounds: {0}", string.Join(", ", controls));

            var geometry = await list.EvaluateAsync<int[]>(
                """
                region => [innerWidth, innerHeight, region.clientHeight, region.scrollHeight, region.tabIndex,
                    document.documentElement.scrollWidth - document.documentElement.clientWidth]
                """);
            geometry[0].Should().Be(width);
            geometry[2].Should().BeInRange(1, geometry[1]);
            geometry[3].Should().BeGreaterThan(geometry[2]);
            geometry[4].Should().Be(0);
            geometry[5].Should().BeInRange(0, 1);
            Directory.CreateDirectory(_fixture.ArtifactDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"source-load-{width}-{language}-list.png") });

            await edit.ClickAsync();
            var name = page.Locator("#source-config-panel input").First;
            await Expect(name).ToHaveValueAsync($"LOAD-SOURCE-500 合成來源 / Synthetic source {new string('W', 140)}");
            await Expect(page.Locator(".sources-split-layout .detail-panel .code-block")
                .Filter(new() { HasText = "LOAD-SOURCE-DETAIL-500" })).ToBeVisibleAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, $"source-load-{width}-{language}-edit.png") });
        }
    }
}
