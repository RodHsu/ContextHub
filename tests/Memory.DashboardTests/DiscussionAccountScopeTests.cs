using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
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

    [Fact]
    public async Task Late_unavailable_detail_does_not_replace_a_newer_selection()
    {
        var auth = new TestAuthentication();
        var initialId = Guid.NewGuid();
        var delayedId = Guid.NewGuid();
        var currentId = Guid.NewGuid();
        const string project = "SelectionProject";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new TestHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath.TrimEnd('/');
            if (path == "/api/projects/information")
                return Task.FromResult(Reply(new[] { new ProjectInformationListItem(new(Guid.NewGuid(), project, project, string.Empty, DateTimeOffset.UnixEpoch), 1) }));
            if (path == "/api/discussions/threads")
                return Task.FromResult(Reply(new[] { Summary(initialId, project, "Initial row"), Summary(delayedId, project, "Delayed row"), Summary(currentId, project, "Current row") }));
            if (path == $"/api/discussions/threads/{delayedId:D}")
            {
                started.TrySetResult();
                return pending.Task;
            }
            var current = path == $"/api/discussions/threads/{currentId:D}";
            return Task.FromResult(Reply(Detail(current ? currentId : initialId, project, current ? "Current detail" : "Initial detail")));
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(auth)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<IJSRuntime>(new NoJavaScript(currentId))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Discussions>();

        var reading = renderer.DispatchAsync(Row("Delayed row"), "onclick", new MouseEventArgs());
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await renderer.DispatchAsync(Row("Current row"), "onclick", new MouseEventArgs());
            pending.SetResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            await reading.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(renderer.Elements(), element => element.Tag == "h2" && element.Text.Contains("Current detail", StringComparison.Ordinal));
            Assert.DoesNotContain(renderer.Elements(), element => element.Attribute("role")?.ToString() == "alert");
        }
        finally
        {
            pending.TrySetCanceled();
            await reading;
        }

        WorkItemEditorElement Row(string text)
            => renderer.Elements().Single(element => element.Tag == "button" &&
                element.Attribute("aria-label")?.ToString()?.StartsWith(text, StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_batch_respects_a_changed_archive_filter_and_current_read_denials(bool changeArchiveFilter)
    {
        var auth = new TestAuthentication();
        const string project = "BatchProject";
        var oldRows = Enumerable.Range(1, 100).Select(index => Summary(Guid.NewGuid(), project, $"Original batch {index}")).ToArray();
        var newRow = Summary(Guid.NewGuid(), project, "Updated archive scope");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new TestHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath.TrimEnd('/');
            if (path == "/api/projects/information")
                return Task.FromResult(Reply(new[] { new ProjectInformationListItem(new(Guid.NewGuid(), project, project, string.Empty, DateTimeOffset.UnixEpoch), 1) }));
            if (path != "/api/discussions/threads")
            {
                var row = path.EndsWith(newRow.Id.ToString("D"), StringComparison.Ordinal) ? newRow : oldRows[0];
                return Task.FromResult(Reply(Detail(row.Id, project, row.Title)));
            }
            var query = request.RequestUri.Query;
            if (query.Contains("offset=100", StringComparison.Ordinal))
            {
                Assert.Contains("includeArchived=False", query, StringComparison.OrdinalIgnoreCase);
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(Reply(query.Contains("includeArchived=True", StringComparison.OrdinalIgnoreCase) ? new[] { newRow } : oldRows));
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(auth)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<IJSRuntime>(new NoJavaScript(newRow.Id))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Discussions>();

        var loadMore = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "載入更多討論");
        var reading = renderer.DispatchAsync(loadMore, "onclick", new MouseEventArgs());
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (changeArchiveFilter)
            {
                var archived = renderer.Elements().Single(element => element.Tag == "input" && element.Attribute("type")?.ToString() == "checkbox");
                await renderer.DispatchAsync(archived, "onchange", new ChangeEventArgs { Value = true });
            }
            pending.SetResult(new HttpResponseMessage(changeArchiveFilter ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Forbidden));
            await reading.WaitAsync(TimeSpan.FromSeconds(5));
            var elements = renderer.Elements();
            Assert.DoesNotContain(elements, element => element.Text.Contains("Original batch", StringComparison.Ordinal));
            if (changeArchiveFilter)
            {
                Assert.Contains(elements, element => element.Tag == "h2" && element.Text.Contains(newRow.Title, StringComparison.Ordinal));
                Assert.DoesNotContain(elements, element => element.Attribute("role")?.ToString() == "alert");
            }
            else
            {
                Assert.Contains(elements, element => element.Attribute("role")?.ToString() == "alert" &&
                    element.Text.Contains("目前帳號無法以選取的專案讀取討論", StringComparison.Ordinal));
            }
        }
        finally
        {
            pending.TrySetCanceled();
            await reading;
        }
    }

    private static DiscussionThreadResult Summary(Guid id, string project, string title)
        => new(id, project, title, "Open", [project], 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static DiscussionThreadDetailResult Detail(Guid id, string project, string title)
        => new(id, project, title, "Open", [project], [new(Guid.NewGuid(), project, "Message", DateTimeOffset.UnixEpoch)],
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, project);

    private static HttpResponseMessage Reply(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.NotFound, true)]
    public async Task Refresh_removes_cached_discussions_when_authoritative_read_is_denied(HttpStatusCode status, bool failDetail)
    {
        var auth = new TestAuthentication();
        var id = Guid.NewGuid();
        const string project = "ReplyProject";
        const string title = "Private discussion before refusal";
        var reject = false;
        using var handler = new TestHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath.TrimEnd('/');
            if (path == "/api/projects/information")
                return Task.FromResult(Reply(new[] { new ProjectInformationListItem(new(Guid.NewGuid(), project, project, string.Empty, DateTimeOffset.UnixEpoch), 1) }));
            var isDetail = path != "/api/discussions/threads";
            if (reject && isDetail == failDetail) return Task.FromResult(new HttpResponseMessage(status));
            return Task.FromResult(isDetail ? Reply(Detail(id, project, title)) : Reply(new[] { Summary(id, project, title) }));
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(auth)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<IJSRuntime>(new NoJavaScript(id))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Discussions>();
        Assert.Contains(renderer.Elements(), element => element.Text.Contains(title, StringComparison.Ordinal));

        reject = true;
        var refresh = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "重新整理");
        await renderer.DispatchAsync(refresh, "onclick", new MouseEventArgs());

        Assert.DoesNotContain(renderer.Elements(), element => element.Text.Contains(title, StringComparison.Ordinal));
        Assert.Contains(renderer.Elements(), element => Equals(element.Attribute("role"), "alert"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Exact_read_denial_prevents_an_older_list_from_repopulating_the_thread(HttpStatusCode status)
    {
        var auth = new TestAuthentication();
        var id = Guid.NewGuid();
        const string project = "ReplyProject";
        const string title = "Private discussion before denial";
        var delay = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new TestHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath.TrimEnd('/');
            if (path == "/api/projects/information")
                return Task.FromResult(Reply(new[] { new ProjectInformationListItem(new(Guid.NewGuid(), project, project, string.Empty, DateTimeOffset.UnixEpoch), 1) }));
            if (path != "/api/discussions/threads")
                return Task.FromResult(delay ? new HttpResponseMessage(status) : Reply(Detail(id, project, title)));
            if (!delay) return Task.FromResult(Reply(new[] { Summary(id, project, title) }));
            started.TrySetResult();
            return pending.Task;
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(auth)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<IJSRuntime>(new NoJavaScript(id))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Discussions>();

        delay = true;
        var refresh = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "重新整理");
        var reading = renderer.DispatchAsync(refresh, "onclick", new MouseEventArgs());
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var row = renderer.Elements().Single(element => element.Tag == "button" && element.Attribute("aria-label")?.ToString()?.StartsWith(title, StringComparison.Ordinal) == true);
            await renderer.DispatchAsync(row, "onclick", new MouseEventArgs());
            pending.SetResult(Reply(new[] { Summary(id, project, title) }));
            await reading.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain(renderer.Elements(), element => element.Text.Contains(title, StringComparison.Ordinal));
            Assert.False(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "重新整理").Disabled);
        }
        finally
        {
            pending.TrySetCanceled();
            await reading;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reply_blocks_conflicting_controls_and_preserves_draft_only_for_the_original_account(bool switchAccount)
    {
        var auth = new TestAuthentication();
        var account = auth.Account;
        var id = Guid.NewGuid();
        const string project = "ReplyProject";
        const string title = "Private discussion title";
        const string draft = "Private reply draft";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exactReads = 0;
        using var handler = new TestHandler((request, _) =>
        {
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var supplied));
            Assert.Equal(account, supplied);
            var path = request.RequestUri!.AbsolutePath.TrimEnd('/');
            if (path == "/api/projects/information")
                return Task.FromResult(Reply(new[] { new ProjectInformationListItem(new(Guid.NewGuid(), project, project, string.Empty, DateTimeOffset.UnixEpoch), 1) }));
            if (path == "/api/discussions/threads")
                return Task.FromResult(Reply(new[] { Summary(id, project, title) }));
            if (path.EndsWith("/messages", StringComparison.Ordinal) && switchAccount)
                return Task.FromResult(Reply(new DiscussionMessageResult(Guid.NewGuid(), project, draft, DateTimeOffset.UnixEpoch)));
            if (request.Method == HttpMethod.Get && ++exactReads == 1)
                return Task.FromResult(Reply(Detail(id, project, title)));

            started.TrySetResult();
            return pending.Task;
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(auth)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton<IJSRuntime>(new NoJavaScript(id))
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Discussions>();

        WorkItemEditorElement Editor() => renderer.Elements().Single(element => Equals(element.Attribute("aria-label"), "回覆內容"));
        await renderer.DispatchAsync(Editor(), "oninput", new ChangeEventArgs { Value = draft });
        var send = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "送出");
        var reply = renderer.DispatchAsync(send, "onclick", new MouseEventArgs());
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(renderer.Elements().Single(element => Equals(element.Attribute("aria-label"), "搜尋討論")).Disabled);
            Assert.True(renderer.Elements().Single(element => Equals(element.Attribute("aria-label"), "第 1 頁")).Disabled);

            if (switchAccount)
            {
                auth.SwitchTo(TestAuthentication.NewMember(account.TenantId), notify: false);
                pending.SetResult(Reply(Detail(id, project, "Late old response")));
            }
            else
            {
                pending.SetResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }
            await reply.WaitAsync(TimeSpan.FromSeconds(10));

            var elements = renderer.Elements();
            if (switchAccount)
            {
                Assert.DoesNotContain(elements, element => element.Text.Contains(title, StringComparison.Ordinal)
                    || element.Text.Contains(draft, StringComparison.Ordinal) || element.Text.Contains("Late old response", StringComparison.Ordinal));
                Assert.Contains(elements, element => element.Tag == "button" && element.Text.Trim() == "重新確認帳號");
            }
            else
            {
                Assert.Contains(elements, element => element.Text.Contains(title, StringComparison.Ordinal));
                Assert.Contains(elements, element => Equals(element.Attribute("role"), "alert") && element.Text.Contains("無法以選取的專案送出回覆", StringComparison.Ordinal));
                Assert.Equal(draft, Editor().Attribute("value"));
                Assert.Null(Editor().Attribute("readonly"));
            }
        }
        finally
        {
            pending.TrySetCanceled();
            await reply;
        }
    }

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

        public void SwitchTo(ClaimsPrincipal user, bool notify = true)
        {
            _state = new(user);
            if (notify) NotifyAuthenticationStateChanged(Task.FromResult(_state));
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
