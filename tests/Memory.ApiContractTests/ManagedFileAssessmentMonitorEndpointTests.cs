using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class ManagedFileAssessmentMonitorEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    private const string MonitorPath = "/api/dashboard/operations/managed-file-assessments";
    private const string AssessmentPurpose = "security-assessment";
    private const string Applied = "SecurityAssessmentApplied";
    private const string ScannerUnavailable = "AssessmentScannerUnavailable";
    private const string ParserUnsupported = "AssessmentParserUnsupported";

    [DockerRequiredFact]
    public async Task Monitor_counts_only_committed_assessment_events_in_the_admin_project_and_utc_window()
    {
        var now = new DateTimeOffset(2026, 9, 12, 23, 7, 19, TimeSpan.Zero);
        var from = now.AddHours(-24);
        await using var factory = environment.GetFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FixedTimeProvider(now))));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var suffix = Guid.NewGuid().ToString("N");
        var project = $"assessment-{suffix}";
        var otherProject = $"assessment-other-{suffix}";
        var emptyProject = $"assessment-empty-{suffix}";
        var tenant = new Tenant { Slug = $"assess-{suffix}", DisplayName = "Synthetic assessment tenant" };
        var foreignTenant = new Tenant { Slug = $"assess-other-{suffix}", DisplayName = "Synthetic foreign tenant" };
        db.Tenants.AddRange(tenant, foreignTenant);
        await db.SaveChangesAsync();
        var admin = new TenantUser { TenantId = tenant.Id, Username = "assessment-admin", Role = TenantUserRole.Admin };
        var member = new TenantUser { TenantId = tenant.Id, Username = "assessment-member", Role = TenantUserRole.Member };
        var foreign = new TenantUser { TenantId = foreignTenant.Id, Username = "assessment-foreign", Role = TenantUserRole.Admin };
        db.TenantUsers.AddRange(admin, member, foreign);
        await db.SaveChangesAsync();

        // Repeated reports deliberately share the same subject IDs. The projection counts committed events.
        var fileId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        Add(Applied, from);
        Add(Applied, from.AddHours(2));
        Add(Applied, from.AddHours(2), projectId: project.ToUpperInvariant());
        Add(ScannerUnavailable, from.AddHours(4));
        Add(ScannerUnavailable, from.AddHours(4));
        Add(ParserUnsupported, now.AddTicks(-10));

        Add(Applied, from.AddTicks(-10));
        Add(ScannerUnavailable, now);
        Add(ParserUnsupported, now.AddTicks(10));
        Add(Applied, from.AddHours(5), actor: foreign);
        Add(ParserUnsupported, from.AddHours(5), projectId: otherProject);
        Add(Applied, from.AddHours(5), operation: FileOperation.SecurityRelease);
        Add(Applied, from.AddHours(5), purpose: "quarantine-rescan");
        Add("QuarantineClearedAfterVerifiedRescan", from.AddHours(5), purpose: "quarantine-rescan");
        Add(ScannerUnavailable, from.AddHours(5), allowed: false);
        Add("UnrecognizedSyntheticReason", from.AddHours(5));
        await db.SaveChangesAsync();

        using var adminReader = await CreateClientAsync(admin, [project, emptyProject], [SecurityScopes.MemoryRead]);
        using var adminWithoutRead = await CreateClientAsync(admin, [project], [SecurityScopes.LogsRead]);
        using var nonAdmin = await CreateClientAsync(member, [project], [SecurityScopes.MemoryRead]);
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = null;

        await AssertSummaryAsync(adminReader, $"  {project.ToUpperInvariant()}  ", from, now, applied: 3, unavailable: 2, unsupported: 1);
        await AssertSummaryAsync(adminReader, emptyProject, from, now, applied: 0, unavailable: 0, unsupported: 0);
        await AssertStatusAsync(adminReader, otherProject, HttpStatusCode.Forbidden);
        await AssertStatusAsync(adminWithoutRead, project, HttpStatusCode.Forbidden);
        await AssertStatusAsync(nonAdmin, project, HttpStatusCode.Forbidden);
        await AssertStatusAsync(anonymous, project, HttpStatusCode.Unauthorized);
        foreach (var invalidProject in new[] { null, "  ", "default", "user", "shared", "*" })
            await AssertStatusAsync(adminReader, invalidProject, HttpStatusCode.BadRequest);

        void Add(string reason, DateTimeOffset instant, TenantUser? actor = null, string? projectId = null,
            FileOperation operation = FileOperation.SecurityRescan, string purpose = AssessmentPurpose, bool allowed = true)
        {
            var auditActor = actor ?? member;
            db.FileAccessEvents.Add(new FileAccessEvent
            {
                FileAssetId = fileId,
                FileVersionId = versionId,
                TenantId = auditActor.TenantId,
                OwnerUserId = auditActor.Id,
                ActorId = auditActor.Id.ToString("D"),
                ProjectId = projectId ?? project,
                Operation = operation,
                Purpose = purpose,
                Allowed = allowed,
                ReasonCode = reason,
                CreatedAt = instant
            });
        }

        async Task<HttpClient> CreateClientAsync(TenantUser user, string[] projects, string[] scopes)
        {
            var token = await security.CreateTokenAsync(new(user.TenantId, user.Id, "Synthetic assessment monitor",
                Scopes: scopes, AllowedProjectIds: projects), default);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
            return client;
        }
    }

    private static async Task AssertSummaryAsync(HttpClient client, string project, DateTimeOffset from, DateTimeOffset to,
        long applied, long unavailable, long unsupported)
    {
        using var response = await client.GetAsync(PathFor(project));
        response.EnsureSuccessStatusCode();
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var summary = json.RootElement;
        summary.EnumerateObject().Select(property => property.Name).Should()
            .BeEquivalentTo(new[] { "fromUtc", "toUtc", "appliedCount", "scannerUnavailableCount", "parserUnsupportedCount" });
        var actualFrom = summary.GetProperty("fromUtc").GetDateTimeOffset();
        var actualTo = summary.GetProperty("toUtc").GetDateTimeOffset();
        actualFrom.Should().Be(from);
        actualFrom.Offset.Should().Be(TimeSpan.Zero);
        actualTo.Should().Be(to);
        actualTo.Offset.Should().Be(TimeSpan.Zero);
        summary.GetProperty("appliedCount").GetInt64().Should().Be(applied);
        summary.GetProperty("scannerUnavailableCount").GetInt64().Should().Be(unavailable);
        summary.GetProperty("parserUnsupportedCount").GetInt64().Should().Be(unsupported);
    }

    private static async Task AssertStatusAsync(HttpClient client, string? project, HttpStatusCode status)
    {
        using var response = await client.GetAsync(PathFor(project));
        response.StatusCode.Should().Be(status);
    }

    private static string PathFor(string? project)
        => project is null ? MonitorPath : $"{MonitorPath}?projectId={Uri.EscapeDataString(project)}";

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
