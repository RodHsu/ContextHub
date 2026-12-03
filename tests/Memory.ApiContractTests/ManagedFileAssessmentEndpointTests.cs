using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class ManagedFileAssessmentEndpointTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Assessment_enforces_current_project_and_lifecycle_even_without_revision()
    {
        var project = $"assessment-{Guid.NewGuid():N}";
        var otherProject = $"{project}-other";
        var plainToken = RandomNumberGenerator.GetHexString(48);
        var factory = environment.GetFactory();
        Guid allowed;
        Guid scannerUnavailable;
        Guid parserUnsupported;
        Guid forbidden;
        Guid deletedAsset;
        Guid deletedVersion;
        Guid actorId;
        Guid quarantineWithoutApproval;
        Guid approvedQuarantine;
        Guid previouslyAssessedVersion;
        string memoryOnlyToken;
        using (var seed = factory.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var actor = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
            actorId = actor.Id;
            var now = DateTimeOffset.UtcNow;
            db.ApiTokens.Add(new ApiToken
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.Id,
                Name = project,
                TokenHash = TenantSecurityService.HashToken(plainToken),
                TokenPrefix = "fixture",
                TokenLastFour = plainToken[^4..],
                Scopes = [SecurityScopes.SecurityManage],
                AllowedProjectIds = [project.ToUpperInvariant()],
                ExpiresAt = now.AddMinutes(10),
                CreatedAt = now,
                UpdatedAt = now
            });
            allowed = await SeedVersionAsync(project, FileAssetState.Active, FileVersionLifecycle.IntegrityVerified);
            scannerUnavailable = await SeedVersionAsync(project, FileAssetState.Active, FileVersionLifecycle.IntegrityVerified);
            parserUnsupported = await SeedVersionAsync(project, FileAssetState.Active, FileVersionLifecycle.IntegrityVerified);
            forbidden = await SeedVersionAsync(otherProject, FileAssetState.Active, FileVersionLifecycle.IntegrityVerified);
            deletedAsset = await SeedVersionAsync(project, FileAssetState.LogicalDeleted, FileVersionLifecycle.IntegrityVerified);
            deletedVersion = await SeedVersionAsync(project, FileAssetState.Active, FileVersionLifecycle.LogicalDeleted);

            quarantineWithoutApproval = await SeedVersionAsync(project, FileAssetState.Active, FileVersionLifecycle.Quarantined);
            approvedQuarantine = await SeedVersionAsync(project, FileAssetState.Active, FileVersionLifecycle.Quarantined);
            previouslyAssessedVersion = await SeedVersionAsync(project, FileAssetState.Active, FileVersionLifecycle.Ready, previouslyAssessed: true);
            var approved = await db.FileVersions.AsNoTracking().SingleAsync(row => row.Id == approvedQuarantine);
            db.FileAccessEvents.Add(new FileAccessEvent
            {
                TenantId = actor.TenantId,
                OwnerUserId = actor.Id,
                FileAssetId = approved.FileAssetId,
                FileVersionId = approved.Id,
                ProjectId = project,
                ActorId = actor.Id.ToString("D"),
                Operation = FileOperation.SecurityRelease,
                Purpose = "synthetic recorded approval",
                ReasonCode = "ExternalApprovalVerifiedRescanRequired:1",
                Allowed = true,
                CreatedAt = now
            });
            await db.SaveChangesAsync();
            var security = seed.ServiceProvider.GetRequiredService<ITenantSecurityService>();
            memoryOnlyToken = (await security.CreateTokenAsync(new(actor.TenantId, actor.Id, "Synthetic metadata-only token",
                Scopes: [SecurityScopes.MemoryRead], AllowedProjectIds: [project]), default)).PlainToken;

            async Task<Guid> SeedVersionAsync(string projectId, FileAssetState assetState, FileVersionLifecycle lifecycle, bool previouslyAssessed = false)
            {
                var file = new FileAsset
                {
                    TenantId = actor.TenantId,
                    OwnerUserId = actor.Id,
                    ProjectId = projectId,
                    LogicalFileName = "fixture.txt",
                    NormalizedFileName = "fixture.txt",
                    State = assetState,
                    CreatedByActorId = actor.Id.ToString("D"),
                    CreatedAt = now,
                    UpdatedAt = now,
                    DeletedAt = assetState == FileAssetState.LogicalDeleted ? now : null
                };
                var managedObject = new ManagedObject
                {
                    TenantId = actor.TenantId,
                    OwnerUserId = actor.Id,
                    ProjectId = projectId,
                    State = ManagedObjectState.Ready,
                    StorageId = RandomNumberGenerator.GetHexString(64, lowercase: true),
                    PlaintextLength = 10,
                    ChunkSize = 65536,
                    ChunkCount = 1,
                    KeyId = "test-key",
                    WrappedDek = new byte[32],
                    WrapNonce = new byte[12],
                    WrapTag = new byte[16],
                    PlaintextSha256 = new string('b', 64),
                    StagedUntil = now.AddHours(1),
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.FileAssets.Add(file);
                db.ManagedObjects.Add(managedObject);
                await db.SaveChangesAsync();
                var version = new FileVersion
                {
                    FileAssetId = file.Id,
                    ManagedObjectId = managedObject.Id,
                    VersionNumber = 1,
                    ContentSha256 = managedObject.PlaintextSha256,
                    ContentType = "text/plain",
                    DeduplicationScopeKey = RandomNumberGenerator.GetHexString(64, lowercase: true),
                    Lifecycle = lifecycle,
                    Classification = lifecycle == FileVersionLifecycle.Quarantined ? FileClassification.Quarantined : FileClassification.Restricted,
                    NeedsRescan = !previouslyAssessed,
                    LastScanAt = previouslyAssessed ? now : null,
                    ScannerSetVersion = "fixture-scanner",
                    SecurityPolicyVersion = "fixture-policy",
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.FileVersions.Add(version);
                await db.SaveChangesAsync();
                return version.Id;
            }
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", plainToken);
        var report = new FileSecurityAssessment(true, true, "fixture-scanner", "fixture-policy",
            [new("fixture-pii", SecurityFindingCategory.Pii, SecurityFindingSeverity.Medium, 1m,
                "fixture-scanner", new string('c', 64), "Synthetic PII finding")]);
        foreach (var denied in new[] { forbidden, deletedAsset, deletedVersion })
        {
            using var legacy = await client.PostAsJsonAsync($"/api/files/{denied:D}/security-assessments", report);
            using var current = await client.PostAsJsonAsync($"/api/files/{denied:D}/security-assessments",
                report with { ExpectedClassificationRevision = 1 });
            legacy.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            current.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            foreach (var response in new[] { legacy, current })
            {
                var problem = await response.Content.ReadAsStringAsync();
                problem.Should().Contain("File version is not available.")
                    .And.NotContain(otherProject).And.NotContain(denied.ToString("D"));
            }
        }

        using var verification = factory.Services.CreateScope();
        var readback = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var rejectionIds = new[] { allowed, forbidden, deletedAsset, deletedVersion, quarantineWithoutApproval, previouslyAssessedVersion, approvedQuarantine };
        var versionsBefore = await readback.FileVersions.AsNoTracking().Where(row => rejectionIds.Contains(row.Id)).ToArrayAsync();
        var findingsBefore = await readback.FileSecurityFindings.AsNoTracking().Where(row => rejectionIds.Contains(row.FileVersionId)).ToArrayAsync();
        var eventsBefore = await readback.FileAccessEvents.AsNoTracking().Where(row =>
            row.FileVersionId.HasValue && rejectionIds.Contains(row.FileVersionId.Value)).ToArrayAsync();

        var finding = report.Findings.Single() with { RedactedEvidence = "synthetic-private-assessment-evidence" };
        var collidingFinding = finding with
        {
            ScannerRuleId = $"  {finding.ScannerRuleId}  ",
            EvidenceHash = finding.EvidenceHash.ToUpperInvariant(),
            Severity = SecurityFindingSeverity.High
        };
        var invalidFindings = report with { Findings = null! };
        foreach (var malformed in new[]
        {
            invalidFindings,
            report with { Findings = [null!] },
            report with { ScannerSetVersion = "   " },
            report with { SecurityPolicyVersion = new string('p', 101) },
            report with { Findings = [finding with { ScannerRuleId = "   " }] },
            report with { Findings = [finding with { ScannerVersion = "   " }] },
            report with { Findings = [finding with { EvidenceHash = "synthetic-private-assessment-invalid-hash" }] },
            report with { Findings = [finding with { Category = (SecurityFindingCategory)999 }] },
            report with { Findings = [finding with { Severity = (SecurityFindingSeverity)999 }] },
            report with { Findings = [finding with { RedactedEvidence = null! }] },
            report with { Findings = [finding, collidingFinding] },
            report with { ScannerSetVersion = "synthetic-private-assessment\0scanner" },
            report with { Findings = [finding with { RedactedEvidence = "synthetic-private-assessment\0evidence" }] }
        })
        {
            await AssertProblemAsync(allowed, malformed, HttpStatusCode.BadRequest, "InvalidFileSecurityAssessment");
        }

        await AssertProblemAsync(allowed, invalidFindings with { ExpectedClassificationRevision = 2 },
            HttpStatusCode.Conflict, "FileClassificationConflict");
        await AssertProblemAsync(quarantineWithoutApproval, invalidFindings with { ExpectedClassificationRevision = 1 },
            HttpStatusCode.Conflict, "FileSecurityAssessmentConflict");
        await AssertProblemAsync(previouslyAssessedVersion, report with { Findings = [], ExpectedClassificationRevision = 1 },
            HttpStatusCode.Conflict, "FileSecurityAssessmentConflict");

        await AssertProblemAsync(approvedQuarantine, report with { ExpectedClassificationRevision = 1, CompletedScannerRuleIds = ["   "] },
            HttpStatusCode.BadRequest, "InvalidFileSecurityAssessment");

        await AssertProblemAsync(approvedQuarantine, report with
        {
            ExpectedClassificationRevision = 1,
            ScannerAvailable = false,
            Findings = [null!]
        }, HttpStatusCode.BadRequest, "InvalidFileSecurityAssessment");

        using var scopeDenied = await client.PostAsJsonAsync(AssessmentPath(forbidden), invalidFindings);
        scopeDenied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await scopeDenied.Content.ReadAsStringAsync()).Should().NotContain(forbidden.ToString("D")).And.NotContain(otherProject);
        using var memoryOnly = factory.CreateClient();
        memoryOnly.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memoryOnlyToken);
        using var permissionDenied = await memoryOnly.PostAsJsonAsync(AssessmentPath(allowed), invalidFindings);
        permissionDenied.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await readback.FileVersions.AsNoTracking().Where(row => rejectionIds.Contains(row.Id)).ToArrayAsync()).Should().BeEquivalentTo(versionsBefore);
        (await readback.FileSecurityFindings.AsNoTracking().Where(row => rejectionIds.Contains(row.FileVersionId)).ToArrayAsync()).Should().BeEquivalentTo(findingsBefore);
        (await readback.FileAccessEvents.AsNoTracking().Where(row =>
            row.FileVersionId.HasValue && rejectionIds.Contains(row.FileVersionId.Value)).ToArrayAsync()).Should().BeEquivalentTo(eventsBefore);
        (await readback.FileSearchProjections.AnyAsync(row => rejectionIds.Contains(row.FileVersionId))).Should().BeFalse();

        using var incompleteApproved = await client.PostAsJsonAsync(AssessmentPath(approvedQuarantine),
            report with { ExpectedClassificationRevision = 1, ScannerAvailable = false });
        incompleteApproved.StatusCode.Should().Be(HttpStatusCode.OK);
        var incompletePayload = await incompleteApproved.Content.ReadFromJsonAsync<JsonElement>();
        incompletePayload.GetProperty("classificationRevision").GetInt64().Should().Be(1);
        incompletePayload.GetProperty("needsRescan").GetBoolean().Should().BeTrue();
        var approvedVersion = await readback.FileVersions.AsNoTracking().SingleAsync(row => row.Id == approvedQuarantine);
        approvedVersion.Should().BeEquivalentTo(versionsBefore.Single(row => row.Id == approvedQuarantine));
        (await readback.FileSecurityFindings.AnyAsync(row => row.FileVersionId == approvedQuarantine)).Should().BeFalse();
        var approvedEvents = await readback.FileAccessEvents.AsNoTracking().Where(row => row.FileVersionId == approvedQuarantine).ToArrayAsync();
        approvedEvents.Should().HaveCount(2).And.ContainSingle(row => row.Operation == FileOperation.SecurityRescan &&
            row.Purpose == "quarantine-rescan" && !row.Allowed && row.ReasonCode == "CurrentCompleteScanRequired");

        var original = report.Findings.Single();
        var equivalent = original with
        {
            ScannerRuleId = $"  {original.ScannerRuleId}  ",
            EvidenceHash = original.EvidenceHash.ToUpperInvariant()
        };
        using var first = await client.PostAsJsonAsync(AssessmentPath(allowed), report with { Findings = [original, equivalent] });
        using var repeated = await client.PostAsJsonAsync($"/api/files/{allowed:D}/security-assessments", report);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        repeated.StatusCode.Should().Be(HttpStatusCode.OK);
        using var unavailable = await client.PostAsJsonAsync($"/api/files/{scannerUnavailable:D}/security-assessments",
            report with { ScannerAvailable = false });
        var parserHint = new FileSecurityFindingDraft("parser-unsupported", SecurityFindingCategory.Pii,
            SecurityFindingSeverity.Medium, 1m, "fixture-scanner",
            Convert.ToHexString(SHA256.HashData("parser-unsupported"u8)), "synthetic client-provided finding");
        using var unsupported = await client.PostAsJsonAsync(AssessmentPath(parserUnsupported),
            report with { ParserSupported = false, Findings = [original, parserHint] });
        unavailable.StatusCode.Should().Be(HttpStatusCode.OK);
        unsupported.StatusCode.Should().Be(HttpStatusCode.OK);

        var stale = new[] { forbidden, deletedAsset, deletedVersion };
        var versions = await readback.FileVersions.AsNoTracking().Where(version => stale.Contains(version.Id)).ToArrayAsync();
        versions.Should().HaveCount(3).And.OnlyContain(version => version.ClassificationRevision == 1 &&
            version.Classification == FileClassification.Restricted && version.LastScanAt == null &&
            version.NeedsRescan && !version.SearchProjectionAllowed && !version.EmbeddingAllowed);
        versions.Single(version => version.Id == deletedVersion).Lifecycle.Should().Be(FileVersionLifecycle.LogicalDeleted);
        (await readback.FileSecurityFindings.AnyAsync(finding => stale.Contains(finding.FileVersionId))).Should().BeFalse();
        (await readback.FileSearchProjections.AnyAsync(projection => stale.Contains(projection.FileVersionId))).Should().BeFalse();
        (await readback.FileAccessEvents.AnyAsync(entry => entry.FileVersionId.HasValue && stale.Contains(entry.FileVersionId.Value))).Should().BeFalse();

        var accepted = await readback.FileVersions.AsNoTracking().SingleAsync(version => version.Id == allowed);
        accepted.Classification.Should().Be(FileClassification.Sensitive);
        accepted.ClassificationRevision.Should().Be(3);
        (await readback.FileSecurityFindings.CountAsync(finding => finding.FileVersionId == allowed)).Should().Be(1);

        var assessed = new[] { allowed, scannerUnavailable, parserUnsupported };
        var history = await readback.FileAccessEvents.AsNoTracking()
            .Where(entry => entry.FileVersionId.HasValue && assessed.Contains(entry.FileVersionId.Value))
            .ToArrayAsync();
        history.Should().HaveCount(4).And.OnlyContain(entry => entry.ActorId == actorId.ToString("D") &&
            entry.ProjectId == project && entry.Operation == FileOperation.SecurityRescan &&
            entry.Allowed && entry.Purpose == "security-assessment");
        history.Where(entry => entry.FileVersionId == allowed).Select(entry => entry.ReasonCode)
            .Should().Equal("SecurityAssessmentApplied", "SecurityAssessmentApplied");
        history.Single(entry => entry.FileVersionId == scannerUnavailable).ReasonCode.Should().Be("AssessmentScannerUnavailable");
        history.Single(entry => entry.FileVersionId == parserUnsupported).ReasonCode.Should().Be("AssessmentParserUnsupported");
        var parserFinding = await readback.FileSecurityFindings.AsNoTracking().SingleAsync(row =>
            row.FileVersionId == parserUnsupported && row.ScannerRuleId == "parser-unsupported");
        parserFinding.Category.Should().Be(SecurityFindingCategory.ScanFailure);
        parserFinding.Severity.Should().Be(SecurityFindingSeverity.High);
        var incomplete = new[] { scannerUnavailable, parserUnsupported };
        var incompleteVersions = await readback.FileVersions.AsNoTracking()
            .Where(version => incomplete.Contains(version.Id)).ToArrayAsync();
        incompleteVersions.Should().HaveCount(2).And.OnlyContain(version => version.NeedsRescan &&
            !version.SearchProjectionAllowed && !version.EmbeddingAllowed);

        async Task AssertProblemAsync(Guid versionId, FileSecurityAssessment body, HttpStatusCode status, string expectedCode)
        {
            using var response = await client.PostAsJsonAsync(AssessmentPath(versionId), body);
            response.StatusCode.Should().Be(status);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("code").GetString().Should().Be(expectedCode);
            problem.GetRawText().Should().NotContain(versionId.ToString("D")).And.NotContain("synthetic-private-assessment");
        }
    }

    private static string AssessmentPath(Guid versionId) => $"/api/files/{versionId:D}/security-assessments";
}
