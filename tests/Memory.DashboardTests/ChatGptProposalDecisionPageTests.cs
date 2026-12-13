using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class ChatGptProposalDecisionPageTests
{
    [Fact]
    public async Task Unconfirmed_work_item_result_can_confirm_the_same_proposal_without_a_reject_or_new_request()
    {
        using var handler = new ProposalHandler(HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = Services(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ChatGptProposals>();

        handler.ListQueries.Should().ContainSingle().Which.Should().NotContain("projectId=");
        await renderer.ClickAsync("proposal-approve");

        renderer.Elements().Should().Contain(element => element.Text.Contains("無法確認審核結果", StringComparison.Ordinal));
        renderer.Elements().Should().NotContain(element => element.Text.Contains("尚未寫入 ContextHub", StringComparison.Ordinal) ||
            element.Text.Contains("目前不會寫入", StringComparison.Ordinal));
        renderer.Find("proposal-readback").Text.Should().Contain("查詢原提案狀態");
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), "proposal-reject"));
        handler.Approvals.Should().ContainSingle().Which.Should().Be($"/api/chatgpt/proposals/{handler.Proposal.Id:D}/approve");

        await renderer.ClickAsync("proposal-readback");
        handler.Readbacks.Should().ContainSingle().Which.Should().Be($"/api/chatgpt/proposals/{handler.Proposal.Id:D}");
        handler.Approvals.Should().ContainSingle();
        await renderer.ClickAsync("proposal-replay");

        handler.Approvals.Should().Equal(
            $"/api/chatgpt/proposals/{handler.Proposal.Id:D}/approve",
            $"/api/chatgpt/proposals/{handler.Proposal.Id:D}/approve");
        renderer.Elements().Should().NotContain(element => element.Text.Contains("無法確認審核結果", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_definite_conflict_keeps_the_current_pending_proposal_without_marking_it_unconfirmed()
    {
        using var handler = new ProposalHandler(HttpStatusCode.Conflict);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = Services(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ChatGptProposals>();

        await renderer.ClickAsync("proposal-approve");

        renderer.Find("proposal-approve").Text.Should().Contain("批准寫入");
        renderer.Find("proposal-reject").Disabled.Should().BeFalse();
        renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "alert") &&
            element.Text.Contains("核對原提案", StringComparison.Ordinal));
        renderer.Elements().Should().NotContain(element => element.Text.Contains("無法確認審核結果", StringComparison.Ordinal));
        handler.Approvals.Should().HaveCount(1);
    }

    [Fact]
    public async Task An_uncertain_rejection_never_becomes_an_approval_recovery_action()
    {
        using var handler = new ProposalHandler(HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = Services(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ChatGptProposals>();

        await renderer.ClickAsync("proposal-reject");

        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), "proposal-approve") ||
            Equals(element.Attribute("data-testid"), "proposal-reject"));
        renderer.Find("proposal-readback").Text.Should().Contain("查詢原提案狀態");
        await renderer.ClickAsync("proposal-readback");
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), "proposal-replay"));
        handler.Approvals.Should().BeEmpty();
        handler.Rejections.Should().ContainSingle().Which.Should().Be($"/api/chatgpt/proposals/{handler.Proposal.Id:D}/reject");
    }

    [Fact]
    public async Task Confirmed_approval_remains_visible_if_refresh_fails()
    {
        using var handler = new ProposalHandler(HttpStatusCode.OK, failRefreshAfterApproval: true);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = Services(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ChatGptProposals>();

        await renderer.ClickAsync("proposal-approve");

        renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "alert") &&
            element.Text.Contains("刷新失敗", StringComparison.Ordinal));
        renderer.Elements().Should().Contain(element => element.Text == "已寫入");
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), "proposal-approve") ||
            Equals(element.Attribute("data-testid"), "proposal-reject"));
        handler.Approvals.Should().ContainSingle();
    }

    [Fact]
    public async Task An_unconfirmed_proposal_does_not_disable_other_proposals_and_a_404_hides_the_old_payload()
    {
        using var handler = new ProposalHandler(HttpStatusCode.ServiceUnavailable) { ShowAnotherProposal = true, MissingReadback = true };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = Services(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ChatGptProposals>();

        await renderer.ClickAsync("proposal-reject");
        var other = renderer.Elements().Single(element => element.Tag == "button" && element.Text == "另一筆提案");
        await renderer.DispatchAsync(other, "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        renderer.Find("proposal-approve").Disabled.Should().BeFalse();
        await renderer.ClickAsync("proposal-approve");
        handler.Approvals.Should().ContainSingle().Which.Should().Be($"/api/chatgpt/proposals/{handler.Other.Id:D}/approve");
        await renderer.ClickAsync("proposal-readback");

        renderer.Elements().Should().NotContain(element => element.Text.Contains("private-original-payload", StringComparison.Ordinal)
            || element.Text == "原提案");
        renderer.Find("proposal-unconfirmed").Text.Should().Contain(handler.Proposal.Id.ToString("D"));
        handler.Rejections.Should().ContainSingle();
    }

    [Fact]
    public async Task A_same_account_403_for_another_proposal_does_not_release_the_unconfirmed_decision()
    {
        using var handler = new ProposalHandler(HttpStatusCode.ServiceUnavailable) { ShowAnotherProposal = true, DenyOtherApproval = true };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = Services(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ChatGptProposals>();

        await renderer.ClickAsync("proposal-reject");
        var other = renderer.Elements().Single(element => element.Tag == "button" && element.Text == "另一筆提案");
        await renderer.DispatchAsync(other, "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await renderer.ClickAsync("proposal-approve");
        renderer.Elements().Should().NotContain(element => element.Text.Contains("private-original-payload", StringComparison.Ordinal));
        var refresh = renderer.Elements().Single(element => element.Tag == "button" && element.Text == "重新整理");
        await renderer.DispatchAsync(refresh, "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        renderer.Find("proposal-unconfirmed").Text.Should().Contain(handler.Proposal.Id.ToString("D"));
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), "proposal-approve") ||
            Equals(element.Attribute("data-testid"), "proposal-reject"));
    }

    [Fact]
    public async Task A_same_account_authentication_notification_does_not_release_an_unconfirmed_decision()
    {
        using var handler = new ProposalHandler(HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = Services(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ChatGptProposals>();
        await renderer.ClickAsync("proposal-reject");

        var authentication = (ProposalAuthentication)services.GetRequiredService<AuthenticationStateProvider>();
        await renderer.Dispatcher.InvokeAsync(authentication.Publish);

        handler.ListQueries.Should().ContainSingle();
        renderer.Find("proposal-unconfirmed").Text.Should().Contain(handler.Proposal.Id.ToString("D"));
        renderer.Elements().Should().NotContain(element => Equals(element.Attribute("data-testid"), "proposal-reject"));
    }

    private static ServiceProvider Services(HttpClient http) => new ServiceCollection().AddLogging()
        .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
        .AddSingleton<AuthenticationStateProvider, ProposalAuthentication>()
        .AddSingleton<NavigationManager>(new TestNavigationManager())
        .BuildServiceProvider();

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/chatgpt-proposals");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private sealed class ProposalAuthentication : AuthenticationStateProvider
    {
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly Guid _user = Guid.NewGuid();

        public void Publish() => NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new("contexthub:tenant_id", _tenant.ToString("D")), new("contexthub:user_id", _user.ToString("D"))], "test"))));
    }

    private sealed class ProposalHandler(HttpStatusCode firstOutcome, bool failRefreshAfterApproval = false) : HttpMessageHandler
    {
        public ChatGptProposalResult Proposal { get; } = new(
            Guid.NewGuid(), WorkItemProposalContract.ToolName, ChatGptProposalStatus.Pending,
            "ContextHub", "ContextHub", "原提案", "提案摘要", "{\"key\":\"private-original-payload\"}",
            "test", "", "", null, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        public ChatGptProposalResult Other { get; } = new(
            Guid.NewGuid(), "memory_upsert", ChatGptProposalStatus.Pending, "ContextHub", "ContextHub",
            "另一筆提案", "其他摘要", "{}", "test", "", "", null, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        public bool ShowAnotherProposal { get; init; }
        public bool MissingReadback { get; init; }
        public bool DenyOtherApproval { get; init; }
        public List<string> Approvals { get; } = [];
        public List<string> Rejections { get; } = [];
        public List<string> ListQueries { get; } = [];
        public List<string> Readbacks { get; } = [];
        private bool _applied;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account).Should().BeTrue();
            account.Should().NotBeNull();
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri!.AbsolutePath.EndsWith(Proposal.Id.ToString("D"), StringComparison.Ordinal))
                {
                    Readbacks.Add(request.RequestUri.AbsolutePath);
                    if (MissingReadback) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Proposal) });
                }
                ListQueries.Add(request.RequestUri!.Query);
                if (_applied && failRefreshAfterApproval)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(ShowAnotherProposal ? new[] { Proposal, Other } :
                        _applied ? Array.Empty<ChatGptProposalResult>() : [Proposal])
                });
            }

            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/reject", StringComparison.Ordinal))
            {
                Rejections.Add(path);
                return Task.FromResult(new HttpResponseMessage(firstOutcome));
            }
            if (request.Method != HttpMethod.Post || !path.EndsWith("/approve", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected test request.");
            Approvals.Add(path);
            if (path.Contains(Other.Id.ToString("D"), StringComparison.Ordinal))
                return Task.FromResult(DenyOtherApproval ? new HttpResponseMessage(HttpStatusCode.Forbidden) : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(Other with { Status = ChatGptProposalStatus.Applied, AppliedResourceId = Guid.NewGuid() })
                });
            if (Approvals.Count == 1 && firstOutcome != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(firstOutcome)
                {
                    Content = JsonContent.Create(new { code = firstOutcome == HttpStatusCode.Conflict ? "StaleReadVersion" : "ProposalOutcomeUnknown" })
                });
            _applied = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(Proposal with { Status = ChatGptProposalStatus.Applied, AppliedResourceId = Guid.NewGuid() })
            });
        }
    }
}
