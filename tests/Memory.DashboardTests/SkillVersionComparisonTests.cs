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

public sealed class SkillVersionComparisonTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Skills_only_compares_adjacent_versions_using_the_active_account_or_named_legacy_route(bool legacy)
    {
        var skill = Skill("First skill", "1.4.0", "1.3.0", "1.0.0");
        var calls = new List<(Guid Skill, Guid Left, Guid Right)>();
        await using var fixture = new Fixture([skill], (id, left, right, _) =>
        {
            calls.Add((id, left, right));
            return Task.FromResult(Diff(skill, left, right, "expected-new-file.md"));
        }, authentication: legacy ? new NamedLegacyOwnerAuthentication() : null);
        await fixture.OpenAsync(skill.Name);

        fixture.Renderer.Elements().Where(element => element.Tag == "button" && element.Text.Trim() == "與前一版比較")
            .Select(element => (string?)element.Attribute("aria-label"))
            .Should().Equal("與前一版比較：1.3.0 → 1.4.0", "與前一版比較：1.0.0 → 1.3.0");
        await fixture.CompareAsync("1.0.0", "1.3.0");
        calls.Should().Equal((skill.Id, skill.Versions[2].Id, skill.Versions[1].Id));
        fixture.DiffAccounts.Should().Equal(legacy ? null : fixture.Authentication.Account);
        fixture.HasText("版本差異 1.0.0 → 1.3.0").Should().BeTrue();
        fixture.HasText("expected-new-file.md").Should().BeTrue();
    }

    [Theory]
    [InlineData("version", false)]
    [InlineData("version", true)]
    [InlineData("skill", false)]
    [InlineData("skill", true)]
    [InlineData("account", false)]
    [InlineData("account", true)]
    [InlineData("refresh", false)]
    [InlineData("refresh", true)]
    public async Task Skills_discards_an_older_comparison_after_the_version_skill_account_or_registry_changes(string change, bool fail)
    {
        var skill = Skill("First skill", "1.4.0", "1.3.0", "1.0.0");
        var other = Skill("Other skill", "2.0.0");
        var stale = new TaskCompletionSource<SkillVersionDiffResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture([skill, other], (_, left, right, token) =>
        {
            if (right != skill.Versions[0].Id) return Task.FromResult(Diff(skill, left, right, "current-file.md"));
            started.SetResult(token);
            return stale.Task;
        });
        await fixture.OpenAsync(skill.Name);
        var pending = fixture.CompareAsync("1.3.0", "1.4.0");
        try
        {
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            switch (change)
            {
                case "version": await fixture.CompareAsync("1.0.0", "1.3.0"); break;
                case "skill": await fixture.SelectAsync(other.Name); break;
                case "refresh": await fixture.RefreshAsync(); break;
                default:
                    await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount());
                    await fixture.Renderer.FlushAsync();
                    break;
            }
            token.IsCancellationRequested.Should().BeTrue();

            if (fail) stale.SetException(new HttpRequestException("older private details"));
            else stale.SetResult(Diff(skill, skill.Versions[1].Id, skill.Versions[0].Id, "older-file.md"));
            await pending.WaitAsync(TimeSpan.FromSeconds(5));

            fixture.HasText("older-file.md").Should().BeFalse();
            fixture.HasText("older private details").Should().BeFalse();
            fixture.HasText("目前無法讀取版本差異").Should().BeFalse();
            fixture.HasText("current-file.md").Should().Be(change == "version");
        }
        finally
        {
            stale.TrySetCanceled();
        }
    }

    [Fact]
    public async Task Skills_rejects_a_diff_for_a_reversed_version_pair()
    {
        var skill = Skill("First skill", "1.4.0", "1.3.0");
        await using var fixture = new Fixture([skill], (_, left, right, _) =>
            Task.FromResult(Diff(skill, right, left, "reversed-file.md")));
        await fixture.OpenAsync(skill.Name);

        await fixture.CompareAsync("1.3.0", "1.4.0");

        fixture.HasText("無法確認回傳的比較版本").Should().BeTrue();
        fixture.HasText("reversed-file.md").Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Skills_rejects_diff_when_either_version_hash_does_not_match(bool changeLeft)
    {
        var skill = Skill("Version-bound comparison", "1.4.0", "1.3.0");
        var calls = 0;
        await using var fixture = new Fixture([skill], (_, left, right, _) =>
        {
            if (++calls > 1) return Task.FromResult(Diff(skill, left, right, "confirmed-file.md"));
            var diff = Diff(skill, left, right, "unconfirmed-file.md");
            var invalidHash = new string('a', 64);
            return Task.FromResult(changeLeft
                ? diff with { Left = diff.Left with { ContentHash = invalidHash } }
                : diff with { Right = diff.Right with { ContentHash = invalidHash } });
        });
        await fixture.OpenAsync(skill.Name);

        await fixture.CompareAsync("1.3.0", "1.4.0");

        fixture.HasText("無法確認回傳的比較版本").Should().BeTrue();
        fixture.HasText("unconfirmed-file.md").Should().BeFalse();

        await fixture.CompareAsync("1.3.0", "1.4.0");

        fixture.HasText("confirmed-file.md").Should().BeTrue();
        fixture.HasText("無法確認回傳的比較版本").Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Skills_keeps_the_latest_export_when_an_older_export_returns(bool olderFails)
    {
        var skill = Skill("Export skill", "2.0.0", "1.0.0");
        var olderBundle = new PortableSkillBundle([new("older-export.md", "Yg==")]);
        var currentBundle = new PortableSkillBundle([new("current-export.md", "YQ==")]);
        skill = skill with
        {
            Versions =
            [
                skill.Versions[0] with { ContentHash = PortableSkillBundleValidator.ComputeContentHash(olderBundle) },
                skill.Versions[1] with { ContentHash = PortableSkillBundleValidator.ComputeContentHash(currentBundle) }
            ]
        };
        var requests = new List<(Guid Version, DashboardExportAccount Account)>();
        var older = new TaskCompletionSource<PortableSkillBundle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture([skill], (_, _, _, _) => throw new InvalidOperationException(),
            readExport: (version, account, token) =>
            {
                requests.Add((version, account));
                if (version != skill.Versions[0].Id)
                    return Task.FromResult(currentBundle);
                started.SetResult(token);
                return older.Task;
            });
        await fixture.OpenAsync(skill.Name);
        var pending = fixture.ExportAsync(0);
        try
        {
            var olderToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.ExportAsync(1);
            fixture.HasText("current-export.md").Should().BeTrue();

            if (olderFails) older.SetException(new HttpRequestException("older export failed"));
            else older.SetResult(olderBundle);
            await pending.WaitAsync(TimeSpan.FromSeconds(5));

            fixture.HasText("current-export.md").Should().BeTrue();
            fixture.HasText("older-export.md").Should().BeFalse();
            fixture.HasText("older export failed").Should().BeFalse();
            olderToken.IsCancellationRequested.Should().BeTrue();
            requests.Should().Equal((skill.Versions[0].Id, fixture.Authentication.Account),
                (skill.Versions[1].Id, fixture.Authentication.Account));
        }
        finally
        {
            older.TrySetCanceled();
        }
    }

    [Fact]
    public async Task Skill_export_rejects_content_from_another_version_and_can_retry_the_selected_version()
    {
        var skill = Skill("Version-bound export", "2.0.0", "1.0.0");
        var selectedBundle = new PortableSkillBundle([new("selected-export.md", "YQ==")]);
        var otherBundle = new PortableSkillBundle([new("unselected-export.md", "Yg==")]);
        var selectedVersion = skill.Versions[0] with { ContentHash = PortableSkillBundleValidator.ComputeContentHash(selectedBundle) };
        var otherVersion = skill.Versions[1] with { ContentHash = PortableSkillBundleValidator.ComputeContentHash(otherBundle) };
        skill = skill with { Versions = [selectedVersion, otherVersion] };
        var requests = new List<Guid>();
        await using var fixture = new Fixture([skill], (_, _, _, _) => throw new InvalidOperationException(),
            readExport: (version, _, _) =>
            {
                requests.Add(version);
                return Task.FromResult(requests.Count == 1 ? otherBundle : selectedBundle);
            });
        await fixture.OpenAsync(skill.Name);

        await fixture.ExportAsync(0);

        fixture.HasText("無法確認匯出套件的內容雜湊").Should().BeTrue();
        fixture.HasText("unselected-export.md").Should().BeFalse();

        await fixture.ExportAsync(0);

        fixture.HasText("selected-export.md").Should().BeTrue();
        fixture.HasText("無法確認匯出套件的內容雜湊").Should().BeFalse();
        requests.Should().Equal(selectedVersion.Id, selectedVersion.Id);
    }

    [Fact]
    public async Task Registry_source_observations_and_version_comparison_send_the_supplied_account_without_ambient_http_context()
    {
        var account = new SkillCanonicalTagPanelTests.TagAuthenticationState().Account;
        var skill = Skill("Bound skill", "2.0.0", "1.0.0");
        var left = skill.Versions[1].Id;
        var right = skill.Versions[0].Id;
        var transport = new RegistryTransport(Diff(skill, left, right, "changed-file.md"));
        using var http = new HttpClient(new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport })
        {
            BaseAddress = new Uri("https://context-hub.example.test")
        };
        var api = new ContextHubApiClient(http);

        await api.GetSkillsAsync("Team/One", false, account, CancellationToken.None);
        await api.GetSkillSourceObservationsAsync(skill.Id, account, CancellationToken.None);
        var comparison = await api.DiffSkillVersionsAsync(skill.Id, left, right, account, CancellationToken.None);

        transport.Requests.Select(call => call.Uri.AbsolutePath).Should().Equal(
            "/api/skills", $"/api/skills/{skill.Id:D}/source-observations", $"/api/skills/{skill.Id:D}/versions/diff");
        transport.Requests[0].Uri.Query.Should().Contain("projectId=Team%2FOne").And.Contain("includeArchived=False");
        transport.Requests[2].Uri.Query.Should().Contain($"leftVersionId={left:D}").And.Contain($"rightVersionId={right:D}");
        transport.Requests.Should().OnlyContain(call => call.Tenant == account.TenantId.ToString("D") &&
            call.User == account.UserId.ToString("D"));
        comparison.SkillId.Should().Be(skill.Id);
        comparison.Left.Id.Should().Be(left);
        comparison.Right.Id.Should().Be(right);
    }

    [Fact]
    public async Task Resolution_audit_uses_the_supplied_account_without_ambient_http_context()
    {
        var account = new SkillCanonicalTagPanelTests.TagAuthenticationState().Account;
        var expected = Resolution("Team/One");
        var transport = new RegistryTransport(resolutions: [expected]);
        using var http = new HttpClient(new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport })
        {
            BaseAddress = new Uri("https://context-hub.example.test")
        };
        var api = new ContextHubApiClient(http);

        var scoped = await api.GetSkillResolutionsAsync("Team/One", 17, account, CancellationToken.None);
        await api.GetSkillResolutionsAsync(null, 50, account, CancellationToken.None);

        transport.Requests.Select(call => call.Uri.PathAndQuery).Should().Equal(
            "/api/skills/resolutions?projectId=Team%2FOne&limit=17", "/api/skills/resolutions?limit=50");
        transport.Requests.Should().OnlyContain(call => call.Method == HttpMethod.Get &&
            call.Tenant == account.TenantId.ToString("D") && call.User == account.UserId.ToString("D"));
        scoped.Should().ContainSingle().Which.ResolutionId.Should().Be(expected.ResolutionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolution_audit_discards_an_older_accounts_reply_after_refreshing_the_same_page(bool fail)
    {
        var skill = Skill("Fixture skill", "1.0.0");
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new TaskCompletionSource<IReadOnlyList<SkillResolutionDetailResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accounts = new List<DashboardExportAccount?>();
        DashboardExportAccount? previousAccount = null;
        var delayPrevious = false;
        await using var fixture = new Fixture([skill], (_, _, _, _) => throw new InvalidOperationException(),
            readResolution: (account, token) =>
            {
                accounts.Add(account);
                if (account != previousAccount)
                    return Task.FromResult<IReadOnlyList<SkillResolutionDetailResult>>([Resolution("audit-current-account")]);
                if (!delayPrevious)
                    return Task.FromResult<IReadOnlyList<SkillResolutionDetailResult>>([Resolution("audit-before-account-change")]);
                started.TrySetResult(token);
                return stale.Task;
            });
        previousAccount = fixture.Authentication.Account;
        await fixture.OpenAsync(skill.Name);
        fixture.HasText("audit-before-account-change").Should().BeTrue();

        delayPrevious = true;
        var pending = fixture.RefreshAsync();
        try
        {
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount());
            await fixture.Renderer.FlushAsync();
            fixture.HasText("audit-before-account-change").Should().BeFalse();
            token.IsCancellationRequested.Should().BeTrue();
            await fixture.RefreshAsync();
            fixture.HasText("audit-current-account").Should().BeTrue();

            if (fail) stale.SetException(new HttpRequestException("prior account audit response failed"));
            else stale.SetResult([Resolution("audit-late-previous-account")]);
            await pending.WaitAsync(TimeSpan.FromSeconds(5));

            accounts.Should().Equal(previousAccount, previousAccount, fixture.Authentication.Account);
            fixture.HasText("audit-current-account").Should().BeTrue();
            fixture.HasText("audit-late-previous-account").Should().BeFalse();
            fixture.HasText("prior account audit response failed").Should().BeFalse();
        }
        finally
        {
            stale.TrySetCanceled();
        }
    }

    [Fact]
    public async Task Skills_management_reads_preserve_account_and_contract_without_ambient_http_context()
    {
        var account = new SkillCanonicalTagPanelTests.TagAuthenticationState().Account;
        var transport = new ManagementReadTransport();
        using var http = new HttpClient(new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport })
        {
            BaseAddress = new Uri("https://context-hub.example.test")
        };
        var api = new ContextHubApiClient(http);
        int[] windows = [7, 30, 90];
        foreach (var window in windows)
            await api.GetSkillAnalyticsAsync(null, window, account, CancellationToken.None);
        var trend = await api.GetSkillAnalyticsTrendAsync(null, 90, account, CancellationToken.None);
        await api.GetSkillGovernanceAsync(account, CancellationToken.None);
        await api.GetSkillSearchGenerationsAsync(account, CancellationToken.None);

        trend.Should().Equal(Trend(83));
        transport.Requests.Select(request => (request.Method, request.Path)).Should().Equal(
            (HttpMethod.Post, "/api/skills/analytics"), (HttpMethod.Post, "/api/skills/analytics"), (HttpMethod.Post, "/api/skills/analytics"),
            (HttpMethod.Post, "/api/skills/analytics/trend"), (HttpMethod.Post, "/api/skills/governance/review"),
            (HttpMethod.Get, "/api/skills/search-generations"));
        transport.Requests.Should().OnlyContain(request => request.Tenant == account.TenantId.ToString("D") &&
            request.User == account.UserId.ToString("D"));
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        transport.Requests.Take(3).Select(request => JsonSerializer.Deserialize<SkillAnalyticsRequest>(request.Body, json))
            .Should().Equal(windows.Select(window => new SkillAnalyticsRequest(WindowDays: window)));
        JsonSerializer.Deserialize<SkillAnalyticsRequest>(transport.Requests[3].Body, json)
            .Should().Be(new SkillAnalyticsRequest(WindowDays: 90));
        JsonSerializer.Deserialize<SkillMetadataGovernancePolicy>(transport.Requests[4].Body, json)
            .Should().BeEquivalentTo(new SkillMetadataGovernancePolicy());
        transport.Requests[5].Body.Should().BeEmpty();
    }

    [Fact]
    public async Task Skills_displays_the_complete_selected_daily_trend_window()
    {
        var firstDay = new DateOnly(2026, 1, 1);
        var days = Enumerable.Range(0, 90).Select(firstDay.AddDays).ToArray();
        var trend = days.Select(day => new SkillTelemetryTrendPointResult(day, 0, 0, 0, 0, 0, 0)).ToArray();
        var dates = days.Select(day => day.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var dateCells = dates.ToHashSet(StringComparer.Ordinal);
        var requestedWindows = new List<int>();
        var skill = Skill("Telemetry skill", "1.0.0");
        await using var fixture = new Fixture([skill], (_, _, _, _) => throw new InvalidOperationException(), readTrend: (window, _, _) =>
        {
            requestedWindows.Add(window);
            return Task.FromResult<IReadOnlyList<SkillTelemetryTrendPointResult>>(trend);
        });

        await fixture.OpenAsync(skill.Name);
        VisibleDates().Should().Equal(dates.TakeLast(30));

        await SelectWindowAsync(90);
        VisibleDates().Should().HaveCount(90).And.Equal(dates);

        await SelectWindowAsync(7);
        VisibleDates().Should().Equal(dates.TakeLast(7));

        await SelectWindowAsync(30);
        VisibleDates().Should().Equal(dates.TakeLast(30));
        requestedWindows.Should().Equal(90);

        IEnumerable<string> VisibleDates()
            => fixture.Renderer.Elements().Where(element => element.Tag == "td").Select(element => element.Text.Trim()).Where(dateCells.Contains);

        Task SelectWindowAsync(int days)
            => fixture.Renderer.DispatchAsync(fixture.Renderer.Elements().Single(element => element.Tag == "button" &&
                string.Join(' ', element.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)) == $"{days} 日"), "onclick", new MouseEventArgs());
    }

    [Theory]
    [InlineData("analytics")]
    [InlineData("trend")]
    [InlineData("governance")]
    public async Task Skills_management_post_reads_preserve_the_legacy_failure_contract(string lane)
    {
        var account = new SkillCanonicalTagPanelTests.TagAuthenticationState().Account;
        var transport = new ManagementReadTransport(HttpStatusCode.Forbidden);
        using var http = new HttpClient(new DashboardActAsDelegatingHandler(new HttpContextAccessor()) { InnerHandler = transport })
        {
            BaseAddress = new Uri("https://context-hub.example.test")
        };
        var api = new ContextHubApiClient(http);

        var legacy = await FluentActions.Awaiting(() => Read(null)).Should().ThrowAsync<InvalidOperationException>();
        var bound = await FluentActions.Awaiting(() => Read(account)).Should().ThrowAsync<InvalidOperationException>();

        bound.Which.Message.Should().Be(legacy.Which.Message);
        legacy.Which.Message.Should().Contain("403");

        Task Read(DashboardExportAccount? owner) => lane switch
        {
            "governance" => owner is null ? api.GetSkillGovernanceAsync(default) : api.GetSkillGovernanceAsync(owner, default),
            "trend" => owner is null ? api.GetSkillAnalyticsTrendAsync(null, 90, default) : api.GetSkillAnalyticsTrendAsync(null, 90, owner, default),
            _ => owner is null ? api.GetSkillAnalyticsAsync(null, 7, default) : api.GetSkillAnalyticsAsync(null, 7, owner, default)
        };
    }

    [Fact]
    public async Task Skills_management_discards_an_older_accounts_reads_after_refreshing_the_same_page()
    {
        var skill = Skill("Fixture skill", "1.0.0");
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new TaskCompletionSource<IReadOnlyList<SkillSearchGenerationResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new List<(string Lane, DashboardExportAccount? Account)>();
        DashboardExportAccount? previousAccount = null;
        var delayPrevious = false;
        await using var fixture = new Fixture([skill], (_, _, _, _) => throw new InvalidOperationException(),
            readAnalytics: (window, account, _) =>
            {
                reads.Add(($"analytics-{window}", account));
                var label = account != previousAccount ? "matrix-current-account" :
                    delayPrevious ? "matrix-late-previous-account" : "matrix-before-account-change";
                return Task.FromResult<IReadOnlyList<SkillTelemetryAggregateResult>>([Telemetry(window, label)]);
            },
            readGovernance: (account, _) =>
            {
                reads.Add(("governance", account));
                return Task.FromResult(Governance(account != previousAccount ? 57 : delayPrevious ? 83 : 41));
            },
            readGenerations: (account, token) =>
            {
                reads.Add(("generations", account));
                if (account != previousAccount)
                    return Task.FromResult<IReadOnlyList<SkillSearchGenerationResult>>([Generation("index-current-account")]);
                if (!delayPrevious)
                    return Task.FromResult<IReadOnlyList<SkillSearchGenerationResult>>([Generation("index-before-account-change")]);

                started.TrySetResult(token);
                return stale.Task;
            });
        previousAccount = fixture.Authentication.Account;
        await fixture.OpenAsync(skill.Name);
        fixture.HasText("matrix-before-account-change").Should().BeTrue();
        fixture.HasText("index-before-account-change").Should().BeTrue();
        HasCandidateCount("41").Should().BeTrue();
        delayPrevious = true;
        var pending = fixture.RefreshAsync();
        try
        {
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount());
            await fixture.Renderer.FlushAsync();
            fixture.HasText("matrix-before-account-change").Should().BeFalse();
            fixture.HasText("index-before-account-change").Should().BeFalse();
            HasCandidateCount("41").Should().BeFalse();
            token.IsCancellationRequested.Should().BeTrue();
            await fixture.RefreshAsync();

            stale.SetResult([Generation("index-late-previous-account")]);
            await pending.WaitAsync(TimeSpan.FromSeconds(5));

            string[] lanes = ["analytics-7", "analytics-30", "analytics-90", "governance", "generations"];
            DashboardExportAccount?[] expectedAccounts = [previousAccount, previousAccount, fixture.Authentication.Account];
            reads.Should().Equal(expectedAccounts.SelectMany(account => lanes.Select(lane => (lane, account))));
            fixture.HasText("matrix-current-account").Should().BeTrue();
            fixture.HasText("index-current-account").Should().BeTrue();
            HasCandidateCount("57").Should().BeTrue();
            fixture.HasText("matrix-late-previous-account").Should().BeFalse();
            fixture.HasText("index-late-previous-account").Should().BeFalse();
            HasCandidateCount("83").Should().BeFalse();
        }
        finally
        {
            stale.TrySetCanceled();
        }

        bool HasCandidateCount(string count)
            => fixture.Renderer.Elements().Any(element => element.Tag == "span" && element.Text.Trim() == count);
    }

    [Fact]
    public async Task Named_legacy_owner_preserves_the_existing_registry_and_source_routes()
    {
        var skill = Skill("Legacy skill", "1.0.0");
        var accounts = new List<DashboardExportAccount?>();
        await using var fixture = new Fixture([skill], (_, _, _, _) => throw new InvalidOperationException(),
            readRegistry: (account, _) =>
            {
                accounts.Add(account);
                return Task.FromResult<IReadOnlyList<SkillSummaryResult>>([skill]);
            },
            readSource: (id, account, _) =>
            {
                accounts.Add(account);
                return Task.FromResult<IReadOnlyList<SkillSourceObservationResult>>([Source(id, "legacy observation")]);
            },
            authentication: new NamedLegacyOwnerAuthentication(),
            readResolution: (account, _) =>
            {
                accounts.Add(account);
                return Task.FromResult<IReadOnlyList<SkillResolutionDetailResult>>([Resolution("audit-legacy-owner")]);
            },
            readAnalytics: (window, account, _) =>
            {
                accounts.Add(account);
                return Task.FromResult<IReadOnlyList<SkillTelemetryAggregateResult>>([Telemetry(window, "matrix-legacy-owner")]);
            },
            readTrend: (window, account, _) =>
            {
                window.Should().Be(90);
                accounts.Add(account);
                return Task.FromResult<IReadOnlyList<SkillTelemetryTrendPointResult>>([Trend(86421)]);
            },
            readGovernance: (account, _) =>
            {
                accounts.Add(account);
                return Task.FromResult(Governance(0));
            },
            readGenerations: (account, _) =>
            {
                accounts.Add(account);
                return Task.FromResult<IReadOnlyList<SkillSearchGenerationResult>>([Generation("index-legacy-owner")]);
            });

        await fixture.OpenAsync(skill.Name);
        fixture.HasText("legacy observation").Should().BeTrue();
        fixture.HasText("audit-legacy-owner").Should().BeTrue();
        fixture.HasText("matrix-legacy-owner").Should().BeTrue();
        fixture.HasText("index-legacy-owner").Should().BeTrue();
        fixture.HasText("86421").Should().BeTrue();
        accounts.Should().HaveCount(9).And.OnlyContain(account => account == null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Skills_trend_ignores_a_previous_accounts_delayed_result(bool fail)
    {
        var skill = Skill("Fixture skill", "1.0.0");
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new TaskCompletionSource<IReadOnlyList<SkillTelemetryTrendPointResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new List<(int Window, DashboardExportAccount? Account)>();
        DashboardExportAccount? previous = null;
        var delayPrevious = false;
        await using var fixture = new Fixture([skill], (_, _, _, _) => throw new InvalidOperationException(),
            readTrend: (window, account, token) =>
            {
                reads.Add((window, account));
                if (account != previous)
                    return Task.FromResult<IReadOnlyList<SkillTelemetryTrendPointResult>>([Trend(70002)]);
                if (!delayPrevious)
                    return Task.FromResult<IReadOnlyList<SkillTelemetryTrendPointResult>>([Trend(70001)]);

                started.SetResult(token);
                return stale.Task;
            });
        previous = fixture.Authentication.Account;
        await fixture.OpenAsync(skill.Name);
        fixture.HasText("70001").Should().BeTrue();

        delayPrevious = true;
        var pending = fixture.RefreshAsync();
        try
        {
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount());
            await fixture.Renderer.FlushAsync();
            fixture.HasText("70001").Should().BeFalse();
            token.IsCancellationRequested.Should().BeTrue();
            await fixture.RefreshAsync();
            fixture.HasText("70002").Should().BeTrue();

            if (fail) stale.SetException(new HttpRequestException("prior trend refused"));
            else stale.SetResult([Trend(70003)]);
            await pending.WaitAsync(TimeSpan.FromSeconds(5));

            reads.Should().Equal((90, previous), (90, previous), (90, fixture.Authentication.Account));
            fixture.HasText("70002").Should().BeTrue();
            fixture.HasText("70003").Should().BeFalse();
            fixture.HasText("prior trend refused").Should().BeFalse();
        }
        finally
        {
            stale.TrySetCanceled();
        }
    }

    [Fact]
    public async Task Registry_drops_a_previous_accounts_refresh_and_clears_its_visible_selection()
    {
        var previous = Skill("Previous private skill", "1.0.0");
        var next = Skill("Current private skill", "2.0.0");
        var pending = new TaskCompletionSource<IReadOnlyList<SkillSummaryResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<DashboardExportAccount?>();
        var refreshPending = false;
        DashboardExportAccount? original = null;
        await using var fixture = new Fixture([previous], (_, _, _, _) => throw new InvalidOperationException(),
            readRegistry: (account, token) =>
            {
                calls.Add(account);
                if (account != original) return Task.FromResult<IReadOnlyList<SkillSummaryResult>>([next]);
                if (!refreshPending) return Task.FromResult<IReadOnlyList<SkillSummaryResult>>([previous]);
                started.SetResult(token);
                return pending.Task;
            },
            readSource: (id, _, _) => Task.FromResult<IReadOnlyList<SkillSourceObservationResult>>([Source(id, "old private observation")]));
        original = fixture.Authentication.Account;
        await fixture.OpenAsync(previous.Name);
        fixture.HasText(previous.Name).Should().BeTrue();
        fixture.HasText("old private observation").Should().BeTrue();
        await fixture.NotifyCurrentAccountAsync();
        fixture.HasText("old private observation").Should().BeTrue();

        refreshPending = true;
        var olderLoad = fixture.RefreshAsync();
        try
        {
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount());
            await fixture.Renderer.FlushAsync();

            token.IsCancellationRequested.Should().BeTrue();
            fixture.HasText(previous.Name).Should().BeFalse();
            fixture.HasText("old private observation").Should().BeFalse();
            await fixture.RefreshAsync();

            pending.SetResult([previous]);
            await olderLoad.WaitAsync(TimeSpan.FromSeconds(5));

            fixture.HasText(next.Name).Should().BeTrue();
            fixture.HasText(previous.Name).Should().BeFalse();
            calls.Should().Equal(original, original, fixture.Authentication.Account);
        }
        finally
        {
            pending.TrySetCanceled();
        }
    }

    [Fact]
    public async Task Imported_registry_readback_uses_the_receipt_account_and_late_source_observations_are_discarded()
    {
        var previous = Skill("Existing skill", "1.0.0");
        var imported = Skill("Imported private skill", "1.0.0");
        var next = Skill("Other account skill", "1.0.0");
        var started = new TaskCompletionSource<DashboardExportAccount?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<IReadOnlyList<SkillSourceObservationResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accounts = new List<DashboardExportAccount?>();
        var importReady = false;
        DashboardExportAccount? original = null;
        await using var fixture = new Fixture([previous], (_, _, _, _) => throw new InvalidOperationException(),
            readRegistry: (account, _) =>
            {
                accounts.Add(account);
                return Task.FromResult<IReadOnlyList<SkillSummaryResult>>(
                    account != original ? [next] : importReady ? [previous, imported] : [previous]);
            },
            readSource: (id, account, _) =>
            {
                if (id != imported.Id) return Task.FromResult<IReadOnlyList<SkillSourceObservationResult>>([]);
                started.SetResult(account);
                return pending.Task;
            });
        original = fixture.Authentication.Account;
        await fixture.OpenAsync(previous.Name);
        importReady = true;
        var result = new SkillImportResult(imported, imported.Versions[0], true, false,
            new SkillPublishEvidenceResult("fixture", "fixture", true, false, false, false, [], []));
        var import = fixture.RefreshAfterImportAsync(original!, result);
        try
        {
            (await started.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(original);
            await fixture.Renderer.FlushAsync();
            fixture.HasText("Imported private skill 明細").Should().BeTrue();
            accounts.Should().Equal(original, original);

            await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount());
            await fixture.Renderer.FlushAsync();
            fixture.HasText(imported.Name).Should().BeFalse();
            pending.SetResult([Source(imported.Id, "secret prior revision")]);
            await import.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.RefreshAsync();

            fixture.HasText(next.Name).Should().BeTrue();
            fixture.HasText(imported.Name).Should().BeFalse();
            fixture.HasText("secret prior revision").Should().BeFalse();
            accounts.Should().Equal(original, original, fixture.Authentication.Account);
        }
        finally
        {
            pending.TrySetCanceled();
        }
    }

    private static SkillSourceObservationResult Source(Guid skillId, string revision)
        => new(Guid.NewGuid(), skillId, SkillSourceDriftStatus.InSync, "fixture", revision, "fixture",
            true, true, false, false, "{}", DateTimeOffset.UnixEpoch, false);

    private static SkillResolutionDetailResult Resolution(string project)
        => new(Guid.NewGuid(), Guid.NewGuid(), null, project, "fixture-repository", "fixture-agent", 1, 2,
            SkillResolutionStatus.Completed, new string('a', 64), Guid.NewGuid(), [], [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static SkillTelemetryAggregateResult Telemetry(int window, string label)
        => new(Guid.NewGuid(), null, 1, 0, 1, 0, 0, 0, 0m, 1m, 0m, 0m, new Dictionary<string, int> { [label] = 1 },
            null, null, null, null, "fixture", "fixture", "fixture", window);

    private static SkillMetadataGovernanceReviewResult Governance(int count)
        => new(count, count, count, 0, 0, true, false, []);

    private static SkillSearchGenerationResult Generation(string profile)
        => new(Guid.NewGuid(), profile, "fixture", "1", 0.5m, SkillSearchGenerationStatus.Active, 1, "{}",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static SkillSummaryResult Skill(string name, params string[] versions)
    {
        var id = Guid.NewGuid();
        var rows = versions.Select(version => new SkillVersionSummaryResult(Guid.NewGuid(), id, version,
            SkillLifecycleStatus.Published, "fixture", [], [], [], SkillSourceKind.Repository, "fixture", "revision",
            SkillTrustLevel.SourceVerified, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, null)).ToArray();
        return new(id, name, name, "Fixture skill", "", [], [], "MIT", [], SkillRiskLevel.Low, 1, "fixture", rows[0].Id,
            [], rows, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
    }

    private static SkillVersionDiffResult Diff(SkillSummaryResult skill, Guid left, Guid right, string path)
        => new(skill.Id, skill.Versions.Single(row => row.Id == left), skill.Versions.Single(row => row.Id == right),
            [path], [], [], false, false);

    private static SkillTelemetryTrendPointResult Trend(int impressions)
        => new(new DateOnly(2026, 1, 1), impressions, 0, 0, 0, 0, 0);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly CaptureSkillsActivator activator;
        public WorkItemEditorTestRenderer Renderer { get; }
        public SkillCanonicalTagPanelTests.TagAuthenticationState Authentication { get; } = new();
        public List<DashboardExportAccount?> DiffAccounts { get; } = [];

        public Fixture(IReadOnlyList<SkillSummaryResult> skills,
            Func<Guid, Guid, Guid, CancellationToken, Task<SkillVersionDiffResult>> readDiff,
            Func<DashboardExportAccount?, CancellationToken, Task<IReadOnlyList<SkillSummaryResult>>>? readRegistry = null,
            Func<Guid, DashboardExportAccount?, CancellationToken, Task<IReadOnlyList<SkillSourceObservationResult>>>? readSource = null,
            AuthenticationStateProvider? authentication = null,
            Func<DashboardExportAccount?, CancellationToken, Task<IReadOnlyList<SkillResolutionDetailResult>>>? readResolution = null,
            Func<int, DashboardExportAccount?, CancellationToken, Task<IReadOnlyList<SkillTelemetryAggregateResult>>>? readAnalytics = null,
            Func<DashboardExportAccount?, CancellationToken, Task<SkillMetadataGovernanceReviewResult>>? readGovernance = null,
            Func<DashboardExportAccount?, CancellationToken, Task<IReadOnlyList<SkillSearchGenerationResult>>>? readGenerations = null,
            Func<int, DashboardExportAccount?, CancellationToken, Task<IReadOnlyList<SkillTelemetryTrendPointResult>>>? readTrend = null,
            Func<Guid, DashboardExportAccount, CancellationToken, Task<PortableSkillBundle>>? readExport = null)
        {
            var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
            {
                nameof(IContextHubApiClient.GetSkillsAsync) =>
                    readRegistry?.Invoke(args.Length == 4 ? (DashboardExportAccount)args[2]! : null, (CancellationToken)args[^1]!)
                    ?? Task.FromResult(skills),
                nameof(IContextHubApiClient.GetSkillAnalyticsAsync) =>
                    readAnalytics?.Invoke((int)args[1]!, args.Length == 4 ? (DashboardExportAccount)args[2]! : null, (CancellationToken)args[^1]!)
                    ?? Empty<SkillTelemetryAggregateResult>(),
                nameof(IContextHubApiClient.GetSkillAnalyticsTrendAsync) =>
                    readTrend?.Invoke((int)args[1]!, args.Length == 4 ? (DashboardExportAccount)args[2]! : null, (CancellationToken)args[^1]!)
                    ?? Empty<SkillTelemetryTrendPointResult>(),
                nameof(IContextHubApiClient.GetSkillGovernanceAsync) =>
                    readGovernance?.Invoke(args.Length == 2 ? (DashboardExportAccount)args[0]! : null, (CancellationToken)args[^1]!)
                    ?? Task.FromResult<SkillMetadataGovernanceReviewResult>(null!),
                nameof(IContextHubApiClient.GetSkillSearchGenerationsAsync) =>
                    readGenerations?.Invoke(args.Length == 2 ? (DashboardExportAccount)args[0]! : null, (CancellationToken)args[^1]!)
                    ?? Empty<SkillSearchGenerationResult>(),
                nameof(IContextHubApiClient.GetSkillResolutionsAsync) =>
                    readResolution?.Invoke(args.Length == 4 ? (DashboardExportAccount)args[2]! : null, (CancellationToken)args[^1]!)
                    ?? Empty<SkillResolutionDetailResult>(),
                nameof(IContextHubApiClient.GetSkillSourceObservationsAsync) =>
                    readSource?.Invoke((Guid)args[0]!, args.Length == 3 ? (DashboardExportAccount)args[1]! : null, (CancellationToken)args[^1]!)
                    ?? Empty<SkillSourceObservationResult>(),
                nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Empty<ProjectInformationListItem>(),
                nameof(IContextHubApiClient.DiffSkillVersionsAsync) => ReadDiff(args),
                nameof(IContextHubApiClient.ExportSkillVersionAsync) when readExport is not null =>
                    readExport((Guid)args[0]!, (DashboardExportAccount)args[1]!, (CancellationToken)args[2]!),
                _ => throw new InvalidOperationException(method)
            };
            services = new ServiceCollection().AddLogging().AddSingleton(api)
                .AddSingleton<AuthenticationStateProvider>(authentication ?? Authentication)
                .AddSingleton<NavigationManager>(new TestNavigationManager())
                .AddSingleton<CaptureSkillsActivator>()
                .AddSingleton<IComponentActivator>(provider => provider.GetRequiredService<CaptureSkillsActivator>())
                .BuildServiceProvider();
            activator = services.GetRequiredService<CaptureSkillsActivator>();
            Renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());

            Task<SkillVersionDiffResult> ReadDiff(object?[] args)
            {
                DiffAccounts.Add(args.Length == 5 ? (DashboardExportAccount)args[3]! : null);
                return readDiff((Guid)args[0]!, (Guid)args[1]!, (Guid)args[2]!, (CancellationToken)args[^1]!);
            }
        }

        public async Task OpenAsync(string skill)
        {
            await Renderer.MountAsync<Skills>();
            await SelectAsync(skill);
        }

        public Task SelectAsync(string skill) => ClickAsync(element => element.Text.Trim() == skill);

        public Task RefreshAsync() => ClickAsync(element => element.Text.Trim() == "重新整理");

        public Task NotifyCurrentAccountAsync()
            => Renderer.Dispatcher.InvokeAsync(() =>
            {
                var apply = typeof(Skills).GetMethod("ApplyAuthenticationChangeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                return (Task)apply.Invoke(activator.Current, [Authentication.GetAuthenticationStateAsync()])!;
            });

        public Task RefreshAfterImportAsync(DashboardExportAccount account, SkillImportResult result)
            => Renderer.Dispatcher.InvokeAsync(() =>
            {
                var skills = activator.Current!;
                var refresh = typeof(Skills).GetMethod("RefreshAfterImportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var callback = EventCallback.Factory.Create<(DashboardExportAccount, SkillImportResult)>(
                    skills, receipt => (Task)refresh.Invoke(skills, [receipt])!);
                return callback.InvokeAsync((account, result));
            });

        public Task CompareAsync(string previous, string current)
            => ClickAsync(element => (string?)element.Attribute("aria-label") == $"與前一版比較：{previous} → {current}");

        public Task ExportAsync(int position)
            => Renderer.DispatchAsync(Renderer.Elements().Where(element => element.Tag == "button" && element.Text.Trim() == "匯出").ElementAt(position),
                "onclick", new MouseEventArgs());

        public bool HasText(string value)
            => Renderer.Elements().Any(element => string.Join(' ', element.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains(value, StringComparison.Ordinal));

        private Task ClickAsync(Func<WorkItemEditorElement, bool> predicate)
            => Renderer.DispatchAsync(Renderer.Elements().Single(element => element.Tag == "button" && predicate(element)),
                "onclick", new MouseEventArgs());

        private static Task<IReadOnlyList<T>> Empty<T>() => Task.FromResult<IReadOnlyList<T>>([]);

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeRendererAsync();
            services.Dispose();
        }
    }

    private sealed class CaptureSkillsActivator(IServiceProvider provider) : IComponentActivator
    {
        public Skills? Current { get; private set; }

        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)ActivatorUtilities.CreateInstance(provider, componentType);
            if (component is Skills skills) Current = skills;
            return component;
        }
    }

    private sealed class NamedLegacyOwnerAuthentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.Name, "LegacyOwner"), new(ClaimTypes.Role, TenantUserRole.Owner.ToString())], "Cookies"))));
    }

    private sealed class RegistryTransport(SkillVersionDiffResult? comparison = null,
        IReadOnlyList<SkillResolutionDetailResult>? resolutions = null) : HttpMessageHandler
    {
        public List<(Uri Uri, string? Tenant, string? User, HttpMethod Method)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var tenant = request.Headers.TryGetValues("X-ContextHub-Act-As-TenantId", out var tenants) ? tenants.Single() : null;
            var user = request.Headers.TryGetValues("X-ContextHub-Act-As-UserId", out var users) ? users.Single() : null;
            Requests.Add((request.RequestUri!, tenant, user, request.Method));
            var content = request.RequestUri!.AbsolutePath switch
            {
                "/api/skills/resolutions" => JsonContent.Create(resolutions ?? []),
                var path when path.EndsWith("/versions/diff", StringComparison.Ordinal) => JsonContent.Create(comparison),
                _ => JsonContent.Create(Array.Empty<object>())
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class ManagementReadTransport(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body, string? Tenant, string? User)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var tenant = request.Headers.TryGetValues("X-ContextHub-Act-As-TenantId", out var tenants) ? tenants.Single() : null;
            var user = request.Headers.TryGetValues("X-ContextHub-Act-As-UserId", out var users) ? users.Single() : null;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add((request.Method, path, body, tenant, user));
            if (status != HttpStatusCode.OK) return new(status) { Content = new StringContent("") };
            var content = path switch
            {
                "/api/skills/governance/review" => JsonContent.Create(Governance(0)),
                "/api/skills/analytics/trend" => JsonContent.Create(new[] { Trend(83) }),
                _ => JsonContent.Create(Array.Empty<object>())
            };
            return new(status) { Content = content };
        }
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/skills");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }
}
