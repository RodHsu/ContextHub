using FluentAssertions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Fact]
    public async Task Expanded_memory_filters_should_leave_the_first_result_selectable_in_a_short_viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("memories-short", 350, 400));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, BuildRouteUrl("/memories", DashboardUiProfile.Dense));

        var filters = page.Locator(".memories-filter-panel");
        await filters.Locator("summary").ClickAsync();
        await filters.Locator(".memories-advanced-filter-grid input").First.FillAsync("ContextHub, archive-project");

        var firstResult = page.Locator(".memories-select-button").First;
        await firstResult.ClickAsync();
        await Expect(page.Locator(".memory-detail-body")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Filled_log_filters_and_the_first_result_should_be_reachable_in_a_short_viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("logs-short", 350, 400));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/logs?uiProfile=dense");

        await page.GetByLabel("關鍵字", new() { Exact = true }).FillAsync("cross-service incident review");
        await page.GetByLabel("追蹤 Id (Trace Id)", new() { Exact = true }).FillAsync("synthetic-trace-long-identifier");
        await page.GetByLabel("請求 Id (Request Id)", new() { Exact = true }).FillAsync("synthetic-request-long-identifier");
        await page.GetByLabel("開始時間", new() { Exact = true }).FillAsync("2026-12-01T08:00");
        await page.GetByLabel("結束時間", new() { Exact = true }).FillAsync("2026-12-09T18:00");
        var level = page.Locator(".logs-filter-grid details").Nth(1);
        await level.Locator("summary").ClickAsync();
        await level.GetByRole(AriaRole.Checkbox).First.CheckAsync();
        await level.Locator("summary").ClickAsync();

        await page.Locator(".logs-select-button").First.PressAsync("Enter");
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = "日誌細節", Exact = true })
            .GetByRole(AriaRole.Button, new() { Name = "複製 JSON", Exact = true })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Failed_performance_measurement_should_keep_inputs_and_allow_retry()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new DashboardViewport("performance-retry", 390, 844));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/performance?performanceFailureFixture=true");

        var query = page.GetByLabel("查詢文字 (Query)", new() { Exact = true });
        const string value = "Synthetic benchmark with populated input";
        await query.FillAsync(value);
        var measure = page.GetByRole(AriaRole.Button, new() { Name = "開始量測", Exact = true });
        await measure.ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("效能量測失敗");
        await Expect(query).ToHaveValueAsync(value);
        await Expect(measure).ToBeEnabledAsync();

        await measure.ClickAsync();
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = "效能指標 (Performance Metrics)", Exact = true })
            .GetByRole(AriaRole.Row)).ToHaveCountAsync(7);
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
    }

    [Theory]
    [InlineData("/", ".operations-desk-risk-table td .status-badge")]
    [InlineData("/operations", ".operations-path-card .status-badge")]
    [InlineData("/operations", ".operations-service-list .status-badge")]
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
