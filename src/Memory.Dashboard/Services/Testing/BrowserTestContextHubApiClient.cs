using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient : IContextHubApiClient, IDashboardFileDownloadClient
{
    private readonly DashboardBrowserTestProfileAccessor _profileAccessor;
    private readonly NavigationManager _navigation;
    private readonly IWebHostEnvironment _environment;
    private ProjectInformationResult? _projectInformation;
    private int _personalMfaStatusReads;
    private int _memoryQueryFailureFixtureReads;
    private int _memoryDetailFailureFixtureReads;
    private int _memoryInventoryPageFailureReads;
    private int _performanceFailureFixtureReads;
    private int _performanceScopeFixtureReads;
    private int _conversationAdjudicationPreviewReads;
    private int _conversationAdjudicationLookupReads;
    private ConversationAdjudicationRequest? _conversationAdjudicationRequest;
    private DashboardExportAccount? _conversationAdjudicationAccount;
    private bool _conversationAdjudicationDuplicate;
    private int _overviewRecoveryReads;
    private int _runtimeRecoveryReads;
    private int _monitoringRecoveryReads;
    private int _operationsRecoveryReads;
    private DashboardExportAccount? _personalTotpFixtureAccount;
    private Guid? _personalTotpFixtureFactorId;
    private bool _personalTotpFixtureActive;
    private DashboardExportAccount? _personalWebAuthnFixtureAccount;
    private Guid? _personalWebAuthnFixtureCeremonyId;
    private string? _personalWebAuthnFixtureChallenge;
    private bool _personalWebAuthnFixtureActive;
    private string? _personalWebAuthnFixtureCredentialId;
    private Guid? _personalRecoveryRotationFixtureCeremonyId;
    private string? _personalRecoveryRotationFixtureChallenge;
    private FileDeleteRequest? _deletedFixtureRequest;
    private readonly Dictionary<string, int> _inventoryPermissionReads = new(StringComparer.Ordinal);
    private int _secretManagementHistoryFixtureReads;
    private readonly List<SecretSummary> _createdSecretFixtureRows = [];
    private readonly Dictionary<Guid, int> _initialSecretVersionFixtureAttempts = [];
    private readonly Dictionary<Guid, SecretVersionResult> _initialSecretVersionFixtureReceipts = [];
    private readonly Dictionary<Guid, SkillVersionSummaryResult> _publishedSkillVersions = [];
    private DashboardExportAccount? _publicationFixtureAccount;
    private (SkillImportRequest Request, SkillImportResult Result)? _importedSkillFixture;
    private readonly TaskCompletionSource _releaseSkillImportRegistryRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DashboardExportAccount? _lifecycleFixtureAccount;
    private DashboardExportAccount? _indexFixtureAccount;
    private int _indexFixtureReads;
    private int _indexFixtureRegistryReads;
    private int _indexFixtureConditionalRebuilds;
    private bool _indexFixtureHasWritten;
    private bool _indexFixtureReadbackWasLost;
    private IReadOnlyList<SkillSearchGenerationResult> _indexFixtureGenerations =
        [IndexFixtureGeneration(Guid.NewGuid(), "active-profile", SkillSearchGenerationStatus.Active),
         IndexFixtureGeneration(Guid.NewGuid(), "rollback-profile", SkillSearchGenerationStatus.Retired)];
    private readonly Dictionary<Guid, SkillSummaryResult> _lifecycleFixtureSkills = new()
    {
        [BrowserLifecycleAlpha.Id] = BrowserLifecycleAlpha,
        [BrowserLifecycleBeta.Id] = BrowserLifecycleBeta
    };
    private static readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, UserPreferenceResult>> MetadataPreferenceSessions = new();
    private ConcurrentDictionary<string, UserPreferenceResult> MetadataPreferences
        => MetadataPreferenceSessions.GetOrAdd(_profileAccessor.PreferenceMetadataSessionId, _ => new(
        new[] { new KeyValuePair<string, UserPreferenceResult>("preference-metadata-existing", new UserPreferenceResult(
            Guid.Parse("d85d314c-a29b-4c17-9bd6-530c7d2764f9"), "preference-metadata-existing",
            UserPreferenceKind.ToolingPreference, "Metadata preservation fixture", "Original metadata fixture content",
            "Synthetic browser regression", ["user-preference", "ToolingPreference", "custom-alpha", "custom-beta"],
            0.41m, 0.73m, MemoryStatus.Active, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)) }));

    public BrowserTestContextHubApiClient(DashboardBrowserTestProfileAccessor profileAccessor, NavigationManager navigation, IWebHostEnvironment environment)
    {
        _profileAccessor = profileAccessor;
        _navigation = navigation;
        _environment = environment;
    }

    private DashboardBrowserTestProfile Profile => _profileAccessor.Current;

    public Task<PersonalMfaStatus?> GetPersonalMfaStatusAsync(DashboardExportAccount account, CancellationToken cancellationToken)
    {
        if (IsPersonalRecoveryDateProbe)
            return Task.FromResult<PersonalMfaStatus?>(account.SessionId is not null ? new(true, true) : null);
        if (IsPersonalTotpFixture)
            return Task.FromResult<PersonalMfaStatus?>(new(_personalTotpFixtureActive && _personalTotpFixtureAccount == account, false));
        var hasFixtureTotp = IsPersonalWebAuthnTotpFixture;
        if (hasFixtureTotp || IsPersonalWebAuthnPasswordFixture)
            return Task.FromResult<PersonalMfaStatus?>(new(hasFixtureTotp, _personalWebAuthnFixtureActive && _personalWebAuthnFixtureAccount == account));

        return Task.FromResult<PersonalMfaStatus?>(_environment.IsEnvironment("Testing") &&
            Interlocked.Increment(ref _personalMfaStatusReads) > 1 ? new(true, false) : null);
    }

    private bool IsPersonalTotpFixture => IsFixtureEnabled("totpFixture");
    private bool IsPersonalWebAuthnPasswordFixture => IsFixtureEnabled("webAuthnFixture");
    private bool IsPersonalWebAuthnTotpFixture => IsFixtureEnabled("webAuthnFixture", "totp");
    private bool IsPersonalTotpDateProbe => IsPersonalTotpFixture && IsFixtureEnabled("personalMfaDateProbe", "totp");
    private bool IsPersonalRecoveryDateProbe => IsPersonalWebAuthnTotpFixture && IsFixtureEnabled("personalMfaDateProbe", "recovery");

    private DateTimeOffset DateProbeExpiry()
    {
        var query = QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query);
        var now = DateTimeOffset.UtcNow;
        if (!query.TryGetValue("mfaExpiresAt", out var value) ||
            !DateTimeOffset.TryParseExact(value.ToString(), "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var expiresAt) ||
            expiresAt <= now || expiresAt > now.AddHours(1))
            throw new InvalidOperationException("The synthetic options need an expiry within their existing one-hour display window.");

        return expiresAt;
    }

    private bool IsFixtureEnabled(string name, string value = "true") => _environment.IsEnvironment("Testing") &&
        QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query).TryGetValue(name, out var enabled) &&
        enabled.Count == 1 && enabled[0] == value;

    public Task<PersonalTotpSetup> StartPersonalTotpAsync(string password, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsPersonalTotpFixture) throw new NotSupportedException();
        if (account.SessionId is null || password != "synthetic-fixture-password" || _personalTotpFixtureFactorId.HasValue || _personalTotpFixtureActive)
            throw new UnauthorizedAccessException();

        _personalTotpFixtureAccount = account;
        _personalTotpFixtureFactorId = Guid.NewGuid();
        return Task.FromResult(new PersonalTotpSetup
        {
            FactorId = _personalTotpFixtureFactorId.Value,
            Secret = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567",
            ExpiresAt = IsPersonalTotpDateProbe ? DateProbeExpiry() : DateTimeOffset.UtcNow.AddMinutes(5)
        });
    }

    public Task<PersonalTotpCompletion> ConfirmPersonalTotpAsync(Guid factorId, string code, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsPersonalTotpFixture || IsPersonalTotpDateProbe) throw new NotSupportedException();
        if (_personalTotpFixtureAccount != account || _personalTotpFixtureFactorId != factorId || code != "012345")
            throw new UnauthorizedAccessException();

        _personalTotpFixtureFactorId = null;
        _personalTotpFixtureActive = true;
        return Task.FromResult(new PersonalTotpCompletion
        {
            RecoveryCodes = ["11111111111111111111", "22222222222222222222"]
        });
    }

    public Task<PersonalWebAuthnOptions> StartPersonalWebAuthnAsync(string password, WebAuthnCredentialKind kind,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsPersonalWebAuthnPasswordFixture) throw new NotSupportedException();
        if (password != "synthetic-fixture-password") throw new UnauthorizedAccessException();
        return CreatePersonalWebAuthnFixtureOptions(kind, account);
    }

    public Task<PersonalWebAuthnOptions> StartPersonalWebAuthnWithTotpAsync(string code, WebAuthnCredentialKind kind,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsPersonalWebAuthnTotpFixture) throw new NotSupportedException();
        if (code != "012345") throw new UnauthorizedAccessException();
        return CreatePersonalWebAuthnFixtureOptions(kind, account);
    }

    private Task<PersonalWebAuthnOptions> CreatePersonalWebAuthnFixtureOptions(WebAuthnCredentialKind kind, DashboardExportAccount account)
    {
        if (account.SessionId is null || kind != WebAuthnCredentialKind.Passkey ||
            _personalWebAuthnFixtureCeremonyId.HasValue || _personalWebAuthnFixtureActive)
            throw new UnauthorizedAccessException();

        var ceremonyId = Guid.NewGuid();
        var challenge = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        _personalWebAuthnFixtureAccount = account;
        _personalWebAuthnFixtureCeremonyId = ceremonyId;
        _personalWebAuthnFixtureChallenge = challenge;
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.AddMinutes(5);
        if (IsFixtureEnabled("personalWebAuthnNamedDates"))
        {
            var parameters = QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query);
            if (!parameters.TryGetValue("registrationExpiresAt", out var value) ||
                !DateTimeOffset.TryParseExact(value.ToString(), "O", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out expiresAt) ||
                expiresAt <= now || expiresAt > now.AddHours(1))
                throw new InvalidOperationException("The synthetic options need an expiry within their existing one-hour display window.");
        }

        return Task.FromResult(new PersonalWebAuthnOptions
        {
            CeremonyId = ceremonyId,
            ExpiresAt = expiresAt,
            Options = JsonSerializer.SerializeToElement(new
            {
                challenge,
                rp = new { id = "localhost", name = "ContextHub Browser Test" },
                user = new { id = WebEncoders.Base64UrlEncode(account.UserId.ToByteArray()), name = "test-member", displayName = "Test member" },
                pubKeyCredParams = new[] { new { type = "public-key", alg = -7 } },
                authenticatorSelection = new { residentKey = "required", requireResidentKey = true, userVerification = "required" },
                attestation = "none",
                timeout = 30_000
            })
        });
    }

    public Task<PersonalWebAuthnCompletion> CompletePersonalWebAuthnAsync(Guid ceremonyId, JsonElement credential,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsPersonalWebAuthnPasswordFixture && !IsPersonalWebAuthnTotpFixture) throw new NotSupportedException();
        if (_personalWebAuthnFixtureAccount != account || _personalWebAuthnFixtureCeremonyId != ceremonyId)
            throw new UnauthorizedAccessException();

        var response = credential.GetProperty("response");
        var rawId = credential.GetProperty("rawId").GetString();
        var attestation = response.GetProperty("attestationObject").GetString();
        var clientDataJson = response.GetProperty("clientDataJSON").GetString();
        if (credential.GetProperty("type").GetString() != "public-key" ||
            string.IsNullOrEmpty(rawId) || rawId != credential.GetProperty("id").GetString() ||
            string.IsNullOrEmpty(attestation) || WebEncoders.Base64UrlDecode(attestation).Length == 0 || string.IsNullOrEmpty(clientDataJson))
            throw new UnauthorizedAccessException();

        ValidatePersonalWebAuthnFixtureClientData(clientDataJson, "webauthn.create", _personalWebAuthnFixtureChallenge);

        _personalWebAuthnFixtureCeremonyId = null;
        _personalWebAuthnFixtureChallenge = null;
        _personalWebAuthnFixtureCredentialId = rawId;
        _personalWebAuthnFixtureActive = true;
        return Task.FromResult(new PersonalWebAuthnCompletion { Registered = true });
    }

    public Task<PersonalWebAuthnOptions> StartPersonalRecoveryCodeRotationAsync(DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsPersonalWebAuthnTotpFixture) throw new NotSupportedException();
        var dateProbe = IsPersonalRecoveryDateProbe;
        if (dateProbe)
        {
            if (account.SessionId is null) throw new UnauthorizedAccessException();
        }
        else if (_personalWebAuthnFixtureAccount != account || !_personalWebAuthnFixtureActive || _personalWebAuthnFixtureCredentialId is null)
        {
            throw new UnauthorizedAccessException();
        }

        // The date-only scenario displays options for a seeded synthetic status; it has no device credential.
        var credentialId = dateProbe ? WebEncoders.Base64UrlEncode("date-probe-only"u8.ToArray()) : _personalWebAuthnFixtureCredentialId!;
        var ceremonyId = Guid.NewGuid();
        var challenge = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        if (!dateProbe)
        {
            _personalRecoveryRotationFixtureCeremonyId = ceremonyId;
            _personalRecoveryRotationFixtureChallenge = challenge;
        }

        return Task.FromResult(new PersonalWebAuthnOptions
        {
            CeremonyId = ceremonyId,
            ExpiresAt = dateProbe ? DateProbeExpiry() : DateTimeOffset.UtcNow.AddMinutes(5),
            Options = JsonSerializer.SerializeToElement(new
            {
                challenge,
                rpId = "localhost",
                allowCredentials = new[] { new { id = credentialId, type = "public-key", transports = new[] { "internal" } } },
                userVerification = "required",
                timeout = 30_000
            })
        });
    }

    public Task<PersonalRecoveryCodeRotationResult> CompletePersonalRecoveryCodeRotationAsync(Guid ceremonyId, JsonElement credential,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsPersonalWebAuthnTotpFixture || IsPersonalRecoveryDateProbe) throw new NotSupportedException();
        if (_personalWebAuthnFixtureAccount != account || _personalRecoveryRotationFixtureCeremonyId != ceremonyId ||
            credential.GetProperty("type").GetString() != "public-key" ||
            credential.GetProperty("rawId").GetString() != _personalWebAuthnFixtureCredentialId ||
            credential.GetProperty("id").GetString() != _personalWebAuthnFixtureCredentialId)
            throw new UnauthorizedAccessException();

        var response = credential.GetProperty("response");
        var authenticatorData = WebEncoders.Base64UrlDecode(response.GetProperty("authenticatorData").GetString()!);
        var signature = WebEncoders.Base64UrlDecode(response.GetProperty("signature").GetString()!);
        var clientDataJson = response.GetProperty("clientDataJSON").GetString();
        const int AuthenticatorFlagsOffset = 32;
        const int UserPresentAndVerified = 0x05;
        if (authenticatorData.Length < 37 || (authenticatorData[AuthenticatorFlagsOffset] & UserPresentAndVerified) != UserPresentAndVerified ||
            signature.Length == 0 || string.IsNullOrEmpty(clientDataJson))
            throw new UnauthorizedAccessException();

        ValidatePersonalWebAuthnFixtureClientData(clientDataJson, "webauthn.get", _personalRecoveryRotationFixtureChallenge);
        _personalRecoveryRotationFixtureCeremonyId = null;
        _personalRecoveryRotationFixtureChallenge = null;
        return Task.FromResult(new PersonalRecoveryCodeRotationResult(["33333333333333333333", "44444444444444444444"]));
    }

    private void ValidatePersonalWebAuthnFixtureClientData(string clientDataJson, string type, string? challenge)
    {
        using var clientData = JsonDocument.Parse(WebEncoders.Base64UrlDecode(clientDataJson));
        var expectedOrigin = _navigation.ToAbsoluteUri(_navigation.Uri).GetLeftPart(UriPartial.Authority);
        if (clientData.RootElement.GetProperty("type").GetString() != type ||
            clientData.RootElement.GetProperty("challenge").GetString() != challenge ||
            clientData.RootElement.GetProperty("origin").GetString() != expectedOrigin)
            throw new UnauthorizedAccessException();
    }

    public Task<CacheMetricsWindowResult?> GetCacheMetricsAsync(string period, CancellationToken cancellationToken, DashboardExportAccount? account = null,
        bool preserveFailureStatusCode = false)
    {
        if (period == "30D" && QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query).ContainsKey("cachePeriodMismatchFixture"))
            period = "24H";

        var now = IsFixtureEnabled("cacheInstanceNamedDates")
            ? new DateTimeOffset(2026, 12, 1, 0, 10, 13, TimeSpan.Zero)
            : DateTimeOffset.UtcNow;
        var days = period switch { "3D" => 3, "7D" => 7, "14D" => 14, "30D" => 30, _ => 1 };
        IReadOnlyList<CacheMetricsSeriesResult> series = Profile == DashboardBrowserTestProfile.Empty ? [] :
        [
            new("final-result", "interactive", 3, 197, 0, 0, 0, 0, 4000),
            new("final-result", "graph-background", 9900, 100, 0, 0, 0, 0, 11000),
            new("search-final", "application", 15, 185, 185, 0, 1, 0, 0),
            new("working-context-final", "application", 3, 197, 197, 0, 0, 1, 0),
            new("semantic-hits", "application", 180, 20, 20, 0, 0, 0, 0),
            new("embedding-query", "application", 198, 2, 2, 0, 0, 0, 0),
            new(CacheMetricKinds.EffectiveRightsReconciliation, "application", 0, 0, 0, 4 * days, 2 * days, 0, 0, 12 * days),
            new(CacheMetricKinds.OriginSearch, "interactive", 0, 0, 0, 0, 0, 0, 0, 42),
            new("query-compute", "interactive", 0, 0, 0, 0, 0, 0, 4000, 200),
            new("telemetry-write", "interactive", 0, 0, 0, 0, 0, 0, 1600, 200),
            new("server-request", "application", 0, 0, 0, 0, 0, 0, 12000, 300)
        ];
        return Task.FromResult<CacheMetricsWindowResult?>(new(true, period, now.AddDays(-days), now,
            now, days > 1 ? "Partial" : "Observed", 0, series,
            [new("mcp-a", Guid.Parse("fe1124d0-c26b-49f0-a705-2e8611f751c7"), now.AddDays(-1), now.AddSeconds(-4), 2, 0, false),
             new("mcp-b", Guid.Parse("dd9e2aae-16de-4e1c-8aef-065ed8242366"), now.AddHours(-6), now.AddSeconds(-12), 1, 0, false)],
            now.AddDays(-1)));
    }

    public Task<DashboardGraphRefreshStatus?> GetGraphRefreshStatusAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null,
        bool preserveFailureStatusCode = false)
    {
        var hasFailure = IsFixtureEnabled("graphRefreshDisplayFailure");
        return Task.FromResult<DashboardGraphRefreshStatus?>(new("global", 42, "incremental",
            DateTimeOffset.UtcNow.AddSeconds(-20), DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow,
            2, 8, !hasFailure, hasFailure, 3, 39, 120, 20, hasFailure ? 1 : 0,
            hasFailure ? "BuildTimeout" : string.Empty));
    }

    private static DateTimeOffset BuildTimestampUtc => DateTimeOffset.Parse("2026-04-12T00:30:00+00:00");

    private static IReadOnlyList<MemoryGraphEdgeResult> GraphDemoPrecomputedEdges { get; } = BuildGraphDemoPrecomputedEdges();

    private DashboardContextSavingsResult BuildContextSavings(DateTimeOffset now)
    {
        if (Profile == DashboardBrowserTestProfile.Empty)
        {
            return new DashboardContextSavingsResult(
                false,
                0,
                0,
                0,
                0,
                0d,
                ContextSavingsEstimator.LowConfidence,
                0d,
                0d,
                now.AddHours(-24),
                now,
                [],
                false,
                null,
                "24H",
                BuildContextSavingsWindows(now, 0, 0, 0, 0d, 0d),
                0d,
                TokenCountingModes.Approximate);
        }

        var baseline = Profile == DashboardBrowserTestProfile.Dense ? 186_420 : 48_250;
        var returned = Profile == DashboardBrowserTestProfile.Dense ? 34_780 : 9_640;
        var saved = baseline - returned;
        var sampleCount = Profile == DashboardBrowserTestProfile.Dense ? 42 : 16;
        var coverage = Profile == DashboardBrowserTestProfile.Dense ? 92.3d : 86.8d;
        var cacheHit = Profile == DashboardBrowserTestProfile.Dense ? 61.9d : 43.8d;
        var trend = Enumerable.Range(0, 18)
            .Select(index =>
            {
                var pointBaseline = (baseline / 18) + (index * 64);
                var pointReturned = Math.Max(900, (returned / 18) - (index * 8));
                var pointSaved = Math.Max(0, pointBaseline - pointReturned);
                var savingPercent = pointBaseline > 0 ? pointSaved / (double)pointBaseline * 100d : 0d;
                return new DashboardContextSavingsTrendPointResult(
                    now.AddMinutes(-85 + (index * 5)),
                    pointBaseline,
                    pointReturned,
                    pointSaved,
                    Math.Round(savingPercent, 2));
            })
            .ToArray();
        var windows = BuildContextSavingsWindows(now, baseline, returned, sampleCount, coverage, cacheHit);

        return new DashboardContextSavingsResult(
            true,
            sampleCount,
            baseline,
            returned,
            saved,
            Math.Round(saved / (double)baseline * 100d, 2),
            ContextSavingsEstimator.HighConfidence,
            coverage,
            cacheHit,
            now.AddHours(-24),
            now,
            trend,
            true,
            now.AddMinutes(-5),
            "24H",
            windows);
    }

    private static IReadOnlyList<DashboardContextSavingsWindowResult> BuildContextSavingsWindows(
        DateTimeOffset now,
        int baseline,
        int returned,
        int sampleCount,
        double coverage,
        double cacheHit)
    {
        var saved = Math.Max(0, baseline - returned);
        var savingPercent = baseline > 0 ? Math.Round(saved / (double)baseline * 100d, 2) : 0d;
        var hasData = sampleCount > 0;
        var exactCoverage = hasData ? coverage : 0d;
        var tokenCountingMode = hasData ? TokenCountingModes.Exact : TokenCountingModes.Approximate;
        var lastSampleAt = hasData ? now.AddMinutes(-5) : (DateTimeOffset?)null;
        return
        [
            new DashboardContextSavingsWindowResult("24h", "24H", hasData, sampleCount, baseline, returned, saved, savingPercent, ContextSavingsEstimator.HighConfidence, coverage, cacheHit, now.AddHours(-24), now, lastSampleAt, exactCoverage, tokenCountingMode),
            new DashboardContextSavingsWindowResult("3d", "3D", hasData, sampleCount * 3, baseline * 3, returned * 3, saved * 3, savingPercent, ContextSavingsEstimator.HighConfidence, coverage, cacheHit, now.AddDays(-3), now, lastSampleAt, exactCoverage, tokenCountingMode),
            new DashboardContextSavingsWindowResult("7d", "7D", hasData, sampleCount * 7, baseline * 7, returned * 7, saved * 7, savingPercent, ContextSavingsEstimator.HighConfidence, coverage, cacheHit, now.AddDays(-7), now, lastSampleAt, exactCoverage, tokenCountingMode),
            new DashboardContextSavingsWindowResult("30d", "30D", hasData, sampleCount * 30, baseline * 30, returned * 30, saved * 30, savingPercent, ContextSavingsEstimator.HighConfidence, coverage, cacheHit, now.AddDays(-30), now, lastSampleAt, exactCoverage, tokenCountingMode)
        ];
    }

    private static DashboardEvaluationSummaryResult BuildEvaluationSummary()
        => new(
            Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"),
            Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001"),
            "browser-test-context",
            EvaluationRunStatus.Completed,
            0.833m,
            0.786m,
            0.72m,
            41.8d,
            DateTimeOffset.UtcNow.AddMinutes(-20),
            DateTimeOffset.UtcNow.AddMinutes(-18));

    public Task<SystemStatusResult> GetStatusAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult(new SystemStatusResult(
            "mcp-server",
            Profile == DashboardBrowserTestProfile.Dense ? "dense" : "test",
            "2026.04.12-browser-test",
            BuildTimestampUtc,
            "Http",
            "CPUExecutionProvider",
            Profile == DashboardBrowserTestProfile.Dense ? "dense" : "compact",
            Profile == DashboardBrowserTestProfile.Dense
                ? "intfloat/multilingual-e5-large-with-super-long-model-key-for-layout-validation"
                : "intfloat/multilingual-e5-small",
            Profile == DashboardBrowserTestProfile.Dense ? 768 : 384,
            Profile == DashboardBrowserTestProfile.Dense ? 1024 : 512,
            6,
            Profile == DashboardBrowserTestProfile.Dense ? 16 : 8,
            true,
            Profile == DashboardBrowserTestProfile.Dense ? 24 : 12,
            now,
            now.AddSeconds(-1),
            Profile == DashboardBrowserTestProfile.Dense ? 1 : 3,
            false,
            string.Empty,
            string.Empty));
    }

    public Task<DashboardOverviewResult> GetOverviewAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        var now = DateTimeOffset.UtcNow;
        var trafficSamples = BuildTrafficSamples();
        var overview = new DashboardOverviewResult(
            Profile == DashboardBrowserTestProfile.Dense ? "context-hub-dense-browser-suite" : "test",
            "2026.04.12-browser-test",
            BuildTimestampUtc,
            Profile == DashboardBrowserTestProfile.Dense ? "dense" : "compact",
            Profile == DashboardBrowserTestProfile.Dense
                ? "intfloat/multilingual-e5-large-with-super-long-model-key-for-layout-validation"
                : "intfloat/multilingual-e5-small",
            Profile == DashboardBrowserTestProfile.Dense ? 768 : 384,
            Profile == DashboardBrowserTestProfile.Dense ? 1024 : 512,
            Profile == DashboardBrowserTestProfile.Empty ? 0 : Profile == DashboardBrowserTestProfile.Dense ? 37 : 12,
            BuildServices(),
            BuildMetrics(),
            trafficSamples,
            BuildJobs(now),
            BuildLogs(now),
            now,
            BuildPageSnapshotStatus(now, Profile == DashboardBrowserTestProfile.Empty),
            BuildDockerHost(now),
            BuildDependencyResources(),
            BuildResourceSamples(trafficSamples),
            BuildEvaluationSummary(),
            BuildContextSavings(now));
        if (!IsFixtureEnabled("overviewRecovery")) return Task.FromResult(overview);

        var read = Interlocked.Increment(ref _overviewRecoveryReads);
        var status = read switch
        {
            2 => HttpStatusCode.ServiceUnavailable,
            4 => HttpStatusCode.Forbidden,
            _ => HttpStatusCode.OK
        };
        return status == HttpStatusCode.OK
            ? Task.FromResult(overview with { BuildVersion = $"OVERVIEW-VERSION-{read}" })
            : Task.FromException<DashboardOverviewResult>(new HttpRequestException("SYNTHETIC-OVERVIEW-DIAGNOSTIC", null, status));
    }

    public Task<DashboardRuntimeResult> GetRuntimeAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        var now = DateTimeOffset.UtcNow;
        var runtime = new DashboardRuntimeResult(
            Profile == DashboardBrowserTestProfile.Dense ? "context-hub-dense-browser-suite" : "test",
            "2026.04.12-browser-test",
            BuildTimestampUtc,
            "Http",
            "CPUExecutionProvider",
            Profile == DashboardBrowserTestProfile.Dense ? "dense" : "compact",
            Profile == DashboardBrowserTestProfile.Dense
                ? "intfloat/multilingual-e5-large-with-super-long-model-key-for-layout-validation"
                : "intfloat/multilingual-e5-small",
            Profile == DashboardBrowserTestProfile.Dense ? 768 : 384,
            Profile == DashboardBrowserTestProfile.Dense ? 1024 : 512,
            6,
            Profile == DashboardBrowserTestProfile.Dense ? 16 : 8,
            true,
            BuildServices(),
            BuildRuntimeParameters(),
            now,
            BuildPageSnapshotStatus(now, Profile == DashboardBrowserTestProfile.Empty),
            BuildDockerHost(now),
            BuildDependencyResources());
        if (!IsFixtureEnabled("runtimeRecovery")) return Task.FromResult(runtime);

        var read = Interlocked.Increment(ref _runtimeRecoveryReads);
        return read switch
        {
            2 => Task.FromException<DashboardRuntimeResult>(new HttpRequestException("PRIVATE-RUNTIME-DIAGNOSTIC", null,
                HttpStatusCode.ServiceUnavailable)),
            4 => Task.FromException<DashboardRuntimeResult>(new HttpRequestException("PRIVATE-RUNTIME-DIAGNOSTIC", null, HttpStatusCode.Forbidden)),
            _ => Task.FromResult(runtime with
            {
                BuildVersion = $"RUNTIME-VERSION-{read}",
                Parameters = [.. runtime.Parameters, new("Dashboard", "RuntimeConfigKey", "長執行參數" + new string('W', 180), false),
                    new("Dashboard", "RuntimeSecretKey", "PRIVATE-RUNTIME-SECRET", true)]
            })
        };
    }

    public Task<DashboardMonitoringResult> GetMonitoringAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        var localeFixture = IsFixtureEnabled("monitoringLocale");
        var now = localeFixture ? new DateTimeOffset(2026, 12, 4, 0, 15, 0, TimeSpan.Zero) : DateTimeOffset.UtcNow;
        var trafficSamples = BuildTrafficSamples();
        var monitoring = new DashboardMonitoringResult(
            Profile == DashboardBrowserTestProfile.Dense ? "context-hub-dense-browser-suite" : "test",
            "2026.04.12-browser-test",
            BuildTimestampUtc,
            BuildServices(),
            now,
            BuildRedisTelemetry(),
            BuildPostgresTelemetry(),
            BuildPageSnapshotStatus(now, Profile == DashboardBrowserTestProfile.Empty),
            BuildDockerHost(now),
            BuildDependencyResources(),
            BuildResourceSamples(trafficSamples),
            BuildContextSavings(now));
        var recoveryFixture = IsFixtureEnabled("monitoringRecovery");
        if (!recoveryFixture && !localeFixture) return Task.FromResult(monitoring);

        var read = recoveryFixture ? Interlocked.Increment(ref _monitoringRecoveryReads) : 0;
        if (read is 2 or 3)
        {
            return Task.FromException<DashboardMonitoringResult>(new HttpRequestException("PRIVATE-MONITORING-DIAGNOSTIC", null,
                read == 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Forbidden));
        }
        return Task.FromResult(monitoring with
        {
            Namespace = recoveryFixture ? $"MONITORING-VERSION-{read}" : monitoring.Namespace,
            DependencyResources = new("Healthy", "", Enumerable.Range(1, 500).Select(index =>
                new Memory.Application.DockerContainerMetricResult($"LOAD-COMPOSE-{index:000}-跨部門-{new string('W', 85)}", $"service-{index:000}",
                    "image:v1", index switch { 1 => "restarting", 2 => "paused", 3 => "dead", 4 => "created", 5 => "removing", _ => "running" },
                    index switch { 1 => "starting", 2 => "n/a", 3 => "unhealthy", 4 => "unknown", 5 => "none", _ => "healthy" },
                    index, 25.3, 4_194_304, 524_288_000, 20_480, 30_720, 40_960, 51_200)).ToArray(), []),
            ResourceSamples = Enumerable.Range(1, 500).Select(index =>
                new DashboardResourceSampleResult(now.AddSeconds(index - 500), 31, 25, 4_194_304,
                    20_480, 30_720, 40_960, 51_200, index, index * 2)).ToArray()
        });
    }

    public Task<DashboardOperationsResult> GetOperationsAsync(string? projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetOperationsAsync(projectId, cancellationToken);

    public Task<DashboardOperationsResult> GetOperationsAsync(string? projectId, CancellationToken cancellationToken)
    {
        var namedDates = IsFixtureEnabled("operationsNamedDates");
        var now = namedDates ? DomainLoadDate : DateTimeOffset.UtcNow;
        var scope = string.IsNullOrWhiteSpace(projectId) ? ProjectContext.AllProjectIdsSentinel : projectId;
        var operations = new DashboardOperationsResult(
            "browser-test",
            "2026.09.26-test",
            now.AddHours(-2),
            scope,
            UseFileUsageFixture()
                ? ["ContextHub", "dashboard-test", "dashboard-test-secondary", "dashboard-usage-unavailable"]
                : ["ContextHub", "dashboard-test-secondary"],
            [
                new DashboardServiceHealthResult("api", "Healthy", "API ready"),
                new DashboardServiceHealthResult("worker", "Healthy", "Worker ready"),
                new DashboardServiceHealthResult("transfer-gateway", "Degraded", "One retry in the current window")
            ],
            new DashboardAuthorityStateResult(128, 128, 7, now.AddMinutes(-1)),
            [
                new DashboardProjectionStateResult("ContextHub", 12, 128, 126, 2, now.AddMinutes(-2), now.AddMinutes(13), true),
                new DashboardProjectionStateResult("dashboard-test-secondary", 4, 18, 18, 0,
                    namedDates ? null : now.AddMinutes(-1), namedDates ? null : now.AddMinutes(14), false)
            ],
            [
                new DashboardBackgroundRunResult(Guid.NewGuid(), "ContextHub", "activity-v1", PlatformBackgroundMode.Incremental,
                    PlatformBackgroundRunStatus.Completed, 12, 128, 128, 3, 3, true, 0, 0, 0, 0, 0, 1, 5, now.AddMinutes(-1), now.AddMinutes(-1), string.Empty)
            ],
            [
                new DashboardBackgroundRunResult(Guid.NewGuid(), "ContextHub", "activity-v1", PlatformBackgroundMode.Full,
                    PlatformBackgroundRunStatus.Completed, 12, 128, 128, 128, 128, true, 2, 1, 1, 126, 0, 1, 5, now.AddHours(-4), now.AddHours(-4), string.Empty)
            ],
            new DashboardAgentExecutionQueueResult(4, 1, 2, 1, 1, 0, 32, 0),
            new DashboardLogicalStorageHealthResult(42, 8_388_608, 39, 1, 1, 1, 0, 2, 18, 1),
            now,
            new DashboardPageSnapshotStatusResult(now, false, string.Empty, []));
        if (!IsFixtureEnabled("operationsRecovery")) return Task.FromResult(operations);

        var read = Interlocked.Increment(ref _operationsRecoveryReads);
        if (read == 2)
            return Task.FromException<DashboardOperationsResult>(new System.Text.Json.JsonException("PRIVATE-OPERATIONS-DIAGNOSTIC"));
        if (read == 5)
            return Task.FromException<DashboardOperationsResult>(new HttpRequestException("PRIVATE-OPERATIONS-DIAGNOSTIC", null, HttpStatusCode.Forbidden));
        var projects = Enumerable.Range(1, 500).Select(index => $"LOAD-PROJECTION-{index:000}-跨部門-{new string('W', 64)}").ToArray();
        var states = projects.Select((id, index) => new DashboardProjectionStateResult(id, read, index + 100, index + 99, 1,
            BuildTimestampUtc, BuildTimestampUtc.AddMinutes(10), index % 2 == 0))
            .Where(item => ProjectContext.Matches(scope, ProjectContext.AllProjectIdsSentinel) || ProjectContext.Matches(item.ProjectId, scope))
            .ToArray();
        return Task.FromResult(operations with
        {
            KnownProjectIds = projects,
            Projections = states,
            IncrementalRuns = [.. operations.IncrementalRuns, operations.IncrementalRuns[0] with
            {
                RunId = Guid.NewGuid(), JobType = "projection-retry", Status = PlatformBackgroundRunStatus.RetryScheduled
            }],
            ProjectionCoverage = new(false, false),
            Authority = operations.Authority with { LatestSequence = read * 100 }
        });
    }

    public async Task<ManagedFileUsageResult?> GetManagedFileUsageAsync(string projectId, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsFixtureEnabled("operationsRecovery"))
            return new ManagedFileUsageResult { ReadyObjectCount = 46, LiveVersionCount = 72 };
        if (!UseFileUsageFixture()) return null;

        if (ProjectContext.Matches(projectId, "dashboard-test-secondary"))
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            return new ManagedFileUsageResult();
        }
        if (ProjectContext.Matches(projectId, "ContextHub"))
            throw new HttpRequestException("Synthetic usage authorization response.", inner: null, HttpStatusCode.Forbidden);
        if (ProjectContext.Matches(projectId, "dashboard-usage-unavailable"))
            throw new HttpRequestException("Synthetic usage upstream diagnostic.", inner: null, HttpStatusCode.ServiceUnavailable);
        if (!ProjectContext.Matches(projectId, "dashboard-test")) return null;

        return new ManagedFileUsageResult
        {
            ReadyObjectCount = 6,
            ReadyObjectPlaintextBytes = 8 * 1024,
            LiveVersionCount = 9,
            LiveVersionLogicalBytes = 12 * 1024,
            ActiveUploadCount = 2,
            ActiveUploadDeclaredBytes = 4 * 1024,
            ActiveUploadReceivedBytes = 2 * 1024,
            PendingPrimaryDeletionObjectCount = 3,
            PendingPrimaryDeletionPlaintextBytes = 1536,
            PrimaryDeletedObjectCount = 4,
            PrimaryDeletedPlaintextBytes = 3 * 1024
        };
    }

    public Task<ManagedFileDlpSummary?> GetManagedFileDlpSummaryAsync(string projectId, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileDlpSummary?>(null);

    public Task<ManagedFileAssessmentMonitorResult> GetManagedFileAssessmentMonitorAsync(string projectId, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetManagedFileAssessmentMonitorAsync(projectId, cancellationToken);

    public Task<ManagedFileAssessmentMonitorResult> GetManagedFileAssessmentMonitorAsync(string projectId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var toUtc = new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);
        var fromUtc = toUtc.AddHours(-24);
        if (IsFixtureEnabled("operationsRecovery"))
            return Task.FromResult(new ManagedFileAssessmentMonitorResult(fromUtc, toUtc, 37, 2, 1));
        return Task.FromResult(Profile != DashboardBrowserTestProfile.Empty && ProjectContext.Matches(projectId, "ContextHub")
            ? new ManagedFileAssessmentMonitorResult(fromUtc, toUtc, 17, 2, 1)
            : new ManagedFileAssessmentMonitorResult(fromUtc, toUtc, 0, 0, 0));
    }

    public Task<IReadOnlyList<ManagedFileInventoryResult>> GetManagedFilesAsync(string projectId, int limit, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetManagedFilesAsync(projectId, limit, cancellationToken);

    public Task<IReadOnlyList<ManagedFileInventoryResult>> GetManagedFilesAsync(string projectId, int limit, CancellationToken cancellationToken)
    {
        CheckInventoryPermission(projectId);
        if (Profile == DashboardBrowserTestProfile.Empty ||
            (UseFileDownloadFixture() && !ProjectContext.Matches(projectId, DownloadFixtureProject)))
        {
            return Task.FromResult<IReadOnlyList<ManagedFileInventoryResult>>([]);
        }
        var now = UseFileDownloadFixture() && IsFixtureEnabled("fileNamedDates")
            ? DomainLoadDate.AddMinutes(20)
            : DateTimeOffset.UtcNow;
        ManagedFileInventoryResult[] files = [
            new(Guid.Parse("aaaaaaaa-1000-0000-0000-000000000001"), Guid.Parse("aaaaaaaa-2000-0000-0000-000000000001"),
                "release-evidence.pdf", projectId, FileAssetState.Active, 3, FileVersionLifecycle.Ready, FileClassification.Sensitive,
                7, false, now.AddMinutes(-20), 0, null, 2, now.AddMinutes(-18)),
            new(Guid.Parse("aaaaaaaa-1000-0000-0000-000000000002"), Guid.Parse("aaaaaaaa-2000-0000-0000-000000000002"),
                "security-review.zip", projectId, FileAssetState.Active, 1, FileVersionLifecycle.Quarantined, FileClassification.Quarantined,
                4, true, now.AddHours(-1), 2, SecurityFindingSeverity.High, 1, now.AddMinutes(-55))
        ];
        if (!UseFileDeleteFixture()) return Task.FromResult<IReadOnlyList<ManagedFileInventoryResult>>(files);

        if (UseFileTagFixture()) files[0] = files[0] with { Classification = FileClassification.Normal };
        files[1] = files[1] with { Lifecycle = FileVersionLifecycle.Ready, Classification = FileClassification.Normal };
        return Task.FromResult<IReadOnlyList<ManagedFileInventoryResult>>(files
            .Where(file => _deletedFixtureRequest is not { } deleted || deleted.FileId != file.FileId || deleted.Target?.ProjectId != projectId)
            .Take(limit).ToArray());
    }

    private const string DownloadFixtureProject = "dashboard-test";
    private static readonly Guid DownloadFixtureFileId = Guid.Parse("aaaaaaaa-1000-0000-0000-000000000001");
    private static readonly Guid DownloadFixtureLatestVersionId = Guid.Parse("aaaaaaaa-2000-0000-0000-000000000001");
    private static readonly Guid DownloadFixtureHistoricalVersionId = Guid.Parse("aaaaaaaa-2000-0000-0000-000000000011");

    public Task<FileDeleteResult> RequestManagedFileDeleteAsync(FileDeleteRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var held = request.FileId == Guid.Parse("aaaaaaaa-1000-0000-0000-000000000002");
        var expectedVersion = held ? Guid.Parse("aaaaaaaa-2000-0000-0000-000000000002") : DownloadFixtureLatestVersionId;
        if (!UseFileDeleteFixture() || (!held && request.FileId != DownloadFixtureFileId) ||
            request.Target != new FileDeleteTarget(DownloadFixtureProject, expectedVersion, held ? 4 : 7) ||
            string.IsNullOrWhiteSpace(request.Reason) || string.IsNullOrWhiteSpace(request.RequestId))
        {
            throw new HttpRequestException("Synthetic target mismatch.", null, HttpStatusCode.Conflict);
        }

        if (!held)
        {
            if (_deletedFixtureRequest is null)
            {
                _deletedFixtureRequest = request;
                throw new HttpRequestException("Synthetic response lost after commit.");
            }

            if (request != _deletedFixtureRequest)
                throw new HttpRequestException("Synthetic request did not match the original.", null, HttpStatusCode.Conflict);
        }

        var state = held ? FileDeletionState.DeleteRequested : FileDeletionState.PhysicalDeletePending;
        return Task.FromResult(new FileDeleteResult(held, state,
            [new() { FileAssetId = request.FileId, RequestId = request.RequestId, State = state, LegalHold = held }]));
    }

    public Task<HttpResponseMessage> OpenManagedFileDownloadAsync(string projectId, Guid fileId, Guid versionId,
        string purpose, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_environment.IsEnvironment("Testing") || !ProjectContext.Matches(projectId, DownloadFixtureProject) ||
            fileId != DownloadFixtureFileId || string.IsNullOrWhiteSpace(purpose) ||
            (versionId != DownloadFixtureLatestVersionId && versionId != DownloadFixtureHistoricalVersionId))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        var historical = versionId == DownloadFixtureHistoricalVersionId;
        var bytes = Encoding.UTF8.GetBytes(historical ? "Synthetic historical file version." : "Synthetic latest file version.");
        var fileName = historical ? "release-evidence-v1.txt" : "release-evidence-v3.txt";
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = bytes.Length;
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
        {
            FileName = fileName,
            FileNameStar = fileName
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    public Task<ManagedFileMetadataPage?> GetManagedFilePageAsync(string projectId, int limit, int offset, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetManagedFilePageAsync(projectId, limit, offset, cancellationToken);

    public async Task<ManagedFileMetadataPage?> GetManagedFilePageAsync(string projectId, int limit, int offset, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FileNameSearchFixtureMode() is not null)
            return FileNameFixturePage(GetFileNameFixtureFiles(projectId), limit, offset);

        if (!UseQuarantineReviewFixture() && !UseFileDownloadFixture() && !UseFileDeleteFixture()) return null;
        var files = await GetManagedFilesAsync(projectId, limit, cancellationToken);
        return new(files.Skip(offset).Take(limit).ToArray(), limit, offset, offset + limit < files.Count);
    }

    public Task<ManagedFileMetadataPage?> SearchFileMetadataPageAsync(string projectId, string name, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(account);
        if (FileNameSearchFixtureMode() is not ("true" or "load")) return Task.FromResult<ManagedFileMetadataPage?>(null);
        if (limit != FileMetadataReadState.PageSize || offset < 0)
            throw new HttpRequestException("Synthetic filename page bounds did not match.", null, HttpStatusCode.BadRequest);

        var matches = GetFileNameFixtureFiles(projectId)
            .Where(file => file.FileName.Contains(name.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        return Task.FromResult<ManagedFileMetadataPage?>(FileNameFixturePage(matches, limit, offset));
    }

    public async Task<ManagedFileInventoryResult?> GetManagedFileMetadataAsync(string projectId, Guid fileId, CancellationToken cancellationToken)
    {
        if (IsPinnedFileRecovery(projectId, fileId)) return PinnedFileRecoveryVersions[0];
        if (FileNameSearchFixtureMode() is not null)
            return GetFileNameFixtureFiles(projectId).SingleOrDefault(file => file.FileId == fileId);
        return UseQuarantineReviewFixture() || UseFileDownloadFixture() || UseFileDeleteFixture()
            ? (await GetManagedFilesAsync(projectId, 2, cancellationToken)).SingleOrDefault(file => file.FileId == fileId)
            : null;
    }

    public Task<ManagedFileInventoryResult?> GetManagedFileMetadataAsync(string projectId, Guid fileId, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetManagedFileMetadataAsync(projectId, fileId, cancellationToken);

    public async Task<ManagedFileCanonicalTagCandidatesResult?> GetManagedFileCanonicalTagCandidatesAsync(
        string projectId, Guid fileId, string? search, int limit, int offset, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        if (!UseFileTagFixture() || projectId != DownloadFixtureProject || fileId != DownloadFixtureFileId)
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(account);
        var source = await GetManagedFileMetadataAsync(projectId, fileId, cancellationToken);
        if (source is not { Classification: FileClassification.Normal, Lifecycle: FileVersionLifecycle.Ready })
        {
            return null;
        }

        ManagedFileCanonicalTagCandidate candidate = new(
            Guid.Parse("aaaaaaaa-3000-0000-0000-000000000001"),
            "Release readiness · 跨部門資料審核 · International platform operations", 1);
        IReadOnlyList<ManagedFileCanonicalTagCandidate> candidates =
            offset == 0 && limit > 0 && (string.IsNullOrWhiteSpace(search) ||
                candidate.Name.Contains(search, StringComparison.OrdinalIgnoreCase)) ? [candidate] : [];
        return new(fileId, projectId, source.FileVersionId, source.ClassificationRevision, offset, false, candidates);
    }

    private static ManagedFileMetadataPage FileNameFixturePage(IReadOnlyList<ManagedFileInventoryResult> files, int limit, int offset)
        => new(files.Skip(offset).Take(limit).ToArray(), limit, offset, (long)offset + limit < files.Count);

    private IReadOnlyList<ManagedFileInventoryResult> GetFileNameFixtureFiles(string projectId)
        => !ProjectContext.Matches(projectId, DownloadFixtureProject) ? [] :
            FileNameSearchFixtureMode() == "load" ? FileInventoryLoad : FileNameFixtureFiles;

    private static readonly IReadOnlyList<ManagedFileInventoryResult> FileNameFixtureFiles = Enumerable.Range(1, 51)
        .Select(index => new ManagedFileInventoryResult(
            new Guid(FormattableString.Invariant($"aaaaaaaa-1100-0000-0000-{index:D12}")),
            new Guid(FormattableString.Invariant($"aaaaaaaa-2100-0000-0000-{index:D12}")),
            index <= 25
                ? FormattableString.Invariant($"inventory-file-{index:D2}.txt")
                : FormattableString.Invariant($"project-report-{index - 25:D2}.txt"),
            DownloadFixtureProject, FileAssetState.Active, 1, FileVersionLifecycle.Ready, FileClassification.Normal,
            1, false, DateTimeOffset.UnixEpoch, 0, null, 0, DateTimeOffset.UnixEpoch))
        .ToArray();

    public async Task<ManagedFileMetadataPage?> GetManagedFileVersionsAsync(string projectId, Guid fileId, int limit, int offset,
        CancellationToken cancellationToken)
    {
        if (IsPinnedFileRecovery(projectId, fileId)) return FileNameFixturePage(PinnedFileRecoveryVersions, limit, offset);
        if ((!UseFileDownloadFixture() && !UseFileDeleteFixture()) || fileId != DownloadFixtureFileId) return null;

        var file = await GetManagedFileMetadataAsync(projectId, fileId, cancellationToken);
        if (file is null) return null;

        ManagedFileInventoryResult[] versions = [file, HistoricalDownloadFixture(file)];
        return new(versions.Skip(offset).Take(limit).ToArray(), limit, offset, offset + limit < versions.Length);
    }

    public async Task<ManagedFileInventoryResult?> GetManagedFileVersionAsync(string projectId, Guid fileId, Guid versionId,
        CancellationToken cancellationToken)
    {
        if (IsPinnedFileRecovery(projectId, fileId))
        {
            if (versionId == PinnedFileRecoveryVersionId && Interlocked.Increment(ref _pinnedFileDetailReads) == 1)
                throw new HttpRequestException("SYNTHETIC-PINNED-FILE-DIAGNOSTIC", null, HttpStatusCode.ServiceUnavailable);

            return PinnedFileRecoveryVersions.SingleOrDefault(version => version.FileVersionId == versionId);
        }
        if ((!UseFileDownloadFixture() && !UseFileDeleteFixture()) || fileId != DownloadFixtureFileId) return null;

        var file = await GetManagedFileMetadataAsync(projectId, fileId, cancellationToken);
        if (file is null) return null;

        if (versionId == DownloadFixtureHistoricalVersionId) return HistoricalDownloadFixture(file);
        return versionId == file.FileVersionId ? file : null;
    }

    public Task<ManagedFileMetadataPage?> GetManagedFileVersionsAsync(string projectId, Guid fileId, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetManagedFileVersionsAsync(projectId, fileId, limit, offset, cancellationToken);

    public Task<ManagedFileInventoryResult?> GetManagedFileVersionAsync(string projectId, Guid fileId, Guid versionId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetManagedFileVersionAsync(projectId, fileId, versionId, cancellationToken);

    private static ManagedFileInventoryResult HistoricalDownloadFixture(ManagedFileInventoryResult latest)
        => latest with { FileVersionId = DownloadFixtureHistoricalVersionId, VersionNumber = 1, ClassificationRevision = 2 };

    public Task<ManagedFileSecurityFindingsPage?> GetManagedFileSecurityFindingsAsync(string projectId, Guid fileId, Guid versionId,
        long classificationRevision, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(account);
        if (!_environment.IsEnvironment("Testing") || !UseFileDownloadFixture() ||
            !QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("fileSecurityFindingsFixture", out var mode) || mode != "true")
        {
            return Task.FromResult<ManagedFileSecurityFindingsPage?>(null);
        }

        var latest = versionId == DownloadFixtureLatestVersionId && classificationRevision == 7;
        var historical = versionId == DownloadFixtureHistoricalVersionId && classificationRevision == 2;
        const int fixturePageSize = 25;
        if (projectId != DownloadFixtureProject || fileId != DownloadFixtureFileId || (!latest && !historical) ||
            limit != fixturePageSize || offset is not (0 or fixturePageSize))
        {
            throw new HttpRequestException("Synthetic security finding scope, revision, or page bounds did not match.", null, HttpStatusCode.BadRequest);
        }

        IReadOnlyList<ManagedFileSecurityFinding> findings = latest
            ? Enumerable.Range(0, fixturePageSize).Select(index => new ManagedFileSecurityFinding(
                    SecurityFindingCategory.PolicyViolation, SecurityFindingSeverity.Medium, SecurityFindingDisposition.Open,
                    DateTimeOffset.UnixEpoch.AddMinutes(fixturePageSize - index)))
                .Append(new ManagedFileSecurityFinding(SecurityFindingCategory.ContentTypeMismatch, SecurityFindingSeverity.Low,
                    SecurityFindingDisposition.Resolved, DateTimeOffset.UnixEpoch))
                .ToArray()
            : [];
        return Task.FromResult<ManagedFileSecurityFindingsPage?>(new(fileId, versionId, projectId, classificationRevision,
            offset, (long)offset + limit < findings.Count, findings.Skip(offset).Take(limit).ToArray()));
    }

    public async Task<ManagedFileQuarantineReviewResult?> GetManagedFileQuarantineReviewAsync(string projectId, Guid fileId, Guid versionId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => await GetManagedFileMetadataAsync(projectId, fileId, cancellationToken) is
        { Classification: FileClassification.Quarantined, NeedsRescan: true } file && file.FileVersionId == versionId
            ? new(fileId, versionId, projectId, file.ClassificationRevision, true, true)
            : null;

    private bool UseFileDownloadFixture()
        => QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
            .TryGetValue("fileDownloadFixture", out var enabled) && enabled == "true";

    private string? FileNameSearchFixtureMode()
        => _environment.IsEnvironment("Testing") &&
            QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("fileNameSearchFixture", out var mode) && mode.ToString() is "true" or "unsupported" or "load"
            ? mode.ToString()
            : null;

    private bool UseFileDeleteFixture()
        => _environment.IsEnvironment("Testing") &&
            QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("fileDeleteFixture", out var enabled) && enabled == "true";

    private bool UseFileTagFixture()
        => UseFileDeleteFixture() &&
            QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("fileTagFixture", out var enabled) && enabled == "true";

    private bool UseFileUsageFixture()
        => _environment.IsEnvironment("Testing") &&
            QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("fileUsageFixture", out var enabled) && enabled == "true";

    private bool UseQuarantineReviewFixture()
        => QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
            .TryGetValue("quarantineReviewFixture", out var enabled) && enabled == "true";

    public Task<IReadOnlyList<SecretSummary>> GetSecretsAsync(string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetSecretsAsync(projectId, cancellationToken);

    public Task<IReadOnlyList<SecretSummary>> GetSecretsAsync(string projectId, CancellationToken cancellationToken)
    {
        CheckInventoryPermission(projectId);
        if (IsDomainLoad("secrets")) return Task.FromResult(ReadSecretLoad(projectId, IsFixtureEnabled("secretRightsRecovery")));
        IReadOnlyList<SecretSummary> inventory = Profile == DashboardBrowserTestProfile.Empty
            ? []
            : [
                new SecretSummary(ManagementFixtureSecretId, projectId, "deployment-credential", SecretKind.ApiToken, SecretState.Active, 4, 12, DateTimeOffset.UtcNow.AddMinutes(-30)),
                new SecretSummary(Guid.Parse("bbbbbbbb-1000-0000-0000-000000000002"), projectId, "ssh-signing-authority", SecretKind.SshCertificateAuthorityReference, SecretState.Compromised, 2, 9, DateTimeOffset.UtcNow.AddHours(-3))
            ];
        if (IsFixtureEnabled("secretInitialVersionFixture") && projectId == ProjectContext.DefaultProjectId)
        {
            if (_initialSecretVersionFixtureAttempts.Values.Any(attempts => attempts > 1))
                throw new InvalidOperationException("The browser retried an initial Secret version upload.");

            return Task.FromResult<IReadOnlyList<SecretSummary>>([
                .. inventory,
                InitialSecretVersionFixtureRow(InitialSecretVersionFixtureId, projectId, "browser-secret-first-version"),
                InitialSecretVersionFixtureRow(UncertainSecretVersionFixtureId, projectId, "browser-secret-first-version-uncertain")
            ]);
        }
        return Task.FromResult<IReadOnlyList<SecretSummary>>(IsFixtureEnabled("secretCreateFixture")
            ? [.. inventory, .. _createdSecretFixtureRows.Where(item => item.ProjectId == projectId)]
            : inventory);
    }

    public Task<SecretSummary> CreateSecretWithPasswordAsync(string projectId, string name, SecretKind kind, string password,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsFixtureEnabled("secretCreateFixture")) throw new NotSupportedException();
        if (account.SessionId is null || projectId != ProjectContext.DefaultProjectId ||
            kind != SecretKind.ApiToken || password != "synthetic-fixture-password")
            throw new UnauthorizedAccessException();

        var result = new SecretSummary(Guid.NewGuid(), projectId, name, kind, SecretState.Active, null, 1, DateTimeOffset.UtcNow);
        _createdSecretFixtureRows.Add(result);
        return name == "browser-secret-uncertain"
            ? Task.FromException<SecretSummary>(new HttpRequestException("Synthetic lost Secret creation response.", null, HttpStatusCode.ServiceUnavailable))
            : Task.FromResult(result);
    }

    private static readonly Guid InitialSecretVersionFixtureId = Guid.Parse("bbbbbbbb-1000-0000-0000-000000000011");
    private static readonly Guid UncertainSecretVersionFixtureId = Guid.Parse("bbbbbbbb-1000-0000-0000-000000000012");

    private SecretSummary InitialSecretVersionFixtureRow(Guid secretId, string projectId, string name)
    {
        var previous = _initialSecretVersionFixtureReceipts.GetValueOrDefault(secretId);
        return new SecretSummary(secretId, projectId, name, SecretKind.ApiToken, SecretState.Active, previous?.VersionNumber,
            previous?.SecretRevision ?? 1, DateTimeOffset.UtcNow);
    }

    public Task<SecretVersionResult> UploadInitialSecretVersionAsync(string projectId, Guid secretId, long expectedRevision,
        string password, string requestId, ReadOnlyMemory<byte> material, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsFixtureEnabled("secretInitialVersionFixture")) throw new NotSupportedException();
        if (account.SessionId is null || projectId != ProjectContext.DefaultProjectId || expectedRevision != 1 ||
            (secretId != InitialSecretVersionFixtureId && secretId != UncertainSecretVersionFixtureId) ||
            password != "synthetic-fixture-password" || string.IsNullOrWhiteSpace(requestId) ||
            !material.Span.SequenceEqual<byte>([0x00, 0x0a, 0x80, 0xff]))
            throw new UnauthorizedAccessException();

        var attempts = _initialSecretVersionFixtureAttempts.GetValueOrDefault(secretId) + 1;
        _initialSecretVersionFixtureAttempts[secretId] = attempts;
        if (attempts != 1)
            throw new HttpRequestException("A synthetic initial version already exists.", null, HttpStatusCode.Conflict);

        var result = new SecretVersionResult(secretId, Guid.NewGuid(), 1, SecretVersionState.Active, null, 2);
        _initialSecretVersionFixtureReceipts.Add(secretId, result);
        return secretId == UncertainSecretVersionFixtureId
            ? Task.FromException<SecretVersionResult>(new HttpRequestException("Synthetic lost Secret version response.", null, HttpStatusCode.ServiceUnavailable))
            : Task.FromResult(result);
    }

    private static readonly Guid ManagementFixtureSecretId = Guid.Parse("bbbbbbbb-1000-0000-0000-000000000001");
    private const int ManagementFixtureRowCount = 26;

    public Task<SecretManagementExpiry?> GetSecretManagementExpiryAsync(string projectId, Guid secretId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetSecretManagementExpiryAsync(projectId, secretId, cancellationToken);

    public Task<SecretManagementExpiry?> GetSecretManagementExpiryAsync(string projectId, Guid secretId, CancellationToken cancellationToken)
        => Task.FromResult<SecretManagementExpiry?>(UseSecretManagementFixture(projectId, secretId)
            ? new(secretId, 12, 4, SecretVersionState.Active, DateTimeOffset.UtcNow.AddDays(30))
            : null);

    public Task<SecretManagementLeasePage?> GetSecretManagementLeasesAsync(string projectId, Guid secretId, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetSecretManagementLeasesAsync(projectId, secretId, limit, offset, cancellationToken);

    public Task<SecretManagementLeasePage?> GetSecretManagementLeasesAsync(string projectId, Guid secretId, int limit, int offset, CancellationToken cancellationToken)
    {
        if (!UseSecretManagementFixture(projectId, secretId)) return Task.FromResult<SecretManagementLeasePage?>(null);
        var expires = DateTimeOffset.UtcNow.AddHours(2);
        var rows = Enumerable.Range(0, ManagementFixtureRowCount).Skip(offset).Take(limit)
            .Select(index => index == ManagementFixtureRowCount - 1
                ? new SecretManagementLeaseEntry(SecretLeaseKind.Use, SecretLeaseState.Revoked, expires, false, 3, 0, 0)
                : new SecretManagementLeaseEntry(SecretLeaseKind.Use, SecretLeaseState.Active, expires, false, 1, 2, 0))
            .ToArray();
        return Task.FromResult<SecretManagementLeasePage?>(new(secretId, rows, limit, offset, offset + rows.Length < ManagementFixtureRowCount));
    }

    public Task<SecretManagementHistoryPage?> GetSecretManagementHistoryAsync(string projectId, Guid secretId, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetSecretManagementHistoryAsync(projectId, secretId, limit, offset, cancellationToken);

    public Task<SecretManagementHistoryPage?> GetSecretManagementHistoryAsync(string projectId, Guid secretId, int limit, int offset, CancellationToken cancellationToken)
    {
        if (!UseSecretManagementFixture(projectId, secretId)) return Task.FromResult<SecretManagementHistoryPage?>(null);
        if (IsFixtureEnabled("secretManagementRecovery") && Interlocked.Increment(ref _secretManagementHistoryFixtureReads) == 1)
            return Task.FromException<SecretManagementHistoryPage?>(new HttpRequestException(
                "Synthetic history service unavailable.", null, HttpStatusCode.ServiceUnavailable));

        var now = DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(0, ManagementFixtureRowCount).Skip(offset).Take(limit)
            .Select(index => new SecretManagementHistoryEntry(
                index == ManagementFixtureRowCount - 1 ? SecretAccessOperation.AddVersion : SecretAccessOperation.Use, now.AddMinutes(-index)))
            .ToArray();
        return Task.FromResult<SecretManagementHistoryPage?>(new(secretId, rows, limit, offset, offset + rows.Length < ManagementFixtureRowCount));
    }

    private bool UseSecretManagementFixture(string projectId, Guid secretId)
        => secretId == ManagementFixtureSecretId
            && ProjectContext.Matches(projectId, ProjectContext.DefaultProjectId)
            && QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("secretManagementFixture", out var enabled)
            && enabled == "true";

    private void CheckInventoryPermission(string projectId)
    {
        if (Profile != DashboardBrowserTestProfile.InventoryPermissions) return;
        var reads = _inventoryPermissionReads.GetValueOrDefault(projectId) + 1;
        _inventoryPermissionReads[projectId] = reads;
        if (projectId == "dashboard-test-restricted" || (projectId == "dashboard-test-revoked" && reads > 1))
            throw new HttpRequestException("Synthetic inventory permission denied.", null, System.Net.HttpStatusCode.Forbidden);
        if (projectId == "dashboard-test-unavailable" || (projectId == "dashboard-test-transient" && reads > 1))
            throw new InvalidOperationException("API 回應 500 InternalServerError。",
                new HttpRequestException("Synthetic inventory service unavailable.", null, System.Net.HttpStatusCode.InternalServerError));
    }

    public Task<EffectiveRightsResult> GetEffectiveRightsAsync(
        string projectId,
        IReadOnlyList<string> rights,
        string? resourceType,
        string? resourceId,
        CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("secretRightsRecovery") && resourceType == "Secret" &&
            resourceId == InventoryLoadId("78930000", 500).ToString("D") && Interlocked.Increment(ref _secretRightsRecoveryReads) == 1)
            return Task.FromException<EffectiveRightsResult>(new HttpRequestException("SYNTHETIC-RIGHTS-DIAGNOSTIC", null, HttpStatusCode.ServiceUnavailable));

        return Task.FromResult(new EffectiveRightsResult(
            projectId,
            "browser-test-user",
            new SecurityRevisionVector(4, 7, 9, 3),
            rights.Select(right => new EffectiveRightDecision(
                right,
                !string.Equals(right, "secret.reveal", StringComparison.OrdinalIgnoreCase) &&
                    (!UseFileDeleteFixture() || right != "delete" || projectId == DownloadFixtureProject),
                resourceType is null ? "Project" : "Resource",
                [$"policy:{projectId}:{right}"],
                string.Equals(right, "secret.reveal", StringComparison.OrdinalIgnoreCase)
                    ? "Explicit deny keeps secret material non-observable."
                    : "The current project policy grants this right.")).ToArray()));
    }

    public Task<EffectiveRightsResult?> GetCurrentProjectRightsAsync(string projectId, IReadOnlyList<string> rights,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_environment.IsEnvironment("Testing") ||
            !QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("currentProjectRightsFixture", out var mode) || mode.ToString() is not ("missing" or "forbidden"))
        {
            return Task.FromResult<EffectiveRightsResult?>(null);
        }

        if (projectId == "dashboard-test-secondary" && mode == "forbidden")
            throw new HttpRequestException("Synthetic project rights unavailable.", null, HttpStatusCode.Forbidden);
        if (projectId != "dashboard-test") return Task.FromResult<EffectiveRightsResult?>(null);

        var decisions = rights.Select(right =>
        {
            var allowed = string.Equals(right, "read", StringComparison.OrdinalIgnoreCase);
            return new EffectiveRightDecision(right, allowed, allowed ? "Project" : "DefaultDeny",
                ["synthetic-policy-anchor-hidden"], allowed
                    ? "Allowed at Project tier. 2 policy-derived and 1 explicit rule(s) were evaluated."
                    : "Denied at DefaultDeny tier; deny wins within the selected tier. No applicable rule was found.");
        }).ToArray();
        return Task.FromResult<EffectiveRightsResult?>(new(projectId, account.UserId.ToString("D"), new(41, 57, 69, 83), decisions));
    }

    public async Task<EffectiveRightsResult> GetEffectiveRightsAsync(string projectId, IReadOnlyList<string> rights, string? resourceType, string? resourceId,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        var result = await GetEffectiveRightsAsync(projectId, rights, resourceType, resourceId, cancellationToken);
        return result with { PrincipalId = account.UserId.ToString("D") };
    }

    public Task<StepUpAuthorizationResult> GetStepUpRequirementAsync(
        StepUpOperationClass operation,
        string purpose,
        string? resourceType,
        string? resourceId,
        CancellationToken cancellationToken)
        => Task.FromResult(StepUpRiskPolicy.Describe(operation));

    public Task<StepUpAuthorizationResult> GetStepUpRequirementAsync(StepUpOperationClass operation, string purpose, string? resourceType, string? resourceId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetStepUpRequirementAsync(operation, purpose, resourceType, resourceId, cancellationToken);

    public Task<PagedResult<MemoryListItemResult>> GetMemoriesAsync(MemoryListRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        if (IsFixtureEnabled("inventoryRetryFixture") && request.Page == 2 &&
            Interlocked.Increment(ref _memoryInventoryPageFailureReads) == 1)
            return Task.FromException<PagedResult<MemoryListItemResult>>(
                new HttpRequestException("Synthetic inventory page failure", null, HttpStatusCode.ServiceUnavailable));

        if (IsFixtureEnabled("memoryReadRecoveryFixture") && request.Query == "synthetic search" &&
            Interlocked.Increment(ref _memoryQueryFailureFixtureReads) == 1)
            return Task.FromException<PagedResult<MemoryListItemResult>>(
                new HttpRequestException("Synthetic list failure", null, HttpStatusCode.ServiceUnavailable));

        var memories = BuildMemories().AsEnumerable();
        if (IsFixtureEnabled("memorySummaryMode") && request.QueryMode == MemoryQueryMode.SummaryOnly)
        {
            memories = [CreateMemory(0, "load-summary-001", "LOAD-SUMMARY-001", "Synthetic read-only shared summary.", true)];
        }

        if (!string.IsNullOrWhiteSpace(request.ProjectId))
        {
            memories = memories.Where(document => string.Equals(document.ProjectId, request.ProjectId, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(request.ProjectQuery))
        {
            memories = memories.Where(document => document.ProjectId.Contains(request.ProjectQuery, StringComparison.OrdinalIgnoreCase));
        }

        var load = IsFixtureEnabled("inventoryLoad");
        if (load)
        {
            memories = memories.Where(document => (request.Scope is null || document.Scope == request.Scope) &&
                (request.MemoryType is null || document.MemoryType == request.MemoryType) &&
                (request.Status is null || document.Status == request.Status) &&
                (request.SourceType is null || document.SourceType == request.SourceType) &&
                (request.Tag is null || document.Tags.Contains(request.Tag, StringComparer.OrdinalIgnoreCase)) &&
                (ContainsLoadText(document.Title, request.Query) || ContainsLoadText(document.Content, request.Query) ||
                    ContainsLoadText(document.SourceRef, request.Query)));
        }
        var items = memories.Select(document => new MemoryListItemResult(
            document.Id,
            document.ProjectId,
            document.ExternalKey,
            document.Scope,
            document.MemoryType,
            document.Title,
            document.Summary,
            document.SourceType,
            document.SourceRef,
            document.Tags,
            document.Importance,
            document.Confidence,
            document.Version,
            document.Status,
            document.UpdatedAt,
            document.IsReadOnly)).ToArray();

        if (load) return Task.FromResult(InventoryPage(items, request.Page, request.PageSize));
        return Task.FromResult(new PagedResult<MemoryListItemResult>(
            items,
            request.Page,
            request.PageSize,
            items.Length));
    }

    public Task<IReadOnlyList<ConversationCheckpointSearchResult>> SearchConversationCheckpointsAsync(ConversationCheckpointSearchRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        if (!IsFixtureEnabled("memoryCheckpointFallback"))
            return Task.FromResult<IReadOnlyList<ConversationCheckpointSearchResult>>([]);

        if (request.Query == "checkpoint-fallback-timeout")
            return Task.FromException<IReadOnlyList<ConversationCheckpointSearchResult>>(
                new HttpRequestException("Synthetic checkpoint lookup timeout", null, HttpStatusCode.ServiceUnavailable));

        if (request.Query != "checkpoint-fallback-match")
            return Task.FromResult<IReadOnlyList<ConversationCheckpointSearchResult>>([]);

        var now = DateTimeOffset.UtcNow;
        var rows = new[]
        {
            new ConversationCheckpointSearchResult(
                Guid.Parse("aac00000-0000-0000-0000-000000000001"),
                Guid.Parse("aac00000-0000-0000-0000-000000000002"),
                "CHECKPOINT-CONVERSATION-" + new string('C', 128), "checkpoint-turn", "ContextHub", "ContextHub",
                "checkpoint-task", "Codex", ConversationEventType.SessionCheckpoint, ConversationSourceKind.AgentSupplemental,
                "synthetic-fixture", "暫存原文 CHECKPOINT-EXCERPT-" + new string('A', 128), now,
                "checkpoint-only", 0, null, null, ""),
            new ConversationCheckpointSearchResult(
                Guid.Parse("aac00000-0000-0000-0000-000000000003"),
                Guid.Parse("aac00000-0000-0000-0000-000000000002"),
                "CHECKPOINT-CONVERSATION-FAILED", "checkpoint-failed-turn", "ContextHub", "ContextHub",
                "checkpoint-task", "Codex", ConversationEventType.TurnCompleted, ConversationSourceKind.AgentSupplemental,
                "synthetic-fixture", "CHECKPOINT-FAILED-EXCERPT", now,
                "promotion-failed", 1, ConversationPromotionStatus.Failed, null, "CheckpointError-" + new string('W', 144))
        };
        return Task.FromResult<IReadOnlyList<ConversationCheckpointSearchResult>>(rows.Take(request.Limit).ToArray());
    }

    public Task<IReadOnlyList<ChatGptProposalResult>> GetChatGptProposalsAsync(ChatGptProposalListRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => IsProposalRecoveryFixture() ? ReadProposalRecovery(request)
            : Task.FromResult<IReadOnlyList<ChatGptProposalResult>>(IsDomainLoad("proposals") ? ReadProposalLoad(request) : [
            new ChatGptProposalResult(
                Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
                "memory_upsert",
                ChatGptProposalStatus.Pending,
                request.ProjectId ?? ProjectContext.DefaultProjectId,
                request.ProjectId ?? ProjectContext.DefaultProjectId,
                "ChatGPT proposed memory",
                "Pending write proposal from ChatGPT gateway.",
                """{"externalKey":"chatgpt:test","title":"ChatGPT proposed memory"}""",
                "chatgpt-test-user",
                "chatgpt-test@example.invalid",
                "ChatGPT Test User",
                null,
                string.Empty,
                DateTimeOffset.UtcNow.AddMinutes(-12),
                DateTimeOffset.UtcNow.AddMinutes(-4))
        ]);

    public Task<ChatGptProposalResult> ApproveChatGptProposalAsync(Guid id, string note, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => IsProposalRecoveryFixture() ? DecideProposalRecovery(id, approve: true) : Task.FromResult(new ChatGptProposalResult(
            id,
            "memory_upsert",
            ChatGptProposalStatus.Applied,
            ProjectContext.DefaultProjectId,
            ProjectContext.DefaultProjectId,
            "ChatGPT proposed memory",
            note,
            """{"externalKey":"chatgpt:test"}""",
            "chatgpt-test-user",
            "chatgpt-test@example.invalid",
            "ChatGPT Test User",
            Guid.NewGuid(),
            string.Empty,
            DateTimeOffset.UtcNow.AddMinutes(-12),
            DateTimeOffset.UtcNow));

    public Task<ChatGptProposalResult> RejectChatGptProposalAsync(Guid id, string note, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => IsProposalRecoveryFixture() ? DecideProposalRecovery(id, approve: false)
            : Task.FromResult(RecordDomainDismissal("proposals", id, new ChatGptProposalResult(
            id,
            "memory_upsert",
            ChatGptProposalStatus.Rejected,
            IsDomainLoad("proposals") ? InventoryLoadProject : ProjectContext.DefaultProjectId,
            IsDomainLoad("proposals") ? InventoryLoadProject : ProjectContext.DefaultProjectId,
            "ChatGPT proposed memory",
            note,
            """{"externalKey":"chatgpt:test"}""",
            "chatgpt-test-user",
            "chatgpt-test@example.invalid",
            "ChatGPT Test User",
            null,
            note,
            DateTimeOffset.UtcNow.AddMinutes(-12),
            DateTimeOffset.UtcNow)));

    public Task<MemoryGraphResult> GetMemoryGraphAsync(MemoryGraphRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetMemoryGraphAsync(request, cancellationToken);

    public Task<MemoryGraphResult> GetMemoryGraphAsync(MemoryGraphRequest request, CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("graphRefreshFailure") && request.MaxNodes == 119)
            throw new HttpRequestException("圖譜替身原始診斷 GRAPH_FIXTURE_UNAVAILABLE", null, HttpStatusCode.ServiceUnavailable);

        var candidates = FilterGraphMemories(request, BuildMemories()).ToArray();
        if (candidates.Length == 0)
        {
            return Task.FromResult(new MemoryGraphResult([], [], new MemoryGraphStatsResult(0, 0, 0, false)));
        }

        var maxNodes = Math.Clamp(request.MaxNodes, 1, 120);
        var ordered = !string.IsNullOrWhiteSpace(request.Query)
            ? candidates
                .OrderByDescending(memory => memory.Title.Contains(request.Query, StringComparison.OrdinalIgnoreCase) ? 3 : 0)
                .ThenByDescending(memory => memory.Summary.Contains(request.Query, StringComparison.OrdinalIgnoreCase) ? 2 : 0)
                .ThenByDescending(memory => memory.Importance)
                .ThenByDescending(memory => memory.UpdatedAt)
                .ToArray()
            : candidates
                .OrderByDescending(memory => memory.Importance)
                .ThenByDescending(memory => memory.UpdatedAt)
                .ToArray();
        var nodes = ordered.Take(maxNodes).ToArray();
        var seedCount = request.GraphMode == MemoryGraphMode.ProjectFull ? 0 : Math.Min(nodes.Length, Profile == DashboardBrowserTestProfile.Dense ? 2 : 1);
        var seedIds = nodes.Take(seedCount).Select(node => node.Id).ToArray();
        var edges = BuildGraphEdges(nodes, seedIds, request.IncludeSimilarity).ToArray();
        var explicitCounts = BuildEdgeCounts(edges, "explicit");
        var similarityCounts = BuildEdgeCounts(edges, "similar");

        return Task.FromResult(new MemoryGraphResult(
            nodes.Select(node => new MemoryGraphNodeResult(
                    node.Id,
                    node.Title,
                    node.Summary,
                    node.ProjectId,
                    node.MemoryType,
                    node.Scope,
                    node.Status,
                    node.Tags,
                    node.SourceType,
                    node.SourceRef,
                    node.UpdatedAt,
                    node.Importance,
                    node.Confidence,
                    node.IsReadOnly,
                    null,
                    "https://example.com/favicon.ico",
                    node.SourceType,
                    explicitCounts.GetValueOrDefault(node.Id),
                    similarityCounts.GetValueOrDefault(node.Id)))
                .ToArray(),
            edges,
            new MemoryGraphStatsResult(
                seedCount,
                nodes.Length,
                edges.Length,
                candidates.Length > nodes.Length,
                candidates.Length > nodes.Length ? $"Graph capped at {maxNodes} nodes. Add filters to reduce the browser-test dataset." : null)));
    }

    public Task<IReadOnlyList<ProjectSuggestionResult>> GetMemoryProjectsAsync(string? query, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetMemoryProjectsAsync(query, limit, cancellationToken);

    public Task<IReadOnlyList<ProjectSuggestionResult>> GetMemoryProjectsAsync(string? query, int limit, CancellationToken cancellationToken)
    {
        var projects = BuildMemories()
            .Where(memory => !string.Equals(memory.ProjectId, "shared", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(memory.ProjectId, "user", StringComparison.OrdinalIgnoreCase))
            .GroupBy(memory => memory.ProjectId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ProjectSuggestionResult(group.Key, group.Count()))
            .AsEnumerable();

        if (!string.IsNullOrWhiteSpace(query))
        {
            projects = projects.Where(project => project.ProjectId.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        return Task.FromResult<IReadOnlyList<ProjectSuggestionResult>>(projects
            .OrderByDescending(project => project.ItemCount)
            .ThenBy(project => project.ProjectId, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 20))
            .ToArray());
    }

    public Task<PagedResult<MemoryRevisionResult>?> GetMemoryRevisionsAsync(string projectId, Guid memoryId, int page, int pageSize, CancellationToken cancellationToken)
    {
        var document = BuildMemories().SingleOrDefault(memory => memory.Id == memoryId && ProjectContext.Matches(memory.ProjectId, projectId));
        if (document is null) return Task.FromResult<PagedResult<MemoryRevisionResult>?>(null);
        var revisions = BuildMemoryRevisions(document);
        return Task.FromResult<PagedResult<MemoryRevisionResult>?>(new(
            revisions.Skip((page - 1) * pageSize).Take(pageSize).ToArray(), page, pageSize, revisions.Length));
    }

    public Task<MemoryRevisionBodyResult?> GetMemoryRevisionAsync(string projectId, Guid memoryId, Guid revisionId, CancellationToken cancellationToken)
    {
        var document = BuildMemories().SingleOrDefault(memory => memory.Id == memoryId && ProjectContext.Matches(memory.ProjectId, projectId));
        var revision = document is null ? null : BuildMemoryRevisions(document).SingleOrDefault(item => item.Id == revisionId);
        if (document is null || revision is null) return Task.FromResult<MemoryRevisionBodyResult?>(null);
        return Task.FromResult<MemoryRevisionBodyResult?>(new(revision.Id, document.Id, document.ProjectId, revision.Version,
            revision.Title, $"歷史版本內容 {revision.Version}", revision.Summary, "{}", revision.ChangedBy, revision.CreatedAt));
    }

    private MemoryRevisionResult[] BuildMemoryRevisions(MemoryDocument document)
        => Enumerable.Range(1, Profile == DashboardBrowserTestProfile.Dense ? 7 : 1)
            .Select(index =>
            {
                var revisionId = document.Id.ToByteArray();
                revisionId[0] ^= (byte)index;
                return new MemoryRevisionResult(
                    new Guid(revisionId),
                    document.Version - (index - 1),
                    $"{document.Title} v{index}",
                    $"{document.Summary} / revision {index}",
                    index == 1 ? "update" : "refresh-shared-summary-layer",
                    IsFixtureEnabled("graphNamedDates")
                        ? DomainLoadDate.AddMinutes(-index)
                        : DateTimeOffset.UnixEpoch.AddHours(-index));
            })
            .ToArray();

    public Task<MemoryDetailsResult?> GetMemoryDetailsAsync(Guid id, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetMemoryDetailsCoreAsync(id, account, cancellationToken);

    public Task<MemoryDetailsResult?> GetMemoryDetailsAsync(Guid id, CancellationToken cancellationToken)
        => GetMemoryDetailsCoreAsync(id, null, cancellationToken);

    private Task<MemoryDetailsResult?> GetMemoryDetailsCoreAsync(Guid id, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("memoryReadRecoveryFixture") && Interlocked.Increment(ref _memoryDetailFailureFixtureReads) == 1)
            return Task.FromException<MemoryDetailsResult?>(
                new HttpRequestException("Synthetic detail failure", null, HttpStatusCode.ServiceUnavailable));

        var memories = BuildMemories();
        var document = IsMemoryEditReadbackFixture
            ? ReadMemoryEditFixtureDetails(id, account, cancellationToken)
            : memories.FirstOrDefault(memory => memory.Id == id);
        if (document is null && !IsMemoryEditReadbackFixture && !IsFixtureEnabled("inventoryLoad")) document = memories.FirstOrDefault();
        if (document is null)
        {
            return Task.FromResult<MemoryDetailsResult?>(null);
        }

        if (IsFixtureEnabled("memoryExactReadback") && document.ExternalKey == "load-memory-500" &&
            Interlocked.Increment(ref _lastMemoryReadFailures) == 1)
            return Task.FromException<MemoryDetailsResult?>(
                new HttpRequestException("Synthetic memory readback error", null, HttpStatusCode.ServiceUnavailable));

        var chunkText = Profile == DashboardBrowserTestProfile.Dense
            ? string.Join(Environment.NewLine, Enumerable.Range(1, 8).Select(index => $"Dense chunk line {index}: shared summary, project isolation, and runtime layout verification payload {index}."))
            : "這是一個示範 chunk。";

        var sourceContext = new MemorySourceContextResult(
            Guid.Parse("a1000000-0000-0000-0000-000000000001"),
            "Browser Test Source",
            "cursor-demo",
            "v1",
            "https://example.com/docs/context-hub",
            DateTimeOffset.UtcNow.AddMinutes(-45),
            DateTimeOffset.UtcNow.AddMinutes(-30),
            ["browser-tests", "graph-page"]);
        if (IsFixtureEnabled("sourceContextLocale"))
        {
            sourceContext = document.ExternalKey is "load-memory-001" or "load-memory-500"
                ? new(null, " ", null, null, string.Empty, null, null, [])
                : sourceContext with
                {
                    ConnectorName = "來源 Connector " + new string('W', 144),
                    SourceVersion = "release-" + new string('v', 144),
                    OriginPathOrUrl = "https://example.com/source/" + new string('a', 144),
                    LastSuccessfulSyncAt = DomainLoadDate
                };
        }

        return Task.FromResult<MemoryDetailsResult?>(new MemoryDetailsResult(
            document,
            BuildMemoryRevisions(document),
            Enumerable.Range(0, Profile == DashboardBrowserTestProfile.Dense ? 5 : 1)
                .Select(index => new MemoryChunkResult(
                    Guid.NewGuid(),
                    ChunkKind.Document,
                    index,
                    chunkText,
                    "{\"kind\":\"demo\"}",
                    DateTimeOffset.UtcNow.AddHours(-4),
                    [
                        new MemoryVectorResult(
                            Guid.NewGuid(),
                            Profile == DashboardBrowserTestProfile.Dense
                                ? "intfloat/multilingual-e5-large-with-super-long-model-key-for-layout-validation"
                                : "intfloat/multilingual-e5-small",
                            Profile == DashboardBrowserTestProfile.Dense ? 768 : 384,
                            "Active",
                            DateTimeOffset.UtcNow.AddHours(-4))
                    ]))
                .ToArray(),
            [
                new MemoryLinkResult(
                    Guid.Parse("b1000000-0000-0000-0000-000000000001"),
                    document.Id,
                    BuildMemories().FirstOrDefault(memory => memory.Id != document.Id)?.Id ?? document.Id,
                    "related",
                    DateTimeOffset.UtcNow.AddHours(-6))
            ],
            null,
            sourceContext));
    }

    private int _memoryEditVersionOffset;

    public Task<MemoryDocument?> GetMemoryForEditAsync(string projectId, Guid memoryId, CancellationToken cancellationToken,
        DashboardExportAccount? account = null)
    {
        if (IsMemoryEditReadbackFixture)
        {
            return Task.FromResult<MemoryDocument?>(ReadMemoryEditFixture(memoryId, projectId, account, cancellationToken));
        }

        var document = BuildMemories().SingleOrDefault(memory =>
            memory.Id == memoryId && ProjectContext.Matches(memory.ProjectId, projectId));
        return Task.FromResult(document is null || _memoryEditVersionOffset == 0
            ? document : document with { Version = document.Version + _memoryEditVersionOffset, Title = "其他編輯者的版本" });
    }

    public async Task<MemoryEditReceipt> ApplyMemoryEditAsync(MemoryEditCommand command, CancellationToken cancellationToken,
        DashboardExportAccount? account = null)
    {
        if (IsMemoryEditReadbackFixture)
        {
            return ApplyMemoryEditFixture(command, account, cancellationToken);
        }

        if (!QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
            .TryGetValue("memoryEditFixture", out var enabled) || !bool.TryParse(enabled.ToString(), out var active) || !active)
            throw new NotSupportedException("Versioned memory edits are unavailable in this test profile.");

        var document = await GetMemoryForEditAsync(command.ProjectId, command.MemoryId, cancellationToken, account);
        if (document is null) throw new InvalidOperationException("The synthetic memory edit target is unavailable.");
        _memoryEditVersionOffset++;
        throw new SafeEditConflictException(SafeEditConflictCodes.StaleReadVersion, document.Version + 1);
    }

    public Task<MemoryTransferDownloadResult> ExportMemoriesAsync(MemoryExportRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult(new MemoryTransferDownloadResult(
            "demo-export.json",
            "application/json",
            Convert.ToBase64String("{}"u8.ToArray()),
            Profile == DashboardBrowserTestProfile.Empty ? 0 : Profile == DashboardBrowserTestProfile.Dense ? 12 : 4,
            !string.IsNullOrWhiteSpace(request.Passphrase)));

    public Task<MemoryImportPreviewResult> PreviewMemoryImportAsync(MemoryImportRequest request, CancellationToken cancellationToken)
    {
        var sample = BuildMemories().FirstOrDefault() ?? CreateMemory(0, "demo-memory", "示範記憶", "示範記憶摘要", false);
        var conflicts = Profile == DashboardBrowserTestProfile.Empty
            ? []
            : Enumerable.Range(1, Profile == DashboardBrowserTestProfile.Dense ? 4 : 1)
                .Select(index => new MemoryImportConflictResult(
                    sample.ProjectId,
                    $"external-key-{index}",
                    sample.Id,
                    $"{sample.Title} existing {index}",
                    $"{sample.Title} incoming {index}",
                    sample.UpdatedAt))
                .ToArray();

        return Task.FromResult(new MemoryImportPreviewResult(
            Profile == DashboardBrowserTestProfile.Dense ? "context-hub-dense-browser-suite" : "test",
            Profile == DashboardBrowserTestProfile.Empty ? 0 : Profile == DashboardBrowserTestProfile.Dense ? 8 : 1,
            Profile == DashboardBrowserTestProfile.Empty ? 0 : 1,
            conflicts.Length,
            false,
            false,
            conflicts));
    }

    public Task<MemoryImportApplyResult> ApplyMemoryImportAsync(MemoryImportRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new MemoryImportApplyResult(
            Profile == DashboardBrowserTestProfile.Empty ? 0 : Profile == DashboardBrowserTestProfile.Dense ? 8 : 1,
            request.ForceOverwrite ? (Profile == DashboardBrowserTestProfile.Empty ? 0 : 2) : 0,
            BuildMemories().Take(Profile == DashboardBrowserTestProfile.Empty ? 0 : 2).Select(memory => memory.Id).ToArray()));

    public Task<IReadOnlyList<UserPreferenceResult>> GetPreferencesAsync(UserPreferenceKind? kind, bool includeArchived, int limit, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false)
    {
        if (IsFixtureEnabled("settingsNamedDates"))
        {
            var updated = new DateTimeOffset(2026, 11, 30, 23, 53, 42, TimeSpan.Zero);
            return Task.FromResult<IReadOnlyList<UserPreferenceResult>>(
                [new(Guid.Parse("a074b94c-efd3-4cbf-beec-5e1cb5db75a1"), "settings-import-fault-001",
                    default, "SYNTHETIC-EXISTING-PREFERENCE", "Synthetic existing content", "Browser test", [],
                    0.5m, 0.5m, MemoryStatus.Active, updated.AddDays(-1), updated)]);
        }

        if (IsDomainLoad("preferences") && IsFixtureEnabled("preferenceCatalogRecovery"))
            return ReadPreferenceCatalogAsync(kind, limit);

        var items = IsDomainLoad("preferences") ? PreferenceDomainLoad : BuildPreferences();
        if (IsPreferenceRecoveryFixture())
        {
            if (Interlocked.Exchange(ref _preferenceReadFailures, 0) == 1)
                return Task.FromException<IReadOnlyList<UserPreferenceResult>>(PreferenceUnavailable());

            if (_preferenceReadback is { } saved)
                items = items.Select(item => item.Id == saved.Id ? saved : item).ToArray();
        }
        if (kind.HasValue)
        {
            items = items.Where(item => item.Kind == kind.Value).ToArray();
        }

        return Task.FromResult<IReadOnlyList<UserPreferenceResult>>(items.Take(limit).ToArray());
    }

    public Task<IReadOnlyList<UserPreferenceResult>> ExportPreferencesAsync(int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetPreferencesAsync(null, includeArchived: true, limit, cancellationToken);

    public Task<UserPreferenceResult> UpsertPreferenceAsync(UserPreferenceUpsertRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false)
    {
        if (IsPreferenceRecoveryFixture())
        {
            if (Interlocked.Increment(ref _preferenceSaveAttempts) == 1)
                return Task.FromException<UserPreferenceResult>(PreferenceUnavailable());

            var item = _preferenceReadback ?? PreferenceDomainLoad.Single(item => item.Key == request.Key);
            _preferenceReadback = item with { Title = request.Title, Content = request.Content };
            Interlocked.Exchange(ref _preferenceReadFailures, 1);
            return Task.FromResult(_preferenceReadback);
        }

        if (IsFixtureEnabled("settingsRecovery") && request.Key == "settings-import-fault-500")
            throw new HttpRequestException("偏好替身原始診斷 SETTINGS_IMPORT_FIXTURE_UNAVAILABLE", null, HttpStatusCode.ServiceUnavailable);

        if (Profile == DashboardBrowserTestProfile.PreferenceMetadata)
        {
            var existing = MetadataPreferences.GetValueOrDefault(request.Key);
            var saved = new UserPreferenceResult(existing?.Id ?? Guid.NewGuid(), request.Key, request.Kind,
                request.Title, request.Content, request.Rationale,
                (request.Tags ?? []).Append("user-preference").Append(request.Kind.ToString())
                    .Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                request.Importance, request.Confidence, existing?.Status ?? MemoryStatus.Active,
                existing?.CreatedAt ?? DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            MetadataPreferences[request.Key] = saved;
            // This synthetic profile reports only numeric request fields to its owning browser-test fixture.
            Console.WriteLine("PREFERENCE_METADATA_TEST_REQUEST " + JsonSerializer.Serialize(new { request.Importance, request.Confidence }));
            return Task.FromResult(saved);
        }
        return Task.FromResult(new UserPreferenceResult(
            Guid.NewGuid(),
            request.Key,
            request.Kind,
            request.Title,
            request.Content,
            request.Rationale,
            request.Tags ?? [],
            0.95m,
            0.95m,
            MemoryStatus.Active,
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow));
    }

    public Task<UserPreferenceResult> ArchivePreferenceAsync(Guid id, bool archived, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false)
    {
        if (IsPreferenceRecoveryFixture())
        {
            var item = _preferenceReadback is { } saved && saved.Id == id
                ? saved
                : PreferenceDomainLoad.Single(item => item.Id == id);
            _preferenceReadback = item with { Status = archived ? MemoryStatus.Archived : MemoryStatus.Active };
            Interlocked.Exchange(ref _preferenceReadFailures, 1);
            if (archived && Interlocked.Increment(ref _preferenceArchiveAttempts) == 1)
                return Task.FromException<UserPreferenceResult>(PreferenceUnavailable());
            return Task.FromResult(_preferenceReadback);
        }

        return Task.FromResult(new UserPreferenceResult(
            id,
            "archived-preference",
            UserPreferenceKind.CommunicationStyle,
            "封存測試",
            "封存測試內容",
            "browser tests",
            ["archive"],
            0.8m,
            0.8m,
            archived ? MemoryStatus.Archived : MemoryStatus.Active,
            DateTimeOffset.UtcNow.AddDays(-2),
            DateTimeOffset.UtcNow));
    }

    public Task<IReadOnlyList<LogEntryResult>> SearchLogsAsync(LogQueryRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => Task.FromResult<IReadOnlyList<LogEntryResult>>(IsLogLoadFixture() ? SearchLogLoadFixture(request) : BuildLogs(DateTimeOffset.UtcNow));

    public Task<LogEntryResult?> GetLogAsync(long id, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => IsLogLoadFixture() ? ReadLogLoadFixtureAsync(id)
            : Task.FromResult<LogEntryResult?>(BuildLogs(DateTimeOffset.UtcNow).FirstOrDefault(log => log.Id == id)
                ?? BuildLogs(DateTimeOffset.UtcNow).FirstOrDefault());

    public Task<PagedResult<JobListItemResult>> GetJobsAsync(JobListRequest request, CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("inventoryLoad"))
        {
            if (IsFixtureEnabled("jobsReadbackFixture") && Interlocked.Exchange(ref _jobsReadbackListFailures, 0) == 1)
                return Task.FromException<PagedResult<JobListItemResult>>(JobsReadbackUnavailable());
            if (IsFixtureEnabled("jobsFilterRecovery") && request.Status == MemoryJobStatus.Failed &&
                Interlocked.Increment(ref _jobsFilterReads) is 1 or 3)
                return Task.FromException<PagedResult<JobListItemResult>>(JobsReadbackUnavailable());

            var pageRecovery = IsFixtureEnabled("jobsPageRecovery");
            var secondPageRead = pageRecovery && request.Page == 2 ? Interlocked.Increment(ref _jobsPageRecoveryReads) : 0;
            if (secondPageRead == 1)
                return Task.FromException<PagedResult<JobListItemResult>>(JobsReadbackUnavailable());

            var jobsInInventory = BuildJobLoad(pageRecovery
                ? new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero)
                : null);
            if (IsFixtureEnabled("jobsNamedDates"))
            {
                var created = new DateTimeOffset(2026, 11, 30, 23, 51, 57, TimeSpan.Zero);
                const int selectedFixtureIndex = 1;
                var dated = jobsInInventory[selectedFixtureIndex] with
                {
                    CreatedAt = created,
                    StartedAt = created.AddMinutes(6).AddSeconds(15),
                    CompletedAt = created.AddMinutes(10).AddSeconds(49)
                };
                jobsInInventory = [.. jobsInInventory.Take(selectedFixtureIndex), dated, .. jobsInInventory.Skip(selectedFixtureIndex + 1)];
            }
            if (secondPageRead > 1)
            {
                const int firstRowOfSecondPage = 25;
                var previousSuccess = Interlocked.CompareExchange(ref _jobsPageRecoveryFirstSuccessRead, secondPageRead, 0);
                var firstSuccess = previousSuccess == 0 ? secondPageRead : previousSuccess;
                jobsInInventory = [..jobsInInventory.Take(firstRowOfSecondPage), jobsInInventory[firstRowOfSecondPage] with
                {
                    PayloadJson = $$"""{"marker":"LOAD-JOB-026","firstSuccessfulPage2Read":{{firstSuccess}}}"""
                }, ..jobsInInventory.Skip(firstRowOfSecondPage + 1)];
            }
            var rows = _jobsReadback is { } queued
                ? jobsInInventory.Prepend(new JobListItemResult(queued.Id, queued.JobType, queued.Status, queued.PayloadJson,
                    queued.Error, queued.CreatedAt, queued.StartedAt, queued.CompletedAt, queued.ProjectId))
                : jobsInInventory;
            var matches = rows.Where(job => (request.Status is null || job.Status == request.Status) &&
                (request.JobType is null || job.JobType == request.JobType)).ToArray();
            return Task.FromResult(InventoryPage(matches, request.Page, request.PageSize));
        }
        var jobs = BuildJobs(DateTimeOffset.UtcNow);
        return Task.FromResult(new PagedResult<JobListItemResult>(jobs, request.Page, request.PageSize, jobs.Count));
    }

    public Task<EnqueueReindexResult> EnqueueReindexAsync(EnqueueReindexRequest request, CancellationToken cancellationToken)
        => IsFixtureEnabled("jobsReadbackFixture")
            ? EnqueueJobsReadbackFixtureAsync(request)
            : Task.FromResult(new EnqueueReindexResult(Guid.NewGuid(), MemoryJobStatus.Pending));

    public Task<JobResult> GetJobAsync(Guid id, DashboardExportAccount? account, CancellationToken cancellationToken)
        => ReadJobsReadbackFixtureAsync(id);

    public Task<EnqueueSummaryRefreshResult> EnqueueSummaryRefreshAsync(EnqueueSummaryRefreshRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => Task.FromResult(new EnqueueSummaryRefreshResult(Guid.NewGuid(), MemoryJobStatus.Pending));

    public Task<MaintenanceStatusResult> GetMaintenanceStatusAsync(CancellationToken cancellationToken)
        => Task.FromResult(IsFixtureEnabled("jobsMaintenanceFailedPhase")
            ? BuildInactiveMaintenanceStatus() with { Phase = MaintenancePhase.Failed }
            : IsFixtureEnabled("jobsNamedDates")
                ? BuildInactiveMaintenanceStatus() with
                {
                    Phase = MaintenancePhase.Scheduled,
                    EstimatedEndsAtUtc = new DateTimeOffset(2026, 12, 1, 0, 10, 45, TimeSpan.Zero)
                }
                : BuildInactiveMaintenanceStatus());

    public Task<MaintenanceStatusResult> ScheduleMaintenanceAsync(MaintenanceWindowRequest request, CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus() with
        {
            Phase = MaintenancePhase.Scheduled,
            Reason = request.Reason ?? "Maintenance",
            Message = request.Message ?? "Scheduled maintenance",
            RunId = Guid.NewGuid()
        });

    public Task<MaintenanceStatusResult> StartMaintenanceDrainAsync(Guid? runId, CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus() with { Phase = MaintenancePhase.Draining, RunId = runId ?? Guid.NewGuid() });

    public Task<MaintenanceStatusResult> StartMaintenanceAsync(Guid? runId, CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus() with { Phase = MaintenancePhase.Running, Active = true, RunId = runId ?? Guid.NewGuid() });

    public Task<MaintenanceStatusResult> CompleteMaintenanceAsync(Guid? runId, CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus() with { Phase = MaintenancePhase.Completed, RunId = runId });

    public Task<MaintenanceStatusResult> CancelMaintenanceAsync(Guid? runId, CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus() with { Phase = MaintenancePhase.Cancelled, RunId = runId });

    public Task<IReadOnlyList<MaintenanceRunResult>> GetMaintenanceRunsAsync(int limit, CancellationToken cancellationToken)
    {
        if (IsRetentionReadbackFixture()) return ReadRetentionFixtureHistoryAsync();

        var result = BuildRetentionResult(MemoryDataRetentionRunMode.Classify);
        return Task.FromResult<IReadOnlyList<MaintenanceRunResult>>(
        [
            new MaintenanceRunResult(
                result.RunId,
                MaintenanceRunType.MemoryDataRetention,
                MaintenanceRunStatus.Completed,
                result.StartedAtUtc,
                result.CompletedAtUtc,
                "browser-test",
                """{"mode":"Classify"}""",
                result.ResultJson,
                string.Empty)
        ]);
    }

    public Task<ProjectInformationResult?> GetProjectInformationAsync(
        string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => ProjectDetailsSaveMode is { } mode
            ? ReadProjectDetailsSaveFixtureAsync(projectId, account, mode, cancellationToken)
            : GetProjectInformationAsync(projectId, cancellationToken);

    public Task<ProjectInformationResult?> GetProjectInformationAsync(string projectId, CancellationToken cancellationToken)
        => ProjectDetailsSaveMode is not null
            ? Task.FromException<ProjectInformationResult?>(new UnauthorizedAccessException())
            : Task.FromResult(IsProjectDomainLoad() ? ReadProjectDomainFixture(includeInactive: true).Select(item => item.Information)
            .FirstOrDefault(item => ProjectContext.Matches(item.ProjectId, projectId)) :
            _projectInformation is not null && string.Equals(_projectInformation.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)
            ? _projectInformation
            : null);

    public Task<IReadOnlyList<ProjectInformationListItem>> GetProjectInformationProjectsAsync(
        bool includeInactive, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetProjectInformationProjectsAsync(includeInactive, cancellationToken);

    public Task<IReadOnlyList<ProjectInformationListItem>> GetProjectInformationProjectsAsync(bool includeInactive, CancellationToken cancellationToken)
    {
        if (IsProjectDomainLoad())
        {
            if (!includeInactive && IsFixtureEnabled("projectLifecycleInactiveListFailure") &&
                Interlocked.Increment(ref _activeProjectListFailureAttempts) == 1)
                return Task.FromException<IReadOnlyList<ProjectInformationListItem>>(
                    new HttpRequestException("Synthetic active project directory unavailable.", null, HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(ReadProjectDomainFixture(includeInactive));
        }
        IReadOnlyList<ProjectInformationListItem> projects =
        [
            new(new ProjectInformationResult(Guid.Parse("cccccccc-0000-0000-0000-000000000001"), "dashboard-test", "Dashboard test", "Dashboard UI test project information.", DateTimeOffset.UtcNow), 3),
            new(new ProjectInformationResult(Guid.Parse("cccccccc-0000-0000-0000-000000000002"), "dashboard-test-secondary", "Dashboard test secondary", "Secondary Dashboard UI test project information.", DateTimeOffset.UtcNow), 2),
            new(new ProjectInformationResult(Guid.Parse("cccccccc-0000-0000-0000-000000000003"), "Vital_AirMeet", "Vital AirMeet", "AirMeet parent project for cross-repo coordination.", DateTimeOffset.UtcNow), 8),
            new(new ProjectInformationResult(Guid.Parse("cccccccc-0000-0000-0000-000000000004"), "Vital_AirMeet_BackEnd", "AirMeet BackEnd", "BackEnd service contracts and persistence.", DateTimeOffset.UtcNow), 5),
            new(new ProjectInformationResult(Guid.Parse("cccccccc-0000-0000-0000-000000000005"), "Vital_AirMeet_Document", "AirMeet Document", "Authoritative product and contract documents.", DateTimeOffset.UtcNow), 4)
        ];
        if (Profile == DashboardBrowserTestProfile.InventoryPermissions)
        {
            projects = projects.Concat(new[] { "dashboard-test-restricted", "dashboard-test-revoked", "dashboard-test-unavailable", "dashboard-test-transient" }
                .Select(projectId => new ProjectInformationListItem(new ProjectInformationResult(Guid.NewGuid(), projectId, projectId, "Synthetic inventory permission regression.", DateTimeOffset.UnixEpoch), 0))).ToArray();
        }
        return Task.FromResult(projects);
    }

    public Task<ProjectInformationResult> UpsertProjectInformationAsync(
        ProjectInformationUpdateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => ProjectDetailsSaveMode is { } mode
            ? SaveProjectDetailsFixtureAsync(request, account, mode, cancellationToken)
            : UpsertProjectInformationAsync(request, cancellationToken);

    private const string ConversationAdjudicationFixtureProject = "dashboard-test";
    private static readonly ConversationAdjudicationCandidate ConversationAdjudicationFixtureCandidate = new(
        Guid.Parse("22222222-2222-4222-8222-222222222222"), ConversationAdjudicationFixtureProject, "SYNTHETIC-ADJUDICATION-RECONCILE",
        ConversationPromotionStatus.RequiresUserDecision, new string('a', 64), new string('b', 64), "ResolvedWithoutDelete", true, false);

    public Task<ConversationAdjudicationReviewPage> GetConversationAdjudicationPageAsync(string projectId, int offset,
        string? expectedInventoryToken, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsFixtureEnabled("adjudicationLabelRecovery") || projectId != ConversationAdjudicationFixtureProject ||
            account.SessionId is null || offset != 0 || expectedInventoryToken is not null)
            throw new NotSupportedException();

        if (Interlocked.Increment(ref _conversationAdjudicationPreviewReads) == 2)
            throw new HttpRequestException("SYNTHETIC-PREVIEW-PRIVATE-DETAIL", null, HttpStatusCode.Conflict);

        var candidate = ConversationAdjudicationFixtureCandidate;
        return Task.FromResult(new ConversationAdjudicationReviewPage(new(projectId, 1, 1, 0, 0, false, [candidate])
        {
            InventoryToken = new string('c', 64)
        }, new Dictionary<Guid, IReadOnlyList<ConversationAdjudicationAction>>
        {
            [candidate.InsightId] = [ConversationAdjudicationAction.Reconcile]
        }));
    }

    public Task<ConversationAdjudicationReceipt> ApplyConversationAdjudicationAsync(ConversationAdjudicationRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsFixtureEnabled("adjudicationLabelRecovery") || account.SessionId is null)
            throw new NotSupportedException();

        if (_conversationAdjudicationRequest is not null)
        {
            _conversationAdjudicationDuplicate = true;
            throw new InvalidOperationException("The fixture received a duplicate write.");
        }

        var candidate = ConversationAdjudicationFixtureCandidate;
        if (_conversationAdjudicationPreviewReads != 3 || request.InsightId != candidate.InsightId ||
            request.ExpectedEvidenceToken != candidate.EvidenceToken || request.ProjectId != candidate.ProjectId ||
            request.Action != ConversationAdjudicationAction.Reconcile || request.OperationId == Guid.Empty ||
            request.Reason != "Synthetic receipt test only." || request.GovernanceRunId != "synthetic-audit")
            throw new InvalidOperationException("The synthetic adjudication did not match the fixture.");

        _conversationAdjudicationRequest = request;
        _conversationAdjudicationAccount = account;
        throw new HttpRequestException("SYNTHETIC-APPLY-PRIVATE-DETAIL", null, HttpStatusCode.ServiceUnavailable);
    }

    public Task<ConversationAdjudicationReceiptLookupResult> ReadConversationAdjudicationReceiptAsync(ConversationAdjudicationRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsFixtureEnabled("adjudicationLabelRecovery") || _conversationAdjudicationDuplicate ||
            request != _conversationAdjudicationRequest || account != _conversationAdjudicationAccount)
            throw new NotSupportedException();

        var candidate = ConversationAdjudicationFixtureCandidate;
        var fingerprint = Interlocked.Increment(ref _conversationAdjudicationLookupReads) switch
        {
            1 => new string('d', 64),
            2 => candidate.EvidenceFingerprint,
            _ => throw new InvalidOperationException("The fixture received an extra receipt lookup.")
        };
        return Task.FromResult(new ConversationAdjudicationReceiptLookupResult(request.OperationId,
            new ConversationAdjudicationReceipt(
                request.OperationId, candidate.InsightId, candidate.ProjectId, nameof(ConversationAdjudicationAction.Reconcile), candidate.Classification,
                nameof(ConversationPromotionStatus.RequiresUserDecision), nameof(ConversationPromotionStatus.Skipped),
                request.Reason, request.GovernanceRunId, fingerprint, DateTimeOffset.UnixEpoch, false)));
    }

    public Task<ProjectInformationResult> UpsertProjectInformationAsync(ProjectInformationUpdateRequest request, CancellationToken cancellationToken)
    {
        if (ProjectDetailsSaveMode is not null)
            return Task.FromException<ProjectInformationResult>(new UnauthorizedAccessException());

        _projectInformation = new ProjectInformationResult(
            Guid.Parse("cccccccc-0000-0000-0000-000000000001"),
            request.ProjectId,
            string.IsNullOrWhiteSpace(request.DisplayName) ? request.ProjectId : request.DisplayName.Trim(),
            request.Description,
            DateTimeOffset.UtcNow);
        return Task.FromResult(_projectInformation);
    }

    public Task<ProjectInformationResult> UpdateProjectLifecycleAsync(
        ProjectLifecycleUpdateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => UpdateProjectLifecycleAsync(request, cancellationToken);

    public Task<ProjectInformationResult> UpdateProjectLifecycleAsync(ProjectLifecycleUpdateRequest request, CancellationToken cancellationToken)
    {
        var current = _projectInformation ?? new ProjectInformationResult(Guid.Parse("cccccccc-0000-0000-0000-000000000001"), request.ProjectId, request.ProjectId, string.Empty, DateTimeOffset.UtcNow);
        var archivedAt = request.Action == ProjectLifecycleAction.Archive ? DateTimeOffset.UtcNow : request.Action == ProjectLifecycleAction.Restore ? null : current.ArchivedAt;
        _projectInformation = current with
        {
            IsHidden = request.Action == ProjectLifecycleAction.Hide ? true : request.Action == ProjectLifecycleAction.Unhide ? false : current.IsHidden,
            ArchivedAt = archivedAt,
            SafeDeleteEligibleAt = archivedAt?.AddDays(7),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        return Task.FromResult(_projectInformation);
    }

    public Task<ProjectHierarchyResult> GetProjectChildrenAsync(
        string parentProjectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetProjectChildrenAsync(parentProjectId, cancellationToken);

    public Task<ProjectHierarchyResult> GetProjectChildrenAsync(string parentProjectId, CancellationToken cancellationToken)
    {
        var treeRecovery = IsProjectDomainLoad() && IsFixtureEnabled("projectTreeReadRecovery");
        if (treeRecovery && IsFixtureEnabled("projectTreeReadMixedFailure") && parentProjectId == "project-load-001" &&
            Interlocked.Increment(ref _topologyRootHierarchyReads) == 2)
        {
            return Task.FromException<ProjectHierarchyResult>(new HttpRequestException(null, null, HttpStatusCode.ServiceUnavailable));
        }
        if (treeRecovery && parentProjectId == "project-load-500" && Interlocked.Increment(ref _topologyLastHierarchyReads) == 2)
        {
            var status = IsFixtureEnabled("projectTreeReadDenied") ? HttpStatusCode.Forbidden : HttpStatusCode.ServiceUnavailable;
            return Task.FromException<ProjectHierarchyResult>(new HttpRequestException("SYNTHETIC-TREE-HIERARCHY-DIAGNOSTIC", null, status));
        }

        if (IsProjectDomainLoad() && IsFixtureEnabled("projectWorkspaceReadRecovery") && parentProjectId == "project-load-500" &&
            Interlocked.Increment(ref _projectWorkspaceHierarchyReads) == 1)
        {
            if (IsFixtureEnabled("projectMalformedHierarchy"))
                return Task.FromResult(new ProjectHierarchyResult(parentProjectId, null!, DateTimeOffset.UtcNow));
            return Task.FromException<ProjectHierarchyResult>(new HttpRequestException("SYNTHETIC-PROJECT-HIERARCHY-DIAGNOSTIC", null,
                System.Net.HttpStatusCode.ServiceUnavailable));
        }

        IReadOnlyList<string> children = (IsProjectDomainLoad(), parentProjectId) switch
        {
            (true, "project-load-001") => ["project-load-002", "project-load-499"],
            (true, "project-load-499") => ["project-load-500"],
            (true, "project-load-003") when treeRecovery => ["project-load-004"],
            (_, "dashboard-test") => ["dashboard-test-secondary"],
            (_, "Vital_AirMeet") => ["Vital_AirMeet_BackEnd", "Vital_AirMeet_Document"],
            _ => []
        };
        return Task.FromResult(new ProjectHierarchyResult(parentProjectId, children, DateTimeOffset.UtcNow));
    }

    public Task<ProjectHierarchyResult> SetProjectChildrenAsync(
        ProjectHierarchySetChildrenRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => SetProjectChildrenAsync(request, cancellationToken);

    public Task<ProjectHierarchyResult> SetProjectChildrenAsync(ProjectHierarchySetChildrenRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ProjectHierarchyResult(request.ParentProjectId, request.ChildProjectIds, DateTimeOffset.UtcNow));

    public Task<IReadOnlyList<DiscussionThreadResult>> GetDiscussionThreadsAsync(DiscussionThreadListRequest request, CancellationToken cancellationToken)
    {
        if (IsDomainLoad("discussions"))
        {
            if (request.Offset == 400 && IsFixtureEnabled("discussionBatchRecovery") &&
                Interlocked.Increment(ref _discussionLastBatchAttempts) == 1)
                return Task.FromException<IReadOnlyList<DiscussionThreadResult>>(DiscussionFixtureUnavailable());
            return Task.FromResult<IReadOnlyList<DiscussionThreadResult>>(DiscussionDomainLoad
                .Where(row => (request.ProjectId is null || row.ParticipantProjectIds.Contains(request.ProjectId, ProjectContext.IdentityComparer)) &&
                    (request.HostProjectId is null || ProjectContext.Matches(row.HostProjectId, request.HostProjectId)) &&
                    (request.Status is null || row.Status == request.Status))
                .Skip(request.Offset).Take(request.Limit).Select(ProjectDiscussionFixtureDates).ToArray());
        }
        return Task.FromResult<IReadOnlyList<DiscussionThreadResult>>(
            Enumerable.Range(1, 18)
                .Select(index => new DiscussionThreadResult(
                    Guid.Parse($"77000000-0000-0000-0000-{index:D12}"),
                    index % 3 == 0 ? "Vital_AirMeet_DriveApp" : index % 2 == 0 ? "Vital_AirMeet_Document" : "Vital_AirMeet_BackEnd",
                    $"API contract {index} 對齊",
                    index == 6 ? "Closed" : "Open",
                    ["Vital_AirMeet", index % 3 == 0 ? "Vital_AirMeet_DriveApp" : index % 2 == 0 ? "Vital_AirMeet_Document" : "Vital_AirMeet_BackEnd"],
                    index == 4 ? 0 : index == 5 ? 24 : index % 4,
                    DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddMinutes(-index)))
                .ToArray());
    }

    public Task<DiscussionThreadDetailResult?> GetDiscussionThreadAsync(Guid threadId, string readerProjectId, CancellationToken cancellationToken)
    {
        if (IsDomainLoad("discussions"))
        {
            var recovery = IsDiscussionRecoveryFixture() && threadId == DiscussionRecoveryThread;
            if (threadId == DiscussionRecoveryThread && IsFixtureEnabled("discussionDetailRecovery") &&
                Interlocked.Increment(ref _discussionInitialDetailAttempts) == 1)
                return Task.FromException<DiscussionThreadDetailResult?>(DiscussionFixtureUnavailable());
            if (recovery && Interlocked.Exchange(ref _discussionDetailFailures, 0) == 1)
                return Task.FromException<DiscussionThreadDetailResult?>(DiscussionFixtureUnavailable());
            var thread = DiscussionDomainLoad.SingleOrDefault(item => item.Id == threadId &&
                item.ParticipantProjectIds.Contains(readerProjectId, ProjectContext.IdentityComparer));
            if (thread is not null) thread = ProjectDiscussionFixtureDates(thread);
            var receiptRead = recovery && IsFixtureEnabled("discussionReceiptMismatch") && _discussionReplies.Count == 1
                ? Interlocked.Increment(ref _discussionReceiptMismatchReads)
                : 0;
            var readerScope = IsFixtureEnabled("discussionReaderScope");
            if (readerScope && receiptRead == 3)
                return Task.FromException<DiscussionThreadDetailResult?>(DiscussionFixtureUnavailable());
            var missingReceipt = receiptRead == 1;
            var archivedReceipt = missingReceipt && readerScope && IsFixtureEnabled("discussionReaderArchived");
            return Task.FromResult<DiscussionThreadDetailResult?>(thread is null ? null : new(
                thread.Id, thread.HostProjectId, thread.Title, readerScope && missingReceipt && !archivedReceipt ? "Closed" : thread.Status, thread.ParticipantProjectIds,
                [new(thread.Id, thread.HostProjectId, $"DETAIL {thread.Title}", thread.CreatedAt), .. (recovery && !missingReceipt ? _discussionReplies : [])],
                thread.CreatedAt, recovery && _discussionReplies.Count != 0 ? _discussionReplies[^1].CreatedAt : thread.UpdatedAt, readerProjectId,
                ArchivedAt: archivedReceipt ? DomainLoadDate : null));
        }
        var reader = string.IsNullOrWhiteSpace(readerProjectId) ? "Vital_AirMeet" : readerProjectId;
        var isAllReadThread = threadId == Guid.Parse("77000000-0000-0000-0000-000000000004");
        var isManyUnreadThread = threadId == Guid.Parse("77000000-0000-0000-0000-000000000005");
        var isClosedThread = threadId == Guid.Parse("77000000-0000-0000-0000-000000000006");
        var messages = Enumerable.Range(1, 24)
            .Select(index => new DiscussionMessageResult(
                Guid.Parse($"77000000-0000-0001-0000-{index:D12}"),
                isAllReadThread ? reader : isManyUnreadThread ? "Vital_AirMeet_BackEnd" : index % 2 == 0 ? "Vital_AirMeet" : "Vital_AirMeet_BackEnd",
                $"第 {index} 則 API contract 討論訊息，請確認部署順序與相容性。這段內容刻意保持較長，確保跨專案討論在長訊息下仍能換行、滾動並維持未讀標記可見。",
                DateTimeOffset.UtcNow.AddMinutes(-24 + index)))
            .ToArray();
        var unreadMessageIds = messages
            .Where(message => isManyUnreadThread || message.CreatedAt >= DateTimeOffset.UtcNow.AddMinutes(-4))
            .Where(message => !string.Equals(message.SenderProjectId, reader, StringComparison.OrdinalIgnoreCase))
            .Select(message => message.Id)
            .ToArray();

        return Task.FromResult<DiscussionThreadDetailResult?>(new DiscussionThreadDetailResult(
            threadId,
            "Vital_AirMeet_BackEnd",
            "API contract alignment",
            isClosedThread ? "Closed" : "Open",
            ["Vital_AirMeet", "Vital_AirMeet_BackEnd"],
            messages,
            DateTimeOffset.UtcNow.AddHours(-3),
            DateTimeOffset.UtcNow.AddMinutes(-5),
            reader,
            unreadMessageIds));
    }

    public Task<DiscussionThreadResult?> CloseDiscussionThreadAsync(Guid threadId, CancellationToken cancellationToken)
        => Task.FromResult<DiscussionThreadResult?>(new DiscussionThreadResult(
            threadId,
            "Vital_AirMeet_BackEnd",
            "API contract alignment",
            "Closed",
            ["Vital_AirMeet", "Vital_AirMeet_BackEnd"],
            0,
            DateTimeOffset.UtcNow.AddHours(-3),
            DateTimeOffset.UtcNow));

    public Task<DiscussionThreadResult?> SetDiscussionThreadArchivedAsync(Guid threadId, bool archived, CancellationToken cancellationToken)
        => Task.FromResult<DiscussionThreadResult?>(new DiscussionThreadResult(
            threadId,
            "Vital_AirMeet_BackEnd",
            "API contract alignment",
            "Closed",
            ["Vital_AirMeet", "Vital_AirMeet_BackEnd"],
            0,
            DateTimeOffset.UtcNow.AddHours(-3),
            DateTimeOffset.UtcNow,
            archived ? DateTimeOffset.UtcNow : null));

    public Task<DiscussionThreadResult?> AdvanceDiscussionThreadReadCursorAsync(Guid threadId, string readerProjectId, Guid lastReadMessageId, CancellationToken cancellationToken)
        => Task.FromResult<DiscussionThreadResult?>(new DiscussionThreadResult(
            threadId,
            "Vital_AirMeet_BackEnd",
            "API contract alignment",
            "Open",
            ["Vital_AirMeet", "Vital_AirMeet_BackEnd"],
            0,
            DateTimeOffset.UtcNow.AddHours(-3),
            DateTimeOffset.UtcNow));

    public Task<DiscussionThreadDetailResult> CreateDiscussionThreadAsync(DiscussionThreadCreateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new DiscussionThreadDetailResult(Guid.NewGuid(), request.HostProjectId, request.Title, "Open", request.ParticipantProjectIds, [new DiscussionMessageResult(Guid.NewGuid(), request.SenderProjectId, request.InitialMessage, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    public Task<DiscussionMessageResult> CreateDiscussionMessageAsync(DiscussionMessageCreateRequest request, CancellationToken cancellationToken)
        => IsDiscussionRecoveryFixture() ? WriteDiscussionRecoveryAsync(request)
            : Task.FromResult(new DiscussionMessageResult(Guid.NewGuid(), request.SenderProjectId, request.Content, DateTimeOffset.UtcNow));

    public Task<IReadOnlyList<ProjectWorkItemResult>> GetProjectWorkItemsAsync(ProjectWorkItemListRequest request, CancellationToken cancellationToken)
    {
        if (GetWorkItemLoadRows(request.ProjectId) is { } loadRows)
        {
            var recoveryOffset = GetWorkItemLoadMode() == WorkItemLoadMode.UnevenProjects ? 100 : 400;
            if (IsFixtureEnabled("workItemPageRecovery") && request.ProjectId == "dashboard-test" && request.Offset == recoveryOffset &&
                Interlocked.Increment(ref _workItemLastPageReads) == 1)
            {
                var status = IsFixtureEnabled("workItemPageDenied") ? HttpStatusCode.Forbidden : HttpStatusCode.ServiceUnavailable;
                return Task.FromException<IReadOnlyList<ProjectWorkItemResult>>(new HttpRequestException("SYNTHETIC-WORK-ITEM-PAGE-DIAGNOSTIC", null, status));
            }

            var filterTerm = request.Query?.Trim();
            return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>(loadRows
                .Where(row => request.IncludeArchived || !row.IsArchived)
                .Where(row => request.Status is null || row.Status == request.Status)
                .Where(row => request.ExcludeStatus is null || row.Status != request.ExcludeStatus)
                .Where(row => request.DefinitionState is null || row.DefinitionState == request.DefinitionState)
                .Where(row => string.IsNullOrEmpty(filterTerm) ||
                    row.Title.Contains(filterTerm, StringComparison.OrdinalIgnoreCase) ||
                    row.Description.Contains(filterTerm, StringComparison.OrdinalIgnoreCase) ||
                    row.Tags.Any(tag => tag.Contains(filterTerm, StringComparison.OrdinalIgnoreCase)))
                .Skip(request.Offset).Take(request.Limit).ToArray());
        }

        IReadOnlyList<ProjectWorkItemResult> rows = ReadChecklistFixture(request.ProjectId)
            ?? (ProjectContext.Matches(request.ProjectId, "dashboard-test")
                ? [new ProjectWorkItemResult(Guid.Parse("88000000-0000-0000-0000-000000000001"), "dashboard-test", "完成 Dashboard 驗證", "測試自訂專案代辦。", ["release", "ui"], [new(Guid.Parse("88000000-0000-0000-0000-000000000011"), "完成 API 測試", true, 0), new(Guid.Parse("88000000-0000-0000-0000-000000000012"), "完成瀏覽器測試", false, 1)], ProjectWorkItemStatus.InProgress, 80, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)
                {
                    DefinitionState = ProjectWorkItemDefinitionState.ReadyForDevelopment,
                    Revision = 1
                }]
                : []);
        var term = request.Query?.Trim();
        return Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>(rows.Where(row =>
            string.IsNullOrEmpty(term) || row.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            row.Description.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            row.Tags.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .Skip(request.Offset).Take(request.Limit).ToArray());
    }

    public async Task<ProjectWorkItemResult?> GetWorkItemForEditAsync(string projectId, Guid workItemId, CancellationToken cancellationToken)
        => GetWorkItemLoadRows(projectId) is { } loadRows
            ? loadRows.SingleOrDefault(item => item.Id == workItemId)
            : (await GetProjectWorkItemsAsync(new(projectId, IncludeArchived: true), cancellationToken)).SingleOrDefault(item => item.Id == workItemId);

    public Task<ProjectWorkItemResult> CreateProjectWorkItemAsync(ProjectWorkItemCreateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ProjectWorkItemResult(Guid.NewGuid(), request.ProjectId, request.Title, request.Description ?? string.Empty, request.Tags ?? [], (request.ChecklistItems ?? []).Select((content, index) => new ProjectWorkItemChecklistItemResult(Guid.NewGuid(), content, false, index)).ToArray(), ProjectWorkItemStatus.Pending, request.Priority, request.DueAt, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)
        {
            DefinitionState = request.DefinitionState
        });

    public Task<ProjectWorkItemResult> UpdateProjectWorkItemAsync(ProjectWorkItemUpdateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ProjectWorkItemResult(request.Id, "dashboard-test", request.Title ?? "更新後代辦", request.Description ?? string.Empty, request.Tags ?? [], [], request.Status ?? ProjectWorkItemStatus.InProgress, request.Priority ?? 0, request.DueAt, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, request.Status == ProjectWorkItemStatus.Completed ? DateTimeOffset.UtcNow : null));

    public Task<MemoryDataRetentionRunResult> RunMemoryDataRetentionAsync(MemoryDataRetentionRunRequest request, CancellationToken cancellationToken)
        => IsRetentionReadbackFixture()
            ? RunRetentionFixtureAsync(request)
            : Task.FromResult(BuildRetentionResult(request.Mode, request.PreviewLimit));

    public Task<IReadOnlyList<SourceConnectionResult>> GetSourcesAsync(SourceListRequest request, CancellationToken cancellationToken)
        => SourceContractScenario() is { } scenario ? ReadSourceContractFixtureAsync(request, scenario)
            : IsSourceLoadFixture() && IsFixtureEnabled("sourceCatalogRecovery") ? ReadSourceCatalogFixtureAsync(request)
            : IsSourceRecoveryFixture() && Interlocked.Exchange(ref _sourceRecoveryReadFailures, 0) == 1
            ? Task.FromException<IReadOnlyList<SourceConnectionResult>>(SourceRecoveryUnavailable())
            : Task.FromResult<IReadOnlyList<SourceConnectionResult>>(
                IsSourceLoadFixture() ? ListSourceLoadFixture(request) :
                Profile == DashboardBrowserTestProfile.Empty
                    ? []
                    :
                    [
                        new SourceConnectionResult(Guid.NewGuid(), request.ProjectId, "Local Repo", SourceKind.LocalRepo, true, """{"rootPath":"C:/Repositories/Example/ContextHub"}""", false, string.Empty, DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow)
                    ]);

    private static MaintenanceStatusResult BuildInactiveMaintenanceStatus()
        => new(
            MaintenancePhase.Inactive,
            false,
            string.Empty,
            string.Empty,
            null,
            null,
            null,
            null,
            string.Empty,
            15,
            0,
            []);

    private MemoryDataRetentionRunResult BuildRetentionResult(MemoryDataRetentionRunMode mode, int? previewLimit = null)
    {
        var now = DateTimeOffset.UtcNow;
        var thresholds = new MemoryDataRetentionPolicyThresholds(365, 180, 0, 0, 0.55m, 0.70m, previewLimit ?? 50, 90, 20, 5000);
        var autoDeleteCandidates = new[]
        {
            new MemoryDataRetentionCandidateResult(
                Guid.Parse("61000000-0000-0000-0000-000000000001"),
                ProjectContext.DefaultProjectId,
                "Expired connector cache fragment",
                MemoryType.Episode,
                MemoryStatus.Archived,
                0.20m,
                0.40m,
                now.AddDays(-420),
                0,
                0,
                MemoryRetentionRecommendedAction.Delete,
                ["archivedRetentionExpired", "lowImportance", "lowConfidence", "lowRecentHits", "lowLinkDegree"],
                [])
        };
        var reviewCandidates = new[]
        {
            new MemoryDataRetentionCandidateResult(
                Guid.Parse("61000000-0000-0000-0000-000000000002"),
                ProjectContext.DefaultProjectId,
                "Archived decision with links",
                MemoryType.Decision,
                MemoryStatus.Archived,
                0.90m,
                0.92m,
                now.AddDays(-500),
                2,
                3,
                MemoryRetentionRecommendedAction.Keep,
                ["archivedRetentionExpired"],
                ["highImportance", "highConfidence", "recentHits", "linkedMemory", "protectedType"])
        };
        var reviewCandidateCount = reviewCandidates.Length;
        if (IsDomainLoad("retention"))
        {
            var example = reviewCandidates[0];
            reviewCandidateCount = InventoryLoadCount;
            reviewCandidates = DomainRows(index => example with
            {
                MemoryId = InventoryLoadId("789e0000", index),
                Title = DomainLoadName("RETENTION", index)
            }).Take(thresholds.PreviewLimit).ToArray();
        }
        var deletedItems = mode == MemoryDataRetentionRunMode.ApplyAutoDelete ? autoDeleteCandidates.Length : 0;
        var resultJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            mode,
            autoDeleteCandidateCount = autoDeleteCandidates.Length,
            reviewCandidateCount,
            deletedItems,
            blockedReasons = new[] { "protectedType", "linkedMemory" },
            policyThresholds = thresholds
        }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        return new MemoryDataRetentionRunResult(
            Guid.NewGuid(),
            now.AddDays(-365),
            deletedItems,
            deletedItems,
            deletedItems,
            deletedItems,
            deletedItems,
            [ProjectContext.DefaultProjectId],
            mode == MemoryDataRetentionRunMode.PreviewDelete,
            mode,
            thresholds,
            autoDeleteCandidates.Length,
            reviewCandidateCount,
            autoDeleteCandidates,
            reviewCandidates,
            ["archivedRetentionExpired", "lowImportance", "lowConfidence"],
            ["protectedType", "linkedMemory"],
            now.AddSeconds(-2),
            now,
            resultJson);
    }

    public Task<SourceConnectionResult> CreateSourceAsync(SourceConnectionCreateRequest request, CancellationToken cancellationToken)
        => SourceContractScenario() is { } scenario
            ? CreateSourceContractFixtureAsync(request, scenario)
            : Task.FromResult(new SourceConnectionResult(Guid.NewGuid(), request.ProjectId, request.Name, request.SourceKind, request.Enabled, request.ConfigJson, !string.IsNullOrWhiteSpace(request.SecretJson), string.Empty, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    public Task<SourceConnectionResult> UpdateSourceAsync(SourceConnectionUpdateRequest request, CancellationToken cancellationToken)
        => SourceContractScenario() is { } scenario
            ? UpdateSourceContractFixtureAsync(request, scenario)
            : IsSourceRecoveryFixture() ? SaveSourceRecoveryFixtureAsync(request, cancellationToken)
            : Task.FromResult(new SourceConnectionResult(request.Id, request.ProjectId ?? ProjectContext.DefaultProjectId, request.Name ?? "Updated Source", SourceKind.LocalRepo, request.Enabled ?? true, request.ConfigJson ?? "{}", !string.IsNullOrWhiteSpace(request.SecretJson), string.Empty, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow));

    public Task<EnqueueSourceSyncResult> SyncSourceAsync(Guid id, SourceSyncRequest request, CancellationToken cancellationToken)
        => IsSourceRecoveryFixture()
            ? EnqueueSourceRecoveryFixtureAsync(id, request, cancellationToken)
            : Task.FromResult(new EnqueueSourceSyncResult(Guid.NewGuid(), MemoryJobStatus.Pending));

    public Task<IReadOnlyList<SourceSyncRunResult>> GetSourceRunsAsync(Guid id, string? projectId, CancellationToken cancellationToken)
    {
        if (SourceContractScenario() is not null)
            return Task.FromResult<IReadOnlyList<SourceSyncRunResult>>([]);
        ReleaseSourceRecoveryOperation(id);
        if (IsSourceLoadFixture() && IsFixtureEnabled("sourceDateProjection"))
        {
            var started = new DateTimeOffset(2026, 12, 2, 0, 5, 0, TimeSpan.Zero);
            return Task.FromResult<IReadOnlyList<SourceSyncRunResult>>(
                [new(Guid.NewGuid(), id, projectId ?? ProjectContext.DefaultProjectId, SourceSyncTrigger.Manual,
                    SourceSyncStatus.Failed, 8, 0, 0, 1, "before", "before", string.Empty, started, started.AddSeconds(12))]);
        }

        return Task.FromResult<IReadOnlyList<SourceSyncRunResult>>(
            [
                new SourceSyncRunResult(Guid.NewGuid(), id, projectId ?? ProjectContext.DefaultProjectId, SourceSyncTrigger.Manual, SourceSyncStatus.Completed, 8, 4, 1, 0, "before", "after", string.Empty, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(-4))
            ]);
    }

    public Task<IReadOnlyList<GovernanceFindingResult>> GetGovernanceFindingsAsync(GovernanceFindingListRequest request, CancellationToken cancellationToken)
        => GovernancePageFixtureFailure(request) is { } failure
            ? Task.FromException<IReadOnlyList<GovernanceFindingResult>>(failure)
            : IsGovernanceAnalysisFixture() && Interlocked.Exchange(ref _governanceReceiptReadFailures, 0) == 1
            ? Task.FromException<IReadOnlyList<GovernanceFindingResult>>(GovernanceFixtureUnavailable())
            : Task.FromResult<IReadOnlyList<GovernanceFindingResult>>(
                IsDomainLoad("governance") ? ReadFindingLoad(request) : Profile == DashboardBrowserTestProfile.Empty
                    ? []
                    :
                    [
                        new GovernanceFindingResult(Guid.NewGuid(), request.ProjectId, null, Guid.NewGuid(), null, GovernanceFindingType.ReindexRequired, GovernanceFindingStatus.Open, "需要重新索引：示範記憶", "目前向量資料未對齊。", "{}", "demo", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow)
                    ]);

    public Task<GovernanceAnalyzeResult> AnalyzeGovernanceAsync(GovernanceAnalyzeRequest request, CancellationToken cancellationToken)
        => IsGovernanceAnalysisFixture()
            ? AnalyzeGovernanceFixtureAsync(request)
            : Task.FromResult(Profile == DashboardBrowserTestProfile.Empty
                ? new GovernanceAnalyzeResult(request.ProjectId, 0, 0, DateTimeOffset.UtcNow)
                : new GovernanceAnalyzeResult(request.ProjectId, 1, 1, DateTimeOffset.UtcNow));

    public Task<GovernanceFindingResult> AcceptGovernanceFindingAsync(Guid id, CancellationToken cancellationToken)
        => IsGovernanceAnalysisFixture()
            ? AcceptGovernanceFixtureAsync(id)
            : Task.FromResult(new GovernanceFindingResult(id, ProjectContext.DefaultProjectId, null, Guid.NewGuid(), null, GovernanceFindingType.ReindexRequired, GovernanceFindingStatus.Accepted, "接受 finding", "accepted", "{}", "demo", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow));

    public Task<GovernanceFindingResult> DismissGovernanceFindingAsync(Guid id, CancellationToken cancellationToken)
        => Task.FromResult(RecordDomainDismissal("governance", id, new GovernanceFindingResult(id, ProjectContext.DefaultProjectId, null, Guid.NewGuid(), null, GovernanceFindingType.ReindexRequired, GovernanceFindingStatus.Dismissed, "忽略 finding", "dismissed", "{}", "demo", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow)));

    public Task<IReadOnlyList<EvaluationSuiteResult>> GetEvaluationSuitesAsync(string projectId, CancellationToken cancellationToken)
        => EvaluationCatalogFailure() is { } failure
            ? Task.FromException<IReadOnlyList<EvaluationSuiteResult>>(failure)
            : Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>(
            IsDomainLoad("evaluation") ? ReadSuiteFixture(projectId) : Profile == DashboardBrowserTestProfile.Empty
                ? []
                :
                [
                    new EvaluationSuiteResult(Guid.NewGuid(), projectId, "Browser Test Suite", "Demo suite", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow, [new EvaluationCaseResult(Guid.NewGuid(), Guid.NewGuid(), projectId, "Scenario", "demo query", [], ["demo-memory"], DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow)])
                ]);

    public Task<EvaluationSuiteResult> CreateEvaluationSuiteAsync(EvaluationSuiteCreateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new EvaluationSuiteResult(Guid.NewGuid(), request.ProjectId, request.Name, request.Description, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, []));

    public Task<EvaluationRunResult> RunEvaluationAsync(EvaluationRunRequest request, CancellationToken cancellationToken)
        => IsEvaluationRunFixture()
            ? RunEvaluationFixtureAsync(request, cancellationToken)
            : Task.FromResult(new EvaluationRunResult(Guid.NewGuid(), request.SuiteId, ProjectContext.DefaultProjectId, EvaluationRunStatus.Completed, "compact", request.QueryMode, request.UseSummaryLayer, request.TopK, 1m, 1m, 1m, 12.5d, string.Empty, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, []));

    public Task<EvaluationRunResult?> GetEvaluationRunAsync(Guid id, CancellationToken cancellationToken)
        => Task.FromResult<EvaluationRunResult?>(new EvaluationRunResult(id, Guid.NewGuid(), ProjectContext.DefaultProjectId, EvaluationRunStatus.Completed, "compact", MemoryQueryMode.CurrentOnly, false, 5, 1m, 1m, 1m, 10d, string.Empty, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, []));

    public Task<IReadOnlyList<SuggestedActionResult>> GetSuggestedActionsAsync(SuggestedActionListRequest request, CancellationToken cancellationToken)
        => InboxPageFixtureFailure(request) is { } failure
            ? Task.FromException<IReadOnlyList<SuggestedActionResult>>(failure)
            : IsInboxDecisionFixture() && Interlocked.Exchange(ref _inboxReceiptReadFailures, 0) == 1
            ? Task.FromException<IReadOnlyList<SuggestedActionResult>>(InboxFixtureUnavailable())
            : Task.FromResult<IReadOnlyList<SuggestedActionResult>>(
                IsDomainLoad("inbox") ? ReadActionLoad(request) : Profile == DashboardBrowserTestProfile.Empty
                    ? []
                    :
                    [
                        new SuggestedActionResult(Guid.NewGuid(), request.ProjectId, SuggestedActionType.ReindexProject, SuggestedActionStatus.Pending, "重新索引專案", "評測品質回退。", "{}", string.Empty, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, null)
                    ]);

    public Task<SuggestedActionMutationResult> AcceptSuggestedActionAsync(Guid id, CancellationToken cancellationToken)
        => IsInboxDecisionFixture()
            ? AcceptInboxDecisionFixtureAsync(id)
            : Task.FromResult(new SuggestedActionMutationResult(new SuggestedActionResult(id, ProjectContext.DefaultProjectId, SuggestedActionType.ReindexProject, SuggestedActionStatus.Executed, "重新索引專案", "已執行。", "{}", string.Empty, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), Guid.NewGuid()));

    public Task<SuggestedActionResult> DismissSuggestedActionAsync(Guid id, CancellationToken cancellationToken)
        => Task.FromResult(RecordDomainDismissal("inbox", id, new SuggestedActionResult(id, ProjectContext.DefaultProjectId, SuggestedActionType.ReindexProject, SuggestedActionStatus.Dismissed, "重新索引專案", "已忽略。", "{}", string.Empty, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, null)));

    public Task<IReadOnlyList<TenantResult>> GetTenantsAsync(bool includeArchived, int limit, CancellationToken cancellationToken)
    {
        TenantResult[] tenants = IsFixtureEnabled("securityNamedDates")
            ? [DemoTenant() with { UpdatedAt = DomainLoadDate.AddMinutes(5) }]
            : IsDomainLoad("security")
            ? [DemoTenant(), UnavailableSecurityTenant]
            : Profile == DashboardBrowserTestProfile.Empty ? [] : [DemoTenant()];

        return Task.FromResult<IReadOnlyList<TenantResult>>(tenants.Take(limit).ToArray());
    }

    public Task<TenantResult> CreateTenantAsync(TenantCreateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new TenantResult(Guid.NewGuid(), request.Slug, request.DisplayName, TenantStatus.Active, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    public Task<IReadOnlyList<TenantUserResult>> GetTenantUsersAsync(Guid tenantId, bool includeArchived, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<TenantUserResult>>(
            IsDomainLoad("security")
                ? tenantId == UnavailableSecurityTenant.Id
                    ? throw new InvalidOperationException("Synthetic tenant directory unavailable.")
                    : _createdSecurityUser is { } created && IsFixtureEnabled("securityCommandRecovery")
                        ? ReadUserLoad(tenantId).Prepend(created).ToArray()
                        : ReadUserLoad(tenantId)
                : Profile == DashboardBrowserTestProfile.Empty
                ? []
                :
                [
                    DemoUser(tenantId),
                    new TenantUserResult(Guid.Parse("73000000-0000-0000-0000-000000000002"), tenantId, "automation", "Automation Runner", "automation@example.com", TenantUserRole.Member, TenantUserStatus.Active, DateTimeOffset.UtcNow.AddHours(-6), DateTimeOffset.UtcNow.AddDays(-8), DateTimeOffset.UtcNow.AddDays(-8), DateTimeOffset.UtcNow.AddHours(-6))
                ]);

    public Task<TenantUserResult> CreateTenantUserAsync(TenantUserCreateRequest request, CancellationToken cancellationToken)
    {
        var user = new TenantUserResult(Guid.NewGuid(), request.TenantId, request.Username, request.DisplayName, request.Email,
            request.Role, TenantUserStatus.Active, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        if (IsFixtureEnabled("securityCommandRecovery"))
        {
            if (request.Username == "admin")
                throw new SecurityCommandValidationException(SecurityCommandValidationException.Translate("user", "User 'admin' already exists in this tenant.")!);
            _createdSecurityUser = user;
        }

        return Task.FromResult(user);
    }

    public Task<IReadOnlyList<TenantProjectGrantResult>> GetTenantProjectGrantsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var existing = new TenantProjectGrantResult(Guid.Parse("74000000-0000-0000-0000-000000000001"), tenantId, "ContextHub",
            true, true, true, DateTimeOffset.UtcNow.AddDays(-8), DateTimeOffset.UtcNow.AddHours(-1));
        if (IsFixtureEnabled("securityCommandRecovery") && _savedSecurityGrant is { } saved)
        {
            if (Interlocked.Increment(ref _securityGrantReadbackFailures) == 1)
                throw new InvalidOperationException("Synthetic grant readback failure.");
            return Task.FromResult<IReadOnlyList<TenantProjectGrantResult>>([existing, saved]);
        }

        return Task.FromResult<IReadOnlyList<TenantProjectGrantResult>>([existing]);
    }

    public Task<TenantProjectGrantResult> UpsertTenantProjectGrantAsync(TenantProjectGrantUpsertRequest request, CancellationToken cancellationToken)
    {
        var grant = new TenantProjectGrantResult(Guid.NewGuid(), request.TenantId, request.ProjectId, request.CanRead, request.CanWrite,
            request.CanManageTokens, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        if (IsFixtureEnabled("securityCommandRecovery"))
        {
            if (Interlocked.Increment(ref _securityGrantAttempts) == 1)
                throw new HttpRequestException("API 回應 409 Conflict：Synthetic grant conflict.", null, HttpStatusCode.Conflict);
            _savedSecurityGrant = grant;
        }

        return Task.FromResult(grant);
    }

    public Task<IReadOnlyList<ApiTokenResult>> GetApiTokensAsync(Guid tenantId, bool includeRevoked, CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("tokenExpirationSummary") && (IsDomainLoad("security") || IsDomainLoad("tokens")))
        {
            var tokens = ReadTokenLoad(tenantId).ToArray();
            tokens[0] = tokens[0] with { ExpiresAt = new DateTimeOffset(2031, 4, 26, 1, 15, 0, TimeSpan.Zero) };
            return Task.FromResult<IReadOnlyList<ApiTokenResult>>(tokens);
        }

        var denyRevokedFilter = IsFixtureEnabled("revokedTokenFilter", "forbidden");
        if (denyRevokedFilter || IsFixtureEnabled("revokedTokenFilter"))
            return Task.FromResult(ReadRevokedTokenFilter(tenantId, includeRevoked, denyRevokedFilter));

        if (IsFixtureEnabled("securityTokenReadbackFailure") && _createdSecurityToken is { } created && created.TenantId == tenantId)
        {
            if (Interlocked.Increment(ref _securityTokenReadbackFailures) == 1)
                throw new InvalidOperationException("Synthetic token readback failure after creation.");
            return Task.FromResult<IReadOnlyList<ApiTokenResult>>(ReadTokenLoad(tenantId).Prepend(created).ToArray());
        }

        return Task.FromResult<IReadOnlyList<ApiTokenResult>>(
            IsDomainLoad("security") || IsDomainLoad("tokens") ? ReadTokenLoad(tenantId) : Profile == DashboardBrowserTestProfile.Empty
                ? []
                :
                [
                    new ApiTokenResult(Guid.Parse("75000000-0000-0000-0000-000000000001"), tenantId, DemoUser(tenantId).Id, "Codex MCP", "外部 Codex 連線使用", "ctxh_9f7a1c", "4A2F", ["memory:read", "memory:write"], ["ContextHub"], null, null, DateTimeOffset.UtcNow.AddMinutes(-12), "203.0.113.42", "codex-mcp-client/1.0", DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow.AddMinutes(-12))
                ]);
    }

    public Task<ApiTokenCreatedResult> CreateApiTokenAsync(ApiTokenCreateRequest request, CancellationToken cancellationToken)
    {
        var token = new ApiTokenResult(Guid.NewGuid(), request.TenantId, request.OwnerUserId, request.Name, request.Notes ?? string.Empty, "ctxh_demo", "9F0A", request.Scopes ?? ["memory:read"], request.AllowedProjectIds ?? [], request.ExpiresAt, null, null, string.Empty, string.Empty, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        if (IsFixtureEnabled("securityTokenReadbackFailure"))
        {
            token = token with { ExpiresAt = token.ExpiresAt?.ToUniversalTime() };
            _createdSecurityToken = token;
        }
        return Task.FromResult(new ApiTokenCreatedResult(token, "ctxh_demo_plain_token_9F0A"));
    }

    public Task<ApiTokenResult> UpdateApiTokenAsync(Guid tokenId, ApiTokenUpdateRequest request, CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("securityTokenReadbackFailure") && _createdSecurityToken is { } created && created.Id == tokenId)
        {
            _createdSecurityToken = created with
            {
                Name = request.Name ?? created.Name,
                ExpiresAt = request.ExpiresAt?.ToUniversalTime() ?? created.ExpiresAt
            };
            return Task.FromResult(_createdSecurityToken);
        }

        return Task.FromResult(new ApiTokenResult(tokenId, DemoTenant().Id, DemoUser(DemoTenant().Id).Id, request.Name ?? "Updated Token", request.Notes ?? string.Empty, "ctxh_demo", "9F0A", request.Scopes ?? ["memory:read"], request.AllowedProjectIds ?? [], request.ExpiresAt, null, null, string.Empty, string.Empty, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow));
    }

    public Task<ApiTokenResult> RevokeApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
        => Task.FromResult(new ApiTokenResult(tokenId, DemoTenant().Id, DemoUser(DemoTenant().Id).Id, "Revoked Token", "已撤銷", "ctxh_demo", "9F0A", ["memory:read"], ["ContextHub"], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(-12), "203.0.113.42", "codex-mcp-client/1.0", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow));

    public Task<ApiTokenCreatedResult> RegenerateApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        var token = new ApiTokenResult(tokenId, DemoTenant().Id, DemoUser(DemoTenant().Id).Id, "Regenerated Token", string.Empty, "ctxh_new", "1A2B", ["memory:read"], ["ContextHub"], null, null, null, string.Empty, string.Empty, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow);
        return Task.FromResult(new ApiTokenCreatedResult(token, "ctxh_new_plain_token_1A2B"));
    }

    public Task<IReadOnlyList<SecurityAuditEventResult>> GetSecurityAuditEventsAsync(Guid? tenantId, int limit, CancellationToken cancellationToken)
    {
        var effectiveTenantId = tenantId ?? DemoTenant().Id;
        SecurityAuditEventResult[] events = IsFixtureEnabled("securityGovernanceAuditLabels")
            ? [
                FixtureGovernanceAuditLabel(1, SecurityAuditEventType.GovernanceFindingGovernanceUpdated, "Deferred", "FINDING"),
                FixtureGovernanceAuditLabel(2, SecurityAuditEventType.ConversationInsightGovernanceUpdated, "HostBlocked", "INSIGHT"),
                FixtureGovernanceAuditLabel(3, SecurityAuditEventType.GovernanceBatchItemProcessed, "NoOp", "ITEM"),
                FixtureGovernanceAuditLabel(4, SecurityAuditEventType.GovernanceBatchExecutionCompleted, "DurationLimit", "BATCH"),
                FixtureGovernanceAuditLabel(5, SecurityAuditEventType.ConversationInsightGovernanceUpdated, "ResolvedWithoutDelete", "ADJUDICATION"),
                FixtureGovernanceAuditLabel(6, SecurityAuditEventType.GovernanceBatchItemProcessed, "MaturedHardDelete", "RETENTION")
            ]
            : IsFixtureEnabled("securityNamedDates")
            ? [new SecurityAuditEventResult(InventoryLoadId("789e0000", 1), effectiveTenantId, null, null,
                SecurityAuditEventType.TenantUserCreated, "Updated", "203.0.113.42", "Synthetic audit browser",
                """{"fixtureMarker":"SYNTHETIC-AUDIT-DETAIL-NOT-IN-TABLE"}""", DomainLoadDate.AddMinutes(-4))]
            : IsDomainLoad("security")
            ? DomainRows(index => new SecurityAuditEventResult(
                InventoryLoadId("789e0000", index), effectiveTenantId, DemoUser(effectiveTenantId).Id, null,
                index switch
                {
                    1 => SecurityAuditEventType.TenantUserCreated,
                    2 => SecurityAuditEventType.ApiTokenAuthenticationFailed,
                    _ => SecurityAuditEventType.ApiTokenAuthenticated
                },
                index switch { 1 => "Updated", 2 => "TokenExpired", _ => "Succeeded" }, "203.0.113.42",
                DomainLoadName("AUDIT", index), "{}", DomainLoadDate.AddMinutes(-index))).ToArray()
            : Profile == DashboardBrowserTestProfile.Empty
            ? []
            :
            [
                new SecurityAuditEventResult(Guid.NewGuid(), tenantId ?? DemoTenant().Id, DemoUser(tenantId ?? DemoTenant().Id).Id, Guid.Parse("75000000-0000-0000-0000-000000000001"), SecurityAuditEventType.ApiTokenAuthenticated, "Succeeded", "203.0.113.42", "codex-mcp-client/1.0", """{"name":"Codex MCP"}""", DateTimeOffset.UtcNow.AddMinutes(-12)),
                new SecurityAuditEventResult(Guid.NewGuid(), tenantId ?? DemoTenant().Id, DemoUser(tenantId ?? DemoTenant().Id).Id, null, SecurityAuditEventType.ProjectGrantUpserted, "Succeeded", string.Empty, string.Empty, """{"projectId":"ContextHub"}""", DateTimeOffset.UtcNow.AddHours(-2))
            ];

        return Task.FromResult<IReadOnlyList<SecurityAuditEventResult>>(events.Take(limit).ToArray());

        SecurityAuditEventResult FixtureGovernanceAuditLabel(int index, SecurityAuditEventType type, string outcome, string suffix)
            => new(InventoryLoadId("789e0000", index), effectiveTenantId, null, null, type, outcome, "203.0.113.42",
                $"SYNTHETIC-AUDIT-{suffix}", "{}", DomainLoadDate.AddMinutes(-index));
    }

    public Task<IReadOnlyList<StorageTableSummaryResult>> GetStorageTablesAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        if (IsFixtureEnabled("storageMcpLabel"))
            return Task.FromResult<IReadOnlyList<StorageTableSummaryResult>>(
                [new("memory_items", "Synthetic memory data", InventoryLoadCount, StorageLoadColumns),
                 new("mcp_tool_call_events", "SYNTHETIC-FIXTURE-DESCRIPTION", 1, ["id", "tool_name"])]);
        if (IsFixtureEnabled("inventoryLoad"))
            return Task.FromResult<IReadOnlyList<StorageTableSummaryResult>>(IsStorageRecoveryFixture()
                ? [new("memory_items", "記憶主體與 metadata", InventoryLoadCount, StorageLoadColumns),
                   new("memory_item_chunks", "檢索 chunk 與全文索引來源", InventoryLoadCount, StorageLoadColumns)]
                : [new("memory_items", "Synthetic memory data", InventoryLoadCount, StorageLoadColumns)]);
        IReadOnlyList<StorageTableSummaryResult> tables = Profile switch
        {
            DashboardBrowserTestProfile.Empty =>
            [
                new StorageTableSummaryResult("memory_items", "記憶主體與 metadata", 0, ["id", "title", "content", "summary"])
            ],
            DashboardBrowserTestProfile.Dense =>
            [
                new StorageTableSummaryResult("memory_items", "記憶主體與 metadata", 248, ["id", "title", "content", "summary", "project_id", "external_key"]),
                new StorageTableSummaryResult("memory_item_chunks", "向量切塊資料", 998, ["id", "memory_item_id", "chunk_text", "chunk_kind"]),
                new StorageTableSummaryResult("runtime_log_entries", "DB-first runtime logs", 124, ["id", "service_name", "message", "trace_id"]),
                new StorageTableSummaryResult("memory_jobs", "背景工作", 42, ["id", "job_type", "status", "payload_json"]),
                new StorageTableSummaryResult("user_preferences", "偏好設定", 18, ["id", "kind", "title", "content"])
            ],
            _ =>
            [
                new StorageTableSummaryResult("memory_items", "記憶主體與 metadata", 24, ["id", "title", "content", "summary"]),
                new StorageTableSummaryResult("runtime_log_entries", "DB-first runtime logs", 4, ["id", "service_name", "message"])
            ]
        };

        return Task.FromResult(tables);
    }

    public Task<StorageTableRowsResult> GetStorageRowsAsync(StorageRowsRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        if (IsFixtureEnabled("storageMcpLabel"))
        {
            if (request.Table == "mcp_tool_call_events")
            {
                string[] columns = ["id", "tool_name"];
                StorageRowResult[] rowsForToolTable = string.IsNullOrEmpty(request.Query) || ContainsLoadText("SYNTHETIC-CONTEXT-TOOL", request.Query)
                    ? [new(new Dictionary<string, string?> { ["id"] = InventoryLoadId("78741000", 1).ToString("D"), ["tool_name"] = "SYNTHETIC-CONTEXT-TOOL" })]
                    : [];
                return Task.FromResult(new StorageTableRowsResult(request.Table, "SYNTHETIC-FIXTURE-DESCRIPTION", columns, columns,
                    request.Query, request.Column, InventoryPage(rowsForToolTable, request.Page, request.PageSize)));
            }

            return Task.FromResult(ReadStorageLoad(request));
        }
        if (IsFixtureEnabled("inventoryLoad"))
        {
            if (IsStorageRecoveryFixture() && request.Table == "memory_item_chunks" &&
                Interlocked.Increment(ref _storageSwitchFailures) == 1)
                return Task.FromException<StorageTableRowsResult>(new HttpRequestException("Synthetic storage read failure", null, HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(ReadStorageLoad(request));
        }
        var rows = Profile switch
        {
            DashboardBrowserTestProfile.Empty => Array.Empty<StorageRowResult>(),
            DashboardBrowserTestProfile.Dense => Enumerable.Range(1, Math.Min(request.PageSize, 18))
                .Select(index => new StorageRowResult(new Dictionary<string, string?>
                {
                    ["id"] = Guid.NewGuid().ToString(),
                    ["title"] = $"Dense storage row title {index} with a deliberately long payload for responsive verification",
                    ["content"] = $"Dense storage row content {index} | project=context-hub-shared-knowledge-layer | request-id=req-{index:0000} | trace-id=trace-{index:0000}",
                    ["summary"] = $"Summary {index}: validates table shell, sticky header, and row inspector layout under high density."
                }))
                .ToArray(),
            _ => new[]
            {
                new StorageRowResult(new Dictionary<string, string?>
                {
                    ["id"] = Guid.NewGuid().ToString(),
                    ["title"] = "示範記憶",
                    ["content"] = "這是一筆提供給 browser UI 測試的 storage row 內容。",
                    ["summary"] = "示範記憶摘要"
                })
            }
        };

        return Task.FromResult(new StorageTableRowsResult(
            request.Table,
            request.Table == "memory_item_chunks" ? "向量切塊資料" : "記憶主體與 metadata",
            ["id", "title", "content", "summary"],
            ["title", "content", "summary"],
            request.Query,
            request.Column,
            new PagedResult<StorageRowResult>(rows, request.Page, request.PageSize, rows.Length)));
    }

    public Task<PerformanceMeasureResult> MeasurePerformanceAsync(PerformanceMeasureRequest request, CancellationToken cancellationToken,
        DashboardExportAccount? account = null)
    {
        if (IsFixtureEnabled("performanceFailureFixture") && Interlocked.Increment(ref _performanceFailureFixtureReads) == 1)
            return Task.FromException<PerformanceMeasureResult>(
                new HttpRequestException("Synthetic measurement failure", null, HttpStatusCode.ServiceUnavailable));

        var scopeFixture = IsFixtureEnabled("performanceScopeFixture");
        var run = scopeFixture ? Interlocked.Increment(ref _performanceScopeFixtureReads) : 0;
        if (run is 2 or 4)
        {
            return Task.FromException<PerformanceMeasureResult>(new HttpRequestException("Synthetic measurement scope failure", null,
                run == 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Forbidden));
        }

        var iterations = scopeFixture && request.MeasurementMode == PerformanceMeasurementMode.Duration
            ? request.MaxMeasurementIterations : request.MeasurementIterations;
        var multiplier = Profile == DashboardBrowserTestProfile.Dense ? 4 : 1;
        return Task.FromResult(new PerformanceMeasureResult(
            "Http",
            Profile == DashboardBrowserTestProfile.Dense ? "dense" : "compact",
            Profile == DashboardBrowserTestProfile.Dense
                ? "intfloat/multilingual-e5-large-with-super-long-model-key-for-layout-validation"
                : "intfloat/multilingual-e5-small",
            Profile == DashboardBrowserTestProfile.Dense ? 768 : 384,
            request.SearchLimit,
            request.IncludeArchived,
            request.WarmupIterations,
            iterations,
            2 * multiplier,
            42 * multiplier,
            1 * multiplier,
            1 * multiplier,
            1 * multiplier,
            request.MeasurementMode,
            request.MeasurementDurationSeconds,
            request.MaxMeasurementIterations,
            request.MeasurementMode == PerformanceMeasurementMode.Duration
                ? request.MeasurementDurationSeconds * 1000
                : request.MeasurementIterations * 6 * multiplier,
            new PerformanceMetricResult("ms", iterations, 1 * multiplier, 1, 1, 1, 1),
            new PerformanceMetricResult("ms", iterations, 2 * multiplier, 2, 2, 2, 1),
            new PerformanceMetricResult("ms", iterations, 3 * multiplier, 3, 3, 3, 1),
            new PerformanceMetricResult("ms", iterations, 4 * multiplier, 4, 4, 4, 1),
            new PerformanceMetricResult("ms", iterations, 5 * multiplier, 5, 5, 5, 1),
            new PerformanceMetricResult("ms", iterations, 6 * multiplier, 6, 6, 6, 1),
            DateTimeOffset.UtcNow));
    }

    public Task<AgentConnectivitySettingsResult> GetAgentConnectivitySettingsAsync(CancellationToken cancellationToken)
        => Task.FromResult(new AgentConnectivitySettingsResult(
            true,
            AgentConnectivityTelemetryProfile.Balanced,
            0.2,
            1.0,
            60,
            15,
            100,
            60,
            7,
            14));

    public Task<AgentConnectivityStatusResult> GetAgentConnectivityStatusAsync(string? projectId, CancellationToken cancellationToken)
        => Task.FromResult(new AgentConnectivityStatusResult(
            string.IsNullOrWhiteSpace(projectId) ? "ContextHub" : projectId,
            Profile == DashboardBrowserTestProfile.Empty ? AgentConnectivityStatus.Unknown : AgentConnectivityStatus.Healthy,
            Profile == DashboardBrowserTestProfile.Empty ? null : DateTimeOffset.UtcNow.AddSeconds(-18),
            Profile == DashboardBrowserTestProfile.Empty ? 0 : 24,
            Profile == DashboardBrowserTestProfile.Empty ? 0 : 1,
            Profile == DashboardBrowserTestProfile.Empty ? null : 0.04,
            Profile == DashboardBrowserTestProfile.Empty ? null : 184.2,
            Profile == DashboardBrowserTestProfile.Empty
                ? "No agent connectivity telemetry has been received."
                : "Recent agent connectivity telemetry is healthy."));

    public Task<IReadOnlyList<AgentConnectivitySummaryResult>> GetAgentConnectivitySummariesAsync(
        AgentConnectivitySummaryQuery request,
        CancellationToken cancellationToken)
    {
        var filterFixture = IsDomainLoad("connectivity") && IsFixtureEnabled("connectivityFilterRecovery");
        if (filterFixture && !string.IsNullOrEmpty(request.McpMethod) && Interlocked.Increment(ref _connectivityFilteredReads) == 1)
        {
            return Task.FromException<IReadOnlyList<AgentConnectivitySummaryResult>>(new HttpRequestException(
                "SYNTHETIC-CONNECTIVITY-DIAGNOSTIC", null, System.Net.HttpStatusCode.ServiceUnavailable));
        }

        if (Profile == DashboardBrowserTestProfile.Empty)
        {
            return Task.FromResult<IReadOnlyList<AgentConnectivitySummaryResult>>([]);
        }

        var now = IsDomainLoad("connectivity") && IsFixtureEnabled("diagnosticLocalTime")
            ? DiagnosticConnectivityNow
            : DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(0, 8)
            .Select(index => new AgentConnectivitySummaryResult(
                now.AddMinutes(-index),
                1,
                string.IsNullOrWhiteSpace(request.ProjectId) ? "ContextHub" : request.ProjectId,
                "stdio-bridge",
                "context-hub.local",
                "mcp-streamable-http",
                index % 3 == 0 ? "tools/call" : "tools/list",
                index % 3 == 0 ? "memory_search" : string.Empty,
                12 + index,
                11 + index,
                index == 2 ? 1 : 0,
                0,
                0,
                index == 2 ? 1 : 0,
                110 + (index * 7),
                180 + (index * 9),
                260 + (index * 10),
                now.AddMinutes(-index).AddSeconds(10),
                index == 2 ? AgentConnectivityStatus.Degraded : AgentConnectivityStatus.Healthy))
            .ToArray();

        return Task.FromResult<IReadOnlyList<AgentConnectivitySummaryResult>>(filterFixture
            ? rows.Where(row => (request.McpMethod is null || row.McpMethod == request.McpMethod) &&
                (request.AgentId is null || row.AgentId == request.AgentId)).ToArray()
            : rows);
    }

    public Task<IReadOnlyList<AgentConnectivityRecentObservationResult>> GetRecentAgentConnectivityObservationsAsync(
        string? projectId,
        string? agentId,
        int limit,
        CancellationToken cancellationToken)
    {
        if (Profile == DashboardBrowserTestProfile.Empty)
        {
            return Task.FromResult<IReadOnlyList<AgentConnectivityRecentObservationResult>>([]);
        }

        var load = IsDomainLoad("connectivity");
        var filterFixture = load && IsFixtureEnabled("connectivityFilterRecovery");
        var now = load && IsFixtureEnabled("diagnosticLocalTime")
            ? DiagnosticConnectivityNow
            : DateTimeOffset.UtcNow.AddSeconds(load ? -1 : 0);
        var count = load ? InventoryLoadCount : Math.Min(limit, 10);
        var rows = Enumerable.Range(0, count)
            .Select(index => new AgentConnectivityRecentObservationResult(
                Guid.Parse($"aaaaaaaa-1111-2222-3333-{index + 1:000000000000}"),
                string.IsNullOrWhiteSpace(projectId) ? "ContextHub" : projectId,
                filterFixture || string.IsNullOrWhiteSpace(agentId) ? "stdio-bridge" : agentId,
                "context-hub.local",
                index % 3 == 0 ? "tools/call" : "tools/list",
                index % 3 == 0 ? "memory_search" : string.Empty,
                index != 4,
                index == 4 ? 503 : null,
                index == 4 ? "server" : string.Empty,
                120 + (index * 12),
                index == 4,
                $"browser-test-{index + 1}",
                now.AddSeconds(-index * 30)))
            .ToArray();

        var matching = filterFixture && !string.IsNullOrWhiteSpace(agentId)
            ? rows.Where(row => string.Equals(row.AgentId, agentId, StringComparison.OrdinalIgnoreCase))
            : rows;
        return Task.FromResult<IReadOnlyList<AgentConnectivityRecentObservationResult>>(matching.Take(limit).ToArray());
    }

    private static TenantResult DemoTenant()
        => new(Guid.Parse("72000000-0000-0000-0000-000000000001"), "context-team", "Context Team", TenantStatus.Active, DateTimeOffset.UtcNow.AddDays(-8), DateTimeOffset.UtcNow.AddHours(-1));

    private static TenantUserResult DemoUser(Guid tenantId)
        => new(Guid.Parse("73000000-0000-0000-0000-000000000001"), tenantId, "admin", "Admin User", "admin@example.com", TenantUserRole.Owner, TenantUserStatus.Active, DateTimeOffset.UtcNow.AddMinutes(-12), DateTimeOffset.UtcNow.AddDays(-8), DateTimeOffset.UtcNow.AddDays(-8), DateTimeOffset.UtcNow.AddHours(-1));

    private IReadOnlyList<DashboardServiceHealthResult> BuildServices()
        => Profile switch
        {
            DashboardBrowserTestProfile.Dense =>
            [
                new DashboardServiceHealthResult("postgres", "Healthy", ""),
                new DashboardServiceHealthResult("redis", "Healthy", ""),
                new DashboardServiceHealthResult("embeddings", "Healthy", ""),
                new DashboardServiceHealthResult("dashboard", "Healthy", "")
            ],
            _ =>
            [
                new DashboardServiceHealthResult("postgres", "Healthy", ""),
                new DashboardServiceHealthResult("redis", "Healthy", ""),
                new DashboardServiceHealthResult("embeddings", "Healthy", "")
            ]
        };

    private IReadOnlyList<DashboardOverviewMetricResult> BuildMetrics()
        => Profile switch
        {
            DashboardBrowserTestProfile.Empty =>
            [
                new DashboardOverviewMetricResult("memoryItems", "全 Instance 記憶資料列", 0, "rows", "InstanceInventory"),
                new DashboardOverviewMetricResult("defaultProjectMemoryItems", "預設專案記憶", 0, "items"),
                new DashboardOverviewMetricResult("userPreferences", "使用者偏好", 0, "items"),
                new DashboardOverviewMetricResult("activeJobs", "背景工作", 0, "jobs"),
                new DashboardOverviewMetricResult("errorLogs", "錯誤日誌", 0, "logs")
            ],
            DashboardBrowserTestProfile.Dense =>
            [
                new DashboardOverviewMetricResult("memoryItems", "全 Instance 記憶資料列", 1248, "rows", "InstanceInventory"),
                new DashboardOverviewMetricResult("defaultProjectMemoryItems", "預設專案記憶", 314, "items"),
                new DashboardOverviewMetricResult("userPreferences", "使用者偏好", 18, "items"),
                new DashboardOverviewMetricResult("activeJobs", "背景工作", 7, "jobs"),
                new DashboardOverviewMetricResult("errorLogs", "錯誤日誌", 24, "logs")
            ],
            _ =>
            [
                new DashboardOverviewMetricResult("memoryItems", "全 Instance 記憶資料列", 24, "rows", "InstanceInventory"),
                new DashboardOverviewMetricResult("defaultProjectMemoryItems", "預設專案記憶", 4, "items"),
                new DashboardOverviewMetricResult("userPreferences", "使用者偏好", 3, "items"),
                new DashboardOverviewMetricResult("activeJobs", "背景工作", 1, "jobs"),
                new DashboardOverviewMetricResult("errorLogs", "錯誤日誌", 2, "logs")
            ]
        };

    private IReadOnlyList<RequestTrafficSampleResult> BuildTrafficSamples()
    {
        var count = Profile == DashboardBrowserTestProfile.Dense ? 24 : 15;
        return Enumerable.Range(0, count)
            .Select(index => new RequestTrafficSampleResult(
                DateTimeOffset.UtcNow.AddSeconds(index - count),
                Profile == DashboardBrowserTestProfile.Empty ? 0 : (index % 5) + 1,
                Profile == DashboardBrowserTestProfile.Empty ? 0 : (index % 4) + 1))
            .ToArray();
    }

    private IReadOnlyList<JobListItemResult> BuildJobs(DateTimeOffset now)
    {
        if (Profile == DashboardBrowserTestProfile.Empty)
        {
            return [];
        }

        var count = Profile == DashboardBrowserTestProfile.Dense ? 8 : 1;
        return Enumerable.Range(1, count)
            .Select(index => new JobListItemResult(
                Guid.NewGuid(),
                index % 2 == 0 ? MemoryJobType.RefreshSummary : MemoryJobType.Reindex,
                index == 1 ? MemoryJobStatus.Running : MemoryJobStatus.Pending,
                Profile == DashboardBrowserTestProfile.Dense
                    ? $"{{\"modelKey\":\"intfloat/multilingual-e5-large\",\"projectId\":\"proj-{index:000}\",\"notes\":\"dense-job-payload-for-browser-layout-validation-{index}\"}}"
                    : "{\"modelKey\":\"intfloat/multilingual-e5-small\"}",
                index % 3 == 0 ? "Transient warning" : string.Empty,
                now.AddMinutes(-5 - index),
                now.AddMinutes(-4 - index),
                null))
            .ToArray();
    }

    private IReadOnlyList<LogEntryResult> BuildLogs(DateTimeOffset now)
    {
        if (Profile == DashboardBrowserTestProfile.Empty)
        {
            return [];
        }

        var count = Profile == DashboardBrowserTestProfile.Dense ? 10 : 1;
        return Enumerable.Range(1, count)
            .Select(index => new LogEntryResult(
                index,
                "mcp-server",
                "BrowserTests.Dashboard",
                index % 2 == 0 ? "Warning" : "Error",
                Profile == DashboardBrowserTestProfile.Dense
                    ? $"示範 log {index}: shared summary layer refresh, project isolation, and RWD validation payload with long trace labels."
                    : "示範 log",
                Profile == DashboardBrowserTestProfile.Dense
                    ? $"System.InvalidOperationException: Dense browser validation exception #{index}{Environment.NewLine}at Dashboard.ValidateLayout(){Environment.NewLine}at Dashboard.RenderAsync()"
                    : "System.Exception: demo",
                $"trace-{index:0000}-with-a-very-long-correlation-id",
                $"request-{index:0000}-with-a-very-long-request-id",
                $"{{\"kind\":\"demo\",\"index\":{index},\"component\":\"dashboard-browser-tests\",\"notes\":\"layout-validation-{index}\"}}",
                now.AddMinutes(-2 - index)))
            .ToArray();
    }

    private IReadOnlyList<DashboardRuntimeParameterResult> BuildRuntimeParameters()
        => Profile == DashboardBrowserTestProfile.Dense
            ? [
                new DashboardRuntimeParameterResult("Embeddings", "Profile", "dense", false),
                new DashboardRuntimeParameterResult("Embeddings", "Dimensions", "768", false),
                new DashboardRuntimeParameterResult("Embeddings", "Execution Provider", "CPUExecutionProvider", false),
                new DashboardRuntimeParameterResult("Embeddings", "Batch Size", "16", false),
                new DashboardRuntimeParameterResult("Embeddings", "Batching Enabled", "true", false),
                new DashboardRuntimeParameterResult("Dashboard", "Polling Overview Seconds", "10", false),
                new DashboardRuntimeParameterResult("Dashboard", "Compose Project", "contexthub-dense-browser-suite", false)
            ]
            : [
                new DashboardRuntimeParameterResult("Embeddings", "Profile", "compact", false),
                new DashboardRuntimeParameterResult("Embeddings", "Dimensions", "384", false),
                new DashboardRuntimeParameterResult("Embeddings", "Execution Provider", "CPUExecutionProvider", false),
                new DashboardRuntimeParameterResult("Embeddings", "Batch Size", "8", false),
                new DashboardRuntimeParameterResult("Embeddings", "Batching Enabled", "true", false)
            ];

    private DashboardPageSnapshotStatusResult BuildPageSnapshotStatus(DateTimeOffset snapshotAtUtc, bool isStale)
    {
        var effectiveSnapshotAtUtc = isStale ? snapshotAtUtc.AddSeconds(-12) : snapshotAtUtc;
        var warning = isStale ? "Snapshot is stale in browser test profile." : string.Empty;
        return new DashboardPageSnapshotStatusResult(
            effectiveSnapshotAtUtc,
            isStale,
            warning,
            [
                new DashboardSnapshotSectionStatusResult(
                    "statusCore",
                    "核心狀態",
                    effectiveSnapshotAtUtc,
                    Profile == DashboardBrowserTestProfile.Dense ? 1 : 3,
                    isStale,
                    string.Empty,
                    warning),
                new DashboardSnapshotSectionStatusResult(
                    "dependencyResources",
                    "Compose 服務資源",
                    effectiveSnapshotAtUtc,
                    5,
                    isStale,
                    string.Empty,
                    warning)
            ]);
    }

    private DashboardDockerHostResult BuildDockerHost(DateTimeOffset capturedAtUtc)
        => new(
            "Healthy",
            string.Empty,
            new Memory.Application.DockerHostSummaryResult(
                Profile == DashboardBrowserTestProfile.Dense ? "dense-browser-host" : "browser-host",
                "28.1.1",
                "Docker Desktop",
                "linux",
                Profile == DashboardBrowserTestProfile.Dense ? 12 : 8,
                (Profile == DashboardBrowserTestProfile.Dense ? 16L : 8L) * 1024 * 1024 * 1024,
                (Profile == DashboardBrowserTestProfile.Dense ? 9L : 5L) * 1024 * 1024 * 1024,
                4,
                6,
                3,
                capturedAtUtc));

    private DashboardDependencyResourcesResult BuildDependencyResources()
        => new(
            "Healthy",
            string.Empty,
            [
                new Memory.Application.DockerContainerMetricResult("contexthub-postgres-1", "postgres", "pgvector/pgvector:pg17", "running", "healthy", 0, 0.8, 1536L * 1024 * 1024, 4096L * 1024 * 1024, 24_000, 22_000, 18_000, 12_000),
                new Memory.Application.DockerContainerMetricResult("contexthub-redis-1", "redis", "redis:7.4-alpine", "running", "healthy", 1, 0.3, 192L * 1024 * 1024, 1024L * 1024 * 1024, 9_000, 8_500, 1_200, 900),
                new Memory.Application.DockerContainerMetricResult("contexthub-embedding-service-1", "embedding-service", "context-hub/embedding-service:local", "running", "healthy", 0, 3.2, 1024L * 1024 * 1024, 4096L * 1024 * 1024, 15_000, 13_500, 6_000, 4_800),
                new Memory.Application.DockerContainerMetricResult("contexthub-mcp-server-1", "mcp-server", "context-hub/mcp", "running", "healthy", 0, 1.2, 512L * 1024 * 1024, 1024L * 1024 * 1024, 12_000, 16_000, 4_000, 3_500)
            ],
            [
                new Memory.Application.DockerVolumeSummaryResult("contexthub_postgres-data", "local", 1024L * 1024 * 1024, "/var/lib/docker/volumes/contexthub_postgres-data"),
                new Memory.Application.DockerVolumeSummaryResult("contexthub_redis-data", "local", 256L * 1024 * 1024, "/var/lib/docker/volumes/contexthub_redis-data"),
                new Memory.Application.DockerVolumeSummaryResult("contexthub_embedding-model", "local", 768L * 1024 * 1024, "/var/lib/docker/volumes/contexthub_embedding-model")
            ]);

    private DashboardRedisTelemetryResult BuildRedisTelemetry()
        => new(
            "Healthy",
            string.Empty,
            196L * 1024 * 1024,
            IsFixtureEnabled("redisNoMemoryLimit") ? 0 : 256L * 1024 * 1024,
            Profile == DashboardBrowserTestProfile.Dense ? 420 : 96,
            Profile == DashboardBrowserTestProfile.Dense ? 320_000 : 42_000,
            Profile == DashboardBrowserTestProfile.Dense ? 128L * 1024 * 1024 : 16L * 1024 * 1024,
            Profile == DashboardBrowserTestProfile.Dense ? 118L * 1024 * 1024 : 14L * 1024 * 1024,
            Profile == DashboardBrowserTestProfile.Dense ? 32.4 : 8.6,
            Profile == DashboardBrowserTestProfile.Dense ? 28.1 : 7.4,
            24,
            0,
            9_000,
            8_500,
            1_200,
            900,
            256L * 1024 * 1024,
            "contexthub_redis-data",
            Profile == DashboardBrowserTestProfile.Dense ? 86_400 : 7_200,
            Profile == DashboardBrowserTestProfile.Dense ? 3_600 : 800,
            Profile == DashboardBrowserTestProfile.Dense ? 18_000 : 1_200,
            42,
            3,
            Profile == DashboardBrowserTestProfile.Dense ? 1_640_000 : 96_000,
            Profile == DashboardBrowserTestProfile.Dense ? 60_000 : 4_000,
            Profile == DashboardBrowserTestProfile.Dense ? 1_700_000 : 100_000,
            96.47,
            Profile == DashboardBrowserTestProfile.Dense ? 90_000 : 8_000,
            Profile == DashboardBrowserTestProfile.Dense ? 96.0 : 90.0);

    private DashboardPostgresTelemetryResult BuildPostgresTelemetry()
        => new(
            "Healthy",
            string.Empty,
            Profile == DashboardBrowserTestProfile.Dense ? 14 : 4,
            Profile == DashboardBrowserTestProfile.Dense ? 1_240_000 : 42_000,
            Profile == DashboardBrowserTestProfile.Dense ? 48 : 2,
            Profile == DashboardBrowserTestProfile.Dense ? 320_000 : 24_000,
            Profile == DashboardBrowserTestProfile.Dense ? 8_200_000 : 420_000,
            Profile == DashboardBrowserTestProfile.Dense ? 4_800_000 : 180_000,
            Profile == DashboardBrowserTestProfile.Dense ? 240_000 : 24_000,
            Profile == DashboardBrowserTestProfile.Dense ? 18_000 : 640,
            Profile == DashboardBrowserTestProfile.Dense ? 12_000 : 320,
            Profile == DashboardBrowserTestProfile.Dense ? 1_200 : 42,
            Profile == DashboardBrowserTestProfile.Dense ? 768L * 1024 * 1024 : 42L * 1024 * 1024,
            0,
            24_000,
            22_000,
            18_000,
            12_000,
            0,
            1024L * 1024 * 1024,
            "contexthub_postgres-data",
            Profile == DashboardBrowserTestProfile.Dense ? 640L * 1024 * 1024 : 96L * 1024 * 1024,
            Profile == DashboardBrowserTestProfile.Dense ? 8_520_000 : 444_000,
            Profile == DashboardBrowserTestProfile.Dense ? 96.24 : 94.59);

    private IReadOnlyList<DashboardResourceSampleResult> BuildResourceSamples(IReadOnlyList<RequestTrafficSampleResult> trafficSamples)
        => trafficSamples
            .Select((sample, index) => new DashboardResourceSampleResult(
                sample.TimestampUtc,
                20 + (index % 5 * 7),
                30 + (index % 4 * 8),
                (512L + (index * 48L)) * 1024 * 1024,
                30_000 + (index * 1_200),
                26_000 + (index * 1_000),
                8_000 + (index * 350),
                7_000 + (index * 320),
                sample.InboundRequests,
                sample.OutboundRequests))
            .ToArray();

    private IReadOnlyList<MemoryDocument> BuildMemories()
    {
        if (IsMemoryEditReadbackFixture) return [MemoryEditFixtureDocument];
        if (IsFixtureEnabled("inventoryLoad") || IsDomainLoad("graph")) return BuildMemoryLoad();
        if (Profile == DashboardBrowserTestProfile.Empty)
        {
            return [];
        }

        if (Profile == DashboardBrowserTestProfile.GraphDemo)
        {
            return BuildGraphDemoMemories();
        }

        var count = Profile == DashboardBrowserTestProfile.Dense ? 12 : 1;
        return Enumerable.Range(0, count)
            .Select(index => CreateMemory(
                index,
                index == 0 ? "demo-memory" : $"dense-memory-{index:00}",
                index == 0 ? "示範記憶" : $"Dense Memory Item {index:00} With Long Title For Responsive Layout Validation",
                index == 0 ? "示範記憶摘要" : $"Dense summary {index:00} validating project isolation, cross-project reads, shared summary layer, and long metadata wrapping.",
                Profile == DashboardBrowserTestProfile.Dense && index % 4 == 0))
            .ToArray();
    }

    private static IReadOnlyList<MemoryDocument> BuildGraphDemoMemories()
        => [
            CreateGraphDemoMemory(
                0,
                "demo-memory",
                MemoryType.Fact,
                "示範記憶",
                "Graph seed：ContextHub Dashboard 的入口節點，用來展示 hub、bridge、explicit 與 similarity 關聯。",
                "demo://graph/seed",
                "ContextHub",
                ["demo", "dashboard", "graph", "hub"],
                0.98m),
            CreateGraphDemoMemory(
                1,
                "graph-design-decision",
                MemoryType.Decision,
                "Graph Explorer 採用 JS viewport 互動",
                "決策節點：圖譜縮放與拖曳平移交由前端 JS 管理，避免 Blazor round trip 造成互動延遲。",
                "decision://graph/js-viewport",
                "ContextHub",
                ["graph", "viewport", "interaction"],
                0.94m),
            CreateGraphDemoMemory(
                2,
                "graph-api-contract",
                MemoryType.Artifact,
                "Memory Graph API contract v1",
                "Artifact 節點：/api/memories/graph 回傳 nodes、edges 與 stats，Dashboard 只負責視覺化。",
                "artifact://api/memory-graph-v1",
                "ContextHub.Dashboard",
                ["graph", "api", "contract"],
                0.91m),
            CreateGraphDemoMemory(
                3,
                "graph-layout-validation",
                MemoryType.Fact,
                "Graph layout validation passed",
                "Fact 節點：桌面、平板與手機 viewport 已驗證節點卡片不重疊，canvas 可以 fit、zoom、pan。",
                "test://dashboard/graph-layout",
                "ContextHub.Dashboard",
                ["graph", "browser-test", "layout"],
                0.89m),
            CreateGraphDemoMemory(
                4,
                "graph-stitch-baseline",
                MemoryType.Artifact,
                "Stitch Memory Graph baseline",
                "Artifact 節點：Stitch baseline 定義 graph explorer 的管理介面密度、legend 與 node detail 層級。",
                "stitch://projects/6837023420245161450",
                "ContextHub.Design",
                ["graph", "stitch", "ux"],
                0.86m),
            CreateGraphDemoMemory(
                5,
                "graph-selection-behavior",
                MemoryType.Decision,
                "選取節點不等於初始聚焦",
                "二階節點：全專案整合視圖不自動 focus，避免初始畫面被單一節點裁切。",
                "decision://graph/selection-focus",
                "ContextHub",
                ["graph", "focus", "selection"],
                0.82m),
            CreateGraphDemoMemory(
                6,
                "graph-similarity-fallback",
                MemoryType.Decision,
                "Similarity fallback 避免空關聯",
                "二階節點：搜尋結果不足時以 lexical fallback 補足 similarity 邊，讓探索圖不會只有孤立節點。",
                "decision://graph/similarity-fallback",
                "ContextHub.Application",
                ["graph", "similarity", "retrieval"],
                0.8m),
            CreateGraphDemoMemory(
                7,
                "graph-css-isolation",
                MemoryType.Decision,
                "Graph CSS isolation",
                "Bridge 節點：graph 專屬樣式放在 CSS isolation，降低全域 dashboard CSS 互相污染的風險。",
                "decision://graph/css-isolation",
                "ContextHub.Dashboard",
                ["graph", "css", "maintainability"],
                0.78m)
            ,
            CreateGraphDemoMemory(
                8,
                "graph-index-snapshot",
                MemoryType.Artifact,
                "MemoryGraphIndex 背景快照",
                "Artifact 節點：關聯索引由背景 collector 預先建立，Dashboard 只讀取已完成的 snapshot。",
                "snapshot://dashboard/memory-graph-index",
                "ContextHub.Application",
                ["graph", "snapshot", "background"],
                0.88m),
            CreateGraphDemoMemory(
                9,
                "graph-scheduled-refresh",
                MemoryType.Decision,
                "排程刷新關聯索引",
                "Decision 節點：memoryGraphIndex 依 Dashboard polling cadence 排程更新，避免互動查詢時重新計算全圖。",
                "schedule://dashboard/memory-graph-index",
                "ContextHub.Worker",
                ["graph", "schedule", "snapshot"],
                0.84m),
            CreateGraphDemoMemory(
                10,
                "graph-event-refresh-entry",
                MemoryType.Fact,
                "事件驅動刷新入口",
                "Fact 節點：memory upsert、source sync 與 reindex 完成後可導向同一個 graph index refresh flow。",
                "event://memory/graph-index-refresh",
                "ContextHub.Runtime",
                ["graph", "event", "refresh"],
                0.8m),
            CreateGraphDemoMemory(
                11,
                "graph-manual-refresh",
                MemoryType.Artifact,
                "手動觸發關聯重建",
                "Artifact 節點：管理者可以手動觸發背景索引重建，再由圖譜頁重新讀取最新 snapshot。",
                "manual://dashboard/memory-graph-index",
                "ContextHub.Dashboard",
                ["graph", "manual", "snapshot"],
                0.79m)
        ];

    private static MemoryDocument CreateGraphDemoMemory(
        int index,
        string externalKey,
        MemoryType memoryType,
        string title,
        string summary,
        string sourceRef,
        string projectId,
        IReadOnlyList<string> tags,
        decimal importance)
    {
        return new MemoryDocument(
            CreateGraphDemoId(index),
            externalKey,
            MemoryScope.Project,
            memoryType,
            title,
            $"這是一筆 graph preview 測試資料。{summary}",
            summary,
            "document",
            sourceRef,
            tags,
            importance,
            0.92m,
            3,
            MemoryStatus.Active,
            "{\"kind\":\"graph-preview\"}",
            DateTimeOffset.UtcNow.AddDays(-1).AddMinutes(-index),
            DateTimeOffset.UtcNow.AddMinutes(-index),
            projectId,
            false);
    }

    private MemoryDocument CreateMemory(int index, string externalKey, string title, string summary, bool readOnly)
    {
        var content = Profile == DashboardBrowserTestProfile.Dense
            ? string.Join(Environment.NewLine, Enumerable.Range(1, 10).Select(line => $"Dense memory {index:00} line {line}: validates long body content, scroll containers, and non-overlapping detail panels."))
            : "這是一筆提供給 dashboard browser 測試的示範記憶內容。";

        return new MemoryDocument(
            Guid.Parse($"10000000-0000-0000-0000-{index + 1:000000000000}"),
            externalKey,
            MemoryScope.Project,
            index % 3 == 0 ? MemoryType.Decision : index % 2 == 0 ? MemoryType.Fact : MemoryType.Artifact,
            title,
            content,
            summary,
            "document",
            Profile == DashboardBrowserTestProfile.Dense ? $"repo://context-hub/dense/layout-validation/{index:00}" : "tests",
            Profile == DashboardBrowserTestProfile.Dense ? ["demo", "dashboard", "layout", $"project-{index:00}", "shared-summary-layer"] : ["demo", "dashboard"],
            0.8m,
            0.9m,
            Profile == DashboardBrowserTestProfile.Dense ? 4 : 2,
            MemoryStatus.Active,
            "{\"kind\":\"demo\"}",
            DateTimeOffset.UtcNow.AddDays(-1).AddMinutes(-index),
            DateTimeOffset.UtcNow.AddMinutes(-index),
            readOnly
                ? "shared"
                : Profile == DashboardBrowserTestProfile.Dense
                    ? index % 2 == 0
                        ? "context-hub-dev-project-with-long-name"
                        : "ContextHub"
                    : "ContextHub",
            readOnly);
    }

    private static IReadOnlyList<MemoryDocument> FilterGraphMemories(MemoryGraphRequest request, IReadOnlyList<MemoryDocument> memories)
    {
        var query = memories.AsEnumerable();

        if (IsIntegratedAllProjectsGraphRequest(request))
        {
            query = query.Where(memory =>
                !string.Equals(memory.ProjectId, ProjectContext.SharedProjectId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(memory.ProjectId, ProjectContext.UserProjectId, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(request.ProjectId))
        {
            query = query.Where(memory => string.Equals(memory.ProjectId, request.ProjectId, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(request.ProjectQuery))
        {
            query = query.Where(memory => memory.ProjectId.Contains(request.ProjectQuery, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(request.Query))
        {
            query = query.Where(memory =>
                memory.Title.Contains(request.Query, StringComparison.OrdinalIgnoreCase) ||
                memory.Summary.Contains(request.Query, StringComparison.OrdinalIgnoreCase) ||
                memory.SourceRef.Contains(request.Query, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(request.Tag))
        {
            query = query.Where(memory => memory.Tags.Contains(request.Tag, StringComparer.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(request.SourceType))
        {
            query = query.Where(memory => string.Equals(memory.SourceType, request.SourceType, StringComparison.OrdinalIgnoreCase));
        }

        if (request.Scope.HasValue)
        {
            query = query.Where(memory => memory.Scope == request.Scope.Value);
        }

        if (request.MemoryType.HasValue)
        {
            query = query.Where(memory => memory.MemoryType == request.MemoryType.Value);
        }

        if (request.Status.HasValue)
        {
            query = query.Where(memory => memory.Status == request.Status.Value);
        }

        return query.ToArray();
    }

    private static bool IsIntegratedAllProjectsGraphRequest(MemoryGraphRequest request)
        => string.IsNullOrWhiteSpace(request.ProjectId) &&
           string.IsNullOrWhiteSpace(request.ProjectQuery) &&
           (request.IncludedProjectIds is null || request.IncludedProjectIds.Count == 0) &&
           request.QueryMode != MemoryQueryMode.SummaryOnly;

    private IReadOnlyList<MemoryGraphEdgeResult> BuildGraphEdges(IReadOnlyList<MemoryDocument> nodes, IReadOnlyList<Guid> seedIds, bool includeSimilarity)
    {
        if (Profile == DashboardBrowserTestProfile.GraphDemo)
        {
            return SelectPrecomputedGraphDemoEdges(nodes, includeSimilarity);
        }

        var edges = new List<MemoryGraphEdgeResult>();
        if (nodes.Count == 0)
        {
            return edges;
        }

        for (var index = 1; index < Math.Min(nodes.Count, 5); index++)
        {
            var fromId = seedIds.Count > 0 ? seedIds[0] : nodes[0].Id;
            var relation = index switch
            {
                1 => "decides",
                2 => "implements",
                3 => "validates",
                4 => "references",
                _ => "related"
            };
            edges.Add(new MemoryGraphEdgeResult(fromId, nodes[index].Id, "explicit", relation));
        }

        if (seedIds.Count > 1 && nodes.Count > 3)
        {
            edges.Add(new MemoryGraphEdgeResult(seedIds[1], nodes[3].Id, "explicit", "depends-on"));
        }

        if (nodes.Count > 5)
        {
            edges.Add(new MemoryGraphEdgeResult(nodes[1].Id, nodes[5].Id, "explicit", "refines"));
        }

        if (nodes.Count > 6)
        {
            edges.Add(new MemoryGraphEdgeResult(nodes[2].Id, nodes[6].Id, "explicit", "backs"));
        }

        if (nodes.Count > 7)
        {
            edges.Add(new MemoryGraphEdgeResult(nodes[3].Id, nodes[7].Id, "explicit", "isolates-style"));
        }

        if (includeSimilarity)
        {
            var similarityRoots = seedIds.Count > 0
                ? seedIds
                : nodes.Take(Math.Min(nodes.Count, 2)).Select(node => node.Id).ToArray();

            foreach (var seedId in similarityRoots)
            {
                foreach (var nodeId in nodes.Where(node => node.Id != seedId).Skip(2).Take(nodes.Count >= 8 ? 3 : 2).Select(node => node.Id))
                {
                    edges.Add(new MemoryGraphEdgeResult(seedId, nodeId, "similar", "Similarity", 0.82m));
                }
            }
        }

        return edges
            .GroupBy(edge => $"{edge.EdgeType}:{edge.FromId}:{edge.ToId}")
            .Select(group => group.First())
            .ToArray();
    }

    private static Guid CreateGraphDemoId(int index)
        => Guid.Parse($"10000000-0000-0000-0000-{index + 1:000000000000}");

    private static IReadOnlyList<MemoryGraphEdgeResult> SelectPrecomputedGraphDemoEdges(
        IReadOnlyList<MemoryDocument> nodes,
        bool includeSimilarity)
    {
        var nodeIds = nodes.Select(node => node.Id).ToHashSet();
        return GraphDemoPrecomputedEdges
            .Where(edge => nodeIds.Contains(edge.FromId) && nodeIds.Contains(edge.ToId))
            .Where(edge => includeSimilarity || !string.Equals(edge.EdgeType, "similar", StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private static IReadOnlyList<MemoryGraphEdgeResult> BuildGraphDemoPrecomputedEdges()
    {
        static Guid Node(int index) => CreateGraphDemoId(index);
        static MemoryGraphEdgeResult Explicit(int from, int to, string relation)
            => new(Node(from), Node(to), "explicit", relation);
        static MemoryGraphEdgeResult Similar(int from, int to, decimal score)
            => new(Node(from), Node(to), "similar", "Similarity", score);

        return
        [
            Explicit(0, 1, "decides"),
            Explicit(0, 2, "documents"),
            Explicit(0, 3, "validates"),
            Explicit(0, 4, "references"),
            Explicit(0, 8, "indexes"),
            Explicit(1, 5, "refines"),
            Explicit(1, 7, "implements"),
            Explicit(1, 3, "verifies"),
            Explicit(2, 6, "backs"),
            Explicit(2, 8, "served-by"),
            Explicit(2, 10, "accepts-event"),
            Explicit(3, 7, "guards"),
            Explicit(3, 11, "tests-manual"),
            Explicit(4, 7, "styles"),
            Explicit(4, 5, "baseline-for"),
            Explicit(5, 3, "validates"),
            Explicit(6, 2, "derives"),
            Explicit(6, 8, "precomputes"),
            Explicit(8, 9, "scheduled-by"),
            Explicit(8, 10, "refreshed-by"),
            Explicit(8, 11, "rebuilt-by"),
            Explicit(9, 3, "observed-by"),
            Explicit(9, 10, "coordinates"),
            Explicit(10, 11, "shares-flow"),
            Explicit(11, 2, "publishes"),
            Similar(0, 8, 0.92m),
            Similar(4, 7, 0.88m),
            Similar(6, 10, 0.84m),
            Similar(9, 11, 0.82m)
        ];
    }

    private static Dictionary<Guid, int> BuildEdgeCounts(IReadOnlyList<MemoryGraphEdgeResult> edges, string edgeType)
        => edges
            .Where(edge => string.Equals(edge.EdgeType, edgeType, StringComparison.OrdinalIgnoreCase))
            .SelectMany(edge => new[] { (edge.FromId, edge.ToId), (edge.ToId, edge.FromId) })
            .GroupBy(pair => pair.Item1)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.Item2).Distinct().Count());

    private IReadOnlyList<UserPreferenceResult> BuildPreferences()
    {
        if (Profile == DashboardBrowserTestProfile.PreferenceMetadata)
        {
            return MetadataPreferences.Values.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        }
        if (Profile == DashboardBrowserTestProfile.Empty)
        {
            return [];
        }

        if (Profile == DashboardBrowserTestProfile.Dense)
        {
            return Enumerable.Range(1, 50)
                .Select(index => new UserPreferenceResult(
                    Guid.NewGuid(),
                    $"preference-key-{index:00}",
                    (UserPreferenceKind)(index % Enum.GetValues<UserPreferenceKind>().Length),
                    $"Dense preference title {index:00}",
                    $"Dense preference content {index:00}: 使用繁體中文、保持 production-ready、關注長期維護與跨專案知識整理。",
                    $"Dense rationale {index:00}: validates layout wrapping, tag rendering, and actions alignment.",
                    ["language", "style", $"tag-{index:00}", "long-layout-validation"],
                    0.95m,
                    0.92m,
                    MemoryStatus.Active,
                    DateTimeOffset.UtcNow.AddDays(-index),
                    DateTimeOffset.UtcNow.AddHours(-index)))
                .ToArray();
        }

        return
        [
            new UserPreferenceResult(
                Guid.Parse("7f930e28-5bf3-4e1d-b851-ae9d28c3cc2f"),
                "preferred-language",
                UserPreferenceKind.CommunicationStyle,
                "偏好繁體中文",
                "回覆預設使用繁體中文。",
                "長期偏好",
                ["language", "style"],
                0.95m,
                0.95m,
                MemoryStatus.Active,
                DateTimeOffset.UtcNow.AddDays(-3),
                DateTimeOffset.UtcNow.AddHours(-5))
        ];
    }

    public Task<CurrentUserResult> GetCurrentUserAsync(CancellationToken cancellationToken)
        => Task.FromResult(new CurrentUserResult(
            Guid.Parse("72000000-0000-0000-0000-000000000001"),
            Guid.Parse("73000000-0000-0000-0000-000000000001"),
            "admin",
            "Admin User",
            "admin@example.com",
            TenantUserRole.Owner));

    public async Task<IReadOnlyList<ApiTokenResult>> GetMyApiTokensAsync(bool includeRevoked, CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("dashboardReadRecovery", "tokens") && Interlocked.Increment(ref _accountTokenRecoveryReads) is 1 or 3)
            throw new InvalidOperationException("Synthetic token directory failure.");
        if (IsFixtureEnabled("accountTokenEditReadbackFailure") && _editedAccountToken is not null &&
            Interlocked.Increment(ref _accountTokenEditReadbackFailures) == 1)
            throw new InvalidOperationException("Synthetic token readback failure after update.");
        var rows = await GetApiTokensAsync(DemoTenant().Id, includeRevoked, cancellationToken);
        return IsFixtureEnabled("accountTokenEditRecovery") && _editedAccountToken is { } edited
            ? rows.Select(row => row.Id == edited.Id ? edited : row).ToArray()
            : rows;
    }

    public Task<ApiTokenCreatedResult> CreateMyApiTokenAsync(ApiTokenCreateRequest request, CancellationToken cancellationToken)
        => CreateApiTokenAsync(request, cancellationToken);

    public Task<ApiTokenResult> UpdateMyApiTokenAsync(Guid tokenId, ApiTokenUpdateRequest request, CancellationToken cancellationToken)
    {
        if (!IsFixtureEnabled("accountTokenEditRecovery"))
            return UpdateApiTokenAsync(tokenId, request, cancellationToken);

        if (Interlocked.Increment(ref _accountTokenEditAttempts) == 1)
            throw new HttpRequestException("API 回應 409 Conflict：Synthetic token edit conflict.", null, HttpStatusCode.Conflict);

        var current = _editedAccountToken is { } edited && edited.Id == tokenId
            ? edited
            : ReadTokenLoad(DemoTenant().Id).Single(row => row.Id == tokenId);
        _editedAccountToken = current with
        {
            Name = request.Name ?? current.Name,
            ExpiresAt = request.ExpiresAt?.ToUniversalTime() ?? current.ExpiresAt
        };
        return Task.FromResult(_editedAccountToken);
    }

    public Task<ApiTokenCreatedResult> RegenerateMyApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
        => RegenerateApiTokenAsync(tokenId, cancellationToken);

    public Task<ApiTokenResult> RevokeMyApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
        => RevokeApiTokenAsync(tokenId, cancellationToken);

    public Task<IReadOnlyList<SkillSummaryResult>> GetSkillsAsync(string? projectId, bool includeArchived,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        if (IndexFixtureMode() == "registry-reload-denied")
        {
            RequireIndexFixtureAccount(account, cancellationToken);
            if (++_indexFixtureRegistryReads > 1)
                throw new HttpRequestException("Synthetic registry reload denied.", null, HttpStatusCode.Forbidden);
        }

        return GetSkillsAsync(projectId, includeArchived, cancellationToken);
    }

    public Task<IReadOnlyList<SkillSummaryResult>> GetSkillsAsync(string? projectId, bool includeArchived, CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("dashboardReadRecovery", "skills") && Interlocked.Increment(ref _skillRegistryRecoveryReads) is 1 or 3)
            throw new InvalidOperationException("Synthetic skill registry failure.");
        if (IsDomainLoad("skills"))
        {
            if (IsFixtureEnabled("skillCatalogState"))
            {
                var read = Interlocked.Increment(ref _skillCatalogStateReads);
                if (read is 1 or 3 or 5)
                    return Task.FromException<IReadOnlyList<SkillSummaryResult>>(new HttpRequestException(null, null, HttpStatusCode.ServiceUnavailable));
                if (read == 2)
                    return Task.FromResult<IReadOnlyList<SkillSummaryResult>>([]);
            }

            var skills = ReadSkillLoad(IsFixtureEnabled("skillExportRecovery"));
            return Task.FromResult<IReadOnlyList<SkillSummaryResult>>(IsFixtureEnabled("skillCommandRecovery") && _savedSkillBinding is { } saved
                ? skills.Select(item => item.Id == saved.SkillId ? item with { Bindings = [saved] } : item).ToArray()
                : skills);
        }
        if (UseSkillLifecycleFixture())
            return Task.FromResult<IReadOnlyList<SkillSummaryResult>>(_lifecycleFixtureSkills.Values.ToArray());
        if (UseSkillImportFixture())
            return ReadSkillImportFixtureAsync(cancellationToken);

        return Task.FromResult<IReadOnlyList<SkillSummaryResult>>(UseSkillPublicationFixture()
            ? [ReadSkillPublicationFixture(BrowserOrdinaryPublicationSkill), ReadSkillPublicationFixture(BrowserRiskyPublicationSkill)]
            : UseSkillCanonicalTagFixture() ? [BrowserSkill]
            : SkillsObservationFixtureOutcome() is not null
                ? [BrowserSkill, BrowserOtherSkill]
                : UseSkillsExecutionFixture(projectId) ? [BrowserSkill] : []);
    }

    private async Task<IReadOnlyList<SkillSummaryResult>> ReadSkillImportFixtureAsync(CancellationToken cancellationToken)
    {
        var imported = _importedSkillFixture?.Result.Skill;
        if (SkillImportFixtureMode() != "selection")
            return imported is null ? [] : [imported];
        if (imported is null)
            return [BrowserSkillImportSelection];

        await _releaseSkillImportRegistryRead.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        return [BrowserSkillImportSelection, imported];
    }

    private SkillSummaryResult ReadSkillPublicationFixture(SkillSummaryResult skill)
        => _publishedSkillVersions.TryGetValue(skill.Versions[0].Id, out var published)
            ? skill with { Versions = [published], DefaultVersionId = published.Id, MetadataVersion = 2, UpdatedAt = BrowserAuditTime.AddMinutes(1) }
            : skill;

    public Task<AgentExecutionDashboardResult> GetAgentExecutionDashboardAsync(string projectId, CancellationToken cancellationToken)
    {
        if (IsDomainLoad("executions"))
        {
            var items = ReadExecutionLoad(projectId, includeActiveLease: IsFixtureEnabled("diagnosticLocalTime"));
            return Task.FromResult(new AgentExecutionDashboardResult(projectId,
                items.GroupBy(item => item.Status).ToDictionary(group => group.Key, group => group.Count()),
                items.Count(item => item.LeaseExpiresAt.HasValue), 0, 0, items.Take(25).ToArray()));
        }
        var useFixture = UseSkillsExecutionFixture(projectId);
        var counts = Enum.GetValues<AgentExecutionStatus>().ToDictionary(status => status, _ => 0);
        if (useFixture)
            counts[BrowserExecution.Status] = 1;

        return Task.FromResult(new AgentExecutionDashboardResult(projectId, counts, 0, 0, 0,
            useFixture ? [BrowserExecution] : []));
    }

    public Task<IReadOnlyList<AgentExecutionResult>> GetAgentExecutionsAsync(AgentExecutionListRequest request, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<AgentExecutionResult>>([]);

    public Task<AgentExecutionResult?> GetAgentExecutionAsync(Guid executionId, CancellationToken cancellationToken)
    {
        if (IsDomainLoad("executions") && IsFixtureEnabled("executionAuditRecovery") &&
            executionId == ExecutionAuditRecoveryId && Interlocked.Increment(ref _executionAuditReads) == 1)
        {
            return Task.FromException<AgentExecutionResult?>(new HttpRequestException("SYNTHETIC-EXECUTION-AUDIT-DIAGNOSTIC", null,
                System.Net.HttpStatusCode.ServiceUnavailable));
        }

        return Task.FromResult<AgentExecutionResult?>(IsDomainLoad("executions")
            ? ReadExecutionLoad(InventoryLoadProject, includeActiveLease: IsFixtureEnabled("diagnosticLocalTime")).SingleOrDefault(item => item.Id == executionId)
            : UseSkillsExecutionFixture() && executionId == BrowserExecution.Id ? BrowserExecution : null);
    }

    public Task<IReadOnlyList<SkillTelemetryAggregateResult>> GetSkillAnalyticsAsync(string? projectId, int windowDays, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SkillTelemetryAggregateResult>>([]);

    public Task<IReadOnlyList<SkillTelemetryAggregateResult>> GetSkillAnalyticsAsync(string? projectId, int windowDays, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetSkillAnalyticsAsync(projectId, windowDays, cancellationToken);

    public Task<IReadOnlyList<SkillTelemetryTrendPointResult>> GetSkillAnalyticsTrendAsync(string? projectId, int windowDays, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SkillTelemetryTrendPointResult>>(IsFixtureEnabled("skillDateProjection")
            ? [new(new DateOnly(2026, 12, 1), 3, 2, 1, 2, 2, 0)]
            : []);

    public Task<IReadOnlyList<SkillTelemetryTrendPointResult>> GetSkillAnalyticsTrendAsync(string? projectId, int windowDays, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetSkillAnalyticsTrendAsync(projectId, windowDays, cancellationToken);

    public Task<SkillMetadataGovernanceReviewResult> GetSkillGovernanceAsync(CancellationToken cancellationToken)
        => Task.FromResult(new SkillMetadataGovernanceReviewResult(0, 0, 0, 0, 0, true, false, []));

    public Task<SkillMetadataGovernanceReviewResult> GetSkillGovernanceAsync(DashboardExportAccount account, CancellationToken cancellationToken)
        => GetSkillGovernanceAsync(cancellationToken);

    public Task<SkillReindexResult> ReindexSkillsAsync(SkillReindexRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new SkillReindexResult(Guid.NewGuid(), SkillSearchGenerationStatus.Active, 0, "{}", true, false));

    public Task<IReadOnlyList<SkillSearchGenerationResult>> GetSkillSearchGenerationsAsync(CancellationToken cancellationToken)
        => IsDomainLoad("skills") && IsFixtureEnabled("skillCatalogState") && Interlocked.Increment(ref _skillCatalogIndexReads) == 2
            ? Task.FromException<IReadOnlyList<SkillSearchGenerationResult>>(new HttpRequestException(null, null, HttpStatusCode.ServiceUnavailable))
            : Task.FromResult<IReadOnlyList<SkillSearchGenerationResult>>(IndexFixtureMode() is { } mode ? ReadIndexFixtureGenerations(mode) : []);

    public Task<IReadOnlyList<SkillSearchGenerationResult>> GetSkillSearchGenerationsAsync(DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IndexFixtureMode() is null)
            return GetSkillSearchGenerationsAsync(cancellationToken);

        var mode = RequireIndexFixtureAccount(account, cancellationToken);
        _indexFixtureReads++;
        if (_indexFixtureConditionalRebuilds > 1 && (mode is "unknown" or "server-conflict" or "read-denied"))
            throw new InvalidOperationException("The synthetic scenario allows a single conditional rebuild, followed only by reads.");

        // Let the page load and preview read the original index before confirmation sees the switch.
        if (mode == "stale" && _indexFixtureReads == 3)
        {
            var target = _indexFixtureGenerations.Single(generation => generation.Status == SkillSearchGenerationStatus.Retired);
            SwitchIndexFixture(target);
        }
        if ((mode is "unknown" or "read-denied") && _indexFixtureHasWritten && !_indexFixtureReadbackWasLost)
        {
            _indexFixtureReadbackWasLost = true;
            throw new HttpRequestException("Synthetic index readback fault.", null,
                mode == "read-denied" ? HttpStatusCode.Forbidden : HttpStatusCode.ServiceUnavailable);
        }

        return Task.FromResult(ReadIndexFixtureGenerations(mode));
    }

    public Task<SkillReindexResult> ReindexSkillsConditionallyAsync(SkillReindexRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        var mode = RequireIndexFixtureAccount(account, cancellationToken);
        if (mode == "registry-reload-denied")
            throw new InvalidOperationException("The synthetic ordinary reload cannot submit a rebuild.");
        if ((mode is "unknown" or "server-conflict" or "read-denied") && ++_indexFixtureConditionalRebuilds != 1)
            throw new InvalidOperationException("Only one conditional rebuild may be attempted.");

        RequireIndexFixtureExpectation(request.ExpectedActive, mode);
        return ReindexSkillsAsync(request, account, cancellationToken);
    }

    public Task<SkillReindexResult> ReindexSkillsAsync(SkillReindexRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        var mode = RequireIndexFixtureAccount(account, cancellationToken);
        if (!request.FullRebuild || !request.Activate || request.SearchProfileVersion != "skill-search-v1" ||
            request.EmbeddingModelId != "context-hub-default" || request.EmbeddingModelVersion != "1" ||
            request.Threshold != 0.35m || string.IsNullOrEmpty(request.IdempotencyKey))
            throw new InvalidOperationException("The synthetic rebuild request differed from the preview.");

        if (mode == "denied")
            throw new HttpRequestException("Synthetic account cannot switch indexes.", null, HttpStatusCode.Forbidden);
        if (mode == "stale")
            throw new InvalidOperationException("A stale index preview must not be submitted.");

        var generation = IndexFixtureGeneration(Guid.NewGuid(), request.SearchProfileVersion, SkillSearchGenerationStatus.Active);
        return Task.FromResult(SwitchIndexFixture(generation));
    }

    public Task<SkillReindexResult> ActivateSkillSearchGenerationAsync(SkillSearchGenerationActivateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new SkillReindexResult(request.GenerationId, SkillSearchGenerationStatus.Active, 0, "{}", true, false));

    public Task<SkillReindexResult> ActivateSkillSearchGenerationConditionallyAsync(SkillSearchGenerationActivateRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        var mode = RequireIndexFixtureAccount(account, cancellationToken);
        if (mode == "registry-reload-denied")
            throw new InvalidOperationException("The synthetic ordinary reload cannot submit a restore.");

        RequireIndexFixtureExpectation(request.ExpectedActive, mode);
        return ActivateSkillSearchGenerationAsync(request, account, cancellationToken);
    }

    public Task<SkillReindexResult> ActivateSkillSearchGenerationAsync(SkillSearchGenerationActivateRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        RequireIndexFixtureAccount(account, cancellationToken);
        var target = _indexFixtureGenerations.Single(item => item.GenerationId == request.GenerationId);
        if (target.Status is not (SkillSearchGenerationStatus.Retired or SkillSearchGenerationStatus.RolledBack) ||
            request.Reason != "Synthetic rollback reason" || string.IsNullOrEmpty(request.IdempotencyKey))
            throw new InvalidOperationException("The synthetic rollback request differed from the preview.");

        return Task.FromResult(SwitchIndexFixture(target));
    }

    private string? IndexFixtureMode()
        => QueryHelpers.ParseQuery(new Uri(_navigation.Uri).Query).TryGetValue("skillIndexFixture", out var mode)
            ? mode.ToString() : null;

    private IReadOnlyList<SkillSearchGenerationResult> ReadIndexFixtureGenerations(string mode)
        => mode == "no-active" && !_indexFixtureHasWritten
            ? _indexFixtureGenerations.Where(generation => generation.Status != SkillSearchGenerationStatus.Active).ToArray()
            : _indexFixtureGenerations;

    private void RequireIndexFixtureExpectation(SkillSearchGenerationExpectation? expectation, string mode)
    {
        var active = ReadIndexFixtureGenerations(mode).SingleOrDefault(item => item.Status == SkillSearchGenerationStatus.Active);
        if (expectation != new SkillSearchGenerationExpectation(active?.GenerationId, active?.ActivatedAt))
            throw new InvalidOperationException("The conditional request must retain the reviewed activation.");

        if (mode == "unavailable")
            throw new ConditionalSkillIndexUnavailableException(HttpStatusCode.MethodNotAllowed);
        if (mode == "server-conflict")
        {
            // A concurrent rollback reactivated the same ID after the last Dashboard read.
            _indexFixtureGenerations = _indexFixtureGenerations.Select(generation => generation.GenerationId == active?.GenerationId
                ? generation with { ActivatedAt = BrowserAuditTime.AddSeconds(1) } : generation).ToArray();
            throw new ConditionalSkillIndexConflictException();
        }
    }

    private string RequireIndexFixtureAccount(DashboardExportAccount account, CancellationToken cancellationToken)
    {
        var mode = IndexFixtureMode() ?? throw new NotSupportedException();
        cancellationToken.ThrowIfCancellationRequested();
        if (_indexFixtureAccount is not null && _indexFixtureAccount != account)
            throw new UnauthorizedAccessException("Synthetic index authentication changed.");
        _indexFixtureAccount = account;
        return mode;
    }

    private SkillReindexResult SwitchIndexFixture(SkillSearchGenerationResult target)
    {
        var active = target with { Status = SkillSearchGenerationStatus.Active, ActivatedAt = BrowserAuditTime };
        _indexFixtureGenerations = [active, .. _indexFixtureGenerations.Where(item => item.GenerationId != target.GenerationId)
            .Select(item => item.Status == SkillSearchGenerationStatus.Active ? item with { Status = SkillSearchGenerationStatus.Retired } : item)];
        _indexFixtureHasWritten = true;
        return new(active.GenerationId, active.Status, active.IndexedVersionCount, active.BenchmarkJson, true, false);
    }

    private static SkillSearchGenerationResult IndexFixtureGeneration(Guid id, string profile, SkillSearchGenerationStatus status)
        => new(id, profile, "context-hub-default", "1", 0.35m, status, 3, "{}", BrowserAuditTime, BrowserAuditTime,
            status == SkillSearchGenerationStatus.Active ? BrowserAuditTime : null);

    public Task<SkillTelemetryReconciliationResult> ReconcileSkillTelemetryAsync(SkillTelemetryReconciliationRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => ReconcileSkillTelemetryAsync(request, cancellationToken);

    public Task<SkillTelemetryReconciliationResult> ReconcileSkillTelemetryAsync(SkillTelemetryReconciliationRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new SkillTelemetryReconciliationResult(Guid.NewGuid(), 0, 0, 0, 0, 0, request.RawEventRetentionDays, request.AggregateRetentionDays, DateTimeOffset.UtcNow, false));

    public async Task<SkillImportPreviewResult> PreviewSkillImportAsync(SkillImportPreviewRequest request, CancellationToken cancellationToken)
    {
        if (SkillsObservationFixtureOutcome() is null)
        {
            throw new NotSupportedException();
        }

        _releaseFirstSkillObservation.TrySetResult();
        var released = await _firstSkillObservationReleased.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        if (!released)
        {
            throw new InvalidOperationException("The delayed Skill observation did not complete through the fixture gate.");
        }

        await Task.Yield();
        return PortableSkillBundleValidator.Validate(request);
    }

    public Task<SkillImportResult> ImportSkillAsync(SkillImportRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillImportPreviewResult> PreviewSkillImportAsync(SkillImportPreviewRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return UseSkillImportFixture()
            ? Task.FromResult(PortableSkillBundleValidator.Validate(request))
            : PreviewSkillImportAsync(request, cancellationToken);
    }

    public Task<SkillImportResult> ImportSkillAsync(SkillImportRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!UseSkillImportFixture()) throw new NotSupportedException();
        var preview = PortableSkillBundleValidator.Validate(request.Skill);
        if (!preview.CanImport || request.ExpectedContentHash != preview.ContentHash)
            throw new HttpRequestException("Synthetic import digest mismatch.", null, HttpStatusCode.Conflict);

        if (_importedSkillFixture is { } earlier)
        {
            if (JsonSerializer.Serialize(earlier.Request) != JsonSerializer.Serialize(request))
                throw new HttpRequestException("Synthetic import replay must match the original intent.", null, HttpStatusCode.Conflict);
            return Task.FromResult(earlier.Result with { Created = false, Replayed = true });
        }

        var input = request.Skill;
        var skillId = Guid.NewGuid();
        var time = BrowserAuditTime;
        var draft = new SkillVersionSummaryResult(Guid.NewGuid(), skillId, input.Version, SkillLifecycleStatus.Draft,
            preview.ContentHash, [], [], [], input.SourceKind, input.SourceRef, input.SourceRevision,
            SkillTrustLevel.Unverified, false, time, null, null, null, null);
        var skill = new SkillSummaryResult(skillId, preview.StableKey, input.Name, input.Description, input.WhenToUse,
            [], [], input.License, [], SkillRiskLevel.Low, 1, preview.ContentHash, null, [], [draft], time, time,
            ArchivedAt: null, OwnerUserId: account.UserId);
        _importedSkillFixture = (request, new(skill, draft, true, false, preview.Validation));
        throw new HttpRequestException("Synthetic import committed before losing its response.");
    }

    public Task<SkillVersionSummaryResult> PublishSkillVersionAsync(SkillPublishRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillVersionSummaryResult> PublishSkillVersionAsync(SkillPublishRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        if (!UseSkillPublicationFixture()) throw new NotSupportedException();
        ArgumentNullException.ThrowIfNull(account);
        cancellationToken.ThrowIfCancellationRequested();
        if (_publicationFixtureAccount is not null && _publicationFixtureAccount != account)
            throw new UnauthorizedAccessException("Synthetic publication authentication changed.");
        _publicationFixtureAccount = account;

        var ordinary = BrowserOrdinaryPublicationSkill.Versions[0];
        var risky = BrowserRiskyPublicationSkill.Versions[0];
        var version = request.SkillVersionId == ordinary.Id ? ordinary : request.SkillVersionId == risky.Id ? risky : null;
        if (version is null)
            throw new HttpRequestException("SkillVersion was not found.", null, HttpStatusCode.NotFound);
        if (!string.Equals(version.ContentHash, request.ExpectedContentHash, StringComparison.Ordinal))
            throw new HttpRequestException("Skill version hash has changed.", null, HttpStatusCode.Conflict);
        if (_publishedSkillVersions.TryGetValue(version.Id, out var alreadyPublished))
            return Task.FromResult(alreadyPublished);

        var requiresApproval = version.Id == risky.Id;
        if (requiresApproval && !request.ApprovalGranted)
            throw new SkillPublishApiException(HttpStatusCode.Conflict, SkillPublishApprovalRequiredException.Code);
        var reference = PortableSkillBundleValidator.BoundAndRedact(request.ApprovalEvidence?.ApprovalReference, 300);
        var reason = PortableSkillBundleValidator.BoundAndRedact(request.ApprovalEvidence?.Reason, 500);
        if (requiresApproval && (string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(reason)))
            throw new SkillPublishApiException(HttpStatusCode.BadRequest, SkillPublishApprovalEvidenceInvalidException.Code);

        var published = version with
        {
            Status = SkillLifecycleStatus.Published,
            PublishedAt = BrowserAuditTime.AddMinutes(1),
            PublishEvidence = new("browser-fixture", version.ContentHash, true, false, false, false, [], [],
                PublishApprovalGranted: requiresApproval, ApprovalActor: requiresApproval ? "browser-fixture-admin" : "",
                ApprovalReference: requiresApproval ? reference : "", ApprovalReason: requiresApproval ? reason : "",
                SelfTestWaiverGranted: requiresApproval && request.ApprovalEvidence?.SelfTestWaiverGranted == true)
        };
        _publishedSkillVersions.Add(published.Id, published);
        return Task.FromResult(published);
    }

    public Task<SkillVersionSummaryResult> ChangeSkillVersionLifecycleAsync(SkillLifecycleRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillVersionSummaryResult> ChangeSkillVersionLifecycleAsync(SkillLifecycleRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        RequireLifecycleFixtureAccount(account, cancellationToken);
        if (request.Target is not { } target || !_lifecycleFixtureSkills.TryGetValue(target.SkillId, out var skill) ||
            skill.Versions.SingleOrDefault(version => version.Id == request.SkillVersionId) is not { } source ||
            target != new SkillVersionChangeTarget(skill.Id, source.ContentHash, source.Status, skill.MetadataVersion, skill.DefaultVersionId) ||
            string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            throw new HttpRequestException("Synthetic fixture lifecycle target does not match.", null, HttpStatusCode.Conflict);
        }

        var time = BrowserAuditTime.AddMinutes(5);
        var changed = (source.Status, request.TargetStatus) switch
        {
            (SkillLifecycleStatus.Published, SkillLifecycleStatus.Deprecated) when
                source.Id == BrowserLifecycleAlpha.Versions[0].Id && skill.DefaultVersionId == BrowserLifecycleAlpha.Versions[1].Id &&
                request.Reason == "Synthetic deprecation evidence" =>
                source with { Status = SkillLifecycleStatus.Deprecated, DeprecatedAt = time },
            (SkillLifecycleStatus.Published, SkillLifecycleStatus.Deprecated) when
                skill.DefaultVersionId == source.Id && request.Reason == "Synthetic archive preparation" =>
                source with { Status = SkillLifecycleStatus.Deprecated, DeprecatedAt = time },
            (SkillLifecycleStatus.Draft or SkillLifecycleStatus.Deprecated or SkillLifecycleStatus.Revoked,
                SkillLifecycleStatus.Archived) when request.Reason == "Synthetic archive evidence" =>
                source with { Status = SkillLifecycleStatus.Archived, ArchivedAt = time },
            _ => throw new HttpRequestException("Synthetic fixture lifecycle transition does not match.", null, HttpStatusCode.Conflict)
        };
        var archivedDefault = changed.Status == SkillLifecycleStatus.Archived && skill.DefaultVersionId == source.Id;
        var versions = skill.Versions.Select(version => version.Id == changed.Id ? changed : version).ToArray();
        _lifecycleFixtureSkills[skill.Id] = skill with
        {
            Versions = versions,
            DefaultVersionId = archivedDefault
                ? versions.SingleOrDefault(version => version.Status == SkillLifecycleStatus.Published)?.Id
                : skill.DefaultVersionId,
            MetadataVersion = archivedDefault ? skill.MetadataVersion + 1 : skill.MetadataVersion
        };
        if (archivedDefault && skill.Id == BrowserLifecycleAlpha.Id)
            throw new HttpRequestException("Synthetic archive committed before losing its response.");

        return Task.FromResult(changed);
    }

    public Task<SkillSummaryResult> SetSkillDefaultVersionAsync(SkillDefaultVersionRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillSummaryResult> SetSkillDefaultVersionAsync(SkillDefaultVersionRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        RequireLifecycleFixtureAccount(account, cancellationToken);
        if (request.SkillId != BrowserLifecycleAlpha.Id || !_lifecycleFixtureSkills.TryGetValue(request.SkillId, out var skill) ||
            skill.DefaultVersionId != BrowserLifecycleAlpha.Versions[0].Id || skill.MetadataVersion != request.ExpectedMetadataVersion ||
            request.SkillVersionId != BrowserLifecycleAlpha.Versions[1].Id ||
            request.ExpectedContentHash != BrowserLifecycleAlpha.Versions[1].ContentHash || string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            throw new HttpRequestException("Synthetic fixture default target does not match.", null, HttpStatusCode.Conflict);
        }

        _lifecycleFixtureSkills[skill.Id] = skill with
        {
            DefaultVersionId = request.SkillVersionId,
            MetadataVersion = skill.MetadataVersion + 1,
            UpdatedAt = BrowserAuditTime.AddMinutes(2)
        };
        // The mutation committed, but only the scoped readback can establish the resulting pin.
        throw new HttpRequestException("Synthetic default change committed before losing its response.");
    }

    public Task<SkillSummaryResult?> GetBoundSkillAsync(Guid skillId, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("skillCommandRecovery") && skillId == SkillCommandRecoveryId && _savedSkillBinding is { } saved)
        {
            var selected = ReadSkillLoad(exportRecovery: false).Single(item => item.Id == skillId);
            return Task.FromResult<SkillSummaryResult?>(selected with { Bindings = [saved] });
        }

        if (UseSkillPublicationFixture())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_publicationFixtureAccount != account)
                throw new UnauthorizedAccessException("Synthetic publication readback must use the publishing account.");
            var publication = new[] { BrowserOrdinaryPublicationSkill, BrowserRiskyPublicationSkill }.SingleOrDefault(item => item.Id == skillId);
            return Task.FromResult(publication is null ? null : ReadSkillPublicationFixture(publication));
        }

        RequireLifecycleFixtureAccount(account, cancellationToken);
        return Task.FromResult(_lifecycleFixtureSkills.TryGetValue(skillId, out var skill) ? skill : null);
    }

    private void RequireLifecycleFixtureAccount(DashboardExportAccount account, CancellationToken cancellationToken)
    {
        if (!UseSkillLifecycleFixture()) throw new NotSupportedException();
        ArgumentNullException.ThrowIfNull(account);
        cancellationToken.ThrowIfCancellationRequested();
        if (_lifecycleFixtureAccount is not null && _lifecycleFixtureAccount != account)
            throw new UnauthorizedAccessException("Synthetic lifecycle authentication changed.");
        _lifecycleFixtureAccount = account;
    }

    public Task<SkillBindingResult> UpsertSkillBindingAsync(SkillBindingUpsertRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => UpsertSkillBindingAsync(request, cancellationToken);

    public Task<SkillBindingResult> UpsertSkillBindingAsync(SkillBindingUpsertRequest request, CancellationToken cancellationToken)
    {
        if (!IsFixtureEnabled("skillCommandRecovery") || request.SkillId != SkillCommandRecoveryId)
            throw new NotSupportedException();
        if (Interlocked.Increment(ref _skillBindingRecoveryAttempts) == 1)
            throw new InvalidOperationException("API 回應 409 Conflict：Synthetic binding conflict.");
        var binding = new SkillBindingResult(Guid.NewGuid(), request.SkillId, request.Scope, request.ScopeValue,
            request.Mode, request.VersionConstraint, request.ExpectedRevision.GetValueOrDefault() + 1, BrowserAuditTime);
        _savedSkillBinding = binding;
        return Task.FromResult(binding);
    }

    public Task<PortableSkillBundle> ExportSkillVersionAsync(Guid skillVersionId, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("skillExportRecovery") && skillVersionId == InventoryLoadId("789b0000", InventoryLoadCount))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _skillExportRecoveryAttempts) == 1)
                throw new InvalidOperationException("API 回應 503 ServiceUnavailable：Synthetic bundle read failure.");
            return Task.FromResult(SkillExportRecoveryBundle);
        }

        if (SkillImportFixtureMode() != "selection" || skillVersionId != BrowserSkillImportSelection.Versions[0].Id)
            throw new NotSupportedException();

        cancellationToken.ThrowIfCancellationRequested();
        // An independent read releases the delayed registry snapshot after the browser opens the review.
        _releaseSkillImportRegistryRead.TrySetResult();
        return Task.FromResult(BrowserSkillImportExportBundle);
    }

    public Task<SkillVersionDiffResult> DiffSkillVersionsAsync(Guid skillId, Guid leftVersionId, Guid rightVersionId, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillVersionDiffResult> DiffSkillVersionsAsync(Guid skillId, Guid leftVersionId, Guid rightVersionId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => DiffSkillVersionsAsync(skillId, leftVersionId, rightVersionId, cancellationToken);

    public Task<IReadOnlyList<SkillSourceObservationResult>> GetSkillSourceObservationsAsync(Guid skillId, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetSkillSourceObservationsAsync(skillId, cancellationToken);

    public async Task<IReadOnlyList<SkillSourceObservationResult>> GetSkillSourceObservationsAsync(Guid skillId, CancellationToken cancellationToken)
    {
        if (IsFixtureEnabled("skillCommandRecovery") && skillId == SkillCommandRecoveryId && _savedSkillObservation is { } saved)
        {
            if (Interlocked.Increment(ref _skillObservationReadbackFailures) == 1)
                throw new InvalidOperationException("Synthetic source observation readback failure.");
            return [saved];
        }

        if (SkillsObservationFixtureOutcome() is not { } outcome)
        {
            return [];
        }

        if (skillId == BrowserOtherSkill.Id)
        {
            return [BrowserObservation(skillId, "current-beta-revision")];
        }

        if (skillId != BrowserSkill.Id)
        {
            return [];
        }

        if (Interlocked.Increment(ref _firstSkillObservationReadCount) > 1)
        {
            return [BrowserObservation(skillId, "current-alpha-revision")];
        }

        try
        {
            await _releaseFirstSkillObservation.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            _firstSkillObservationReleased.TrySetResult(true);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _firstSkillObservationReleased.TrySetResult(false);
            throw;
        }

        return outcome switch
        {
            "error" => throw new InvalidOperationException("stale-alpha-observation-error"),
            "empty" => [],
            _ => [BrowserObservation(skillId, "stale-alpha-revision")]
        };
    }

    public Task<SkillSourceObservationResult> RecordSkillSourceObservationAsync(SkillSourceObservationRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => RecordSkillSourceObservationAsync(request, cancellationToken);

    public Task<SkillSourceObservationResult> RecordSkillSourceObservationAsync(SkillSourceObservationRequest request, CancellationToken cancellationToken)
    {
        if (!IsFixtureEnabled("skillCommandRecovery") || request.SkillId != SkillCommandRecoveryId)
            throw new NotSupportedException();
        var observation = BrowserObservation(request.SkillId, request.ObservedRevision) with
        {
            SourceRef = request.SourceRef,
            ObservedContentHash = request.ObservedContentHash,
            SourceAvailable = request.SourceAvailable,
            SignatureVerified = request.SignatureVerified
        };
        _savedSkillObservation = observation;
        return Task.FromResult(observation);
    }

    public Task<IReadOnlyList<SkillResolutionDetailResult>> GetSkillResolutionsAsync(string? projectId, int limit, CancellationToken cancellationToken)
        => IsDomainLoad("skills") && IsFixtureEnabled("skillCatalogState") && Interlocked.Increment(ref _skillCatalogAuditReads) == 3
            ? Task.FromException<IReadOnlyList<SkillResolutionDetailResult>>(new HttpRequestException(null, null, HttpStatusCode.BadGateway))
            : Task.FromResult<IReadOnlyList<SkillResolutionDetailResult>>(UseSkillsExecutionFixture(projectId) && limit > 0
            ? [BrowserSkillResolution]
            : []);

    public Task<IReadOnlyList<SkillResolutionDetailResult>> GetSkillResolutionsAsync(string? projectId, int limit, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetSkillResolutionsAsync(projectId, limit, cancellationToken);

    private bool UseSkillsExecutionFixture(string? projectId = null)
        => (projectId is null || projectId == BrowserExecution.ProjectId)
            && QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("skillsExecutionFixture", out var enabled)
            && enabled == "true";

    private bool UseSkillPublicationFixture()
        => _environment.IsEnvironment("Testing") &&
            QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("skillPublicationFixture", out var enabled) && enabled == "true";

    private bool UseSkillImportFixture()
        => SkillImportFixtureMode() is "true" or "selection";

    private string? SkillImportFixtureMode()
        => _environment.IsEnvironment("Testing") &&
            QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("skillImportFixture", out var mode) ? mode.ToString() : null;

    private bool UseSkillLifecycleFixture()
        => _environment.IsEnvironment("Testing") &&
            QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("skillLifecycleFixture", out var enabled) && enabled == "true";

    private readonly TaskCompletionSource _releaseFirstSkillObservation = new();
    private readonly TaskCompletionSource<bool> _firstSkillObservationReleased = new();
    private int _firstSkillObservationReadCount;

    private string? SkillsObservationFixtureOutcome()
        => QueryHelpers.ParseQuery(_navigation.ToAbsoluteUri(_navigation.Uri).Query)
                .TryGetValue("skillsObservationFixture", out var outcome)
            && outcome.ToString() is "success" or "error" or "empty"
            ? outcome.ToString()
            : null;

    private static SkillSourceObservationResult BrowserObservation(Guid skillId, string revision)
        => new(Guid.NewGuid(), skillId, SkillSourceDriftStatus.InSync, "browser-fixture", revision, BrowserSkillContentHash,
            true, false, false, false, "{}", BrowserAuditTime, false);

    private static readonly Guid BrowserExecutionId = Guid.Parse("483d7042-fcab-4351-94bc-142ea3435546");
    private static readonly Guid BrowserExecutionWorkItemId = Guid.Parse("4a6e80be-8cf1-46bb-92ce-d64a82fe7c12");
    private static readonly Guid BrowserSkillId = Guid.Parse("17fcf100-5960-4b7b-8bd3-6c735bb2a637");
    private static readonly Guid BrowserSkillVersionId = Guid.Parse("85c86188-4dcb-4410-8b74-dca90d1f7712");
    private const string BrowserSkillName = "Execution audit fixture skill";
    private const string BrowserSkillVersionNumber = "1.2.3";
    private static readonly string BrowserSkillContentHash = new('a', 64);
    private static readonly string BrowserPackageHash = new('b', 64);
    private static readonly DateTimeOffset BrowserAuditTime = DateTimeOffset.UnixEpoch.AddDays(20_000);

    private static readonly AgentExecutionResult BrowserExecution = new(
        BrowserExecutionId, BrowserExecutionWorkItemId, null, "ContextHub", "browser-audit-repository", "Codex",
        AgentExecutionStatus.Completed, Priority: 50, Attempt: 1, MaxAttempts: 3,
        ClaimedByAgentId: "browser-audit-worker", LeaseVersion: 1, LeaseExpiresAt: null,
        FailureClass: string.Empty, StructuredReasonJson: "{}", PackageHash: BrowserPackageHash,
        Package: new(AgentExecutionContract.Version, BrowserExecutionId, BrowserExecutionWorkItemId,
            "ContextHub", "browser-audit-repository", "Read back the execution and its pinned skill",
            [], [], [], [], [], "Codex", [], "browser-fixture", null),
        CreatedAt: BrowserAuditTime, UpdatedAt: BrowserAuditTime, StartedAt: BrowserAuditTime, CompletedAt: BrowserAuditTime,
        Events:
        [
            new(Guid.Parse("944b216c-5f3a-4c5c-8a00-210c0dfd6020"), AgentExecutionEventType.Completed, 1,
                "browser-audit-worker", """{"evidence":"browser-audit-completion"}""", BrowserAuditTime)
        ]);

    private static readonly SkillSummaryResult BrowserSkill = new(
        BrowserSkillId, "execution-audit-fixture", BrowserSkillName, "Synthetic skill for execution audit readback",
        "Use while reading execution evidence", [], [], "MIT", [], SkillRiskLevel.Low, MetadataVersion: 1,
        MetadataHash: new string('c', 64), DefaultVersionId: BrowserSkillVersionId, Bindings: [],
        Versions:
        [
            new(BrowserSkillVersionId, BrowserSkillId, BrowserSkillVersionNumber, SkillLifecycleStatus.Published,
                BrowserSkillContentHash, [], [], [], SkillSourceKind.LocalUpload, "browser-fixture", "fixture-1",
                SkillTrustLevel.Unverified, SignatureVerified: false, CreatedAt: BrowserAuditTime,
                PublishedAt: BrowserAuditTime, DeprecatedAt: null, RevokedAt: null, ArchivedAt: null)
        ],
        CreatedAt: BrowserAuditTime, UpdatedAt: BrowserAuditTime, ArchivedAt: null);

    private static readonly SkillSummaryResult BrowserOtherSkill = BrowserSkill with
    {
        Id = Guid.Parse("753bbee1-bbb3-4d1b-8065-e86684945930"),
        StableKey = "source-observation-fixture-beta",
        Name = "Source observation fixture beta",
        DefaultVersionId = null,
        Versions = []
    };

    private static readonly SkillSummaryResult BrowserOrdinaryPublicationSkill = CreateBrowserPublicationSkill(
        new Guid("0fe647f5-6926-4e71-9f36-cd818d84cc84"), new Guid("3fe4b045-19fd-4c48-a571-39665085a219"),
        "publication-fixture-ordinary", "Publication fixture ordinary", "1.0.0", '1', SkillRiskLevel.Low);

    private static readonly SkillSummaryResult BrowserRiskyPublicationSkill = CreateBrowserPublicationSkill(
        new Guid("9a3cc41f-c29d-4965-a65a-a8dd98b0635a"), new Guid("2ac78714-1e28-4a23-8d99-15d20a652c57"),
        "publication-fixture-risky", "Publication fixture risky", "2.0.0", '2', SkillRiskLevel.High);

    private static readonly PortableSkillBundle BrowserSkillImportExportBundle =
        new([new("SKILL.md", Convert.ToBase64String("synthetic fixture"u8))]);

    private static readonly SkillSummaryResult BrowserSkillImportSelection = BrowserRiskyPublicationSkill with
    {
        Versions =
        [
            BrowserRiskyPublicationSkill.Versions[0] with
            {
                ContentHash = PortableSkillBundleValidator.ComputeContentHash(BrowserSkillImportExportBundle)
            }
        ]
    };

    private static readonly SkillSummaryResult BrowserLifecycleAlpha = CreateLifecycleSkill(
        new Guid("d430b32e-1e84-4c39-ac86-6019ac265afb"), new Guid("0ec9ad72-1d34-4bc0-b751-d13bbbf258b2"),
        "lifecycle-fixture-alpha", "Lifecycle fixture alpha", "1.0.0", '3',
        new Guid("3bd7a522-adc3-4bfb-8ec6-3868bb347cb2"));

    private static readonly SkillSummaryResult BrowserLifecycleBeta = CreateLifecycleBeta();

    private static SkillSummaryResult CreateLifecycleBeta()
    {
        var skill = CreateLifecycleSkill(new Guid("0565b018-86b1-4d77-b6cc-30da4342278e"), new Guid("fa87bb3d-8c7b-4adb-926a-0ef178f8f183"),
            "lifecycle-fixture-beta", "Lifecycle fixture beta", "3.0.0", '5');
        var published = skill.Versions[0];
        return skill with
        {
            Versions =
            [
                published,
                published with { Id = new Guid("9a8eb7a3-ccec-4db7-a15e-a4ce8c5bae42"), Version = "4.0.0", ContentHash = new string('6', 64),
                    Status = SkillLifecycleStatus.Draft, PublishedAt = null },
                published with { Id = new Guid("bd2f923b-64b0-474d-9177-94c94600a4db"), Version = "2.0.0", ContentHash = new string('7', 64),
                    Status = SkillLifecycleStatus.Revoked, RevokedAt = BrowserAuditTime }
            ]
        };
    }

    private static SkillSummaryResult CreateLifecycleSkill(Guid skillId, Guid versionId, string stableKey, string name,
        string version, char hashCharacter, Guid? otherVersionId = null)
    {
        var skill = CreateBrowserPublicationSkill(skillId, versionId, stableKey, name, version, hashCharacter, SkillRiskLevel.Low);
        var first = skill.Versions[0] with { Status = SkillLifecycleStatus.Published, PublishedAt = BrowserAuditTime };
        return skill with
        {
            Description = "Synthetic published skill for lifecycle checks",
            WhenToUse = "Use when checking lifecycle and default-version controls",
            DefaultVersionId = first.Id,
            MetadataVersion = 7,
            Versions = otherVersionId is { } other
                ? [first, first with { Id = other, Version = "2.0.0", ContentHash = new string('4', 64) }]
                : [first]
        };
    }

    private static SkillSummaryResult CreateBrowserPublicationSkill(Guid skillId, Guid versionId, string stableKey, string name,
        string version, char hashCharacter, SkillRiskLevel riskLevel)
        => new(skillId, stableKey, name, "Synthetic draft for Skill publication", "Use when checking Skill publication",
            [], [], "MIT", [], riskLevel, MetadataVersion: 1, MetadataHash: new string('c', 64), DefaultVersionId: null, Bindings: [],
            Versions:
            [
                new(versionId, skillId, version, SkillLifecycleStatus.Draft, new string(hashCharacter, 64), [], [], [],
                    SkillSourceKind.LocalUpload, "browser-fixture", "fixture-1", SkillTrustLevel.Unverified, SignatureVerified: false,
                    CreatedAt: BrowserAuditTime, PublishedAt: null, DeprecatedAt: null, RevokedAt: null, ArchivedAt: null)
            ],
            CreatedAt: BrowserAuditTime, UpdatedAt: BrowserAuditTime, ArchivedAt: null);

    private static readonly SkillResolutionDetailResult BrowserSkillResolution = new(
        Guid.Parse("244dcee5-f60c-4dd6-8f43-b9ee37eb125f"), BrowserExecution.Id, BrowserExecution.WorkItemId,
        BrowserExecution.ProjectId, BrowserExecution.RepositoryId, BrowserExecution.AgentType, Round: 1, MaxSearchRounds: 2,
        Status: SkillResolutionStatus.Completed, QueryHash: new string('d', 64),
        SearchGenerationId: Guid.Parse("c4478e4a-824d-425b-9b71-557c05b7515b"),
        Candidates:
        [
            new(BrowserSkillVersionId, BrowserSkillVersionNumber, BrowserSkillName, Rank: 1, Score: 0.9m, Threshold: 0.5m,
                MatchReasons: ["fixture"], Pinned: true, Released: false, ContentHash: BrowserSkillContentHash)
        ],
        Events: [], CreatedAt: BrowserAuditTime, UpdatedAt: BrowserAuditTime);
}
