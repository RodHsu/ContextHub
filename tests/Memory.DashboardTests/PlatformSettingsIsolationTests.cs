using System.Reflection;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class PlatformSettingsIsolationTests
{
    private const string IsolationKey = "ContextHub:PlatformIsolation:Enabled";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Private_management_blocks_settings_reads_and_previously_rendered_save(bool initiallyIsolated)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [IsolationKey] = initiallyIsolated.ToString()
        }).Build();
        var settingsCalls = new List<string>();
        var unrelatedCalls = new List<string>();
        var settings = DispatchProxy.Create<IInstanceSettingsService, FileMetadataReadTests.FileReadApiProxy>();
        var fixtureSettings = new FakeInstanceSettingsService(Options.Create(new DashboardOptions()));
        ((FileMetadataReadTests.FileReadApiProxy)(object)settings).Handler = (method, _) =>
        {
            settingsCalls.Add(method);
            return method == nameof(IInstanceSettingsService.GetSnapshotAsync)
                ? fixtureSettings.GetSnapshotAsync(CancellationToken.None)
                : throw new InvalidOperationException("Unexpected platform settings call.");
        };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<NavigationManager, SettingsNavigationManager>()
            .AddSingleton(settings)
            .AddSingleton(RejectCalls<IInstanceTransferService>(unrelatedCalls))
            .AddSingleton(RejectCalls<IDockerMetricsService>(unrelatedCalls))
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<AuthenticationStateProvider>(new SkillCanonicalTagPanelTests.TagAuthenticationState())
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Settings>();

        if (initiallyIsolated)
        {
            Assert.Empty(settingsCalls);
        }
        else
        {
            var save = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "儲存設定");
            Assert.False(save.Disabled);
            configuration[IsolationKey] = "true";
            await renderer.DispatchAsync(save, "onclick", new MouseEventArgs());
            Assert.Equal(new[] { nameof(IInstanceSettingsService.GetSnapshotAsync) }, settingsCalls);
        }

        Assert.DoesNotContain(renderer.Elements(), element => element.Tag == "button" && element.Text.Trim() == "儲存設定");
        Assert.Empty(unrelatedCalls);
    }

    private sealed class SettingsNavigationManager : NavigationManager
    {
        public SettingsNavigationManager() =>
            Initialize("https://context-hub.example.test/", "https://context-hub.example.test/settings");
    }

    private static T RejectCalls<T>(List<string> calls) where T : class
    {
        var proxy = DispatchProxy.Create<T, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)proxy).Handler = (method, _) =>
        {
            calls.Add(method);
            throw new InvalidOperationException("Unexpected platform service call.");
        };
        return proxy;
    }
}
