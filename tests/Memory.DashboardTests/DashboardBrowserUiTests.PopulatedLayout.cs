using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData("/", ".operations-desk-risk-table td .status-badge")]
    [InlineData("/operations", ".operations-path-card .status-badge")]
    [InlineData("/evaluation", ".evaluation-suite-strip .status-badge")]
    [InlineData("/agent-executions?skillsExecutionFixture=true", "#execution-audit-title ~ .panel-heading-meta .code-inline")]
    [InlineData("/files", ".page-header .page-subtitle")]
    public async Task Populated_dashboard_values_should_reflow_without_clipping_controls(string path, string valueSelector)
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("populated-narrow", 320, 740));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, BuildRouteUrl(path, DashboardUiProfile.Dense));
        if (path.StartsWith("/agent-executions", StringComparison.Ordinal))
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "檢視", Exact = true }).First.ClickAsync();
        }

        var value = page.Locator(valueSelector).Last;
        await Expect(value).ToBeVisibleAsync();
        await page.Locator("main").EvaluateAsync("""
            main => {
                const text = '跨部門版本一致性審核 ' + 'a5d892c7'.repeat(9);
                for (const field of main.querySelectorAll('input:not([type=hidden]),textarea,select')) {
                    if (field.disabled || field.readOnly || field.getBoundingClientRect().width === 0) continue;
                    if (field instanceof HTMLSelectElement) {
                        const selected = [...field.options].find(option => !option.disabled && option.value);
                        if (!selected) continue;
                        selected.text += ' · ' + text;
                        field.value = selected.value;
                    } else if (field instanceof HTMLTextAreaElement || ['text','search','email','url'].includes(field.type)) {
                        field.value = text.slice(0, field.maxLength > 0 ? field.maxLength : undefined);
                    }
                }
            }
            """);
        await value.EvaluateAsync("element => element.textContent += ' · ' + 'a5d892c7'.repeat(9)");
        var measurements = await value.EvaluateAsync<int[]>("""
            element => {
                const main = element.closest('main');
                return [main.clientWidth, main.scrollWidth, element.clientHeight, element.scrollHeight];
            }
            """);

        measurements[1].Should().BeLessThanOrEqualTo(measurements[0] + 2, $"populated fields on {path} must stay inside the page");
        measurements[3].Should().BeLessThanOrEqualTo(measurements[2] + 2, $"the long value on {path} must be fully readable");
    }
}
