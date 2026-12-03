using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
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
        {
            var control = renderer.Elements().Single(element => Equals(element.Attribute("name"), name));
            await renderer.DispatchAsync(control, control.Events.ContainsKey("oninput") ? "oninput" : "onchange",
                new ChangeEventArgs { Value = value });
        }

        var form = renderer.Elements().Single(element => element.Tag == "form" && element.Events.ContainsKey("onsubmit"));
        await renderer.DispatchAsync(form, "onsubmit", EventArgs.Empty);

        Assert.Equal(original, handler.Account);
        Assert.NotEqual(original, DashboardExportAccount.Require((await authentication.GetAuthenticationStateAsync()).User));
        Assert.DoesNotContain(renderer.Elements(), element => Equals(element.Attribute("id"), "skill-import-preview"));
    }

    private sealed class SwitchableAuthentication : AuthenticationStateProvider
    {
        private ClaimsPrincipal _current = CreatePrincipal();

        public void SwitchAccount() => _current = CreatePrincipal();

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(_current));

        private static ClaimsPrincipal CreatePrincipal() => new(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D"))
        ], "Synthetic"));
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
