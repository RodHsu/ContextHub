using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class SkillCanonicalTagPanelTests
{
    [Fact]
    public async Task Api_reads_one_encoded_project_and_distinguishes_empty_from_missing_route()
    {
        var skill = Guid.NewGuid();
        var page = Page(skill, "team/one", 25);
        using var handler = new Handler(page);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var api = new ContextHubApiClient(http);
        var account = new TagAuthenticationState().Account;

        (await api.GetSkillCanonicalTagsAsync(skill, "team/one", 25, 25, account, default))!.Items.Should().BeEmpty();
        handler.Account.Should().Be(account);
        handler.Method.Should().Be(HttpMethod.Get);
        handler.Uri!.AbsolutePath.Should().Be($"/api/skills/{skill:D}/canonical-tags");
        handler.Uri.Query.Should().Contain("projectId=team%2Fone").And.Contain("offset=25").And.Contain("limit=25");

        handler.Status = HttpStatusCode.NotFound;
        (await api.GetSkillCanonicalTagsAsync(skill, "team/one", 25, 25, account, default)).Should().BeNull();
        var invalid = () => api.GetSkillCanonicalTagsAsync(skill, "*", 0, 25, account, default);
        await invalid.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_project_is_required_and_paging_reads_the_same_explicit_scope()
    {
        var skill = Guid.NewGuid();
        var calls = new List<(Guid Skill, string Project, int Offset)>();
        await using var fixture = new Fixture((id, project, offset, _) =>
        {
            calls.Add((id, project, offset));
            return Task.FromResult<SkillCanonicalTagBindingsResult?>(project == "other" ? null
                : offset == 0 ? Page(id, project, offset, "Alpha", hasMore: true) : Page(id, project, offset));
        });
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));

        calls.Should().BeEmpty();
        fixture.Renderer.Elements().Where(element => element.Tag == "option").Select(element => element.Text.Trim())
            .Should().Equal("選擇專案", "one", "other");
        await ChangeProjectAsync(fixture.Renderer, "one");
        HasText(fixture.Renderer, "Alpha").Should().BeTrue();

        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "下頁標籤"), "onclick", new MouseEventArgs());
        HasText(fixture.Renderer, "目前沒有此 Skill").Should().BeTrue();
        HasText(fixture.Renderer, "Alpha").Should().BeFalse();

        await ChangeProjectAsync(fixture.Renderer, "other");
        HasText(fixture.Renderer, "目前無法取得此專案的標籤綁定").Should().BeTrue();
        HasText(fixture.Renderer, "目前沒有此 Skill").Should().BeFalse();
        calls.Should().Equal((skill, "one", 0), (skill, "one", 25), (skill, "other", 0));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public async Task Switching_projects_discards_old_success_or_error(Type? failure)
    {
        var skill = Guid.NewGuid();
        var stale = new TaskCompletionSource<SkillCanonicalTagBindingsResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture((id, project, offset, token) =>
        {
            if (project == "other")
                return Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset, "Current tag"));
            started.SetResult(token);
            return stale.Task;
        });
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));

        var old = ChangeProjectAsync(fixture.Renderer, "one");
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ChangeProjectAsync(fixture.Renderer, "other");
        token.IsCancellationRequested.Should().BeTrue();
        if (failure == typeof(HttpRequestException)) stale.SetException(new HttpRequestException("Synthetic read failure"));
        else if (failure == typeof(UnauthorizedAccessException)) stale.SetException(new UnauthorizedAccessException("Previous project"));
        else stale.SetResult(Page(skill, "one", 0, "Stale tag"));
        await old;

        HasText(fixture.Renderer, "Current tag").Should().BeTrue();
        HasText(fixture.Renderer, "Stale tag").Should().BeFalse();
        HasText(fixture.Renderer, "目前無法取得此專案").Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changing_skill_or_disposing_cancels_the_old_binding_read(bool dispose)
    {
        var skill = Guid.NewGuid();
        var stale = new TaskCompletionSource<SkillCanonicalTagBindingsResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture((_, _, _, token) =>
        {
            started.SetResult(token);
            return stale.Task;
        });
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));

        var old = ChangeProjectAsync(fixture.Renderer, "one");
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (dispose) await fixture.Renderer.RemoveAsync();
        else await fixture.Renderer.UpdateAsync(Parameters(Guid.NewGuid()));
        token.IsCancellationRequested.Should().BeTrue();
        stale.SetResult(Page(skill, "one", 0, "Previous Skill tag"));
        await old;
        HasText(fixture.Renderer, "Previous Skill tag").Should().BeFalse();
    }

    [Fact]
    public async Task Refresh_supersedes_the_in_flight_page_and_rejects_an_incorrect_response_scope()
    {
        var skill = Guid.NewGuid();
        var stale = new TaskCompletionSource<SkillCanonicalTagBindingsResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var fixture = new Fixture((id, project, offset, token) =>
        {
            calls++;
            if (offset == 0) return Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset, "First", hasMore: true));
            if (calls > 2) return Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, "other", offset, "Unrelated scope"));
            started.SetResult(token);
            return stale.Task;
        });
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));
        await ChangeProjectAsync(fixture.Renderer, "one");
        var paging = fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "下頁標籤"), "onclick", new MouseEventArgs());
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Renderer.UpdateAsync(Parameters(skill, refreshGeneration: 1));
        token.IsCancellationRequested.Should().BeTrue();
        stale.SetResult(Page(skill, "one", 25, "Previous page"));
        await paging;

        HasText(fixture.Renderer, "Previous page").Should().BeFalse();
        HasText(fixture.Renderer, "Unrelated scope").Should().BeFalse();
        HasText(fixture.Renderer, "目前無法取得此專案").Should().BeTrue();
    }

    [Fact]
    public async Task Candidate_query_encodes_scope_and_assignment_preserves_http_conflict()
    {
        var skill = Guid.NewGuid();
        var definition = Guid.NewGuid();
        var page = new SkillCanonicalTagCandidatesResult(skill, "team/one", 0, false, [new(definition, "Tag", 7)]);
        using var handler = new Handler(page);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var api = new ContextHubApiClient(http);
        var account = new TagAuthenticationState().Account;

        var found = await api.GetSkillCanonicalTagCandidatesAsync(skill, "team/one", "active tag", 0, 25, account, default);
        found.Should().BeEquivalentTo(page);
        handler.Account.Should().Be(account);
        handler.Method.Should().Be(HttpMethod.Get);
        handler.Uri!.AbsolutePath.Should().Be($"/api/skills/{skill:D}/canonical-tags/candidates");
        handler.Uri.Query.Should().Contain("projectId=team%2Fone").And.Contain("search=active%20tag");

        handler.Status = HttpStatusCode.Conflict;
        var request = new SkillCanonicalTagAssignmentRequest(skill, "team/one", definition, 7, "original-request");
        var action = () => api.AssignSkillCanonicalTagAsync(request, account, default);
        var conflict = await action.Should().ThrowAsync<HttpRequestException>();
        conflict.Which.StatusCode.Should().Be(HttpStatusCode.Conflict);
        handler.Method.Should().Be(HttpMethod.Post);
        handler.Account.Should().Be(account);
        handler.Uri!.AbsolutePath.Should().Be($"/api/skills/{skill:D}/canonical-tags");
    }

    [Fact]
    public async Task Restorable_history_and_binding_operation_send_the_supplied_account()
    {
        var skill = Guid.NewGuid();
        var account = new TagAuthenticationState().Account;
        var history = new RestorableSkillCanonicalTags(skill, "team/one", 25, false, []);
        using var handler = new Handler(history);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://context-hub.example.test") };
        var api = new ContextHubApiClient(http);
        (await api.GetRestorableSkillCanonicalTagsAsync(skill, "team/one", 25, 25, account, default)).Should().BeEquivalentTo(history);
        handler.Account.Should().Be(account);
        handler.Uri!.AbsolutePath.Should().Be($"/api/skills/{skill:D}/canonical-tags/restorable");

        handler.Status = HttpStatusCode.Conflict;
        var request = new SkillCanonicalTagBindingRequest(skill, "team/one", Guid.NewGuid(), Guid.NewGuid(), 7, "original-request",
            SkillCanonicalTagBindingOperation.Remove);
        var change = () => api.ApplySkillCanonicalTagBindingAsync(request, account, default);
        (await change.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Conflict);
        handler.Method.Should().Be(HttpMethod.Post);
        handler.Account.Should().Be(account);
        handler.Uri!.AbsolutePath.Should().Be($"/api/skills/{skill:D}/canonical-tags/binding-operations");
    }

    [Fact]
    public async Task Initial_candidate_read_failure_can_retry_the_same_skill_and_project()
    {
        var skill = Guid.NewGuid();
        var requests = new List<(Guid Skill, string Project, int Offset)>();
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (id, project, offset, _) =>
            {
                requests.Add((id, project, offset));
                return requests.Count == 1
                    ? Task.FromException<SkillCanonicalTagCandidatesResult?>(new HttpRequestException("Synthetic outage", null, HttpStatusCode.ServiceUnavailable))
                    : Task.FromResult<SkillCanonicalTagCandidatesResult?>(new(id, project, offset, false, [new(Guid.NewGuid(), "Recovered tag", 7)]));
            });
        await fixture.Renderer.MountAsync<SkillCanonicalTagAssignmentPanel>(AssignmentParameters(skill, "one", fixture.Authentication.Account));

        HasText(fixture.Renderer, "目前無法讀取可綁定的標籤。").Should().BeTrue();
        Button(fixture.Renderer, "綁定標籤").Disabled.Should().BeTrue();
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "查詢"), "onclick", new MouseEventArgs());

        requests.Should().Equal((skill, "one", 0), (skill, "one", 0));
        HasText(fixture.Renderer, "Recovered tag").Should().BeTrue();
        HasText(fixture.Renderer, "目前無法讀取可綁定的標籤。").Should().BeFalse();
    }

    [Fact]
    public async Task Candidate_paging_keeps_the_submitted_search_until_the_draft_is_explicitly_submitted()
    {
        var skill = Guid.NewGuid();
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagCandidatesResult?>(
                new(id, project, offset, offset == 0, [new(Guid.NewGuid(), "Eligible tag", 7)])));
        await fixture.Renderer.MountAsync<SkillCanonicalTagAssignmentPanel>(AssignmentParameters(skill, "one", fixture.Authentication.Account));

        await ChangeSearchAsync(fixture.Renderer, "  alpha  ");
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "查詢"), "onclick", new MouseEventArgs());
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "下頁"), "onclick", new MouseEventArgs());
        await ChangeSearchAsync(fixture.Renderer, "beta");
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "上頁"), "onclick", new MouseEventArgs());
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "查詢"), "onclick", new MouseEventArgs());

        fixture.CandidateRequests.Should().Equal((skill, "one", "", 0), (skill, "one", "alpha", 0),
            (skill, "one", "alpha", 25), (skill, "one", "alpha", 0), (skill, "one", "beta", 0));
    }

    [Fact]
    public async Task Candidate_page_can_retry_the_same_submitted_search_after_a_transient_failure()
    {
        var skill = Guid.NewGuid();
        var attempts = 0;
        var assignments = 0;
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (id, project, offset, _) => offset == 50 && ++attempts == 1
                ? Task.FromException<SkillCanonicalTagCandidatesResult?>(new HttpRequestException("Synthetic outage", null, HttpStatusCode.ServiceUnavailable))
                : Task.FromResult<SkillCanonicalTagCandidatesResult?>(new(id, project, offset, offset < 50, [new(Guid.NewGuid(), $"Page {offset}", 7)])),
            (_, _) =>
            {
                assignments++;
                throw new InvalidOperationException("A candidate read must not assign a tag.");
            });
        await fixture.Renderer.MountAsync<SkillCanonicalTagAssignmentPanel>(AssignmentParameters(skill, "one", fixture.Authentication.Account));
        await ChangeSearchAsync(fixture.Renderer, " alpha ");
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "查詢"), "onclick", new MouseEventArgs());
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "下頁"), "onclick", new MouseEventArgs());
        await ChangeSearchAsync(fixture.Renderer, "beta");
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "下頁"), "onclick", new MouseEventArgs());

        HasText(fixture.Renderer, "Page 25").Should().BeTrue();
        HasText(fixture.Renderer, "目前無法讀取可綁定的標籤。").Should().BeTrue();
        Button(fixture.Renderer, "綁定標籤").Disabled.Should().BeTrue();
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "下頁"), "onclick", new MouseEventArgs());

        fixture.CandidateRequests.Should().Equal((skill, "one", "", 0), (skill, "one", "alpha", 0),
            (skill, "one", "alpha", 25), (skill, "one", "alpha", 50), (skill, "one", "alpha", 50));
        HasText(fixture.Renderer, "Page 50").Should().BeTrue();
        HasText(fixture.Renderer, "目前無法讀取可綁定的標籤。").Should().BeFalse();
        assignments.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Candidate_page_does_not_keep_previous_results_after_a_scope_failure(HttpStatusCode status)
    {
        var skill = Guid.NewGuid();
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (id, project, offset, _) => offset == 0
                ? Task.FromResult<SkillCanonicalTagCandidatesResult?>(new(id, project, offset, true, [new(Guid.NewGuid(), "Previous tag", 7)]))
                : Task.FromException<SkillCanonicalTagCandidatesResult?>(new HttpRequestException("Synthetic access failure", null, status)));
        await fixture.Renderer.MountAsync<SkillCanonicalTagAssignmentPanel>(AssignmentParameters(skill, "one", fixture.Authentication.Account));
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "下頁"), "onclick", new MouseEventArgs());

        HasText(fixture.Renderer, "Previous tag").Should().BeFalse();
        fixture.Renderer.Elements().Should().NotContain(e => e.Tag == "button" && e.Text.Trim() == "下頁");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Candidate_refresh_after_assignment_keeps_the_original_search(bool conflict)
    {
        var skill = Guid.NewGuid();
        var definition = Guid.NewGuid();
        var submitted = new List<SkillCanonicalTagAssignmentRequest>();
        var confirmed = 0;
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagCandidatesResult?>(
                new(id, project, offset, false, confirmed == 0 ? [new(definition, "Eligible tag", 7)] : [])),
            (request, _) =>
            {
                submitted.Add(request);
                return conflict
                    ? Task.FromException<SkillCanonicalTagAssignmentReceipt>(new HttpRequestException("Synthetic conflict", null, HttpStatusCode.Conflict))
                    : Task.FromResult(new SkillCanonicalTagAssignmentReceipt(Guid.NewGuid(), request.SkillId, request.ProjectId,
                        request.DefinitionId, Guid.NewGuid(), request.RequestId, request.ExpectedDefinitionRevision,
                        request.ExpectedDefinitionRevision + 1, DateTimeOffset.UnixEpoch, Replayed: false));
            });
        await fixture.Renderer.MountAsync<SkillCanonicalTagAssignmentPanel>(
            AssignmentParameters(skill, "one", fixture.Authentication.Account, () => confirmed++));

        await ChangeSearchAsync(fixture.Renderer, "alpha");
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "查詢"), "onclick", new MouseEventArgs());
        await ChangeSearchAsync(fixture.Renderer, "beta");
        await SelectTagAsync(fixture.Renderer, definition);
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "綁定標籤"), "onclick", new MouseEventArgs());

        var request = submitted.Should().ContainSingle().Subject;
        (request.SkillId, request.ProjectId, request.DefinitionId, request.ExpectedDefinitionRevision).Should().Be((skill, "one", definition, 7L));
        confirmed.Should().Be(conflict ? 0 : 1);
        HasText(fixture.Renderer, conflict ? "標籤狀態已變更" : "標籤已綁定。").Should().BeTrue();
        fixture.CandidateRequests.Should().Equal((skill, "one", "", 0), (skill, "one", "alpha", 0), (skill, "one", "alpha", 0));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Unavailable_candidate_surface_does_not_offer_assignment(HttpStatusCode status)
    {
        var skill = Guid.NewGuid();
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (_, _, _, _) => status == HttpStatusCode.NotFound
                ? Task.FromResult<SkillCanonicalTagCandidatesResult?>(null)
                : Task.FromException<SkillCanonicalTagCandidatesResult?>(new HttpRequestException("Synthetic forbidden", null, status)));
        await fixture.Renderer.MountAsync<SkillCanonicalTagAssignmentPanel>(AssignmentParameters(skill, "one", fixture.Authentication.Account));

        HasText(fixture.Renderer, "新增標籤綁定").Should().BeFalse();
        HasText(fixture.Renderer, "目前無法讀取可綁定的標籤。").Should().BeFalse();
    }

    [Fact]
    public async Task Forbidden_candidate_refresh_keeps_the_confirmed_assignment_notice()
    {
        var skill = Guid.NewGuid();
        var definition = Guid.NewGuid();
        var confirmed = 0;
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (id, project, offset, _) => confirmed == 0
                ? Task.FromResult<SkillCanonicalTagCandidatesResult?>(new(id, project, offset, false, [new(definition, "Eligible tag", 7)]))
                : Task.FromException<SkillCanonicalTagCandidatesResult?>(new HttpRequestException("Synthetic forbidden", null, HttpStatusCode.Forbidden)),
            (request, _) => Task.FromResult(new SkillCanonicalTagAssignmentReceipt(Guid.NewGuid(), request.SkillId, request.ProjectId,
                request.DefinitionId, Guid.NewGuid(), request.RequestId, request.ExpectedDefinitionRevision,
                request.ExpectedDefinitionRevision + 1, DateTimeOffset.UnixEpoch)));
        await fixture.Renderer.MountAsync<SkillCanonicalTagAssignmentPanel>(AssignmentParameters(skill, "one", fixture.Authentication.Account, () => confirmed++));
        await SelectTagAsync(fixture.Renderer, definition);
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "綁定標籤"), "onclick", new MouseEventArgs());

        confirmed.Should().Be(1);
        HasText(fixture.Renderer, "標籤已綁定。").Should().BeTrue();
        HasText(fixture.Renderer, "新增標籤綁定").Should().BeFalse();
    }

    [Fact]
    public async Task Unconfirmed_assignment_reuses_the_exact_original_request()
    {
        var skill = Guid.NewGuid();
        var definition = Guid.NewGuid();
        var submitted = new List<SkillCanonicalTagAssignmentRequest>();
        var confirmed = 0;
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagCandidatesResult?>(
                new(id, project, offset, false, confirmed == 0 ? [new(definition, "Eligible tag", 7)] : [])),
            (request, _) =>
            {
                submitted.Add(request);
                if (submitted.Count == 1)
                    return Task.FromException<SkillCanonicalTagAssignmentReceipt>(
                        new HttpRequestException("Synthetic gateway failure", null, HttpStatusCode.ServiceUnavailable));

                return Task.FromResult(new SkillCanonicalTagAssignmentReceipt(Guid.NewGuid(), request.SkillId, request.ProjectId,
                    request.DefinitionId, Guid.NewGuid(), request.RequestId, request.ExpectedDefinitionRevision,
                    request.ExpectedDefinitionRevision + 1, DateTimeOffset.UnixEpoch, Replayed: true));
            });
        await fixture.Renderer.MountAsync<SkillCanonicalTagAssignmentPanel>(
            AssignmentParameters(skill, "one", fixture.Authentication.Account, () => confirmed++));

        Button(fixture.Renderer, "綁定標籤").Disabled.Should().BeTrue();
        await SelectTagAsync(fixture.Renderer, definition);
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "綁定標籤"), "onclick", new MouseEventArgs());
        HasText(fixture.Renderer, "暫時無法確認結果").Should().BeTrue();
        confirmed.Should().Be(0);
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "重試原請求"), "onclick", new MouseEventArgs());

        submitted.Should().HaveCount(2);
        submitted[1].Should().Be(submitted[0]);
        submitted[0].SkillId.Should().Be(skill);
        submitted[0].ProjectId.Should().Be("one");
        submitted[0].DefinitionId.Should().Be(definition);
        submitted[0].ExpectedDefinitionRevision.Should().Be(7);
        submitted[0].RequestId.Should().NotBeNullOrEmpty();
        confirmed.Should().Be(1);
        HasText(fixture.Renderer, "標籤已綁定。").Should().BeTrue();
        HasText(fixture.Renderer, "Eligible tag").Should().BeFalse();
    }

    [Fact]
    public async Task Conflict_refreshes_candidates_and_requires_a_deliberate_new_selection()
    {
        var skill = Guid.NewGuid();
        var definition = Guid.NewGuid();
        var lookups = 0;
        var submitted = new List<SkillCanonicalTagAssignmentRequest>();
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagCandidatesResult?>(
                new(id, project, offset, false, [new(definition, "Eligible tag", 7 + lookups++)])),
            (request, _) =>
            {
                submitted.Add(request);
                return Task.FromException<SkillCanonicalTagAssignmentReceipt>(
                    new HttpRequestException("Synthetic revision conflict", null, HttpStatusCode.Conflict));
            });
        await fixture.Renderer.MountAsync<SkillCanonicalTagAssignmentPanel>(AssignmentParameters(skill, "one", fixture.Authentication.Account));
        await SelectTagAsync(fixture.Renderer, definition);
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "綁定標籤"), "onclick", new MouseEventArgs());

        HasText(fixture.Renderer, "標籤狀態已變更，請重新選擇。").Should().BeTrue();
        lookups.Should().Be(2);
        submitted.Should().ContainSingle().Which.ExpectedDefinitionRevision.Should().Be(7);
        Button(fixture.Renderer, "綁定標籤").Disabled.Should().BeTrue();

        await SelectTagAsync(fixture.Renderer, definition);
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "綁定標籤"), "onclick", new MouseEventArgs());
        submitted[1].ExpectedDefinitionRevision.Should().Be(8);
        submitted[1].RequestId.Should().NotBe(submitted[0].RequestId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tag_management_retries_the_failed_bindings_or_history_page(bool historyFailure)
    {
        var skill = Guid.NewGuid();
        var requests = new List<int>();
        var histories = new List<int>();
        var writes = 0;
        await using var fixture = new Fixture(
            (id, project, offset, _) =>
            {
                requests.Add(offset);
                return !historyFailure && offset == 25 && requests.Count == 2
                    ? Task.FromException<SkillCanonicalTagBindingsResult?>(new HttpRequestException("Synthetic outage", null, HttpStatusCode.ServiceUnavailable))
                    : Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset, $"Binding {offset}", hasMore: offset == 0));
            },
            history: (id, project, offset, _) =>
            {
                histories.Add(offset);
                return historyFailure && offset == 25 && histories.Count == 2
                    ? Task.FromException<RestorableSkillCanonicalTags?>(new HttpRequestException("Synthetic outage", null, HttpStatusCode.ServiceUnavailable))
                    : Task.FromResult<RestorableSkillCanonicalTags?>(new(id, project, offset, offset == 0,
                        [new(Guid.NewGuid(), Guid.NewGuid(), $"History {offset}", 1, Guid.NewGuid(), DateTimeOffset.UnixEpoch)]));
            },
            changeBinding: (_, _) =>
            {
                writes++;
                throw new InvalidOperationException("A page read must not change a binding.");
            });
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));
        await ChangeProjectAsync(fixture.Renderer, "one");
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, historyFailure ? "下頁" : "下頁標籤"), "onclick", new MouseEventArgs());

        HasText(fixture.Renderer, "Binding 0").Should().BeTrue();
        HasText(fixture.Renderer, "History 0").Should().BeTrue();
        Button(fixture.Renderer, "移除").Disabled.Should().BeTrue();
        Button(fixture.Renderer, "恢復").Disabled.Should().BeTrue();
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "重試讀取標籤"), "onclick", new MouseEventArgs());

        requests.Should().Equal(0, historyFailure ? 0 : 25, historyFailure ? 0 : 25);
        histories.Should().Equal(0, historyFailure ? 25 : 0, historyFailure ? 25 : 0);
        HasText(fixture.Renderer, historyFailure ? "History 25" : "Binding 25").Should().BeTrue();
        Button(fixture.Renderer, "移除").Disabled.Should().BeFalse();
        Button(fixture.Renderer, "恢復").Disabled.Should().BeFalse();
        writes.Should().Be(0);
    }

    [Fact]
    public async Task Denied_bindings_page_drops_prior_bindings_and_history()
    {
        var skill = Guid.NewGuid();
        await using var fixture = new Fixture(
            (id, project, offset, _) => offset == 0
                ? Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset, "Previous binding", hasMore: true))
                : Task.FromException<SkillCanonicalTagBindingsResult?>(new HttpRequestException("Synthetic access failure", null, HttpStatusCode.Forbidden)),
            history: (id, project, offset, _) => Task.FromResult<RestorableSkillCanonicalTags?>(new(id, project, offset, false,
                [new(Guid.NewGuid(), Guid.NewGuid(), "Previous history", 1, Guid.NewGuid(), DateTimeOffset.UnixEpoch)])));
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));
        await ChangeProjectAsync(fixture.Renderer, "one");
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "下頁標籤"), "onclick", new MouseEventArgs());

        HasText(fixture.Renderer, "Previous binding").Should().BeFalse();
        HasText(fixture.Renderer, "Previous history").Should().BeFalse();
        fixture.Renderer.Elements().Should().NotContain(e => e.Tag == "button" && e.Text.Trim() == "重試讀取標籤");
    }

    [Fact]
    public async Task Removal_retries_the_original_intent_and_restore_reuses_the_verified_removal_receipt()
    {
        var skill = Guid.NewGuid();
        var definition = Guid.NewGuid();
        var binding = Guid.NewGuid();
        var removalReceipt = Guid.NewGuid();
        var submitted = new List<SkillCanonicalTagBindingRequest>();
        var removed = false;
        long revision = 4;
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(
                new(id, project, offset, false, removed ? [] : [new(binding, definition, "Tag", revision, "Manual", 1)])),
            history: (id, project, offset, _) => Task.FromResult<RestorableSkillCanonicalTags?>(new(id, project, offset, false,
                removed ? [new(definition, binding, "Tag", revision, removalReceipt, DateTimeOffset.UnixEpoch)] : [])),
            changeBinding: (request, _) =>
            {
                submitted.Add(request);
                if (submitted.Count == 1)
                    return Task.FromException<SkillCanonicalTagBindingOperationResult>(
                        new HttpRequestException("Synthetic ambiguous response", null, HttpStatusCode.ServiceUnavailable));

                removed = request.Operation == SkillCanonicalTagBindingOperation.Remove;
                revision++;
                return Task.FromResult(new SkillCanonicalTagBindingOperationResult(
                    removed ? removalReceipt : Guid.NewGuid(), request.SkillId, request.ProjectId, request.DefinitionId,
                    request.BindingId, request.RequestId, request.Operation, request.ExpectedRemovalReceiptId,
                    request.ExpectedDefinitionRevision, revision, DateTimeOffset.UnixEpoch));
            });
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));
        await ChangeProjectAsync(fixture.Renderer, "one");
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "移除"), "onclick", new MouseEventArgs());
        HasText(fixture.Renderer, "暫時無法確認結果").Should().BeTrue();
        Button(fixture.Renderer, "移除").Disabled.Should().BeTrue();
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "重試原請求"), "onclick", new MouseEventArgs());
        submitted.Should().HaveCount(2);
        submitted[1].Should().Be(submitted[0]);
        submitted[0].SkillId.Should().Be(skill);
        submitted[0].DefinitionId.Should().Be(definition);
        submitted[0].BindingId.Should().Be(binding);
        submitted[0].ExpectedDefinitionRevision.Should().Be(4);
        HasText(fixture.Renderer, "已移除標籤。").Should().BeTrue();

        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "恢復"), "onclick", new MouseEventArgs());
        submitted.Should().HaveCount(3);
        submitted[2].Operation.Should().Be(SkillCanonicalTagBindingOperation.Restore);
        submitted[2].BindingId.Should().Be(binding);
        submitted[2].ExpectedRemovalReceiptId.Should().Be(removalReceipt);
        submitted[2].ExpectedDefinitionRevision.Should().Be(5);
        HasText(fixture.Renderer, "已恢復標籤。").Should().BeTrue();
        Button(fixture.Renderer, "移除").Disabled.Should().BeFalse();
        HasText(fixture.Renderer, "已移除的標籤").Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_binding_completion_cannot_change_another_project_panel(bool unauthorized)
    {
        var skill = Guid.NewGuid();
        var started = new TaskCompletionSource<(SkillCanonicalTagBindingRequest Request, CancellationToken Token)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<SkillCanonicalTagBindingOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset, project)),
            history: (id, project, offset, _) => Task.FromResult<RestorableSkillCanonicalTags?>(new(id, project, offset, false, [])),
            changeBinding: (request, token) =>
            {
                started.SetResult((request, token));
                return late.Task;
            });
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));
        await ChangeProjectAsync(fixture.Renderer, "one");
        var operation = fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "移除"), "onclick", new MouseEventArgs());
        var (request, token) = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ChangeProjectAsync(fixture.Renderer, "other");
        token.IsCancellationRequested.Should().BeTrue();
        if (unauthorized) late.SetException(new UnauthorizedAccessException("Previous project"));
        else late.SetResult(new(Guid.NewGuid(), skill, request.ProjectId, request.DefinitionId, request.BindingId,
            request.RequestId, request.Operation, null, request.ExpectedDefinitionRevision,
            request.ExpectedDefinitionRevision + 1, DateTimeOffset.UnixEpoch));
        await operation;
        HasText(fixture.Renderer, "已移除標籤。").Should().BeFalse();
        HasText(fixture.Renderer, "登入身分已變更").Should().BeFalse();
        Button(fixture.Renderer, "移除").Disabled.Should().BeFalse();
    }

    [Fact]
    public async Task Switching_project_cancels_an_old_candidate_load_and_hides_its_options()
    {
        var skill = Guid.NewGuid();
        var stale = new TaskCompletionSource<SkillCanonicalTagCandidatesResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (id, project, offset, token) =>
            {
                if (project == "other")
                    return Task.FromResult<SkillCanonicalTagCandidatesResult?>(
                        new(id, project, offset, false, [new(Guid.NewGuid(), "Other tag", 2)]));

                started.SetResult(token);
                return stale.Task;
            });
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));
        var first = ChangeProjectAsync(fixture.Renderer, "one");
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ChangeProjectAsync(fixture.Renderer, "other");
        token.IsCancellationRequested.Should().BeTrue();
        stale.SetResult(new(skill, "one", 0, false, [new(Guid.NewGuid(), "Old tag", 2)]));
        await first;

        HasText(fixture.Renderer, "Other tag").Should().BeTrue();
        HasText(fixture.Renderer, "Old tag").Should().BeFalse();
    }

    private static ParameterView AssignmentParameters(Guid skill, string project, DashboardExportAccount account, Action? confirmed = null)
        => ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(SkillCanonicalTagAssignmentPanel.SkillId)] = skill,
            [nameof(SkillCanonicalTagAssignmentPanel.ProjectId)] = project,
            [nameof(SkillCanonicalTagAssignmentPanel.Account)] = account,
            [nameof(SkillCanonicalTagAssignmentPanel.OnAssigned)] = confirmed is null
                ? default(EventCallback) : EventCallback.Factory.Create(new object(), confirmed)
        });

    [Fact]
    public async Task Account_change_cancels_tag_reads_and_keeps_delayed_results_hidden()
    {
        var skill = Guid.NewGuid();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<SkillCanonicalTagBindingsResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture((_, _, _, token) =>
        {
            started.SetResult(token);
            return delayed.Task;
        });
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));
        var read = ChangeProjectAsync(fixture.Renderer, "one");
        var requestToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount());
        requestToken.IsCancellationRequested.Should().BeTrue();
        delayed.SetResult(Page(skill, "one", 0, "Previous account tag"));
        await read;

        HasText(fixture.Renderer, "登入身分已變更").Should().BeTrue();
        HasText(fixture.Renderer, "Previous account tag").Should().BeFalse();
        fixture.Renderer.Elements().Should().NotContain(element => element.Tag == "select");
    }

    [Fact]
    public async Task A_delayed_authentication_notification_keeps_the_current_project_tags()
    {
        var skill = Guid.NewGuid();
        await using var fixture = new Fixture((id, project, offset, _) =>
            Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset, "Current account tag")));
        await fixture.Renderer.MountAsync<SkillCanonicalTagPanel>(Parameters(skill));
        await ChangeProjectAsync(fixture.Renderer, "one");

        await fixture.Renderer.Dispatcher.InvokeAsync(fixture.Authentication.NotifyPreviousAccount);

        HasText(fixture.Renderer, "Current account tag").Should().BeTrue();
        HasText(fixture.Renderer, "登入身分已變更").Should().BeFalse();
    }

    [Fact]
    public async Task Assignment_retry_is_discarded_when_the_circuit_account_has_changed()
    {
        var skill = Guid.NewGuid();
        var definition = Guid.NewGuid();
        var submitted = new List<SkillCanonicalTagAssignmentRequest>();
        await using var fixture = new Fixture(
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagBindingsResult?>(Page(id, project, offset)),
            (id, project, offset, _) => Task.FromResult<SkillCanonicalTagCandidatesResult?>(
                new(id, project, offset, false, [new(definition, "Previous account tag", 7)])),
            (request, _) =>
            {
                submitted.Add(request);
                return Task.FromException<SkillCanonicalTagAssignmentReceipt>(new HttpRequestException("Synthetic lost response"));
            });
        await fixture.Renderer.MountAsync<SkillCanonicalTagAssignmentPanel>(
            AssignmentParameters(skill, "one", fixture.Authentication.Account));
        await SelectTagAsync(fixture.Renderer, definition);
        await fixture.Renderer.DispatchAsync(Button(fixture.Renderer, "綁定標籤"), "onclick", new MouseEventArgs());
        var retry = Button(fixture.Renderer, "重試原請求");
        fixture.Authentication.ChangeAccount(notify: false);
        await fixture.Renderer.DispatchAsync(retry, "onclick", new MouseEventArgs());

        submitted.Should().ContainSingle();
        HasText(fixture.Renderer, "Previous account tag").Should().BeFalse();
        HasText(fixture.Renderer, "重試原請求").Should().BeFalse();
    }

    private static Task SelectTagAsync(WorkItemEditorTestRenderer renderer, Guid definition)
        => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "select"), "onchange",
            new ChangeEventArgs { Value = definition.ToString("D") });

    private static Task ChangeSearchAsync(WorkItemEditorTestRenderer renderer, string search)
        => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "input"), "onchange",
            new ChangeEventArgs { Value = search });

    private static ParameterView Parameters(Guid skill, long refreshGeneration = 0) => ParameterView.FromDictionary(
        new Dictionary<string, object?>
        {
            [nameof(SkillCanonicalTagPanel.SkillId)] = skill,
            [nameof(SkillCanonicalTagPanel.RefreshGeneration)] = refreshGeneration
        });

    private static Task ChangeProjectAsync(WorkItemEditorTestRenderer renderer, string project)
        => renderer.DispatchAsync(renderer.Elements().Single(element => element.Tag == "select"), "onchange", new ChangeEventArgs { Value = project });

    private static WorkItemEditorElement Button(WorkItemEditorTestRenderer renderer, string text)
        => renderer.Elements().Single(element => element.Tag == "button" && element.Text.Trim() == text);

    private static bool HasText(WorkItemEditorTestRenderer renderer, string text)
        => renderer.Elements().Any(element => element.Text.Contains(text, StringComparison.Ordinal));

    private static SkillCanonicalTagBindingsResult Page(Guid id, string project, int offset, string? name = null, bool hasMore = false)
        => new(id, project, offset, hasMore, name is null ? [] : [new(Guid.NewGuid(), Guid.NewGuid(), name, 1, "fixture", 1)]);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public WorkItemEditorTestRenderer Renderer { get; }
        public TagAuthenticationState Authentication { get; } = new();
        public List<(Guid Skill, string Project, string Search, int Offset)> CandidateRequests { get; } = [];

        public Fixture(Func<Guid, string, int, CancellationToken, Task<SkillCanonicalTagBindingsResult?>> read,
            Func<Guid, string, int, CancellationToken, Task<SkillCanonicalTagCandidatesResult?>>? candidates = null,
            Func<SkillCanonicalTagAssignmentRequest, CancellationToken, Task<SkillCanonicalTagAssignmentReceipt>>? assign = null,
            Func<Guid, string, int, CancellationToken, Task<RestorableSkillCanonicalTags?>>? history = null,
            Func<SkillCanonicalTagBindingRequest, CancellationToken, Task<SkillCanonicalTagBindingOperationResult>>? changeBinding = null)
        {
            var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
            {
                nameof(IContextHubApiClient.GetSkillCanonicalTagsAsync) => read((Guid)args[0]!, (string)args[1]!, (int)args[2]!, (CancellationToken)args[5]!),
                nameof(IContextHubApiClient.GetSkillCanonicalTagCandidatesAsync) => ReadCandidates(
                    (Guid)args[0]!, (string)args[1]!, (string)args[2]!, (int)args[3]!, (CancellationToken)args[6]!),
                nameof(IContextHubApiClient.AssignSkillCanonicalTagAsync) => assign?.Invoke(
                    (SkillCanonicalTagAssignmentRequest)args[0]!, (CancellationToken)args[2]!)
                    ?? throw new InvalidOperationException(method),
                nameof(IContextHubApiClient.GetRestorableSkillCanonicalTagsAsync) => history?.Invoke(
                    (Guid)args[0]!, (string)args[1]!, (int)args[2]!, (CancellationToken)args[5]!)
                    ?? Task.FromResult<RestorableSkillCanonicalTags?>(null),
                nameof(IContextHubApiClient.ApplySkillCanonicalTagBindingAsync) => changeBinding?.Invoke(
                    (SkillCanonicalTagBindingRequest)args[0]!, (CancellationToken)args[2]!)
                    ?? throw new InvalidOperationException(method),
                nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Task.FromResult<IReadOnlyList<ProjectInformationListItem>>(
                    [Project("one"), Project("ONE"), Project("other"), Project("default"), Project("shared"), Project("user"), Project("*")]),
                _ => throw new InvalidOperationException(method)
            };
            _services = new ServiceCollection().AddLogging().AddSingleton(api)
                .AddSingleton<AuthenticationStateProvider>(Authentication).BuildServiceProvider();
            Renderer = new WorkItemEditorTestRenderer(_services, _services.GetRequiredService<ILoggerFactory>());

            Task<SkillCanonicalTagCandidatesResult?> ReadCandidates(Guid skill, string project, string search, int offset, CancellationToken token)
            {
                CandidateRequests.Add((skill, project, search, offset));
                return candidates?.Invoke(skill, project, offset, token) ?? Task.FromResult<SkillCanonicalTagCandidatesResult?>(null);
            }
        }

        private static ProjectInformationListItem Project(string project)
            => new(new(Guid.NewGuid(), project, project, "", DateTimeOffset.UnixEpoch), 0);

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeRendererAsync();
            _services.Dispose();
        }
    }

    private sealed class Handler(object page) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public DashboardExportAccount? Account { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Uri = request.RequestUri;
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            Account = account;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = JsonContent.Create(page) });
        }
    }

    internal sealed class TagAuthenticationState : AuthenticationStateProvider
    {
        private readonly Guid _tenantId = Guid.NewGuid();
        private Guid _userId = Guid.NewGuid();
        public bool IsAdmin { get; set; }
        public DashboardExportAccount Account => DashboardExportAccount.Require(Principal());

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(Principal()));

        public void ChangeAccount(bool notify = true)
        {
            _userId = Guid.NewGuid();
            if (notify) NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }

        public void NotifyPreviousAccount()
            => NotifyAuthenticationStateChanged(Task.FromResult(new AuthenticationState(Principal(Guid.NewGuid()))));

        public void NotifyCurrentAccount() => NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());

        private ClaimsPrincipal Principal(Guid? userId = null)
        {
            var identity = new ClaimsIdentity(
                [new("contexthub:tenant_id", _tenantId.ToString("D")), new("contexthub:user_id", (userId ?? _userId).ToString("D"))], "Test");
            if (IsAdmin) identity.AddClaim(new Claim(ClaimTypes.Role, "Admin"));
            return new(identity);
        }
    }
}
