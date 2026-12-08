using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class ConversationAdjudicationPanelTests
{
    [Theory]
    [InlineData(false, "evidence")]
    [InlineData(false, "previous-status")]
    [InlineData(false, "outcome")]
    [InlineData(true, "evidence")]
    public async Task An_unconfirmed_apply_recovers_only_with_the_exact_original_request_and_matching_receipt(bool resend, string mismatch)
    {
        using var fixture = new Fixture
        {
            AlterSecondReceipt = receipt => mismatch switch
            {
                "evidence" => receipt with { EvidenceFingerprint = new string('c', 64) },
                "previous-status" => receipt with { PreviousStatus = "Deferred" },
                "outcome" => receipt with { Outcome = "ResolvedRejectedProposal" },
                _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
            }
        };
        await using var renderer = fixture.CreateRenderer();
        await renderer.MountAsync<ConversationAdjudicationPanel>();
        await ClickAsync(renderer, "載入可裁決專案");
        await ChangeAsync(renderer, "conversation-adjudication-project", fixture.ProjectId);
        await SubmitAsync(renderer, "裁決預覽");
        await ClickAsync(renderer, fixture.Candidate.Title);
        await ChangeAsync(renderer, "conversation-adjudication-action", nameof(ConversationAdjudicationAction.Reconcile));
        await ChangeAsync(renderer, "conversation-adjudication-run", "operator-review");
        await ChangeAsync(renderer, "conversation-adjudication-reason", "Reviewed the archived source.");
        await renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "form" &&
            Equals(element.Attribute("aria-labelledby"), "conversation-adjudication-confirm-title")), "onsubmit", EventArgs.Empty);

        fixture.Writes.Should().ContainSingle();
        var original = fixture.Writes.Single();
        original.Request.ExpectedEvidenceToken.Should().Be(fixture.Candidate.EvidenceToken);
        original.Request.InsightId.Should().Be(fixture.Candidate.InsightId);
        original.Request.OperationId.Should().NotBeEmpty();
        fixture.Recovery.Read(original.Account)!.Request.Should().Be(original.Request);

        await ClickAsync(renderer, "查詢裁決回執");
        fixture.Recovery.Read(original.Account).Should().NotBeNull();
        if (resend)
        {
            await ClickAsync(renderer, "重送同一裁決請求");
        }
        else
        {
            await ClickAsync(renderer, "查詢裁決回執");
            fixture.Recovery.Read(original.Account).Should().NotBeNull();
            await ClickAsync(renderer, "查詢裁決回執");
        }

        fixture.Writes.Should().HaveCount(resend ? 2 : 1).And.OnlyContain(attempt => attempt == original);
        fixture.Lookups.Should().HaveCount(resend ? 1 : 3).And.OnlyContain(attempt =>
            attempt.Request == original.Request && attempt.Account == original.Account && attempt.Json == original.Json);
        fixture.Recovery.Read(original.Account).Should().BeNull();
        renderer.Elements().Should().Contain(element => element.Text.Contains("裁決已確認") &&
            element.Text.Contains(original.Request.OperationId.ToString("D")));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("total")]
    [InlineData("unavailable-action")]
    public async Task Inconsistent_preview_never_offers_a_decision(string scenario)
    {
        using var fixture = new Fixture
        {
            AlterPreview = page => scenario switch
            {
                "duplicate" => page with
                {
                    Preview = page.Preview with { TotalCount = 2, Items = [page.Preview.Items[0], page.Preview.Items[0]] }
                },
                "total" => page with { Preview = page.Preview with { HasMore = true } },
                "unavailable-action" => page with
                {
                    Preview = page.Preview with { Items = [page.Preview.Items[0] with { CanReconcile = false }] }
                },
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            }
        };
        await using var renderer = fixture.CreateRenderer();
        await renderer.MountAsync<ConversationAdjudicationPanel>();
        await ClickAsync(renderer, "載入可裁決專案");
        await ChangeAsync(renderer, "conversation-adjudication-project", fixture.ProjectId);
        await SubmitAsync(renderer, "裁決預覽");

        renderer.Elements().Should().Contain(element => element.Text.Contains("無法核對裁決預覽"));
        renderer.Elements().Should().NotContain(element => element.Text.Contains(fixture.Candidate.Title));
        fixture.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task Pagination_requires_the_same_inventory_and_restarts_after_a_conflict()
    {
        using var fixture = new Fixture { PagedPreview = true };
        await using var renderer = fixture.CreateRenderer();
        await renderer.MountAsync<ConversationAdjudicationPanel>();
        await ClickAsync(renderer, "載入可裁決專案");
        await ChangeAsync(renderer, "conversation-adjudication-project", fixture.ProjectId);
        await SubmitAsync(renderer, "裁決預覽");
        await ClickAsync(renderer, "下一頁");

        renderer.Elements().Should().Contain(element => element.Text.Contains(fixture.Candidate.Title));
        fixture.RejectContinuation = true;
        await ClickAsync(renderer, "上一頁");
        renderer.Elements().Should().Contain(element => element.Text.Contains("無法核對裁決預覽"));
        renderer.Elements().Should().NotContain(element => element.Text.Contains(fixture.Candidate.Title));
        await SubmitAsync(renderer, "裁決預覽");

        fixture.PreviewRequests.Should().Equal(
            (0, null), (25, Fixture.InventoryToken), (0, Fixture.InventoryToken), (0, null));
        renderer.Elements().Should().Contain(element => element.Text.Contains("Other candidate 1"));
        fixture.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_late_preview_is_discarded_after_a_role_downgrade_for_the_same_account()
    {
        using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforePreview = async () =>
        {
            entered.TrySetResult();
            await wait.Task;
        };
        await using var renderer = fixture.CreateRenderer();
        await renderer.MountAsync<ConversationAdjudicationPanel>();
        await ClickAsync(renderer, "載入可裁決專案");
        await ChangeAsync(renderer, "conversation-adjudication-project", fixture.ProjectId);
        var load = SubmitAsync(renderer, "裁決預覽");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.Authentication.SetRole(TenantUserRole.Member);
            await renderer.FlushAsync();
        }
        finally
        {
            wait.TrySetResult();
            await load;
        }
        renderer.Elements().Should().NotContain(element => element.Text.Contains(fixture.Candidate.Title));
        fixture.Writes.Should().BeEmpty();
    }

    private static Task ClickAsync(WorkItemEditorTestRenderer renderer, string text)
        => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == text),
            "onclick", new MouseEventArgs());

    private static Task ChangeAsync(WorkItemEditorTestRenderer renderer, string id, string value)
        => renderer.DispatchAsync(renderer.Elements().Single(element => Equals(element.Attribute("id"), id)),
            "onchange", new ChangeEventArgs { Value = value });

    private static Task SubmitAsync(WorkItemEditorTestRenderer renderer, string label)
        => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "form" &&
            Equals(element.Attribute("aria-label"), label)), "onsubmit", EventArgs.Empty);

    private sealed class Fixture : IDisposable
    {
        public static readonly string InventoryToken = new('d', 64);
        private readonly HttpClient _http;
        private readonly ServiceProvider _services;
        private readonly ConversationAdjudicationCandidate[] _firstPage;
        public string ProjectId { get; } = "Team/ContextHub";
        public ConversationAdjudicationCandidate Candidate { get; }
        public TestAuthentication Authentication { get; } = new();
        public ConversationAdjudicationRecovery Recovery { get; } = new();
        public List<Attempt> Writes { get; } = [];
        public List<Attempt> Lookups { get; } = [];
        public List<(int Offset, string? Token)> PreviewRequests { get; } = [];
        public bool PagedPreview { get; init; }
        public bool RejectContinuation { get; set; }
        public Func<Task>? BeforePreview { get; set; }
        public Func<ConversationAdjudicationReceipt, ConversationAdjudicationReceipt> AlterSecondReceipt { get; init; } = receipt => receipt;
        public Func<ConversationAdjudicationReviewPage, ConversationAdjudicationReviewPage> AlterPreview { get; init; } = page => page;

        public Fixture()
        {
            Candidate = new(Guid.NewGuid(), ProjectId, "Archived synthetic decision", ConversationPromotionStatus.RequiresUserDecision,
                new string('a', 64), new string('b', 64), "ResolvedWithoutDelete", true, false);
            _firstPage = Enumerable.Range(1, 25).Select(index => Candidate with
            {
                InsightId = Guid.NewGuid(),
                Title = $"Other candidate {index}"
            }).ToArray();
            _http = new HttpClient(new Transport(HandleAsync)) { BaseAddress = new("https://backend.test") };
            _services = new ServiceCollection().AddLogging().AddSingleton<AuthenticationStateProvider>(Authentication)
                .AddSingleton(Recovery).AddSingleton<IContextHubApiClient>(new ContextHubApiClient(_http)).BuildServiceProvider();
        }

        public WorkItemEditorTestRenderer CreateRenderer() => new(_services, _services.GetRequiredService<ILoggerFactory>());

        private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage message, CancellationToken ct)
        {
            message.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account).Should().BeTrue();
            switch (message.RequestUri!.AbsolutePath)
            {
                case "/api/projects/information/":
                    return Json(new[] { new ProjectInformationListItem(new(Guid.NewGuid(), ProjectId, "ContextHub", "", DateTimeOffset.UnixEpoch), 1) });
                case "/api/conversations/adjudication-preview":
                    var query = QueryHelpers.ParseQuery(message.RequestUri.Query);
                    query["includeActions"].ToString().Should().Be("true");
                    query["includeInventoryToken"].ToString().Should().Be("true");
                    var offset = int.Parse(query["offset"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
                    var token = query.TryGetValue("expectedInventoryToken", out var expected) ? expected.ToString() : null;
                    PreviewRequests.Add((offset, token));
                    if (RejectContinuation && token is not null)
                        return new(HttpStatusCode.Conflict);
                    if (BeforePreview is { } wait) await wait();
                    var items = PagedPreview && offset == 0 ? _firstPage : [Candidate];
                    var preview = new ConversationAdjudicationPreviewResult(ProjectId, PagedPreview ? 26 : 1,
                        1, 0, offset, PagedPreview && offset == 0, items)
                    {
                        InventoryToken = InventoryToken
                    };
                    return Json(AlterPreview(new ConversationAdjudicationReviewPage(preview, items.ToDictionary(
                        candidate => candidate.InsightId, _ => (IReadOnlyList<ConversationAdjudicationAction>)
                            new[] { ConversationAdjudicationAction.Reconcile }))));
                case "/api/conversations/adjudications":
                    var write = await ReadAttemptAsync(message, account!, ct);
                    Writes.Add(write);
                    if (Writes.Count == 1) throw new HttpRequestException("Synthetic response loss");
                    return Json(Receipt(write.Request) with { IsReplay = true });
                case "/api/conversations/adjudications/receipt-lookup":
                    var attempt = await ReadAttemptAsync(message, account!, ct);
                    Lookups.Add(attempt);
                    var request = attempt.Request;
                    var receipt = Receipt(request);
                    return Json(new ConversationAdjudicationReceiptLookupResult(request.OperationId, Lookups.Count switch
                    {
                        1 => null,
                        2 => AlterSecondReceipt(receipt),
                        _ => receipt
                    }));
                default:
                    throw new InvalidOperationException($"Unexpected synthetic request {message.RequestUri.AbsolutePath}");
            }
        }

        private ConversationAdjudicationReceipt Receipt(ConversationAdjudicationRequest request) => new(
            request.OperationId, request.InsightId, request.ProjectId, request.Action.ToString(), "ResolvedWithoutDelete",
            "RequiresUserDecision", "Skipped", request.Reason, request.GovernanceRunId, Candidate.EvidenceFingerprint,
            DateTimeOffset.UnixEpoch, false);

        private static HttpResponseMessage Json<T>(T payload) => new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };

        private static async Task<Attempt> ReadAttemptAsync(HttpRequestMessage message, DashboardExportAccount account, CancellationToken ct)
        {
            var json = await message.Content!.ReadAsStringAsync(ct);
            var request = JsonSerializer.Deserialize<ConversationAdjudicationRequest>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            return new(request, account, json);
        }

        public void Dispose()
        {
            _services.Dispose();
            _http.Dispose();
        }
    }

    private sealed record Attempt(ConversationAdjudicationRequest Request, DashboardExportAccount Account, string Json);

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class TestAuthentication : AuthenticationStateProvider
    {
        private readonly Guid _tenant = Guid.NewGuid(), _user = Guid.NewGuid(), _session = Guid.NewGuid();
        private TenantUserRole _role = TenantUserRole.Admin;

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity(
            [
                new("contexthub:tenant_id", _tenant.ToString("D")),
                new("contexthub:user_id", _user.ToString("D")),
                new(DashboardExportAccount.SessionIdClaim, _session.ToString("D")),
                new(ClaimTypes.Role, _role.ToString())
            ], "SyntheticCookie"))));

        public void SetRole(TenantUserRole role)
        {
            _role = role;
            NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }
    }
}
