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
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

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
        Guid parserUnsupportedWithoutFindings;
        Guid parserUnsupportedWithCriticalFinding;
        Guid forbidden;
        Guid deletedAsset;
        Guid deletedVersion;
        Guid actorId;
        Guid quarantineWithoutApproval;
        Guid quarantineWithoutScanTimestamp;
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
            allowed = await SeedVersionAsync(db, actor, now, project, FileAssetState.Active, FileVersionLifecycle.IntegrityVerified);
            scannerUnavailable = await SeedVersionAsync(db, actor, now, project, FileAssetState.Active, FileVersionLifecycle.IntegrityVerified);
            parserUnsupported = await SeedVersionAsync(db, actor, now, project, FileAssetState.Active, FileVersionLifecycle.IntegrityVerified);
            parserUnsupportedWithoutFindings = await SeedVersionAsync(db, actor, now, project, FileAssetState.Active, FileVersionLifecycle.IntegrityVerified);
            parserUnsupportedWithCriticalFinding = await SeedVersionAsync(db, actor, now, project, FileAssetState.Active, FileVersionLifecycle.IntegrityVerified);
            forbidden = await SeedVersionAsync(db, actor, now, otherProject, FileAssetState.Active, FileVersionLifecycle.IntegrityVerified);
            deletedAsset = await SeedVersionAsync(db, actor, now, project, FileAssetState.LogicalDeleted, FileVersionLifecycle.IntegrityVerified);
            deletedVersion = await SeedVersionAsync(db, actor, now, project, FileAssetState.Active, FileVersionLifecycle.LogicalDeleted);

            quarantineWithoutApproval = await SeedVersionAsync(db, actor, now, project, FileAssetState.Active, FileVersionLifecycle.Quarantined);
            quarantineWithoutScanTimestamp = await SeedVersionAsync(db, actor, now, project, FileAssetState.Active,
                FileVersionLifecycle.Quarantined, needsRescan: false);
            approvedQuarantine = await SeedVersionAsync(db, actor, now, project, FileAssetState.Active, FileVersionLifecycle.Quarantined);
            previouslyAssessedVersion = await SeedVersionAsync(db, actor, now, project, FileAssetState.Active, FileVersionLifecycle.Ready, previouslyAssessed: true);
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
        Guid[] rejectionIds = [allowed, forbidden, deletedAsset, deletedVersion, quarantineWithoutApproval,
            quarantineWithoutScanTimestamp, previouslyAssessedVersion, approvedQuarantine];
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
            report with { Findings = Enumerable.Repeat(finding, 257).ToArray() },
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
        await AssertProblemAsync(quarantineWithoutScanTimestamp, report with { Findings = [], ExpectedClassificationRevision = 1 },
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

        await AssertProblemAsync(approvedQuarantine, report with
        {
            ExpectedClassificationRevision = 1,
            CompletedScannerRuleIds = Enumerable.Repeat(finding.ScannerRuleId, 1025).ToArray()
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
        using var first = await client.PostAsJsonAsync(AssessmentPath(allowed), report with
        {
            Findings = [original, .. Enumerable.Repeat(equivalent, 255)],
            CompletedScannerRuleIds = Enumerable.Repeat(original.ScannerRuleId, 1024).ToArray()
        });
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

        var cleanReport = report with { Findings = [], ExpectedClassificationRevision = 2 };
        var critical = original with
        {
            ScannerRuleId = "synthetic-critical-rule",
            Category = SecurityFindingCategory.Malware,
            Severity = SecurityFindingSeverity.Critical,
            RedactedEvidence = "Synthetic critical finding"
        };
        using var criticalWithoutParser = await client.PostAsJsonAsync(AssessmentPath(parserUnsupportedWithCriticalFinding),
            report with { ParserSupported = false, Findings = [critical], ExpectedClassificationRevision = 1 });
        criticalWithoutParser.StatusCode.Should().Be(HttpStatusCode.OK);
        var quarantined = await readback.FileVersions.AsNoTracking()
            .SingleAsync(version => version.Id == parserUnsupportedWithCriticalFinding);
        quarantined.Classification.Should().Be(FileClassification.Quarantined);
        quarantined.Lifecycle.Should().Be(FileVersionLifecycle.Quarantined);
        quarantined.ClassificationRevision.Should().Be(2);
        quarantined.NeedsRescan.Should().BeTrue();
        quarantined.SearchProjectionAllowed.Should().BeFalse();
        quarantined.EmbeddingAllowed.Should().BeFalse();
        await AssertProblemAsync(parserUnsupportedWithCriticalFinding, cleanReport,
            HttpStatusCode.Conflict, "FileSecurityAssessmentConflict");
        (await readback.FileSecurityFindings.AsNoTracking()
            .Where(row => row.FileVersionId == parserUnsupportedWithCriticalFinding).ToArrayAsync())
            .Should().HaveCount(2).And.ContainSingle(row => row.ScannerRuleId == critical.ScannerRuleId &&
                row.Severity == SecurityFindingSeverity.Critical && row.Disposition == SecurityFindingDisposition.Confirmed);

        await AssertProblemAsync(scannerUnavailable, cleanReport with { ExpectedClassificationRevision = null },
            HttpStatusCode.Conflict, "FileClassificationConflict");
        await AssertProblemAsync(parserUnsupported, cleanReport,
            HttpStatusCode.Conflict, "FileSecurityAssessmentConflict");
        var unresolvedParserFinding = await readback.FileSecurityFindings.AsNoTracking()
            .SingleAsync(row => row.Id == parserFinding.Id);
        unresolvedParserFinding.Disposition.Should().Be(SecurityFindingDisposition.Confirmed);

        using var scannerFirst = await client.PostAsJsonAsync(AssessmentPath(scannerUnavailable), cleanReport);
        scannerFirst.StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertProblemAsync(scannerUnavailable, cleanReport,
            HttpStatusCode.Conflict, "FileClassificationConflict");

        using var parserIncomplete = await client.PostAsJsonAsync(AssessmentPath(parserUnsupportedWithoutFindings),
            cleanReport with { ExpectedClassificationRevision = 1, ParserSupported = false });
        parserIncomplete.StatusCode.Should().Be(HttpStatusCode.OK);
        var attempts = await Task.WhenAll(
            client.PostAsJsonAsync(AssessmentPath(parserUnsupportedWithoutFindings), cleanReport),
            client.PostAsJsonAsync(AssessmentPath(parserUnsupportedWithoutFindings), cleanReport));
        using var firstParserAttempt = attempts[0];
        using var secondParserAttempt = attempts[1];
        attempts.Select(attempt => attempt.StatusCode).Should().BeEquivalentTo(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });

        var recoveredIds = new[] { scannerUnavailable, parserUnsupportedWithoutFindings };
        var recoveredVersions = await readback.FileVersions.AsNoTracking().Where(version => recoveredIds.Contains(version.Id)).ToArrayAsync();
        recoveredVersions.Should().HaveCount(2).And.OnlyContain(version => version.Classification == FileClassification.Normal &&
            version.ClassificationRevision == 3 && version.Lifecycle == FileVersionLifecycle.Ready && !version.NeedsRescan &&
            version.SearchProjectionAllowed && version.EmbeddingAllowed);
        var recoveredFindings = await readback.FileSecurityFindings.AsNoTracking()
            .Where(row => recoveredIds.Contains(row.FileVersionId)).ToArrayAsync();
        recoveredFindings.Should().HaveCount(2).And.OnlyContain(row => row.Disposition == SecurityFindingDisposition.Resolved);
        (await readback.FileAccessEvents.CountAsync(row => row.FileVersionId.HasValue && recoveredIds.Contains(row.FileVersionId.Value) &&
            row.Purpose == ManagedFileAssessmentEventCodes.Purpose && row.ReasonCode == ManagedFileAssessmentEventCodes.Applied))
            .Should().Be(2);

        async Task AssertProblemAsync(Guid versionId, FileSecurityAssessment body, HttpStatusCode status, string expectedCode)
        {
            using var response = await client.PostAsJsonAsync(AssessmentPath(versionId), body);
            response.StatusCode.Should().Be(status);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("code").GetString().Should().Be(expectedCode);
            problem.GetRawText().Should().NotContain(versionId.ToString("D")).And.NotContain("synthetic-private-assessment");
        }
    }

    [DockerRequiredFact]
    public async Task Approved_quarantine_rescan_requires_current_policy_and_complete_rule_coverage()
    {
        const string oldScanner = "fixture-scanner";
        const string oldPolicy = "fixture-policy";
        const string activeScanner = "active-fixture-scanner";
        const string activePolicy = "active-fixture-policy";
        const string oldRule = "synthetic-prior-rule";
        const string approval = "synthetic-quarantine-approval";
        const long initialRevision = 1;
        const long approvedRevision = initialRevision + 1;
        var project = $"quarantine-policy-{Guid.NewGuid():N}";
        var fixture = environment.GetFactory();
        await using var seed = fixture.Services.CreateAsyncScope();
        var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
        var token = await seed.ServiceProvider.GetRequiredService<ITenantSecurityService>().CreateTokenAsync(
            new(owner.TenantId, owner.Id, "Synthetic quarantine policy test",
                Scopes: [SecurityScopes.SecurityManage], AllowedProjectIds: [project]), default);
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var id = await SeedVersionAsync(db, owner, now, project, FileAssetState.Active,
            FileVersionLifecycle.Quarantined, previouslyAssessed: true);
        db.FileSecurityFindings.Add(new FileSecurityFinding
        {
            FileVersionId = id,
            ScannerRuleId = oldRule,
            Category = SecurityFindingCategory.PolicyViolation,
            Severity = SecurityFindingSeverity.High,
            Confidence = 1m,
            ScannerVersion = oldScanner,
            DetectedAt = now,
            Disposition = SecurityFindingDisposition.Confirmed,
            EvidenceHash = new string('e', 64),
            RedactedEvidence = "Synthetic historical policy finding"
        });
        await db.SaveChangesAsync();

        using var enabled = fixture.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.PostConfigure<ManagedFileScanPolicyOptions>(options =>
            {
                options.Enabled = true;
                options.ScannerSetVersion = activeScanner;
                options.SecurityPolicyVersion = activePolicy;
                options.BatchSize = 10;
            });
            services.RemoveAll<IHighAssuranceApprovalVerifier>();
            services.AddSingleton<IHighAssuranceApprovalVerifier>(new FixtureQuarantineApproval(
                owner.Id.ToString("D"), approval, $"quarantine-release:{id:D}:1"));
        }));
        using var client = enabled.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        using var release = await client.PostAsJsonAsync($"/api/files/{id:D}/quarantine-release", new
        {
            reason = "Synthetic policy refresh review",
            externalApprovalReference = approval,
            expectedClassificationRevision = initialRevision
        });
        release.StatusCode.Should().Be(HttpStatusCode.OK);
        (await release.Content.ReadFromJsonAsync<QuarantineReleaseResult>()).Should()
            .Be(new QuarantineReleaseResult(true, false, approvedRevision, FileVersionLifecycle.Quarantined));

        var current = new FileSecurityAssessment(true, true, activeScanner, activePolicy, [],
            ExpectedClassificationRevision: approvedRevision, CompletedScannerRuleIds: [oldRule]);
        using var staleRevision = await client.PostAsJsonAsync(AssessmentPath(id),
            current with { ExpectedClassificationRevision = initialRevision });
        staleRevision.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var conflict = await staleRevision.Content.ReadFromJsonAsync<JsonElement>();
        conflict.GetProperty("code").GetString().Should().Be("FileClassificationConflict");

        await AssertHeldAsync(current with { ScannerSetVersion = oldScanner, SecurityPolicyVersion = oldPolicy });
        await AssertHeldAsync(current with { CompletedScannerRuleIds = ["synthetic-unrelated-rule"] });

        using var success = await client.PostAsJsonAsync(AssessmentPath(id), current);
        success.StatusCode.Should().Be(HttpStatusCode.OK);
        var accepted = await db.FileVersions.AsNoTracking().SingleAsync(row => row.Id == id);
        accepted.Lifecycle.Should().Be(FileVersionLifecycle.Ready);
        accepted.Classification.Should().Be(FileClassification.Normal);
        accepted.ClassificationRevision.Should().Be(approvedRevision + 1);
        accepted.NeedsRescan.Should().BeFalse();
        accepted.ScannerSetVersion.Should().Be(activeScanner);
        accepted.SecurityPolicyVersion.Should().Be(activePolicy);
        (await db.FileSecurityFindings.AsNoTracking().SingleAsync(row => row.FileVersionId == id))
            .Disposition.Should().Be(SecurityFindingDisposition.Resolved);

        var events = await db.FileAccessEvents.AsNoTracking().Where(row => row.FileVersionId == id).ToArrayAsync();
        events.Should().HaveCount(4);
        events.Should().ContainSingle(row => row.Operation == FileOperation.SecurityRelease && row.Allowed &&
            row.ReasonCode == "ExternalApprovalVerifiedRescanRequired:2");
        events.Should().ContainSingle(row => row.Operation == FileOperation.SecurityRescan && !row.Allowed &&
            row.ReasonCode == "CurrentCompleteScanRequired");
        events.Should().ContainSingle(row => row.Operation == FileOperation.SecurityRescan && !row.Allowed &&
            row.ReasonCode == "ScannerRuleCoverageRequired");
        events.Should().ContainSingle(row => row.Operation == FileOperation.SecurityRescan && row.Allowed &&
            row.ReasonCode == "QuarantineClearedAfterVerifiedRescan");

        async Task AssertHeldAsync(FileSecurityAssessment report)
        {
            using var response = await client.PostAsJsonAsync(AssessmentPath(id), report);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var held = await db.FileVersions.AsNoTracking().SingleAsync(row => row.Id == id);
            held.Lifecycle.Should().Be(FileVersionLifecycle.Quarantined);
            held.Classification.Should().Be(FileClassification.Quarantined);
            held.ClassificationRevision.Should().Be(approvedRevision);
            held.NeedsRescan.Should().BeTrue();
            held.LastScanAt.Should().Be(now);
            held.ScannerSetVersion.Should().Be(oldScanner);
            held.SecurityPolicyVersion.Should().Be(oldPolicy);
            (await db.FileSecurityFindings.AsNoTracking().SingleAsync(row => row.FileVersionId == id))
                .Disposition.Should().Be(SecurityFindingDisposition.Confirmed);
        }
    }

    private sealed class FixtureQuarantineApproval(string actor, string reference, string expectedPurpose)
        : IHighAssuranceApprovalVerifier
    {
        public Task<bool> VerifyAsync(string callerActorId, string approvalReference, string purpose, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(callerActorId == actor && approvalReference == reference && purpose == expectedPurpose);
        }
    }

    [DockerRequiredFact]
    public async Task Isolated_scan_intake_binds_the_sender_and_rechecks_the_resource_before_applying_a_report()
    {
        var factory = environment.GetFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
        var project = $"scan-intake-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var scannerUnavailable = await SeedTargetAsync(FileVersionLifecycle.IntegrityVerified);
        var parserUnsupported = await SeedTargetAsync(FileVersionLifecycle.IntegrityVerified);
        var approvedSynthetic = await SeedTargetAsync(FileVersionLifecycle.IntegrityVerified);
        var drifted = await SeedTargetAsync(FileVersionLifecycle.IntegrityVerified);
        var policyDrift = await SeedTargetAsync(FileVersionLifecycle.IntegrityVerified);
        var contested = await SeedTargetAsync(FileVersionLifecycle.IntegrityVerified);
        var quarantine = await SeedTargetAsync(FileVersionLifecycle.Quarantined);
        var actor = new ContextHubRequestActor(owner.TenantId, owner.Id, "isolated-scanner", owner.Role,
            [SecurityScopes.SecurityManage, SecurityScopes.MemoryRead], [project], true, IsServiceActor: true,
            AuthenticationSessionId: "synthetic-isolated-scanner");
        var policy = new ManagedFileScanPolicyOptions
        {
            Enabled = true,
            ScannerSetVersion = "fixture-scanner",
            SecurityPolicyVersion = "fixture-policy"
        };
        var sender = CreateSender(services);
        var ct = CancellationToken.None;
        var callbacks = 0;
        foreach (var rejected in new[]
        {
            scannerUnavailable with { TenantId = Guid.NewGuid() },
            scannerUnavailable with { OwnerUserId = Guid.NewGuid() },
            scannerUnavailable with { ProjectId = project + "-other" },
            scannerUnavailable with { FileId = Guid.NewGuid() },
            scannerUnavailable with { FileVersionId = Guid.NewGuid() }
        })
        {
            var submit = () => sender.SubmitIsolatedScanAsync(rejected, UnavailableAsync, ct);
            await submit.Should().ThrowAsync<UnauthorizedAccessException>();
        }
        var stale = () => sender.SubmitIsolatedScanAsync(
            scannerUnavailable with { ClassificationRevision = 2 }, UnavailableAsync, ct);
        await stale.Should().ThrowAsync<FileClassificationConflictException>();
        var quarantined = () => sender.SubmitIsolatedScanAsync(quarantine, UnavailableAsync, ct);
        await quarantined.Should().ThrowAsync<FileSecurityAssessmentConflictException>();
        policy.Enabled = false;
        var disabled = () => sender.SubmitIsolatedScanAsync(scannerUnavailable, UnavailableAsync, ct);
        await disabled.Should().ThrowAsync<FileSecurityAssessmentConflictException>();
        policy.Enabled = true;
        callbacks.Should().Be(0);

        var wrongReport = () => sender.SubmitIsolatedScanAsync(scannerUnavailable,
            (input, _) => Task.FromResult(FailedReport(input) with { ExpectedClassificationRevision = null }), ct);
        await wrongReport.Should().ThrowAsync<FileClassificationConflictException>();
        var invalidAfterDispatch = () => sender.SubmitIsolatedScanAsync(drifted, async (input, token) =>
        {
            using var other = factory.Services.CreateScope();
            var writer = other.ServiceProvider.GetRequiredService<MemoryDbContext>();
            (await writer.FileVersions.Where(version => version.Id == input.Target.FileVersionId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(version => version.ClassificationRevision, 2), token)).Should().Be(1);
            return FailedReport(input);
        }, ct);
        await invalidAfterDispatch.Should().ThrowAsync<FileClassificationConflictException>();
        (await db.FileSecurityFindings.AnyAsync(row => row.FileVersionId == drifted.FileVersionId, ct)).Should().BeFalse();
        (await db.FileAccessEvents.AnyAsync(row => row.FileVersionId == drifted.FileVersionId, ct)).Should().BeFalse();
        var outdatedPolicy = () => sender.SubmitIsolatedScanAsync(policyDrift, (input, _) =>
        {
            policy.SecurityPolicyVersion = "replacement-policy";
            return Task.FromResult(FailedReport(input));
        }, ct);
        try
        {
            await outdatedPolicy.Should().ThrowAsync<FileSecurityAssessmentConflictException>();
            (await db.FileAccessEvents.AnyAsync(row => row.FileVersionId == policyDrift.FileVersionId, ct)).Should().BeFalse();
        }
        finally
        {
            policy.SecurityPolicyVersion = "fixture-policy";
        }

        (await sender.SubmitIsolatedScanAsync(scannerUnavailable, UnavailableAsync, ct)).Lifecycle.Should().Be(FileVersionLifecycle.NeedsRescan);
        (await sender.SubmitIsolatedScanAsync(parserUnsupported,
            (input, _) => Task.FromResult(FailedReport(input) with { ScannerAvailable = true, ParserSupported = false }), ct))
            .Lifecycle.Should().Be(FileVersionLifecycle.NeedsRescan);
        (await sender.SubmitIsolatedScanAsync(approvedSynthetic,
            (input, _) => Task.FromResult(FailedReport(input) with { ScannerAvailable = true }), ct))
            .Lifecycle.Should().Be(FileVersionLifecycle.Ready);
        callbacks.Should().Be(1);

        using var peerScope = factory.Services.CreateScope();
        var peer = CreateSender(peerScope.ServiceProvider);
        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var entered = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrent = await Task.WhenAll(AttemptAsync(sender), AttemptAsync(peer));
        concurrent.Should().BeEquivalentTo(new[] { true, false });
        (await db.FileAccessEvents.CountAsync(row => row.FileVersionId == contested.FileVersionId, ct)).Should().Be(1);

        async Task<ManagedFileScanTarget> SeedTargetAsync(FileVersionLifecycle lifecycle)
        {
            var versionId = await SeedVersionAsync(db, owner, now, project, FileAssetState.Active, lifecycle);
            var fileId = await db.FileVersions.AsNoTracking().Where(row => row.Id == versionId).Select(row => row.FileAssetId).SingleAsync();
            return new(owner.TenantId, owner.Id, project, fileId, versionId, 1);
        }

        ManagedFileService CreateSender(IServiceProvider serviceProvider)
        {
            var accessor = serviceProvider.GetRequiredService<IRequestActorAccessor>();
            accessor.Current = actor;
            return new(serviceProvider.GetRequiredService<MemoryDbContext>(), accessor, serviceProvider.GetRequiredService<IClock>(),
                serviceProvider.GetRequiredService<IPlatformFoundationStore>(), new DenyHighAssuranceApprovalVerifier(), Options.Create(policy));
        }

        Task<FileSecurityAssessment> UnavailableAsync(ManagedFileScanInput input, CancellationToken _)
        {
            callbacks++;
            input.Target.Should().Be(scannerUnavailable);
            return Task.FromResult(FailedReport(input));
        }

        static FileSecurityAssessment FailedReport(ManagedFileScanInput input) =>
            new(false, true, input.ScannerSetVersion, input.SecurityPolicyVersion, [], input.Target.ClassificationRevision);

        async Task<bool> AttemptAsync(ManagedFileService service)
        {
            try
            {
                await service.SubmitIsolatedScanAsync(contested, async (input, token) =>
                {
                    if (Interlocked.Increment(ref entered) == 2) ready.TrySetResult();
                    await ready.Task.WaitAsync(token);
                    return FailedReport(input);
                }, bounded.Token);
                return true;
            }
            catch (FileClassificationConflictException)
            {
                return false;
            }
        }
    }

    private static async Task<Guid> SeedVersionAsync(MemoryDbContext db, TenantUser actor, DateTimeOffset now,
        string projectId, FileAssetState assetState, FileVersionLifecycle lifecycle, bool previouslyAssessed = false, bool? needsRescan = null)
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
            NeedsRescan = needsRescan ?? !previouslyAssessed,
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

    private static string AssessmentPath(Guid versionId) => $"/api/files/{versionId:D}/security-assessments";
}
