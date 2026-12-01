using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class CanonicalTagMergePreviewTests
{
    private static readonly Guid SourceId = Guid.Parse("b132049f-91a9-4d5f-bc66-05563d34ca95");
    private static readonly Guid TargetId = Guid.Parse("47fb349b-98ed-445c-b381-896fd8126672");

    [Fact]
    public async Task Preview_uses_an_explicit_scoped_get_and_only_renders_counts()
    {
        (HttpMethod Method, string Url)? sent = null;
        using var handler = new PreviewHandler((request, _) =>
        {
            sent = (request.Method, request.RequestUri!.OriginalString);
            return Task.FromResult(Reply());
        });
        using var http = CreateHttp(handler);
        using var services = CreateServices(http);
        await using var renderer = CreateRenderer(services);
        await renderer.MountAsync<CanonicalTagMergePreviewPanel>(Project("Team/One"));

        sent.Should().BeNull();
        await FillAsync(renderer, SourceId, TargetId);
        await SubmitAsync(renderer);

        sent.Should().Be((HttpMethod.Get, $"https://context-hub.example.test/api/canonical-tags/Team%2FOne/merge-preview?sourceId={SourceId:D}&targetId={TargetId:D}"));
        renderer.Elements().Where(element => element.Tag == "dd").Select(element => element.Text).Should().Equal("17", "3");
        renderer.Elements().Should().NotContain(element => element.Text.Contains("fixture-resource-reference", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Project_change_clears_inputs_and_discards_a_late_preview()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new PreviewHandler((_, cancellationToken) =>
        {
            started.SetResult(cancellationToken);
            return reply.Task;
        });
        using var http = CreateHttp(handler);
        using var services = CreateServices(http);
        await using var renderer = CreateRenderer(services);
        await renderer.MountAsync<CanonicalTagMergePreviewPanel>(Project("first"));
        await FillAsync(renderer, SourceId, TargetId);

        var pending = SubmitAsync(renderer);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.UpdateAsync(Project("second"));
        token.IsCancellationRequested.Should().BeTrue();
        reply.SetResult(Reply());
        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        renderer.Elements().Where(element => element.Tag == "input").Should().OnlyContain(element =>
            string.IsNullOrEmpty(element.Attribute("value") as string));
        renderer.Elements().Should().NotContain(element => element.Tag == "dd");
    }

    [Fact]
    public async Task Invalid_pair_and_permission_denial_leave_no_preview()
    {
        var calls = 0;
        using var handler = new PreviewHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("internal-only") });
        });
        using var http = CreateHttp(handler);
        using var services = CreateServices(http);
        await using var renderer = CreateRenderer(services);
        await renderer.MountAsync<CanonicalTagMergePreviewPanel>(Project("p"));

        renderer.Elements().Where(element => element.Tag == "input").Should().OnlyContain(element =>
            Equals(element.Attribute("aria-invalid"), "false") && element.Attribute("aria-describedby") == null);
        await FillAsync(renderer, SourceId, SourceId);
        await SubmitAsync(renderer);
        calls.Should().Be(0);
        var error = renderer.Elements().Single(element => Equals(element.Attribute("role"), "status"));
        error.Text.Should().Contain("不同");
        var target = renderer.Elements().Single(element => Equals(element.Attribute("name"), "targetId"));
        target.Attribute("aria-invalid").Should().Be("true");
        target.Attribute("aria-describedby").Should().Be(error.Attribute("id"));

        await FillAsync(renderer, SourceId, TargetId);
        renderer.Elements().Where(element => element.Tag == "input").Should().OnlyContain(element =>
            Equals(element.Attribute("aria-invalid"), "false") && element.Attribute("aria-describedby") == null);
        await SubmitAsync(renderer);
        calls.Should().Be(1);
        var status = renderer.Elements().Single(element => Equals(element.Attribute("role"), "status")).Text;
        status.Should().Contain("存取權限").And.NotContain("internal-only");
        renderer.Elements().Should().NotContain(element => element.Tag == "dd");
    }

    private static Task SubmitAsync(WorkItemEditorTestRenderer renderer)
        => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "form"), "onsubmit", EventArgs.Empty);

    private static async Task FillAsync(WorkItemEditorTestRenderer renderer, Guid sourceId, Guid targetId)
    {
        await renderer.DispatchAsync(renderer.Elements().First(element => element.Tag == "input"), "oninput", new ChangeEventArgs { Value = sourceId.ToString("D") });
        await renderer.DispatchAsync(renderer.Elements().Last(element => element.Tag == "input"), "oninput", new ChangeEventArgs { Value = targetId.ToString("D") });
    }

    private static ParameterView Project(string projectId)
        => ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(CanonicalTagMergePreviewPanel.ProjectId)] = projectId });

    private static HttpClient CreateHttp(HttpMessageHandler handler)
        => new(handler) { BaseAddress = new Uri("https://context-hub.example.test") };

    private static ServiceProvider CreateServices(HttpClient http)
        => new ServiceCollection().AddLogging().AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http)).BuildServiceProvider();

    private static WorkItemEditorTestRenderer CreateRenderer(ServiceProvider services)
        => new(services, services.GetRequiredService<ILoggerFactory>());

    private static HttpResponseMessage Reply() => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new CanonicalTagMergePreview(SourceId, TargetId, 17, 3, ["fixture-resource-reference"]))
    };

    private sealed class PreviewHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
