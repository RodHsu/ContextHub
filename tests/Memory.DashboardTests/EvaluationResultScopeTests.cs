using System.Reflection;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.DashboardTests;

public sealed class EvaluationResultScopeTests
{
    [Fact]
    public async Task Selecting_another_suite_clears_the_previous_suites_result()
    {
        var first = Suite("First");
        var second = Suite("Second");
        using var services = Services([first, second], _ => Task.FromResult(Result(first)));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await ClickAsync(renderer, "button", "執行目前評測組");
        DisplayedResult(renderer).Should().Be("Completed");
        await ClickAsync(renderer, "article", second.Name);
        DisplayedResult(renderer).Should().Be("未執行");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_run_cannot_replace_the_newly_selected_suites_result(bool fail)
    {
        var first = Suite("First");
        var second = Suite("Second");
        var pending = new TaskCompletionSource<EvaluationRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = Services([first, second], id =>
            id == first.Id ? pending.Task : Task.FromResult(Result(second) with { Status = EvaluationRunStatus.Failed }));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        var oldRun = ClickAsync(renderer, "button", "執行目前評測組");
        try
        {
            await renderer.FlushAsync();
            await ClickAsync(renderer, "article", second.Name);
            await ClickAsync(renderer, "button", "執行目前評測組");
            DisplayedResult(renderer).Should().Be("Failed");

            if (fail)
            {
                pending.SetException(new InvalidOperationException("Stale evaluation failure"));
            }
            else
            {
                pending.SetResult(Result(first));
            }

            await oldRun;
            DisplayedResult(renderer).Should().Be("Failed");
            renderer.Elements().Should().NotContain(element =>
                element.Text.Contains("Stale evaluation failure", StringComparison.Ordinal));
        }
        finally
        {
            pending.TrySetCanceled();
            await oldRun;
        }
    }

    [Fact]
    public async Task Unexpected_response_cannot_replace_the_current_suites_last_result()
    {
        var suite = Suite("First");
        var returned = Result(suite);
        using var services = Services([suite], _ => Task.FromResult(returned));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Evaluation>();
        await ClickAsync(renderer, "button", "執行目前評測組");
        DisplayedResult(renderer).Should().Be("Completed");

        returned = returned with { SuiteId = Guid.NewGuid(), Status = EvaluationRunStatus.Failed };
        await ClickAsync(renderer, "button", "執行目前評測組");
        DisplayedResult(renderer).Should().Be("Completed");
        renderer.Elements().Should().Contain(element => Equals(element.Attribute("class"), "toast") &&
            element.Text.Contains("評測回應與請求的評測組或專案不符", StringComparison.Ordinal));
    }

    private static EvaluationSuiteResult Suite(string name)
        => new(Guid.NewGuid(), ProjectContext.DefaultProjectId, name, "", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, []);

    private static EvaluationRunResult Result(EvaluationSuiteResult suite)
        => new(Guid.NewGuid(), suite.Id, suite.ProjectId, EvaluationRunStatus.Completed, "compact", MemoryQueryMode.CurrentOnly,
            false, 5, 1m, 1m, 1m, 10d, "", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, []);

    private static string DisplayedResult(WorkItemEditorTestRenderer renderer)
        => renderer.Elements().Where(element => Equals(element.Attribute("class"), "metric-value-inline")).ElementAt(2).Text.Trim();

    private static Task ClickAsync(WorkItemEditorTestRenderer renderer, string tag, string text)
    {
        var element = renderer.Elements().Single(item => item.Tag == tag && item.Events.ContainsKey("onclick") &&
            (tag == "button" ? item.Text.Trim() == text : item.Text.Contains(text, StringComparison.Ordinal)));
        return renderer.DispatchAsync(element, "onclick", new MouseEventArgs());
    }

    private static ServiceProvider Services(IReadOnlyList<EvaluationSuiteResult> suites, Func<Guid, Task<EvaluationRunResult>> run)
    {
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (name, args) => name switch
        {
            nameof(IContextHubApiClient.GetEvaluationSuitesAsync) => Task.FromResult(suites),
            nameof(IContextHubApiClient.RunEvaluationAsync) => run(((EvaluationRunRequest)args[0]!).SuiteId),
            _ => throw new InvalidOperationException($"Unexpected evaluation client method {name}.")
        };
        return new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<NavigationManager>(new TestNavigationManager())
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/evaluation");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }
}
