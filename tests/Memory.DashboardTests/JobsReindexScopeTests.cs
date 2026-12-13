using System.Net.Http.Json;
using System.Security.Claims;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class JobsReindexScopeTests
{
    [Theory]
    [InlineData("執行重新索引", "/api/jobs/reindex", false)]
    [InlineData("排程", "/api/maintenance/windows", false)]
    [InlineData("快速產生清單", "/api/maintenance/memory-data-retention/run", false)]
    [InlineData("執行重新索引", "/api/jobs/reindex", true)]
    public async Task Jobs_binds_mutations_and_does_not_publish_an_old_account_receipt(string button, string path, bool fails)
    {
        var authentication = new JobsAuthentication();
        var original = await DashboardExportAccount.RequireAsync(authentication);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiptId = Guid.NewGuid();
        using var transport = new JobsTransport
        {
            MutationResponse = (route, account) =>
            {
                route.Should().Be(path);
                account.Should().Be(original);
                started.TrySetResult();
                return pending.Task;
            }
        };
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, authentication: authentication);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var action = ClickAsync(renderer, button);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            authentication.SwitchAccount(notify: true);
            await RefreshAsync(renderer);
            var current = await DashboardExportAccount.RequireAsync(authentication);
            transport.ReadAccounts.TakeLast(3).Should().Equal(current, current, current);
            var readsBeforeReceipt = transport.ReadAccounts.Count;

            pending.SetResult(fails ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable) : path switch
            {
                "/api/jobs/reindex" => JobsTransport.Json(new EnqueueReindexResult(receiptId, MemoryJobStatus.Pending)),
                "/api/maintenance/windows" => JobsTransport.Json(new MaintenanceStatusResult(
                    MaintenancePhase.Scheduled, true, "old-maintenance-receipt", "", null, null, null, receiptId, "", 15, 0, [])),
                _ => JobsTransport.Json(new MemoryDataRetentionRunResult(
                    receiptId, DateTimeOffset.UnixEpoch, 0, 0, 0, 0, 0, [], false, MemoryDataRetentionRunMode.Classify,
                    new MemoryDataRetentionPolicyThresholds(365, 180, 0, 0, 0.55m, 0.70m, 50, 90, 20, 5000),
                    9137, 0, [], [], [], [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "{}"))
            });
            await action.WaitAsync(timeout.Token);

            transport.ReadAccounts.Should().HaveCount(readsBeforeReceipt);
            renderer.Elements().Should().NotContain(item => item.Text.Contains(receiptId.ToString("D")) ||
                item.Text.Contains("old-maintenance-receipt") || item.Text.Contains("9137") ||
                item.Text.Contains("建立重新索引工作失敗") || item.Text.Contains("排程維護 已送出"));
        }
        finally
        {
            pending.TrySetCanceled();
            await action;
        }
    }

    [Fact]
    public async Task Jobs_does_not_submit_a_displayed_action_after_a_silent_account_change()
    {
        var authentication = new JobsAuthentication();
        using var transport = new JobsTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, authentication: authentication);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();

        authentication.SwitchAccount();
        await ClickAsync(renderer, "執行重新索引");

        transport.ReindexRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Jobs_reads_bind_all_sections_and_replace_the_snapshot_on_account_change()
    {
        var authentication = new JobsAuthentication();
        var originalAccount = await DashboardExportAccount.RequireAsync(authentication);
        var originalJob = Job(MemoryJobStatus.Pending, MemoryJobType.Reindex);
        var staleJob = Job(MemoryJobStatus.Completed, MemoryJobType.Reindex);
        var currentJob = Job(MemoryJobStatus.Completed, MemoryJobType.Cleanup);
        using var transport = new JobsTransport
        {
            ReadJobs = _ => Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([originalJob], 1, 25, 1)))
        };
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, authentication: authentication);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        JobDetail(renderer).Should().Be(originalJob.Id.ToString("D"));
        transport.ReadAccounts.Should().Equal(originalAccount, originalAccount, originalAccount);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        transport.ReadJobs = _ =>
        {
            started.TrySetResult();
            return pending.Task;
        };
        var olderRead = RefreshAsync(renderer);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            authentication.SwitchAccount();
            var currentAccount = await DashboardExportAccount.RequireAsync(authentication);
            transport.ReadJobs = _ => Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([currentJob], 1, 25, 1)));
            await RefreshAsync(renderer);
            transport.ReadAccounts.TakeLast(3).Should().Equal(currentAccount, currentAccount, currentAccount);
            JobDetail(renderer).Should().Be(currentJob.Id.ToString("D"));

            pending.SetResult(JobsTransport.Json(new PagedResult<JobListItemResult>([staleJob], 1, 25, 1)));
            await olderRead.WaitAsync(timeout.Token);
            JobDetail(renderer).Should().Be(currentJob.Id.ToString("D"));
        }
        finally
        {
            pending.TrySetCanceled();
            await olderRead;
        }
    }

    [Fact]
    public async Task Jobs_permission_denial_clears_existing_rows_and_detail()
    {
        var existing = Job(MemoryJobStatus.Pending, MemoryJobType.Reindex);
        using var transport = new JobsTransport
        {
            ReadJobs = _ => Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([existing], 1, 25, 1)))
        };
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        JobDetail(renderer).Should().Be(existing.Id.ToString("D"));
        transport.ReadJobs = _ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));

        await RefreshAsync(renderer);

        renderer.Elements().Should().NotContain(item => item.Text == existing.Id.ToString("D"));
        renderer.Elements().Should().Contain(item => Equals(item.Attribute("class"), "inline-error"));
    }

    [Theory]
    [InlineData("invalid-id", "執行重新索引", false, null)]
    [InlineData("00000000-0000-0000-0000-000000000000", "排入佇列", false, null)]
    [InlineData("", "執行重新索引", true, null)]
    [InlineData("   ", "排入佇列", true, null)]
    [InlineData("b1132cfa-1013-4962-9cf9-3d6477e54846", "排入佇列", true, "b1132cfa-1013-4962-9cf9-3d6477e54846")]
    public async Task Jobs_reindex_preserves_explicit_scope(string input, string action, bool enqueued, string? expectedId)
    {
        using var transport = new JobsTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();

        var field = renderer.Elements().Single(item => Equals(item.Attribute("placeholder"), $"留空處理 {ProjectContext.DefaultProjectId} 專案"));
        await renderer.DispatchAsync(field, "onchange", new ChangeEventArgs { Value = input });
        var button = renderer.Elements().Single(item => item.Tag == "button" && item.Text.Trim() == action);
        await renderer.DispatchAsync(button, "onclick", new MouseEventArgs());

        if (enqueued)
        {
            var request = transport.ReindexRequests.Should().ContainSingle().Which;
            Guid? expectedMemoryItemId = expectedId is null ? null : Guid.Parse(expectedId);
            request.MemoryItemId.Should().Be(expectedMemoryItemId);
            request.ProjectId.Should().Be(ProjectContext.DefaultProjectId);
        }
        else
        {
            transport.ReindexRequests.Should().BeEmpty();
            renderer.Elements().Should().Contain(item => item.Text.Contains("請輸入有效的記憶項目識別碼", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Jobs_exact_readback_binds_the_account_and_rejects_a_different_job_id()
    {
        var authentication = new JobsAuthentication();
        var original = await DashboardExportAccount.RequireAsync(authentication);
        var queued = Guid.NewGuid();
        using var transport = new JobsTransport
        {
            ReindexResponse = Task.FromResult(new EnqueueReindexResult(queued, MemoryJobStatus.Pending)),
            ReadExactJob = (path, account) =>
            {
                path.Should().Be($"/api/jobs/{queued:D}");
                account.Should().Be(original);
                return Task.FromResult(JobsTransport.Json(new JobResult(Guid.NewGuid(), MemoryJobType.Reindex,
                    MemoryJobStatus.Completed, "{}", string.Empty, DateTimeOffset.UnixEpoch, null, null)));
            }
        };
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, authentication: authentication);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        await ClickAsync(renderer, "執行重新索引");
        await ClickAsync(renderer, "查詢已排程工作");

        renderer.Elements().Single(item => Equals(item.Attribute("class"), "jobs-reindex-receipt")).Text.Should().Contain(queued.ToString("D"));
        renderer.Elements().Should().Contain(item => Equals(item.Attribute("role"), "alert") && item.Text.Contains("查詢結果與已排程的重新索引工作不符"));
        transport.ReindexRequests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Jobs_exact_readback_discards_a_late_result_or_clears_a_refused_receipt(bool accountChanged)
    {
        var authentication = new JobsAuthentication();
        var queued = Guid.NewGuid();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listPending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateJob = Job(MemoryJobStatus.Completed, MemoryJobType.Reindex);
        using var transport = new JobsTransport
        {
            ReindexResponse = Task.FromResult(new EnqueueReindexResult(queued, MemoryJobStatus.Pending)),
            ReadExactJob = (_, _) =>
            {
                started.TrySetResult();
                return pending.Task;
            }
        };
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, authentication: authentication);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        await ClickAsync(renderer, "執行重新索引");

        var read = ClickAsync(renderer, "查詢已排程工作");
        Task listRead = Task.CompletedTask;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (accountChanged)
            {
                authentication.SwitchAccount();
            }
            else
            {
                transport.ReadJobs = _ =>
                {
                    listStarted.TrySetResult();
                    return listPending.Task;
                };
                listRead = RefreshAsync(renderer);
                await listStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            pending.SetResult(accountChanged
                ? JobsTransport.Json(new JobResult(queued, MemoryJobType.Reindex, MemoryJobStatus.Completed, "{}", string.Empty,
                    DateTimeOffset.UnixEpoch, null, null))
                : new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
            await read;
            if (!accountChanged)
                listPending.SetResult(JobsTransport.Json(new PagedResult<JobListItemResult>([lateJob], 1, 25, 1)));
            await listRead;

            renderer.Elements().Should().NotContain(item => item.Text.Contains(queued.ToString("D")));
            renderer.Elements().Should().NotContain(item => item.Text.Contains(lateJob.Id.ToString("D")));
            Button(renderer, "重新整理工作清單").Disabled.Should().BeFalse();
            Button(renderer, "排程").Disabled.Should().BeTrue();
            renderer.Elements().Should().Contain(item => item.Text.Contains("目前無法讀取背景工作", StringComparison.Ordinal));
            renderer.Elements().Any(item => Equals(item.Attribute("role"), "alert") && item.Text.Contains("403")).Should().Be(!accountChanged);
        }
        finally
        {
            pending.TrySetCanceled();
            listPending.TrySetCanceled();
            await Task.WhenAll(read, listRead);
        }
    }

    [Fact]
    public async Task Jobs_can_browse_a_second_page_without_changing_the_submitted_filters()
    {
        var firstPage = Enumerable.Range(0, 25).Select(_ => Job(MemoryJobStatus.Completed, MemoryJobType.Reindex)).ToArray();
        var secondPage = Job(MemoryJobStatus.Completed, MemoryJobType.Reindex);
        var reads = new List<(string Page, string Status, string Type)>();
        using var transport = new JobsTransport
        {
            ReadJobs = uri =>
            {
                var query = QueryHelpers.ParseQuery(uri.Query);
                reads.Add((query["page"].ToString(), query["status"].ToString(), query["jobType"].ToString()));
                var second = query["page"] == "2";
                return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>(
                    second ? [secondPage] : firstPage, second ? 2 : 1, 25, 26)));
            }
        };
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        await SetFiltersAsync(renderer, firstPage[0]);
        await RefreshAsync(renderer);
        await SetFiltersAsync(renderer, Job(MemoryJobStatus.Pending, MemoryJobType.Cleanup));

        var elements = renderer.Elements();
        elements.Should().Contain(item => item.Tag == "nav" && Equals(item.Attribute("aria-label"), "工作分頁"));
        await ClickAsync(renderer, "下一頁工作");
        reads.Last().Should().Be(("2", "Completed", "Reindex"));
        JobDetail(renderer).Should().Be(secondPage.Id.ToString("D"));
        renderer.Elements().Where(item => Equals(item.Attribute("class"), "jobs-id-cell"))
            .Select(item => item.Text).Should().Equal(secondPage.Id.ToString("D"));
        AssertPage(renderer, "第 2 頁，共 2 頁");
        Button(renderer, "下一頁工作").Disabled.Should().BeTrue();

        await ClickAsync(renderer, "上一頁工作");
        reads.Last().Should().Be(("1", "Completed", "Reindex"));
        JobDetail(renderer).Should().Be(firstPage[0].Id.ToString("D"));
        Button(renderer, "上一頁工作").Disabled.Should().BeTrue();

        await ClickAsync(renderer, "下一頁工作");
        await RefreshAsync(renderer);
        reads.Last().Should().Be(("1", "Pending", "Cleanup"));
        AssertPage(renderer, "第 1 頁，共 2 頁");
        transport.ReindexRequests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Jobs_keeps_the_confirmed_page_on_failure_and_can_retreat_from_an_empty_last_page(bool wrongPage)
    {
        var firstPage = Enumerable.Range(0, 25).Select(_ => Job(MemoryJobStatus.Completed, MemoryJobType.Reindex)).ToArray();
        var oldPage = Job(MemoryJobStatus.Completed, MemoryJobType.Reindex);
        var rejectNextPage = true;
        using var transport = new JobsTransport
        {
            ReadJobs = uri =>
            {
                var query = QueryHelpers.ParseQuery(uri.Query);
                if (query["page"] != "2")
                {
                    return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>(firstPage, 1, 25, rejectNextPage ? 26 : 25)));
                }

                if (!rejectNextPage)
                {
                    return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([], 2, 25, 25)));
                }

                return Task.FromResult(wrongPage
                    ? JobsTransport.Json(new PagedResult<JobListItemResult>([oldPage], 1, 25, 26))
                    : new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
            }
        };
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();

        await ClickAsync(renderer, "下一頁工作");
        AssertPage(renderer, "第 1 頁，共 2 頁");
        JobDetail(renderer).Should().Be(firstPage[0].Id.ToString("D"));
        renderer.Elements().Should().Contain(item => Equals(item.Attribute("class"), "inline-error"));
        renderer.Elements().Where(item => Equals(item.Attribute("class"), "jobs-id-cell"))
            .Select(item => item.Text).Should().Equal(firstPage.Select(job => job.Id.ToString("D")));

        rejectNextPage = false;
        await ClickAsync(renderer, "重試第 2 頁");
        AssertPage(renderer, "第 2 頁已無工作，共 1 頁");
        renderer.Elements().Should().NotContain(item => Equals(item.Attribute("class"), "job-detail-id") ||
            Equals(item.Attribute("class"), "jobs-id-cell") || Equals(item.Attribute("class"), "inline-error"));
        Button(renderer, "下一頁工作").Disabled.Should().BeTrue();
        await ClickAsync(renderer, "上一頁工作");
        JobDetail(renderer).Should().Be(firstPage[0].Id.ToString("D"));
        renderer.Elements().Should().NotContain(item => item.Tag == "nav" && Equals(item.Attribute("aria-label"), "工作分頁"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Jobs_only_publishes_the_latest_read(bool olderFails, bool olderCompletesFirst)
    {
        using var transport = new JobsTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var olderJob = Job(MemoryJobStatus.Pending, MemoryJobType.Reindex);
        var newerJob = Job(MemoryJobStatus.Completed, MemoryJobType.Cleanup);
        var olderResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedOlder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedNewer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ReadJobs = uri =>
        {
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (query["status"] == "Pending" && query["jobType"] == "Reindex")
            {
                startedOlder.SetResult();
                return olderResponse.Task;
            }

            if (query["status"] == "Completed" && query["jobType"] == "Cleanup")
            {
                startedNewer.SetResult();
                return newerResponse.Task;
            }

            throw new InvalidOperationException("Unexpected test filters.");
        };

        await SetFiltersAsync(renderer, olderJob);
        var olderRead = RefreshAsync(renderer);
        Task newerRead = Task.CompletedTask;
        try
        {
            await startedOlder.Task.WaitAsync(timeout.Token);
            await SetFiltersAsync(renderer, newerJob);
            newerRead = RefreshAsync(renderer);
            await startedNewer.Task.WaitAsync(timeout.Token);
            if (olderCompletesFirst)
            {
                CompleteOlder();
                await olderRead.WaitAsync(timeout.Token);
                renderer.Elements().Single(item => item.Tag == "button" && item.Text.Trim() == "執行重新索引")
                    .Disabled.Should().BeTrue("the current query has not completed");
                AssertNotShown(olderJob);
            }

            newerResponse.SetResult(JobsTransport.Json(new PagedResult<JobListItemResult>([newerJob], 1, 25, 1)));
            await newerRead.WaitAsync(timeout.Token);
            if (!olderCompletesFirst)
            {
                CompleteOlder();
                await olderRead.WaitAsync(timeout.Token);
            }

            AssertNotShown(olderJob);
            var elements = renderer.Elements();
            elements.Should().Contain(item => Equals(item.Attribute("class"), "jobs-id-cell") && item.Text == newerJob.Id.ToString("D"));
            elements.Should().Contain(item => Equals(item.Attribute("class"), "job-detail-id") && item.Text == newerJob.Id.ToString("D"));
            elements.Should().NotContain(item => Equals(item.Attribute("class"), "inline-error"));
            elements.Single(item => item.Tag == "button" && item.Text.Trim() == "執行重新索引").Disabled.Should().BeFalse();
            transport.ReindexRequests.Should().BeEmpty();
        }
        finally
        {
            olderResponse.TrySetCanceled();
            newerResponse.TrySetCanceled();
            await Task.WhenAll(olderRead, newerRead).WaitAsync(timeout.Token);
        }

        void CompleteOlder() => olderResponse.SetResult(olderFails
            ? new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
            : JobsTransport.Json(new PagedResult<JobListItemResult>([olderJob], 1, 25, 1)));

        void AssertNotShown(JobListItemResult job)
            => renderer.Elements().Should().NotContain(item =>
                (Equals(item.Attribute("class"), "jobs-id-cell") || Equals(item.Attribute("class"), "job-detail-id")) &&
                item.Text == job.Id.ToString("D"));
    }

    [Fact]
    public async Task Jobs_delayed_poll_does_not_replace_the_manual_read()
    {
        using var transport = new JobsTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, pollingSeconds: 1);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var polledJob = Job(MemoryJobStatus.Pending, MemoryJobType.Reindex);
        var manualJob = Job(MemoryJobStatus.Completed, MemoryJobType.Cleanup);
        var startedPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedNextPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polledResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextPollResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedSecondPage = false;
        var currentReads = 0;
        transport.ReadJobs = uri =>
        {
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (query["status"] == "Pending" && query["jobType"] == "Reindex")
            {
                if (query["page"] == "1")
                {
                    return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([polledJob], 1, 25, 26)));
                }

                query["page"].ToString().Should().Be("2");
                if (!completedSecondPage)
                {
                    completedSecondPage = true;
                    return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([polledJob], 2, 25, 26)));
                }

                startedPoll.TrySetResult();
                return polledResponse.Task;
            }

            if (query["status"] == "Completed" && query["jobType"] == "Cleanup")
            {
                query["page"].ToString().Should().Be("1");
                if (Interlocked.Increment(ref currentReads) == 1)
                {
                    return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([manualJob], 1, 25, 1)));
                }

                startedNextPoll.TrySetResult();
                return nextPollResponse.Task;
            }

            return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([], 1, 25, 0)));
        };

        try
        {
            await SetFiltersAsync(renderer, polledJob);
            await RefreshAsync(renderer).WaitAsync(timeout.Token);
            await ClickAsync(renderer, "下一頁工作").WaitAsync(timeout.Token);
            await startedPoll.Task.WaitAsync(timeout.Token);
            await SetFiltersAsync(renderer, manualJob);
            await RefreshAsync(renderer).WaitAsync(timeout.Token);
            polledResponse.SetResult(JobsTransport.Json(new PagedResult<JobListItemResult>([polledJob], 2, 25, 26)));
            await startedNextPoll.Task.WaitAsync(timeout.Token);

            var elements = renderer.Elements();
            elements.Single(item => Equals(item.Attribute("class"), "jobs-id-cell")).Text.Should().Be(manualJob.Id.ToString("D"));
            elements.Single(item => Equals(item.Attribute("class"), "job-detail-id")).Text.Should().Be(manualJob.Id.ToString("D"));
            transport.ReindexRequests.Should().BeEmpty();
        }
        finally
        {
            await renderer.RemoveAsync();
            polledResponse.TrySetCanceled();
            nextPollResponse.TrySetCanceled();
        }
    }

    [Fact]
    public async Task Jobs_reindex_refresh_supersedes_an_inflight_read()
    {
        using var transport = new JobsTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<Jobs>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var olderJob = Job(MemoryJobStatus.Completed, MemoryJobType.Reindex);
        var queuedJob = Job(MemoryJobStatus.Pending, MemoryJobType.Reindex);
        var queuedResponse = new TaskCompletionSource<EnqueueReindexResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        transport.ReindexResponse = queuedResponse.Task;
        transport.ReadJobs = _ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                startedRead.SetResult();
                return olderResponse.Task;
            }

            return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>([queuedJob], 1, 25, 1)));
        };

        var button = renderer.Elements().Single(item => item.Tag == "button" && item.Text.Trim() == "執行重新索引");
        var reindex = renderer.DispatchAsync(button, "onclick", new MouseEventArgs());
        Task olderRead = Task.CompletedTask;
        try
        {
            await transport.ReindexStarted.Task.WaitAsync(timeout.Token);
            olderRead = RefreshAsync(renderer);
            await startedRead.Task.WaitAsync(timeout.Token);
            queuedResponse.SetResult(new EnqueueReindexResult(queuedJob.Id, queuedJob.Status));
            await reindex.WaitAsync(timeout.Token);
            olderResponse.SetResult(JobsTransport.Json(new PagedResult<JobListItemResult>([olderJob], 1, 25, 1)));
            await olderRead.WaitAsync(timeout.Token);

            var elements = renderer.Elements();
            elements.Single(item => Equals(item.Attribute("class"), "jobs-id-cell")).Text.Should().Be(queuedJob.Id.ToString("D"));
            elements.Single(item => Equals(item.Attribute("class"), "job-detail-id")).Text.Should().Be(queuedJob.Id.ToString("D"));
            transport.ReindexRequests.Should().ContainSingle();
        }
        finally
        {
            queuedResponse.TrySetCanceled();
            olderResponse.TrySetCanceled();
            await Task.WhenAll(reindex, olderRead).WaitAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task Jobs_retry_does_not_redirect_a_refresh_from_an_earlier_reindex()
    {
        var firstPage = Enumerable.Range(0, 25).Select(_ => Job(MemoryJobStatus.Completed, MemoryJobType.Reindex)).ToArray();
        var secondPage = Job(MemoryJobStatus.Pending, MemoryJobType.Reindex);
        var pages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reindexResponse = new TaskCompletionSource<EnqueueReindexResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPageReads = 0;
        using var transport = new JobsTransport
        {
            ReindexResponse = reindexResponse.Task,
            ReadJobs = uri =>
            {
                var page = QueryHelpers.ParseQuery(uri.Query)["page"].ToString();
                pages.Enqueue(page);
                if (page != "2")
                    return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>(firstPage, 1, 25, 26)));

                // The production client attempts this GET three times before exposing the 503.
                return Interlocked.Increment(ref secondPageReads) switch
                {
                    <= 3 => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)),
                    4 => PauseRetryAsync(),
                    _ => Task.FromResult(SecondPageResponse())
                };
            }
        };
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await renderer.MountAsync<Jobs>();
        await ClickAsync(renderer, "下一頁工作");
        AssertPage(renderer, "第 1 頁，共 2 頁");

        var reindex = ClickAsync(renderer, "執行重新索引");
        Task pending = Task.CompletedTask;
        try
        {
            await transport.ReindexStarted.Task.WaitAsync(timeout.Token);
            pending = ClickAsync(renderer, "重試第 2 頁");
            await retryStarted.Task.WaitAsync(timeout.Token);
            reindexResponse.SetResult(new EnqueueReindexResult(secondPage.Id, secondPage.Status));
            await reindex.WaitAsync(timeout.Token);
            pages.Should().Equal("1", "2", "2", "2", "2", "1");

            retryResponse.SetResult(SecondPageResponse());
            await pending.WaitAsync(timeout.Token);
            AssertPage(renderer, "第 1 頁，共 2 頁");
            JobDetail(renderer).Should().Be(firstPage[0].Id.ToString("D"));

            await ClickAsync(renderer, "重試第 2 頁").WaitAsync(timeout.Token);
            pages.Should().Equal("1", "2", "2", "2", "2", "1", "2");
            AssertPage(renderer, "第 2 頁，共 2 頁");
            JobDetail(renderer).Should().Be(secondPage.Id.ToString("D"));
            transport.ReindexRequests.Should().ContainSingle();
        }
        finally
        {
            reindexResponse.TrySetCanceled();
            retryResponse.TrySetCanceled();
            await Task.WhenAll(reindex, pending).WaitAsync(timeout.Token);
        }

        Task<HttpResponseMessage> PauseRetryAsync()
        {
            retryStarted.TrySetResult();
            return retryResponse.Task;
        }

        HttpResponseMessage SecondPageResponse()
            => JobsTransport.Json(new PagedResult<JobListItemResult>([secondPage], 2, 25, 26));
    }

    [Fact]
    public async Task Jobs_polls_the_confirmed_page_after_a_failed_second_page_without_consuming_the_pending_retry()
    {
        var firstPage = Enumerable.Range(0, 25).Select(_ => Job(MemoryJobStatus.Completed, MemoryJobType.Reindex)).ToArray();
        var attempts = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var afterFailure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePoll = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pageTwoReads = 0;
        using var transport = new JobsTransport
        {
            ReadJobs = uri =>
            {
                var page = QueryHelpers.ParseQuery(uri.Query)["page"].ToString();
                attempts.Enqueue(page);
                if (Volatile.Read(ref pageTwoReads) == 3)
                {
                    afterFailure.TrySetResult(page);
                    return releasePoll.Task;
                }

                if (page == "2")
                {
                    Interlocked.Increment(ref pageTwoReads);
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
                }

                return Task.FromResult(JobsTransport.Json(new PagedResult<JobListItemResult>(firstPage, 1, 25, 26)));
            }
        };
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://context-hub.example.test") };
        using var services = CreateServices(http, pollingSeconds: 1);
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await renderer.MountAsync<Jobs>();
            await ClickAsync(renderer, "下一頁工作").WaitAsync(timeout.Token);
            (await afterFailure.Task.WaitAsync(timeout.Token)).Should().Be("1");
            attempts.SkipWhile(page => page != "2").Should().Equal("2", "2", "2", "1");
            AssertPage(renderer, "第 1 頁，共 2 頁");
            JobDetail(renderer).Should().Be(firstPage[0].Id.ToString("D"));
            Button(renderer, "重試第 2 頁").Disabled.Should().BeTrue("only while the confirmed page is being polled");
            transport.ReindexRequests.Should().BeEmpty();
        }
        finally
        {
            await renderer.RemoveAsync();
            releasePoll.TrySetCanceled();
        }
    }

    private static ServiceProvider CreateServices(HttpClient http, int pollingSeconds = 0, JobsAuthentication? authentication = null)
        => new ServiceCollection()
            .AddLogging()
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http))
            .AddSingleton<AuthenticationStateProvider>(authentication ?? new JobsAuthentication())
            .AddSingleton<IJSRuntime, TagSplitInputFileJavaScript>()
            .AddSingleton<NavigationManager, TestNavigationManager>()
            .AddSingleton(Options.Create(new DashboardOptions()))
            .AddSingleton(Options.Create(new MemoryOptions()))
            .AddSingleton<IInstanceSettingsService, LocalOnlyInstanceSettingsService>()
            .AddSingleton<IDashboardRuntimeSettingsAccessor>(provider =>
                new JobsRuntimeSettings(provider.GetRequiredService<IInstanceSettingsService>(), pollingSeconds))
            .BuildServiceProvider();

    private static JobListItemResult Job(MemoryJobStatus status, MemoryJobType type)
        => new(Guid.NewGuid(), type, status, "{}", string.Empty, DateTimeOffset.UtcNow, null, null);

    private static async Task SetFiltersAsync(WorkItemEditorTestRenderer renderer, JobListItemResult job)
    {
        await renderer.DispatchAsync(renderer.Elements().First(item => item.Tag == "select"),
            "onchange", new ChangeEventArgs { Value = job.Status.ToString() });
        await renderer.DispatchAsync(renderer.Elements().Last(item => item.Tag == "select"),
            "onchange", new ChangeEventArgs { Value = job.JobType.ToString() });
    }

    private static Task RefreshAsync(WorkItemEditorTestRenderer renderer)
        => ClickAsync(renderer, "查詢");

    private static Task ClickAsync(WorkItemEditorTestRenderer renderer, string label)
        => renderer.DispatchAsync(Button(renderer, label), "onclick", new MouseEventArgs());

    private static WorkItemEditorElement Button(WorkItemEditorTestRenderer renderer, string label)
        => renderer.Elements().Single(item => item.Tag == "button" && item.Text.Trim() == label);

    private static string JobDetail(WorkItemEditorTestRenderer renderer)
        => renderer.Elements().Single(item => Equals(item.Attribute("class"), "job-detail-id")).Text;

    private static void AssertPage(WorkItemEditorTestRenderer renderer, string status)
        => renderer.Elements().Where(item => Equals(item.Attribute("role"), "status"))
            .Select(item => item.Text.Trim()).Should().Contain(status);

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/jobs");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }

    private sealed class JobsAuthentication : AuthenticationStateProvider
    {
        private Guid _tenant = Guid.NewGuid();
        private Guid _user = Guid.NewGuid();

        public void SwitchAccount(bool notify = false)
        {
            _tenant = Guid.NewGuid();
            _user = Guid.NewGuid();
            if (notify) NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
        }

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new("contexthub:tenant_id", _tenant.ToString("D")), new("contexthub:user_id", _user.ToString("D"))], "test"))));
    }

    private sealed class JobsRuntimeSettings(IInstanceSettingsService settings, int pollingSeconds) : IDashboardRuntimeSettingsAccessor
    {
        public async Task<InstanceSettingsSnapshot> GetCurrentAsync(CancellationToken cancellationToken)
        {
            var snapshot = await settings.GetSnapshotAsync(cancellationToken);
            return snapshot with { Behavior = snapshot.Behavior with { JobsPollingSeconds = pollingSeconds } };
        }

        public Task RefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class JobsTransport : HttpMessageHandler
    {
        public List<DashboardExportAccount?> ReadAccounts { get; } = [];
        public List<EnqueueReindexRequest> ReindexRequests { get; } = [];
        public TaskCompletionSource ReindexStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<EnqueueReindexResult>? ReindexResponse { get; set; }
        public Func<Uri, Task<HttpResponseMessage>>? ReadJobs { get; set; }
        public Func<string, DashboardExportAccount?, Task<HttpResponseMessage>>? ReadExactJob { get; set; }
        public Func<string, DashboardExportAccount?, Task<HttpResponseMessage>>? MutationResponse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
            if (request.Method == HttpMethod.Post && MutationResponse is { } mutate)
                return await mutate(request.RequestUri!.AbsolutePath, account).WaitAsync(cancellationToken);

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/jobs/reindex")
            {
                ReindexRequests.Add((await request.Content!.ReadFromJsonAsync<EnqueueReindexRequest>(cancellationToken))!);
                ReindexStarted.TrySetResult();
                var result = ReindexResponse is null
                    ? new EnqueueReindexResult(Guid.NewGuid(), MemoryJobStatus.Pending)
                    : await ReindexResponse.WaitAsync(cancellationToken);
                return Json(result);
            }

            ReadAccounts.Add(account);
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.StartsWith("/api/jobs/", StringComparison.Ordinal) &&
                ReadExactJob is { } readExactJob)
                return await readExactJob(request.RequestUri.AbsolutePath, account).WaitAsync(cancellationToken);

            return request.RequestUri!.AbsolutePath switch
            {
                "/api/maintenance/status" => Json(new MaintenanceStatusResult(
                    MaintenancePhase.Inactive, false, string.Empty, string.Empty, null, null, null, null, string.Empty, 15, 0, [])),
                "/api/maintenance/runs" => Json(Array.Empty<MaintenanceRunResult>()),
                "/api/jobs" => ReadJobs is null
                    ? Json(new PagedResult<JobListItemResult>([], 1, 25, 0))
                    : await ReadJobs(request.RequestUri).WaitAsync(cancellationToken),
                _ => throw new InvalidOperationException($"Unexpected test request: {request.RequestUri.AbsolutePath}")
            };
        }

        public static HttpResponseMessage Json<T>(T value) => new() { Content = JsonContent.Create(value) };
    }
}
