using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class DiscussionAccountScopeTests
{
    [Fact]
    public async Task All_discussion_operations_send_the_explicit_dashboard_account()
    {
        var auth = new TestAuthentication();
        var account = auth.Account;
        var threadId = Guid.NewGuid();
        var detail = Detail(threadId, "Project/A", "Thread A");
        var summary = Summary(threadId, "Project/A", "Thread A");
        var calls = new List<(HttpMethod Method, string Path)>();
        using var handler = new TestHandler((request, _) =>
        {
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var supplied));
            Assert.Equal(account, supplied);
            var path = request.RequestUri!.AbsolutePath;
            calls.Add((request.Method, path));
            object body = (request.Method, path) switch
            {
                ({ } method, "/api/discussions/threads") when method == HttpMethod.Get => new[] { summary },
                ({ } method, _) when method == HttpMethod.Get => detail,
                (_, "/api/discussions/threads") => detail,
                _ when path.EndsWith("/messages", StringComparison.Ordinal) => detail.Messages[0],
                _ => summary
            };
            return Task.FromResult(Reply(body));
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var api = new ContextHubApiClient(http);
        var token = CancellationToken.None;

        await api.GetDiscussionThreadsAsync(new(ProjectId: "Project/A"), account, token);
        await api.GetDiscussionThreadAsync(threadId, "Project/A", account, token);
        await api.CreateDiscussionThreadAsync(new("Project/A", "Project/A", "Thread A", ["Project/B"], "Initial"), account, token);
        await api.CreateDiscussionMessageAsync(new(threadId, "Project/A", "Reply"), account, token);
        await api.AdvanceDiscussionThreadReadCursorAsync(threadId, "Project/A", detail.Messages[0].Id, account, token);
        await api.CloseDiscussionThreadAsync(threadId, account, token);
        await api.SetDiscussionThreadArchivedAsync(threadId, true, account, token);
        await api.SetDiscussionThreadArchivedAsync(threadId, false, account, token);

        var threadPath = $"/api/discussions/threads/{threadId:D}";
        Assert.Equal(new[]
        {
            (HttpMethod.Get, "/api/discussions/threads"), (HttpMethod.Get, threadPath), (HttpMethod.Post, "/api/discussions/threads"),
            (HttpMethod.Post, $"{threadPath}/messages"), (HttpMethod.Post, $"{threadPath}/read"), (HttpMethod.Post, $"{threadPath}/close"),
            (HttpMethod.Post, $"{threadPath}/archive"), (HttpMethod.Post, $"{threadPath}/restore")
        }, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Switching_members_cancels_previous_detail_and_hides_previous_account_content(bool sameTenant)
    {
        var auth = new TestAuthentication();
        var firstAccount = auth.Account;
        var secondUser = TestAuthentication.NewMember(sameTenant ? firstAccount.TenantId : null);
        var secondAccount = DashboardExportAccount.Require(secondUser);
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var firstStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResult = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResult = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new TestHandler((request, token) =>
        {
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account));
            Assert.True(account == firstAccount || account == secondAccount);
            var first = account == firstAccount;
            var project = first ? "FirstProject" : "SecondProject";
            var id = first ? firstId : secondId;
            var summary = Summary(id, project, first ? "First private summary" : "Second authorized summary");
            var path = request.RequestUri!.AbsolutePath;
            if (path.TrimEnd('/') == "/api/projects/information")
                return Task.FromResult(Reply(new[] { new ProjectInformationListItem(new(Guid.NewGuid(), project, project, string.Empty, DateTimeOffset.UnixEpoch), 1) }));

            if (path == "/api/discussions/threads")
            {
                Assert.Contains($"projectId={project}", request.RequestUri.Query, StringComparison.Ordinal);
                return Task.FromResult(Reply(new[] { summary }));
            }

            Assert.Equal($"/api/discussions/threads/{id:D}", path);
            if (first)
            {
                firstStarted.TrySetResult(token);
                return firstResult.Task;
            }
            secondStarted.TrySetResult();
            return secondResult.Task;
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var js = new NoJavaScript(secondId);
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(auth)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<IJSRuntime>(js)
            .BuildServiceProvider();
        await using var renderer = new DiscussionTextRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var mount = renderer.MountAsync();
        var timeout = TimeSpan.FromSeconds(5);
        if (await Task.WhenAny(firstStarted.Task, mount).WaitAsync(timeout) == mount && !firstStarted.Task.IsCompleted)
        {
            await mount;
            Assert.Fail($"The discussion detail request did not start. {await renderer.ReadTextAsync()}");
        }
        var previousToken = await firstStarted.Task.WaitAsync(timeout);

        await renderer.Dispatcher.InvokeAsync(() => auth.SwitchTo(secondUser));
        await secondStarted.Task.WaitAsync(timeout);
        Assert.True(previousToken.IsCancellationRequested);
        Assert.DoesNotContain("First private summary", await renderer.ReadTextAsync(), StringComparison.Ordinal);

        secondResult.SetResult(Reply(Detail(secondId, "SecondProject", "Second authorized detail")));
        firstResult.SetResult(Reply(Detail(firstId, "FirstProject", "First private detail")));
        await mount.WaitAsync(timeout);
        await js.SecondThreadRendered.Task.WaitAsync(timeout);

        var text = await renderer.ReadTextAsync();
        Assert.DoesNotContain("First private", text, StringComparison.Ordinal);
        Assert.Contains("Second authorized detail", text, StringComparison.Ordinal);
    }

    private static DiscussionThreadResult Summary(Guid id, string project, string title)
        => new(id, project, title, "Open", [project], 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static DiscussionThreadDetailResult Detail(Guid id, string project, string title)
        => new(id, project, title, "Open", [project], [new(Guid.NewGuid(), project, "Message", DateTimeOffset.UnixEpoch)],
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, project);

    private static HttpResponseMessage Reply(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

    private sealed class TestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class TestAuthentication : AuthenticationStateProvider
    {
        private AuthenticationState _state = new(NewMember());
        public DashboardExportAccount Account => DashboardExportAccount.Require(_state.User);
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(_state);

        public void SwitchTo(ClaimsPrincipal user)
        {
            _state = new(user);
            NotifyAuthenticationStateChanged(Task.FromResult(_state));
        }

        public static ClaimsPrincipal NewMember(Guid? tenantId = null) => new(new ClaimsIdentity([
            new(ClaimTypes.Name, "member"), new(ClaimTypes.Role, "Member"),
            new("contexthub:tenant_id", (tenantId ?? Guid.NewGuid()).ToString("D")), new("contexthub:user_id", Guid.NewGuid().ToString("D"))
        ], "test"));
    }

    private sealed class NoJavaScript(Guid secondThreadId) : IJSRuntime
    {
        public TaskCompletionSource SecondThreadRendered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "contextHubDiscussions.scrollToFirstUnreadOrLatest" && Equals(args?.FirstOrDefault(), secondThreadId.ToString("D")))
                SecondThreadRendered.TrySetResult();
            return ValueTask.FromResult(default(TValue)!);
        }
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/discussions");
    }

#pragma warning disable BL0006
    private sealed class DiscussionTextRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : Renderer(services, loggerFactory)
    {
        private int _root;
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task MountAsync() => Dispatcher.InvokeAsync(() =>
        {
            _root = AssignRootComponentId(InstantiateComponent(typeof(Discussions)));
            return RenderRootComponentAsync(_root, ParameterView.Empty);
        });

        public Task<string> ReadTextAsync() => Dispatcher.InvokeAsync(() =>
        {
            var parts = new List<string>();
            var visited = new HashSet<int>();
            Visit(_root);
            return string.Join(' ', parts);

            void Visit(int componentId)
            {
                if (!visited.Add(componentId)) return;
                var frames = GetCurrentRenderTreeFrames(componentId);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType == RenderTreeFrameType.Text) parts.Add(frame.TextContent);
                    else if (frame.FrameType == RenderTreeFrameType.Markup) parts.Add(frame.MarkupContent);
                    else if (frame.FrameType == RenderTreeFrameType.Component && frame.Component is not null) Visit(frame.ComponentId);
                }
            }
        });

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        protected override void HandleException(Exception exception) => throw new InvalidOperationException("Discussion rendering failed.", exception);
    }
#pragma warning restore BL0006
}
