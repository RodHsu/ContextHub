using System.Net;
using Memory.Application;
using Memory.Domain;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private const string SourceContractConfig = """{"rootPath":"/isolated-dashboard-fixtures/source-contract"}""";
    private const string SourceReadbackConfig = """{"rootPath":"/isolated-dashboard-fixtures/replaced","order":["first","second"],"rootPath":"/isolated-dashboard-fixtures/source-contract"}""";
    private const string SourceReadbackWrongOrder = """{"order":["second","first"],"rootPath":"/isolated-dashboard-fixtures/source-contract"}""";
    private const string SourceReadbackEquivalent = """{ "order": ["first", "second"], "rootPath": "/isolated-dashboard-fixtures/source-contract" }""";
    private const string SourceContractPlaceholder = """{"fixtureMarker":"not-a-credential"}""";
    private static readonly DateTimeOffset SourceContractInstant = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid SourceContractExistingId = Guid.Parse("8cfede51-b81e-43f3-9085-1b9f1622c001");
    private static readonly Guid SourceContractCreatedId = Guid.Parse("8cfede51-b81e-43f3-9085-1b9f1622c002");

    private SourceConnectionResult? _sourceContractUpdated;
    private SourceConnectionResult? _sourceContractCreated;
    private int _sourceContractWrites;
    private int _sourceContractReadbacks;

    private string? SourceContractScenario()
        => IsFixtureEnabled("sourceSecretContract", "keep") ? "keep"
            : IsFixtureEnabled("sourceSecretContract", "provided") ? "provided"
            : IsFixtureEnabled("sourceSecretContract", "create") ? "create"
            : IsFixtureEnabled("sourceSaveReadback", "recover") ? "recover"
            : IsFixtureEnabled("sourceSaveReadback", "advanced") ? "advanced"
            : IsFixtureEnabled("sourceSaveReadback", "unauthorized") ? "unauthorized"
            : IsFixtureEnabled("sourceSaveReadback", "forbidden") ? "forbidden"
            : null;

    private static bool IsSourceSaveReadbackScenario(string scenario)
        => scenario is "recover" or "advanced" or "unauthorized" or "forbidden";

    private static SourceConnectionResult ExistingSourceContractFixture(string scenario)
        => new(SourceContractExistingId, ProjectContext.DefaultProjectId, "SYNTHETIC-CONFIG-ORIGINAL", SourceKind.LocalDocs,
            false, SourceContractConfig, scenario is "keep" or "advanced", string.Empty, null, SourceContractInstant.AddDays(-1), SourceContractInstant);

    private Task<IReadOnlyList<SourceConnectionResult>> ReadSourceContractFixtureAsync(SourceListRequest request, string scenario)
    {
        IReadOnlyList<SourceConnectionResult> rows = _sourceContractCreated is { } created
            ? [ExistingSourceContractFixture(scenario), created]
            : [_sourceContractUpdated ?? ExistingSourceContractFixture(scenario)];
        if (_sourceContractUpdated is { } saved && IsSourceSaveReadbackScenario(scenario) &&
            ProjectContext.Matches(request.ProjectId, saved.ProjectId))
        {
            var attempt = Interlocked.Increment(ref _sourceContractReadbacks);
            if (attempt == 1)
                return Task.FromException<IReadOnlyList<SourceConnectionResult>>(
                    new HttpRequestException("SYNTHETIC-WRITE-READBACK-DIAGNOSTIC", null, HttpStatusCode.ServiceUnavailable));
            if (scenario is "unauthorized" or "forbidden")
                return Task.FromException<IReadOnlyList<SourceConnectionResult>>(
                    new HttpRequestException(null, null, scenario == "unauthorized" ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden));

            if (scenario == "advanced")
                return Task.FromResult<IReadOnlyList<SourceConnectionResult>>([saved with
                {
                    UpdatedAt = SourceContractInstant.AddMinutes(2),
                    LastSuccessfulSyncAt = SourceContractInstant.AddMinutes(2)
                }]);

            rows = attempt switch
            {
                2 => [saved with { UpdatedAt = SourceContractInstant }],
                3 => [saved with { UpdatedAt = SourceContractInstant.AddMinutes(1), ConfigJson = SourceReadbackWrongOrder }],
                _ => [saved with { UpdatedAt = SourceContractInstant.AddMinutes(1), ConfigJson = SourceReadbackEquivalent }]
            };
        }
        return Task.FromResult<IReadOnlyList<SourceConnectionResult>>(rows
            .Where(row => ProjectContext.Matches(row.ProjectId, request.ProjectId))
            .Where(row => !request.Enabled.HasValue || row.Enabled == request.Enabled.Value)
            .Where(row => !request.SourceKind.HasValue || row.SourceKind == request.SourceKind.Value)
            .ToArray());
    }

    private Task<SourceConnectionResult> UpdateSourceContractFixtureAsync(SourceConnectionUpdateRequest request, string scenario)
    {
        var previous = ExistingSourceContractFixture(scenario);
        if (scenario == "create" || request.Id != previous.Id || request.ProjectId != previous.ProjectId ||
            request.ConfigJson != (scenario == "recover" ? SourceReadbackConfig : previous.ConfigJson) || request.Enabled != previous.Enabled ||
            string.IsNullOrWhiteSpace(request.Name) ||
            (scenario == "provided" && request.SecretJson != SourceContractPlaceholder) ||
            (scenario == "keep" && !string.IsNullOrWhiteSpace(request.SecretJson)) ||
            (IsSourceSaveReadbackScenario(scenario) && request.SecretJson is not null) ||
            Interlocked.Increment(ref _sourceContractWrites) != 1)
            throw new InvalidOperationException("Unexpected synthetic source configuration update.");

        // Model the service's null vs empty distinction without storing or writing any credential material.
        return Task.FromResult(_sourceContractUpdated = previous with
        {
            Name = request.Name,
            ConfigJson = request.ConfigJson!,
            HasSecret = request.SecretJson is null ? previous.HasSecret : !string.IsNullOrWhiteSpace(request.SecretJson),
            UpdatedAt = SourceContractInstant.AddMinutes(1).AddTicks(IsSourceSaveReadbackScenario(scenario) ? 7 : 0)
        });
    }

    private Task<SourceConnectionResult> CreateSourceContractFixtureAsync(SourceConnectionCreateRequest request, string scenario)
    {
        if (scenario != "create" || request.ProjectId != ProjectContext.DefaultProjectId || request.SourceKind != SourceKind.LocalDocs ||
            request.ConfigJson != SourceContractConfig || request.SecretJson != string.Empty ||
            request.Enabled || string.IsNullOrWhiteSpace(request.Name) ||
            Interlocked.Increment(ref _sourceContractWrites) != 1)
            throw new InvalidOperationException("Unexpected synthetic source configuration creation.");

        return Task.FromResult(_sourceContractCreated = new(SourceContractCreatedId, request.ProjectId, request.Name,
            request.SourceKind, request.Enabled, request.ConfigJson, false, string.Empty, null,
            SourceContractInstant.AddMinutes(1), SourceContractInstant.AddMinutes(1)));
    }
}
