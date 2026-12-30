using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    private static readonly HashSet<string> InventoryMemberRoutes = new(StringComparer.Ordinal)
    {
        "/Error", "/account/authentication", "/account/personal-ai", "/account/tokens", "/discussions", "/files", "/forbidden",
        "/graph", "/memories", "/not-found", "/preferences", "/project-information", "/project-work-items"
    };

    private static readonly HashSet<string> InventoryAdminRoutes = new(StringComparer.Ordinal)
    {
        "/", "/agent-executions", "/chatgpt-proposals", "/connectivity", "/evaluation",
        "/governance", "/inbox", "/jobs", "/logs", "/mcp-tools", "/monitoring", "/operations",
        "/performance", "/project-tree", "/retention", "/runtime", "/secrets", "/security",
        "/service-resources", "/settings", "/skills", "/sources", "/storage"
    };

    private static readonly HashSet<string> InventoryDisabledRoutes = new(StringComparer.Ordinal)
    {
        "/account/invitations/redeem", "/security/invitations"
    };

    [Fact]
    public void Dashboard_route_inventory_should_classify_every_compiled_page()
    {
        var templates = typeof(Memory.Dashboard.Services.DashboardNavigation).Assembly.GetTypes()
            .Where(type => typeof(IComponent).IsAssignableFrom(type))
            .SelectMany(type => type.GetCustomAttributes<RouteAttribute>(inherit: false))
            .Select(route => route.Template)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var classified = InventoryAdminRoutes.Concat(InventoryMemberRoutes).Concat(InventoryDisabledRoutes)
            .Append("/login").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(classified, templates);
    }

    [Theory]
    [Trait("Category", "DashboardRouteInventory")]
    [InlineData(320, 700)]
    [InlineData(375, 800)]
    [InlineData(390, 844)]
    [InlineData(768, 1024)]
    [InlineData(1024, 768)]
    [InlineData(1440, 900)]
    public async Task Dashboard_route_inventory_should_record_layout_and_access_for_every_page(int width, int height)
    {
        await _fixture.EnsureDashboardRunningAsync();
        Directory.CreateDirectory(_fixture.ArtifactDirectory);
        var records = new List<RouteInventoryEvidence>();
        var failures = new List<string>();
        var viewport = new DashboardViewport($"route-inventory-{width}", width, height);

        try
        {
            await using (var context = await _fixture.CreateContextAsync(viewport))
            {
                var publicPage = await context.NewPageAsync();
                await CheckAsync(publicPage, "anonymous", "zh-Hant", "/login", "/login", 200, ".login-scene");
                await CheckAsync(publicPage, "anonymous", "zh-Hant", "/account/invitations/redeem", "/account/invitations/redeem", 404, null);
                await CheckAsync(publicPage, "anonymous", "zh-Hant", "/project-work-items", "/login", 200, ".login-scene");
            }

            foreach (var role in new[] { "admin", "member" })
            {
                await using var context = await _fixture.CreateContextAsync(viewport);
                var page = await context.NewPageAsync();
                await LoginAndOpenAsync(page, role == "admin" ? "/operations?fileUsageFixture=true" : "/account/authentication");
                foreach (var language in new[] { "zh-Hant", "en" })
                {
                    if (language == "en")
                    {
                        await page.GotoAsync(new Uri(_fixture.BaseUri, "/preferences").ToString());
                        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
                        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
                    }

                    foreach (var route in InventoryAdminRoutes.Concat(InventoryMemberRoutes).Order(StringComparer.Ordinal))
                    {
                        var expected = role == "member" && InventoryAdminRoutes.Contains(route)
                            ? route == "/" ? "/memories" : "/forbidden"
                            : route;
                        await CheckAsync(page, role, language, route, expected, 200, "main .page-viewport");
                    }

                    foreach (var route in InventoryDisabledRoutes.Order(StringComparer.Ordinal))
                        await CheckAsync(page, role, language, route, route, 404, null);
                }
            }
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(_fixture.ArtifactDirectory, $"route-inventory-{width}.json"),
                JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));

        async Task CheckAsync(IPage page, string role, string language, string route, string expected, int status, string? selector)
        {
            var actual = string.Empty;
            int? actualStatus = null;
            RouteInventoryGeometry? geometry = null;
            string? failure = null;
            string? screenshot = null;
            try
            {
                var path = route switch
                {
                    "/project-work-items" => $"{route}?workItemLoad=single",
                    "/discussions" => $"{route}?domainLoad=discussions",
                    _ => route
                };
                var response = await page.GotoAsync(new Uri(_fixture.BaseUri, path).ToString(), new()
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 20_000
                });
                actualStatus = response?.Status;
                actual = new Uri(page.Url).AbsolutePath;
                Assert.Equal(expected, actual);
                Assert.Equal(status, actualStatus);
                if (selector is not null)
                {
                    await Expect(page.Locator(selector)).ToBeVisibleAsync();
                    await Expect(page.Locator(selector)).ToHaveAttributeAsync("lang", language);
                    if (route == "/project-work-items" && role != "anonymous")
                        await Expect(WorkItemLoadRows(page)).ToHaveCountAsync(100);
                    if (route == "/discussions")
                    {
                        await Expect(page.Locator(".discussion-list-item").First).ToContainTextAsync("LOAD-DISCUSSION-");
                        await Expect(page.Locator(".discussion-thread-panel")).ToContainTextAsync("DETAIL LOAD-DISCUSSION-");
                    }
                    var values = await page.EvaluateAsync<int[]>(
                        """
                        async () => {
                            await document.fonts.ready;
                            await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
                            const doc = document.documentElement;
                            const main = document.querySelector('main');
                            const broken = Array.from(document.images).filter(image =>
                                image.complete && image.naturalWidth === 0 && image.getClientRects().length > 0);
                            return [innerWidth, innerHeight, doc.scrollWidth - doc.clientWidth,
                                main ? main.scrollWidth - main.clientWidth : 0, broken.length];
                        }
                        """);
                    geometry = new RouteInventoryGeometry(values[0], values[1], values[2], values[3], values[4]);
                    Assert.InRange(geometry.DocumentOverflow, 0, 1);
                    Assert.InRange(geometry.MainOverflow, 0, 1);
                    Assert.Equal(0, geometry.BrokenImages);
                    await Expect(page.Locator("main h1")).ToHaveCountAsync(1);
                    if (width is 390 or 1440 && language == "zh-Hant" && (role == "admin" || route == "/login") &&
                        Environment.GetEnvironmentVariable("CONTEXTHUB_CAPTURE_ROUTE_INVENTORY") == "1")
                    {
                        var slug = route == "/" ? "home" : route.Trim('/').Replace('/', '-');
                        screenshot = $"overview-{width}-{slug}.png";
                        await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, screenshot) });
                    }
                }
            }
            catch (Exception exception)
            {
                // Avoid exception messages, request URLs with query data, and any application text.
                // These cases run only in a fresh isolated browser with synthetic test credentials.
                failure = exception.GetType().Name;
                failures.Add($"{role}/{language} {route} expected {status} {expected}, saw {actualStatus} {actual}: {failure}");
                var name = $"route-inventory-{width}-{role}-{language}-{(route == "/" ? "home" : route.Trim('/').Replace('/', '-'))}.png";
                try
                {
                    await page.ScreenshotAsync(new() { Path = Path.Combine(_fixture.ArtifactDirectory, name), Timeout = 5_000 });
                    screenshot = name;
                }
                catch (PlaywrightException)
                {
                    // A failed screenshot must not hide the underlying route finding.
                }
                catch (TimeoutException)
                {
                    // A failed screenshot must not hide the underlying route finding.
                }
            }
            records.Add(new(role, language, route, expected, status, actual, actualStatus, geometry, failure, screenshot));
        }
    }

    private sealed record RouteInventoryGeometry(int Width, int Height, int DocumentOverflow, int MainOverflow, int BrokenImages);

    [Fact]
    public async Task Sources_should_keep_English_form_and_actions_inside_a_narrow_viewport()
    {
        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("sources-narrow", 320, 700));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/preferences");
        await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
        await Expect(page.Locator("main .page-viewport")).ToHaveAttributeAsync("lang", "en");
        await page.GotoAsync(new Uri(_fixture.BaseUri, "/sources").ToString());
        await Expect(page.Locator("#source-config-panel")).ToBeVisibleAsync();
        var outside = await page.Locator(".sources-page-stack").EvaluateAsync<string[]>(
            """
            root => [...root.querySelectorAll('button, input, textarea, select, label, article, .panel, .panel-note, .host-stat, strong, span, .inline-actions')]
                .filter(el => el.getBoundingClientRect().right > innerWidth + 1 && !el.closest('[hidden]'))
                .map(el => el.tagName + '.' + el.className + ' in ' + el.parentElement.className)
            """);
        Assert.Empty(outside);
    }

    private sealed record RouteInventoryEvidence(string Role, string Language, string Route, string ExpectedPath,
        int ExpectedStatus, string ActualPath, int? ActualStatus, RouteInventoryGeometry? Geometry, string? Failure, string? Screenshot);
}
