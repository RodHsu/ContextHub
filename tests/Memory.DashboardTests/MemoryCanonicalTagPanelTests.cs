using System.Net;
using System.Reflection;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class MemoryCanonicalTagPanelTests
{
    [Theory]
    [InlineData(MemoryCanonicalTagTargetKind.Project)]
    [InlineData(MemoryCanonicalTagTargetKind.Knowledge)]
    public async Task Selection_posts_only_on_submit_and_recovers_the_exact_intent_after_remount(MemoryCanonicalTagTargetKind kind)
    {
        await using var fixture = new Fixture(kind);
        fixture.Assign = request => fixture.Requests.Count == 1
            ? Task.FromException<MemoryCanonicalTagAssignmentReceipt>(
                new HttpRequestException("Unknown result", null, HttpStatusCode.ServiceUnavailable))
            : Task.FromResult(fixture.Receipt(request));
        fixture.Read = () => fixture.Page();

        await fixture.MountAsync();
        await fixture.SubmitAsync("get");
        var select = fixture.Renderer.Elements().Single(element => element.Tag == "select");
        select.Attributes.Should().ContainKey("required");
        select.Attribute("name").Should().Be("definitionId");
        fixture.Renderer.Elements().Should().Contain(element =>
            element.Tag == "label" && object.Equals(element.Attribute("for"), select.Attribute("id")));
        await fixture.SelectAsync(select);
        fixture.Requests.Should().BeEmpty();
        await fixture.SubmitAsync("post");
        var original = fixture.Requests.Should().ContainSingle().Which;
        original.ExpectedTargetVersion.Should().Be(7);
        fixture.Status.Should().Contain("原請求重試");

        await fixture.Renderer.RemoveAsync();
        fixture.CurrentVersion = 8;
        if (kind == MemoryCanonicalTagTargetKind.Knowledge)
            fixture.Source = fixture.Source with { KnownVersion = 8 };
        fixture.Read = () => fixture.Page(fixture.Requests.Count > 1);
        await fixture.MountAsync();
        fixture.Form("post").Text.Should().Contain("重試原指派");
        await fixture.SubmitAsync("post");

        fixture.Requests.Should().Equal(original, original);
        fixture.Recovery.Find(fixture.Authentication.Account, fixture.Source).Should().BeNull();
        fixture.Status.Should().Contain("已確認指派並更新標籤");
        fixture.Renderer.Elements().Should().Contain(element => element.Tag == "li" && element.Text == fixture.Tag.Name);
    }

    [Fact]
    public async Task Project_candidates_from_a_different_row_or_version_do_not_enable_assignment()
    {
        await using var fixture = new Fixture(MemoryCanonicalTagTargetKind.Project);
        fixture.Candidates = () => fixture.CandidatePage() with { TargetVersion = 8 };
        await fixture.MountAsync();
        await fixture.SubmitAsync("get");
        fixture.Renderer.Elements().Should().NotContain(element => element.Tag == "select");
        fixture.Candidates = () => fixture.CandidatePage() with { TargetId = Guid.NewGuid() };
        await fixture.SubmitAsync("get");
        fixture.Renderer.Elements().Should().NotContain(element => element.Tag == "select");
        fixture.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Uncertain_receipt_after_account_change_remains_recoverable_only_by_the_original_account()
    {
        await using var fixture = new Fixture(MemoryCanonicalTagTargetKind.Knowledge);
        var pending = new TaskCompletionSource<MemoryCanonicalTagAssignmentReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<MemoryCanonicalTagAssignmentRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalAccount = fixture.Authentication.Account;
        fixture.Assign = request =>
        {
            started.SetResult(request);
            return pending.Task;
        };

        await fixture.MountAsync();
        await fixture.SubmitAsync("get");
        await fixture.SelectAsync(fixture.Renderer.Elements().Single(element => element.Tag == "select"));
        var submission = fixture.SubmitAsync("post");
        var original = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount(notify: false));
        pending.SetResult(fixture.Receipt(original));
        await submission.WaitAsync(TimeSpan.FromSeconds(10));

        fixture.Status.Should().Contain("無法確認目前帳號");
        fixture.BindingReads.Should().Be(1);
        fixture.Recovery.Find(originalAccount, fixture.Source).Should().Be(original);
        fixture.Recovery.Find(fixture.Authentication.Account, fixture.Source).Should().BeNull();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public WorkItemEditorTestRenderer Renderer { get; }
        public SkillCanonicalTagPanelTests.TagAuthenticationState Authentication { get; } = new();
        public MemoryCanonicalTagRecovery Recovery { get; } = new();
        public MemoryCanonicalTagCandidate Tag { get; } = new(Guid.NewGuid(), "Archive", 4);
        public List<MemoryCanonicalTagAssignmentRequest> Requests { get; } = [];
        public MemoryCanonicalTagSource Source { get; set; }
        public int CurrentVersion { get; set; } = 7;
        public int BindingReads { get; private set; }
        public Func<MemoryCanonicalTagBindingsResult> Read { get; set; }
        public Func<MemoryCanonicalTagCandidatesResult> Candidates { get; set; }
        public Func<MemoryCanonicalTagAssignmentRequest, Task<MemoryCanonicalTagAssignmentReceipt>> Assign { get; set; }
            = _ => throw new InvalidOperationException("Unexpected assignment.");

        public Fixture(MemoryCanonicalTagTargetKind kind)
        {
            Source = new(kind, "fixture", Guid.NewGuid(), kind == MemoryCanonicalTagTargetKind.Knowledge ? 7 : null);
            Read = () => Page();
            Candidates = CandidatePage;
            var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
            {
                nameof(IContextHubApiClient.GetMemoryCanonicalTagBindingsAsync) => Bindings(),
                nameof(IContextHubApiClient.GetMemoryCanonicalTagCandidatesAsync) => Task.FromResult<MemoryCanonicalTagCandidatesResult?>(Candidates()),
                nameof(IContextHubApiClient.AssignMemoryCanonicalTagAsync) => Save((MemoryCanonicalTagTargetKind)args[0]!,
                    (MemoryCanonicalTagAssignmentRequest)args[1]!),
                _ => throw new InvalidOperationException(method)
            };
            _services = new ServiceCollection().AddLogging().AddSingleton(api)
                .AddSingleton<AuthenticationStateProvider>(Authentication).BuildServiceProvider();
            Renderer = new WorkItemEditorTestRenderer(_services, _services.GetRequiredService<ILoggerFactory>());
        }

        public string Status => Renderer.Elements().Single(element => element.Tag == "p" &&
            object.Equals(element.Attribute("role"), "status")).Text;

        public WorkItemEditorElement Form(string method) => Renderer.Elements().Single(element =>
            element.Tag == "form" && object.Equals(element.Attribute("method"), method));

        public Task SubmitAsync(string method) => Renderer.DispatchAsync(Form(method), "onsubmit", EventArgs.Empty);

        public Task SelectAsync(WorkItemEditorElement select)
            => Renderer.DispatchAsync(select, "onchange", new ChangeEventArgs { Value = Tag.DefinitionId.ToString("D") });

        public Task MountAsync() => Renderer.MountAsync<MemoryCanonicalTagPanel>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(MemoryCanonicalTagPanel.Source)] = Source,
            [nameof(MemoryCanonicalTagPanel.IsCurrentSource)] = (Func<bool>)(() => true),
            [nameof(MemoryCanonicalTagPanel.Recovery)] = Recovery
        }));

        public MemoryCanonicalTagBindingsResult Page(bool assigned = false)
            => new(Source.TargetId, Source.ProjectId, CurrentVersion, 0, false,
                assigned ? [new(Guid.NewGuid(), Tag.DefinitionId, Tag.Name, Tag.DefinitionRevision + 1)] : []);

        public MemoryCanonicalTagCandidatesResult CandidatePage()
            => new(Source.TargetId, Source.ProjectId, CurrentVersion, 0, false, [Tag]);

        public MemoryCanonicalTagAssignmentReceipt Receipt(MemoryCanonicalTagAssignmentRequest request)
            => new(Guid.NewGuid(), request.TargetId, request.ProjectId, request.ExpectedTargetVersion, request.DefinitionId,
                Guid.NewGuid(), request.RequestId, request.ExpectedDefinitionRevision, request.ExpectedDefinitionRevision + 1, DateTimeOffset.UnixEpoch);

        private Task<MemoryCanonicalTagBindingsResult?> Bindings()
        {
            BindingReads++;
            return Task.FromResult<MemoryCanonicalTagBindingsResult?>(Read());
        }

        private Task<MemoryCanonicalTagAssignmentReceipt> Save(MemoryCanonicalTagTargetKind kind, MemoryCanonicalTagAssignmentRequest request)
        {
            kind.Should().Be(Source.Kind);
            Requests.Add(request);
            return Assign(request);
        }

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeRendererAsync();
            _services.Dispose();
        }
    }
}
