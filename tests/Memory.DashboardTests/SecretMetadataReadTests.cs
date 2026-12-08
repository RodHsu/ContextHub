using System.Reflection;
using System.Security.Claims;
using System.Net;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.DashboardTests;

public sealed class SecretMetadataReadTests
{
    [Fact]
    public async Task Actual_scope_handler_must_not_accept_old_inventory_after_new_project_completes()
    {
        var late = new TaskCompletionSource<IReadOnlyList<SecretSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = Row("old"); var current = Row("current");
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetSecretsAsync) => (string)args[0]! == "old" ? late.Task : Task.FromResult<IReadOnlyList<SecretSummary>>([current]),
            nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(Rights((string)args[0]!)),
            nameof(IContextHubApiClient.GetStepUpRequirementAsync) => Task.FromResult(Requirement()),
            _ => null
        });
        var page = new Secrets();
        Set(page, "ApiClient", api);
        var authentication = new SecretDashboardAuthenticationFixture();
        Set(page, "Authentication", authentication);
        typeof(Secrets).GetField("_account", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(page, DashboardProjectAccount.Read((await authentication.GetAuthenticationStateAsync()).User));
        var first = Call(page, "ChangeProjectAsync", "old");
        await Call(page, "ChangeProjectAsync", "current");
        late.SetResult([old]);
        await first;
        Value<IReadOnlyList<SecretSummary>>(page, "_secrets").Should().ContainSingle().Which.Id.Should().Be(current.Id);
        Value<SecretSummary>(page, "_selected").ProjectId.Should().Be("current");
        await page.DisposeAsync();
    }

    [Fact]
    public async Task Starting_new_scope_clears_metadata_selection_rights_requirements_and_cancels_both_old_requests()
    {
        var old = Row("old"); var current = Row("current");
        var pending = new TaskCompletionSource<IReadOnlyList<SecretSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken inventory = default, selection = default;
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetSecretsAsync) => (string)args[0]! == "current" ? pending.Task : Task.FromResult<IReadOnlyList<SecretSummary>>([old]),
            nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(Rights((string)args[0]!)),
            nameof(IContextHubApiClient.GetStepUpRequirementAsync) => Task.FromResult(Requirement()),
            _ => null
        });
        ((MetadataApiProxy)(object)api).Observe = (method, args) =>
        {
            if (method == nameof(IContextHubApiClient.GetSecretsAsync) && (string)args[0]! == "old") inventory = (CancellationToken)args[^1]!;
            if (method == nameof(IContextHubApiClient.GetEffectiveRightsAsync)) selection = (CancellationToken)args[^1]!;
        };
        using var state = new SecretMetadataReadState(api, new SecretDashboardAuthenticationFixture());
        await state.LoadAsync("old");
        state.Rights.Should().NotBeNull(); state.RevealRequirement.Should().NotBeNull(); state.RevokeRequirement.Should().NotBeNull();
        var next = state.LoadAsync("current");
        inventory.IsCancellationRequested.Should().BeTrue(); selection.IsCancellationRequested.Should().BeTrue();
        state.Secrets.Should().BeEmpty(); state.Selected.Should().BeNull(); state.Rights.Should().BeNull();
        state.RevealRequirement.Should().BeNull(); state.RevokeRequirement.Should().BeNull();
        state.LastUpdatedAt.Should().BeNull(); state.Loading.Should().BeTrue();
        pending.SetResult([current]); await next;
        state.Selected!.Id.Should().Be(current.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_inventory_success_or_error_cannot_finish_the_current_loading_state(bool error)
    {
        var old = new TaskCompletionSource<IReadOnlyList<SecretSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = new TaskCompletionSource<IReadOnlyList<SecretSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = Api((method, args) => method == nameof(IContextHubApiClient.GetSecretsAsync)
            ? (string)args[0]! == "old" ? old.Task : current.Task : null);
        using var state = new SecretMetadataReadState(api, new SecretDashboardAuthenticationFixture());
        var first = state.LoadAsync("old"); var next = state.LoadAsync("current");
        if (error) old.SetException(new HttpRequestException("synthetic-private-error")); else old.SetResult([Row("old")]);
        await first;
        state.ProjectId.Should().Be("current"); state.Secrets.Should().BeEmpty(); state.Error.Should().BeNull(); state.Loading.Should().BeTrue();
        current.SetResult([]); await next;
        state.Loading.Should().BeFalse(); state.Error.Should().BeNull();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task Every_selection_await_rejects_late_success_error_and_follow_up_calls(int stage, bool error)
    {
        var first = Row("p", "first"); var second = Row("p", "second");
        var rightsGate = new TaskCompletionSource<EffectiveRightsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requirementGate = new TaskCompletionSource<StepUpAuthorizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delay = false; CancellationToken oldToken = default;
        var firstCalls = 0;
        var api = Api((method, args) =>
        {
            if (method == nameof(IContextHubApiClient.GetSecretsAsync)) return Task.FromResult<IReadOnlyList<SecretSummary>>([first, second]);
            var resource = (string)args[3]!;
            if (resource == first.Id.ToString("D")) firstCalls++;
            var atGate = method == nameof(IContextHubApiClient.GetEffectiveRightsAsync) ? stage == 0
                : (StepUpOperationClass)args[0]! == StepUpOperationClass.SecretReveal ? stage == 1 : stage == 2;
            if (delay && resource == first.Id.ToString("D") && atGate)
            {
                oldToken = (CancellationToken)args[^1]!;
                return stage == 0 ? (object)rightsGate.Task : requirementGate.Task;
            }
            return method == nameof(IContextHubApiClient.GetEffectiveRightsAsync)
                ? (object)Task.FromResult(Rights((string)args[0]!)) : Task.FromResult(Requirement(resource));
        });
        using var state = new SecretMetadataReadState(api, new SecretDashboardAuthenticationFixture());
        await state.LoadAsync("p"); delay = true;
        var old = state.SelectAsync(first.Id);
        state.Rights.Should().BeNull(); state.RevealRequirement.Should().BeNull(); state.RevokeRequirement.Should().BeNull();
        await state.SelectAsync(second.Id);
        var callsBeforeRelease = firstCalls;
        oldToken.IsCancellationRequested.Should().BeTrue();
        if (stage == 0)
        {
            if (error) rightsGate.SetException(new HttpRequestException("private")); else rightsGate.SetResult(Rights("p"));
        }
        else
        {
            if (error) requirementGate.SetException(new HttpRequestException("private")); else requirementGate.SetResult(Requirement(first.Id.ToString("D")));
        }
        await old;
        state.Selected!.Id.Should().Be(second.Id);
        state.Rights.Should().NotBeNull();
        state.RevealRequirement!.ReasonCode.Should().Be(second.Id.ToString("D"));
        state.RevokeRequirement!.ReasonCode.Should().Be(second.Id.ToString("D"));
        state.SelectionError.Should().BeNull(); state.SelectionLoading.Should().BeFalse();
        firstCalls.Should().Be(callsBeforeRelease, "an obsolete chain must not request another resource preview");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inventory_denial_or_wrong_project_payload_is_an_error_not_empty_success(bool mismatch)
    {
        var api = Api((method, _) => method == nameof(IContextHubApiClient.GetSecretsAsync)
            ? mismatch ? Task.FromResult<IReadOnlyList<SecretSummary>>([Row("other")])
                : Task.FromException<IReadOnlyList<SecretSummary>>(new UnauthorizedAccessException("synthetic-private-value"))
            : throw new InvalidOperationException("No authority request is allowed for hidden or wrong-scope metadata."));
        using var state = new SecretMetadataReadState(api, new SecretDashboardAuthenticationFixture());
        await state.LoadAsync("p");
        state.Error.Should().NotBeNull().And.NotContain("synthetic-private-value");
        state.Secrets.Should().BeEmpty(); state.Selected.Should().BeNull(); state.Loading.Should().BeFalse();
    }

    [Fact]
    public async Task Invalid_or_stale_selection_cannot_replace_current_selection_or_call_the_api()
    {
        var row = Row("p"); var calls = 0;
        var api = Api((method, args) =>
        {
            calls++;
            return method switch
            {
                nameof(IContextHubApiClient.GetSecretsAsync) => Task.FromResult<IReadOnlyList<SecretSummary>>([row]),
                nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(Rights((string)args[0]!)),
                _ => Task.FromResult(Requirement())
            };
        });
        using var state = new SecretMetadataReadState(api, new SecretDashboardAuthenticationFixture());
        await state.LoadAsync("p"); var before = calls;
        await state.SelectAsync(Guid.NewGuid());
        calls.Should().Be(before); state.Selected!.Id.Should().Be(row.Id); state.Rights.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_cancels_and_rejects_pending_inventory_success_or_failure(bool error)
    {
        var gate = new TaskCompletionSource<IReadOnlyList<SecretSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        var api = Api((_, args) => { token = (CancellationToken)args[^1]!; return gate.Task; });
        var state = new SecretMetadataReadState(api, new SecretDashboardAuthenticationFixture());
        var load = state.LoadAsync("p"); state.Dispose();
        token.IsCancellationRequested.Should().BeTrue();
        if (error) gate.SetException(new HttpRequestException("private")); else gate.SetResult([Row("p")]);
        await load;
        state.Secrets.Should().BeEmpty(); state.Selected.Should().BeNull(); state.Rights.Should().BeNull();
        state.Loading.Should().BeFalse(); state.Error.Should().BeNull(); state.LastUpdatedAt.Should().BeNull();
        await FluentActions.Awaiting(() => state.LoadAsync("p")).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task Blank_scope_clears_state_without_requesting_a_default_or_all_project_scope()
    {
        var calls = 0;
        using var state = new SecretMetadataReadState(Api((_, _) => { calls++; throw new InvalidOperationException(); }), new SecretDashboardAuthenticationFixture());
        await state.LoadAsync(" ");
        calls.Should().Be(0); state.ProjectId.Should().BeEmpty(); state.Secrets.Should().BeEmpty();
        state.Loading.Should().BeFalse(); state.Error.Should().BeNull();
    }

    [Fact]
    public async Task Scope_switch_rejects_pending_old_assurance_and_does_not_request_old_revoke()
    {
        var old = Row("old"); var current = Row("current");
        var gate = new TaskCompletionSource<StepUpAuthorizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRevokeCalls = 0; CancellationToken token = default;
        var api = Api((method, args) =>
        {
            if (method == nameof(IContextHubApiClient.GetSecretsAsync)) return Task.FromResult<IReadOnlyList<SecretSummary>>([(string)args[0]! == "old" ? old : current]);
            if (method == nameof(IContextHubApiClient.GetEffectiveRightsAsync)) return Task.FromResult(Rights((string)args[0]!));
            var id = (string)args[3]!;
            if (id == old.Id.ToString("D") && (StepUpOperationClass)args[0]! == StepUpOperationClass.SecretReveal)
            { token = (CancellationToken)args[^1]!; return gate.Task; }
            if (id == old.Id.ToString("D")) oldRevokeCalls++;
            return Task.FromResult(Requirement(id));
        });
        using var state = new SecretMetadataReadState(api, new SecretDashboardAuthenticationFixture());
        var pending = state.LoadAsync("old"); await state.LoadAsync("current");
        token.IsCancellationRequested.Should().BeTrue();
        gate.SetResult(Requirement(old.Id.ToString("D"))); await pending;
        state.Selected!.Id.Should().Be(current.Id); state.Rights!.ProjectId.Should().Be("current");
        state.RevealRequirement!.ReasonCode.Should().Be(current.Id.ToString("D")); oldRevokeCalls.Should().Be(0);
    }

    [Fact]
    public async Task Current_assurance_failure_publishes_no_partial_authority_and_dispose_rejects_late_selection()
    {
        var row = Row("p");
        var gate = new TaskCompletionSource<StepUpAuthorizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delay = false; CancellationToken token = default;
        var api = Api((method, args) =>
        {
            if (method == nameof(IContextHubApiClient.GetSecretsAsync)) return Task.FromResult<IReadOnlyList<SecretSummary>>([row]);
            if (method == nameof(IContextHubApiClient.GetEffectiveRightsAsync)) return Task.FromResult(Rights("p"));
            if ((StepUpOperationClass)args[0]! == StepUpOperationClass.CredentialRevoke)
            {
                if (!delay) return Task.FromException<StepUpAuthorizationResult>(new HttpRequestException("synthetic-private-error"));
                token = (CancellationToken)args[^1]!; return gate.Task;
            }
            return Task.FromResult(Requirement());
        });
        var state = new SecretMetadataReadState(api, new SecretDashboardAuthenticationFixture());
        await state.LoadAsync("p");
        state.SelectionError.Should().NotBeNull().And.NotContain("synthetic-private-error");
        state.Rights.Should().BeNull(); state.RevealRequirement.Should().BeNull(); state.RevokeRequirement.Should().BeNull();
        delay = true; var pending = state.SelectAsync(row.Id); state.Dispose();
        token.IsCancellationRequested.Should().BeTrue(); gate.SetResult(Requirement()); await pending;
        state.Selected.Should().BeNull(); state.Rights.Should().BeNull(); state.RevealRequirement.Should().BeNull();
        state.SelectionError.Should().BeNull(); state.SelectionLoading.Should().BeFalse();
    }

    [Fact]
    public async Task Obsolete_selection_finally_cannot_finish_a_pending_new_selection()
    {
        var first = Row("p"); var second = Row("p");
        var oldGate = new TaskCompletionSource<EffectiveRightsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newGate = new TaskCompletionSource<EffectiveRightsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delay = false;
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetSecretsAsync) => Task.FromResult<IReadOnlyList<SecretSummary>>([first, second]),
            nameof(IContextHubApiClient.GetEffectiveRightsAsync) => delay ? (string)args[3]! == first.Id.ToString("D") ? oldGate.Task : newGate.Task : Task.FromResult(Rights("p")),
            _ => Task.FromResult(Requirement())
        });
        using var state = new SecretMetadataReadState(api, new SecretDashboardAuthenticationFixture());
        await state.LoadAsync("p"); delay = true;
        var old = state.SelectAsync(first.Id); var current = state.SelectAsync(second.Id);
        oldGate.SetResult(Rights("p")); await old;
        state.SelectionLoading.Should().BeTrue(); state.Selected!.Id.Should().Be(second.Id); state.Rights.Should().BeNull();
        newGate.SetResult(Rights("p")); await current; state.SelectionLoading.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disposed_page_ignores_late_bootstrap_results_without_starting_metadata_reads(bool error)
    {
        var gate = new TaskCompletionSource<IReadOnlyList<ProjectInformationListItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        var api = Api((method, args) =>
        {
            method.Should().Be(nameof(IContextHubApiClient.GetProjectInformationProjectsAsync));
            token = (CancellationToken)args[^1]!; return gate.Task;
        });
        var page = new Secrets();
        Set(page, "ApiClient", api);
        Set(page, "Authentication", new SecretDashboardAuthenticationFixture());
        Set(page, "RuntimeSettingsAccessor", await Settings());
        var init = Call(page, "OnInitializedAsync");
        await page.DisposeAsync(); token.IsCancellationRequested.Should().BeTrue();
        if (error) gate.SetException(new HttpRequestException("private")); else gate.SetResult([]);
        await init;
        await Call(page, "ChangeProjectAsync", "after-dispose");
        Value<IReadOnlyList<string>>(page, "_projectIds").Should().BeEmpty();
    }

    [Theory]
    [InlineData("p", HttpStatusCode.ServiceUnavailable, true)]
    [InlineData("other", HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("p", HttpStatusCode.Forbidden, false)]
    public async Task Failed_refresh_preserves_only_same_scope_metadata_on_server_error(string project, HttpStatusCode status, bool retain)
    {
        var row = Row("p");
        var failed = false;
        using var state = new SecretMetadataReadState(Api((method, _) => method switch
        {
            nameof(IContextHubApiClient.GetSecretsAsync) => failed
                ? Task.FromException<IReadOnlyList<SecretSummary>>(new HttpRequestException("private", null, status))
                : Task.FromResult<IReadOnlyList<SecretSummary>>([row]),
            nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(Rights("p")),
            nameof(IContextHubApiClient.GetStepUpRequirementAsync) => Task.FromResult(new StepUpAuthorizationResult(StepUpRequirementOutcome.Allowed, AssuranceLevel.Aal2, "synthetic-only")),
            _ => throw new InvalidOperationException(method)
        }), new SecretDashboardAuthenticationFixture());
        await state.LoadAsync("p");
        state.Rights.Should().NotBeNull();
        failed = true;

        await state.LoadAsync(project);
        await state.SelectAsync(row.Id);

        state.Secrets.Should().HaveCount(retain ? 1 : 0);
        state.Selected.Should().Be(retain ? row : null);
        state.Rights.Should().BeNull();
        state.RevealRequirement.Should().BeNull();
        state.RevokeRequirement.Should().BeNull();
        state.PermissionDenied.Should().Be(status == HttpStatusCode.Forbidden);
        (state.Error ?? string.Empty).Should().NotContain("private");
    }

    [Fact]
    public async Task Rendered_page_binds_real_project_and_keeps_both_actions_disabled_even_for_allowed_previews()
    {
        var row = Row("p");
        var resourceId = row.Id.ToString("D");
        const string principal = "synthetic-reader";
        AuthorizationRule[] rules =
        [
            new("p", principal, "secret.metadata", AuthorizationEffect.Allow, AuthorizationRuleSource.PolicyDerived, "metadata-policy"),
            new("p", principal, "secret.use", AuthorizationEffect.Allow, AuthorizationRuleSource.ExplicitGrant, "use-grant", "Secret", resourceId),
            new("p", principal, "secret.reveal", AuthorizationEffect.Deny, AuthorizationRuleSource.ExplicitGrant, "reveal-deny", "Secret", resourceId)
        ];
        var evaluator = new EffectiveRightsEvaluator();
        var requests = new List<string>();
        var evaluations = new List<EffectiveRightsRequest>();
        var purposes = new List<string>();
        var api = Api((method, args) =>
        {
            requests.Add(method);
            if (method == nameof(IContextHubApiClient.GetEffectiveRightsAsync))
            {
                var evaluation = new EffectiveRightsRequest(
                    (string)args[0]!, principal, (IReadOnlyList<string>)args[1]!, [], rules,
                    new(1, 1, 1, 1), (string?)args[2], (string?)args[3]);
                evaluations.Add(evaluation);
                return Task.FromResult(evaluator.Evaluate(evaluation));
            }
            if (method == nameof(IContextHubApiClient.GetStepUpRequirementAsync))
            {
                purposes.Add((string)args[1]!);
                return Task.FromResult(new StepUpAuthorizationResult(StepUpRequirementOutcome.Allowed, AssuranceLevel.Aal2, "synthetic-only"));
            }
            return method switch
            {
                nameof(IContextHubApiClient.GetSecretsAsync) => (string)args[0]! == "p" ? Task.FromResult<IReadOnlyList<SecretSummary>>([row]) : throw new InvalidOperationException("Wrong project"),
                nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
                _ => throw new InvalidOperationException("Unexpected metadata request")
            };
        });
        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<NavigationManager>(new TestNavigationManager())
            .AddSingleton<AuthenticationStateProvider, SecretDashboardAuthenticationFixture>()
            .AddSingleton(await Settings()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<Secrets>(ParameterView.Empty)).ToHtmlString()));
        html.Should().MatchRegex("<select[^>]*value=\"p\"");
        html.Should().Contain(row.Id.ToString("D")).And.NotContain("_projectId").And.NotContain("_searchText").And.NotContain("_loadError");
        var lookup = evaluations.Should().ContainSingle().Which;
        lookup.ProjectId.Should().Be("p");
        lookup.ResourceType.Should().Be("Secret");
        lookup.ResourceId.Should().Be(resourceId);
        lookup.Rights.Should().Equal("secret.metadata", "secret.use", "secret.manage", "secret.rotate", "secret.revoke", "secret.reveal", "secret.export");
        html.Should().Contain("Foundation 權限判定與來源")
            .And.Contain("伺服器會依操作另行核對 Secret 授權、驗證強度及執行租約。");
        html.Should().MatchRegex(@"Foundation 允許</span>\s*<strong>secret\.use</strong>\s*<small>Resource ·");
        html.Should().MatchRegex(@"Foundation 拒絕</span>\s*<strong>secret\.reveal</strong>\s*<small>Resource ·");
        html.Should().MatchRegex(@"Foundation 拒絕</span>\s*<strong>secret\.export</strong>\s*<small>DefaultDeny ·");
        purposes.Should().Equal("secret:reveal", "secret:revoke");
        html.Should().MatchRegex(@"<button[^>]*disabled[^>]*>\s*開始 Reveal");
        html.Should().MatchRegex(@"<button[^>]*disabled[^>]*>\s*撤銷 credential");
        requests.Should().HaveCount(5).And.OnlyContain(method => method.StartsWith("Get", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Refresh_prefers_fresh_selected_row_only_in_same_scope_and_falls_back_when_missing(bool sameScope, bool exists)
    {
        var first = Row("p"); var selected = Row("p"); var refresh = false;
        var project = sameScope ? "p" : "other";
        var freshFirst = first with { ProjectId = project, Revision = 3 };
        var freshSelected = selected with { ProjectId = project, Revision = 3 };
        var authorityReads = 0;
        var api = Api((method, args) =>
        {
            if (method == nameof(IContextHubApiClient.GetSecretsAsync)) return Task.FromResult<IReadOnlyList<SecretSummary>>(
                !refresh ? [first, selected] : exists ? [freshFirst, freshSelected] : [freshFirst]);
            authorityReads++;
            return method == nameof(IContextHubApiClient.GetEffectiveRightsAsync) ? (object)Task.FromResult(Rights((string)args[0]!)) : Task.FromResult(Requirement((string)args[3]!));
        });
        using var state = new SecretMetadataReadState(api, new SecretDashboardAuthenticationFixture());
        await state.LoadAsync("p"); await state.SelectAsync(selected.Id); refresh = true;
        await state.LoadAsync(project);
        state.Selected!.Id.Should().Be(sameScope && exists ? selected.Id : first.Id);
        state.Selected.Revision.Should().Be(3);
        state.Rights!.ProjectId.Should().Be(project);
        state.RevealRequirement!.ReasonCode.Should().Be(state.Selected.Id.ToString("D"));
        authorityReads.Should().Be(9, "a refresh rechecks all authority instead of keeping old previews");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_project_account_change_ignores_old_inventory_replies(bool oldFails)
    {
        var auth = new SecretDashboardAuthenticationFixture();
        var original = SecretDashboardAuthenticationFixture.TenantUser();
        var next = SecretDashboardAuthenticationFixture.TenantUser();
        var oldAccount = DashboardExportAccount.Require(original);
        var newAccount = DashboardExportAccount.Require(next);
        auth.Set(original);
        var previousRow = Row("p", "first-account-fixture");
        var nextRow = Row("p", "second-account-fixture");
        var old = new TaskCompletionSource<IReadOnlyList<SecretSummary>>();
        var calls = new List<(string Method, DashboardExportAccount? Account)>();
        var api = Api((method, args) =>
        {
            var account = args[^2] as DashboardExportAccount;
            calls.Add((method, account));
            return method switch
            {
                nameof(IContextHubApiClient.GetSecretsAsync) when account == newAccount => Task.FromResult<IReadOnlyList<SecretSummary>>([nextRow]),
                nameof(IContextHubApiClient.GetSecretsAsync) when calls.Count == 1 => Task.FromResult<IReadOnlyList<SecretSummary>>([previousRow]),
                nameof(IContextHubApiClient.GetSecretsAsync) => old.Task,
                nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(Rights("p", account)),
                _ => Task.FromResult(Requirement())
            };
        });
        using var state = new SecretMetadataReadState(api, auth);
        await state.LoadAsync("p");
        var pending = state.LoadAsync("p");
        auth.Set(next);
        await state.LoadAsync("p");

        if (oldFails) old.SetException(new HttpRequestException("synthetic stale failure", null, HttpStatusCode.ServiceUnavailable));
        else old.SetResult([previousRow]);
        await pending;

        state.Secrets.Should().ContainSingle().Which.Should().Be(nextRow);
        state.Selected.Should().Be(nextRow);
        state.Error.Should().BeNull();
        calls.Take(5).Should().OnlyContain(call => call.Account == oldAccount);
        calls.Skip(5).Should().HaveCount(4).And.OnlyContain(call => call.Account == newAccount);
    }

    [Fact]
    public async Task Silent_account_change_during_rights_read_clears_inventory_and_prevents_assurance_reads()
    {
        var auth = new SecretDashboardAuthenticationFixture();
        var original = SecretDashboardAuthenticationFixture.TenantUser();
        auth.Set(original);
        var account = DashboardExportAccount.Require(original);
        var read = new TaskCompletionSource<EffectiveRightsResult>();
        var calls = new List<string>();
        var api = Api((method, args) =>
        {
            calls.Add(method);
            args[^2].Should().Be(account);
            return method == nameof(IContextHubApiClient.GetSecretsAsync) ? Task.FromResult<IReadOnlyList<SecretSummary>>([Row("p")]) : read.Task;
        });
        using var state = new SecretMetadataReadState(api, auth);
        var pending = state.LoadAsync("p");
        auth.Set(SecretDashboardAuthenticationFixture.TenantUser());
        read.SetResult(Rights("p"));
        await pending;

        calls.Should().Equal(nameof(IContextHubApiClient.GetSecretsAsync), nameof(IContextHubApiClient.GetEffectiveRightsAsync));
        state.Secrets.Should().BeEmpty();
        state.Selected.Should().BeNull();
        state.Rights.Should().BeNull();
        state.RevealRequirement.Should().BeNull();
        state.PermissionDenied.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("2a31dba5-6096-4780-82bd-fcf7a56a7861", false)]
    [InlineData("", false)]
    [InlineData("synthetic reader", false)]
    public async Task Only_rights_for_the_signed_in_account_can_load_secret_assurance(string? returnedPrincipal, bool expected)
    {
        var authentication = new SecretDashboardAuthenticationFixture();
        var principal = SecretDashboardAuthenticationFixture.TenantUser();
        authentication.Set(principal);
        var account = DashboardExportAccount.Require(principal);
        var row = Row("p");
        var rights = Rights("p") with { PrincipalId = returnedPrincipal ?? account.UserId.ToString("D") };
        var assuranceReads = 0;
        var api = Api((method, _) =>
        {
            if (method == nameof(IContextHubApiClient.GetSecretsAsync))
                return Task.FromResult<IReadOnlyList<SecretSummary>>([row]);
            if (method == nameof(IContextHubApiClient.GetEffectiveRightsAsync))
                return Task.FromResult(rights);

            assuranceReads++;
            return Task.FromResult(Requirement());
        });
        using var state = new SecretMetadataReadState(api, authentication);

        await state.LoadAsync("p");

        state.Selected.Should().Be(row);
        state.SelectionLoading.Should().BeFalse();
        state.Rights.Should().Be(expected ? rights : null);
        assuranceReads.Should().Be(expected ? 2 : 0);
        if (expected)
            state.SelectionError.Should().BeNull();
        else
        {
            state.SelectionError.Should().NotBeNull();
            state.RevealRequirement.Should().BeNull();
            state.RevokeRequirement.Should().BeNull();
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("unexpected")]
    [InlineData("complete")]
    public async Task Only_a_complete_set_of_secret_rights_can_load_assurance(string responseKind)
    {
        var authentication = new SecretDashboardAuthenticationFixture();
        var principal = SecretDashboardAuthenticationFixture.TenantUser();
        authentication.Set(principal);
        var account = DashboardExportAccount.Require(principal);
        var row = Row("p");
        var rights = Rights("p", account);
        var decisions = rights.Decisions;
        rights = rights with
        {
            Decisions = responseKind switch
            {
                "missing" => decisions.Skip(1).ToArray(),
                "duplicate" => [.. decisions.Skip(1), decisions[1] with { Right = decisions[1].Right.ToUpperInvariant() }],
                "unexpected" => [.. decisions.Skip(1), decisions[0] with { Right = "file.metadata" }],
                _ => decisions.Reverse().Select(decision => decision with { Right = decision.Right.ToUpperInvariant() }).ToArray()
            }
        };
        var assuranceReads = 0;
        var api = Api((method, _) =>
        {
            if (method == nameof(IContextHubApiClient.GetSecretsAsync))
                return Task.FromResult<IReadOnlyList<SecretSummary>>([row]);
            if (method == nameof(IContextHubApiClient.GetEffectiveRightsAsync))
                return Task.FromResult(rights);

            assuranceReads++;
            return Task.FromResult(Requirement());
        });
        using var state = new SecretMetadataReadState(api, authentication);

        await state.LoadAsync("p");

        var complete = responseKind == "complete";
        state.Selected.Should().Be(row);
        state.Rights.Should().Be(complete ? rights : null);
        assuranceReads.Should().Be(complete ? 2 : 0);
        if (complete)
            state.SelectionError.Should().BeNull();
        else
        {
            state.SelectionError.Should().NotBeNull();
            state.RevealRequirement.Should().BeNull();
            state.RevokeRequirement.Should().BeNull();
        }
    }

    [Fact]
    public async Task Mounted_page_reloads_project_discovery_and_inventory_for_the_new_account()
    {
        var auth = new SecretDashboardAuthenticationFixture();
        var original = SecretDashboardAuthenticationFixture.TenantUser();
        var next = SecretDashboardAuthenticationFixture.TenantUser();
        var originalAccount = DashboardExportAccount.Require(original);
        var nextAccount = DashboardExportAccount.Require(next);
        auth.Set(original);
        var nextProjects = new TaskCompletionSource<IReadOnlyList<ProjectInformationListItem>>();
        var calls = new List<(string Method, DashboardExportAccount? Account)>();
        var api = Api((method, args) =>
        {
            var account = args[^2] as DashboardExportAccount;
            calls.Add((method, account));
            return method switch
            {
                nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => account == nextAccount ? nextProjects.Task : Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
                nameof(IContextHubApiClient.GetSecretsAsync) => Task.FromResult<IReadOnlyList<SecretSummary>>([Row("p", account == nextAccount ? "second-account-fixture" : "first-account-fixture")]),
                nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(Rights("p", account)),
                _ => Task.FromResult(Requirement())
            };
        });
        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<NavigationManager>(new TestNavigationManager())
            .AddSingleton<AuthenticationStateProvider>(auth)
            .AddSingleton(await Settings()).BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Secrets>();
        renderer.Elements().Should().Contain(element => element.Text.Contains("first-account-fixture", StringComparison.Ordinal));
        try
        {
            await renderer.Dispatcher.InvokeAsync(() => auth.Set(next, notify: true));
            await renderer.FlushAsync();
            renderer.Elements().Should().NotContain(element => element.Text.Contains("first-account-fixture", StringComparison.Ordinal));
            await renderer.Dispatcher.InvokeAsync(() => nextProjects.SetResult([]));
            await renderer.FlushAsync();
            renderer.Elements().Should().Contain(element => element.Text.Contains("second-account-fixture", StringComparison.Ordinal));
            renderer.Elements().Should().NotContain(element => element.Text.Contains("first-account-fixture", StringComparison.Ordinal));
            calls.Take(5).Should().OnlyContain(call => call.Account == originalAccount);
            calls.Skip(5).Should().HaveCount(5).And.OnlyContain(call => call.Account == nextAccount);
        }
        finally
        {
            await renderer.Dispatcher.InvokeAsync(() => nextProjects.TrySetCanceled());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Same_project_transient_failure_reuses_metadata_only_for_the_same_identified_account(bool sameAccount)
    {
        var auth = new SecretDashboardAuthenticationFixture();
        var original = SecretDashboardAuthenticationFixture.TenantUser();
        var next = sameAccount ? original : SecretDashboardAuthenticationFixture.TenantUser();
        auth.Set(original);
        var row = Row("p");
        var reads = new List<DashboardExportAccount?>();
        var api = Api((method, args) =>
        {
            if (method == nameof(IContextHubApiClient.GetSecretsAsync))
            {
                reads.Add(args[^2] as DashboardExportAccount);
                return reads.Count == 1
                    ? Task.FromResult<IReadOnlyList<SecretSummary>>([row])
                    : Task.FromException<IReadOnlyList<SecretSummary>>(new HttpRequestException("synthetic", null, HttpStatusCode.ServiceUnavailable));
            }

            return method == nameof(IContextHubApiClient.GetEffectiveRightsAsync)
                ? (object)Task.FromResult(Rights("p", args[^2] as DashboardExportAccount))
                : Task.FromResult(Requirement());
        });
        using var state = new SecretMetadataReadState(api, auth);
        await state.LoadAsync("p");
        auth.Set(next);
        await state.LoadAsync("p");

        reads.Should().Equal(DashboardExportAccount.Require(original), DashboardExportAccount.Require(next));
        state.Secrets.Should().HaveCount(sameAccount ? 1 : 0);
        state.Selected.Should().Be(sameAccount ? row : null);
        state.Rights.Should().BeNull();
        state.Error.Should().NotBeNull();
    }

    [Fact]
    public async Task Page_hides_metadata_during_unconfirmed_identity_and_restores_same_account_snapshot()
    {
        var auth = new SecretDashboardAuthenticationFixture();
        var principal = SecretDashboardAuthenticationFixture.TenantUser();
        auth.Set(principal);
        var pending = new TaskCompletionSource<AuthenticationState>();
        var api = Api((method, args) => method switch
        {
            nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>([]),
            nameof(IContextHubApiClient.GetSecretsAsync) => Task.FromResult<IReadOnlyList<SecretSummary>>([Row("p", "authorized-fixture")]),
            nameof(IContextHubApiClient.GetEffectiveRightsAsync) => Task.FromResult(Rights("p", args[^2] as DashboardExportAccount)),
            _ => Task.FromResult(Requirement())
        });
        using var services = new ServiceCollection().AddLogging().AddSingleton(api)
            .AddSingleton<NavigationManager>(new TestNavigationManager())
            .AddSingleton<AuthenticationStateProvider>(auth)
            .AddSingleton(await Settings()).BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Secrets>();
        try
        {
            await renderer.Dispatcher.InvokeAsync(() => auth.Set(pending.Task, notify: true));
            await renderer.FlushAsync();
            renderer.Elements().Should().NotContain(element => element.Text.Contains("authorized-fixture", StringComparison.Ordinal));
            renderer.Elements().Should().NotContain(element => element.Tag == "option" && Equals(element.Attribute("value"), "p"));
            await renderer.Dispatcher.InvokeAsync(() => pending.SetResult(new(principal)));
            await renderer.FlushAsync();
            renderer.Elements().Should().Contain(element => element.Text.Contains("authorized-fixture", StringComparison.Ordinal));
        }
        finally
        {
            await renderer.Dispatcher.InvokeAsync(() => pending.TrySetCanceled());
        }
    }

    private static SecretSummary Row(string project, string name = "synthetic") => new(Guid.NewGuid(), project, name,
        SecretKind.ApiToken, SecretState.Active, 1, 2, DateTimeOffset.UnixEpoch);
    private static EffectiveRightsResult Rights(string project, DashboardExportAccount? account = null)
        => new(project, account?.UserId.ToString("D") ?? "synthetic-reader", new(1, 1, 1, 1),
            new[] { "secret.metadata", "secret.use", "secret.manage", "secret.rotate", "secret.revoke", "secret.reveal", "secret.export" }
                .Select(right => new EffectiveRightDecision(right, false, "DefaultDeny", [], "Synthetic decision")).ToArray());
    private static StepUpAuthorizationResult Requirement(string tag = "synthetic-disabled") => new(StepUpRequirementOutcome.Disabled, AssuranceLevel.Aal2, tag);
    private static void Set(Secrets page, string name, object value)
        => typeof(Secrets).GetProperty(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(page, value);
    private static async Task<IDashboardRuntimeSettingsAccessor> Settings()
    {
        var settings = new FakeInstanceSettingsService(Options.Create(new DashboardOptions()));
        var snapshot = await settings.GetSnapshotAsync(CancellationToken.None);
        return new RuntimeSettings(snapshot with { Behavior = snapshot.Behavior with { DefaultProjectId = "p" } });
    }
    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/secrets");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private sealed class RuntimeSettings(InstanceSettingsSnapshot snapshot) : IDashboardRuntimeSettingsAccessor
    {
        public Task<InstanceSettingsSnapshot> GetCurrentAsync(CancellationToken ct) => Task.FromResult(snapshot);
        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
    }
    private static Task Call(Secrets page, string method, params object[] args)
        => (Task)typeof(Secrets).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(page, args)!;
    private static T Value<T>(Secrets page, string name)
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        return (T)(typeof(Secrets).GetField(name, flags)?.GetValue(page) ?? typeof(Secrets).GetProperty(name, flags)!.GetValue(page))!;
    }
    private static IContextHubApiClient Api(Func<string, object?[], object?> handler)
    {
        var api = DispatchProxy.Create<IContextHubApiClient, MetadataApiProxy>();
        ((MetadataApiProxy)(object)api).Handler = handler;
        return api;
    }
    public class MetadataApiProxy : DispatchProxy
    {
        public Func<string, object?[], object?> Handler { get; set; } = null!;
        public Action<string, object?[]>? Observe { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Observe?.Invoke(method!.Name, args!);
            return Handler(method!.Name, args!) ?? typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(method.ReturnType.GenericTypeArguments[0]).Invoke(null, [null]);
        }
    }
}

internal sealed class SecretDashboardAuthenticationFixture : AuthenticationStateProvider
{
    private Task<AuthenticationState> _state = Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
        [new(ClaimTypes.Name, "named-secret-owner"), new(ClaimTypes.Role, nameof(TenantUserRole.Owner))], "Synthetic"))));

    internal static ClaimsPrincipal TenantUser() => new(new ClaimsIdentity(
        [new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
         new("contexthub:user_id", Guid.NewGuid().ToString("D"))], "Synthetic"));

    public override Task<AuthenticationState> GetAuthenticationStateAsync() => _state;

    internal void Set(ClaimsPrincipal user, bool notify = false) => Set(Task.FromResult(new AuthenticationState(user)), notify);

    internal void Set(Task<AuthenticationState> state, bool notify)
    {
        _state = state;
        if (notify) NotifyAuthenticationStateChanged(state);
    }
}
