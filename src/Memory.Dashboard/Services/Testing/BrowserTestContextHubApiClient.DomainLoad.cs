using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private static readonly DateTimeOffset DomainLoadDate = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset DiagnosticConnectivityNow = DateTimeOffset.UtcNow;
    private int _connectivityFilteredReads;
    private int _projectWorkspaceHierarchyReads;
    private int _activeProjectListFailureAttempts;
    private int _topologyLastHierarchyReads;
    private int _topologyRootHierarchyReads;

    private static string DomainLoadName(string kind, int index) => $"LOAD-{kind}-{index:000} {InventoryLongValue}";

    private int _retentionPreviewAttempts;
    private int _retentionReadFailures;
    private MaintenanceRunResult? _retentionReadback;
    private static readonly JsonSerializerOptions RetentionFixtureJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private bool IsRetentionReadbackFixture() => IsDomainLoad("retention") && IsFixtureEnabled("retentionReadbackFixture");

    private Task<IReadOnlyList<MaintenanceRunResult>> ReadRetentionFixtureHistoryAsync()
    {
        if (Interlocked.Exchange(ref _retentionReadFailures, 0) == 1)
            return Task.FromException<IReadOnlyList<MaintenanceRunResult>>(RetentionFixtureUnavailable());

        return Task.FromResult<IReadOnlyList<MaintenanceRunResult>>(_retentionReadback is { } readback ? [readback] : []);
    }

    private Task<MemoryDataRetentionRunResult> RunRetentionFixtureAsync(MemoryDataRetentionRunRequest request)
    {
        if (request.Mode is not (MemoryDataRetentionRunMode.Classify or MemoryDataRetentionRunMode.PreviewDelete))
            return Task.FromException<MemoryDataRetentionRunResult>(new InvalidOperationException("Unexpected retention fixture mode."));

        var preview = request.Mode == MemoryDataRetentionRunMode.PreviewDelete;
        var namedDates = IsFixtureEnabled("retentionNamedDates");
        if (namedDates && preview)
            return Task.FromException<MemoryDataRetentionRunResult>(new InvalidOperationException("The named-date fixture allows classification only."));

        if (preview && Interlocked.Increment(ref _retentionPreviewAttempts) == 1)
            return Task.FromException<MemoryDataRetentionRunResult>(RetentionFixtureUnavailable());

        var completed = preview ? DomainLoadDate : DomainLoadDate.AddMinutes(-2);
        var result = BuildRetentionResult(request.Mode, request.PreviewLimit) with
        {
            RunId = InventoryLoadId("789e1000", preview ? 2 : 1),
            StartedAtUtc = completed.AddSeconds(-1),
            CompletedAtUtc = completed
        };
        if (namedDates)
        {
            var lastCandidateId = InventoryLoadId("789e0000", InventoryLoadCount);
            result = result with
            {
                ReviewCandidates = result.ReviewCandidates.Select(candidate => candidate.MemoryId == lastCandidateId
                    ? candidate with { UpdatedAtUtc = DomainLoadDate.AddMinutes(-5).AddSeconds(13) }
                    : candidate).ToArray()
            };
        }
        result = result with { ResultJson = JsonSerializer.Serialize(result with { ResultJson = string.Empty }, RetentionFixtureJson) };
        _retentionReadback = new MaintenanceRunResult(result.RunId, MaintenanceRunType.MemoryDataRetention,
            MaintenanceRunStatus.Completed, result.StartedAtUtc, result.CompletedAtUtc, "browser-test", "{}", result.ResultJson, string.Empty);
        if (preview) Interlocked.Exchange(ref _retentionReadFailures, 1);
        return Task.FromResult(result);
    }

    private static HttpRequestException RetentionFixtureUnavailable() => new(null, null, System.Net.HttpStatusCode.ServiceUnavailable);

    private int _accountTokenRecoveryReads;
    private int _skillRegistryRecoveryReads;
    private int _accountTokenEditAttempts;
    private int _accountTokenEditReadbackFailures;
    private ApiTokenResult? _editedAccountToken;
    private int _securityGrantAttempts;
    private int _securityGrantReadbackFailures;
    private TenantProjectGrantResult? _savedSecurityGrant;
    private TenantUserResult? _createdSecurityUser;
    private ApiTokenResult? _createdSecurityToken;
    private int _securityTokenReadbackFailures;

    private bool IsDomainLoad(string domain) => IsFixtureEnabled("domainLoad", domain);

    private bool IsProjectDomainLoad() => IsDomainLoad("projects") ||
        (_environment.IsEnvironment("Testing") && QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
            .TryGetValue("projectId", out var value) && ProjectDomainLoad.Any(item =>
                ProjectContext.Matches(item.Information.ProjectId, value.ToString())));

    private static IEnumerable<T> DomainRows<T>(Func<int, T> build) => Enumerable.Range(1, InventoryLoadCount).Select(build);

    private static ProjectInformationResult ProjectLoadItem(int index)
        => new(InventoryLoadId("78910000", index), $"project-load-{index:000}",
            DomainLoadName("PROJECT", index), $"LOAD-PROJECT-DETAIL-{index:000} {InventoryLongValue}", DomainLoadDate);

    private static IReadOnlyList<ProjectInformationListItem> ProjectDomainLoad { get; } = DomainRows(index =>
        new ProjectInformationListItem(ProjectLoadItem(index), index)).ToArray();

    private IReadOnlyList<ProjectInformationListItem> ReadProjectDomainFixture(bool includeInactive)
    {
        if (!IsDomainLoad("projects") || !QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("projectLifecycleNamedDate", out var date) ||
            !DateOnly.TryParseExact(date.ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
            day.DayNumber > DateOnly.MaxValue.DayNumber - 7)
            return ProjectDomainLoad;

        var archivedAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(0, 5, 13)), TimeSpan.Zero);
        if (!includeInactive)
            return ProjectDomainLoad.Skip(1).ToArray();
        var archived = ProjectLoadItem(1) with
        {
            UpdatedAt = archivedAt,
            ArchivedAt = archivedAt,
            SafeDeleteEligibleAt = archivedAt.AddDays(7)
        };
        return [new ProjectInformationListItem(archived, 1), .. ProjectDomainLoad.Skip(1)];
    }

    private static IReadOnlyList<DiscussionThreadResult> DiscussionDomainLoad { get; } = DomainRows(index => new DiscussionThreadResult(
        InventoryLoadId("78920000", index), "dashboard-test", DomainLoadName("DISCUSSION", index),
        index % 2 == 0 ? "Open" : "Closed", ["dashboard-test", "Vital_AirMeet", "Vital_AirMeet_BackEnd"], 0,
        DomainLoadDate.AddMinutes(-index), DomainLoadDate.AddMinutes(-index))).ToArray();

    private DiscussionThreadResult ProjectDiscussionFixtureDates(DiscussionThreadResult thread)
        => IsFixtureEnabled("discussionNamedDates") && thread.Id == InventoryLoadId("78920000", 1)
            ? thread with
            {
                CreatedAt = DomainLoadDate.AddMinutes(-3).AddSeconds(17),
                UpdatedAt = DomainLoadDate.AddMinutes(2).AddSeconds(23)
            }
            : thread;

    private readonly List<DiscussionMessageResult> _discussionReplies = [];
    private int _discussionReplyAttempts;
    private int _discussionDetailFailures;
    private int _discussionReceiptMismatchReads;
    private int _discussionInitialDetailAttempts;
    private int _discussionLastBatchAttempts;
    private static readonly Guid DiscussionRecoveryThread = InventoryLoadId("78920000", 500);

    private bool IsDiscussionRecoveryFixture() => IsDomainLoad("discussions") && IsFixtureEnabled("discussionRecovery");

    public Task<DiscussionMessageResult> CreateDiscussionMessageAsync(DiscussionMessageCreateRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => IsDiscussionRecoveryFixture() ? CreateDiscussionMessageAsync(request, cancellationToken) : throw new NotSupportedException();

    private Task<DiscussionMessageResult> WriteDiscussionRecoveryAsync(DiscussionMessageCreateRequest request)
    {
        if (request.ThreadId != DiscussionRecoveryThread)
            throw new InvalidOperationException("Unexpected discussion recovery thread.");

        var attempt = Interlocked.Increment(ref _discussionReplyAttempts);
        var message = new DiscussionMessageResult(InventoryLoadId("78921000", attempt), request.SenderProjectId,
            request.Content.Trim(), DomainLoadDate.AddMinutes(attempt));
        _discussionReplies.Add(message);
        Interlocked.Exchange(ref _discussionDetailFailures, 1);
        return attempt == 2
            ? Task.FromException<DiscussionMessageResult>(DiscussionFixtureUnavailable())
            : Task.FromResult(message);
    }

    private static HttpRequestException DiscussionFixtureUnavailable()
        => new("Synthetic discussion read unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);

    public Task<IReadOnlyList<DiscussionThreadResult>> GetDiscussionThreadsAsync(DiscussionThreadListRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => IsDomainLoad("discussions") ? GetDiscussionThreadsAsync(request, cancellationToken) : throw new NotSupportedException();

    public Task<DiscussionThreadDetailResult?> GetDiscussionThreadAsync(Guid threadId, string readerProjectId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => IsDomainLoad("discussions") ? GetDiscussionThreadAsync(threadId, readerProjectId, cancellationToken) : throw new NotSupportedException();

    private int _secretRightsRecoveryReads;

    private static IReadOnlyList<SecretSummary> ReadSecretLoad(string projectId, bool hasRevokedFixture = false) => DomainRows(index => new SecretSummary(
        InventoryLoadId("78930000", index), projectId, DomainLoadName("SECRET", index),
        SecretKind.ApiToken, hasRevokedFixture && index == 500 ? SecretState.Revoked : SecretState.Active, 1, 1,
        DomainLoadDate.AddMinutes(-index))).ToArray();

    private static TenantResult UnavailableSecurityTenant => DemoTenant() with
    {
        Id = Guid.Parse("72000000-0000-0000-0000-000000000002"),
        Slug = "unavailable-security-tenant",
        DisplayName = "Unavailable test tenant"
    };

    private static IReadOnlyList<TenantUserResult> ReadUserLoad(Guid tenantId) => DomainRows(index => DemoUser(tenantId) with
    {
        Id = index == 1 ? DemoUser(tenantId).Id : InventoryLoadId("78940000", index),
        Username = index == 1 ? "admin" : $"user-load-{index:000}",
        DisplayName = DomainLoadName("USER", index)
    }).ToArray();

    private static IReadOnlyList<ApiTokenResult> ReadTokenLoad(Guid tenantId) => DomainRows(index => new ApiTokenResult(
        InventoryLoadId("78950000", index), tenantId, DemoUser(tenantId).Id, DomainLoadName("TOKEN", index),
        InventoryLongValue, $"test-{index:000}", "FA00", ["memory:read"], [InventoryLoadProject], null, null,
        index >= 499 ? DomainLoadDate : null,
        index == 500 ? "2001:0db8:0123:4567:89ab:cdef:1234:5678" : string.Empty,
        string.Empty, DomainLoadDate.AddMinutes(-index), DomainLoadDate.AddMinutes(-index))).ToArray();

    private int _revokedTokenFilterReads;

    private IReadOnlyList<ApiTokenResult> ReadRevokedTokenFilter(Guid tenantId, bool includeRevoked, bool deny)
    {
        var tokens = ReadTokenLoad(tenantId);
        if (!includeRevoked)
            return tokens.Skip(1).Where((_, index) => _revokedTokenFilterReads < 2 || index != 50).ToArray();

        if (Interlocked.Increment(ref _revokedTokenFilterReads) == 1)
            throw new HttpRequestException("Synthetic token filter failure.", null,
                deny ? HttpStatusCode.Forbidden : HttpStatusCode.ServiceUnavailable);

        return tokens.Select((token, index) => index is 0 or 51 ? token with { RevokedAt = DomainLoadDate } : token).ToArray();
    }

    private Guid? _dismissedDomainLoadId;

    private T RecordDomainDismissal<T>(string domain, Guid id, T result)
    {
        if (IsDomainLoad(domain)) _dismissedDomainLoadId = id;
        return result;
    }

    private int _governanceAnalysisAttempts;
    private int _governanceReceiptReadFailures;
    private readonly Dictionary<Guid, GovernanceFindingResult> _governanceDecisions = [];

    private static GovernanceFindingResult FindingLoadItem(string projectId, int index)
        => new(InventoryLoadId("78960000", index), projectId, null, null, null, GovernanceFindingType.ReindexRequired,
            index % 2 == 0 ? GovernanceFindingStatus.Open : GovernanceFindingStatus.Dismissed,
            DomainLoadName("FINDING", index), InventoryLongValue, "{}", "test", DomainLoadDate, DomainLoadDate.AddMinutes(-index));

    private IReadOnlyList<GovernanceFindingResult> ReadFindingLoad(GovernanceFindingListRequest request)
        => DomainRows(index => FindingLoadItem(request.ProjectId, index))
            .Select(FixtureFindingDates)
            .Select(FixtureFindingTypeLabel)
            .Select(row => _governanceDecisions.GetValueOrDefault(row.Id, row))
            .Select(row => row.Id == _dismissedDomainLoadId ? row with { Status = GovernanceFindingStatus.Dismissed, UpdatedAt = DomainLoadDate } : row)
            .OrderByDescending(row => row.UpdatedAt)
            .Where(row => (request.Type is null || row.Type == request.Type) &&
                (request.Status is null || row.Status == request.Status))
            .Skip(request.Offset).Take(request.Limit).ToArray();

    private GovernanceFindingResult FixtureFindingDates(GovernanceFindingResult row)
        => row.Id == InventoryLoadId("78960000", 2) && IsFixtureEnabled("governanceNamedDates")
            ? row with { CreatedAt = DomainLoadDate.AddMinutes(-2), UpdatedAt = DomainLoadDate.AddMinutes(3) }
            : row;

    private GovernanceFindingResult FixtureFindingTypeLabel(GovernanceFindingResult row)
        => row.Id == InventoryLoadId("78960000", 2) && IsFixtureEnabled("governanceFindingTypeLabels")
            ? row with
            {
                Type = GovernanceFindingType.ReplacementChainCandidate,
                DetailsJson = """{"fixtureMachineType":"ReplacementChainCandidate"}"""
            }
            : row;

    private bool IsGovernanceAnalysisFixture() => IsDomainLoad("governance") && IsFixtureEnabled("governanceAnalysisFixture");
    private int _governanceLastPageAttempts;

    private HttpRequestException? GovernancePageFixtureFailure(GovernanceFindingListRequest request)
    {
        if (request.Offset != 400 || !IsDomainLoad("governance") || !IsFixtureEnabled("governancePageRecovery"))
            return null;

        return Interlocked.Increment(ref _governanceLastPageAttempts) switch
        {
            1 => GovernanceFixtureUnavailable(),
            3 => new HttpRequestException("SYNTHETIC-GOVERNANCE-DENIAL", null, System.Net.HttpStatusCode.Forbidden),
            _ => null
        };
    }

    private Task<GovernanceAnalyzeResult> AnalyzeGovernanceFixtureAsync(GovernanceAnalyzeRequest request)
    {
        if (Interlocked.Increment(ref _governanceAnalysisAttempts) == 1)
            return Task.FromException<GovernanceAnalyzeResult>(GovernanceFixtureUnavailable());

        Interlocked.Exchange(ref _governanceReceiptReadFailures, 1);
        return Task.FromResult(new GovernanceAnalyzeResult(request.ProjectId, 250, 7, DomainLoadDate));
    }

    private Task<GovernanceFindingResult> AcceptGovernanceFixtureAsync(Guid id)
    {
        var last = FindingLoadItem(ProjectContext.DefaultProjectId, 500);
        var previous = FindingLoadItem(ProjectContext.DefaultProjectId, 498);
        if (id == previous.Id)
        {
            _governanceDecisions[id] = previous with { Status = GovernanceFindingStatus.Accepted, UpdatedAt = previous.UpdatedAt.AddSeconds(1) };
            return Task.FromException<GovernanceFindingResult>(GovernanceFixtureUnavailable());
        }

        if (id != last.Id)
            return Task.FromException<GovernanceFindingResult>(new InvalidOperationException("Unexpected governance fixture identifier."));

        var accepted = last with { Status = GovernanceFindingStatus.Accepted, UpdatedAt = DomainLoadDate.AddMinutes(1) };
        _governanceDecisions[id] = accepted;
        Interlocked.Exchange(ref _governanceReceiptReadFailures, 1);
        return Task.FromResult(accepted);
    }

    private static HttpRequestException GovernanceFixtureUnavailable() => new(null, null, System.Net.HttpStatusCode.ServiceUnavailable);

    private int _inboxReceiptReadFailures;
    private int _inboxUnconfirmedAttempts;
    private int _inboxLastPageAttempts;
    private readonly Dictionary<Guid, SuggestedActionResult> _inboxDecisions = [];

    private static SuggestedActionResult ActionLoadItem(string projectId, int index)
        => new(
            InventoryLoadId("78970000", index), projectId, SuggestedActionType.ReindexProject,
            index % 2 == 0 ? SuggestedActionStatus.Pending : SuggestedActionStatus.Executed,
            DomainLoadName("SUGGESTION", index), InventoryLongValue, "{}", string.Empty, DomainLoadDate,
            DomainLoadDate.AddMinutes(-index), null);

    private IReadOnlyList<SuggestedActionResult> ReadActionLoad(SuggestedActionListRequest request)
    {
        var namedDates = IsFixtureEnabled("inboxNamedDates");
        return DomainRows(index => namedDates && index == 1
                ? ActionLoadItem(request.ProjectId, index) with
                {
                    CreatedAt = DomainLoadDate.AddMinutes(-5),
                    UpdatedAt = DomainLoadDate.AddMinutes(4),
                    ExecutedAt = DomainLoadDate.AddMinutes(3)
                }
                : ActionLoadItem(request.ProjectId, index))
            .Select(row => _inboxDecisions.GetValueOrDefault(row.Id, row))
            .Select(row => row.Id == _dismissedDomainLoadId ? row with { Status = SuggestedActionStatus.Dismissed, UpdatedAt = DomainLoadDate } : row)
            .OrderByDescending(row => row.UpdatedAt)
            .Where(row => (request.Type is null || row.Type == request.Type) &&
                (request.Status is null || row.Status == request.Status))
            .Skip(request.Offset).Take(request.Limit).ToArray();
    }

    private bool IsInboxDecisionFixture() => IsDomainLoad("inbox") && IsFixtureEnabled("inboxDecisionFixture");

    private HttpRequestException? InboxPageFixtureFailure(SuggestedActionListRequest request)
    {
        if (request.Offset != 400 || !IsDomainLoad("inbox") || !IsFixtureEnabled("inboxPageRecovery"))
            return null;

        return Interlocked.Increment(ref _inboxLastPageAttempts) switch
        {
            1 => InboxFixtureUnavailable(),
            4 => new HttpRequestException("SYNTHETIC-INBOX-DENIAL", null, System.Net.HttpStatusCode.Forbidden),
            _ => null
        };
    }

    private Task<SuggestedActionMutationResult> AcceptInboxDecisionFixtureAsync(Guid id)
    {
        var final = ActionLoadItem(ProjectContext.DefaultProjectId, 500);
        var previous = ActionLoadItem(ProjectContext.DefaultProjectId, 498);
        var accepted = ActionLoadItem(ProjectContext.DefaultProjectId, 496);
        if (id == accepted.Id)
        {
            _inboxDecisions[id] = accepted with { Status = SuggestedActionStatus.Accepted, UpdatedAt = accepted.UpdatedAt.AddSeconds(1) };
            return Task.FromException<SuggestedActionMutationResult>(InboxFixtureUnavailable());
        }

        if (id != final.Id && id != previous.Id)
            return Task.FromException<SuggestedActionMutationResult>(new InvalidOperationException("Unexpected recommendation fixture identifier."));

        if (id == previous.Id && Interlocked.Increment(ref _inboxUnconfirmedAttempts) == 1)
            return Task.FromException<SuggestedActionMutationResult>(InboxFixtureUnavailable());

        var action = (id == final.Id ? final : previous) with
        {
            Status = SuggestedActionStatus.Executed,
            UpdatedAt = DomainLoadDate.AddMinutes(1),
            ExecutedAt = DomainLoadDate.AddMinutes(1)
        };
        _inboxDecisions[id] = action;
        if (id == final.Id) Interlocked.Exchange(ref _inboxReceiptReadFailures, 1);
        return Task.FromResult(new SuggestedActionMutationResult(action, InventoryLoadId("78971000", id == final.Id ? 500 : 498)));
    }

    private static HttpRequestException InboxFixtureUnavailable() => new(null, null, System.Net.HttpStatusCode.ServiceUnavailable);

    private readonly Dictionary<Guid, ChatGptProposalResult> _proposalRecoveryDecisions = [];
    private int _proposalReadFailures;
    private int _proposalListFailures;
    private int _proposalLastPageAttempts;
    private int _proposalRejectedFilterAttempts;
    private int _proposalAppliedFilterAttempts;

    private bool IsProposalRecoveryFixture() => IsDomainLoad("proposals") && IsFixtureEnabled("proposalRecovery");

    private Task<IReadOnlyList<ChatGptProposalResult>> ReadProposalRecovery(ChatGptProposalListRequest request)
    {
        if (IsFixtureEnabled("proposalPageRecovery") && !request.ProposalId.HasValue &&
            (request.Offset == 400 && Interlocked.Increment(ref _proposalLastPageAttempts) == 1 ||
             request.Offset == 0 && request.Status == ChatGptProposalStatus.Rejected &&
                Interlocked.Increment(ref _proposalRejectedFilterAttempts) == 1 ||
             request.Offset == 0 && request.Status == ChatGptProposalStatus.Applied &&
                Interlocked.Increment(ref _proposalAppliedFilterAttempts) == 1))
            return Task.FromException<IReadOnlyList<ChatGptProposalResult>>(ProposalFixtureUnavailable());

        var failures = request.ProposalId.HasValue
            ? Interlocked.Exchange(ref _proposalReadFailures, 0)
            : Interlocked.Exchange(ref _proposalListFailures, 0);
        return failures != 0
            ? Task.FromException<IReadOnlyList<ChatGptProposalResult>>(ProposalFixtureUnavailable())
            : Task.FromResult(ReadProposalLoad(request));
    }

    private Task<ChatGptProposalResult> DecideProposalRecovery(Guid id, bool approve)
    {
        if (_proposalRecoveryDecisions.ContainsKey(id))
            throw new InvalidOperationException("The synthetic decision was sent more than once.");
        var original = ReadProposalLoad(new ChatGptProposalListRequest(Limit: 1) { ProposalId = id }).Single();
        var result = original with
        {
            Status = approve ? ChatGptProposalStatus.Applied : ChatGptProposalStatus.Rejected,
            AppliedResourceId = approve ? InventoryLoadId("78981000", 1) : null,
            UpdatedAt = DomainLoadDate.AddMinutes(1)
        };
        _proposalRecoveryDecisions.Add(id, result);
        Interlocked.Exchange(ref _proposalListFailures, 1);
        if (approve) return Task.FromResult(result);
        Interlocked.Exchange(ref _proposalReadFailures, 1);
        return Task.FromException<ChatGptProposalResult>(ProposalFixtureUnavailable());
    }

    private static HttpRequestException ProposalFixtureUnavailable()
        => new("Synthetic proposal readback failure", null, System.Net.HttpStatusCode.ServiceUnavailable);

    private IReadOnlyList<ChatGptProposalResult> ReadProposalLoad(ChatGptProposalListRequest request)
        => DomainRows(index => new ChatGptProposalResult(
            InventoryLoadId("78980000", index), "memory_upsert", index % 2 == 0 ? ChatGptProposalStatus.Pending : ChatGptProposalStatus.Rejected,
            InventoryLoadProject, InventoryLoadProject, DomainLoadName("PROPOSAL", index), InventoryLongValue, "{}",
            "load-test-user", "load@example.test", "Test User", null, string.Empty, DomainLoadDate, DomainLoadDate.AddMinutes(-index)))
            .Select(row => _proposalRecoveryDecisions.TryGetValue(row.Id, out var decided) ? decided
                : row.Id == _dismissedDomainLoadId ? row with { Status = ChatGptProposalStatus.Rejected, UpdatedAt = DomainLoadDate } : row)
            .OrderByDescending(row => row.UpdatedAt)
            .Where(row => (!request.ProposalId.HasValue || request.ProposalId == row.Id) &&
                (request.ProjectId is null || ProjectContext.Matches(row.ProjectId, request.ProjectId)) &&
                (request.Status is null || row.Status == request.Status))
            .Skip(request.Offset).Take(request.Limit).ToArray();

    private static IReadOnlyList<EvaluationSuiteResult> ReadSuiteLoad(string projectId) => DomainRows(index => new EvaluationSuiteResult(
        InventoryLoadId("78990000", index), projectId, DomainLoadName("SUITE", index), InventoryLongValue,
        DomainLoadDate, DomainLoadDate.AddMinutes(-index), [])).ToArray();

    private readonly TaskCompletionSource _evaluationRunRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _evaluationRunAttempts;
    private int _evaluationCatalogAttempts;

    private bool IsEvaluationRunFixture() => IsDomainLoad("evaluation") && IsFixtureEnabled("evaluationRunFixture");
    private bool IsEvaluationCatalogFixture() => IsDomainLoad("evaluation") && IsFixtureEnabled("evaluationCatalogRecovery");

    private HttpRequestException? EvaluationCatalogFailure()
        => IsEvaluationCatalogFixture()
            ? Interlocked.Increment(ref _evaluationCatalogAttempts) switch
            {
                2 => new HttpRequestException(null, null, System.Net.HttpStatusCode.ServiceUnavailable),
                3 => new HttpRequestException("SYNTHETIC-EVALUATION-DENIAL", null, System.Net.HttpStatusCode.Forbidden),
                _ => null
            }
            : null;

    private IReadOnlyList<EvaluationSuiteResult> ReadSuiteFixture(string projectId)
    {
        var suites = ReadSuiteLoad(projectId);
        if (!IsEvaluationRunFixture()) return suites;

        if (Volatile.Read(ref _evaluationRunAttempts) == 1)
            _evaluationRunRefresh.TrySetResult();

        return suites.Select(suite => suite.Id == InventoryLoadId("78990000", InventoryLoadCount)
            ? suite with { Cases = [EvaluationFixtureCase(projectId)] }
            : suite).ToArray();
    }

    private static EvaluationCaseResult EvaluationFixtureCase(string projectId)
        => new(InventoryLoadId("78992000", InventoryLoadCount), InventoryLoadId("78990000", InventoryLoadCount), projectId,
            "合成案例 / Synthetic case", "合成查詢 / Synthetic query", [], ["fixture-key"], DomainLoadDate, DomainLoadDate);

    private async Task<EvaluationRunResult> RunEvaluationFixtureAsync(EvaluationRunRequest request, CancellationToken cancellationToken)
    {
        if (request.SuiteId != InventoryLoadId("78990000", InventoryLoadCount))
            throw new InvalidOperationException("The evaluation fixture only runs its final suite.");

        var attempt = Interlocked.Increment(ref _evaluationRunAttempts);
        if (attempt == 1 && !IsEvaluationCatalogFixture() && !IsFixtureEnabled("evaluationProfileFixture"))
            await _evaluationRunRefresh.Task.WaitAsync(TimeSpan.FromSeconds(12), cancellationToken);
        if (attempt == 2)
            throw new HttpRequestException(null, null, System.Net.HttpStatusCode.ServiceUnavailable);

        var id = InventoryLoadId("78991000", attempt);
        var evaluationCase = EvaluationFixtureCase(ProjectContext.DefaultProjectId);
        var item = new EvaluationRunItemResult(Guid.NewGuid(), id, evaluationCase.Id, evaluationCase.Query,
            $"{evaluationCase.ScenarioLabel} · EVAL-RESULT-{attempt} {InventoryLongValue}", [], evaluationCase.ExpectedExternalKeys, [], ["fixture-key"], true, 1m, 1m, 12.5d, DomainLoadDate);
        return new EvaluationRunResult(id, request.SuiteId, ProjectContext.DefaultProjectId, EvaluationRunStatus.Completed,
            request.EmbeddingProfile ?? "compact", request.QueryMode, request.UseSummaryLayer, request.TopK, 1m, 1m, 1m, 12.5d, string.Empty,
            DomainLoadDate, DomainLoadDate, DomainLoadDate, [item]);
    }

    private static readonly PortableSkillBundle SkillExportRecoveryBundle =
        new([new("SKILL.md", Convert.ToBase64String("Synthetic export recovery fixture"u8))]);
    private static readonly string SkillExportRecoveryHash = PortableSkillBundleValidator.ComputeContentHash(SkillExportRecoveryBundle);
    private int _skillExportRecoveryAttempts;
    private int _skillCatalogStateReads;
    private int _skillCatalogIndexReads;
    private int _skillCatalogAuditReads;
    private int _skillBindingRecoveryAttempts;
    private int _skillObservationReadbackFailures;
    private SkillBindingResult? _savedSkillBinding;
    private SkillSourceObservationResult? _savedSkillObservation;

    private static Guid SkillCommandRecoveryId => InventoryLoadId("789a0000", InventoryLoadCount);

    private static IReadOnlyList<SkillSummaryResult> ReadSkillLoad(bool exportRecovery) => DomainRows(index =>
    {
        var id = InventoryLoadId("789a0000", index);
        var versionId = InventoryLoadId("789b0000", index);
        return BrowserSkill with
        {
            Id = id,
            StableKey = $"skill-load-{index:000}",
            Name = DomainLoadName("SKILL", index),
            DefaultVersionId = versionId,
            Versions = [BrowserSkill.Versions[0] with
            {
                Id = versionId,
                SkillId = id,
                ContentHash = exportRecovery && index == InventoryLoadCount ? SkillExportRecoveryHash : BrowserSkill.Versions[0].ContentHash
            }]
        };
    }).ToArray();

    private int _executionAuditReads;
    private static readonly Guid ExecutionAuditRecoveryId = InventoryLoadId("789c0000", 25);

    private static IReadOnlyList<AgentExecutionResult> ReadExecutionLoad(string projectId, bool includeActiveLease = false) => DomainRows(index =>
    {
        var id = InventoryLoadId("789c0000", index);
        var repository = DomainLoadName("EXECUTION", index);
        var item = BrowserExecution with
        {
            Id = id,
            ProjectId = projectId,
            RepositoryId = repository,
            Package = BrowserExecution.Package with { ExecutionId = id, ProjectId = projectId, RepositoryId = repository },
            UpdatedAt = DomainLoadDate.AddMinutes(-index)
        };
        return includeActiveLease && index == 1
            ? item with { Status = AgentExecutionStatus.Running, LeaseExpiresAt = DomainLoadDate.AddMinutes(15), CompletedAt = null, Events = [] }
            : item;
    }).ToArray();

    private UserPreferenceResult? _preferenceReadback;
    private int _preferenceSaveAttempts;
    private int _preferenceArchiveAttempts;
    private int _preferenceReadFailures;
    private int _preferenceCatalogReads;

    private bool IsPreferenceRecoveryFixture() =>
        IsDomainLoad("preferences") && IsFixtureEnabled("preferenceRecovery");

    private static HttpRequestException PreferenceUnavailable() =>
        new("Synthetic preference failure", null, System.Net.HttpStatusCode.ServiceUnavailable);

    private Task<IReadOnlyList<UserPreferenceResult>> ReadPreferenceCatalogAsync(UserPreferenceKind? kind, int limit)
        => Interlocked.Increment(ref _preferenceCatalogReads) switch
        {
            1 or 3 => Task.FromException<IReadOnlyList<UserPreferenceResult>>(PreferenceUnavailable()),
            2 => Task.FromResult<IReadOnlyList<UserPreferenceResult>>([]),
            5 => Task.FromException<IReadOnlyList<UserPreferenceResult>>(new HttpRequestException(null, null, System.Net.HttpStatusCode.Forbidden)),
            _ => Task.FromResult<IReadOnlyList<UserPreferenceResult>>(kind is null or UserPreferenceKind.CommunicationStyle
                ? PreferenceDomainLoad.Take(limit).Select(item => item with { Kind = UserPreferenceKind.CommunicationStyle }).ToArray()
                : [])
        };

    private static IReadOnlyList<UserPreferenceResult> PreferenceDomainLoad { get; } = DomainRows(index => new UserPreferenceResult(
        InventoryLoadId("789d0000", index), $"preference-load-{index:000}",
        Enum.GetValues<UserPreferenceKind>()[(index - 1) % Enum.GetValues<UserPreferenceKind>().Length],
        DomainLoadName("PREFERENCE", index), InventoryLongValue, "Synthetic only", ["test"], .8m, .9m, MemoryStatus.Active,
        DomainLoadDate, DomainLoadDate.AddMinutes(-index))).ToArray();
}
