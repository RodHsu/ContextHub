using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class SkillImportPanelTests
{
    [Fact]
    public async Task A_preview_from_the_prior_account_does_not_enable_import()
    {
        var authentication = new SwitchableAuthentication();
        var original = DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User);
        using var handler = new PreviewHandler(authentication);
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<SkillImportPanel>();
        await FillDraftAsync(renderer);
        await PreviewAsync(renderer);

        Assert.Equal(original, handler.Account);
        Assert.NotEqual(original, DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User));
        Assert.DoesNotContain(renderer.Elements(), element => Equals(element.Attribute("id"), "skill-import-preview"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_current_preview_confirmation_or_exact_retry_can_import_the_draft(bool replacePreview)
    {
        var authentication = new SwitchableAuthentication();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var previews = new List<SkillImportPreviewResult>();
        var writes = new List<string>();
        using var handler = new ImportHandler(async (message, token) =>
        {
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.True(message.Options.TryGetValue(DashboardExportAccount.RequestOption, out var actualAccount));
            Assert.Equal(account, actualAccount);
            if (message.RequestUri!.AbsolutePath == "/api/skills/import/preview")
            {
                var draft = (await message.Content!.ReadFromJsonAsync<SkillImportPreviewRequest>(token))!;
                var preview = PortableSkillBundleValidator.Validate(draft);
                Assert.True(preview.CanImport);
                previews.Add(preview);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(preview) };
            }

            Assert.Equal("/api/skills/import", message.RequestUri.AbsolutePath);
            writes.Add(await message.Content!.ReadAsStringAsync(token));
            if (writes.Count == 1) throw new HttpRequestException("Synthetic lost response.");

            var request = (await message.Content.ReadFromJsonAsync<SkillImportRequest>(token))!;
            var reviewed = previews.Last();
            Assert.Equal(reviewed.Version, request.Skill.Version);
            Assert.Equal(reviewed.ContentHash, request.ExpectedContentHash);
            Assert.StartsWith("dashboard-import-", request.IdempotencyKey);
            var input = request.Skill;
            var skillId = Guid.NewGuid();
            var now = DateTimeOffset.UnixEpoch;
            var version = new SkillVersionSummaryResult(Guid.NewGuid(), skillId, input.Version, SkillLifecycleStatus.Draft,
                reviewed.ContentHash, [], [], [], input.SourceKind, input.SourceRef, input.SourceRevision,
                SkillTrustLevel.Unverified, false, now, null, null, null, null);
            var skill = new SkillSummaryResult(skillId, reviewed.StableKey, input.Name, input.Description, input.WhenToUse,
                [], [], input.License, [], SkillRiskLevel.Low, 1, reviewed.ContentHash, null, [], [version], now, now,
                ArchivedAt: null, OwnerUserId: account.UserId);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new SkillImportResult(skill, version, false, true, reviewed.Validation)) };
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<SkillImportPanel>();
        await FillDraftAsync(renderer);
        await PreviewAsync(renderer);

        if (replacePreview)
        {
            var replaced = Button("建立 Draft");
            await ChangeAsync(renderer, "Version", "2.0.0");
            await PreviewAsync(renderer);
            await AssertInertAsync(replaced);
        }

        var initial = Button("建立 Draft");
        await renderer.DispatchAsync(initial, "onclick", new MouseEventArgs());
        Assert.Single(writes);
        await AssertInertAsync(initial);

        await renderer.DispatchAsync(Button("重試同一筆匯入"), "onclick", new MouseEventArgs());
        Assert.Equal(2, writes.Count);
        Assert.Equal(writes[0], writes[1]);
        var expectedVersion = replacePreview ? "2.0.0" : "1.0.0";
        Assert.Contains(renderer.Elements(), element => element.Text.Contains($"相同內容已存在於版本 {expectedVersion}（Draft）", StringComparison.Ordinal));

        WorkItemEditorElement Button(string text)
            => renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == text);

        async Task AssertInertAsync(WorkItemEditorElement button)
        {
            var accountReads = authentication.Reads;
            var readCount = previews.Count;
            var writeCount = writes.Count;
            // Invoke the captured rendered closure even if the renderer retired its event ID.
            await renderer.Dispatcher.InvokeAsync(() => button.Attribute("onclick") switch
            {
                EventCallback<MouseEventArgs> typed => typed.InvokeAsync(new MouseEventArgs()),
                EventCallback callback => callback.InvokeAsync(new MouseEventArgs()),
                MulticastDelegate callback => new EventCallbackWorkItem(callback).InvokeAsync(new MouseEventArgs()),
                _ => throw new InvalidOperationException("Expected a captured rendered callback.")
            });
            Assert.Equal(accountReads, authentication.Reads);
            Assert.Equal(readCount, previews.Count);
            Assert.Equal(writeCount, writes.Count);
        }
    }

    private static async Task FillDraftAsync(WorkItemEditorTestRenderer renderer)
    {
        var values = new Dictionary<string, string>
        {
            ["StableKey"] = "fixture-import",
            ["Name"] = "Synthetic skill",
            ["Version"] = "1.0.0",
            ["Description"] = "Synthetic description",
            ["WhenToUse"] = "Use only in a test",
            ["License"] = "MIT",
            ["SourceRef"] = "fixture:import",
            ["SkillMarkdown"] = "---\nname: Synthetic skill\ndescription: Synthetic description\n---\n# Test\nSynthetic text only."
        };
        foreach (var (name, value) in values)
            await ChangeAsync(renderer, name, value);
    }

    private static Task ChangeAsync(WorkItemEditorTestRenderer renderer, string name, string value)
    {
        var control = renderer.Elements().Single(element => Equals(element.Attribute("name"), name));
        return renderer.DispatchAsync(control, control.Events.ContainsKey("oninput") ? "oninput" : "onchange",
            new ChangeEventArgs { Value = value });
    }

    private static Task PreviewAsync(WorkItemEditorTestRenderer renderer)
    {
        var form = renderer.Elements().Single(element => element.Tag == "form" && element.Events.ContainsKey("onsubmit"));
        return renderer.DispatchAsync(form, "onsubmit", EventArgs.Empty);
    }

    private sealed class SwitchableAuthentication : AuthenticationStateProvider
    {
        private ClaimsPrincipal _current = CreatePrincipal();
        public int Reads { get; private set; }

        public void SwitchAccount() => _current = CreatePrincipal();

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            Reads++;
            return Task.FromResult(new AuthenticationState(_current));
        }

        private static ClaimsPrincipal CreatePrincipal() => new(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D"))
        ], "Synthetic"));
    }

    private sealed class ImportHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class PreviewHandler(SwitchableAuthentication authentication) : HttpMessageHandler
    {
        public DashboardExportAccount? Account { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/api/skills/import/preview", request.RequestUri!.AbsolutePath);
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            Account = account;
            var draft = await request.Content!.ReadFromJsonAsync<SkillImportPreviewRequest>(cancellationToken);
            Assert.NotNull(draft);
            var preview = PortableSkillBundleValidator.Validate(draft);
            Assert.True(preview.CanImport);
            authentication.SwitchAccount();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(preview) };
        }
    }
}
