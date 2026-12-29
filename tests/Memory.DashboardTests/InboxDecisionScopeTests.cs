using System.Net;
using System.Reflection;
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

public sealed class InboxDecisionScopeTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, SuggestedActionStatus.Accepted)]
    [InlineData(HttpStatusCode.Forbidden, SuggestedActionStatus.Accepted)]
    [InlineData(HttpStatusCode.Unauthorized, SuggestedActionStatus.Failed)]
    [InlineData(HttpStatusCode.Forbidden, SuggestedActionStatus.Failed)]
    public async Task Access_denial_does_not_unlock_an_unconfirmed_recommendation(
        HttpStatusCode denial, SuggestedActionStatus recoveredStatus)
    {
        var action = Recommendation();
        var reads = 0;
        using var services = Services(() => ++reads switch
        {
            1 => Rows(action),
            2 => ReadFailure(denial),
            _ => Rows(action with { Status = recoveredStatus, UpdatedAt = action.UpdatedAt.AddMinutes(1) })
        }, () => Task.FromException<SuggestedActionMutationResult>(new HttpRequestException(null, null, HttpStatusCode.ServiceUnavailable)));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Inbox>();

        await ClickAsync(renderer, "接受並執行");
        Assert.True(Button(renderer, "忽略").Disabled);
        await ClickAsync(renderer, "重新整理");
        Assert.DoesNotContain(renderer.Elements(), element => element.Tag == "article" && element.Text.Contains(action.Title, StringComparison.Ordinal));
        await ClickAsync(renderer, "重新整理");
        Assert.Contains(renderer.Elements(), element => element.Tag == "article" && element.Text.Contains(action.Title, StringComparison.Ordinal));
        Assert.True(Button(renderer, "接受並執行").Disabled);
        Assert.True(Button(renderer, "忽略").Disabled);
    }

    [Fact]
    public async Task Restored_access_does_not_unlock_a_confirmed_recommendation_from_an_older_snapshot()
    {
        var action = Recommendation();
        var executed = action with { Status = SuggestedActionStatus.Executed, UpdatedAt = action.UpdatedAt.AddMinutes(1) };
        var job = Guid.NewGuid();
        var reads = 0;
        using var services = Services(() => ++reads switch
        {
            1 or 4 => Rows(action),
            2 => ReadFailure(HttpStatusCode.ServiceUnavailable),
            3 or 6 => ReadFailure(HttpStatusCode.Forbidden),
            5 => Rows(executed with { UpdatedAt = executed.UpdatedAt.AddMinutes(1) }),
            _ => Rows(action with { UpdatedAt = executed.UpdatedAt.AddSeconds(30) })
        }, () => Task.FromResult(new SuggestedActionMutationResult(executed, job)));
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Inbox>();

        await ClickAsync(renderer, "接受並執行");
        Assert.Contains(job.ToString("D"), Receipt(renderer), StringComparison.Ordinal);
        await ClickAsync(renderer, "重新整理");
        Assert.Empty(Receipt(renderer).Trim());
        await ClickAsync(renderer, "重新整理");
        Assert.True(Button(renderer, "接受並執行").Disabled);
        Assert.True(Button(renderer, "忽略").Disabled);
        Assert.Contains(renderer.Elements(), element => element.Attribute("role")?.ToString() == "alert" &&
            element.Text.Contains("尚未讀回這筆建議的最新狀態", StringComparison.Ordinal));
        await ClickAsync(renderer, "重新整理");
        Assert.DoesNotContain(renderer.Elements(), element => element.Attribute("role")?.ToString() == "alert");
        Assert.True(Button(renderer, "接受並執行").Disabled);
        Assert.Empty(Receipt(renderer).Trim());

        await ClickAsync(renderer, "重新整理");
        await ClickAsync(renderer, "重新整理");
        Assert.True(Button(renderer, "接受並執行").Disabled);
        Assert.True(Button(renderer, "忽略").Disabled);
        Assert.Contains(renderer.Elements(), element => element.Attribute("role")?.ToString() == "alert" &&
            element.Text.Contains("尚未讀回這筆建議的最新狀態", StringComparison.Ordinal));
        Assert.Empty(Receipt(renderer).Trim());
    }

    private static SuggestedActionResult Recommendation() => new(
        Guid.NewGuid(), ProjectContext.DefaultProjectId, SuggestedActionType.ReindexProject, SuggestedActionStatus.Pending,
        "Fixture recommendation", "Fixture description", "{}", "", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

    private static Task<IReadOnlyList<SuggestedActionResult>> Rows(SuggestedActionResult action)
        => Task.FromResult<IReadOnlyList<SuggestedActionResult>>([action]);

    private static Task<IReadOnlyList<SuggestedActionResult>> ReadFailure(HttpStatusCode status)
        => Task.FromException<IReadOnlyList<SuggestedActionResult>>(new HttpRequestException(null, null, status));

    private static ServiceProvider Services(Func<Task<IReadOnlyList<SuggestedActionResult>>> read, Func<Task<SuggestedActionMutationResult>> accept)
    {
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (name, _) => name switch
        {
            nameof(IContextHubApiClient.GetSuggestedActionsAsync) => read(),
            nameof(IContextHubApiClient.AcceptSuggestedActionAsync) => accept(),
            _ => throw new InvalidOperationException($"Unexpected recommendations client method {name}.")
        };
        return new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/inbox");
    }

    private static WorkItemEditorElement Button(WorkItemEditorTestRenderer renderer, string title)
        => renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == title);

    private static Task ClickAsync(WorkItemEditorTestRenderer renderer, string title)
        => renderer.DispatchAsync(Button(renderer, title), "onclick", new MouseEventArgs());

    private static string Receipt(WorkItemEditorTestRenderer renderer)
        => renderer.Elements().Single(element => Equals(element.Attribute("class"), "inbox-decision-receipt")).Text;
}
