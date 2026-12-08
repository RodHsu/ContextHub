extern alias dashboard;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using DashboardAccount = dashboard::Memory.Dashboard.Services.DashboardExportAccount;
using DashboardActAsHandler = dashboard::Memory.Dashboard.Services.DashboardActAsDelegatingHandler;
using DashboardApiClient = dashboard::Memory.Dashboard.Services.IContextHubApiClient;

namespace Memory.IntegrationTests;

public sealed class DashboardSkillPublicationAcceptanceTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Signed_in_admin_reads_back_the_published_skill_binding_and_source_observation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using var backend = environment.GetFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = MemoryApplicationFactory.TestBootstrapToken })));
        backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var backendHttp = backend.CreateClient();
        await using var seed = backend.Services.CreateAsyncScope();
        var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenant = await db.TenantUsers.Where(user => user.Username == "contract-test-admin")
            .Select(user => user.Tenant!).SingleAsync(ct);
        var id = Guid.NewGuid().ToString("N");
        var ownerPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var otherPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var owner = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"skill-owner-{id}", ownerPassword);
        var other = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"skill-other-{id}", otherPassword);
        db.TenantUsers.AddRange(owner, other);
        await db.SaveChangesAsync(ct);

        await using var dashboard = SignedInDashboardFixture.Create(backendHttp.BaseAddress!, environment.PostgresConnectionString);
        var ownerAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, owner.Username, ownerPassword, "/skills", ct);
        var otherAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, other.Username, otherPassword, "/skills", ct);
        ownerAccount.UserId.Should().Be(owner.Id);
        otherAccount.UserId.Should().Be(other.Id);

        await using var clientScope = dashboard.Services.CreateAsyncScope();
        var client = clientScope.ServiceProvider.GetRequiredService<DashboardApiClient>();
        var stableKey = $"review-{id[..20]}";
        const string name = "Review a synthetic note";
        const string description = "Read one synthetic note and summarize its content.";
        var markdown = $"---\nname: {name}\ndescription: {description}\n---\n# {name}\nSummarize the supplied note.\n";
        var fixture = new SkillImportPreviewRequest(stableKey, name, description, "Summarize isolated test data.", "1.0.0",
            new PortableSkillBundle([new("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes(markdown)))]),
            SkillSourceKind.Repository, $"https://example.test/{stableKey}", "test-revision", "MIT");
        var preview = await client.PreviewSkillImportAsync(fixture, ownerAccount, ct);
        preview.CanImport.Should().BeTrue();
        preview.RequiresPublishApproval.Should().BeFalse();
        var draft = await client.ImportSkillAsync(new(fixture, $"import-{id}", preview.ContentHash), ownerAccount, ct);
        draft.Created.Should().BeTrue();
        draft.Skill.DefaultVersionId.Should().BeNull();
        draft.Version.Status.Should().Be(SkillLifecycleStatus.Draft);
        draft.Version.ContentHash.Should().Be(preview.ContentHash);

        var draftRow = await db.Skills.AsNoTracking().Include(skill => skill.Versions).SingleAsync(skill => skill.Id == draft.Skill.Id, ct);
        draftRow.TenantId.Should().Be(tenant.Id);
        draftRow.OwnerUserId.Should().Be(owner.Id);
        draftRow.DefaultVersionId.Should().BeNull();
        draftRow.Versions.Should().ContainSingle(version => version.Id == draft.Version.Id && version.Status == SkillLifecycleStatus.Draft);

        var published = await client.PublishSkillVersionAsync(
            new(draft.Version.Id, preview.ContentHash, ApprovalGranted: false, IdempotencyKey: $"publish-{id}"), ownerAccount, ct);
        published.Id.Should().Be(draft.Version.Id);
        published.Status.Should().Be(SkillLifecycleStatus.Published);
        published.ContentHash.Should().Be(preview.ContentHash);

        var ownerRegistry = await client.GetSkillsAsync(null, false, ownerAccount, ct);
        var current = ownerRegistry.Should().ContainSingle(skill => skill.Id == draft.Skill.Id).Which;
        current.DefaultVersionId.Should().Be(published.Id);
        current.Versions.Should().ContainSingle(version => version.Id == published.Id &&
            version.Status == SkillLifecycleStatus.Published && version.ContentHash == preview.ContentHash);
        var otherRegistry = await client.GetSkillsAsync(null, false, otherAccount, ct);
        otherRegistry.Should().NotContain(skill => skill.Id == draft.Skill.Id);

        var initialBinding = new SkillBindingUpsertRequest(current.Id, SkillBindingScope.Project, $"Skills/{id}",
            SkillBindingMode.Recommended, "*", null, $"binding-create-{id}");
        var createdBinding = await client.UpsertSkillBindingAsync(initialBinding, ownerAccount, ct);
        createdBinding.Revision.Should().Be(1);
        var changedBinding = await client.UpsertSkillBindingAsync(initialBinding with
        {
            Mode = SkillBindingMode.Required,
            ExpectedRevision = createdBinding.Revision,
            IdempotencyKey = $"binding-change-{id}"
        }, ownerAccount, ct);
        changedBinding.Id.Should().Be(createdBinding.Id);
        changedBinding.Revision.Should().Be(createdBinding.Revision + 1);

        var skillReadback = Assert.IsType<SkillSummaryResult>(await client.GetBoundSkillAsync(current.Id, ownerAccount, ct));
        var storedBinding = skillReadback.Bindings.Should().ContainSingle().Which;
        (storedBinding.Id, storedBinding.SkillId, storedBinding.Scope, storedBinding.ScopeValue, storedBinding.Mode,
            storedBinding.VersionConstraint, storedBinding.Revision).Should().Be(
            (changedBinding.Id, current.Id, initialBinding.Scope, initialBinding.ScopeValue, SkillBindingMode.Required,
                initialBinding.VersionConstraint, changedBinding.Revision));
        skillReadback.DefaultVersionId.Should().Be(published.Id);
        (await client.GetBoundSkillAsync(current.Id, otherAccount, ct)).Should().BeNull();

        var observation = new SkillSourceObservationRequest(current.Id, published.SourceRef, published.SourceRevision, published.ContentHash,
            SourceAvailable: true, SignatureVerified: false, CompromiseReported: false, EvidenceRef: "fixture:source",
            IdempotencyKey: $"observe-{id}");
        var observed = await client.RecordSkillSourceObservationAsync(observation, ownerAccount, ct);
        observed.Status.Should().Be(SkillSourceDriftStatus.InSync);
        observed.Replayed.Should().BeFalse();
        var observationReadback = (await client.GetSkillSourceObservationsAsync(current.Id, ownerAccount, ct)).Should().ContainSingle().Which;
        (observationReadback.ObservationId, observationReadback.SkillId, observationReadback.SourceRef, observationReadback.ObservedRevision,
            observationReadback.ObservedContentHash, observationReadback.Status, observationReadback.SourceAvailable,
            observationReadback.SignatureVerified).Should().Be((observed.ObservationId, current.Id, observation.SourceRef,
                observation.ObservedRevision, observation.ObservedContentHash, SkillSourceDriftStatus.InSync, true, false));
        Func<Task> readOtherObservations = () => client.GetSkillSourceObservationsAsync(current.Id, otherAccount, ct);
        (await readOtherObservations.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var scopedHttp = new HttpClient(new DashboardActAsHandler(new HttpContextAccessor())
        {
            InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false }
        })
        { BaseAddress = backendHttp.BaseAddress };
        scopedHttp.DefaultRequestHeaders.Authorization = new("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        foreach (var skillId in new[] { current.Id, Guid.NewGuid() })
        {
            using var unavailable = new HttpRequestMessage(HttpMethod.Get, $"/api/skills/{skillId:D}/source-observations");
            unavailable.Options.Set(DashboardAccount.RequestOption, otherAccount);
            using var response = await scopedHttp.SendAsync(unavailable, ct);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            (await response.Content.ReadAsStringAsync(ct)).Should().BeEmpty();
        }

        var row = await db.SkillSourceObservations.AsNoTracking().SingleAsync(item => item.SkillId == current.Id, ct);
        (row.Id, row.TenantId, row.OwnerUserId).Should().Be((observed.ObservationId, tenant.Id, owner.Id));
    }

    [DockerRequiredFact]
    public async Task Signed_in_owner_changes_the_default_and_revokes_a_version_with_account_and_revision_checks()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using var backend = environment.GetFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = MemoryApplicationFactory.TestBootstrapToken })));
        backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var backendHttp = backend.CreateClient();
        await using var seed = backend.Services.CreateAsyncScope();
        var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenant = await db.TenantUsers.Where(user => user.Username == "contract-test-admin")
            .Select(user => user.Tenant!).SingleAsync(ct);
        var id = Guid.NewGuid().ToString("N");
        var ownerPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var otherPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var owner = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"lifecycle-owner-{id}", ownerPassword);
        owner.Role = TenantUserRole.Owner;
        var other = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"lifecycle-other-{id}", otherPassword);
        db.TenantUsers.AddRange(owner, other);
        await db.SaveChangesAsync(ct);

        await using var dashboard = SignedInDashboardFixture.Create(backendHttp.BaseAddress!, environment.PostgresConnectionString);
        var ownerAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, owner.Username, ownerPassword, "/skills", ct);
        var otherAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, other.Username, otherPassword, "/skills", ct);
        ownerAccount.UserId.Should().Be(owner.Id);
        otherAccount.UserId.Should().Be(other.Id);
        await using var clientScope = dashboard.Services.CreateAsyncScope();
        var client = clientScope.ServiceProvider.GetRequiredService<DashboardApiClient>();
        var stableKey = $"lifecycle-{id[..20]}";
        var first = await ImportAndPublishAsync("1.0.0", "Summarize the note.");
        var second = await ImportAndPublishAsync("1.1.0", "Summarize the note in one sentence.");
        second.SkillId.Should().Be(first.SkillId);
        var initial = Assert.IsType<SkillSummaryResult>(await client.GetBoundSkillAsync(first.SkillId, ownerAccount, ct));
        initial.DefaultVersionId.Should().Be(first.Id);

        var changeDefault = new SkillDefaultVersionRequest(initial.Id, second.Id, initial.MetadataVersion, $"default-{id}", second.ContentHash);
        var staleTarget = new SkillVersionChangeTarget(initial.Id, second.ContentHash, second.Status, initial.MetadataVersion, first.Id);
        var revoke = new SkillLifecycleRequest(second.Id, SkillLifecycleStatus.Revoked, "Isolated lifecycle acceptance", $"revoke-{id}", staleTarget);

        Func<Task> otherChangesDefault = () => client.SetSkillDefaultVersionAsync(changeDefault, otherAccount, ct);
        (await otherChangesDefault.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.NotFound);
        Func<Task> otherRevokes = () => client.ChangeSkillVersionLifecycleAsync(revoke, otherAccount, ct);
        (await otherRevokes.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var withSecondDefault = await client.SetSkillDefaultVersionAsync(changeDefault, ownerAccount, ct);
        withSecondDefault.DefaultVersionId.Should().Be(second.Id);
        withSecondDefault.MetadataVersion.Should().Be(initial.MetadataVersion + 1);

        var firstBundle = await client.ExportSkillVersionAsync(first.Id, ownerAccount, ct);
        var secondBundle = await client.ExportSkillVersionAsync(second.Id, ownerAccount, ct);
        PortableSkillBundleValidator.ComputeContentHash(firstBundle).Should().Be(first.ContentHash);
        PortableSkillBundleValidator.ComputeContentHash(secondBundle).Should().Be(second.ContentHash);
        first.ContentHash.Should().NotBe(second.ContentHash);

        var diff = await client.DiffSkillVersionsAsync(first.SkillId, first.Id, second.Id, ownerAccount, ct);
        diff.SkillId.Should().Be(first.SkillId);
        (diff.Left.Id, diff.Left.Version, diff.Left.ContentHash).Should().Be((first.Id, first.Version, first.ContentHash));
        (diff.Right.Id, diff.Right.Version, diff.Right.ContentHash).Should().Be((second.Id, second.Version, second.ContentHash));
        diff.ChangedPaths.Should().Equal("SKILL.md");
        diff.AddedPaths.Should().BeEmpty();
        diff.RemovedPaths.Should().BeEmpty();

        using var scopedHttp = new HttpClient(new DashboardActAsHandler(new HttpContextAccessor())
        {
            InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false }
        })
        { BaseAddress = backendHttp.BaseAddress };
        scopedHttp.DefaultRequestHeaders.Authorization = new("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        scopedHttp.DefaultRequestHeaders.Add(RequestTrafficConstants.DashboardRequestHeader, RequestTrafficConstants.DashboardRequestHeaderValue);
        var protectedReads = new[]
        {
            $"/api/skills/versions/{first.Id:D}/export",
            $"/api/skills/{first.SkillId:D}/versions/diff?leftVersionId={first.Id:D}&rightVersionId={second.Id:D}"
        };
        foreach (var path in protectedReads)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Options.Set(DashboardAccount.RequestOption, otherAccount);
            using var denied = await scopedHttp.SendAsync(request, ct);
            denied.StatusCode.Should().Be(HttpStatusCode.NotFound);
            denied.Headers.CacheControl!.NoStore.Should().BeTrue();
            (await denied.Content.ReadAsStringAsync(ct)).Should().BeEmpty();
        }

        Func<Task> staleRevoke = () => client.ChangeSkillVersionLifecycleAsync(revoke, ownerAccount, ct);
        (await staleRevoke.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var afterConflict = Assert.IsType<SkillSummaryResult>(await client.GetBoundSkillAsync(first.SkillId, ownerAccount, ct));
        afterConflict.DefaultVersionId.Should().Be(second.Id);
        afterConflict.Versions.Should().ContainSingle(version => version.Id == second.Id && version.Status == SkillLifecycleStatus.Published);

        var currentRevoke = revoke with
        {
            IdempotencyKey = $"revoke-current-{id}",
            Target = staleTarget with { MetadataVersion = withSecondDefault.MetadataVersion, DefaultVersionId = second.Id }
        };
        var revoked = await client.ChangeSkillVersionLifecycleAsync(currentRevoke, ownerAccount, ct);
        revoked.Status.Should().Be(SkillLifecycleStatus.Revoked);
        var fallback = Assert.IsType<SkillSummaryResult>(await client.GetBoundSkillAsync(first.SkillId, ownerAccount, ct));
        fallback.DefaultVersionId.Should().Be(first.Id);
        fallback.MetadataVersion.Should().Be(withSecondDefault.MetadataVersion + 1);

        var archived = await client.ChangeSkillVersionLifecycleAsync(
            new(second.Id, SkillLifecycleStatus.Archived, "Archive the revoked test version", $"archive-{id}",
                new(fallback.Id, revoked.ContentHash, revoked.Status, fallback.MetadataVersion, first.Id)), ownerAccount, ct);
        archived.Status.Should().Be(SkillLifecycleStatus.Archived);
        var stored = await db.Skills.AsNoTracking().Include(skill => skill.Versions).SingleAsync(skill => skill.Id == first.SkillId, ct);
        stored.OwnerUserId.Should().Be(owner.Id);
        stored.DefaultVersionId.Should().Be(first.Id);
        stored.MetadataVersion.Should().Be(fallback.MetadataVersion);
        stored.Versions.Should().ContainSingle(version => version.Id == second.Id && version.Status == SkillLifecycleStatus.Archived);

        async Task<SkillVersionSummaryResult> ImportAndPublishAsync(string version, string instructions)
        {
            var name = $"Lifecycle acceptance {id[..8]}";
            const string description = "Read one synthetic note and summarize its content.";
            var markdown = $"---\nname: {name}\ndescription: {description}\n---\n# {name}\n{instructions}\n";
            var bundle = new PortableSkillBundle([new("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes(markdown)))]);
            var fixture = new SkillImportPreviewRequest(stableKey, name, description, "Summarize isolated test data.", version,
                bundle, SkillSourceKind.Repository, $"https://example.test/{stableKey}", version, "MIT");
            var preview = await client.PreviewSkillImportAsync(fixture, ownerAccount, ct);
            preview.CanImport.Should().BeTrue();
            var draft = await client.ImportSkillAsync(new(fixture, $"import-{version}-{id}", preview.ContentHash), ownerAccount, ct);
            return await client.PublishSkillVersionAsync(
                new(draft.Version.Id, preview.ContentHash, ApprovalGranted: false, IdempotencyKey: $"publish-{version}-{id}"), ownerAccount, ct);
        }
    }
}
