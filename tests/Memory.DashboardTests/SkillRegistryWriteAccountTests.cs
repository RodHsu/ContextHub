using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class SkillRegistryWriteAccountTests
{
    public enum WriteOperation { Binding, ObserveSource, Reconcile }

    [Theory]
    [InlineData("confirmed")]
    [InlineData("wrong-receipt")]
    [InlineData("stale-read")]
    [InlineData("read-failed")]
    [InlineData("duplicate-read")]
    [InlineData("missing-bindings")]
    public async Task Binding_only_updates_the_selected_skill_after_account_bound_readback(string outcome)
    {
        var skill = Skill("Binding read-back fixture");
        var original = skill.Bindings.Single();
        var committed = original with { Revision = original.Revision + 1 };
        var persisted = skill with { MetadataVersion = skill.MetadataVersion + 1, Bindings = [committed] };
        var readback = outcome switch
        {
            "stale-read" => skill,
            "duplicate-read" => persisted with { Bindings = [committed, committed] },
            "missing-bindings" => persisted with { Bindings = null! },
            _ => persisted
        };
        var receipt = outcome == "wrong-receipt" ? committed with { SkillId = Guid.NewGuid() } : committed;
        await using var fixture = new PageFixture(skill, _ => Task.FromResult(skill),
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(receipt) }),
            readBound: _ => outcome == "read-failed"
                ? Task.FromException<SkillSummaryResult?>(new InvalidOperationException("fixture bind read failure"))
                : Task.FromResult<SkillSummaryResult?>(readback));
        await fixture.OpenAsync();
        var registryReads = fixture.RegistryAccounts.Count;

        await fixture.InvokeAsync(WriteOperation.Binding);

        fixture.Transport.Calls.Should().ContainSingle();
        fixture.RegistryAccounts.Should().HaveCount(registryReads);
        if (outcome == "wrong-receipt")
            fixture.BoundSkillReads.Should().BeEmpty();
        else
            fixture.BoundSkillReads.Should().ContainSingle().Which.Should().Be((skill.Id, fixture.Account));

        fixture.HasText("已核對更新後的綁定").Should().Be(outcome == "confirmed");
        fixture.HasText("無法核對綁定回應").Should().Be(outcome == "wrong-receipt");
        fixture.HasText("目前的綁定與回執不一致").Should().Be(outcome is "stale-read" or "duplicate-read" or "missing-bindings");
        fixture.HasText("已收到綁定更新回執").Should().Be(outcome == "read-failed");

        await fixture.InvokeAsync(WriteOperation.Binding);
        fixture.Transport.Calls.Should().HaveCount(2);
        Read<SkillBindingUpsertRequest>(fixture.Transport.Calls[1]).ExpectedRevision
            .Should().Be(outcome == "confirmed" ? committed.Revision : original.Revision);
    }

    [Theory]
    [InlineData("confirmed", true)]
    [InlineData("wrong-receipt", false)]
    [InlineData("different-observation", false)]
    [InlineData("wrong-skill-in-list", false)]
    public async Task Source_observation_reports_success_only_after_the_same_account_reads_back_the_receipt(
        string outcome, bool confirmed)
    {
        var skill = Skill("Source observation read-back fixture");
        SkillSourceObservationResult? sent = null;
        await using var fixture = new PageFixture(skill, _ => Task.FromResult(skill), call =>
        {
            var receipt = ObservationReceipt(Read<SkillSourceObservationRequest>(call));
            sent = outcome == "wrong-receipt" ? receipt with { SourceRef = "wrong-source" } : receipt;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(sent) });
        }, readObservations: (_, _) => Task.FromResult<IReadOnlyList<SkillSourceObservationResult>>(sent switch
        {
            null => [],
            _ when outcome == "different-observation" => [sent with { ObservationId = Guid.NewGuid() }],
            _ when outcome == "wrong-skill-in-list" => [sent with { SkillId = Guid.NewGuid() }],
            _ => [sent]
        }));
        await fixture.OpenAsync();
        var priorReads = fixture.ObservationAccounts.Count;
        var registryReads = fixture.RegistryAccounts.Count;

        await fixture.InvokeAsync(WriteOperation.ObserveSource);

        fixture.Transport.Calls.Should().ContainSingle();
        fixture.ObservationAccounts.Skip(priorReads).Should().HaveCount(outcome == "wrong-receipt" ? 0 : 1)
            .And.OnlyContain(account => account == fixture.Account);
        fixture.RegistryAccounts.Should().HaveCount(registryReads);
        fixture.HasText("已核對新增的來源觀測").Should().Be(confirmed);
        fixture.HasText("無法核對來源觀測回應").Should().Be(outcome == "wrong-receipt");
        fixture.HasText("目前的來源觀測與回執不一致").Should().Be(outcome == "different-observation");
        fixture.HasText("無法核對來源觀測清單").Should().Be(outcome == "wrong-skill-in-list");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Skill_writes_preserve_method_body_and_act_as_route(bool legacy)
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var account = legacy ? null : authentication.Account;
        using var transport = new WriteTransport(request => Task.FromResult(Success(request)));
        using var http = CreateHttp(transport, legacy ? new DefaultHttpContext { User = LegacyOwner() } : null);
        var api = new ContextHubApiClient(http);
        var skill = Skill("Fixture skill");

        await SendWritesAsync(api, skill.Id, account);

        transport.Calls.Select(call => (call.Method, call.Path)).Should().Equal(
            (HttpMethod.Put, $"/api/skills/{skill.Id:D}/bindings"),
            (HttpMethod.Post, $"/api/skills/{skill.Id:D}/source-observations"),
            (HttpMethod.Post, "/api/skills/analytics/reconcile"));
        transport.Calls.Should().OnlyContain(call => call.Account == account &&
            call.Tenant == (account == null ? "" : account.TenantId.ToString("D")) &&
            call.User == (account == null ? "" : account.UserId.ToString("D")) &&
            call.Username == (legacy ? "LegacyOwner" : "") && call.SessionId == "");
        Read<SkillBindingUpsertRequest>(transport.Calls[0]).Should().Be(Binding(skill.Id));
        Read<SkillSourceObservationRequest>(transport.Calls[1]).Should().Be(Observation(skill.Id));
        Read<SkillTelemetryReconciliationRequest>(transport.Calls[2]).Should().Be(Reconciliation);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task Scoped_and_legacy_writes_preserve_original_http_error_path(HttpStatusCode status)
    {
        using var transport = new WriteTransport(_ => Task.FromResult(Failure(status)));
        using var http = CreateHttp(transport);
        var api = new ContextHubApiClient(http);
        var account = new SkillCanonicalTagPanelTests.TagAuthenticationState().Account;
        var skillId = Guid.NewGuid();
        var text = $"API 回應 {(int)status} {status}：fixture server detail";

        foreach (var actor in new DashboardExportAccount?[] { account, null })
        {
            foreach (var operation in Enum.GetValues<WriteOperation>())
            {
                var send = () => SendAsync(api, operation, skillId, actor);
                var error = await send.Should().ThrowExactlyAsync<InvalidOperationException>();
                error.Which.Message.Should().Be(text);
                error.Which.InnerException.Should().BeNull();
            }
        }

        transport.Calls.Select(call => call.Account).Should().Equal(account, account, account, null, null, null);
    }

    [Fact]
    public async Task Captured_skill_writes_reject_a_stale_ambient_account_before_sending()
    {
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var captured = authentication.Account;
        authentication.ChangeAccount(notify: false);
        var ambient = new DefaultHttpContext { User = (await authentication.GetAuthenticationStateAsync()).User };
        using var transport = new WriteTransport(request => Task.FromResult(Success(request)));
        using var http = CreateHttp(transport, ambient);
        var api = new ContextHubApiClient(http);

        foreach (var operation in Enum.GetValues<WriteOperation>())
        {
            var send = () => SendAsync(api, operation, Guid.NewGuid(), captured);
            await send.Should().ThrowAsync<UnauthorizedAccessException>();
        }

        transport.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Skills_page_uses_captured_account_or_named_legacy_and_preserves_user_inputs(bool legacy)
    {
        var skill = Skill("Fixture skill");
        await using var fixture = new PageFixture(skill, _ => Task.FromResult(skill), request => Task.FromResult(Success(request)), legacy);
        await fixture.OpenAsync();

        await fixture.InvokeAsync(WriteOperation.Binding);
        await fixture.InvokeAsync(WriteOperation.ObserveSource);
        await fixture.InvokeAsync(WriteOperation.Reconcile);

        var calls = fixture.Transport.Calls;
        calls.Should().HaveCount(3).And.OnlyContain(call => call.Account == fixture.Account);
        var binding = Read<SkillBindingUpsertRequest>(calls[0]);
        binding.Should().BeEquivalentTo(new SkillBindingUpsertRequest(skill.Id, SkillBindingScope.Project, "ContextHub",
            SkillBindingMode.Recommended, "*", 17, binding.IdempotencyKey));
        binding.IdempotencyKey.Should().MatchRegex("^dashboard-binding-[0-9a-f]{32}$");
        var observation = Read<SkillSourceObservationRequest>(calls[1]);
        observation.Should().Be(new SkillSourceObservationRequest(skill.Id, skill.Versions[0].SourceRef, "", "", true, false, false,
            "dashboard:manual-refresh", observation.IdempotencyKey));
        observation.IdempotencyKey.Should().MatchRegex("^dashboard-source-[0-9a-f]{32}$");
        var reconciliation = Read<SkillTelemetryReconciliationRequest>(calls[2]);
        reconciliation.Should().Be(new SkillTelemetryReconciliationRequest(90, 1095, reconciliation.IdempotencyKey));
        reconciliation.IdempotencyKey.Should().MatchRegex("^dashboard-reconcile-[0-9a-f]{32}$");
    }

    [Theory]
    [InlineData(SkillBindingScope.Project, "ContextHub", "  ContextHub  ", true)]
    [InlineData(SkillBindingScope.Project, "Team/Skill", "Team/\u017Fkill", true)]
    [InlineData(SkillBindingScope.Project, "Team/One", "Team/Two", false)]
    [InlineData(SkillBindingScope.Project, "default", "   ", false)]
    [InlineData(SkillBindingScope.Tenant, "", "   ", true)]
    [InlineData(SkillBindingScope.Tenant, "policy", "  POLICY  ", true)]
    [InlineData(SkillBindingScope.Repository, "org/repository", "  Org/Repository  ", true)]
    [InlineData(SkillBindingScope.Repository, "org/\u03C3", "ORG/\u03C2", false)]
    [InlineData(SkillBindingScope.AgentType, "codex", "  CODEX  ", true)]
    [InlineData(SkillBindingScope.Execution, "run-42", "  RUN-42  ", true)]
    public async Task Skills_page_matches_binding_revision_with_the_servers_scope_rules(
        SkillBindingScope scope, string existingScopeValue, string requestedScopeValue, bool matchesExisting)
    {
        var skill = Skill("Fixture skill");
        var binding = skill.Bindings.Single() with { Scope = scope, ScopeValue = existingScopeValue };
        skill = skill with { Bindings = [binding] };
        await using var fixture = new PageFixture(skill, _ => Task.FromResult(skill), request => Task.FromResult(Success(request)));
        await fixture.OpenAsync();

        await fixture.SetBindingScopeAsync(scope, requestedScopeValue);
        await fixture.InvokeAsync(WriteOperation.Binding);

        var call = fixture.Transport.Calls.Should().ContainSingle().Which;
        var request = Read<SkillBindingUpsertRequest>(call);
        call.Account.Should().Be(fixture.Account);
        request.Scope.Should().Be(scope);
        request.ScopeValue.Should().Be(requestedScopeValue);
        request.ExpectedRevision.Should().Be(matchesExisting ? binding.Revision : null);
    }

    [Theory]
    [InlineData(WriteOperation.Binding)]
    [InlineData(WriteOperation.ObserveSource)]
    public async Task Skills_page_sends_the_inputs_visible_when_the_user_submits(WriteOperation operation)
    {
        var skill = Skill("Fixture skill");
        await using var fixture = new PageFixture(skill, _ => Task.FromResult(skill), request => Task.FromResult(Success(request)));
        await fixture.OpenAsync();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.PauseNextAccountRead(entered, resume.Task);
        var pending = fixture.InvokeAsync(operation);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (operation == WriteOperation.Binding)
                await fixture.SetBindingScopeAsync(SkillBindingScope.Project, "AnotherProject");
            else
                await fixture.SetSourceAvailabilityAsync(false);
            fixture.Transport.Calls.Should().BeEmpty();
        }
        finally
        {
            resume.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }

        var call = fixture.Transport.Calls.Should().ContainSingle().Which;
        call.Account.Should().Be(fixture.Account);
        if (operation == WriteOperation.Binding)
        {
            var request = Read<SkillBindingUpsertRequest>(call);
            request.ScopeValue.Should().Be("ContextHub");
            request.ExpectedRevision.Should().Be(17);
        }
        else
        {
            var request = Read<SkillSourceObservationRequest>(call);
            request.SourceAvailable.Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(WriteOperation.Binding, false)]
    [InlineData(WriteOperation.ObserveSource, false)]
    [InlineData(WriteOperation.Reconcile, false)]
    [InlineData(WriteOperation.Binding, true)]
    [InlineData(WriteOperation.ObserveSource, true)]
    [InlineData(WriteOperation.Reconcile, true)]
    public async Task An_old_accounts_write_completion_cannot_refresh_or_set_an_error_on_the_new_account(WriteOperation operation, bool fail)
    {
        var original = Skill("Original account skill");
        var current = Skill("Current account skill");
        var started = new TaskCompletionSource<WriteCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        DashboardExportAccount? originalAccount = null;
        await using var fixture = new PageFixture(original, account => Task.FromResult(account == originalAccount ? original : current),
            call =>
            {
                started.TrySetResult(call);
                return stale.Task;
            });
        originalAccount = fixture.Account;
        await fixture.OpenAsync();
        var pending = fixture.InvokeAsync(operation);
        try
        {
            var call = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            call.Account.Should().Be(originalAccount);
            call.User.Should().Be(originalAccount!.UserId.ToString("D"));

            await fixture.ChangeAccountAsync();
            await fixture.RefreshAsync();
            fixture.HasText(current.Name).Should().BeTrue();
            var baselineReads = (fixture.RegistryAccounts.Count, fixture.ObservationAccounts.Count);

            stale.SetResult(fail ? Failure(HttpStatusCode.Forbidden) : Success(call));
            await pending.WaitAsync(TimeSpan.FromSeconds(5));

            (fixture.RegistryAccounts.Count, fixture.ObservationAccounts.Count).Should().Be(baselineReads);
            fixture.Transport.Calls.Should().ContainSingle();
            fixture.HasText(current.Name).Should().BeTrue();
            fixture.HasText(original.Name).Should().BeFalse();
            var staleError = operation switch
            {
                WriteOperation.Binding => "儲存綁定失敗",
                WriteOperation.ObserveSource => "記錄來源觀測失敗",
                _ => "彙總遙測失敗"
            };
            fixture.HasText(staleError).Should().BeFalse();
        }
        finally
        {
            stale.TrySetCanceled();
        }
    }

    private static readonly SkillTelemetryReconciliationRequest Reconciliation = new(90, 1095, "fixture-reconcile");
    private static SkillBindingUpsertRequest Binding(Guid id) => new(id, SkillBindingScope.Project, "Team/One",
        SkillBindingMode.Recommended, "^1", 17, "fixture-binding");
    private static SkillSourceObservationRequest Observation(Guid id) => new(id, "repository:skill", "fixture-revision",
        "fixture-hash", true, false, false, "fixture-evidence", "fixture-observation");

    private static async Task SendWritesAsync(ContextHubApiClient api, Guid id, DashboardExportAccount? account)
    {
        foreach (var operation in Enum.GetValues<WriteOperation>())
            await SendAsync(api, operation, id, account);
    }

    private static Task SendAsync(ContextHubApiClient api, WriteOperation operation, Guid id, DashboardExportAccount? account)
        => (operation, account) switch
        {
            (WriteOperation.Binding, { } actor) => api.UpsertSkillBindingAsync(Binding(id), actor, default),
            (WriteOperation.Binding, null) => api.UpsertSkillBindingAsync(Binding(id), default),
            (WriteOperation.ObserveSource, { } actor) => api.RecordSkillSourceObservationAsync(Observation(id), actor, default),
            (WriteOperation.ObserveSource, null) => api.RecordSkillSourceObservationAsync(Observation(id), default),
            (WriteOperation.Reconcile, { } actor) => api.ReconcileSkillTelemetryAsync(Reconciliation, actor, default),
            (WriteOperation.Reconcile, null) => api.ReconcileSkillTelemetryAsync(Reconciliation, default),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

    private static HttpClient CreateHttp(WriteTransport transport, HttpContext? context = null)
        => new(new DashboardActAsDelegatingHandler(new HttpContextAccessor { HttpContext = context }) { InnerHandler = transport })
        {
            BaseAddress = new Uri("https://context-hub.example.test")
        };

    private static HttpResponseMessage Success(WriteCall call)
    {
        object payload = call.Path.Split('/')[^1] switch
        {
            "bindings" => SkillBinding(Read<SkillBindingUpsertRequest>(call).SkillId),
            "source-observations" => ObservationReceipt(Read<SkillSourceObservationRequest>(call)),
            "reconcile" => new SkillTelemetryReconciliationResult(Guid.NewGuid(), 0, 0, 0, 0, 0, 90, 1095, DateTimeOffset.UnixEpoch, false),
            _ => throw new InvalidOperationException(call.Path)
        };
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };
    }

    private static HttpResponseMessage Failure(HttpStatusCode status)
        => new(status) { Content = JsonContent.Create(new { detail = "fixture server detail" }) };

    private static T Read<T>(WriteCall call) => JsonSerializer.Deserialize<T>(call.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private static SkillBindingResult SkillBinding(Guid id)
        => new(Guid.NewGuid(), id, SkillBindingScope.Project, "ContextHub", SkillBindingMode.Recommended, "*", 17, DateTimeOffset.UnixEpoch);

    private static SkillSourceObservationResult ObservationReceipt(SkillSourceObservationRequest request)
        => new(Guid.NewGuid(), request.SkillId, SkillSourceDriftStatus.InSync, request.SourceRef.Trim(),
            request.ObservedRevision.Trim(), request.ObservedContentHash.Trim().ToLowerInvariant(), request.SourceAvailable,
            request.SignatureVerified, false, false, "{}", DateTimeOffset.UnixEpoch, false);

    private static SkillSummaryResult Skill(string name)
    {
        var id = Guid.NewGuid();
        var version = new SkillVersionSummaryResult(Guid.NewGuid(), id, "1.0.0", SkillLifecycleStatus.Published, "fixture",
            [], [], [], SkillSourceKind.Repository, "repository:fixture", "revision", SkillTrustLevel.SourceVerified, false,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, null);
        return new(id, name, name, "Fixture skill", "", [], [], "MIT", [], SkillRiskLevel.Low, 1, "fixture", version.Id,
            [SkillBinding(id)], [version], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
    }

    private static ClaimsPrincipal LegacyOwner()
        => new(new ClaimsIdentity([new(ClaimTypes.Name, "LegacyOwner"), new(ClaimTypes.Role, TenantUserRole.Owner.ToString())], "Cookies"));

    private sealed record WriteCall(HttpMethod Method, string Path, string Body, DashboardExportAccount? Account,
        string Tenant, string User, string Username, string SessionId);

    private sealed class WriteTransport(Func<WriteCall, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<WriteCall> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            var call = new WriteCall(request.Method, request.RequestUri!.AbsolutePath,
                await request.Content!.ReadAsStringAsync(cancellationToken), account,
                Header("TenantId"), Header("UserId"), Header("Username"), Header("Dashboard-Session-Id"));
            Calls.Add(call);
            return await respond(call);

            string Header(string name) => request.Headers.TryGetValues($"X-ContextHub-Act-As-{name}", out var values)
                ? values.Single()
                : "";
        }
    }

    private sealed class PageFixture : IAsyncDisposable
    {
        private readonly SkillSummaryResult original;
        private readonly ServiceProvider services;
        private readonly WorkItemEditorTestRenderer renderer;
        private readonly PausableAuthentication authentication = new();
        private readonly bool legacy;
        private readonly HttpClient http;
        public DashboardExportAccount? Account => legacy ? null : authentication.Account;
        public WriteTransport Transport { get; }
        public List<DashboardExportAccount?> RegistryAccounts { get; } = [];
        public List<DashboardExportAccount?> ObservationAccounts { get; } = [];
        public List<(Guid SkillId, DashboardExportAccount? Account)> BoundSkillReads { get; } = [];

        public PageFixture(SkillSummaryResult original, Func<DashboardExportAccount?, Task<SkillSummaryResult>> readRegistry,
            Func<WriteCall, Task<HttpResponseMessage>> respond, bool legacy = false,
            Func<DashboardExportAccount?, Task<SkillSummaryResult?>>? readBound = null,
            Func<Guid, DashboardExportAccount?, Task<IReadOnlyList<SkillSourceObservationResult>>>? readObservations = null)
        {
            this.original = original;
            this.legacy = legacy;
            Transport = new WriteTransport(respond);
            http = CreateHttp(Transport, legacy ? new DefaultHttpContext { User = LegacyOwner() } : null);
            var writes = new ContextHubApiClient(http);
            var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
            {
                nameof(IContextHubApiClient.GetSkillsAsync) => ReadRegistryAsync(AccountArg(args, 2)),
                nameof(IContextHubApiClient.GetBoundSkillAsync) => ReadBoundAsync((Guid)args[0]!, AccountArg(args, 1)),
                nameof(IContextHubApiClient.GetSkillSourceObservationsAsync) => ReadObservationsAsync((Guid)args[0]!, AccountArg(args, 1)),
                nameof(IContextHubApiClient.GetSkillAnalyticsAsync) => Empty<SkillTelemetryAggregateResult>(),
                nameof(IContextHubApiClient.GetSkillAnalyticsTrendAsync) => Empty<SkillTelemetryTrendPointResult>(),
                nameof(IContextHubApiClient.GetSkillGovernanceAsync) => Task.FromResult<SkillMetadataGovernanceReviewResult>(null!),
                nameof(IContextHubApiClient.GetSkillSearchGenerationsAsync) => Empty<SkillSearchGenerationResult>(),
                nameof(IContextHubApiClient.GetSkillResolutionsAsync) => Empty<SkillResolutionDetailResult>(),
                nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Empty<ProjectInformationListItem>(),
                nameof(IContextHubApiClient.UpsertSkillBindingAsync) => AccountArg(args, 1) is { } bindingAccount
                    ? writes.UpsertSkillBindingAsync((SkillBindingUpsertRequest)args[0]!, bindingAccount, (CancellationToken)args[^1]!)
                    : writes.UpsertSkillBindingAsync((SkillBindingUpsertRequest)args[0]!, (CancellationToken)args[^1]!),
                nameof(IContextHubApiClient.RecordSkillSourceObservationAsync) => AccountArg(args, 1) is { } observationAccount
                    ? writes.RecordSkillSourceObservationAsync((SkillSourceObservationRequest)args[0]!, observationAccount, (CancellationToken)args[^1]!)
                    : writes.RecordSkillSourceObservationAsync((SkillSourceObservationRequest)args[0]!, (CancellationToken)args[^1]!),
                nameof(IContextHubApiClient.ReconcileSkillTelemetryAsync) => AccountArg(args, 1) is { } telemetryAccount
                    ? writes.ReconcileSkillTelemetryAsync((SkillTelemetryReconciliationRequest)args[0]!, telemetryAccount, (CancellationToken)args[^1]!)
                    : writes.ReconcileSkillTelemetryAsync((SkillTelemetryReconciliationRequest)args[0]!, (CancellationToken)args[^1]!),
                _ => throw new InvalidOperationException(method)
            };
            services = new ServiceCollection().AddLogging().AddSingleton(api)
                .AddSingleton<AuthenticationStateProvider>(legacy ? new LegacyAuthentication() : authentication)
                .AddSingleton<NavigationManager>(new TestNavigationManager())
                .BuildServiceProvider();
            renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());

            async Task<IReadOnlyList<SkillSummaryResult>> ReadRegistryAsync(DashboardExportAccount? account)
            {
                RegistryAccounts.Add(account);
                return [await readRegistry(account)];
            }

            async Task<SkillSummaryResult?> ReadBoundAsync(Guid skillId, DashboardExportAccount? account)
            {
                BoundSkillReads.Add((skillId, account));
                return readBound is null ? await readRegistry(account) : await readBound(account);
            }

            Task<IReadOnlyList<SkillSourceObservationResult>> ReadObservationsAsync(Guid skillId, DashboardExportAccount? account)
            {
                ObservationAccounts.Add(account);
                return readObservations is null ? Empty<SkillSourceObservationResult>() : readObservations(skillId, account);
            }
        }

        public async Task OpenAsync()
        {
            await renderer.MountAsync<Skills>();
            await ClickAsync(original.Name);
        }

        public Task InvokeAsync(WriteOperation operation) => ClickAsync(operation switch
        {
            WriteOperation.Binding => "儲存綁定",
            WriteOperation.ObserveSource => "記錄來源觀測",
            WriteOperation.Reconcile => "彙總 Telemetry",
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        });

        public async Task ChangeAccountAsync()
        {
            await renderer.Dispatcher.InvokeAsync(() => authentication.ChangeAccount());
            await renderer.FlushAsync();
        }

        public Task RefreshAsync() => ClickAsync("重新整理");

        public void PauseNextAccountRead(TaskCompletionSource entered, Task resume)
            => authentication.NextRead = async state =>
            {
                entered.SetResult();
                await resume;
                return state;
            };

        public Task SetSourceAvailabilityAsync(bool value)
        {
            var checkbox = renderer.Elements()
                .SkipWhile(element => element.Tag != "label" || element.Text.Trim() != "來源可用")
                .Skip(1).First();
            return renderer.DispatchAsync(checkbox, "onchange", new ChangeEventArgs { Value = value });
        }

        public async Task SetBindingScopeAsync(SkillBindingScope scope, string value)
        {
            var scopeSelect = renderer.Elements()
                .SkipWhile(element => element.Tag != "label" || !element.Text.TrimStart().StartsWith("綁定範圍", StringComparison.Ordinal))
                .Skip(1).First(element => element.Tag == "select");
            await renderer.DispatchAsync(scopeSelect, "onchange", new ChangeEventArgs { Value = scope.ToString() });
            var scopeInput = renderer.Elements().Single(element => element.Tag == "input" && Equals(element.Attribute("value"), "ContextHub"));
            await renderer.DispatchAsync(scopeInput, "onchange", new ChangeEventArgs { Value = value });
        }

        public bool HasText(string value)
            => renderer.Elements().Any(element => element.Text.Contains(value, StringComparison.Ordinal));

        private Task ClickAsync(string text)
            => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == text),
                "onclick", new MouseEventArgs());

        private static DashboardExportAccount? AccountArg(object?[] args, int index) => args[index] as DashboardExportAccount;
        private static Task<IReadOnlyList<T>> Empty<T>() => Task.FromResult<IReadOnlyList<T>>([]);

        public async ValueTask DisposeAsync()
        {
            await renderer.DisposeRendererAsync();
            services.Dispose();
            http.Dispose();
        }
    }

    private sealed class PausableAuthentication : AuthenticationStateProvider
    {
        private readonly SkillCanonicalTagPanelTests.TagAuthenticationState current = new();
        public DashboardExportAccount Account => current.Account;
        public Func<AuthenticationState, Task<AuthenticationState>>? NextRead { get; set; }

        public override async Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var read = NextRead;
            NextRead = null;
            var state = await current.GetAuthenticationStateAsync();
            return read is null ? state : await read(state);
        }

        public void ChangeAccount()
        {
            current.ChangeAccount(notify: false);
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }
    }

    private sealed class LegacyAuthentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(LegacyOwner()));
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/skills");
        protected override void NavigateToCore(string uri, bool forceLoad) => Uri = ToAbsoluteUri(uri).AbsoluteUri;
    }
}
