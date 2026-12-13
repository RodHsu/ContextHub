using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class MemoryEditDraftStateTests
{
    [Theory]
    [InlineData(5L)]
    [InlineData(null)]
    public async Task Stale_edit_keeps_the_draft_and_requires_explicit_adoption_of_a_fresh_version(long? currentVersion)
    {
        var original = Document();
        var latest = original with { Version = 5, Content = "changed elsewhere" };
        var api = new EditingApi { Document = original };
        var request = 0;
        using var state = new MemoryEditDraftState(api, () => $"intent-{++request}");
        state.Bind("subject", original);
        await state.OpenAsync();
        state.SetDraft(new(Title: "local draft"));
        api.Apply = _ => throw new SafeEditConflictException(SafeEditConflictCodes.StaleReadVersion, currentVersion);
        await state.ApplyAsync();

        state.Draft.Title.Should().Be("local draft");
        state.Base!.Version.Should().Be(4);
        state.ServerVersion.Should().Be(currentVersion);
        state.CanApply.Should().BeFalse();
        api.Commands.Should().ContainSingle().Which.Should().Be(
            new MemoryEditCommand(original.ProjectId, original.Id, 4, "intent-1", new(Title: "local draft")));
        await state.ReloadForComparisonAsync(); // The actual GET still returned the stale version.
        state.Comparison.Should().BeNull();
        state.AdoptComparison();
        await state.ApplyAsync();
        state.ConflictCode.Should().Be(SafeEditConflictCodes.StaleReadVersion);
        state.Base.Should().Be(original);
        state.Draft.Title.Should().Be("local draft");
        api.Commands.Should().ContainSingle();

        api.Document = latest;
        await state.ReloadForComparisonAsync();
        state.Comparison.Should().Be(latest);
        state.CanApply.Should().BeFalse();
        api.Commands.Should().ContainSingle();

        state.AdoptComparison();
        state.Draft.Title.Should().Be("local draft");
        state.Base.Should().Be(latest);
        state.CanApply.Should().BeTrue();
        api.Apply = command => Task.FromResult(Receipt(command));
        await state.ApplyAsync();
        api.Commands[1].Should().Be(new MemoryEditCommand(original.ProjectId, original.Id, 5, "intent-2", new(Title: "local draft")));
        state.LastReceipt!.Version.Should().Be(6);
        state.Base.Should().BeNull("a receipt does not replace a fresh read of the current document");
        state.HasDraft.Should().BeFalse();
    }

    [Fact]
    public async Task Unknown_result_allows_only_the_exact_read_only_recovery_and_rejects_a_foreign_receipt()
    {
        var original = Document();
        var api = new EditingApi
        {
            Document = original,
            Apply = _ => throw new HttpRequestException("fixture response lost")
        };
        using var state = new MemoryEditDraftState(api, () => "the-original-request");
        state.Bind("subject", original);
        await state.OpenAsync();
        state.SetDraft(new(Content: "local draft"));
        await state.ApplyAsync();
        var originalCommand = api.Commands.Single();
        var expected = Receipt(originalCommand);
        state.OutcomeUnknown.Should().BeTrue();
        state.SetDraft(new(Content: "replacement"));
        state.Draft.Content.Should().Be("local draft");
        await state.ApplyAsync();

        await state.RecoverAsync(); // 404/null is still an unknown outcome.
        api.Recover = _ => Task.FromResult<MemoryEditReceipt?>(expected with { PreviousVersion = 3 });
        await state.RecoverAsync();
        state.OutcomeUnknown.Should().BeTrue();
        state.Draft.Content.Should().Be("local draft");
        api.Recover = _ => Task.FromResult<MemoryEditReceipt?>(expected);
        await state.RecoverAsync();

        api.Commands.Should().ContainSingle();
        api.Recoveries.Should().HaveCount(3).And.OnlyContain(request => request ==
            new MemoryEditRecoveryRequest(original.ProjectId, original.Id, originalCommand.RequestId, expected.RequestHash));
        state.LastReceipt.Should().Be(expected);
        state.OutcomeUnknown.Should().BeFalse();
        state.HasDraft.Should().BeFalse();
    }

    [Fact]
    public async Task Same_intent_keeps_its_request_identity_after_a_definite_rejection()
    {
        var original = Document();
        var api = new EditingApi
        {
            Document = original,
            Apply = _ => throw new HttpRequestException("fixture rejected", null, HttpStatusCode.BadRequest)
        };
        var sequence = 0;
        using var state = new MemoryEditDraftState(api, () => $"intent-{++sequence}");
        state.Bind("subject", original);
        await state.OpenAsync();
        state.SetDraft(new(Title: "original draft", Tags: ["new tag"]));
        await state.ApplyAsync();
        state.SetDraft(new(Title: "original draft", Tags: ["new tag"]));
        await state.ApplyAsync();
        state.SetDraft(new(Title: "changed draft", Tags: ["new tag"]));
        await state.ApplyAsync();

        api.Commands.Select(command => command.RequestId).Should().Equal("intent-1", "intent-1", "intent-2");
        api.Commands.Select(MemoryEditContract.Hash).Take(2).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task Changed_selection_rejects_a_late_receipt_and_retains_only_scoped_recovery_metadata()
    {
        var original = Document();
        var other = Document() with { ProjectId = "another-project" };
        var lateResult = new TaskCompletionSource<MemoryEditReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new EditingApi { Document = original, Apply = _ => lateResult.Task };
        using var state = new MemoryEditDraftState(api);
        state.Bind("subject", original);
        await state.OpenAsync();
        state.SetDraft(new(Content: "first selection private draft"));
        var apply = state.ApplyAsync();
        var committed = Receipt(api.Commands.Single());

        state.Bind("subject", other);
        api.Document = other;
        await state.OpenAsync();
        state.SetDraft(new(Title: "other draft"));
        lateResult.SetResult(committed);
        await apply;
        state.Draft.Title.Should().Be("other draft");
        state.LastReceipt.Should().BeNull();
        state.OutcomeUnknown.Should().BeFalse();

        state.Bind("subject", original);
        state.OutcomeUnknown.Should().BeTrue();
        state.HasDraft.Should().BeFalse();
        state.Draft.Content.Should().BeNull();
        api.Recover = _ => Task.FromResult<MemoryEditReceipt?>(committed);
        await state.RecoverAsync();
        api.Recoveries.Should().ContainSingle().Which.ExpectedRequestHash.Should().Be(committed.RequestHash);
        state.LastReceipt.Should().Be(committed);
        state.Bind("different-subject", original);
        state.LastReceipt.Should().BeNull();
        state.OutcomeUnknown.Should().BeFalse();
    }

    [Fact]
    public async Task Read_only_shared_preferences_and_missing_identity_do_not_open_an_edit()
    {
        var document = Document();
        var api = new EditingApi { Document = document };
        using var state = new MemoryEditDraftState(api);
        foreach (var ineligible in new[]
        {
            document with { IsReadOnly = true },
            document with { ProjectId = "shared" },
            document with { MemoryType = MemoryType.Preference },
            document with { Version = 0 }
        })
        {
            state.Bind("subject", ineligible);
            state.IsEditable.Should().BeFalse();
            await state.OpenAsync();
        }
        state.Bind("", document);
        await state.OpenAsync();
        api.ReadCount.Should().Be(0);
    }

    [Fact]
    public async Task Dashboard_http_binding_uses_post_receipt_and_never_accepts_a_read_from_another_project()
    {
        var requested = Document();
        var command = new MemoryEditCommand(requested.ProjectId, requested.Id, 4, "fixture",
            new(Title: "draft"));
        var receipt = Receipt(command);
        var recovery = new MemoryEditRecoveryRequest(command.ProjectId, command.MemoryId, command.RequestId, receipt.RequestHash);
        using var transport = new TestTransport(requested with { ProjectId = "foreign" }, receipt);
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://fixture.example.test") };
        var client = new ContextHubApiClient(http);

        (await client.GetMemoryForEditAsync(requested.ProjectId, requested.Id, default)).Should().BeNull();
        var conflict = () => client.ApplyMemoryEditAsync(command, default);
        (await conflict.Should().ThrowAsync<SafeEditConflictException>()).Which.CurrentRevision.Should().Be(5);
        (await client.RecoverMemoryEditAsync(recovery, default)).Should().Be(receipt);
        transport.Recovery.Should().Be(recovery);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interactive_memory_editor_binds_review_apply_and_exact_recovery_without_ambient_http_context(bool switchAccountDuringRecovery)
    {
        var document = Document();
        var tenant = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var authentication = new EditorAuthentication(tenant, actor);
        using var transport = new BoundEditTransport(document, tenant, actor);
        using var handler = new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://fixture.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<AuthenticationStateProvider>(authentication).BuildServiceProvider();
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var commits = new List<(MemoryEditReceipt Receipt, string SubjectKey, DashboardExportAccount? Account)>();
        try
        {
            RenderFragment editor = builder =>
            {
                builder.OpenComponent<MemoryEditorPanel>(0);
                builder.AddComponentParameter(1, nameof(MemoryEditorPanel.Document), document);
                builder.AddComponentParameter(2, nameof(MemoryEditorPanel.Committed),
                    EventCallback.Factory.Create<(MemoryEditReceipt Receipt, string SubjectKey, DashboardExportAccount? Account)>(this, commits.Add));
                builder.CloseComponent();
            };
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CascadingAuthenticationState.ChildContent)] = editor
            });
            await renderer.MountAsync<CascadingAuthenticationState>(parameters);
            await renderer.ClickAsync("memory-edit-open");
            transport.BoundRequests.Should().Equal(true);
            await renderer.DispatchAsync(renderer.Find("memory-edit-title"), "oninput", new ChangeEventArgs { Value = "bound title" });
            var form = renderer.Elements().Single(element => element.Tag == "form" && element.Events.ContainsKey("onsubmit"));
            await renderer.DispatchAsync(form, "onsubmit", EventArgs.Empty);
            var recovering = renderer.ClickAsync("memory-edit-recover");
            await transport.RecoveryReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (switchAccountDuringRecovery) authentication.Actor = Guid.NewGuid();
            transport.ReleaseRecovery.TrySetResult();
            await recovering;

            transport.BoundRequests.Should().Equal(true, true, true);
            var command = transport.Commands.Should().ContainSingle().Which;
            command.ExpectedVersion.Should().Be(document.Version);
            command.Patch.Title.Should().Be("bound title");
            transport.Recoveries.Should().ContainSingle().Which.Should().Be(new MemoryEditRecoveryRequest(
                document.ProjectId, document.Id, command.RequestId, MemoryEditContract.Hash(command)));
            if (switchAccountDuringRecovery)
            {
                commits.Should().BeEmpty();
                renderer.Find("memory-edit-status").Text.Should().NotContain("已確認編輯回執");
            }
            else
            {
                var commit = commits.Should().ContainSingle().Which;
                commit.Account!.UserId.Should().Be(actor);
                commit.Account.TenantId.Should().Be(tenant);
                commit.Receipt.RequestId.Should().Be(command.RequestId);
                renderer.Find("memory-edit-status").Text.Should().Contain("已確認編輯回執");
            }
        }
        finally
        {
            transport.ReleaseRecovery.TrySetResult();
            await renderer.DisposeRendererAsync();
        }
    }

    [Fact]
    public async Task Interactive_memory_editor_ignores_adoption_of_a_replaced_comparison()
    {
        var original = Document();
        var tenant = Guid.NewGuid();
        var actor = Guid.NewGuid();
        using var transport = new BoundEditTransport(original, tenant, actor)
        {
            Save = _ => new(HttpStatusCode.Conflict)
            {
                Content = JsonContent.Create(new { code = SafeEditConflictCodes.StaleReadVersion, currentVersion = 5 })
            }
        };
        using var handler = new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://fixture.example.test") };
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<AuthenticationStateProvider>(new EditorAuthentication(tenant, actor)).BuildServiceProvider();
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            RenderFragment editor = builder =>
            {
                builder.OpenComponent<MemoryEditorPanel>(0);
                builder.AddComponentParameter(1, nameof(MemoryEditorPanel.Document), original);
                builder.CloseComponent();
            };
            await renderer.MountAsync<CascadingAuthenticationState>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CascadingAuthenticationState.ChildContent)] = editor
            }));
            await renderer.ClickAsync("memory-edit-open");
            await renderer.DispatchAsync(renderer.Find("memory-edit-title"), "oninput", new ChangeEventArgs { Value = "kept draft" });
            await SubmitAsync();
            transport.CurrentDocument = original with { Version = 5, Content = "first comparison" };
            await renderer.ClickAsync("memory-edit-reload");
            var previousAdopt = renderer.Find("memory-edit-adopt").Attribute("onclick");

            transport.CurrentDocument = original with { Version = 6, Content = "second comparison" };
            await renderer.ClickAsync("memory-edit-reload");
            await renderer.Dispatcher.InvokeAsync(() => previousAdopt switch
            {
                EventCallback<MouseEventArgs> typed => typed.InvokeAsync(new()),
                EventCallback callback => callback.InvokeAsync(new MouseEventArgs()),
                MulticastDelegate callback => new EventCallbackWorkItem(callback).InvokeAsync(new MouseEventArgs()),
                _ => throw new InvalidOperationException("Expected a rendered adoption callback.")
            });

            renderer.Find("memory-edit-submit").Disabled.Should().BeTrue();
            renderer.Find("memory-edit-title").Attribute("value").Should().Be("kept draft");
            transport.Commands.Should().ContainSingle().Which.ExpectedVersion.Should().Be(4);

            await renderer.ClickAsync("memory-edit-adopt");
            renderer.Find("memory-edit-submit").Disabled.Should().BeFalse();
            transport.Save = command => new(HttpStatusCode.OK) { Content = JsonContent.Create(Receipt(command)) };
            await SubmitAsync();
            transport.Commands.Should().HaveCount(2);
            transport.Commands[1].ExpectedVersion.Should().Be(6);
            transport.Commands[1].Patch.Title.Should().Be("kept draft");
        }
        finally { await renderer.DisposeRendererAsync(); }

        Task SubmitAsync() => renderer.DispatchAsync(
            renderer.Elements().Single(element => element.Tag == "form" && element.Events.ContainsKey("onsubmit")),
            "onsubmit", EventArgs.Empty);
    }

    [Fact]
    public async Task Interactive_memory_editor_does_not_dispatch_an_edit_after_its_authentication_changes()
    {
        var document = Document();
        var tenant = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var authentication = new EditorAuthentication(tenant, actor);
        using var transport = new BoundEditTransport(document, tenant, actor);
        using var handler = new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://fixture.example.test") };
        using var state = new MemoryEditDraftState(new ContextHubApiClient(http), authentication: authentication);
        var principal = (await authentication.GetAuthenticationStateAsync()).User;
        state.Bind(WorkItemEditorIdentity.SubjectKey(principal), document, DashboardProjectAccount.Read(principal));
        await state.OpenAsync();
        state.SetDraft(new(Title: "draft"));
        state.CanApply.Should().BeTrue();

        authentication.Actor = Guid.NewGuid();
        await state.ApplyAsync();

        transport.BoundRequests.Should().Equal(true);
        transport.Commands.Should().BeEmpty();
        state.OutcomeUnknown.Should().BeFalse();
        state.LastReceipt.Should().BeNull();
    }

    public enum NewerReadback
    {
        Completed,
        Failed,
        Pending,
        Forbidden,
        Unauthorized,
        Missing,
        ScopeChanged,
        SearchAgain,
        SelectAnotherThenReturn,
        ReadNewerVersion
    }

    [Theory]
    [InlineData(NewerReadback.Completed)]
    [InlineData(NewerReadback.Failed)]
    [InlineData(NewerReadback.Pending)]
    [InlineData(NewerReadback.Forbidden)]
    [InlineData(NewerReadback.Unauthorized)]
    [InlineData(NewerReadback.Missing)]
    [InlineData(NewerReadback.ScopeChanged)]
    [InlineData(NewerReadback.SearchAgain)]
    [InlineData(NewerReadback.SelectAnotherThenReturn)]
    [InlineData(NewerReadback.ReadNewerVersion)]
    public async Task A_newer_confirmed_memory_edit_prevents_an_older_details_reply_from_replacing_the_view(NewerReadback newer)
    {
        var original = Document();
        var other = original with { Id = Guid.NewGuid(), Title = "Other memory", Content = "Other visible memory content." };
        var actor = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var authentication = new EditorAuthentication(tenant, actor);
        var first = new TaskCompletionSource<MemoryDetailsResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<MemoryDetailsResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateRetry = new TaskCompletionSource<MemoryDetailsResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue<MemoryDetailsResult?> retryReplies = new();
        var readbacksAfterSecond = 0;
        var commands = new List<MemoryEditCommand>();
        var committedDetails = new List<MemoryDetailsResult>();
        var currentDocument = original;
        var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
        ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
        {
            nameof(IContextHubApiClient.GetMemoryProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectSuggestionResult>>([]),
            nameof(IContextHubApiClient.GetMemoriesAsync) => Task.FromResult(new PagedResult<MemoryListItemResult>(
                [ListRow(original), ListRow(other)], 1, 25, 2)),
            nameof(IContextHubApiClient.GetMemoryDetailsAsync) when (Guid)args[0]! == other.Id =>
                Task.FromResult<MemoryDetailsResult?>(new(other, [], [])),
            nameof(IContextHubApiClient.GetMemoryDetailsAsync) when commands.Count == 0 =>
                Task.FromResult<MemoryDetailsResult?>(new(original, [], [])),
            nameof(IContextHubApiClient.GetMemoryDetailsAsync) => ReadCommittedDetails((Guid)args[0]!, (DashboardExportAccount)args[1]!),
            nameof(IContextHubApiClient.GetMemoryForEditAsync) => Task.FromResult<MemoryDocument?>(currentDocument),
            nameof(IContextHubApiClient.ApplyMemoryEditAsync) => ApplyEdit((MemoryEditCommand)args[0]!),
            nameof(IContextHubApiClient.GetMemoryCanonicalTagBindingsAsync) => Task.FromResult<MemoryCanonicalTagBindingsResult?>(null),
            nameof(IContextHubApiClient.GetMemoryCanonicalTagCandidatesAsync) => Task.FromResult<MemoryCanonicalTagCandidatesResult?>(null),
            _ => throw new InvalidOperationException($"Unexpected memory editor API method {method}.")
        };
        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<NavigationManager, MemoryPageNavigation>()
            .AddSingleton<IJSRuntime, MemoryPageJavaScript>()
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor, DashboardRuntimeSettingsAccessor>()
            .BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        RenderFragment page = builder =>
        {
            builder.OpenComponent<Memories>(0);
            builder.CloseComponent();
        };
        await renderer.MountAsync<CascadingAuthenticationState>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(CascadingAuthenticationState.ChildContent)] = page
        }));
        var row = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == original.Title);
        await renderer.DispatchAsync(row, "onclick", new MouseEventArgs());
        DisplayedContent().Should().Be(original.Content);

        Task firstSave = Task.CompletedTask;
        Task secondSave = Task.CompletedTask;
        Task retry = Task.CompletedTask;
        try
        {
            firstSave = EditAsync("first committed body");
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            secondSave = EditAsync("second committed body");
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            renderer.Find("memory-edit-status").Text.Should().Contain($"提交版本 {original.Version + 2}");

            if (newer == NewerReadback.Completed)
                second.SetResult(committedDetails[1]);
            else if (newer is NewerReadback.Failed or NewerReadback.ScopeChanged or NewerReadback.SearchAgain or
                NewerReadback.SelectAnotherThenReturn or NewerReadback.ReadNewerVersion)
                second.SetException(new HttpRequestException("Synthetic details unavailable", null, HttpStatusCode.ServiceUnavailable));
            else if (newer is NewerReadback.Forbidden or NewerReadback.Unauthorized)
                second.SetException(new HttpRequestException("Synthetic details denied", null,
                    newer == NewerReadback.Forbidden ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized));
            else if (newer == NewerReadback.Missing)
                second.SetResult(null);
            if (newer != NewerReadback.Pending)
                await secondSave;

            if (newer is NewerReadback.Forbidden or NewerReadback.Unauthorized or NewerReadback.Missing)
            {
                first.SetResult(committedDetails[0]);
                await firstSave;
                renderer.Elements().Should().NotContain(element => element.Tag == "pre" ||
                    element.Tag == "button" && element.Text.Trim() == original.Title);
                HasReadbackStatus().Should().BeFalse();
                return;
            }

            var expected = newer == NewerReadback.Completed ? committedDetails[1].Document.Content : original.Content;
            DisplayedContent().Should().Be(expected);
            first.SetResult(committedDetails[0]);
            await firstSave;
            DisplayedContent().Should().Be(expected);

            if (newer == NewerReadback.Pending)
            {
                second.SetResult(committedDetails[1]);
                await secondSave;
                DisplayedContent().Should().Be(committedDetails[1].Document.Content);
                HasReadbackStatus().Should().BeFalse();
            }
            else if (newer == NewerReadback.Failed)
            {
                var committed = committedDetails[1];
                retryReplies.Enqueue(committedDetails[0]);
                retryReplies.Enqueue(committed with { Document = committed.Document with { Id = Guid.NewGuid() } });
                retryReplies.Enqueue(committed with { Document = committed.Document with { ProjectId = "different-fixture" } });
                retryReplies.Enqueue(committed);
                for (var index = 0; index < 3; index++)
                {
                    HasReadbackStatus().Should().BeTrue();
                    await renderer.ClickAsync("memory-edit-readback-retry");
                    DisplayedContent().Should().Be(original.Content);
                }

                await renderer.ClickAsync("memory-edit-readback-retry");
                HasReadbackStatus().Should().BeFalse();
                DisplayedContent().Should().Be(committed.Document.Content);
                readbacksAfterSecond.Should().Be(5);
            }
            else if (newer == NewerReadback.ScopeChanged)
            {
                retry = renderer.ClickAsync("memory-edit-readback-retry");
                await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var project = renderer.Elements().Single(element => Equals(element.Attribute("id"), "memory-project-query"));
                await renderer.DispatchAsync(project, "oninput", new ChangeEventArgs { Value = "different-fixture" });
                lateRetry.SetResult(committedDetails[1]);
                await retry;
                HasReadbackStatus().Should().BeFalse();
                renderer.Elements().Should().NotContain(element => element.Tag == "pre" &&
                    Equals(element.Attribute("class"), "detail-reader-body memory-detail-content-block"));
                readbacksAfterSecond.Should().Be(2);
            }
            else if (newer is NewerReadback.SearchAgain or NewerReadback.SelectAnotherThenReturn)
            {
                retryReplies.Enqueue(committedDetails[0]);
                retryReplies.Enqueue(committedDetails[1]);
                if (newer == NewerReadback.SearchAgain)
                {
                    var search = renderer.Elements().Single(element => Equals(element.Attribute("id"), "memory-search-form"));
                    await renderer.DispatchAsync(search, "onsubmit", EventArgs.Empty);
                }
                else
                {
                    await SelectMemoryAsync(other);
                    DisplayedContent().Should().Be(other.Content);
                    HasReadbackStatus().Should().BeFalse();
                    await SelectMemoryAsync(original);
                }

                HasReadbackStatus().Should().BeTrue();
                renderer.Elements().Should().NotContain(element => element.Tag == "pre" &&
                    Equals(element.Attribute("class"), "detail-reader-body memory-detail-content-block"));
                await renderer.ClickAsync("memory-edit-readback-retry");
                DisplayedContent().Should().Be(committedDetails[1].Document.Content);
                HasReadbackStatus().Should().BeFalse();
                readbacksAfterSecond.Should().Be(3);
            }
            else if (newer == NewerReadback.ReadNewerVersion)
            {
                var acknowledged = committedDetails[1].Document;
                var latest = committedDetails[1] with
                {
                    Document = acknowledged with { Version = acknowledged.Version + 1, Content = "Subsequent content from the source." }
                };
                retryReplies.Enqueue(latest);
                retryReplies.Enqueue(committedDetails[1]); // Cached receipt version must not replace the already-observed newer version.
                retryReplies.Enqueue(latest);
                await renderer.ClickAsync("memory-edit-readback-retry");
                DisplayedContent().Should().Be(latest.Document.Content);
                renderer.Find("memory-edit-readback-newer").Text.Should().Contain($"提交版本 {acknowledged.Version}")
                    .And.Contain($"較新的版本 {latest.Document.Version}");
                renderer.Find("memory-edit-status").Text.Should().Contain($"提交版本 {acknowledged.Version}");
                HasReadbackStatus().Should().BeFalse();

                var search = renderer.Elements().Single(element => Equals(element.Attribute("id"), "memory-search-form"));
                await renderer.DispatchAsync(search, "onsubmit", EventArgs.Empty);
                HasReadbackStatus().Should().BeTrue();
                renderer.Elements().Should().NotContain(element => element.Tag == "pre" &&
                    Equals(element.Attribute("class"), "detail-reader-body memory-detail-content-block"));
                await renderer.ClickAsync("memory-edit-readback-retry");
                DisplayedContent().Should().Be(latest.Document.Content);
                renderer.Find("memory-edit-readback-newer").Text.Should().Contain($"提交版本 {acknowledged.Version}")
                    .And.Contain($"較新的版本 {latest.Document.Version}");
                HasReadbackStatus().Should().BeFalse();
                readbacksAfterSecond.Should().Be(4);
            }

            commands.Select(command => (command.MemoryId, command.ProjectId, command.ExpectedVersion)).Should().Equal(
                (original.Id, original.ProjectId, original.Version), (original.Id, original.ProjectId, original.Version + 1));
        }
        finally
        {
            first.TrySetCanceled();
            second.TrySetCanceled();
            lateRetry.TrySetCanceled();
            await Task.WhenAll(firstSave, secondSave, retry);
        }

        Task<MemoryEditReceipt> ApplyEdit(MemoryEditCommand command)
        {
            commands.Add(command);
            var receipt = Receipt(command);
            currentDocument = currentDocument with { Content = command.Patch.Content!, Version = receipt.Version };
            committedDetails.Add(new(currentDocument, [], []));
            return Task.FromResult(receipt);
        }

        Task<MemoryDetailsResult?> ReadCommittedDetails(Guid id, DashboardExportAccount account)
        {
            id.Should().Be(original.Id);
            account.UserId.Should().Be(actor);
            account.TenantId.Should().Be(tenant);
            if (commands.Count == 1)
            {
                firstStarted.TrySetResult();
                return first.Task;
            }

            commands.Should().HaveCount(2);
            if (++readbacksAfterSecond == 1)
            {
                secondStarted.TrySetResult();
                return second.Task;
            }

            if (newer == NewerReadback.ScopeChanged)
            {
                retryStarted.TrySetResult();
                return lateRetry.Task;
            }

            return Task.FromResult(retryReplies.Dequeue());
        }

        async Task EditAsync(string content)
        {
            await renderer.ClickAsync("memory-edit-open");
            await renderer.DispatchAsync(renderer.Find("memory-edit-content"), "oninput", new ChangeEventArgs { Value = content });
            var form = renderer.Elements().Single(element => element.Tag == "form" &&
                element.Attribute("aria-label") is "編輯記憶表單" or "Edit memory form");
            await renderer.DispatchAsync(form, "onsubmit", EventArgs.Empty);
        }

        Task SelectMemoryAsync(MemoryDocument document)
        {
            var button = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == document.Title);
            return renderer.DispatchAsync(button, "onclick", new MouseEventArgs());
        }

        static MemoryListItemResult ListRow(MemoryDocument memory)
            => new(memory.Id, memory.ProjectId, memory.ExternalKey, memory.Scope, memory.MemoryType, memory.Title,
                memory.Summary, memory.SourceType, memory.SourceRef, memory.Tags, memory.Importance, memory.Confidence,
                memory.Version, memory.Status, memory.UpdatedAt);

        string DisplayedContent() => renderer.Elements().Single(element => element.Tag == "pre" &&
            Equals(element.Attribute("class"), "detail-reader-body memory-detail-content-block")).Text.Trim();

        bool HasReadbackStatus() => renderer.Elements().Any(element =>
            Equals(element.Attribute("data-testid"), "memory-edit-readback-status"));
    }

    private static MemoryDocument Document() => new(Guid.NewGuid(), "fixture", MemoryScope.Project, MemoryType.Fact,
        "original title", "original body", "original summary", "fixture", "fixture", ["tag"], 0.5m, 0.5m, 4,
        MemoryStatus.Active, "{}", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "ContextHub");

    private static MemoryEditReceipt Receipt(MemoryEditCommand command)
        => new(Guid.NewGuid(), command.ProjectId, command.MemoryId, command.RequestId, MemoryEditContract.Hash(command),
            MemoryEditContract.IntentHashVersion, command.ExpectedVersion, command.ExpectedVersion + 1,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch);

    private sealed class EditorAuthentication(Guid tenant, Guid actor) : AuthenticationStateProvider
    {
        public Guid Actor { get; set; } = actor;

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new("contexthub:tenant_id", tenant.ToString("D")), new("contexthub:user_id", Actor.ToString("D"))], "Test"))));
    }

    private sealed class MemoryPageNavigation : NavigationManager
    {
        public MemoryPageNavigation() => Initialize("https://fixture.example.test/", "https://fixture.example.test/memories");
    }

    private sealed class MemoryPageJavaScript : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<TValue>(identifier, args);
    }

    private sealed class BoundEditTransport(MemoryDocument document, Guid tenant, Guid actor) : HttpMessageHandler
    {
        public MemoryDocument CurrentDocument { get; set; } = document;
        public Func<MemoryEditCommand, HttpResponseMessage>? Save { get; set; }
        public List<bool> BoundRequests { get; } = [];
        public List<MemoryEditCommand> Commands { get; } = [];
        public List<MemoryEditRecoveryRequest> Recoveries { get; } = [];
        public TaskCompletionSource RecoveryReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRecovery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private MemoryEditReceipt? _receipt;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isBound = Matches("X-ContextHub-Act-As-TenantId", tenant) && Matches("X-ContextHub-Act-As-UserId", actor);
            BoundRequests.Add(isBound);
            if (!isBound) return new(HttpStatusCode.Forbidden);
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(CurrentDocument) };
            if (request.RequestUri!.AbsolutePath.EndsWith("/edits/receipt", StringComparison.Ordinal))
            {
                var recovery = await request.Content!.ReadFromJsonAsync<MemoryEditRecoveryRequest>(cancellationToken);
                Recoveries.Add(recovery!);
                RecoveryReceived.TrySetResult();
                await ReleaseRecovery.Task.WaitAsync(cancellationToken);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(_receipt) };
            }

            var command = await request.Content!.ReadFromJsonAsync<MemoryEditCommand>(cancellationToken);
            Commands.Add(command!);
            if (Save is not null) return Save(command!);
            _receipt = Receipt(command!);
            return new(HttpStatusCode.ServiceUnavailable);

            bool Matches(string header, Guid id) => request.Headers.TryGetValues(header, out var values) && values.Single() == id.ToString("D");
        }
    }

    private sealed class EditingApi : IMemoryEditingApi
    {
        public MemoryDocument? Document { get; set; }
        public int ReadCount { get; private set; }
        public Func<MemoryEditCommand, Task<MemoryEditReceipt>> Apply { get; set; } = command => Task.FromResult(Receipt(command));
        public Func<MemoryEditRecoveryRequest, Task<MemoryEditReceipt?>> Recover { get; set; } = _ => Task.FromResult<MemoryEditReceipt?>(null);
        public List<MemoryEditCommand> Commands { get; } = [];
        public List<MemoryEditRecoveryRequest> Recoveries { get; } = [];

        public Task<MemoryDocument?> GetMemoryForEditAsync(string projectId, Guid memoryId, CancellationToken cancellationToken,
            DashboardExportAccount? account = null)
        {
            ReadCount++;
            return Task.FromResult(Document);
        }

        public Task<MemoryEditReceipt> ApplyMemoryEditAsync(MemoryEditCommand command, CancellationToken cancellationToken,
            DashboardExportAccount? account = null)
        {
            Commands.Add(command);
            return Apply(command);
        }

        public Task<MemoryEditReceipt?> RecoverMemoryEditAsync(MemoryEditRecoveryRequest request, CancellationToken cancellationToken,
            DashboardExportAccount? account = null)
        {
            Recoveries.Add(request);
            return Recover(request);
        }
    }

    private sealed class TestTransport(MemoryDocument document, MemoryEditReceipt receipt) : HttpMessageHandler
    {
        public MemoryEditRecoveryRequest? Recovery { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(document) };
            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri!.Query.Should().BeEmpty();
            if (request.RequestUri.AbsolutePath.EndsWith("/edits/receipt", StringComparison.Ordinal))
            {
                Recovery = await request.Content!.ReadFromJsonAsync<MemoryEditRecoveryRequest>(cancellationToken);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(receipt) };
            }
            request.RequestUri.AbsolutePath.Should().EndWith("/edits");
            return new(HttpStatusCode.Conflict)
            {
                Content = JsonContent.Create(new { code = SafeEditConflictCodes.StaleReadVersion, currentVersion = 5 })
            };
        }
    }
}
