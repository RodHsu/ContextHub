using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed class EvaluationCreateValidationBrowserTests
{
    [Theory]
    [InlineData(375, 812, false)]
    [InlineData(1440, 900, true)]
    public async Task Evaluation_validation_names_fields_and_reads_back_an_explicit_create_retry(int width, int height, bool english)
    {
        const string route = "/evaluation";
        const string suiteName = "SYNTHETIC-EVALUATION-SUITE";
        const string catalogMarker = "SYNTHETIC-CATALOG-READBACK";
        var persistedCatalogReads = 0;
        var timestamp = new DateTimeOffset(2026, 11, 30, 15, 40, 0, TimeSpan.Zero);
        var suiteId = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var caseId = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var creates = new ConcurrentQueue<EvaluationSuiteCreateRequest>();
        EvaluationSuiteResult? persisted = null;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();

        api.MapGet("/api/evaluation/suites", () =>
        {
            if (Volatile.Read(ref persisted) is not { } suite)
                return Results.Json(Array.Empty<EvaluationSuiteResult>());

            Interlocked.Increment(ref persistedCatalogReads);
            return Results.Json(new[] { suite with { Description = catalogMarker } });
        });
        api.MapPost("/api/evaluation/suites", (EvaluationSuiteCreateRequest request) =>
        {
            creates.Enqueue(request);
            if (creates.Count == 1)
                return Results.Problem(detail: "PRIVATE-SYNTHETIC-EVALUATION-DETAIL", statusCode: StatusCodes.Status503ServiceUnavailable);
            if (creates.Count != 2 || request.Cases.Count != 1)
                return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity);

            var item = request.Cases.Single();
            var suite = new EvaluationSuiteResult(suiteId, request.ProjectId, request.Name, request.Description, timestamp, timestamp,
                [new EvaluationCaseResult(caseId, suiteId, request.ProjectId, item.ScenarioLabel, item.Query, [],
                    item.ExpectedExternalKeys ?? [], timestamp, timestamp)]);
            Volatile.Write(ref persisted, suite);
            return Results.Json(suite);
        });

        await api.StartAsync();
        var fixture = new DashboardBrowserFixture(new Uri(api.Urls.Single()));
        try
        {
            await fixture.InitializeAsync();
            var zone = Text("Pacific/Kiritimati", "Pacific/Honolulu");
            await using var context = await fixture.CreateContextAsync(new("evaluation-accessible-validation", width, height), zone);
            var page = await context.NewPageAsync();
            await page.GotoAsync(new Uri(fixture.BaseUri, route).ToString());
            await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/login");
            await page.Locator("input[name='Username']").FillAsync("admin");
            await page.Locator("input[name='Password']").FillAsync("ContextHub!123");
            await page.GetByRole(AriaRole.Button, new() { Name = "登入", Exact = true }).ClickAsync();
            await page.WaitForURLAsync(url => new Uri(url).AbsolutePath == route);
            if (english)
            {
                await page.GotoAsync(new Uri(fixture.BaseUri, "/preferences").ToString());
                await page.GetByRole(AriaRole.Button, new() { Name = "English", Exact = true }).ClickAsync();
                await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", "en");
                await page.GotoAsync(new Uri(fixture.BaseUri, route).ToString());
            }
            await page.ReloadAsync();
            await Expect(page.Locator("html")).ToHaveAttributeAsync("lang", Text("zh-Hant", "en"));
            await Expect(page.Locator(".dashboard-shell[data-dashboard-interactive='true']")).ToBeVisibleAsync();

            var form = page.Locator("#evaluation-suite-form");
            var create = form.GetByRole(AriaRole.Button, new() { Name = Text("建立評測集", "Create suite"), Exact = true });
            var empty = page.GetByText(Text("尚未建立評測集", "No evaluation suites yet"), new() { Exact = true });
            await Expect(empty).ToBeVisibleAsync();
            var projectLabel = Text("專案識別碼", "Project ID");
            var project = form.GetByRole(AriaRole.Textbox, new() { NameRegex = new Regex($"^{projectLabel}") });
            await project.FillAsync(string.Empty);
            await create.PressAsync("Enter");
            await Expect(form.GetByRole(AriaRole.Alert)).ToContainTextAsync(Text("建立前仍需補齊以下欄位", "Fill in these fields"));
            Assert.Empty(creates);

            var nameLabel = Text("評測組名稱", "Suite name");
            var caseLabel = Text("案例標籤", "Case label");
            var queryLabel = Text("查詢字串", "Query");
            var keysLabel = Text("預期外部鍵", "Expected external keys");
            var name = form.GetByRole(AriaRole.Textbox, new() { NameRegex = new Regex($"^{nameLabel}") });
            var scenario = form.GetByRole(AriaRole.Textbox, new() { NameRegex = new Regex($"^{caseLabel}") });
            var query = form.GetByRole(AriaRole.Textbox, new() { NameRegex = new Regex($"^{queryLabel}") });
            var keys = form.GetByRole(AriaRole.Textbox, new() { NameRegex = new Regex($"^{keysLabel}") });

            await Expect(name).ToHaveAttributeAsync("aria-invalid", "true");
            await Expect(name).ToHaveAccessibleNameAsync(nameLabel);
            await Expect(name).ToHaveAccessibleDescriptionAsync(Text("請填寫評測組名稱。", "Enter a suite name."));
            await Expect(project).ToHaveAttributeAsync("aria-invalid", "true");
            await Expect(project).ToHaveAccessibleNameAsync(projectLabel);
            await Expect(project).ToHaveAccessibleDescriptionAsync(Text(
                "預設使用目前專案 請填寫專案識別碼。", "Uses the current project by default. Enter a project ID."));
            await Expect(scenario).ToHaveAttributeAsync("aria-invalid", "true");
            await Expect(scenario).ToHaveAccessibleNameAsync(caseLabel);
            await Expect(scenario).ToHaveAccessibleDescriptionAsync(Text("請填寫案例標籤。", "Enter a case label."));
            await Expect(query).ToHaveAttributeAsync("aria-invalid", "true");
            await Expect(query).ToHaveAccessibleNameAsync(queryLabel);
            await Expect(query).ToHaveAccessibleDescriptionAsync(Text("請填寫查詢字串。", "Enter a query."));
            await Expect(keys).ToHaveAttributeAsync("aria-invalid", "true");
            await Expect(keys).ToHaveAccessibleNameAsync(keysLabel);
            await Expect(keys).ToHaveAccessibleDescriptionAsync(new Regex(Text("請提供至少一個預期外部鍵", "Enter at least one expected external key")));
            await CaptureAsync("validation");

            await name.FillAsync(suiteName);
            await project.FillAsync(ProjectContext.DefaultProjectId);
            await scenario.FillAsync("synthetic scenario");
            await query.FillAsync("Which synthetic example matches?");
            await keys.FillAsync("fixture-key, fixture-key\nfixture-second");
            await create.PressAsync("Enter");
            var operation = page.GetByRole(AriaRole.Region, new() { Name = Text("操作通知", "Operation notifications"), Exact = true });
            await Expect(operation).ToContainTextAsync(Text("建立評測集失敗", "Create suite failed"));
            await Expect(operation).Not.ToContainTextAsync("PRIVATE-SYNTHETIC-EVALUATION-DETAIL");
            Assert.Single(creates);
            // The fixture returned a pre-write failure. Do not infer safety of retrying an uncertain real creation.
            Assert.Null(Volatile.Read(ref persisted));
            Assert.Equal(0, Volatile.Read(ref persistedCatalogReads));
            await Expect(empty).ToBeVisibleAsync();
            await Expect(name).ToHaveValueAsync(suiteName);
            await Expect(project).ToHaveValueAsync(ProjectContext.DefaultProjectId);
            await Expect(scenario).ToHaveValueAsync("synthetic scenario");
            await Expect(query).ToHaveValueAsync("Which synthetic example matches?");
            await Expect(keys).ToHaveValueAsync("fixture-key, fixture-key\nfixture-second");
            await Expect(name).Not.ToHaveAttributeAsync("aria-invalid", "true");
            await Expect(project).Not.ToHaveAttributeAsync("aria-invalid", "true");
            await Expect(project).ToHaveAccessibleDescriptionAsync(Text("預設使用目前專案", "Uses the current project by default."));
            await Expect(scenario).Not.ToHaveAttributeAsync("aria-invalid", "true");
            await Expect(query).Not.ToHaveAttributeAsync("aria-invalid", "true");
            await Expect(keys).Not.ToHaveAttributeAsync("aria-invalid", "true");
            await Expect(keys).ToHaveAccessibleDescriptionAsync(new Regex(Text("支援逗號或換行", "Separate keys with commas or new lines")));
            await CaptureAsync("failed-draft-retained");

            await create.PressAsync("Enter");
            await Expect(operation).ToContainTextAsync(Text("評測集已建立。", "Evaluation suite created."));
            var listed = page.Locator(".evaluation-split-layout > section:first-child article")
                .Filter(new() { HasText = suiteName });
            await Expect(listed).ToHaveCountAsync(1);
            await Expect(listed).ToContainTextAsync(catalogMarker);
            Assert.Equal(suiteId, Volatile.Read(ref persisted)?.Id);
            Assert.True(Volatile.Read(ref persistedCatalogReads) >= 1);
            await listed.GetByRole(AriaRole.Button, new() { Name = suiteName, Exact = true }).PressAsync("Enter");
            var detail = page.GetByRole(AriaRole.Region, new() { Name = Text("評測細節", "Evaluation details"), Exact = true });
            await Expect(detail).ToContainTextAsync(suiteName);
            await Expect(detail).ToContainTextAsync("Which synthetic example matches?");
            await Expect(detail).ToContainTextAsync("fixture-key, fixture-second");
            var at = detail.Locator(".definition-grid time");
            await Expect(at).ToHaveTextAsync(Text("2026/12/01 05:40:00", "2026/11/30 05:40:00"));
            Assert.True(DateTimeOffset.TryParseExact(await at.GetAttributeAsync("datetime"), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed));
            Assert.Equal(timestamp, parsed);
            Assert.Collection(creates,
                request => AssertRequest(request),
                request => AssertRequest(request));
            await Expect(empty).ToHaveCountAsync(0);
            await Expect(name).ToHaveValueAsync(string.Empty);
            await CaptureAsync("created-readback");

            async Task CaptureAsync(string phase)
            {
                Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
                await page.ScreenshotAsync(new()
                {
                    Path = Path.Combine(fixture.ArtifactDirectory, $"evaluation-create-{phase}-{width}-{Text("zh-Hant", "en")}.png")
                });
            }
        }
        finally
        {
            await fixture.DisposeAsync();
            await api.StopAsync();
        }

        string Text(string zh, string en) => english ? en : zh;

        static void AssertRequest(EvaluationSuiteCreateRequest request)
        {
            Assert.Equal(suiteName, request.Name);
            Assert.Equal(ProjectContext.DefaultProjectId, request.ProjectId);
            var item = Assert.Single(request.Cases);
            Assert.Equal(new[] { "fixture-key", "fixture-second" }, item.ExpectedExternalKeys);
            Assert.Equal("Which synthetic example matches?", item.Query);
        }
    }
}
