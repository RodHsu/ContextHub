using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class FileMetadataReadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reuse_panel_only_acts_on_the_current_rendered_confirmation_or_exact_retry(bool replacePreparedRequest)
    {
        var file = File();
        List<ConfirmManagedFileReuseRequest> writes = [];
        ConfirmManagedFileReuseRequest? recovery = null;
        DashboardExportAccount? recoveryAccount = null;
        var authentication = new TestFileAuthenticationState();
        var originalUser = authentication.UserId;
        var expectedAccount = await DashboardExportAccount.RequireAsync(authentication);
        var digest = new string('a', 64);
        var receipt = new ManagedFileReuseReceipt(Guid.NewGuid(), Guid.NewGuid(), file.FileId, file.FileVersionId, DateTimeOffset.UtcNow, true);
        var sourceReads = 0;
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.ReadFileReuseSourceAsync) => Read(args),
            nameof(IContextHubApiClient.ConfirmManagedFileReuseAsync) => Confirm(args),
            _ => null
        });
        using var services = await CreatePageServicesAsync(api, authentication);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<ManagedFileReusePanel>(Parameters(file));
            await Click("核對來源版本");
            renderer.Elements().Single(x => Equals(x.Attribute("role"), "alert")).Text.Should().Contain("請填寫有效");
            if (replacePreparedRequest)
            {
                await Fill(0, "abandoned.txt");
                await Fill(1, "abandoned purpose");
                await Click("核對來源版本");
                var abandonedConfirm = Button("確認建立檔案");
                var abandonedEdit = Button("修改內容");
                await Click("修改內容");
                await Fill(0, " separate.txt ");
                await Fill(1, " new purpose ");
                await Click("核對來源版本");

                await AssertInert(abandonedConfirm);
                await AssertInert(abandonedEdit);
            }
            else
            {
                await Fill(0, " separate.txt ");
                await Fill(1, " new purpose ");
                await Click("核對來源版本");
            }
            writes.Should().BeEmpty();
            var initial = Button("確認建立檔案");
            await Click("確認建立檔案");
            renderer.Elements().Single(x => Equals(x.Attribute("role"), "alert")).Text.Should().Contain("尚未取得建立回執");
            renderer.Elements().Should().NotContain(x => x.Text.Trim() == "修改內容");
            recovery.Should().Be(writes.Single());
            await AssertInert(initial);

            var retiredRetry = Button("重試同一筆確認");
            await renderer.RemoveAsync();
            await AssertInert(retiredRetry);
            await renderer.MountAsync<ManagedFileReusePanel>(Parameters(file with { FileVersionId = Guid.NewGuid() }));
            renderer.Elements().Should().NotContain(x => x.Text.Trim() == "重試同一筆確認");
            await renderer.RemoveAsync();
            await renderer.MountAsync<ManagedFileReusePanel>(Parameters(file));
            authentication.UserId = Guid.NewGuid();
            await Click("重試同一筆確認");
            writes.Should().ContainSingle();
            renderer.Elements().Single(x => Equals(x.Attribute("role"), "alert")).Text.Should().Contain("登入帳號已變更");
            await renderer.RemoveAsync();
            await renderer.MountAsync<ManagedFileReusePanel>(Parameters(file));
            renderer.Elements().Should().NotContain(x => x.Text.Trim() == "重試同一筆確認");
            await renderer.RemoveAsync();
            authentication.UserId = originalUser;
            await renderer.MountAsync<ManagedFileReusePanel>(Parameters(file));
            await Click("重試同一筆確認");

            writes.Should().HaveCount(2);
            writes[1].Should().Be(writes[0]);
            writes[0].Should().Be(new ConfirmManagedFileReuseRequest(file.ProjectId, file.FileId, file.FileVersionId,
                file.ClassificationRevision, digest, 123, "separate.txt", "new purpose", writes[0].IdempotencyKey));
            Guid.TryParse(writes[0].IdempotencyKey, out _).Should().BeTrue();
            recovery.Should().BeNull();
            renderer.Elements().Single(x => Equals(x.Attribute("role"), "status")).Text.Should().Contain(receipt.FileId.ToString("D"));
        }
        finally { await renderer.DisposeRendererAsync(); }

        WorkItemEditorElement Button(string text)
            => renderer.Elements().Single(x => x.Tag == "button" && x.Text.Trim() == text);

        Task Click(string text) => renderer.DispatchAsync(Button(text), "onclick", new MouseEventArgs());

        async Task AssertInert(WorkItemEditorElement element)
        {
            var previousAuthReads = authentication.Reads;
            var previousSourceReads = sourceReads;
            var previousWrites = writes.Count;
            await renderer.Dispatcher.InvokeAsync(() => element.Attribute("onclick") switch
            {
                EventCallback<MouseEventArgs> typed => typed.InvokeAsync(new MouseEventArgs()),
                EventCallback callback => callback.InvokeAsync(new MouseEventArgs()),
                MulticastDelegate callback => new EventCallbackWorkItem(callback).InvokeAsync(new MouseEventArgs()),
                _ => throw new InvalidOperationException("Expected a captured rendered callback.")
            });
            authentication.Reads.Should().Be(previousAuthReads);
            sourceReads.Should().Be(previousSourceReads);
            writes.Should().HaveCount(previousWrites);
        }

        Task Fill(int index, string value) => renderer.DispatchAsync(renderer.Elements().Where(x => x.Tag == "input").ElementAt(index),
            "oninput", new ChangeEventArgs { Value = value });

        ParameterView Parameters(ManagedFileInventoryResult source) => ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(ManagedFileReusePanel.Source)] = source,
            [nameof(ManagedFileReusePanel.ProjectId)] = source.ProjectId,
            [nameof(ManagedFileReusePanel.FindRecovery)] = (Func<DashboardExportAccount, ConfirmManagedFileReuseRequest?>)(
                account => account == recoveryAccount ? recovery : null),
            [nameof(ManagedFileReusePanel.UpdateRecovery)] = (Action<DashboardExportAccount, ConfirmManagedFileReuseRequest, bool>)((account, request, retain) =>
            {
                recoveryAccount = retain ? account : null;
                recovery = retain ? request : null;
            })
        });

        Task<ManagedFileContentMetadata?> Read(object?[] args)
        {
            var purpose = replacePreparedRequest && sourceReads == 0 ? "abandoned purpose" : "new purpose";
            sourceReads++;
            args.Take(4).Should().Equal(file.ProjectId, file.FileId, file.FileVersionId, purpose);
            args[4].Should().Be(expectedAccount);
            return Task.FromResult<ManagedFileContentMetadata?>(new(file.FileId, file.FileVersionId, 123, digest));
        }

        Task<ManagedFileReuseReceipt> Confirm(object?[] args)
        {
            args[1].Should().Be(expectedAccount);
            writes.Add((ConfirmManagedFileReuseRequest)args[0]!);
            return writes.Count == 1 ? Task.FromException<ManagedFileReuseReceipt>(new HttpRequestException("response unavailable"))
                : Task.FromResult(receipt);
        }
    }

    [Fact]
    public async Task Late_rejection_from_an_unmounted_panel_does_not_clear_the_active_recovery_request()
    {
        var file = File();
        var auth = new TestFileAuthenticationState();
        ConfirmManagedFileReuseRequest? recovery = null;
        var firstReply = new TaskCompletionSource<ManagedFileReuseReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReply = new TaskCompletionSource<ManagedFileReuseReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCall = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCall = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<ConfirmManagedFileReuseRequest>();
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.ReadFileReuseSourceAsync) => Task.FromResult<ManagedFileContentMetadata?>(
                new(file.FileId, file.FileVersionId, 10, new string('a', 64))),
            nameof(IContextHubApiClient.ConfirmManagedFileReuseAsync) => Confirm(args),
            _ => null
        });

        using var services = await CreatePageServicesAsync(api, auth);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(ManagedFileReusePanel.Source)] = file,
            [nameof(ManagedFileReusePanel.ProjectId)] = file.ProjectId,
            [nameof(ManagedFileReusePanel.FindRecovery)] = (Func<DashboardExportAccount, ConfirmManagedFileReuseRequest?>)(_ => recovery),
            [nameof(ManagedFileReusePanel.UpdateRecovery)] = (Action<DashboardExportAccount, ConfirmManagedFileReuseRequest, bool>)((_, request, retain) =>
                recovery = retain ? request : null)
        });
        await renderer.MountAsync<ManagedFileReusePanel>(parameters);
        await Fill(0, "new.pdf");
        await Fill(1, "review");
        await Click("核對來源版本");
        var oldResponse = Click("確認建立檔案");
        var oldToken = await firstCall.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.RemoveAsync();
        oldToken.IsCancellationRequested.Should().BeTrue();
        await renderer.MountAsync<ManagedFileReusePanel>(parameters);
        var newResponse = Click("重試同一筆確認");
        var newToken = await secondCall.Task.WaitAsync(TimeSpan.FromSeconds(5));
        newToken.IsCancellationRequested.Should().BeFalse();

        firstReply.SetException(new HttpRequestException("late conflict", null, HttpStatusCode.Conflict));
        await oldResponse.WaitAsync(TimeSpan.FromSeconds(5));
        secondReply.SetException(new HttpRequestException("response interrupted"));
        await newResponse.WaitAsync(TimeSpan.FromSeconds(5));
        writes.Should().HaveCount(2);
        writes[1].Should().Be(writes[0]);
        recovery.Should().Be(writes[1]);

        Task<ManagedFileReuseReceipt> Confirm(object?[] args)
        {
            writes.Add((ConfirmManagedFileReuseRequest)args[0]!);
            var first = writes.Count == 1;
            (first ? firstCall : secondCall).SetResult((CancellationToken)args[2]!);
            return (first ? firstReply : secondReply).Task;
        }

        Task Click(string text) => renderer.DispatchAsync(renderer.Elements().Single(x => x.Tag == "button" && x.Text.Trim() == text),
            "onclick", new MouseEventArgs());

        Task Fill(int index, string value) => renderer.DispatchAsync(renderer.Elements().Where(x => x.Tag == "input").ElementAt(index),
            "oninput", new ChangeEventArgs { Value = value });
    }

    [Fact]
    public async Task Client_should_use_only_scoped_gets_for_page_latest_history_and_pinned_version()
    {
        var file = File();
        using var handler = new MetadataHandler(request => request.RequestUri!.AbsolutePath.EndsWith("inventory", StringComparison.Ordinal) || request.RequestUri.AbsolutePath.EndsWith("versions", StringComparison.Ordinal)
            ? JsonContent.Create(new ManagedFileMetadataPage([file], 25, 25, true)) : JsonContent.Create(file));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var api = new ContextHubApiClient(http);
        (await api.GetManagedFilePageAsync("team/one", 25, 25, CancellationToken.None))!.HasMore.Should().BeTrue();
        (await api.GetManagedFileMetadataAsync("team/one", file.FileId, CancellationToken.None))!.FileId.Should().Be(file.FileId);
        (await api.GetManagedFileVersionsAsync("team/one", file.FileId, 25, 50, CancellationToken.None))!.Items.Should().ContainSingle();
        (await api.GetManagedFileVersionAsync("team/one", file.FileId, file.FileVersionId, CancellationToken.None))!.FileVersionId.Should().Be(file.FileVersionId);
        handler.Requests.Should().HaveCount(4).And.OnlyContain(x => x.Method == HttpMethod.Get);
        handler.Requests.Should().OnlyContain(x => x.Uri.Query.Contains("projectId=team%2Fone", StringComparison.OrdinalIgnoreCase));
        handler.Requests[0].Uri.Query.Should().Contain("limit=25").And.Contain("offset=25");
        handler.Requests[2].Uri.Query.Should().Contain("offset=50");
        handler.Requests[3].Uri.AbsolutePath.Should().EndWith($"/versions/{file.FileVersionId:D}");
    }

    [Fact]
    public async Task File_name_search_sends_the_term_in_the_body_for_the_bound_account()
    {
        var account = await DashboardExportAccount.RequireAsync(new TestFileAuthenticationState());
        var page = new ManagedFileMetadataPage([], 25, 25, false);
        using var handler = new MetadataHandler(request =>
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var selected).Should().BeTrue();
            selected.Should().Be(account);
            using var body = JsonDocument.Parse(request.Content!.ReadAsStream());
            body.RootElement.GetProperty("projectId").GetString().Should().Be("team/one");
            body.RootElement.GetProperty("name").GetString().Should().Be("檔名 100%_");
            body.RootElement.GetProperty("offset").GetInt32().Should().Be(25);
            return JsonContent.Create(page);
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var api = new ContextHubApiClient(http);

        (await api.SearchFileMetadataPageAsync("team/one", "檔名 100%_", 25, 25, account)).Should().BeEquivalentTo(page);
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.AbsolutePath.Should().Be("/api/files/inventory/search");
        request.Uri.Query.Should().BeEmpty();
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("search")]
    [InlineData("legacy-owner")]
    public async Task Selected_file_reads_keep_the_inventory_account_without_ambient_http_context(string entryPoint)
    {
        var legacy = entryPoint == "legacy-owner";
        var file = File();
        var history = file with { FileVersionId = Guid.NewGuid(), VersionNumber = 1 };
        var signedIn = new TestFileAuthenticationState();
        AuthenticationStateProvider authentication = legacy ? new NamedFileOwnerAuthenticationState() : signedIn;
        var account = legacy ? null : await DashboardExportAccount.RequireAsync(signedIn);
        var accessor = new HttpContextAccessor();
        using var responses = new MetadataHandler(request =>
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var supplied).Should().Be(!legacy);
            supplied.Should().Be(account);
            request.Headers.Contains("X-ContextHub-Act-As-TenantId").Should().Be(!legacy);
            request.Headers.Contains("X-ContextHub-Act-As-UserId").Should().Be(!legacy);
            request.Headers.Contains("X-ContextHub-Act-As-Dashboard-Session-Id").Should().BeFalse();
            if (account is not null)
            {
                request.Headers.GetValues("X-ContextHub-Act-As-TenantId").Should().Equal(account.TenantId.ToString("D"));
                request.Headers.GetValues("X-ContextHub-Act-As-UserId").Should().Equal(account.UserId.ToString("D"));
            }
            return request.RequestUri!.AbsolutePath switch
            {
                "/api/files/inventory" or "/api/files/inventory/search" => JsonContent.Create(new ManagedFileMetadataPage([file], 25, 0, false)),
                var path when path.EndsWith($"/versions/{history.FileVersionId:D}", StringComparison.Ordinal) => JsonContent.Create(history),
                var path when path.EndsWith("/versions", StringComparison.Ordinal) => JsonContent.Create(new ManagedFileMetadataPage([file, history], 25, 0, false)),
                var path when path.EndsWith("/effective-rights", StringComparison.Ordinal) =>
                    JsonContent.Create(new EffectiveRightsResult(file.ProjectId, account?.UserId.ToString("D") ?? "LegacyOwner", new(0, 0, 0, 0), [])),
                "/api/step-up/requirements" => JsonContent.Create(StepUpRiskPolicy.Describe(StepUpOperationClass.RestrictedRelease)),
                _ => JsonContent.Create(file)
            };
        });
        using var actAs = new DashboardActAsDelegatingHandler(accessor) { InnerHandler = responses };
        using var http = new HttpClient(actAs) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var state = new FileMetadataReadState(new ContextHubApiClient(http), authentication);

        if (entryPoint == "search")
            await state.SearchAsync(file.ProjectId, "Synthetic", authentication);
        else
            await state.LoadAsync(file.ProjectId);
        state.Version!.FileVersionId.Should().Be(file.FileVersionId);
        state.Versions!.Items.Should().HaveCount(2);
        state.Rights.Should().NotBeNull();
        state.ReleaseRequirement.Should().NotBeNull();

        await state.SelectAsync(state.Selected!, history.FileVersionId);

        state.Version!.FileVersionId.Should().Be(history.FileVersionId);
        responses.Requests.Should().HaveCount(10);
        responses.Requests.Skip(1).Should().OnlyContain(request => request.Method == HttpMethod.Get);
        responses.Requests.Should().ContainSingle(request => request.Uri.AbsolutePath.EndsWith($"/versions/{history.FileVersionId:D}", StringComparison.Ordinal));
        responses.Requests.Last().Uri.Query.Should().Contain($"resourceId={history.FileVersionId:D}");
    }

    [Fact]
    public async Task Selection_clears_previous_inventory_when_a_file_reply_arrives_after_account_drift()
    {
        var authentication = new TestFileAuthenticationState();
        var previousAccount = await DashboardExportAccount.RequireAsync(authentication);
        var file = File();
        var pending = new TaskCompletionSource<ManagedFileInventoryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delay = false;
        var historyReads = 0;
        using var state = new FileMetadataReadState(Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => ReadDetail((DashboardExportAccount)args[^2]!),
            nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => ReadHistory(),
            _ => null
        }), authentication);
        await state.LoadAsync(file.ProjectId);
        state.Version.Should().NotBeNull();
        historyReads.Should().Be(1);

        delay = true;
        var selection = state.SelectAsync(file);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        authentication.UserId = Guid.NewGuid();
        pending.SetResult(file);
        await selection.WaitAsync(TimeSpan.FromSeconds(5));

        state.Files.Should().BeEmpty();
        state.Selected.Should().BeNull();
        state.Version.Should().BeNull();
        state.Rights.Should().BeNull();
        state.SelectionLoading.Should().BeFalse();
        historyReads.Should().Be(1);

        Task<ManagedFileInventoryResult?> ReadDetail(DashboardExportAccount account)
        {
            account.Should().Be(previousAccount);
            if (!delay) return Task.FromResult<ManagedFileInventoryResult?>(file);
            started.TrySetResult();
            return pending.Task;
        }

        Task<ManagedFileMetadataPage?> ReadHistory()
        {
            historyReads++;
            return Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false));
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task Inventory_and_legacy_fallback_gets_carry_the_same_account(HttpStatusCode unsupported)
    {
        var account = await DashboardExportAccount.RequireAsync(new TestFileAuthenticationState());
        using var current = new MetadataHandler(request =>
        {
            CheckAccount(request);
            return JsonContent.Create(new ManagedFileMetadataPage([], 25, 25, false));
        }, unsupported);
        using var legacy = new MetadataHandler(request =>
        {
            CheckAccount(request);
            return JsonContent.Create(new[] { File() });
        });
        using var currentHttp = new HttpClient(current) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var legacyHttp = new HttpClient(legacy) { BaseAddress = new Uri("https://context-hub.example.test") };

        (await new ContextHubApiClient(currentHttp).GetManagedFilePageAsync("team/one", 25, 25, account, default)).Should().BeNull();
        (await new ContextHubApiClient(legacyHttp).GetManagedFilesAsync("team/one", 25, account, default)).Should().ContainSingle();

        current.Requests.Should().ContainSingle().Which.Uri.PathAndQuery.Should().Be("/api/files/inventory?projectId=team%2Fone&limit=25&offset=25");
        legacy.Requests.Should().ContainSingle().Which.Uri.PathAndQuery.Should().Be("/api/files?projectId=team%2Fone&limit=25");

        void CheckAccount(HttpRequestMessage request)
        {
            request.Method.Should().Be(HttpMethod.Get);
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var selected).Should().BeTrue();
            selected.Should().Be(account);
        }
    }

    [Theory]
    [InlineData("account")]
    [InlineData("project")]
    public async Task Pending_file_name_search_cannot_display_results_after_scope_changes(string change)
    {
        var response = new TaskCompletionSource<ManagedFileMetadataPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.SearchFileMetadataPageAsync) => Search(),
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 0, false)),
            _ => throw new InvalidOperationException("Unexpected request while changing search scope.")
        });
        var authentication = new TestFileAuthenticationState();
        using var state = new FileMetadataReadState(api);
        var pending = state.SearchAsync("p", "file", authentication);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (change == "account") authentication.UserId = Guid.NewGuid();
        else await state.LoadAsync("other");
        response.SetResult(new([File()], 25, 0, false));
        await pending;

        state.Files.Should().BeEmpty();
        state.Selected.Should().BeNull();
        state.Loading.Should().BeFalse();

        Task<ManagedFileMetadataPage?> Search()
        {
            started.SetResult();
            return response.Task;
        }
    }

    [Fact]
    public async Task Security_findings_client_binds_the_account_and_exact_version_revision()
    {
        var file = File();
        var account = await DashboardExportAccount.RequireAsync(new TestFileAuthenticationState());
        var page = new ManagedFileSecurityFindingsPage(file.FileId, file.FileVersionId, "team/one", file.ClassificationRevision, 25, false, []);
        using var handler = new MetadataHandler(request =>
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var selected).Should().BeTrue();
            selected.Should().Be(account);
            return JsonContent.Create(page);
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var api = new ContextHubApiClient(http);

        var result = await api.GetManagedFileSecurityFindingsAsync("team/one", file.FileId, file.FileVersionId,
            file.ClassificationRevision, 25, 25, account, default);

        result.Should().BeEquivalentTo(page);
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.Uri.AbsolutePath.Should().Be($"/api/files/{file.FileId:D}/versions/{file.FileVersionId:D}/security-findings");
        request.Uri.Query.Should().Contain("projectId=team%2Fone").And.Contain("limit=25").And.Contain("offset=25")
            .And.Contain($"classificationRevision={file.ClassificationRevision}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Security_findings_panel_discards_a_stale_revision_or_a_previous_account(bool switchAccount)
    {
        var file = File();
        var authentication = new TestFileAuthenticationState();
        var pending = new TaskCompletionSource<ManagedFileSecurityFindingsPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = Api((method, _) =>
        {
            method.Should().Be(nameof(IContextHubApiClient.GetManagedFileSecurityFindingsAsync));
            started.TrySetResult();
            return pending.Task;
        });
        using var services = await CreatePageServicesAsync(api, authentication);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<ManagedFileSecurityFindingsPanel>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(ManagedFileSecurityFindingsPanel.Source)] = file,
                [nameof(ManagedFileSecurityFindingsPanel.IsCurrentSource)] = (Func<bool>)(() => true)
            }));
            var button = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "讀取安全發現");
            var read = renderer.DispatchAsync(button, "onclick", new MouseEventArgs());
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (switchAccount) authentication.UserId = Guid.NewGuid();
            pending.SetResult(new(file.FileId, file.FileVersionId, file.ProjectId,
                file.ClassificationRevision + (switchAccount ? 0 : 1), 0, false,
                [new(SecurityFindingCategory.Malware, SecurityFindingSeverity.High, SecurityFindingDisposition.Open, DateTimeOffset.UtcNow)]));
            await read;

            renderer.Elements().Should().NotContain(element => element.Tag == "table");
            renderer.Elements().Should().Contain(element => element.Tag == "p" &&
                Equals(element.Attribute("role"), "alert") && element.Text.Contains("目前無法讀取安全發現"));
        }
        finally { await renderer.DisposeRendererAsync(); }
    }

    [Fact]
    public async Task Security_findings_panel_rejects_a_null_row_and_can_retry_the_same_version()
    {
        var file = File();
        var authentication = new TestFileAuthenticationState();
        var finding = new ManagedFileSecurityFinding(
            SecurityFindingCategory.Malware, SecurityFindingSeverity.High, SecurityFindingDisposition.Open, DateTimeOffset.UtcNow);
        var page = new ManagedFileSecurityFindingsPage(file.FileId, file.FileVersionId, file.ProjectId,
            file.ClassificationRevision, 0, false, [finding, null!]);
        using var handler = new MetadataHandler(_ => JsonContent.Create(page));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = await CreatePageServicesAsync(new ContextHubApiClient(http), authentication);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ManagedFileSecurityFindingsPanel>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(ManagedFileSecurityFindingsPanel.Source)] = file,
            [nameof(ManagedFileSecurityFindingsPanel.IsCurrentSource)] = (Func<bool>)(() => true)
        }));

        await ReadAsync();
        renderer.Elements().Should().NotContain(element => element.Tag == "table");
        renderer.Elements().Single(element => element.Tag == "section").Text.Should()
            .Contain("目前無法讀取安全發現").And.NotContain("這一頁沒有安全發現");

        page = page with { Items = [] };
        await ReadAsync();
        renderer.Elements().Single(element => element.Tag == "section").Text.Should()
            .Contain("這一頁沒有安全發現").And.NotContain("目前無法讀取安全發現");

        page = page with { Items = [finding] };
        await ReadAsync();
        renderer.Elements().Single(element => element.Tag == "table").Text.Should().Contain("Malware");
        renderer.Elements().Single(element => element.Tag == "section").Text.Should().NotContain("目前無法讀取安全發現");
        handler.Requests.Should().HaveCount(3).And.OnlyContain(request => request.Method == HttpMethod.Get);

        Task ReadAsync() => renderer.DispatchAsync(
            renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "讀取安全發現"),
            "onclick", new MouseEventArgs());
    }

    [Fact]
    public async Task File_tags_use_the_explicit_circuit_account_and_scope_for_get()
    {
        var file = File();
        var account = await DashboardExportAccount.RequireAsync(new TestFileAuthenticationState());
        var page = new ManagedFileCanonicalTagPage(file.FileId, "team/one", 25, false, []);
        using var handler = new MetadataHandler(request =>
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var selected).Should().BeTrue();
            selected.Should().Be(account);
            return JsonContent.Create(page);
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var api = new ContextHubApiClient(http);
        var result = await api.GetManagedFileCanonicalTagsAsync("team/one", file.FileId, 25, 25, account, default);
        result.Should().BeEquivalentTo(page);
        var sent = handler.Requests.Should().ContainSingle().Subject;
        sent.Method.Should().Be(HttpMethod.Get);
        sent.Uri.AbsolutePath.Should().Be($"/api/files/{file.FileId:D}/canonical-tags");
        sent.Uri.Query.Should().Contain("projectId=team%2Fone").And.Contain("limit=25").And.Contain("offset=25");
    }

    [Fact]
    public async Task Dlp_client_uses_an_explicit_scoped_get_and_preserves_valid_zero_counts()
    {
        var summary = new ManagedFileDlpSummary(0, 0, 0, 0);
        using var handler = new MetadataHandler(_ => JsonContent.Create(summary));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var api = new ContextHubApiClient(http);

        (await api.GetManagedFileDlpSummaryAsync(" team/one ", default)).Should().Be(summary);
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.Uri.AbsolutePath.Should().Be("/api/files/dlp-summary");
        request.Uri.Query.Should().Be("?projectId=team%2Fone");

        foreach (var invalid in new[] { "", "*", "p*", "DeFaUlT" })
        {
            var read = () => api.GetManagedFileDlpSummaryAsync(invalid, default);
            await read.Should().ThrowAsync<ArgumentException>();
        }
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task Missing_read_surface_should_be_unknown(HttpStatusCode status)
    {
        using var http = new HttpClient(new MetadataHandler(_ => new StringContent(""), status)) { BaseAddress = new Uri("https://context-hub.example.test") };
        var api = new ContextHubApiClient(http);
        (await api.GetManagedFilePageAsync("p", 25, 0, CancellationToken.None)).Should().BeNull();
        (await api.GetManagedFileMetadataAsync("p", Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
        (await api.GetManagedFileVersionsAsync("p", Guid.NewGuid(), 25, 0, CancellationToken.None)).Should().BeNull();
        (await api.GetManagedFileVersionAsync("p", Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Forbidden_page_should_fail_without_legacy_fallback()
    {
        var legacyCalls = 0;
        var api = Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromException<ManagedFileMetadataPage?>(new UnauthorizedAccessException("private")),
            nameof(IContextHubApiClient.GetManagedFilesAsync) => CountLegacy(),
            _ => throw new InvalidOperationException(method)
        });
        Task<IReadOnlyList<ManagedFileInventoryResult>> CountLegacy() { legacyCalls++; return Task.FromResult<IReadOnlyList<ManagedFileInventoryResult>>([File()]); }
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        state.Error.Should().NotBeNull().And.NotContain("private");
        state.Files.Should().BeEmpty();
        legacyCalls.Should().Be(0);
        state.Legacy.Should().BeFalse();
    }

    [Fact]
    public async Task Typed_forbidden_should_render_permission_state_without_legacy_read()
    {
        using var handler = new MetadataHandler(request =>
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account).Should().BeTrue();
            account.Should().NotBeNull();
            return new StringContent("private");
        }, HttpStatusCode.Forbidden);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var client = new ContextHubApiClient(http);
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) when args is [string project, int limit, int offset, DashboardExportAccount account, CancellationToken token]
                => client.GetManagedFilePageAsync(project, limit, offset, account, token),
            nameof(IContextHubApiClient.GetManagedFilePageAsync) when args is [string project, int limit, int offset, CancellationToken token]
                => client.GetManagedFilePageAsync(project, limit, offset, token),
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
            _ => throw new InvalidOperationException(method)
        });

        var html = WebUtility.HtmlDecode(await RenderAsync(api));

        html.Should().Contain("沒有受管檔案存取權限").And.NotContain("private").And.NotContain("domain-workspace-grid");
        handler.Requests.Should().ContainSingle().Which.Uri.AbsolutePath.Should().Be("/api/files/inventory");
    }

    [Theory]
    [InlineData("p", 0, HttpStatusCode.ServiceUnavailable, true)]
    [InlineData("p", 25, HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("other", 0, HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("p", 0, HttpStatusCode.Forbidden, false)]
    public async Task Failed_refresh_should_retain_only_same_page_metadata_on_server_error(string projectId, int offset, HttpStatusCode status, bool retain)
    {
        var file = File();
        var fail = false;
        using var state = new FileMetadataReadState(Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => fail
                ? Task.FromException<ManagedFileMetadataPage?>(new HttpRequestException("private", null, status))
                : Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, true)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(file),
            _ => null
        }));
        await state.LoadAsync("p");
        state.Version.Should().Be(file);
        var lastUpdatedAt = state.LastUpdatedAt;
        fail = true;

        await state.LoadAsync(projectId, offset);
        await state.SelectAsync(file);

        state.Files.Should().HaveCount(retain ? 1 : 0);
        state.LastUpdatedAt.Should().Be(retain ? lastUpdatedAt : null);
        state.HasMore.Should().Be(retain);
        state.Selected.Should().Be(retain ? file : null);
        state.Version.Should().BeNull();
        state.Rights.Should().BeNull();
        state.ReleaseRequirement.Should().BeNull();
        state.PermissionDenied.Should().Be(status == HttpStatusCode.Forbidden);
        (state.Error ?? string.Empty).Should().NotContain("private");
    }

    [Fact]
    public async Task Unsupported_page_should_fallback_explicitly_without_claiming_pagination()
    {
        var file = File() with { ProjectId = "P" };
        using var state = new FileMetadataReadState(Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(null),
            nameof(IContextHubApiClient.GetManagedFilesAsync) => Task.FromResult<IReadOnlyList<ManagedFileInventoryResult>>([file]),
            _ => null
        }));
        await state.LoadAsync("p");
        state.Legacy.Should().BeTrue();
        state.HasMore.Should().BeFalse();
        state.Offset.Should().Be(0);
        state.Files.Should().ContainSingle();
        state.Versions.Should().BeNull();
    }

    [Theory]
    [InlineData("project")]
    [InlineData("offset")]
    [InlineData("limit")]
    [InlineData("oversized")]
    [InlineData("legacy-project")]
    public async Task Invalid_inventory_response_is_not_published_or_used_to_read_file_details(string mismatch)
    {
        const int pageSize = FileMetadataReadState.PageSize;
        const int offset = pageSize;
        var file = File();
        var wrongProject = file with { ProjectId = "other-project", FileName = "synthetic-other-project.txt" };
        var validPage = new ManagedFileMetadataPage([file], pageSize, offset, true);
        var page = mismatch switch
        {
            "project" => validPage with { Items = [wrongProject] },
            "offset" => validPage with { Offset = 0 },
            "limit" => validPage with { Limit = pageSize + 1 },
            "oversized" => validPage with { Items = Enumerable.Repeat(file, pageSize + 1).ToArray() },
            "legacy-project" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        var calls = new List<string>();
        var api = Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(page),
            nameof(IContextHubApiClient.GetManagedFilesAsync) => Task.FromResult<IReadOnlyList<ManagedFileInventoryResult>>([wrongProject]),
            _ => throw new InvalidOperationException($"Unexpected file client method {method}.")
        });
        ((FileReadApiProxy)(object)api).Observe = (method, _) => calls.Add(method);
        using var state = new FileMetadataReadState(api);

        await state.LoadAsync("p", offset, refreshDlpSummary: true);

        state.Error.Should().NotBeNull().And.NotContain(wrongProject.FileName).And.NotContain(wrongProject.ProjectId);
        state.Files.Should().BeEmpty();
        state.Selected.Should().BeNull();
        state.LastUpdatedAt.Should().BeNull();
        state.HasMore.Should().BeFalse();
        state.Offset.Should().Be(offset);
        state.PermissionDenied.Should().BeFalse();
        state.Loading.Should().BeFalse();
        var expected = page is null
            ? new[] { nameof(IContextHubApiClient.GetManagedFilePageAsync), nameof(IContextHubApiClient.GetManagedFilesAsync) }
            : new[] { nameof(IContextHubApiClient.GetManagedFilePageAsync) };
        calls.Should().Equal(expected);
    }

    [Fact]
    public async Task New_scope_page_should_cancel_and_reject_late_old_page()
    {
        var old = new TaskCompletionSource<ManagedFileMetadataPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        var api = Api((method, args) => method == nameof(IContextHubApiClient.GetManagedFilePageAsync)
            ? (string)args[0]! == "old" ? Capture() : Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 25, false)) : null);
        Task<ManagedFileMetadataPage?> Capture() { return old.Task; }
        // Capture cancellation through the real request arguments.
        ((FileReadApiProxy)(object)api).Observe = (method, args) => { if (method == nameof(IContextHubApiClient.GetManagedFilePageAsync) && (string)args[0]! == "old") token = (CancellationToken)args[3]!; };
        using var state = new FileMetadataReadState(api);
        var first = state.LoadAsync("old");
        await state.LoadAsync("new", 25);
        token.IsCancellationRequested.Should().BeTrue();
        old.SetResult(new([File()], 25, 0, true));
        await first;
        state.ProjectId.Should().Be("new");
        state.Offset.Should().Be(25);
        state.Files.Should().BeEmpty();
        state.Rights.Should().BeNull();
    }

    [Fact]
    public async Task New_selection_should_clear_old_rights_history_and_ignore_late_metadata()
    {
        var first = File();
        var second = File(Guid.Parse("aaaabbbb-0000-0000-0000-000000000002"));
        var late = new TaskCompletionSource<ManagedFileInventoryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayFirst = false;
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([first, second], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => (Guid)args[1]! == first.FileId && delayFirst ? late.Task : Task.FromResult<ManagedFileInventoryResult?>((Guid)args[1]! == first.FileId ? first : second),
            nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 0, false)),
            nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(new EffectiveRightsResult("p", "reader", new(1, 1, 1, 1), [])),
            _ => null
        });
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        state.Rights.Should().NotBeNull();
        state.Versions.Should().NotBeNull();
        delayFirst = true;
        var old = state.SelectAsync(first);
        state.Rights.Should().BeNull();
        state.Versions.Should().BeNull();
        await state.SelectAsync(second);
        late.SetResult(first);
        await old;
        state.Selected!.FileId.Should().Be(second.FileId);
        state.Version!.FileId.Should().Be(second.FileId);
    }

    [Fact]
    public async Task Late_unsupported_page_cannot_start_legacy_read_for_a_new_scope()
    {
        var pending = new TaskCompletionSource<ManagedFileMetadataPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var legacyCalls = 0;
        using var state = new FileMetadataReadState(Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => (string)args[0]! == "old" ? pending.Task : Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFilesAsync) => Legacy(),
            _ => null
        }));
        Task<IReadOnlyList<ManagedFileInventoryResult>> Legacy() { legacyCalls++; return Task.FromResult<IReadOnlyList<ManagedFileInventoryResult>>([]); }
        var old = state.LoadAsync("old");
        await state.LoadAsync("new");
        pending.SetResult(null);
        await old;
        legacyCalls.Should().Be(0);
        state.ProjectId.Should().Be("new");
        state.Files.Should().BeEmpty();
        state.Legacy.Should().BeFalse();
    }

    [Fact]
    public async Task Late_pinned_version_should_not_replace_newer_latest_selection()
    {
        var file = File();
        var pin = new TaskCompletionSource<ManagedFileInventoryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pinToken = default;
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(file),
            nameof(IContextHubApiClient.GetManagedFileVersionAsync) => pin.Task,
            _ => null
        });
        ((FileReadApiProxy)(object)api).Observe = (method, args) =>
        {
            if (method == nameof(IContextHubApiClient.GetManagedFileVersionAsync)) pinToken = (CancellationToken)args[3]!;
        };
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        var oldId = Guid.NewGuid();
        var old = state.SelectAsync(file, oldId);
        await state.SelectAsync(file);
        pinToken.IsCancellationRequested.Should().BeTrue();
        pin.SetResult(file with { FileVersionId = oldId, VersionNumber = 1 });
        await old;
        state.PinnedVersion.Should().BeFalse();
        state.Version!.FileVersionId.Should().Be(file.FileVersionId);
    }

    [Fact]
    public async Task Pinned_version_should_not_silently_fall_back_to_latest_and_dispose_should_clear_data()
    {
        var file = File();
        using var state = new FileMetadataReadState(Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(file),
            nameof(IContextHubApiClient.GetManagedFileVersionAsync) => Task.FromResult<ManagedFileInventoryResult?>(null),
            _ => null
        }));
        await state.LoadAsync("p");
        await state.SelectAsync(file, Guid.NewGuid());
        state.PinnedVersion.Should().BeTrue();
        state.Version.Should().BeNull();
        state.ReleaseRequirement.Should().BeNull();
        state.Dispose();
        state.Files.Should().BeEmpty();
        state.Selected.Should().BeNull();
        state.Rights.Should().BeNull();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Refresh_keeps_exact_pinned_version_and_history_page_for_the_same_inventory(bool search, bool pinAvailable)
    {
        const int inventoryOffset = 25;
        const int historyOffset = 50;
        var authentication = new TestFileAuthenticationState();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var file = File();
        var pin = file with { FileVersionId = Guid.NewGuid(), VersionNumber = 1 };
        var available = true;
        var pins = new List<Guid>();
        var pages = new List<int>();
        var api = Api((method, args) =>
        {
            args[^2].Should().Be(account);
            switch (method)
            {
                case nameof(IContextHubApiClient.GetManagedFilePageAsync):
                case nameof(IContextHubApiClient.SearchFileMetadataPageAsync):
                    return Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, inventoryOffset, false));
                case nameof(IContextHubApiClient.GetManagedFileMetadataAsync):
                    return Task.FromResult<ManagedFileInventoryResult?>(file);
                case nameof(IContextHubApiClient.GetManagedFileVersionAsync):
                    pins.Add((Guid)args[2]!);
                    return Task.FromResult<ManagedFileInventoryResult?>(available ? pin : null);
                case nameof(IContextHubApiClient.GetManagedFileVersionsAsync):
                    pages.Add((int)args[3]!);
                    return Task.FromResult<ManagedFileMetadataPage?>(new([pin], 25, (int)args[3]!, false));
                case nameof(IContextHubApiClient.GetEffectiveRightsAsync):
                    return Task.FromResult(new EffectiveRightsResult("p", "reader", new(1, 1, 1, 1), []));
                default:
                    return null;
            }
        });
        using var state = new FileMetadataReadState(api, authentication);

        await RefreshAsync();
        await state.SelectAsync(file, pin.FileVersionId, historyOffset);
        available = pinAvailable;
        await RefreshAsync();

        state.Selected.Should().Be(file);
        state.PinnedVersion.Should().BeTrue();
        state.RequestedVersionId.Should().Be(pin.FileVersionId);
        state.Version.Should().Be(pinAvailable ? pin : null);
        state.VersionsOffset.Should().Be(historyOffset);
        pins.Should().Equal(pin.FileVersionId, pin.FileVersionId);
        pages.Should().Equal(0, historyOffset, historyOffset);

        await state.SelectAsync(file, versionsOffset: historyOffset);
        state.PinnedVersion.Should().BeFalse();
        state.Version.Should().Be(file);

        Task RefreshAsync() => search
            ? state.SearchAsync("p", "Synthetic", authentication, inventoryOffset)
            : state.LoadAsync("p", inventoryOffset);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("account")]
    [InlineData("query")]
    [InlineData("inventory-page")]
    public async Task Inventory_scope_change_drops_the_historical_pin_even_when_the_same_file_is_listed(string change)
    {
        var authentication = new TestFileAuthenticationState();
        var file = File();
        var pin = file with { FileVersionId = Guid.NewGuid(), VersionNumber = 1 };
        var pinCalls = 0;
        var api = Api((method, args) =>
        {
            var response = file with { ProjectId = args[0] as string ?? file.ProjectId };
            switch (method)
            {
                case nameof(IContextHubApiClient.GetManagedFilePageAsync):
                    return Task.FromResult<ManagedFileMetadataPage?>(new([response], 25, (int)args[2]!, false));
                case nameof(IContextHubApiClient.SearchFileMetadataPageAsync):
                    return Task.FromResult<ManagedFileMetadataPage?>(new([response], 25, (int)args[3]!, false));
                case nameof(IContextHubApiClient.GetManagedFileMetadataAsync):
                    return Task.FromResult<ManagedFileInventoryResult?>(response);
                case nameof(IContextHubApiClient.GetManagedFileVersionAsync):
                    pinCalls++;
                    return Task.FromResult<ManagedFileInventoryResult?>(pin);
                case nameof(IContextHubApiClient.GetEffectiveRightsAsync):
                    return Task.FromResult(new EffectiveRightsResult(response.ProjectId, "reader", new(1, 1, 1, 1), []));
                default:
                    return null;
            }
        });
        using var state = new FileMetadataReadState(api, authentication);
        if (change == "query") await state.SearchAsync("p", "name", authentication);
        else await state.LoadAsync("p");
        await state.SelectAsync(file, pin.FileVersionId);
        state.Version.Should().Be(pin);

        if (change == "account") authentication.SwitchAccount();
        if (change == "query") await state.SearchAsync("p", "new-name", authentication);
        else await state.LoadAsync(change == "project" ? "new-project" : "p", change == "inventory-page" ? 25 : 0);

        state.PinnedVersion.Should().BeFalse();
        state.RequestedVersionId.Should().BeNull();
        state.Version!.FileVersionId.Should().Be(file.FileVersionId);
        pinCalls.Should().Be(1);
    }

    [Fact]
    public async Task Overlapping_refreshes_keep_the_pending_exact_selection_and_discard_older_replies()
    {
        var file = File();
        var pin = file with { FileVersionId = Guid.NewGuid(), VersionNumber = 1 };
        var oldPin = new TaskCompletionSource<ManagedFileInventoryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldPage = new TaskCompletionSource<ManagedFileMetadataPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inventoryCalls = 0;
        var pinCalls = 0;
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => ++inventoryCalls == 2
                ? oldPage.Task : Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(file),
            nameof(IContextHubApiClient.GetManagedFileVersionAsync) => ++pinCalls == 1
                ? oldPin.Task : Task.FromResult<ManagedFileInventoryResult?>(pin),
            nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([pin], 25, (int)args[3]!, false)),
            nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(new EffectiveRightsResult("p", "reader", new(1, 1, 1, 1), [])),
            _ => null
        });
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        var pendingSelection = state.SelectAsync(file, pin.FileVersionId, versionsOffset: 25);
        var pendingRefresh = state.LoadAsync("p");
        try
        {
            await state.LoadAsync("p");
            state.Version.Should().Be(pin);
            state.VersionsOffset.Should().Be(25);
        }
        finally
        {
            oldPin.TrySetResult(null);
            oldPage.TrySetResult(new([], 25, 0, false));
            await Task.WhenAll(pendingSelection, pendingRefresh);
        }

        state.Files.Should().ContainSingle().Which.Should().Be(file);
        state.Version.Should().Be(pin);
        state.PinnedVersion.Should().BeTrue();
        state.VersionsOffset.Should().Be(25);
        pinCalls.Should().Be(2);
    }

    [Fact]
    public async Task Refresh_does_not_select_another_file_when_the_pinned_file_is_no_longer_visible()
    {
        var file = File();
        var other = File(Guid.NewGuid()) with { FileVersionId = Guid.NewGuid() };
        var pin = file with { FileVersionId = Guid.NewGuid(), VersionNumber = 1 };
        var visible = true;
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new(visible ? [file, other] : [other], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>((Guid)args[1]! == file.FileId ? file : other),
            nameof(IContextHubApiClient.GetManagedFileVersionAsync) => Task.FromResult<ManagedFileInventoryResult?>(pin),
            nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(new EffectiveRightsResult("p", "reader", new(1, 1, 1, 1), [])),
            _ => null
        });
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        await state.SelectAsync(file, pin.FileVersionId);
        visible = false;
        await state.LoadAsync("p");

        state.Files.Should().ContainSingle().Which.Should().Be(other);
        state.Selected.Should().BeNull();
        state.Version.Should().BeNull();
        await state.LoadAsync("p");
        state.Selected.Should().BeNull();
        state.Version.Should().BeNull();

        await state.SelectAsync(other);
        state.Version.Should().Be(other);
    }

    [Fact]
    public async Task Matching_project_alias_and_new_latest_version_should_preserve_version_reads()
    {
        var file = File();
        var latest = file with { ProjectId = "P", FileVersionId = Guid.NewGuid(), VersionNumber = 3 };
        var pinned = file with { ProjectId = "P" };
        var api = Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(latest),
            nameof(IContextHubApiClient.GetManagedFileVersionAsync) => Task.FromResult<ManagedFileInventoryResult?>(pinned),
            _ => null
        });
        using var state = new FileMetadataReadState(api);

        await state.LoadAsync("p");
        state.Version.Should().Be(latest);
        await state.SelectAsync(state.Selected!, pinned.FileVersionId);

        state.Selected.Should().Be(latest);
        state.Version.Should().Be(pinned);
        state.DetailUnavailable.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, "project")]
    [InlineData(false, "file")]
    [InlineData(true, "project")]
    [InlineData(true, "file")]
    [InlineData(true, "version")]
    public async Task Mismatched_file_metadata_should_not_publish_or_request_release_authority(bool pinned, string mismatch)
    {
        var file = File();
        var pin = Guid.NewGuid();
        var expected = pinned ? file with { FileVersionId = pin } : file;
        var wrong = mismatch switch
        {
            "project" => expected with { ProjectId = "different-project" },
            "file" => expected with { FileId = Guid.NewGuid() },
            "version" => expected with { FileVersionId = Guid.NewGuid() },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        var latest = file;
        var calls = new List<string>();
        var api = Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(latest),
            nameof(IContextHubApiClient.GetManagedFileVersionAsync) => Task.FromResult<ManagedFileInventoryResult?>(wrong),
            _ => null
        });
        ((FileReadApiProxy)(object)api).Observe = (method, _) => calls.Add(method);
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        state.Version.Should().Be(file);
        calls.Clear();
        if (!pinned) latest = wrong;

        await state.SelectAsync(file, pinned ? pin : null);
        await state.ReadContentMetadataAsync("synthetic", new TestFileAuthenticationState());
        await state.ReadAuditAsync(new TestFileAuthenticationState());

        state.Selected.Should().Be(file);
        state.Version.Should().BeNull();
        state.DetailUnavailable.Should().BeTrue();
        state.SelectionLoading.Should().BeFalse();
        state.Rights.Should().BeNull();
        state.ReleaseRequirement.Should().BeNull();
        if (pinned)
            calls.Should().Equal(nameof(IContextHubApiClient.GetManagedFileMetadataAsync), nameof(IContextHubApiClient.GetManagedFileVersionAsync));
        else
            calls.Should().Equal(nameof(IContextHubApiClient.GetManagedFileMetadataAsync));
    }

    [Theory]
    [InlineData("project")]
    [InlineData("file")]
    [InlineData("empty-id")]
    [InlineData("duplicate-id")]
    [InlineData("version-number")]
    [InlineData("offset")]
    [InlineData("limit")]
    [InlineData("count")]
    [InlineData("null-items")]
    [InlineData("null-row")]
    public async Task Invalid_history_page_should_keep_valid_pin_without_publishing_history(string mismatch)
    {
        var file = File();
        var pin = file with { FileVersionId = Guid.NewGuid() };
        var page = new ManagedFileMetadataPage([pin], 25, 25, false);
        var invalid = mismatch switch
        {
            "project" => page with { Items = [pin with { ProjectId = "other" }] },
            "file" => page with { Items = [pin with { FileId = Guid.NewGuid() }] },
            "empty-id" => page with { Items = [pin with { FileVersionId = Guid.Empty }] },
            "duplicate-id" => page with { Items = [pin, pin] },
            "version-number" => page with { Items = [pin with { VersionNumber = 0 }] },
            "offset" => page with { Offset = 0 },
            "limit" => page with { Limit = 24 },
            "count" => page with
            {
                Items = Enumerable.Range(1, 26)
                    .Select(number => pin with { FileVersionId = Guid.NewGuid(), VersionNumber = number }).ToArray()
            },
            "null-items" => page with { Items = null! },
            "null-row" => page with { Items = [null!] },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        var returnedPage = page;
        using var state = new FileMetadataReadState(Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(file),
            nameof(IContextHubApiClient.GetManagedFileVersionAsync) => Task.FromResult<ManagedFileInventoryResult?>(pin),
            nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => Task.FromResult<ManagedFileMetadataPage?>(
                (int)args[3]! == 0 ? new([file], 25, 0, true) : returnedPage),
            _ => null
        }));
        await state.LoadAsync("p");
        await state.SelectAsync(file, pin.FileVersionId, 25);
        state.Versions.Should().Be(page);
        state.VersionsOffset.Should().Be(25);

        returnedPage = invalid;
        await state.SelectAsync(file, pin.FileVersionId, 25);

        state.Version.Should().Be(pin);
        state.PinnedVersion.Should().BeTrue();
        state.DetailUnavailable.Should().BeFalse();
        state.SelectionError.Should().BeNull();
        state.Versions.Should().BeNull();
        state.VersionsOffset.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rendered_history_actions_use_only_the_current_file_page_and_exact_pin(bool pinUnavailable)
    {
        var first = File() with { FileName = "First file.txt" };
        var second = File(Guid.NewGuid()) with { FileName = "Second file.txt", FileVersionId = Guid.NewGuid() };
        var firstPin = first with { FileVersionId = Guid.NewGuid(), VersionNumber = 1 };
        var secondPin = second with { FileVersionId = Guid.NewGuid(), VersionNumber = 1 };
        var pinReads = new List<(Guid File, Guid Pin)>();
        var historyReads = new List<(Guid File, int Offset)>();
        var calls = 0;
        var api = Api((method, args) =>
        {
            calls++;
            return method switch
            {
                nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
                nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([first, second], 25, 0, false)),
                nameof(IContextHubApiClient.GetManagedFileMetadataAsync) =>
                    Task.FromResult<ManagedFileInventoryResult?>((Guid)args[1]! == first.FileId ? first : second),
                nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => ReadHistory((Guid)args[1]!, (int)args[3]!),
                nameof(IContextHubApiClient.GetManagedFileVersionAsync) => ReadPin((Guid)args[1]!, (Guid)args[2]!),
                _ => null
            };
        });
        using var services = await CreatePageServicesAsync(api, new TestFileAuthenticationState());
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Files>();
        await ClickAsync(Button(first.FileName));
        await ClickAsync(VersionButton(firstPin));
        var oldVersion = VersionButton(firstPin);
        var oldNext = Button("下一頁版本");
        var oldLatest = Button("檢視最新版本");

        await ClickAsync(Button(second.FileName));
        await AssertInertAsync(oldVersion);
        await AssertInertAsync(oldNext);
        await AssertInertAsync(oldLatest);
        await ClickAsync(VersionButton(secondPin));
        var next = Button("下一頁版本");
        await ClickAsync(next);
        await AssertInertAsync(next);
        await ClickAsync(Button("上一頁版本"));

        pinReads.Should().Equal((first.FileId, firstPin.FileVersionId), (second.FileId, secondPin.FileVersionId),
            (second.FileId, secondPin.FileVersionId), (second.FileId, secondPin.FileVersionId));
        historyReads.TakeLast(3).Should().Equal((second.FileId, 0), (second.FileId, 25), (second.FileId, 0));
        renderer.Elements().Any(element => element.Text.Contains("此固定版本目前不可讀", StringComparison.Ordinal)).Should().Be(pinUnavailable);
        renderer.Elements().Any(element => element.Text.Contains("（固定版本）", StringComparison.Ordinal)).Should().Be(!pinUnavailable);

        await ClickAsync(Button("檢視最新版本"));
        pinReads.Should().HaveCount(4);
        renderer.Elements().Should().Contain(element => element.Text.Contains("（最新）", StringComparison.Ordinal));

        Task<ManagedFileMetadataPage?> ReadHistory(Guid file, int offset)
        {
            historyReads.Add((file, offset));
            return Task.FromResult<ManagedFileMetadataPage?>(new(offset == 0 ? [file == first.FileId ? firstPin : secondPin] : [],
                25, offset, offset == 0));
        }

        Task<ManagedFileInventoryResult?> ReadPin(Guid file, Guid pin)
        {
            pinReads.Add((file, pin));
            var matching = file == first.FileId ? firstPin : secondPin;
            return Task.FromResult<ManagedFileInventoryResult?>(pin != matching.FileVersionId || file == second.FileId && pinUnavailable
                ? null : matching);
        }

        WorkItemEditorElement Button(string label) => renderer.Elements().Single(element =>
            element.Tag == "button" && element.Text.Trim() == label);

        WorkItemEditorElement VersionButton(ManagedFileInventoryResult pin) => renderer.Elements().Single(element =>
            element.Tag == "button" && element.Text.Contains(pin.FileVersionId.ToString("D"), StringComparison.Ordinal));

        Task ClickAsync(WorkItemEditorElement element) => renderer.DispatchAsync(element, "onclick", new MouseEventArgs());

        async Task AssertInertAsync(WorkItemEditorElement element)
        {
            var previousCalls = calls;
            // Invoke the captured rendered callback even if the renderer retired its event ID.
            await renderer.Dispatcher.InvokeAsync(() => element.Attribute("onclick") switch
            {
                EventCallback<MouseEventArgs> typed => typed.InvokeAsync(new MouseEventArgs()),
                EventCallback callback => callback.InvokeAsync(new MouseEventArgs()),
                MulticastDelegate callback => new EventCallbackWorkItem(callback).InvokeAsync(new MouseEventArgs()),
                _ => throw new InvalidOperationException("Expected a captured rendered callback.")
            });
            calls.Should().Be(previousCalls);
        }
    }

    [Fact]
    public async Task Transient_history_failure_can_retry_the_same_page_without_losing_the_pinned_version()
    {
        var file = File();
        var pin = file with { FileVersionId = Guid.NewGuid(), VersionNumber = 1 };
        var authentication = new TestFileAuthenticationState();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var historyReads = new List<(int Offset, DashboardExportAccount Account)>();
        var pinReads = new List<Guid>();
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(file),
            nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => ReadHistory((int)args[3]!, (DashboardExportAccount)args[4]!),
            nameof(IContextHubApiClient.GetManagedFileVersionAsync) => ReadPin((Guid)args[2]!),
            _ => null
        });
        using var services = await CreatePageServicesAsync(api, authentication);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Files>();
        await ClickAsync(file.FileName);
        var pinButton = renderer.Elements().Single(element =>
            element.Tag == "button" && element.Text.Contains(pin.FileVersionId.ToString("D"), StringComparison.Ordinal));
        await renderer.DispatchAsync(pinButton, "onclick", new MouseEventArgs());
        await ClickAsync("下一頁版本");

        renderer.Elements().Should().Contain(element => element.Text.Contains("（固定版本）", StringComparison.Ordinal));
        renderer.Elements().Should().Contain(element => element.Text.Contains("版本歷史暫時無法讀取", StringComparison.Ordinal));
        await ClickAsync("重試版本歷史");

        historyReads.TakeLast(2).Should().Equal((25, account), (25, account));
        pinReads.Should().Equal(pin.FileVersionId, pin.FileVersionId, pin.FileVersionId);
        renderer.Elements().Should().Contain(element => element.Tag == "span" && Regex.IsMatch(element.Text, @"本頁起點\s+25"));
        renderer.Elements().Should().NotContain(element => element.Tag == "button" && element.Text.Trim() == "重試版本歷史");

        Task<ManagedFileMetadataPage?> ReadHistory(int offset, DashboardExportAccount readAccount)
        {
            historyReads.Add((offset, readAccount));
            if (offset == 25 && historyReads.Count(read => read.Offset == 25) == 1)
                return Task.FromException<ManagedFileMetadataPage?>(new HttpRequestException("Synthetic interruption",
                    null, HttpStatusCode.ServiceUnavailable));
            return Task.FromResult<ManagedFileMetadataPage?>(new(offset == 0 ? [pin] : [], 25, offset, offset == 0));
        }

        Task<ManagedFileInventoryResult?> ReadPin(Guid versionId)
        {
            pinReads.Add(versionId);
            return Task.FromResult<ManagedFileInventoryResult?>(pin);
        }

        Task ClickAsync(string label) => renderer.DispatchAsync(renderer.Elements().Single(element =>
            element.Tag == "button" && element.Text.Trim() == label), "onclick", new MouseEventArgs());
    }

    [Fact]
    public async Task Project_discovery_failure_can_be_retried_on_the_same_files_page()
    {
        var discovered = new ProjectInformationListItem(new(Guid.NewGuid(), "other", "other", "", DateTimeOffset.UnixEpoch), 0);
        var authentication = new TestFileAuthenticationState();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var accounts = new List<DashboardExportAccount>();
        var inventoryScopes = new List<string>();
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Discover((DashboardExportAccount)args[1]!),
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => ReadPage((string)args[0]!),
            _ => null
        });
        using var services = await CreatePageServicesAsync(api, authentication);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<Files>();
            renderer.Elements().Should().Contain(element => element.Text.Trim() == "無法載入專案清單");
            renderer.Elements().Should().NotContain(element => element.Text.Trim() == "本頁沒有可見檔案");
            renderer.Elements().Should().Contain(element => element.Tag == "select" && element.Disabled);
            inventoryScopes.Should().BeEmpty();

            var retry = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "重試");
            await renderer.DispatchAsync(retry, "onclick", new MouseEventArgs());

            accounts.Should().Equal(account, account);
            inventoryScopes.Should().Equal("p");
            renderer.Elements().Should().NotContain(element => element.Text.Trim() == "無法載入專案清單");
            renderer.Elements().Should().Contain(element => element.Text.Trim() == "本頁沒有可見檔案");
            renderer.Elements().Should().Contain(element => element.Tag == "option" && (string?)element.Attribute("value") == "other");
            var select = renderer.Elements().Single(element => element.Tag == "select" && (string?)element.Attribute("value") == "p");
            await renderer.DispatchAsync(select, "onchange", new ChangeEventArgs { Value = "other" });
            var refresh = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "刷新");
            await renderer.DispatchAsync(refresh, "onclick", new MouseEventArgs());
            accounts.Should().HaveCount(2);
            inventoryScopes.Should().Equal("p", "other", "other");
        }
        finally
        {
            await renderer.DisposeRendererAsync();
        }

        Task<IReadOnlyList<ProjectInformationListItem>> Discover(DashboardExportAccount requestAccount)
        {
            accounts.Add(requestAccount);
            return accounts.Count == 1
                ? Task.FromException<IReadOnlyList<ProjectInformationListItem>>(new HttpRequestException("Temporary failure.", null, HttpStatusCode.ServiceUnavailable))
                : Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([discovered]);
        }

        Task<ManagedFileMetadataPage?> ReadPage(string projectId)
        {
            inventoryScopes.Add(projectId);
            return Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 0, false));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_project_discovery_cannot_replace_the_current_accounts_files_scope(bool fail)
    {
        var authentication = new TestFileAuthenticationState();
        var firstAccount = await DashboardExportAccount.RequireAsync(authentication);
        var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousRead = new TaskCompletionSource<IReadOnlyList<ProjectInformationListItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accounts = new List<DashboardExportAccount>();
        var inventoryCalls = 0;
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Discover((DashboardExportAccount)args[1]!),
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => ReadPage(),
            _ => null
        });
        using var services = await CreatePageServicesAsync(api, authentication);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            var mounted = renderer.MountAsync<Files>();
            await firstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await renderer.Dispatcher.InvokeAsync(authentication.SwitchAccount);
            await renderer.FlushAsync();
            var currentAccount = await DashboardExportAccount.RequireAsync(authentication);
            accounts.Should().Equal(firstAccount, currentAccount);

            if (fail)
                previousRead.SetException(new HttpRequestException("Previous account failed."));
            else
                previousRead.SetResult([Project("previous-project")]);
            await mounted.WaitAsync(TimeSpan.FromSeconds(5));

            var elements = renderer.Elements();
            elements.Should().Contain(element => element.Tag == "option" && (string?)element.Attribute("value") == "current-project");
            elements.Should().NotContain(element => (string?)element.Attribute("value") == "previous-project");
            elements.Should().NotContain(element => element.Text.Trim() == "無法載入專案清單");
            inventoryCalls.Should().Be(1);
        }
        finally
        {
            previousRead.TrySetCanceled();
            await renderer.DisposeRendererAsync();
        }

        Task<IReadOnlyList<ProjectInformationListItem>> Discover(DashboardExportAccount account)
        {
            accounts.Add(account);
            if (account != firstAccount)
                return Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([Project("current-project")]);

            firstReadStarted.TrySetResult();
            return previousRead.Task;
        }

        Task<ManagedFileMetadataPage?> ReadPage()
        {
            inventoryCalls++;
            return Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 0, false));
        }

        static ProjectInformationListItem Project(string id) => new(new(Guid.NewGuid(), id, id, "", DateTimeOffset.UnixEpoch), 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_inventory_cannot_replace_the_current_accounts_same_project_or_start_a_legacy_read(bool unsupported)
    {
        var authentication = new TestFileAuthenticationState();
        var previousAccount = await DashboardExportAccount.RequireAsync(authentication);
        var previousFile = File() with { FileName = "previous-circuit.txt" };
        var currentFile = File(Guid.NewGuid()) with { FileName = "current-circuit.txt" };
        var firstPageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousPage = new TaskCompletionSource<ManagedFileMetadataPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pages = new List<(string Project, DashboardExportAccount Account)>();
        var fallback = new List<(string Project, DashboardExportAccount Account)>();
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => ReadPage((string)args[0]!, (DashboardExportAccount)args[3]!),
            nameof(IContextHubApiClient.GetManagedFilesAsync) => ReadLegacy((string)args[0]!, (DashboardExportAccount)args[2]!),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(currentFile),
            nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([currentFile], 25, 0, false)),
            _ => null
        });
        using var services = await CreatePageServicesAsync(api, authentication);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            var mounted = renderer.MountAsync<Files>();
            await firstPageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await renderer.Dispatcher.InvokeAsync(authentication.SwitchAccount);
            await renderer.FlushAsync();
            var currentAccount = await DashboardExportAccount.RequireAsync(authentication);
            pages.Should().Equal(("p", previousAccount), ("p", currentAccount));
            fallback.Should().Equal(("p", currentAccount));

            previousPage.SetResult(unsupported ? null : new([previousFile], 25, 0, false));
            await mounted.WaitAsync(TimeSpan.FromSeconds(5));
            await renderer.FlushAsync();

            renderer.Elements().Should().Contain(element => element.Text.Trim() == currentFile.FileName);
            renderer.Elements().Should().NotContain(element => element.Text.Contains(previousFile.FileName, StringComparison.Ordinal));
            fallback.Should().Equal(("p", currentAccount));
        }
        finally
        {
            previousPage.TrySetCanceled();
            await renderer.DisposeRendererAsync();
        }

        Task<ManagedFileMetadataPage?> ReadPage(string project, DashboardExportAccount account)
        {
            pages.Add((project, account));
            if (account != previousAccount) return Task.FromResult<ManagedFileMetadataPage?>(null);
            firstPageStarted.SetResult();
            return previousPage.Task;
        }

        Task<IReadOnlyList<ManagedFileInventoryResult>> ReadLegacy(string project, DashboardExportAccount account)
        {
            fallback.Add((project, account));
            return Task.FromResult<IReadOnlyList<ManagedFileInventoryResult>>([currentFile]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inventory_refresh_retains_rows_after_a_server_error_only_for_the_same_account(bool changeAccount)
    {
        var authentication = new TestFileAuthenticationState();
        var file = File();
        var query = 0;
        using var state = new FileMetadataReadState(Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => ++query == 1
                ? Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false))
                : Task.FromException<ManagedFileMetadataPage?>(new HttpRequestException("Temporary failure.", null, HttpStatusCode.ServiceUnavailable)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(file),
            nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            _ => null
        }), authentication);
        await state.LoadAsync("p");
        state.Files.Should().ContainSingle();
        if (changeAccount) authentication.UserId = Guid.NewGuid();

        await state.LoadAsync("p");

        state.Files.Should().HaveCount(changeAccount ? 0 : 1);
        state.Error.Should().NotBeNull();
    }

    [Theory]
    [InlineData(TenantUserRole.Member)]
    [InlineData(TenantUserRole.Admin)]
    public async Task Rendered_files_page_should_show_authorized_page_and_history_without_total_or_active_release(TenantUserRole role)
    {
        var file = File() with { Classification = FileClassification.Quarantined, Lifecycle = FileVersionLifecycle.Quarantined };
        var releaseReads = 0;
        var api = Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, true)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(file),
            nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
            nameof(IContextHubApiClient.GetStepUpRequirementAsync) => ReadReleaseRequirementAsync(),
            _ => null
        });
        var html = WebUtility.HtmlDecode(await RenderAsync(api, new TestFileAuthenticationState { Role = role }));
        html.Should().Contain("本頁可見檔案").And.Contain("本頁搜尋符合 1 筆");
        html.Should().Contain("版本中繼資料（唯讀）").And.Contain(file.FileVersionId.ToString());
        html.Should().Contain("aria-label=\"版本歷史分頁\"");
        html.Should().Contain("id=\"managed-file-upload\"");
        if (role == TenantUserRole.Member)
        {
            html.Should().NotContain("要求解除隔離").And.NotContain("file-security-findings-title")
                .And.NotContain("id=\"quarantine-review\"");
            releaseReads.Should().Be(0);
        }
        else
        {
            html.Should().Contain("只有分類與生命週期皆為隔離中的檔案版本可申請覆核")
                .And.Contain("核准後仍會維持隔離")
                .And.MatchRegex(@"<button[^>]*disabled[^>]*>\s*要求解除隔離")
                .And.Contain("file-security-findings-title").And.Contain("id=\"quarantine-review\"");
            releaseReads.Should().Be(1);
        }
        html.Should().NotContain("pre-signed").And.NotContain("s3://");

        Task<StepUpAuthorizationResult?> ReadReleaseRequirementAsync()
        {
            releaseReads++;
            return Task.FromResult<StepUpAuthorizationResult?>(null);
        }
    }

    [Theory]
    [InlineData("p", null, true)]
    [InlineData("P", null, true)]
    [InlineData("other", null, false)]
    [InlineData("", null, false)]
    [InlineData(" ", null, false)]
    [InlineData("p", "2a31dba5-6096-4780-82bd-fcf7a56a7861", false)]
    [InlineData("p", "", false)]
    [InlineData("p", "synthetic reader", false)]
    public async Task Download_form_requires_rights_from_the_current_project_and_account_and_keeps_pinned_metadata(
        string returnedProject, string? returnedPrincipal, bool showDownload)
    {
        var file = File();
        var pin = file with { FileVersionId = Guid.NewGuid(), VersionNumber = 1 };
        var rightsProject = file.ProjectId;
        var authentication = new TestFileAuthenticationState();
        var rightsPrincipal = authentication.UserId.ToString("D");
        var api = Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(file),
            nameof(IContextHubApiClient.GetManagedFileVersionAsync) => Task.FromResult<ManagedFileInventoryResult?>(pin),
            nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([pin], 25, 0, false)),
            nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(new EffectiveRightsResult(
                rightsProject, rightsPrincipal, new(1, 1, 1, 1), [new("download", true, "fixture", [], "Synthetic download decision")])),
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
            _ => null
        });
        using var services = await CreatePageServicesAsync(api, authentication);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<Files>();
            var automaticSelection = renderer.Elements().SingleOrDefault(element =>
                Equals(element.Attribute("id"), "managed-file-download"));
            automaticSelection.Should().NotBeNull("the automatically selected latest version already has download permission");
            automaticSelection!.Attribute("method").Should().Be("post");
            automaticSelection.Attribute("action").Should().Be($"/files/{file.FileId:D}/versions/{file.FileVersionId:D}/download");

            rightsProject = returnedProject;
            rightsPrincipal = returnedPrincipal ?? rightsPrincipal;
            var pinButton = renderer.Elements().Single(element => element.Tag == "button" &&
                element.Text.Contains(pin.FileVersionId.ToString("D"), StringComparison.Ordinal));
            await renderer.DispatchAsync(pinButton, "onclick", new MouseEventArgs());

            var elements = renderer.Elements();
            elements.Should().Contain(element => element.Tag == "dd" && element.Text.Trim() == pin.FileVersionId.ToString("D"));
            elements.Should().Contain(element => element.Tag == "dd" && element.Text.Contains("固定版本"));
            var form = elements.SingleOrDefault(element => Equals(element.Attribute("id"), "managed-file-download"));
            if (showDownload)
            {
                form.Should().NotBeNull();
                form!.Attribute("action").Should().Be($"/files/{file.FileId:D}/versions/{pin.FileVersionId:D}/download");
            }
            else
            {
                form.Should().BeNull();
                elements.Should().Contain(element => element.Tag == "p" && element.Text.Contains("有效權限資料未知"));
            }
        }
        finally
        {
            await renderer.DisposeRendererAsync();
        }
    }

    [Fact]
    public async Task File_detail_retry_scope_changes_when_a_new_query_reuses_the_same_inventory_item()
    {
        var file = File();
        var authentication = new TestFileAuthenticationState();
        var status = HttpStatusCode.ServiceUnavailable;
        var api = Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.SearchFileMetadataPageAsync) =>
                Task.FromResult<ManagedFileMetadataPage?>(new([file], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) =>
                Task.FromException<ManagedFileInventoryResult?>(new HttpRequestException("private synthetic diagnostic", null, status)),
            _ => null
        });
        using var state = new FileMetadataReadState(api, authentication);

        await state.SearchAsync(file.ProjectId, "first query", authentication);
        var oldGeneration = state.SelectionGeneration;
        state.Selected.Should().BeSameAs(file);
        state.SelectionRetryable.Should().BeTrue();
        state.SelectionError.Should().Contain("503").And.NotContain("private synthetic diagnostic");

        await state.SearchAsync(file.ProjectId, "second query", authentication);
        state.Selected.Should().BeSameAs(file);
        state.SelectionGeneration.Should().BeGreaterThan(oldGeneration);
        state.SelectionRetryable.Should().BeTrue();

        status = HttpStatusCode.Forbidden;
        await state.SelectAsync(file);
        state.PermissionDenied.Should().BeTrue();
        state.SelectionRetryable.Should().BeFalse();
        state.Selected.Should().BeNull();
        state.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task Page_summary_follows_search_and_pagination_while_project_summary_keeps_its_scope()
    {
        var clean = File();
        var isolated = File(Guid.NewGuid()) with
        {
            FileName = "Isolated.zip",
            Classification = FileClassification.Quarantined,
            Lifecycle = FileVersionLifecycle.Quarantined,
            NeedsRescan = true,
            OpenSecurityFindings = 3
        };
        var summaryCalls = 0;
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => (int)args[2]! == 0
                ? Task.FromResult<ManagedFileMetadataPage?>(new([clean, isolated], 25, 0, true))
                : Task.FromResult<ManagedFileMetadataPage?>(new([isolated], 25, 25, false)),
            nameof(IContextHubApiClient.GetManagedFileDlpSummaryAsync) => Summary(),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(clean),
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
            _ => null
        });
        using var services = await CreatePageServicesAsync(api);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<Files>();
            Counts().Should().Equal("120", "9", "13", "7", "2", "1", "1", "3");

            var search = renderer.Elements().Single(element =>
                element.Attribute("placeholder") is string placeholder && placeholder.StartsWith("僅篩選本頁", StringComparison.Ordinal));
            await renderer.DispatchAsync(search, "oninput", new ChangeEventArgs { Value = clean.FileName });
            Counts().Should().Equal("120", "9", "13", "7", "1", "0", "0", "0");
            renderer.Elements().Where(element => element.Tag == "button")
                .Should().NotContain(element => element.Text == isolated.FileName);

            var next = renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == "下一頁檔案");
            await renderer.DispatchAsync(next, "onclick", new MouseEventArgs());
            Counts().Should().Equal("120", "9", "13", "7", "0", "0", "0", "0");
            summaryCalls.Should().Be(1);
        }
        finally
        {
            await renderer.DisposeRendererAsync();
        }

        IEnumerable<string> Counts() => renderer.Elements().Where(element => element.Tag == "strong").Take(8).Select(element => element.Text.Trim());

        Task<ManagedFileDlpSummary?> Summary()
        {
            summaryCalls++;
            return Task.FromResult<ManagedFileDlpSummary?>(new(120, 9, 13, 7));
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "private-origin")]
    [InlineData(HttpStatusCode.NotFound, "private-origin")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "private-origin")]
    [InlineData(HttpStatusCode.OK, "{invalid-json private-origin")]
    [InlineData(HttpStatusCode.OK, "{\"visibleLatestVersions\":1,\"quarantined\":0,\"needsRescan\":0}")]
    [InlineData(HttpStatusCode.OK, "{\"visibleLatestVersions\":1,\"quarantined\":2,\"needsRescan\":0,\"initialPending\":0}")]
    public async Task Switching_project_clears_counters_when_new_summary_is_unavailable(HttpStatusCode status, string payload)
    {
        using var handler = new MetadataHandler(_ => new StringContent(payload, System.Text.Encoding.UTF8, "application/json"), status);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var client = new ContextHubApiClient(http);
        var other = new ProjectInformationListItem(new(Guid.NewGuid(), "other", "other", "Synthetic project", DateTimeOffset.UnixEpoch), 0);
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([other]),
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileDlpSummaryAsync) => (string)args[0]! == "p"
                ? Task.FromResult<ManagedFileDlpSummary?>(new(121, 1, 2, 1))
                : client.GetManagedFileDlpSummaryAsync((string)args[0]!, (DashboardExportAccount)args[1]!, (CancellationToken)args[2]!),
            _ => null
        });
        using var services = await CreatePageServicesAsync(api);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<Files>();
            renderer.Elements().Should().Contain(element => element.Tag == "strong" && element.Text.Trim() == "121");
            var select = renderer.Elements().Single(element => element.Tag == "select" && (string?)element.Attribute("value") == "p");
            await renderer.DispatchAsync(select, "onchange", new ChangeEventArgs { Value = "other" });

            var elements = renderer.Elements();
            elements.Should().NotContain(element => (string?)element.Attribute("aria-label") == "本專案 DLP 摘要");
            elements.Should().NotContain(element => element.Tag == "strong" && element.Text.Trim() == "121");
            elements.Should().Contain(element => element.Text.Contains("專案 DLP 摘要無法取得", StringComparison.Ordinal));
            elements.Should().NotContain(element => element.Text.Contains("private-origin", StringComparison.Ordinal));
            handler.Requests.Should().ContainSingle().Which.Uri.PathAndQuery.Should().Be("/api/files/dlp-summary?projectId=other");
        }
        finally
        {
            await renderer.DisposeRendererAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dlp_summary_ignores_previous_project_completion_after_scope_change(bool error)
    {
        var stale = new TaskCompletionSource<ManagedFileDlpSummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken staleToken = default;
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileDlpSummaryAsync) => (string)args[0]! == "p"
                ? Previous((CancellationToken)args[1]!)
                : Task.FromResult<ManagedFileDlpSummary?>(new(7, 1, 2, 1)),
            _ => null
        });
        using var state = new FileMetadataReadState(api);
        var old = state.LoadAsync("p", refreshDlpSummary: true);
        state.DlpSummaryLoading.Should().BeTrue();
        await state.LoadAsync("other", refreshDlpSummary: true);
        staleToken.IsCancellationRequested.Should().BeTrue();
        if (error) stale.SetException(new HttpRequestException("old-provider", null, HttpStatusCode.ServiceUnavailable));
        else stale.SetResult(new(88, 2, 4, 2));
        await old;

        state.DlpSummary.Should().Be(new ManagedFileDlpSummary(7, 1, 2, 1));
        state.DlpSummaryLoading.Should().BeFalse();

        Task<ManagedFileDlpSummary?> Previous(CancellationToken token)
        {
            staleToken = token;
            return stale.Task;
        }
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("search")]
    [InlineData("legacy-owner")]
    public async Task Dlp_summary_uses_the_inventory_account_without_ambient_http_context(string entryPoint)
    {
        var legacy = entryPoint == "legacy-owner";
        var signedIn = new TestFileAuthenticationState();
        AuthenticationStateProvider authentication = legacy ? new NamedFileOwnerAuthenticationState() : signedIn;
        var account = legacy ? null : await DashboardExportAccount.RequireAsync(signedIn);
        var summary = new ManagedFileDlpSummary(7, 1, 2, 1);
        using var responses = new MetadataHandler(request =>
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var supplied).Should().Be(!legacy);
            supplied.Should().Be(account);
            request.Headers.Contains("X-ContextHub-Act-As-TenantId").Should().Be(!legacy);
            request.Headers.Contains("X-ContextHub-Act-As-UserId").Should().Be(!legacy);
            if (account is not null)
            {
                request.Headers.GetValues("X-ContextHub-Act-As-TenantId").Should().Equal(account.TenantId.ToString("D"));
                request.Headers.GetValues("X-ContextHub-Act-As-UserId").Should().Equal(account.UserId.ToString("D"));
            }
            return request.RequestUri!.AbsolutePath == "/api/files/dlp-summary"
                ? JsonContent.Create(summary)
                : JsonContent.Create(new ManagedFileMetadataPage([], 25, 0, false));
        });
        using var actAs = new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = responses };
        using var http = new HttpClient(actAs) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var state = new FileMetadataReadState(new ContextHubApiClient(http), authentication);

        if (entryPoint == "search")
            await state.SearchAsync("team/one", "Synthetic", authentication, refreshDlpSummary: true);
        else
            await state.LoadAsync("team/one", refreshDlpSummary: true);

        state.DlpSummary.Should().Be(summary);
        responses.Requests.Should().HaveCount(2);
        responses.Requests[1].Method.Should().Be(HttpMethod.Get);
        responses.Requests[1].Uri.PathAndQuery.Should().Be("/api/files/dlp-summary?projectId=team%2Fone");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dlp_summary_rejects_an_old_account_reply_in_the_same_project(bool reload)
    {
        var authentication = new TestFileAuthenticationState();
        var previousAccount = await DashboardExportAccount.RequireAsync(authentication);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<ManagedFileDlpSummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = new ManagedFileDlpSummary(7, 1, 2, 1);
        var accounts = new List<DashboardExportAccount>();
        CancellationToken previousToken = default;
        using var state = new FileMetadataReadState(Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileDlpSummaryAsync) => ReadSummary((DashboardExportAccount)args[1]!, (CancellationToken)args[2]!),
            _ => null
        }), authentication);
        var prior = state.LoadAsync("p", refreshDlpSummary: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        authentication.SwitchAccount();
        var nextAccount = await DashboardExportAccount.RequireAsync(authentication);

        if (reload) await state.LoadAsync("p", refreshDlpSummary: true);
        pending.SetResult(new(88, 2, 4, 2));
        await prior.WaitAsync(TimeSpan.FromSeconds(5));

        state.DlpSummary.Should().Be(reload ? expected : null);
        state.DlpSummaryLoading.Should().BeFalse();
        previousToken.IsCancellationRequested.Should().Be(reload);
        DashboardExportAccount[] expectedAccounts = reload ? [previousAccount, nextAccount] : [previousAccount];
        accounts.Should().Equal(expectedAccounts);

        Task<ManagedFileDlpSummary?> ReadSummary(DashboardExportAccount account, CancellationToken token)
        {
            accounts.Add(account);
            if (account != previousAccount) return Task.FromResult<ManagedFileDlpSummary?>(expected);
            previousToken = token;
            started.TrySetResult();
            return pending.Task;
        }
    }

    [Fact]
    public async Task Same_project_inventory_without_summary_refresh_drops_the_previous_accounts_summary()
    {
        var authentication = new TestFileAuthenticationState();
        var summaryReads = 0;
        using var state = new FileMetadataReadState(Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileDlpSummaryAsync) => Summary(),
            _ => null
        }), authentication);
        await state.LoadAsync("p", refreshDlpSummary: true);
        state.DlpSummary.Should().NotBeNull();
        authentication.SwitchAccount();

        await state.LoadAsync("p");

        state.DlpSummary.Should().BeNull();
        state.DlpSummaryLoading.Should().BeFalse();
        summaryReads.Should().Be(1);

        Task<ManagedFileDlpSummary?> Summary()
        {
            summaryReads++;
            return Task.FromResult<ManagedFileDlpSummary?>(new(7, 1, 2, 1));
        }
    }

    [Fact]
    public async Task Rendered_legacy_page_should_explain_unknown_paging_and_not_enable_next()
    {
        var api = Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(null),
            nameof(IContextHubApiClient.GetManagedFilesAsync) => Task.FromResult<IReadOnlyList<ManagedFileInventoryResult>>([]),
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
            _ => null
        });
        var html = WebUtility.HtmlDecode(await RenderAsync(api));
        html.Should().Contain("範圍可能不完整，分頁與總數未知");
        html.Should().MatchRegex(@"<button[^>]*disabled[^>]*>\s*下一頁檔案");
    }

    [Fact]
    public async Task Disclosure_client_keeps_purpose_in_post_body_and_audit_in_scoped_get()
    {
        var row = File(); using var handler = new DisclosureHandler(row);
        var account = await DashboardExportAccount.RequireAsync(new TestFileAuthenticationState());
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var client = new ContextHubApiClient(http);
        (await client.ReadFileContentMetadataAsync("p", row.FileId, row.FileVersionId, "synthetic-use", account, default))!.FileVersionId.Should().Be(row.FileVersionId);
        (await client.ReadFileAuditAsync("p", row.FileId, row.FileVersionId, 25, 50, account, default))!.PurposeMasked.Should().BeTrue();
        handler.Requests[0].Method.Should().Be(HttpMethod.Post); handler.Requests[0].Uri.Query.Should().BeEmpty();
        handler.Requests[0].Body.Should().Contain("synthetic-use").And.Contain("projectId");
        handler.Accounts.Should().Equal(account, account);
        handler.Requests[1].Method.Should().Be(HttpMethod.Get); handler.Requests[1].Uri.Query.Should().Contain("offset=50").And.Contain("projectId=p");
    }

    [Theory]
    [InlineData(false, false, "scope")]
    [InlineData(false, true, "scope")]
    [InlineData(true, false, "scope")]
    [InlineData(true, true, "scope")]
    [InlineData(false, false, "version")]
    [InlineData(false, true, "version")]
    [InlineData(true, false, "version")]
    [InlineData(true, true, "version")]
    [InlineData(false, false, "dispose")]
    [InlineData(false, true, "dispose")]
    [InlineData(true, false, "dispose")]
    [InlineData(true, true, "dispose")]
    public async Task Disclosure_success_or_error_cannot_outlive_scope_pin_or_disposal(bool audit, bool error, string change)
    {
        var row = File(); var oldEntry = Guid.NewGuid(); var newEntry = Guid.NewGuid();
        var contentGate = new TaskCompletionSource<ManagedFileContentMetadata?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auditGate = new TaskCompletionSource<ManagedFileAuditPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingOld = true; CancellationToken token = default;
        var api = DisclosureApi(row, (method, args) =>
        {
            token = (CancellationToken)args[^1]!;
            if (method == nameof(IContextHubApiClient.ReadFileContentMetadataAsync))
                return pendingOld ? contentGate.Task : Task.FromResult<ManagedFileContentMetadata?>(new((Guid)args[1]!, (Guid)args[2]!, 42, new string('b', 64)));
            return pendingOld ? auditGate.Task : Task.FromResult<ManagedFileAuditPage?>(new((Guid)args[1]!, (Guid)args[2]!, [new(newEntry, FileOperation.Download, DateTimeOffset.UnixEpoch)], 25, 0, false));
        });
        using var state = new FileMetadataReadState(api); await state.LoadAsync("p");
        var old = audit ? state.ReadAuditAsync(new TestFileAuthenticationState()) : state.ReadContentMetadataAsync("synthetic", new TestFileAuthenticationState());
        var oldToken = token; pendingOld = false;
        if (change == "scope") await state.LoadAsync("other");
        else if (change == "version") await state.SelectAsync(state.Selected!, Guid.NewGuid());
        else state.Dispose();
        oldToken.IsCancellationRequested.Should().BeTrue(); state.ContentMetadata.Should().BeNull(); state.Audit.Should().BeNull();
        if (change != "dispose")
        {
            if (audit) await state.ReadAuditAsync(new TestFileAuthenticationState()); else await state.ReadContentMetadataAsync("synthetic", new TestFileAuthenticationState());
        }
        if (audit)
        {
            if (error) auditGate.SetException(new HttpRequestException("private-marker"));
            else auditGate.SetResult(new(row.FileId, row.FileVersionId, [new(oldEntry, FileOperation.Read, DateTimeOffset.UnixEpoch)], 25, 0, false));
        }
        else
        {
            if (error) contentGate.SetException(new HttpRequestException("private-marker"));
            else contentGate.SetResult(new(row.FileId, row.FileVersionId, 999, new string('a', 64)));
        }
        await old;
        state.ContentError.Should().BeNull(); state.AuditError.Should().BeNull();
        if (change == "dispose") { state.ContentMetadata.Should().BeNull(); state.Audit.Should().BeNull(); }
        else if (audit) state.Audit!.Items.Single().AuditId.Should().Be(newEntry);
        else state.ContentMetadata!.ContentSha256.Should().Be(new string('b', 64));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task Disclosure_response_or_failure_is_discarded_after_account_or_session_change(bool audit, bool error, bool sameUser)
    {
        var row = File();
        var authentication = new TestFileAuthenticationState();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var content = new TaskCompletionSource<ManagedFileContentMetadata?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new TaskCompletionSource<ManagedFileAuditPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = DisclosureApi(row, (method, args) =>
        {
            ((DashboardExportAccount)args[^2]!).Should().Be(account);
            return method == nameof(IContextHubApiClient.ReadFileAuditAsync) ? history.Task : (object)content.Task;
        });
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        var pending = audit ? state.ReadAuditAsync(authentication) : state.ReadContentMetadataAsync("synthetic", authentication);
        if (sameUser) authentication.SessionId = Guid.NewGuid();
        else authentication.UserId = Guid.NewGuid();
        if (audit)
        {
            if (error) history.SetException(new HttpRequestException("private-audit-failure"));
            else history.SetResult(new(row.FileId, row.FileVersionId, [], 25, 0, false));
        }
        else
        {
            if (error) content.SetException(new HttpRequestException("private-content-failure"));
            else content.SetResult(new(row.FileId, row.FileVersionId, 42, new string('a', 64)));
        }
        await pending;
        state.Audit.Should().BeNull();
        state.ContentMetadata.Should().BeNull();
        state.AuditError.Should().BeNull();
        state.ContentError.Should().BeNull();
        state.AuditLoading.Should().BeFalse();
        state.ContentLoading.Should().BeFalse();
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wrong_pin_disclosure_is_unavailable_not_accepted_metadata_or_an_empty_audit(bool audit)
    {
        var row = File();
        var api = DisclosureApi(row, (method, _) => method == nameof(IContextHubApiClient.ReadFileContentMetadataAsync)
            ? (object)Task.FromResult<ManagedFileContentMetadata?>(new(Guid.NewGuid(), row.FileVersionId, 123, new string('a', 64)))
            : Task.FromResult<ManagedFileAuditPage?>(new(Guid.NewGuid(), row.FileVersionId, [], 25, 0, false)));
        using var state = new FileMetadataReadState(api); await state.LoadAsync("p");
        if (audit) { await state.ReadAuditAsync(new TestFileAuthenticationState()); state.Audit.Should().BeNull(); state.AuditError.Should().NotBeNull(); }
        else { await state.ReadContentMetadataAsync("synthetic", new TestFileAuthenticationState()); state.ContentMetadata.Should().BeNull(); state.ContentError.Should().NotBeNull(); }
    }

    [Theory]
    [InlineData("null-entry", "稽核資料不可用", false)]
    [InlineData("duplicate", "稽核資料不可用", false)]
    [InlineData("unavailable", "稽核暫時無法讀取", true)]
    [InlineData("forbidden", "需要既有稽核讀取資格", false)]
    public async Task File_audit_retries_the_failed_page_only_after_a_transient_failure(
        string failure, string expectedError, bool retrySamePage)
    {
        var file = File();
        var authentication = new TestFileAuthenticationState();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var pageSize = FileMetadataReadState.PageSize;
        var firstPage = Enumerable.Range(0, pageSize).Select(index =>
            new ManagedFileAuditEntry(Guid.NewGuid(), FileOperation.Download, DateTimeOffset.UnixEpoch.AddSeconds(-index))).ToArray();
        var entry = firstPage[0];
        var offsets = new List<int>();
        var api = DisclosureApi(file, (method, args) =>
        {
            method.Should().Be(nameof(IContextHubApiClient.ReadFileAuditAsync));
            args.Take(4).Should().Equal("p", file.FileId, file.FileVersionId, pageSize);
            args[5].Should().Be(account);
            var offset = (int)args[4]!;
            offsets.Add(offset);
            if (offsets.Count == 2)
            {
                if (failure == "unavailable")
                    throw new HttpRequestException("Synthetic unavailable response.", null, HttpStatusCode.ServiceUnavailable);
                if (failure == "forbidden")
                    throw new HttpRequestException("Synthetic forbidden response.", null, HttpStatusCode.Forbidden);

                IReadOnlyList<ManagedFileAuditEntry> malformed = failure == "duplicate"
                    ? [entry, entry with { CreatedAt = entry.CreatedAt.AddSeconds(-1) }]
                    : [entry, null!];
                return Task.FromResult<ManagedFileAuditPage?>(new(file.FileId, file.FileVersionId, malformed, pageSize, offset, false));
            }

            return Task.FromResult<ManagedFileAuditPage?>(offsets.Count switch
            {
                1 => new(file.FileId, file.FileVersionId, firstPage, pageSize, offset, true),
                _ => new(file.FileId, file.FileVersionId, [], pageSize, offset, false)
            });
        });
        using var services = await CreatePageServicesAsync(api, authentication);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<Files>(ParameterView.Empty);
            offsets.Should().BeEmpty();
            await Click("讀取已遮罩稽核");
            renderer.Elements().Should().Contain(element => element.Tag == "p" && Regex.IsMatch(element.Text, $@"本頁可顯示成功事件\s+{pageSize}\s+筆"));
            renderer.Elements().Should().Contain(element => element.Tag == "p" && Regex.IsMatch(element.Text, @"Download\s+· 操作者：已遮罩 · 用途：已遮罩"));

            await Click("下一頁稽核");
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "alert") && element.Text.Contains(expectedError));
            renderer.Elements().Should().NotContain(element => element.Tag == "p" && element.Text.Contains("本頁可顯示成功事件"));

            await Click("讀取已遮罩稽核");
            renderer.Elements().Should().NotContain(element => Equals(element.Attribute("role"), "alert") && element.Text.Contains(expectedError));
            renderer.Elements().Should().Contain(element => element.Tag == "p" && Regex.IsMatch(element.Text, @"本頁可顯示成功事件\s+0\s+筆"));
            offsets.Should().Equal(0, pageSize, retrySamePage ? pageSize : 0);
        }
        finally { await renderer.DisposeRendererAsync(); }

        Task Click(string text) => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == text),
            "onclick", new MouseEventArgs());
    }

    [Fact]
    public async Task Inventory_rendering_does_not_prefetch_or_embed_hash_size_or_raw_audit_values()
    {
        var row = File(); var calls = 0;
        var api = DisclosureApi(row, (_, _) => { calls++; throw new InvalidOperationException("Disclosure needs an explicit action."); });
        var html = WebUtility.HtmlDecode(await RenderAsync(api));
        calls.Should().Be(0);
        html.Should().Contain("基本資訊權限不會取得這些值").And.Contain("操作者、用途與拒絕詳細資訊預設遮罩");
        html.Should().NotContain(new string('a', 64)).And.NotContain("raw-actor").And.NotContain("raw-purpose");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changing_disclosure_purpose_invalidates_pending_or_displayed_metadata(bool completedBeforeEdit)
    {
        var file = File();
        var auth = new TestFileAuthenticationState();
        var firstHash = new string('a', 64);
        var firstReply = new TaskCompletionSource<ManagedFileContentMetadata?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var purposes = new List<string>();
        var api = DisclosureApi(file, (method, args) =>
        {
            method.Should().Be(nameof(IContextHubApiClient.ReadFileContentMetadataAsync));
            args.Take(3).Should().Equal("p", file.FileId, file.FileVersionId);
            purposes.Add((string)args[3]!);
            if (purposes.Count != 1) return Task.FromResult<ManagedFileContentMetadata?>(null);
            firstStarted.SetResult((CancellationToken)args[^1]!);
            return firstReply.Task;
        });
        using var services = await CreatePageServicesAsync(api, auth);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<Files>(ParameterView.Empty);
            await ChangePurpose("original fixture purpose");
            var originalRead = CheckAuthorization();
            var originalToken = await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (completedBeforeEdit)
            {
                firstReply.SetResult(new(file.FileId, file.FileVersionId, 42, firstHash));
                await originalRead.WaitAsync(TimeSpan.FromSeconds(5));
                renderer.Elements().Should().Contain(element => element.Tag == "dd" && element.Text == firstHash);
            }

            await ChangePurpose("replacement fixture purpose");
            if (!completedBeforeEdit)
            {
                firstReply.SetResult(new(file.FileId, file.FileVersionId, 42, firstHash));
                await originalRead.WaitAsync(TimeSpan.FromSeconds(5));
            }

            renderer.Elements().Should().NotContain(element => element.Tag == "dd" && element.Text == firstHash);
            PurposeInput().Events.Should().ContainKey("oninput");
            if (!completedBeforeEdit) originalToken.IsCancellationRequested.Should().BeTrue();
            purposes.Should().Equal("original fixture purpose");
            await CheckAuthorization();
            purposes.Should().Equal("original fixture purpose", "replacement fixture purpose");
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "alert") &&
                element.Text.Contains("尚未通過目前版本的下載授權"));
            renderer.Elements().Should().NotContain(element => element.Tag == "dd" && element.Text == firstHash);
        }
        finally
        {
            firstReply.TrySetCanceled();
            await renderer.DisposeRendererAsync();
        }

        WorkItemEditorElement PurposeInput() => renderer.Elements().Single(element => element.Tag == "input" &&
            element.Attribute("maxlength")?.ToString() == "200" && element.Attribute("name") is null);
        Task ChangePurpose(string text)
        {
            var input = PurposeInput();
            return renderer.DispatchAsync(input, input.Events.ContainsKey("oninput") ? "oninput" : "onchange",
                new ChangeEventArgs { Value = text });
        }
        Task CheckAuthorization() => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" &&
            element.Text == "查核下載授權並讀取"), "onclick", new MouseEventArgs());
    }

    [Theory]
    [InlineData(null, "目前無法取得檔案標籤", false)]
    [InlineData(HttpStatusCode.TooManyRequests, "檔案標籤暫時無法讀取", true)]
    [InlineData(HttpStatusCode.Forbidden, "標籤讀取未完成", false)]
    public async Task File_tags_render_on_demand_and_retry_only_the_failed_transient_page(
        HttpStatusCode? status, string expectedError, bool retrySamePage)
    {
        var row = File();
        var tag = new ManagedFileCanonicalTag(Guid.NewGuid(), Guid.NewGuid(), "Visible fixture label", 3);
        var fullPage = new[] { tag }.Concat(Enumerable.Range(1, FileMetadataReadState.PageSize - 1)
            .Select(index => new ManagedFileCanonicalTag(Guid.NewGuid(), Guid.NewGuid(), $"Tag {index}", 3))).ToArray();
        var authentication = new TestFileAuthenticationState();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var offsets = new List<int>();
        var api = DisclosureApi(row, (_, args) =>
        {
            args.Take(3).Should().Equal("p", row.FileId, 25);
            args[4].Should().Be(account);
            var offset = (int)args[3]!;
            offsets.Add(offset);
            if (offsets.Count == 2)
            {
                if (status is not null)
                    throw new HttpRequestException("Synthetic tag read failure.", null, status);
                return Task.FromResult<ManagedFileCanonicalTagPage?>(null);
            }

            return Task.FromResult<ManagedFileCanonicalTagPage?>(new(row.FileId, "P", offset, offsets.Count == 1, offsets.Count == 1 ? fullPage : []));
        });
        using var services = await CreatePageServicesAsync(api, authentication);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<Files>(ParameterView.Empty);
            offsets.Should().BeEmpty();
            await Click("讀取標籤");
            renderer.Elements().Should().Contain(element => element.Tag == "li" && element.Text == tag.Name);
            await Click("下一頁標籤");
            renderer.Elements().Should().NotContain(element => element.Tag == "li" && element.Text == tag.Name);
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "status") && element.Text.Contains(expectedError));
            await Click("讀取標籤");
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "status") && element.Text.Contains("本頁沒有標籤"));
            offsets.Should().Equal(0, 25, retrySamePage ? 25 : 0);
        }
        finally { await renderer.DisposeRendererAsync(); }

        Task Click(string text) => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == text),
            "onclick", new MouseEventArgs());
    }

    [Fact]
    public async Task File_tags_explicit_first_page_refresh_discards_pending_retry()
    {
        var file = File();
        var authentication = new TestFileAuthenticationState();
        var offsets = new List<int>();
        var api = DisclosureApi(file, (_, args) =>
        {
            var offset = (int)args[3]!;
            offsets.Add(offset);
            return offsets.Count == 1
                ? Task.FromException<ManagedFileCanonicalTagPage?>(new HttpRequestException("Synthetic unavailable response.", null, HttpStatusCode.ServiceUnavailable))
                : Task.FromResult<ManagedFileCanonicalTagPage?>(new(file.FileId, "p", offset, false, []));
        });
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        await state.ReadCanonicalTagsAsync(authentication, offset: 25);
        state.CanonicalTagsError.Should().Contain("重試同一頁");

        await state.ReadCanonicalTagsAsync(authentication, offset: 0);
        await state.ReadCanonicalTagsAsync(authentication);
        offsets.Should().Equal(25, 0, 0);
        state.CanonicalTags!.Offset.Should().Be(0);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("binding")]
    [InlineData("definition")]
    [InlineData("name")]
    [InlineData("revision")]
    [InlineData("short-page")]
    public async Task Malformed_file_tag_page_is_unavailable_and_a_valid_retry_recovers(string problem)
    {
        var file = File();
        var tag = new ManagedFileCanonicalTag(Guid.NewGuid(), Guid.NewGuid(), "Canonical label", 1);
        IReadOnlyList<ManagedFileCanonicalTag> rows = problem switch
        {
            "missing" => [null!],
            "duplicate" => [tag, tag with { Name = "Repeated binding" }],
            "binding" => [tag with { BindingId = Guid.Empty }],
            "definition" => [tag with { TagId = Guid.Empty }],
            "name" => [tag with { Name = " " }],
            "revision" => [tag with { TagRevision = 0 }],
            "short-page" => [tag],
            _ => throw new ArgumentOutOfRangeException(nameof(problem))
        };
        var response = new ManagedFileCanonicalTagPage(file.FileId, "P", 0, problem == "short-page", rows);
        using var state = new FileMetadataReadState(DisclosureApi(file, (_, _) => Task.FromResult<ManagedFileCanonicalTagPage?>(response)));
        var authentication = new TestFileAuthenticationState();
        await state.LoadAsync("p");

        await state.ReadCanonicalTagsAsync(authentication);

        state.CanonicalTags.Should().BeNull();
        state.CanonicalTagsError.Should().Be("目前無法取得檔案標籤。");
        state.CanonicalTagsLoading.Should().BeFalse();
        state.Version.Should().Be(file);

        response = response with { Items = [tag], HasMore = false };
        await state.ReadCanonicalTagsAsync(authentication);

        state.CanonicalTags!.Items.Should().Equal(tag);
        state.CanonicalTagsError.Should().BeNull();
    }

    [Theory]
    [InlineData(null, "目前無法取得檔案沿革", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "檔案沿革暫時無法讀取", true)]
    [InlineData(HttpStatusCode.Forbidden, "檔案沿革讀取未完成", false)]
    public async Task File_parent_panel_retries_only_the_failed_transient_page(
        HttpStatusCode? status, string expectedError, bool retrySamePage)
    {
        var row = File();
        var parentIds = Enumerable.Range(0, 25).Select(_ => Guid.NewGuid()).ToArray();
        var authentication = new TestFileAuthenticationState();
        var account = await DashboardExportAccount.RequireAsync(authentication);
        var offsets = new List<int>();
        var api = DisclosureApi(row, (method, args) =>
        {
            method.Should().Be(nameof(IContextHubApiClient.GetManagedFileParentsAsync));
            args.Take(3).Should().Equal("p", row.FileId, 25);
            args[4].Should().Be(account);
            var offset = (int)args[3]!;
            offsets.Add(offset);
            if (offsets.Count == 2 && status is not null)
                throw new HttpRequestException("Synthetic lineage response.", null, status);

            return Task.FromResult<ManagedFileParentPage?>(offsets.Count switch
            {
                1 => new(row.FileId, "P", 25, offset, true, parentIds),
                2 => new(row.FileId, "other", 25, offset, false, [Guid.NewGuid()]),
                _ => new(row.FileId, "P", 25, offset, false, [])
            });
        });
        using var services = await CreatePageServicesAsync(api, authentication);
        var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.MountAsync<Files>(ParameterView.Empty);
            offsets.Should().BeEmpty();
            await Click("讀取沿革");
            renderer.Elements().Should().Contain(element => element.Tag == "code" && element.Text == parentIds[0].ToString("D"));
            await Click("下一頁沿革");
            renderer.Elements().Should().NotContain(element => element.Tag == "code" && element.Text == parentIds[0].ToString("D"));
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "status") && element.Text.Contains(expectedError));
            await Click("讀取沿革");
            renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "status") && element.Text.Contains("本頁沒有可讀取的來源檔案"));
            offsets.Should().Equal(0, 25, retrySamePage ? 25 : 0);
        }
        finally { await renderer.DisposeRendererAsync(); }

        Task Click(string text) => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == text),
            "onclick", new MouseEventArgs());
    }

    [Theory]
    [InlineData("account")]
    [InlineData("selection")]
    public async Task File_parent_retry_never_reuses_an_offset_after_its_scope_changes(string change)
    {
        var file = File();
        var authentication = new TestFileAuthenticationState();
        var offsets = new List<int>();
        var accounts = new List<DashboardExportAccount>();
        var api = DisclosureApi(file, (_, args) =>
        {
            var offset = (int)args[3]!;
            offsets.Add(offset);
            accounts.Add((DashboardExportAccount)args[4]!);
            return offsets.Count == 1
                ? Task.FromException<ManagedFileParentPage?>(new HttpRequestException("Synthetic backlog.", null, HttpStatusCode.TooManyRequests))
                : Task.FromResult<ManagedFileParentPage?>(new(file.FileId, "p", 25, offset, false, []));
        });
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        await state.ReadParentsAsync(authentication, 25);
        state.ParentsError.Should().Contain("重試同一頁");

        if (change == "account")
            authentication.UserId = Guid.NewGuid();
        else
            await state.SelectAsync(state.Selected!);

        await state.ReadParentsAsync(authentication);
        offsets.Should().Equal(25, 0);
        accounts.Distinct().Should().HaveCount(change == "account" ? 2 : 1);
        state.Parents!.Offset.Should().Be(0);
        state.ParentsError.Should().BeNull();
    }

    [Theory]
    [InlineData("project")]
    [InlineData("pin")]
    [InlineData("account")]
    [InlineData("dispose")]
    public async Task File_parent_success_cannot_outlive_its_project_latest_version_or_circuit_account(string change)
    {
        var file = File();
        var authentication = new TestFileAuthenticationState();
        var source = new TaskCompletionSource<ManagedFileParentPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = DisclosureApi(file, (_, args) =>
        {
            entered.TrySetResult((CancellationToken)args[^1]!);
            return source.Task;
        });
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        var operation = state.ReadParentsAsync(authentication);
        var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (change == "project") await state.LoadAsync("other");
        if (change == "pin") await state.SelectAsync(state.Selected!, file.FileVersionId);
        if (change == "account") authentication.UserId = Guid.NewGuid();
        if (change == "dispose") state.Dispose();
        source.SetResult(new(file.FileId, "p", 25, 0, false, [Guid.NewGuid()]));
        await operation;
        state.Parents.Should().BeNull();
        state.ParentsLoading.Should().BeFalse();
        token.IsCancellationRequested.Should().Be(change != "account");
        if (change == "pin") state.CanReadParents.Should().BeFalse();
    }

    [Theory]
    [InlineData("project")]
    [InlineData("pin")]
    [InlineData("account")]
    [InlineData("dispose")]
    public async Task File_tag_success_cannot_outlive_its_project_latest_version_or_circuit_account(string change)
    {
        var file = File();
        var authentication = new TestFileAuthenticationState();
        var source = new TaskCompletionSource<ManagedFileCanonicalTagPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = DisclosureApi(file, (_, args) =>
        {
            entered.TrySetResult((CancellationToken)args[^1]!);
            return source.Task;
        });
        using var state = new FileMetadataReadState(api);
        await state.LoadAsync("p");
        var operation = state.ReadCanonicalTagsAsync(authentication);
        var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (change == "project") await state.LoadAsync("other");
        if (change == "pin") await state.SelectAsync(state.Selected!, file.FileVersionId);
        if (change == "account") authentication.UserId = Guid.NewGuid();
        if (change == "dispose") state.Dispose();
        source.SetResult(new(file.FileId, "p", 0, true, [new(Guid.NewGuid(), Guid.NewGuid(), "Previous scope", 7)]));
        await operation;
        state.CanonicalTags.Should().BeNull();
        state.CanonicalTagsLoading.Should().BeFalse();
        token.IsCancellationRequested.Should().Be(change != "account");
        if (change == "pin") state.CanReadCanonicalTags.Should().BeFalse();
    }

    private static IContextHubApiClient DisclosureApi(ManagedFileInventoryResult row, Func<string, object?[], object?> disclosure)
        => Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetManagedFilePageAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([row with { ProjectId = (string)args[0]! }], 25, 0, false)),
            nameof(IContextHubApiClient.GetManagedFileMetadataAsync) => Task.FromResult<ManagedFileInventoryResult?>(row with { ProjectId = (string)args[0]! }),
            nameof(IContextHubApiClient.GetManagedFileVersionAsync) => Task.FromResult<ManagedFileInventoryResult?>(row with { ProjectId = (string)args[0]!, FileVersionId = (Guid)args[2]! }),
            nameof(IContextHubApiClient.GetManagedFileVersionsAsync) => Task.FromResult<ManagedFileMetadataPage?>(new([], 25, 0, false)),
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
            nameof(IContextHubApiClient.ReadFileContentMetadataAsync) or nameof(IContextHubApiClient.ReadFileAuditAsync)
                or nameof(IContextHubApiClient.GetManagedFileCanonicalTagsAsync)
                or nameof(IContextHubApiClient.GetManagedFileParentsAsync) => disclosure(method, args),
            _ => null
        });

    private sealed class DisclosureHandler(ManagedFileInventoryResult row) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string Body)> Requests { get; } = [];
        public List<DashboardExportAccount?> Accounts { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            Accounts.Add(account);
            Requests.Add((request.Method, request.RequestUri!, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new(HttpStatusCode.OK)
            {
                Content = request.Method == HttpMethod.Post
                ? JsonContent.Create(new ManagedFileContentMetadata(row.FileId, row.FileVersionId, 42, new string('a', 64)))
                : JsonContent.Create(new ManagedFileAuditPage(row.FileId, row.FileVersionId, [], 25, 50, false))
            };
        }
    }

    private static async Task<string> RenderAsync(IContextHubApiClient api, AuthenticationStateProvider? authentication = null)
    {
        using var services = await CreatePageServicesAsync(api, authentication);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<Files>(ParameterView.Empty);
            return rendered.ToHtmlString();
        });
    }

    private static async Task<ServiceProvider> CreatePageServicesAsync(IContextHubApiClient api, AuthenticationStateProvider? authentication = null)
    {
        var fakeSettings = new FakeInstanceSettingsService(Options.Create(new DashboardOptions()));
        var snapshot = await fakeSettings.GetSnapshotAsync(CancellationToken.None);
        snapshot = snapshot with { Behavior = snapshot.Behavior with { DefaultProjectId = "p" } };
        return new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<AuthenticationStateProvider>(authentication ?? new TestFileAuthenticationState())
            .AddSingleton<AntiforgeryStateProvider, TestFileAntiforgeryStateProvider>()
            .AddSingleton<NavigationManager>(new TestNavigationManager())
            .AddSingleton<IJSRuntime, TestFilePageJavaScript>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor>(new TestRuntimeSettings(snapshot)).BuildServiceProvider();
    }

    private sealed class TestFileAntiforgeryStateProvider : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken() => null;
    }

    private sealed class TestFilePageJavaScript : IJSRuntime, IJSObjectReference, IDisposable
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => ValueTask.FromResult(identifier == "import" ? (TValue)(object)this : default!);

        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestFileAuthenticationState : AuthenticationStateProvider
    {
        private readonly Guid _tenantId = Guid.NewGuid();
        public TenantUserRole Role { get; init; } = TenantUserRole.Admin;
        public Guid UserId { get; set; } = Guid.NewGuid();
        public Guid SessionId { get; set; } = Guid.NewGuid();
        public int Reads { get; private set; }

        public void SwitchAccount()
        {
            UserId = Guid.NewGuid();
            SessionId = Guid.NewGuid();
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            Reads++;
            return Task.FromResult(new AuthenticationState(
                new ClaimsPrincipal(new ClaimsIdentity([
                    new(ClaimTypes.Role, Role.ToString()),
                    new("contexthub:tenant_id", _tenantId.ToString("D")),
                    new("contexthub:user_id", UserId.ToString("D")),
                    new(DashboardExportAccount.SessionIdClaim, SessionId.ToString("D"))
                ], "Test"))));
        }
    }

    private sealed class NamedFileOwnerAuthenticationState : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.Name, "LegacyOwner"), new(ClaimTypes.Role, TenantUserRole.Owner.ToString())], "Test"))));
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/files");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private sealed class TestRuntimeSettings(InstanceSettingsSnapshot snapshot) : IDashboardRuntimeSettingsAccessor
    {
        public Task<InstanceSettingsSnapshot> GetCurrentAsync(CancellationToken cancellationToken) => Task.FromResult(snapshot);
        public Task RefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static IContextHubApiClient Api(Func<string, object?[], object?> handler)
    {
        var api = DispatchProxy.Create<IContextHubApiClient, FileReadApiProxy>();
        ((FileReadApiProxy)(object)api).Handler = handler;
        return api;
    }

    public class FileReadApiProxy : DispatchProxy
    {
        public Func<string, object?[], object?> Handler { get; set; } = default!;
        public Action<string, object?[]>? Observe { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Observe?.Invoke(method!.Name, args!);
            return Handler(method!.Name, args!) ?? typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(method.ReturnType.GenericTypeArguments[0]).Invoke(null, [null]);
        }
    }

    private static ManagedFileInventoryResult File(Guid? id = null) => new(
        id ?? Guid.Parse("aaaabbbb-0000-0000-0000-000000000001"), Guid.Parse("ccccdddd-0000-0000-0000-000000000001"),
        "Synthetic.txt", "p", FileAssetState.Active, 2, FileVersionLifecycle.Ready, FileClassification.Normal, 1, false,
        null, 0, null, 0, DateTimeOffset.UtcNow);

    private sealed class MetadataHandler(Func<HttpRequestMessage, HttpContent> content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri)> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!));
            return Task.FromResult(new HttpResponseMessage(status) { Content = content(request) });
        }
    }
}
