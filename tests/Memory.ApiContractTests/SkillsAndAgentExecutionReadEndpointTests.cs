using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class SkillsAndAgentExecutionReadEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Skill_binding_write_checks_project_scope_before_changing_skill_or_binding()
    {
        var fixture = Guid.NewGuid().ToString("N");
        var project = $"Allowed-Skill-{fixture}";
        var otherProject = $"Other-Skill-{fixture}";
        var factory = environment.GetFactory();
        await using var setup = factory.Services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var security = setup.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var admin = await db.TenantUsers.SingleAsync(user => user.Username == "contract-test-admin");
        var owner = new TenantUser
        {
            TenantId = admin.TenantId,
            Username = $"binding-owner-{fixture}",
            DisplayName = "Synthetic Skill binding owner",
            Email = $"{fixture}@example.test",
            PasswordHash = "synthetic-only",
            Status = TenantUserStatus.Active,
            Role = TenantUserRole.Member
        };
        var skill = new Skill
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            StableKey = $"scope-{fixture}",
            Name = "Synthetic binding authority",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.TenantUsers.Add(owner);
        await db.SaveChangesAsync();
        skill.OwnerUserId = owner.Id;
        db.Skills.Add(skill);
        await db.SaveChangesAsync();

        var wideToken = await security.CreateTokenAsync(new(owner.TenantId, owner.Id, "Synthetic unrestricted binding token",
            Scopes: [SecurityScopes.SkillsBind]), default);
        var limitedToken = await security.CreateTokenAsync(new(owner.TenantId, owner.Id, "Synthetic project binding token",
            Scopes: [SecurityScopes.SkillsBind], AllowedProjectIds: [project]), default);
        using var wide = factory.CreateClient();
        wide.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wideToken.PlainToken);
        using var limited = factory.CreateClient();
        limited.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", limitedToken.PlainToken);

        var path = $"/api/skills/{skill.Id:D}/bindings";
        var existing = await PutAsync(wide, SkillBindingScope.Project, otherProject);
        await PutAsync(wide, SkillBindingScope.Tenant, null);
        var allowed = await PutAsync(limited, SkillBindingScope.Project, project);
        var allowedUpdate = await PutAsync(limited, SkillBindingScope.Project, $" {project.ToLowerInvariant()} ", allowed.Revision);
        allowedUpdate.Id.Should().Be(allowed.Id);
        allowedUpdate.ScopeValue.Should().Be(project);
        allowedUpdate.Revision.Should().Be(allowed.Revision + 1);

        db.ChangeTracker.Clear();
        var metadataVersion = await db.Skills.Where(row => row.Id == skill.Id).Select(row => row.MetadataVersion).SingleAsync();
        var bindingIds = await db.SkillBindings.Where(row => row.SkillId == skill.Id)
            .Select(row => row.Id).ToArrayAsync();
        var aggregateIds = bindingIds.Append(skill.Id).Select(id => id.ToString()).ToArray();
        var outboxCount = await db.AuthorityOutboxEvents.CountAsync(row => aggregateIds.Contains(row.AggregateId));
        var deniedScopes = new (SkillBindingScope Scope, string? Value, long? Revision)[]
        {
            (SkillBindingScope.Project, $"New-Skill-{fixture}", null),
            (SkillBindingScope.Project, otherProject, existing.Revision),
            (SkillBindingScope.Tenant, null, null),
            (SkillBindingScope.Repository, "fixture-repository", null),
            (SkillBindingScope.AgentType, "fixture-agent", null),
            (SkillBindingScope.Execution, fixture, null)
        };
        foreach (var (scope, value, revision) in deniedScopes)
        {
            using var response = await limited.PutAsJsonAsync(path, NewRequest(scope, value, revision));
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"the token cannot write {scope} binding {value}");
        }

        (await db.SkillBindings.CountAsync(row => row.SkillId == skill.Id)).Should().Be(3);
        var unchanged = await db.SkillBindings.SingleAsync(row => row.Id == existing.Id);
        unchanged.Revision.Should().Be(existing.Revision);
        unchanged.Mode.Should().Be(SkillBindingMode.Required);
        (await db.Skills.Where(row => row.Id == skill.Id).Select(row => row.MetadataVersion).SingleAsync()).Should().Be(metadataVersion);
        (await db.AuthorityOutboxEvents.CountAsync(row => aggregateIds.Contains(row.AggregateId))).Should().Be(outboxCount);

        SkillBindingUpsertRequest NewRequest(SkillBindingScope scope, string? value, long? revision)
            => new(skill.Id, scope, value ?? string.Empty, SkillBindingMode.Required, "*", revision, Guid.NewGuid().ToString("N"));

        async Task<SkillBindingResult> PutAsync(HttpClient client, SkillBindingScope scope, string? value, long? revision = null)
        {
            using var response = await client.PutAsJsonAsync(path, NewRequest(scope, value, revision));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<SkillBindingResult>())!;
        }
    }

    [DockerRequiredFact]
    public async Task Skill_canonical_tags_list_is_bounded_and_scoped_to_current_project_and_owner()
    {
        var fixture = Guid.NewGuid();
        var project = $"Canonical-Skills-{fixture:N}";
        var otherProject = $"Other-Skills-{fixture:N}";
        var skill = new Skill { StableKey = $"canonical-{fixture:N}"[..30], Name = "Synthetic canonical tags" };
        var now = DateTimeOffset.UtcNow;
        var factory = environment.GetFactory();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var user = await db.TenantUsers.SingleAsync(candidate => candidate.Username == "contract-test-admin");
            skill.TenantId = user.TenantId;
            skill.OwnerUserId = user.Id;
            skill.CreatedAt = skill.UpdatedAt = now;
            db.Skills.Add(skill);
            var seeds = new[]
            {
                (Definition: CreateTag("Alpha", project), Status: "Active"),
                (Definition: CreateTag("Bravo", project), Status: "Active"),
                (Definition: CreateTag("HiddenInactive", project), Status: "Removed"),
                (Definition: CreateTag("HiddenForeign", otherProject), Status: "Active")
            };
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                db.CanonicalTagDefinitions.AddRange(seeds.Select(seed => seed.Definition));
                await db.SaveChangesAsync();
                db.CanonicalTagBindings.AddRange(seeds.Select(seed => new CanonicalTagBinding
                {
                    TenantId = user.TenantId,
                    OwnerUserId = user.Id,
                    DefinitionId = seed.Definition.Id,
                    ProjectId = project,
                    ResourceType = "Skill",
                    ResourceId = skill.Id.ToString("D"),
                    Status = seed.Status,
                    EvidenceRef = "synthetic-private-evidence",
                    CreatedAt = now
                }));
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }

            var actors = scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>();
            var service = scope.ServiceProvider.GetRequiredService<ISkillService>();
            var permitted = new ContextHubRequestActor(user.TenantId, user.Id, user.Username, TenantUserRole.Member,
                [SecurityScopes.SkillsRead], [project], true);
            actors.Current = permitted with { UserId = Guid.NewGuid() };
            (await service.ListCanonicalTagBindingsAsync(skill.Id, project, 0, 10, default)).Should().BeNull();
            actors.Current = permitted with { AllowedProjectIds = [otherProject] };
            Func<Task> forbidden = () => service.ListCanonicalTagBindingsAsync(skill.Id, project, 0, 10, default);
            await forbidden.Should().ThrowAsync<UnauthorizedAccessException>();

            CanonicalTagDefinition CreateTag(string name, string definitionProject)
                => new()
                {
                    TenantId = user.TenantId,
                    OwnerUserId = user.Id,
                    ProjectId = definitionProject,
                    CanonicalName = name,
                    NormalizedName = name.ToLowerInvariant(),
                    CreatedAt = now,
                    UpdatedAt = now
                };
        }

        using var client = factory.CreateClient();
        var path = $"/api/skills/{skill.Id:D}/canonical-tags";
        var query = $"projectId={Uri.EscapeDataString(project.ToLowerInvariant())}&limit=1";
        using var firstResponse = await client.GetAsync($"{path}?{query}");
        firstResponse.EnsureSuccessStatusCode();
        firstResponse.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await firstResponse.Content.ReadAsStringAsync()).Should().NotContain("synthetic-private-evidence");
        var first = (await firstResponse.Content.ReadFromJsonAsync<SkillCanonicalTagBindingsResult>())!;
        first.SkillId.Should().Be(skill.Id);
        first.HasMore.Should().BeTrue();
        first.Items.Should().ContainSingle(item => item.Name == "Alpha" && item.TagRevision == 1);

        var second = (await client.GetFromJsonAsync<SkillCanonicalTagBindingsResult>($"{path}?{query}&offset=1"))!;
        second.Offset.Should().Be(1);
        second.HasMore.Should().BeFalse();
        second.Items.Should().ContainSingle(item => item.Name == "Bravo");

        using var missing = await client.GetAsync($"/api/skills/{Guid.NewGuid():D}/canonical-tags?{query}");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var noProject = await client.GetAsync(path);
        noProject.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var excessive = await client.GetAsync($"{path}?{query}&offset=10001");
        excessive.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [DockerRequiredFact]
    public async Task Skills_list_reads_back_the_published_default_version()
    {
        using var client = environment.GetFactory().CreateClient();
        var fixtureId = Guid.NewGuid().ToString("N");
        var stableKey = $"http-skill-{fixtureId}"[..30];
        var name = $"Published HTTP test skill {fixtureId}";
        const string description = "Verify published skill metadata through its REST inventory.";
        var markdown = $"---\nname: {name}\ndescription: {description}\n---\n# Published skill documentation\n";
        var bundle = new PortableSkillBundle([new PortableSkillFile("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes(markdown)))]);
        var draft = new SkillImportPreviewRequest(stableKey, name, description, "Use for HTTP read-back validation.", "1.0.0",
            bundle, SkillSourceKind.Repository, $"https://example.test/{stableKey}", "test-revision", "MIT", TrustLevel: SkillTrustLevel.SourceVerified);

        using var importResponse = await client.PostAsJsonAsync("/api/skills/import", new SkillImportRequest(draft, $"import-{fixtureId}"));
        importResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var imported = (await importResponse.Content.ReadFromJsonAsync<SkillImportResult>())!;
        imported.Version.Status.Should().Be(SkillLifecycleStatus.Draft);

        var versionId = imported.Version.Id;
        using var publishResponse = await client.PostAsJsonAsync($"/api/skills/versions/{versionId:D}/publish",
            new SkillPublishRequest(versionId, imported.Version.ContentHash, ApprovalGranted: false, IdempotencyKey: $"publish-{fixtureId}"));
        publishResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var skills = await client.GetFromJsonAsync<SkillSummaryResult[]>("/api/skills");
        var published = skills.Should().ContainSingle(skill => skill.StableKey == stableKey).Subject;
        published.Id.Should().Be(imported.Skill.Id);
        published.DefaultVersionId.Should().Be(versionId);
        var version = published.Versions.Should().ContainSingle().Subject;
        version.Id.Should().Be(versionId);
        version.Status.Should().Be(SkillLifecycleStatus.Published);
        version.ContentHash.Should().Be(imported.Version.ContentHash);
        version.PublishedAt.Should().NotBeNull();
        version.PublishEvidence.Should().NotBeNull();
        version.PublishEvidence!.PublishApprovalGranted.Should().BeFalse();
    }

    [DockerRequiredFact]
    public async Task Skill_import_revalidates_a_fixed_preview_and_replays_concurrent_draft_requests()
    {
        var factory = environment.GetFactory();
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var owner = await db.TenantUsers.SingleAsync(candidate => candidate.Username == "contract-test-admin");
        var fixture = Guid.NewGuid().ToString("N");
        var member = new TenantUser
        {
            TenantId = owner.TenantId,
            Username = $"import-reader-{fixture}",
            DisplayName = "Synthetic Skill reader",
            Email = $"{fixture}@example.test",
            PasswordHash = "synthetic-only",
            Status = TenantUserStatus.Active,
            Role = TenantUserRole.Member
        };
        db.TenantUsers.Add(member);
        await db.SaveChangesAsync();
        var token = await security.CreateTokenAsync(new(member.TenantId, member.Id, "Synthetic Skill read token",
            Scopes: [SecurityScopes.SkillsRead]), default);
        using var reader = factory.CreateClient();
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);

        var stableKey = $"digest-import-{fixture}";
        var name = $"Preview-bound Skill {fixture}";
        const string description = "Synthetic Skill draft for exact preview verification.";
        const string documentText = "Preview-bound synthetic documentation";
        const string changedDocumentText = "Changed synthetic documentation";
        var original = new SkillImportPreviewRequest(stableKey, name, description, "Exercise preview validation before writing.", "1.0.0",
            Bundle(documentText), SkillSourceKind.Repository, $"https://example.test/{stableKey}", "fixture-revision", "MIT",
            TrustLevel: SkillTrustLevel.SourceVerified);
        var changed = original with { Bundle = Bundle(changedDocumentText) };
        var preview = await PreviewAsync(original);
        var changedPreview = await PreviewAsync(changed);
        preview.ContentHash.Should().NotBe(changedPreview.ContentHash);

        var submit = new SkillImportRequest(original, $"preview-import-{fixture}", preview.ContentHash);
        await AssertFailureAsync(submit with { ExpectedContentHash = "invalid-preview-digest" },
            HttpStatusCode.BadRequest, "InvalidSkillImportRequest");
        await AssertFailureAsync(submit with { Skill = changed }, HttpStatusCode.Conflict, "SkillImportPreviewChanged");
        using var denied = await reader.PostAsJsonAsync("/api/skills/import", submit);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await db.Skills.AsNoTracking().CountAsync(skill => skill.StableKey == stableKey)).Should().Be(0);

        var concurrent = await Task.WhenAll(ImportAsync(submit), ImportAsync(submit));
        concurrent.Count(result => result.Created).Should().Be(1);
        concurrent.Count(result => result.Replayed).Should().Be(1);
        var imported = concurrent.Single(result => result.Created);
        concurrent.Select(result => result.Version.Id).Should().OnlyContain(id => id == imported.Version.Id);
        imported.Version.Status.Should().Be(SkillLifecycleStatus.Draft);
        imported.Version.ContentHash.Should().Be(preview.ContentHash);
        imported.Version.PublishedAt.Should().BeNull();

        await AssertFailureAsync(submit with { Skill = changed, ExpectedContentHash = changedPreview.ContentHash },
            HttpStatusCode.Conflict, "SkillImportVersionConflict");
        var replay = await ImportAsync(submit with { ExpectedContentHash = preview.ContentHash.ToUpperInvariant() });
        replay.Replayed.Should().BeTrue();
        replay.Version.Id.Should().Be(imported.Version.Id);
        var persisted = await db.SkillVersions.AsNoTracking().SingleAsync(version => version.SkillId == imported.Skill.Id);
        persisted.Id.Should().Be(imported.Version.Id);
        persisted.Status.Should().Be(SkillLifecycleStatus.Draft);
        persisted.ContentHash.Should().Be(preview.ContentHash);

        PortableSkillBundle Bundle(string text)
        {
            var markdown = $"---\nname: {name}\ndescription: {description}\n---\n# {text}\n";
            return new([new("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes(markdown)))]);
        }

        async Task<SkillImportPreviewResult> PreviewAsync(SkillImportPreviewRequest request)
        {
            using var response = await client.PostAsJsonAsync("/api/skills/import/preview", request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var result = (await response.Content.ReadFromJsonAsync<SkillImportPreviewResult>())!;
            result.CanImport.Should().BeTrue();
            return result;
        }

        async Task<SkillImportResult> ImportAsync(SkillImportRequest request)
        {
            using var response = await client.PostAsJsonAsync("/api/skills/import", request);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            return (await response.Content.ReadFromJsonAsync<SkillImportResult>())!;
        }

        async Task AssertFailureAsync(SkillImportRequest request, HttpStatusCode expected, string code)
        {
            using var response = await client.PostAsJsonAsync("/api/skills/import", request);
            response.StatusCode.Should().Be(expected);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("code").GetString().Should().Be(code);
            problem.GetRawText().Should().NotContain(documentText).And.NotContain(changedDocumentText)
                .And.NotContain(preview.ContentHash).And.NotContain(changedPreview.ContentHash);
        }
    }

    [DockerRequiredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Risky_skill_publication_requires_valid_explicit_evidence_and_reads_back_the_same_version(bool approveWaiver)
    {
        using var client = environment.GetFactory().CreateClient();
        var fixtureId = Guid.NewGuid().ToString("N");
        var stableKey = $"reviewed-http-{fixtureId}"[..30];
        var name = $"Reviewed HTTP test skill {fixtureId}";
        const string description = "Verify published approval evidence on the same synthetic version.";
        var markdown = $"---\nname: {name}\ndescription: {description}\n---\n# Risk approval fixture\n";
        var files = new List<PortableSkillFile> { new("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes(markdown))) };
        if (approveWaiver)
            files.Add(new("scripts/check.ps1", Convert.ToBase64String(Encoding.UTF8.GetBytes("Write-Output 'fixture'")), Executable: true));
        var bundle = new PortableSkillBundle(files);
        var draft = new SkillImportPreviewRequest(stableKey, name, description, "Use when checking HTTP publication approval.", "1.0.0",
            bundle, SkillSourceKind.Repository, $"https://example.test/{stableKey}", "test-revision", "MIT",
            RiskLevel: SkillRiskLevel.High, TrustLevel: SkillTrustLevel.SourceVerified);
        using var importResponse = await client.PostAsJsonAsync("/api/skills/import", new SkillImportRequest(draft, $"import-{fixtureId}"));
        importResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var imported = (await importResponse.Content.ReadFromJsonAsync<SkillImportResult>())!;
        imported.Version.Status.Should().Be(SkillLifecycleStatus.Draft);

        var versionId = imported.Version.Id;
        var path = $"/api/skills/versions/{versionId:D}/publish";
        var request = new SkillPublishRequest(versionId, imported.Version.ContentHash, ApprovalGranted: false, IdempotencyKey: $"publish-{fixtureId}");
        const string approvalReference = "synthetic-private-approval-reference";
        const string approvalReason = "Synthetic fixture reviewed the declared risk.";
        await AssertFailureAsync(request with { IdempotencyKey = $"unapproved-{fixtureId}" }, HttpStatusCode.Conflict, "SkillPublishApprovalRequired");
        await AssertFailureAsync(request with { ApprovalGranted = true, IdempotencyKey = $"missing-evidence-{fixtureId}" }, HttpStatusCode.BadRequest, "SkillPublishApprovalEvidenceInvalid");
        await AssertFailureAsync(request with
        {
            ApprovalGranted = true,
            ApprovalEvidence = new(approvalReference, "   "),
            IdempotencyKey = $"blank-reason-{fixtureId}"
        }, HttpStatusCode.BadRequest, "SkillPublishApprovalEvidenceInvalid");

        var skillBefore = await client.GetFromJsonAsync<SkillSummaryResult>($"/api/skills/{imported.Skill.Id:D}");
        skillBefore!.DefaultVersionId.Should().BeNull();
        var versionBefore = skillBefore.Versions.Should().ContainSingle().Subject;
        versionBefore.Status.Should().Be(SkillLifecycleStatus.Draft);
        versionBefore.PublishedAt.Should().BeNull();
        versionBefore.ContentHash.Should().Be(imported.Version.ContentHash);
        versionBefore.PublishEvidence!.PublishApprovalGranted.Should().BeFalse();

        using var publishResponse = await client.PostAsJsonAsync(path, request with
        {
            ApprovalGranted = true,
            ApprovalEvidence = new(approvalReference, approvalReason, SelfTestWaiverGranted: approveWaiver)
        });
        publishResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var published = (await publishResponse.Content.ReadFromJsonAsync<SkillVersionSummaryResult>())!;
        published.Id.Should().Be(versionId);
        published.SkillId.Should().Be(imported.Skill.Id);
        published.ContentHash.Should().Be(imported.Version.ContentHash);
        published.Status.Should().Be(SkillLifecycleStatus.Published);
        published.PublishedAt.Should().NotBeNull();
        published.PublishEvidence.Should().NotBeNull();
        published.PublishEvidence!.PublishApprovalGranted.Should().BeTrue();
        published.PublishEvidence.ApprovalReference.Should().Be(approvalReference);
        published.PublishEvidence.ApprovalReason.Should().Be(approvalReason);
        published.PublishEvidence.SelfTestWaiverGranted.Should().Be(approveWaiver);
        published.PublishEvidence.SandboxSelfTestExecuted.Should().BeFalse();
        published.PublishEvidence.SandboxSelfTestPassed.Should().BeFalse();

        var readback = await client.GetFromJsonAsync<SkillSummaryResult>($"/api/skills/{imported.Skill.Id:D}");
        readback!.DefaultVersionId.Should().Be(versionId);
        var persisted = readback.Versions.Should().ContainSingle().Subject;
        persisted.PublishedAt.Should().BeCloseTo(published.PublishedAt!.Value, TimeSpan.FromMicroseconds(1));
        persisted.Should().BeEquivalentTo(published, options => options.Excluding(version => version.PublishedAt));

        async Task AssertFailureAsync(SkillPublishRequest attempted, HttpStatusCode status, string code)
        {
            using var failure = await client.PostAsJsonAsync(path, attempted);
            failure.StatusCode.Should().Be(status);
            var problem = await failure.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("code").GetString().Should().Be(code);
            problem.GetRawText().Should().NotContain(approvalReference).And.NotContain(approvalReason)
                .And.NotContain(versionId.ToString("D")).And.NotContain(imported.Version.ContentHash);
        }
    }

    [DockerRequiredFact]
    public async Task Scoped_skill_version_changes_recheck_parallel_defaults_and_revoke_materialization_with_fallback()
    {
        var factory = environment.GetFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var owner = await db.TenantUsers.SingleAsync(candidate => candidate.Username == "contract-test-admin");
        var fixture = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var member = new TenantUser
        {
            TenantId = owner.TenantId,
            Username = $"skill-lifecycle-{fixture}",
            DisplayName = "Synthetic skill publisher",
            Email = $"{fixture}@example.test",
            PasswordHash = "synthetic-only",
            Status = TenantUserStatus.Active,
            Role = TenantUserRole.Member,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.TenantUsers.Add(member);
        await db.SaveChangesAsync();
        using var publisher = await AuthorizedClientAsync(SecurityScopes.SkillsRead, SecurityScopes.SkillsManage, SecurityScopes.SkillsPublish);
        using var reviewer = await AuthorizedClientAsync(SecurityScopes.SkillsRead, SecurityScopes.SkillsSecurity);
        var stableKey = $"lifecycle-{fixture}";
        var name = $"Version change fixture {fixture}";
        const string description = "Documentation-only fixture for exact scoped version changes.";

        var first = await PublishFixtureAsync("1.0.0");
        var second = await PublishFixtureAsync("2.0.0");
        var third = await PublishFixtureAsync("3.0.0");
        var skillPath = $"/api/skills/{first.SkillId:D}";
        var defaultPath = $"{skillPath}/default";
        var before = (await publisher.GetFromJsonAsync<SkillSummaryResult>(skillPath))!;
        before.DefaultVersionId.Should().Be(first.Id);

        var selectSecond = new SkillDefaultVersionRequest(before.Id, second.Id, before.MetadataVersion, $"default-second-{fixture}", second.ContentHash);
        var selectThird = selectSecond with { SkillVersionId = third.Id, ExpectedContentHash = third.ContentHash, IdempotencyKey = $"default-third-{fixture}" };
        await CheckAsync(publisher.PutAsJsonAsync(defaultPath, selectSecond with { ExpectedContentHash = "not-a-sha" }),
            HttpStatusCode.BadRequest, "InvalidSkillVersionChangeRequest");
        await CheckAsync(publisher.PutAsJsonAsync(defaultPath, selectSecond with { ExpectedContentHash = first.ContentHash }),
            HttpStatusCode.Conflict, "SkillVersionChangeConflict");
        await CheckAsync(reviewer.PutAsJsonAsync(defaultPath, selectSecond), HttpStatusCode.Forbidden);

        var competing = await Task.WhenAll(publisher.PutAsJsonAsync(defaultPath, selectSecond), publisher.PutAsJsonAsync(defaultPath, selectThird));
        using var write = competing.Single(response => response.IsSuccessStatusCode);
        using var stale = competing.Single(response => response.StatusCode == HttpStatusCode.Conflict);
        await CheckProblemAsync(stale, "SkillVersionChangeConflict");
        var winner = (await write.Content.ReadFromJsonAsync<SkillSummaryResult>())!;
        winner.MetadataVersion.Should().Be(before.MetadataVersion + 1);
        var selected = winner.DefaultVersionId == second.Id ? second : third;
        var fallback = selected.Id == second.Id ? third : second;
        var selectedRequest = selected.Id == second.Id ? selectSecond : selectThird;
        await CheckAsync(publisher.PutAsJsonAsync(defaultPath, selectedRequest), HttpStatusCode.Conflict, "SkillVersionChangeAlreadyAchieved");

        var generation = await db.SkillSearchGenerations.SingleAsync(item => item.TenantId == member.TenantId &&
            item.Status == SkillSearchGenerationStatus.Active);
        var resolution = new SkillResolution
        {
            TenantId = member.TenantId,
            OwnerUserId = member.Id,
            ExecutionId = Guid.NewGuid(),
            ProjectId = "synthetic-skills",
            RepositoryId = "synthetic-repository",
            AgentType = "synthetic-agent",
            Round = 1,
            MaxSearchRounds = 1,
            MaxSelectedSkills = 1,
            QueryHash = new string('1', 64),
            Status = SkillResolutionStatus.Selected,
            SearchGenerationId = generation.Id,
            IdempotencyKey = $"synthetic-resolution-{fixture}",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.SkillResolutions.Add(resolution);
        await db.SaveChangesAsync();
        var materialization = new SkillMaterialization
        {
            TenantId = member.TenantId,
            OwnerUserId = member.Id,
            ExecutionId = resolution.ExecutionId,
            ResolutionId = resolution.Id,
            SkillVersionId = selected.Id,
            ContentHash = selected.ContentHash,
            RelativePath = "synthetic-not-materialized",
            Status = SkillMaterializationStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.SkillMaterializations.Add(materialization);
        await db.SaveChangesAsync();

        var target = new SkillVersionChangeTarget(winner.Id, selected.ContentHash, SkillLifecycleStatus.Published,
            winner.MetadataVersion, selected.Id);
        var lifecyclePath = $"/api/skills/versions/{selected.Id:D}/lifecycle";
        var revoke = new SkillLifecycleRequest(selected.Id, SkillLifecycleStatus.Revoked, "Synthetic lifecycle review",
            $"revoke-{fixture}", target);
        await CheckAsync(publisher.PostAsJsonAsync(lifecyclePath, revoke), HttpStatusCode.Forbidden);
        await CheckAsync(reviewer.PostAsJsonAsync(lifecyclePath, revoke with { Target = target with { DefaultVersionId = first.Id } }),
            HttpStatusCode.Conflict, "SkillVersionChangeConflict");
        await CheckAsync(reviewer.PostAsJsonAsync(lifecyclePath, revoke with { Target = target with { MetadataVersion = before.MetadataVersion } }),
            HttpStatusCode.Conflict, "SkillVersionChangeConflict");

        using var revokedResponse = await reviewer.PostAsJsonAsync(lifecyclePath, revoke);
        revokedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        revokedResponse.Headers.CacheControl!.NoStore.Should().BeTrue();
        var revoked = (await revokedResponse.Content.ReadFromJsonAsync<SkillVersionSummaryResult>())!;
        revoked.Status.Should().Be(SkillLifecycleStatus.Revoked);
        revoked.ContentHash.Should().Be(selected.ContentHash);
        await CheckAsync(reviewer.PostAsJsonAsync(lifecyclePath, revoke), HttpStatusCode.Conflict, "SkillVersionChangeAlreadyAchieved");

        using var observed = await publisher.GetAsync(skillPath);
        observed.Headers.CacheControl!.NoStore.Should().BeTrue();
        var final = (await observed.Content.ReadFromJsonAsync<SkillSummaryResult>())!;
        final.DefaultVersionId.Should().Be(fallback.Id);
        final.MetadataVersion.Should().Be(winner.MetadataVersion + 1);
        final.Versions.Single(version => version.Id == revoked.Id).Status.Should().Be(SkillLifecycleStatus.Revoked);
        var persisted = await db.SkillMaterializations.AsNoTracking().SingleAsync(item => item.Id == materialization.Id);
        persisted.Status.Should().Be(SkillMaterializationStatus.Revoked);
        persisted.FailureReason.Should().Be(revoke.Reason);

        async Task<HttpClient> AuthorizedClientAsync(params string[] scopes)
        {
            var token = await security.CreateTokenAsync(new(member.TenantId, member.Id, "Synthetic Skill lifecycle token", Scopes: scopes), default);
            var http = factory.CreateClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
            return http;
        }

        async Task<SkillVersionSummaryResult> PublishFixtureAsync(string version)
        {
            var markdown = $"---\nname: {name}\ndescription: {description}\n---\n# Synthetic version {version}\n";
            var bundle = new PortableSkillBundle([new("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes(markdown)))]);
            var input = new SkillImportPreviewRequest(stableKey, name, description, "Exercise scoped lifecycle.", version,
                bundle, SkillSourceKind.Repository, $"https://example.test/{stableKey}", "fixture-revision", "MIT",
                TrustLevel: SkillTrustLevel.SourceVerified);
            using var draftResponse = await publisher.PostAsJsonAsync("/api/skills/import", new SkillImportRequest(input, $"import-{fixture}-{version}"));
            draftResponse.StatusCode.Should().Be(HttpStatusCode.Created);
            var draft = (await draftResponse.Content.ReadFromJsonAsync<SkillImportResult>())!;
            using var publication = await publisher.PostAsJsonAsync($"/api/skills/versions/{draft.Version.Id:D}/publish",
                new SkillPublishRequest(draft.Version.Id, draft.Version.ContentHash, false, $"publish-{fixture}-{version}"));
            publication.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await publication.Content.ReadFromJsonAsync<SkillVersionSummaryResult>())!;
        }

        static async Task CheckAsync(Task<HttpResponseMessage> call, HttpStatusCode expected, string? code = null)
        {
            using var response = await call;
            response.StatusCode.Should().Be(expected);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            if (code is not null) await CheckProblemAsync(response, code);
        }

        static async Task CheckProblemAsync(HttpResponseMessage response, string code)
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("code").GetString().Should().Be(code);
        }
    }

    [DockerRequiredFact]
    public async Task Execution_dashboard_and_detail_read_the_same_lifecycle_without_exposing_the_lease_token()
    {
        using var client = environment.GetFactory().CreateClient();
        var fixtureId = Guid.NewGuid().ToString("N");
        var projectId = $"http-execution-{fixtureId}";
        const string repositoryId = "execution-read-route-fixture";
        const string agentId = "execution-read-route-agent";

        using var workItemResponse = await client.PostAsJsonAsync("/api/work-items",
            new ProjectWorkItemCreateRequest(projectId, "Execution REST read-back fixture"));
        workItemResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var workItem = (await workItemResponse.Content.ReadFromJsonAsync<ProjectWorkItemResult>())!;

        var prepare = new AgentExecutionPrepareRequest(workItem.Id, projectId, repositoryId,
            "Verify the execution dashboard and detail contracts.", ["Read back the same execution through completion"], ["fixture:work-item"],
            ["Keep work item state"], ["read"], ["HTTP regression check"], "Codex", [], Priority: 50, MaxAttempts: 2,
            SkillResolutionId: null, IdempotencyKey: $"prepare-{fixtureId}");
        using var prepareResponse = await client.PostAsJsonAsync("/api/agent-executions/prepare", prepare);
        prepareResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var prepared = (await prepareResponse.Content.ReadFromJsonAsync<AgentExecutionResult>())!;
        prepared.Status.Should().Be(AgentExecutionStatus.Ready);

        using var claimResponse = await client.PostAsJsonAsync("/api/agent-executions/claim-next",
            new AgentExecutionClaimRequest(projectId, repositoryId, agentId, "Codex", [], LeaseSeconds: 300, IdempotencyKey: $"claim-{fixtureId}"));
        claimResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var claimed = (await claimResponse.Content.ReadFromJsonAsync<AgentExecutionClaimResult>())!;
        claimed.HasExecution.Should().BeTrue();
        claimed.Execution!.Id.Should().Be(prepared.Id);
        string.IsNullOrWhiteSpace(claimed.LeaseToken).Should().BeFalse("a successful claim must provide proof for the non-disclosure assertions");
        var leaseToken = claimed.LeaseToken!;
        var leaseVersion = claimed.Execution.LeaseVersion;

        var claimedDetail = await ReadExecutionAsync(AgentExecutionStatus.Claimed, activeLeases: 1);
        claimedDetail.ClaimedByAgentId.Should().Be(agentId);
        claimedDetail.Events!.Select(item => item.EventType)
            .Should().ContainInOrder(AgentExecutionEventType.Prepared, AgentExecutionEventType.Claimed);

        const string checkpointEvidence = "fixture:checkpoint-evidence";
        using var checkpointResponse = await client.PostAsJsonAsync($"/api/agent-executions/{prepared.Id:D}/checkpoints",
            new AgentExecutionCheckpointRequest(prepared.Id, agentId, leaseToken, leaseVersion, "verification",
                "Checkpoint observed through REST.", [checkpointEvidence], 300, $"checkpoint-{fixtureId}"));
        checkpointResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var runningDetail = await ReadExecutionAsync(AgentExecutionStatus.Running, activeLeases: 1);
        var checkpoint = runningDetail.Events!.Should().ContainSingle(item => item.EventType == AgentExecutionEventType.Checkpoint).Subject;
        AssertEvidence(checkpoint, checkpointEvidence);

        const string completionEvidence = "fixture:completion-evidence";
        var completion = new AgentExecutionTerminalRequest(prepared.Id, agentId, leaseToken, leaseVersion, "Completed",
            "Completion observed through REST.", [completionEvidence], false, $"complete-{fixtureId}");
        var completionUrl = $"/api/agent-executions/{prepared.Id:D}/complete";
        using var completeResponse = await client.PostAsJsonAsync(completionUrl, completion);
        completeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var completeReceipt = (await completeResponse.Content.ReadFromJsonAsync<AgentExecutionMutationResult>())!;
        completeReceipt.Replayed.Should().BeFalse();
        using var replayResponse = await client.PostAsJsonAsync(completionUrl, completion);
        replayResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var replay = (await replayResponse.Content.ReadFromJsonAsync<AgentExecutionMutationResult>())!;
        replay.Replayed.Should().BeTrue();
        replay.Execution.Id.Should().Be(prepared.Id);

        var completedDetail = await ReadExecutionAsync(AgentExecutionStatus.Completed, activeLeases: 0);
        completedDetail.LeaseExpiresAt.Should().BeNull();
        var events = completedDetail.Events!;
        events.Select(item => item.EventType).Should().ContainInOrder(
            AgentExecutionEventType.Prepared, AgentExecutionEventType.Claimed,
            AgentExecutionEventType.Checkpoint, AgentExecutionEventType.Completed);
        events.Select(item => item.Sequence).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        events.Should().ContainSingle(item => item.Id == checkpoint.Id);
        var completedEvent = events.Should().ContainSingle(item => item.EventType == AgentExecutionEventType.Completed).Subject;
        AssertEvidence(completedEvent, completionEvidence);

        var workItemAfter = (await client.GetFromJsonAsync<ProjectWorkItemResult>($"/api/work-items/{workItem.Id:D}?projectId={projectId}"))!;
        workItemAfter.Status.Should().Be(workItem.Status).And.Be(ProjectWorkItemStatus.Pending);
        workItemAfter.Revision.Should().Be(workItem.Revision);

        async Task<AgentExecutionResult> ReadExecutionAsync(AgentExecutionStatus expectedStatus, int activeLeases)
        {
            var dashboardJson = await client.GetStringAsync($"/api/agent-executions/dashboard/{projectId}");
            var detailJson = await client.GetStringAsync($"/api/agent-executions/{prepared.Id:D}");
            AssertNoLeaseToken(dashboardJson, leaseToken);
            AssertNoLeaseToken(detailJson, leaseToken);

            var dashboard = JsonSerializer.Deserialize<AgentExecutionDashboardResult>(dashboardJson, JsonSerializerOptions.Web)!;
            var detail = JsonSerializer.Deserialize<AgentExecutionResult>(detailJson, JsonSerializerOptions.Web)!;
            var recent = dashboard.Recent.Should().ContainSingle().Subject;
            dashboard.ProjectId.Should().Be(projectId);
            dashboard.Counts[expectedStatus].Should().Be(1);
            dashboard.ActiveLeases.Should().Be(activeLeases);
            recent.Id.Should().Be(prepared.Id);
            recent.ProjectId.Should().Be(projectId);
            recent.WorkItemId.Should().Be(workItem.Id);
            recent.Status.Should().Be(expectedStatus);
            detail.Id.Should().Be(recent.Id);
            detail.ProjectId.Should().Be(recent.ProjectId);
            detail.WorkItemId.Should().Be(recent.WorkItemId);
            detail.Status.Should().Be(recent.Status);
            detail.Attempt.Should().Be(recent.Attempt).And.Be(claimed.Execution.Attempt);
            detail.LeaseVersion.Should().Be(recent.LeaseVersion).And.Be(leaseVersion);
            detail.PackageHash.Should().Be(prepared.PackageHash).And.Be(recent.PackageHash);
            detail.Package.ExecutionId.Should().Be(prepared.Id);
            detail.Package.WorkItemId.Should().Be(workItem.Id);
            detail.Package.ProjectId.Should().Be(projectId);
            return detail;
        }

        static void AssertEvidence(AgentExecutionEventResult auditEvent, string evidence)
        {
            using var payload = JsonDocument.Parse(auditEvent.PayloadJson);
            payload.RootElement.GetProperty("evidenceRefs").EnumerateArray().Select(item => item.GetString())
                .Should().Equal(evidence);
        }
    }

    private static void AssertNoLeaseToken(string json, string leaseToken)
    {
        json.Contains(leaseToken, StringComparison.Ordinal).Should().BeFalse("execution read endpoints must not return a claim token");
        json.Contains("\"leaseToken\"", StringComparison.OrdinalIgnoreCase).Should().BeFalse();
        json.Contains("\"leaseTokenHash\"", StringComparison.OrdinalIgnoreCase).Should().BeFalse();
    }
}
