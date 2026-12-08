using System.Net;
using System.Reflection;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class ManagedFileCanonicalTagAssignmentPanelTests
{
    [Fact]
    public async Task Native_form_requires_selection_and_retries_the_exact_request_after_remount()
    {
        await using var fixture = new Fixture();
        var source = Source();
        fixture.Read = _ => Task.FromResult<ManagedFileCanonicalTagCandidatesResult?>(Candidates(source, fixture.Tag));
        fixture.Assign = request => fixture.Requests.Count == 1
            ? Task.FromException<ManagedFileCanonicalTagAssignmentReceipt>(
                new HttpRequestException("Synthetic outcome unknown", null, HttpStatusCode.ServiceUnavailable))
            : Task.FromResult(Receipt(request));

        await fixture.MountAsync(source);
        await fixture.SubmitAsync("get");
        var select = fixture.Renderer.Elements().Single(element => element.Tag == "select");
        select.Attributes.Should().ContainKey("required");
        select.Attribute("name").Should().Be("definitionId");
        fixture.Renderer.Elements().Should().Contain(element =>
            element.Tag == "label" && object.Equals(element.Attribute("for"), select.Attribute("id")));
        select.Text.Should().Contain("請選擇標籤");
        fixture.Renderer.Elements().Should().Contain(element =>
            element.Tag == "button" && element.Text.Trim() == "指派標籤" && object.Equals(element.Attribute("type"), "submit"));
        fixture.Form("post").Attribute("action").Should().Be($"/api/files/{source.FileId:D}/canonical-tags");

        await fixture.Renderer.DispatchAsync(select, "onchange", new ChangeEventArgs { Value = fixture.Tag.DefinitionId.ToString("D") });
        fixture.Requests.Should().BeEmpty("choosing a tag must not submit the form");
        await fixture.SubmitAsync("post");
        var original = fixture.Requests.Should().ContainSingle().Which;
        original.Should().Be(new ManagedFileCanonicalTagAssignmentRequest(
            source.FileId, source.ProjectId, source.FileVersionId, source.ClassificationRevision,
            fixture.Tag.DefinitionId, fixture.Tag.DefinitionRevision, original.RequestId));
        Guid.TryParse(original.RequestId, out _).Should().BeTrue();
        fixture.Status.Should().Contain("可用原請求重試");
        fixture.Refreshes.Should().BeEmpty();

        await fixture.Renderer.RemoveAsync();
        await fixture.MountAsync(source with { FileVersionId = Guid.NewGuid(), ClassificationRevision = 4 });
        fixture.Status.Should().Contain("可用原請求重試");
        fixture.Form("post").Text.Should().Contain("重試原指派");
        await fixture.SubmitAsync("post");

        fixture.Requests.Should().Equal(original, original);
        fixture.Refreshes.Should().Equal(original);
        fixture.Recovery.Should().BeEmpty();
        fixture.Status.Should().Contain("並刷新目前標籤");
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task Candidate_paging_preserves_the_last_verified_page_only_after_transient_failure(
        HttpStatusCode failureStatus, bool canRetry)
    {
        await using var fixture = new Fixture();
        var source = Source();
        var nextTag = new ManagedFileCanonicalTagCandidate(Guid.NewGuid(), "Planning", 3);
        fixture.Read = _ =>
        {
            var offset = fixture.ReadOffsets.Last();
            if (fixture.ReadOffsets.Count == 3)
                throw new HttpRequestException("Synthetic page failure", null, failureStatus);

            var page = Candidates(source, offset == 50 ? nextTag : fixture.Tag);
            return Task.FromResult<ManagedFileCanonicalTagCandidatesResult?>(page with { Offset = offset, HasMore = offset < 50 });
        };

        await fixture.MountAsync(source);
        await fixture.SubmitAsync("get");
        await fixture.PageForwardAsync();
        var select = fixture.Renderer.Elements().Single(element => element.Tag == "select");
        await fixture.Renderer.DispatchAsync(select, "onchange",
            new ChangeEventArgs { Value = fixture.Tag.DefinitionId.ToString("D") });
        await fixture.PageForwardAsync();

        fixture.Status.Should().Contain("請重試");
        fixture.ReadOffsets.Should().Equal(0, 25, 50);
        if (canRetry)
        {
            fixture.Renderer.Elements().Single(element => element.Tag == "select").Text.Should().Contain(fixture.Tag.Name);
            await fixture.SubmitAsync("post");
            await fixture.PageForwardAsync();
            fixture.ReadOffsets.Should().Equal(0, 25, 50, 50);
            fixture.Renderer.Elements().Single(element => element.Tag == "select").Text.Should().Contain(nextTag.Name);
        }
        else
        {
            fixture.Renderer.Elements().Should().NotContain(element => element.Tag == "select");
            fixture.Renderer.Elements().Should().NotContain(element => element.Tag == "nav");
        }
        fixture.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Candidate_response_is_ignored_after_account_or_file_selection_changes(bool accountChanged)
    {
        await using var fixture = new Fixture();
        var source = Source();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<ManagedFileCanonicalTagCandidatesResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Read = _ =>
        {
            requestStarted.TrySetResult();
            return response.Task;
        };

        await fixture.MountAsync(source);
        var lookup = fixture.SubmitAsync("get");
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Renderer.Dispatcher.InvokeAsync(() =>
        {
            if (accountChanged)
                fixture.Authentication.ChangeAccount(notify: false);
            else
                fixture.CurrentSource = false;
        });
        response.SetResult(Candidates(source, fixture.Tag));
        await lookup.WaitAsync(TimeSpan.FromSeconds(10));

        fixture.Renderer.Elements().Should().NotContain(element =>
            element.Tag == "select" || element.Tag == "form" && object.Equals(element.Attribute("method"), "post"));
        fixture.Requests.Should().BeEmpty();
        fixture.Recovery.Should().BeEmpty();
        if (accountChanged)
            fixture.Status.Should().Contain("無法確認目前帳號");
    }

    [Fact]
    public async Task Receipt_arriving_after_account_change_preserves_the_original_recovery_without_refreshing()
    {
        await using var fixture = new Fixture();
        var source = Source();
        fixture.Read = _ => Task.FromResult<ManagedFileCanonicalTagCandidatesResult?>(Candidates(source, fixture.Tag));
        var startingAccount = fixture.Authentication.Account;
        var requestStarted = new TaskCompletionSource<ManagedFileCanonicalTagAssignmentRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<ManagedFileCanonicalTagAssignmentReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Assign = request =>
        {
            requestStarted.TrySetResult(request);
            return response.Task;
        };

        await fixture.MountAsync(source);
        await fixture.SubmitAsync("get");
        var select = fixture.Renderer.Elements().Single(element => element.Tag == "select");
        await fixture.Renderer.DispatchAsync(select, "onchange", new ChangeEventArgs { Value = fixture.Tag.DefinitionId.ToString("D") });
        var submission = fixture.SubmitAsync("post");
        var original = await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount(notify: false));
        response.SetResult(Receipt(original));
        await submission.WaitAsync(TimeSpan.FromSeconds(10));

        fixture.Status.Should().Contain("無法確認目前帳號");
        fixture.Refreshes.Should().BeEmpty();
        fixture.Recovery.Should().ContainSingle().Which.Should().Be(
            KeyValuePair.Create(startingAccount, original));
        await fixture.Renderer.RemoveAsync();
        await fixture.MountAsync(source);
        fixture.Renderer.Elements().Should().NotContain(element =>
            element.Tag == "form" && object.Equals(element.Attribute("method"), "post"));
    }

    private static ManagedFileInventoryResult Source()
        => new(Guid.NewGuid(), Guid.NewGuid(), "Synthetic.txt", "fixture", FileAssetState.Active, 2,
            FileVersionLifecycle.Ready, FileClassification.Normal, 3, false, null, 0, null, 0, DateTimeOffset.UnixEpoch);

    private static ManagedFileCanonicalTagCandidatesResult Candidates(ManagedFileInventoryResult source, ManagedFileCanonicalTagCandidate tag)
        => new(source.FileId, source.ProjectId, source.FileVersionId, source.ClassificationRevision, 0, false, [tag]);

    private static ManagedFileCanonicalTagAssignmentReceipt Receipt(ManagedFileCanonicalTagAssignmentRequest request)
        => new(Guid.NewGuid(), request.FileId, request.ProjectId, request.FileVersionId,
            request.ExpectedClassificationRevision, request.DefinitionId, Guid.NewGuid(), request.RequestId,
            request.ExpectedDefinitionRevision, request.ExpectedDefinitionRevision + 1, DateTimeOffset.UnixEpoch);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public WorkItemEditorTestRenderer Renderer { get; }
        public SkillCanonicalTagPanelTests.TagAuthenticationState Authentication { get; } = new();
        public ManagedFileCanonicalTagCandidate Tag { get; } = new(Guid.NewGuid(), "Archive", 4);
        public bool CurrentSource { get; set; } = true;
        public Func<DashboardExportAccount, Task<ManagedFileCanonicalTagCandidatesResult?>> Read { get; set; }
            = _ => throw new InvalidOperationException("Unexpected candidate fetch.");
        public Func<ManagedFileCanonicalTagAssignmentRequest, Task<ManagedFileCanonicalTagAssignmentReceipt>> Assign { get; set; }
            = _ => throw new InvalidOperationException("Unexpected assignment.");
        public Dictionary<DashboardExportAccount, ManagedFileCanonicalTagAssignmentRequest> Recovery { get; } = [];
        public List<int> ReadOffsets { get; } = [];
        public List<ManagedFileCanonicalTagAssignmentRequest> Requests { get; } = [];
        public List<ManagedFileCanonicalTagAssignmentRequest> Refreshes { get; } = [];

        public Fixture()
        {
            var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
            {
                nameof(IContextHubApiClient.GetManagedFileCanonicalTagCandidatesAsync) => ReadPage(
                    (int)args[4]!, (DashboardExportAccount)args[5]!),
                nameof(IContextHubApiClient.AssignManagedFileCanonicalTagAsync) => Save((ManagedFileCanonicalTagAssignmentRequest)args[0]!),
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

        public Task PageForwardAsync() => Renderer.DispatchAsync(Renderer.Elements().Single(element =>
            element.Tag == "button" && element.Text.Trim() == "下一頁候選"), "onclick", EventArgs.Empty);

        public Task MountAsync(ManagedFileInventoryResult source) => Renderer.MountAsync<ManagedFileCanonicalTagAssignmentPanel>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(ManagedFileCanonicalTagAssignmentPanel.Source)] = source,
                [nameof(ManagedFileCanonicalTagAssignmentPanel.ProjectId)] = source.ProjectId,
                [nameof(ManagedFileCanonicalTagAssignmentPanel.IsCurrentSource)] = (Func<bool>)(() => CurrentSource),
                [nameof(ManagedFileCanonicalTagAssignmentPanel.FindRecovery)] =
                    (Func<DashboardExportAccount, ManagedFileCanonicalTagAssignmentRequest?>)(account => Recovery.GetValueOrDefault(account)),
                [nameof(ManagedFileCanonicalTagAssignmentPanel.UpdateRecovery)] =
                    (Action<DashboardExportAccount, ManagedFileCanonicalTagAssignmentRequest, bool>)UpdateRecovery,
                [nameof(ManagedFileCanonicalTagAssignmentPanel.RefreshBoundTags)] =
                    (Func<DashboardExportAccount, ManagedFileCanonicalTagAssignmentRequest, Task<bool>>)Refresh
            }));

        private Task<ManagedFileCanonicalTagCandidatesResult?> ReadPage(int offset, DashboardExportAccount account)
        {
            ReadOffsets.Add(offset);
            return Read(account);
        }

        private Task<ManagedFileCanonicalTagAssignmentReceipt> Save(ManagedFileCanonicalTagAssignmentRequest request)
        {
            Requests.Add(request);
            return Assign(request);
        }

        private void UpdateRecovery(DashboardExportAccount account, ManagedFileCanonicalTagAssignmentRequest request, bool keep)
        {
            if (keep)
                Recovery[account] = request;
            else
                Recovery.Remove(account);
        }

        private Task<bool> Refresh(DashboardExportAccount account, ManagedFileCanonicalTagAssignmentRequest request)
        {
            account.Should().Be(Authentication.Account);
            Refreshes.Add(request);
            return Task.FromResult(true);
        }

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeRendererAsync();
            _services.Dispose();
        }
    }
}
