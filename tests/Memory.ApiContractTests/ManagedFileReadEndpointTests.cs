using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.McpServer;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pgvector.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Memory.ApiContractTests;

public sealed class ManagedFileReadEndpointTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Inventory_binds_explicit_project_and_visible_pagination_with_existing_defaults()
    {
        var reads = new Reads();
        await using var app = await Host(reads);
        using var client = app.GetTestClient();
        (await client.GetAsync("/api/files/inventory?projectId=ContextHub&limit=12&offset=24")).StatusCode.Should().Be(HttpStatusCode.OK);
        reads.PageRequest.Should().Be(("ContextHub", 12, 24));
        var page = await client.GetFromJsonAsync<ManagedFileMetadataPage>("/api/files/inventory?projectId=ContextHub");
        reads.PageRequest.Should().Be(("ContextHub", 50, 0));
        page!.HasMore.Should().BeFalse();
        (await client.GetAsync("/api/files/inventory?projectId=ContextHub&offset=invalid")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync("/api/files/inventory")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?projectId=")]
    [InlineData("?projectId=%20%09%20")]
    public async Task Metadata_reads_require_a_nonblank_project_before_calling_the_service(string query)
    {
        var reads = new Reads();
        await using var app = await Host(reads);
        using var client = app.GetTestClient();
        var file = Guid.NewGuid();
        var version = Guid.NewGuid();
        foreach (var path in new[] { "/inventory", $"/{file}", $"/{file}/versions", $"/{file}/versions/{version}" })
        {
            using var response = await client.GetAsync("/api/files" + path + query);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        reads.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Name_search_binds_post_body_with_inventory_defaults_and_no_store()
    {
        var reads = new Reads();
        await using var app = await Host(reads);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync("/api/files/inventory/search", new { projectId = "ContextHub", name = "fixture%_name" });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        reads.NameRequest.Should().Be(new ManagedFileNameSearchRequest("ContextHub", "fixture%_name"));
        (await response.Content.ReadFromJsonAsync<ManagedFileMetadataPage>()).Should().BeEquivalentTo(new ManagedFileMetadataPage([], 25, 0, false));
    }

    [Fact]
    public async Task Parents_bind_explicit_project_and_visible_page_without_caching()
    {
        var file = Guid.NewGuid();
        var reads = new Reads { Parents = new(file, "ContextHub", 25, 0, false, [Guid.NewGuid()]) };
        await using var app = await Host(reads);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"/api/files/{file:D}/parents?projectId=ContextHub");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        reads.ParentRequest.Should().Be(("ContextHub", file, 25, 0));
        (await response.Content.ReadFromJsonAsync<ManagedFileParentPage>()).Should().BeEquivalentTo(reads.Parents);
    }

    [Fact]
    public async Task Security_findings_bind_version_revision_and_default_page()
    {
        var file = Guid.NewGuid();
        var version = Guid.NewGuid();
        var actor = new Actor(true);
        actor.Current = actor.Current with { Scopes = [SecurityScopes.MemoryRead, SecurityScopes.SecurityManage] };
        var reads = new Reads();
        await using var app = await Host(reads, actor: actor);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"/api/files/{file}/versions/{version}/security-findings?projectId=ContextHub&classificationRevision=9");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        reads.FindingsRequest.Should().Be(("ContextHub", file, version, 9L, 25, 0));
    }

    [Fact]
    public async Task Security_findings_require_active_tenant_user_even_when_scopes_are_present()
    {
        var actor = new Actor(true);
        var authenticated = actor.Current with { Scopes = [SecurityScopes.MemoryRead, SecurityScopes.SecurityManage] };
        foreach (var invalid in new[]
        {
            authenticated with { IsAuthenticated = false },
            authenticated with { TenantId = null },
            authenticated with { UserId = null },
            authenticated with { TenantId = Guid.Empty },
            authenticated with { UserId = Guid.Empty }
        })
        {
            actor.Current = invalid;
            var service = new ManagedFileReadService(null!, actor, null!);
            var read = () => service.GetSecurityFindingsAsync("ContextHub", Guid.NewGuid(), Guid.NewGuid(), 1, 25, 0, default);
            await read.Should().ThrowAsync<UnauthorizedAccessException>();
        }
    }

    [Fact]
    public void Security_findings_translate_version_fence_and_bounded_summary_to_one_postgres_query()
    {
        using var db = new MemoryDbContext(new DbContextOptionsBuilder<MemoryDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=dlp_translation_fixture", options => options.UseVector()).Options);
        var actor = new Actor(true);
        var service = new ManagedFileReadService(db, actor, null!);
        var queryMethod = typeof(ManagedFileReadService).GetMethod("SecurityFindingsSnapshotQuery", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var query = (IQueryable)queryMethod.Invoke(service, [actor.Current, "ContextHub", Guid.NewGuid(), Guid.NewGuid(), 9L, 2, 1])!;
        var sql = query.ToQueryString();
        sql.Should().Contain("classification_revision = @classificationRevision").And.Contain("tenant_id")
            .And.Contain("file_version_id = @versionId").And.Contain("ROW_NUMBER()").And.Contain("@offset + @p")
            .And.Contain("detected_at").And.Contain("ORDER BY")
            .And.NotContain("scanner_rule_id").And.NotContain("scanner_version").And.NotContain("confidence")
            .And.NotContain("evidence_hash").And.NotContain("redacted_evidence");
        db.Database.GetDbConnection().State.Should().Be(System.Data.ConnectionState.Closed);
    }

    [Fact]
    public async Task Missing_detail_history_and_foreign_version_pair_share_404_without_response_reason()
    {
        var reads = new Reads();
        await using var app = await Host(reads);
        using var client = app.GetTestClient();
        var file = Guid.NewGuid(); var version = Guid.NewGuid();
        foreach (var path in new[] { $"/{file}", $"/{file}/versions", $"/{file}/versions/{version}" })
        {
            using var response = await client.GetAsync("/api/files" + path + "?projectId=ContextHub");
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
        }
        reads.VersionRequest.Should().Be(("ContextHub", file, version));
        reads.Result = Row(file, version);
        using var detail = await client.GetAsync($"/api/files/{file}/versions/{version}?projectId=ContextHub");
        detail.StatusCode.Should().Be(HttpStatusCode.OK);
        (await detail.Content.ReadFromJsonAsync<ManagedFileInventoryResult>())!.FileVersionId.Should().Be(version);
        var json = await detail.Content.ReadAsStringAsync();
        foreach (var forbidden in new[] { "managedObjectId", "contentSha256", "deduplicationScopeKey", "wrapped", "actorId", "purpose", "targetId" })
            json.Should().NotContain(forbidden);
    }

    [Fact]
    public async Task All_reads_require_memory_read_before_invoking_service()
    {
        var reads = new Reads();
        await using var app = await Host(reads, false);
        using var client = app.GetTestClient();
        var file = Guid.NewGuid(); var version = Guid.NewGuid();
        foreach (var path in new[] { "/inventory", "/dlp-summary", $"/{file}", $"/{file}/versions", $"/{file}/versions/{version}", $"/{file}/canonical-tags" })
            (await client.GetAsync("/api/files" + path + "?projectId=ContextHub")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var search = await client.PostAsJsonAsync("/api/files/inventory/search", new ManagedFileNameSearchRequest("ContextHub", "fixture"));
        search.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        reads.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Canonical_tags_bind_file_and_page_and_keep_unavailable_results_private()
    {
        var file = Guid.NewGuid();
        var tag = new ManagedFileCanonicalTag(Guid.NewGuid(), Guid.NewGuid(), "Synthetic tag", 7);
        var reads = new Reads();
        await using var app = await Host(reads);
        using var client = app.GetTestClient();
        var path = $"/api/files/{file:D}/canonical-tags?projectId=ContextHub";

        using var unavailable = await client.GetAsync(path);
        unavailable.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unavailable.Headers.CacheControl!.NoStore.Should().BeTrue();
        reads.CanonicalRequest.Should().Be(("ContextHub", file, 50, 0));
        (await unavailable.Content.ReadAsStringAsync()).Should().BeEmpty();

        reads.CanonicalTags = new ManagedFileCanonicalTagPage(file, "ContextHub", 2, true, [tag]);
        using var success = await client.GetAsync(path + "&limit=1&offset=2");
        success.StatusCode.Should().Be(HttpStatusCode.OK);
        success.Headers.CacheControl!.NoStore.Should().BeTrue();
        reads.CanonicalRequest.Should().Be(("ContextHub", file, 1, 2));
        using var json = JsonDocument.Parse(await success.Content.ReadAsStringAsync());
        json.RootElement.EnumerateObject().Select(property => property.Name).Should()
            .BeEquivalentTo(["fileId", "projectId", "offset", "hasMore", "items"]);
        json.RootElement.GetProperty("items")[0].EnumerateObject().Select(property => property.Name).Should()
            .BeEquivalentTo(["bindingId", "tagId", "name", "tagRevision"]);

        reads.CancelRead = true;
        using var incomplete = await client.GetAsync(path);
        incomplete.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        incomplete.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("dlp-summary")]
    public async Task Read_budget_expiry_is_unavailable_not_an_empty_complete_result(string path)
    {
        var reads = new Reads { CancelRead = true };
        await using var app = await Host(reads);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"/api/files/{path}?projectId=ContextHub");
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("MetadataReadIncomplete").And.NotContain("hasMore").And.NotContain("candidate").And.NotContain("initialPending");
        if (path == "dlp-summary") response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task Dlp_summary_returns_only_fixed_counters_and_disables_response_caching()
    {
        var reads = new Reads { Summary = new(7, 2, 3, 1) };
        await using var app = await Host(reads);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/api/files/dlp-summary?projectId=ContextHub");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        reads.SummaryProject.Should().Be("ContextHub");
        (await response.Content.ReadFromJsonAsync<ManagedFileDlpSummary>()).Should().Be(reads.Summary);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.EnumerateObject().Select(property => property.Name).Should()
            .BeEquivalentTo(new[] { "visibleLatestVersions", "quarantined", "needsRescan", "initialPending" });
    }

    [Fact]
    public void Dlp_summary_second_batch_translates_to_bounded_postgres_sql_with_only_needed_columns()
    {
        using var db = new MemoryDbContext(new DbContextOptionsBuilder<MemoryDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=dlp_translation_fixture", options => options.UseVector()).Options);
        var caller = new Actor(true);
        var service = new ManagedFileReadService(db, caller, null!);
        var batch = typeof(ManagedFileReadService).GetMethod("DlpSummaryBatch", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var query = (IQueryable)batch.Invoke(service,
            [caller.Current, "ContextHub", caller.Current.TenantId!.Value, Guid.NewGuid()])!;
        var sql = query.ToQueryString();

        sql.Should().Contain("ORDER BY").And.Contain("LIMIT").And.Contain(" > @").And.Contain("max(")
            .And.Contain("tenant_id").And.Contain("owner_user_id");
        var projection = sql[sql.IndexOf("SELECT", StringComparison.Ordinal)..sql.IndexOf("FROM", StringComparison.Ordinal)];
        projection.Should().Contain("file_asset_id").And.Contain("lifecycle").And.Contain("classification")
            .And.Contain("needs_rescan").And.Contain("last_scan_at")
            .And.NotContain("managed_object_id").And.NotContain("content_sha256").And.NotContain("scanner");
        db.Database.GetDbConnection().State.Should().Be(System.Data.ConnectionState.Closed);
        output.WriteLine(sql);
    }

    private static ManagedFileInventoryResult Row(Guid file, Guid version) => new(file, version, "Synthetic", "ContextHub", FileAssetState.Active,
        1, FileVersionLifecycle.Ready, FileClassification.Normal, 1, false, null, 0, null, 0, DateTimeOffset.UnixEpoch);
    internal static async Task<WebApplication> Host(IManagedFileReadService reads, bool readScope = true, IRequestActorAccessor? actor = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IManagedFileReadService>(reads);
        builder.Services.AddSingleton<IRequestActorAccessor>(actor ?? new Actor(readScope));
        builder.Services.AddAuthentication("synthetic").AddScheme<AuthenticationSchemeOptions, SyntheticAuthentication>("synthetic", _ => { });
        var app = builder.Build();
        app.MapGroup("/api/files").MapFileMetadataReadEndpoints(true);
        await app.StartAsync();
        return app;
    }
    private sealed class Actor(bool readScope) : IRequestActorAccessor
    {
        public ContextHubRequestActor Current { get; set; } = new(Guid.NewGuid(), Guid.NewGuid(), "synthetic", TenantUserRole.Member,
            readScope ? [SecurityScopes.MemoryRead] : [], ["ContextHub"], true);
    }
    private sealed class SyntheticAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity("synthetic")), "synthetic")));
    }
    private sealed class Reads : IManagedFileReadService
    {
        public bool CancelRead { get; set; }
        public int Calls { get; private set; }
        public (string, int, int) PageRequest { get; private set; }
        public ManagedFileNameSearchRequest? NameRequest { get; private set; }
        public (string, Guid, Guid) VersionRequest { get; private set; }
        public (string?, Guid, Guid, long?, int, int) FindingsRequest { get; private set; }
        public string? SummaryProject { get; private set; }
        public ManagedFileDlpSummary Summary { get; set; } = new(0, 0, 0, 0);
        public ManagedFileInventoryResult? Result { get; set; }
        public (string?, Guid, int, int) CanonicalRequest { get; private set; }
        public ManagedFileCanonicalTagPage? CanonicalTags { get; set; }
        public (string?, Guid, int, int) ParentRequest { get; private set; }
        public ManagedFileParentPage? Parents { get; set; }
        public Task<ManagedFileMetadataPage> ListAsync(string projectId, int limit, int offset, CancellationToken ct)
        { Calls++; if (CancelRead) throw new OperationCanceledException(); PageRequest = (projectId, limit, offset); return Task.FromResult(new ManagedFileMetadataPage([], limit, offset, false)); }
        public Task<ManagedFileMetadataPage> SearchByNameAsync(ManagedFileNameSearchRequest request, CancellationToken ct)
        {
            Calls++;
            if (CancelRead) throw new OperationCanceledException();
            NameRequest = request;
            return Task.FromResult(new ManagedFileMetadataPage([], request.Limit, request.Offset, false));
        }
        public Task<ManagedFileDlpSummary> GetDlpSummaryAsync(string? projectId, CancellationToken ct)
        { Calls++; if (CancelRead) throw new OperationCanceledException(); SummaryProject = projectId; return Task.FromResult(Summary); }
        public Task<ManagedFileInventoryResult?> GetAsync(string projectId, Guid fileId, CancellationToken ct)
        { Calls++; return Task.FromResult(Result); }
        public Task<ManagedFileMetadataPage?> ListVersionsAsync(string projectId, Guid fileId, int limit, int offset, CancellationToken ct)
        { Calls++; return Task.FromResult<ManagedFileMetadataPage?>(null); }
        public Task<ManagedFileParentPage?> ListParentsAsync(string? projectId, Guid fileId, int limit, int offset, CancellationToken ct)
        { Calls++; ParentRequest = (projectId, fileId, limit, offset); return Task.FromResult(Parents); }
        public Task<ManagedFileInventoryResult?> GetVersionAsync(string projectId, Guid fileId, Guid versionId, CancellationToken ct)
        { Calls++; VersionRequest = (projectId, fileId, versionId); return Task.FromResult(Result); }
        public Task<ManagedFileSecurityFindingsPage?> GetSecurityFindingsAsync(string? projectId, Guid fileId, Guid versionId,
            long? classificationRevision, int limit, int offset, CancellationToken ct)
        {
            Calls++;
            FindingsRequest = (projectId, fileId, versionId, classificationRevision, limit, offset);
            return Task.FromResult<ManagedFileSecurityFindingsPage?>(null);
        }
        public Task<ManagedFileCanonicalTagPage?> ListCanonicalTagsAsync(string? projectId, Guid fileId, int limit, int offset, CancellationToken ct)
        { Calls++; if (CancelRead) throw new OperationCanceledException(); CanonicalRequest = (projectId, fileId, limit, offset); return Task.FromResult(CanonicalTags); }
    }
}

public sealed class ManagedFileDlpSummaryPostgresTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Parent_lineage_pages_only_active_same_owner_targets_authorized_at_both_ends()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var key = Guid.NewGuid().ToString("N");
        var project = "parents-" + key;
        var tenant = new Tenant { Slug = project, DisplayName = "Parent lineage fixture" };
        var foreignTenant = new Tenant { Slug = "foreign-" + key, DisplayName = "Parent lineage foreign fixture" };
        db.Tenants.AddRange(tenant, foreignTenant);
        await db.SaveChangesAsync();
        var owner = new TenantUser { TenantId = tenant.Id, Username = "parent-owner", Role = TenantUserRole.Admin };
        var otherOwner = new TenantUser { TenantId = tenant.Id, Username = "parent-other-owner" };
        var foreignOwner = new TenantUser { TenantId = foreignTenant.Id, Username = "parent-foreign-owner" };
        db.TenantUsers.AddRange(owner, otherOwner, foreignOwner);
        await db.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow;
        var storage = new ManagedObject
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = project,
            State = ManagedObjectState.Ready,
            StorageId = key + key,
            PlaintextLength = 1,
            ChunkSize = 65536,
            ChunkCount = 1,
            KeyId = "fixture",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            CreatedAt = now,
            UpdatedAt = now,
            StagedUntil = now
        };
        db.ManagedObjects.Add(storage);
        FileAsset AddFile(TenantUser fileOwner, string name, string? fileProject = null, bool deleted = false)
        {
            var asset = new FileAsset
            {
                Id = Guid.ParseExact("a" + Guid.NewGuid().ToString("N")[1..], "N"),
                TenantId = fileOwner.TenantId,
                OwnerUserId = fileOwner.Id,
                ProjectId = fileProject ?? project,
                LogicalFileName = name,
                NormalizedFileName = name,
                State = FileAssetState.Active,
                CreatedByActorId = "lineage-fixture",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.FileAssets.Add(asset);
            db.FileVersions.Add(new FileVersion
            {
                FileAsset = asset,
                ManagedObject = storage,
                VersionNumber = 1,
                ContentSha256 = new string('a', 64),
                DeduplicationScopeKey = name,
                Lifecycle = deleted ? FileVersionLifecycle.LogicalDeleted : FileVersionLifecycle.Ready,
                Classification = FileClassification.Normal,
                CreatedAt = now,
                UpdatedAt = now
            });
            return asset;
        }

        var child = AddFile(owner, "child");
        var denied = AddFile(owner, "denied");
        var first = AddFile(owner, "first");
        var second = AddFile(owner, "second");
        var foreignProject = AddFile(owner, "foreign-project", "other-" + project);
        var ownerMismatch = AddFile(otherOwner, "foreign-owner");
        var tenantMismatch = AddFile(foreignOwner, "foreign-tenant");
        var removed = AddFile(owner, "deleted-version", deleted: true);
        var slot = 0;
        void AddEdge(string target, string? edgeProject = null, FileRelationKind kind = FileRelationKind.ParentFile)
        {
            db.FileRelations.Add(new FileRelation
            {
                Id = Guid.Parse($"{key[..8]}-0000-0000-0000-{++slot:D12}"),
                FileAsset = child,
                Kind = kind,
                TargetProjectId = edgeProject ?? project,
                TargetId = target,
                Purpose = "private-fixture",
                CreatedAt = now
            });
        }

        for (var index = 0; index < 103; index++) AddEdge($"invalid:{index}");
        foreach (var file in new[] { denied, child, foreignProject, ownerMismatch, tenantMismatch, removed })
            AddEdge(file.Id.ToString("D"));
        AddEdge(second.Id.ToString("D"), "other-" + project);
        AddEdge(first.Id.ToString("D"));
        AddEdge(first.Id.ToString("D").ToUpperInvariant(), project.ToUpperInvariant());
        AddEdge(second.Id.ToString("D"));
        AddEdge("opaque-alias", kind: FileRelationKind.Alias);
        await db.SaveChangesAsync();

        var actor = new SummaryActor(new(tenant.Id, owner.Id, owner.Username, TenantUserRole.Admin, [SecurityScopes.MemoryRead], [project], true));
        var rights = new MetadataRights(denied.Id);
        await using var app = await ManagedFileReadEndpointTests.Host(new ManagedFileReadService(db, actor, rights), actor: actor);
        using var client = app.GetTestClient();
        string Parents(Guid id, int offset = 0) => $"/api/files/{id:D}/parents?projectId={project.ToUpperInvariant()}&limit=1&offset={offset}";
        (await client.GetFromJsonAsync<ManagedFileParentPage>(Parents(child.Id)))
            .Should().BeEquivalentTo(new ManagedFileParentPage(child.Id, project, 1, 0, true, [first.Id]));
        (await client.GetFromJsonAsync<ManagedFileParentPage>(Parents(child.Id, 1)))
            .Should().BeEquivalentTo(new ManagedFileParentPage(child.Id, project, 1, 1, false, [second.Id]));
        (await client.GetFromJsonAsync<ManagedFileParentPage>(Parents(child.Id, 2)))
            .Should().BeEquivalentTo(new ManagedFileParentPage(child.Id, project, 1, 2, false, []));
        foreach (var hidden in new[] { denied.Id, tenantMismatch.Id, Guid.NewGuid() })
        {
            using var missing = await client.GetAsync(Parents(hidden));
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
            missing.Headers.CacheControl!.NoStore.Should().BeTrue();
            (await missing.Content.ReadAsStringAsync()).Should().BeEmpty();
        }
        using var defaultProject = await client.GetAsync($"/api/files/{child.Id:D}/parents?projectId=default");
        defaultProject.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var detail = await client.GetFromJsonAsync<ManagedFileInventoryResult>($"/api/files/{child.Id:D}?projectId={project}");
        detail!.RelationCount.Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Name_inventory_search_matches_literal_names_before_authorized_visible_paging()
    {
        var factory = environment.GetFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var security = services.GetRequiredService<ITenantSecurityService>();
        var suffix = Guid.NewGuid().ToString("N");
        var project = $"name-search-{suffix}";
        var otherProject = $"name-other-{suffix}";
        var tenant = new Tenant { Slug = project, DisplayName = "Name search fixture" };
        var foreignTenant = new Tenant { Slug = $"name-foreign-{suffix}", DisplayName = "Name search foreign fixture" };
        var owner = new TenantUser { TenantId = tenant.Id, Username = "name-search-owner", Role = TenantUserRole.Member };
        var otherOwner = new TenantUser { TenantId = tenant.Id, Username = "name-search-other", Role = TenantUserRole.Member };
        var foreignOwner = new TenantUser { TenantId = foreignTenant.Id, Username = "name-search-foreign", Role = TenantUserRole.Member };
        db.Tenants.AddRange(tenant, foreignTenant);
        await db.SaveChangesAsync();
        db.TenantUsers.AddRange(owner, otherOwner, foreignOwner);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        var storageByScope = new Dictionary<(Guid? OwnerId, string Project), ManagedObject>();
        FileAsset AddFile(TenantUser fileOwner, string fileProject, string name, int seconds, bool deleted = false)
        {
            var asset = new FileAsset
            {
                TenantId = fileOwner.TenantId,
                OwnerUserId = fileOwner.Id,
                ProjectId = fileProject,
                LogicalFileName = name,
                NormalizedFileName = name.ToLowerInvariant(),
                State = deleted ? FileAssetState.LogicalDeleted : FileAssetState.Active,
                DeletedAt = deleted ? now : null,
                CreatedByActorId = "name-search-fixture",
                CreatedAt = now.AddMinutes(-10),
                UpdatedAt = now.AddSeconds(seconds)
            };
            db.FileAssets.Add(asset);
            return asset;
        }

        FileVersion AddVersion(FileAsset asset, int number = 1, FileVersionLifecycle lifecycle = FileVersionLifecycle.Ready)
        {
            var key = (OwnerId: asset.OwnerUserId, Project: asset.ProjectId!);
            if (!storageByScope.TryGetValue(key, out var storage))
            {
                storage = new ManagedObject
                {
                    TenantId = asset.TenantId,
                    OwnerUserId = asset.OwnerUserId,
                    ProjectId = key.Project,
                    StorageId = suffix + Guid.NewGuid().ToString("N"),
                    State = ManagedObjectState.Ready,
                    PlaintextLength = 1,
                    ChunkSize = 65536,
                    ChunkCount = 1,
                    KeyId = "fixture-metadata-only",
                    WrappedDek = new byte[32],
                    WrapNonce = new byte[12],
                    WrapTag = new byte[16],
                    CreatedAt = now,
                    UpdatedAt = now,
                    StagedUntil = now
                };
                storageByScope.Add(key, storage);
                db.ManagedObjects.Add(storage);
            }
            var version = new FileVersion
            {
                FileAsset = asset,
                ManagedObject = storage,
                VersionNumber = number,
                ContentSha256 = new string('a', 64),
                DeduplicationScopeKey = $"{asset.Id:D}:{number}",
                Lifecycle = lifecycle,
                Classification = lifecycle == FileVersionLifecycle.Quarantined ? FileClassification.Quarantined : FileClassification.Restricted,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.FileVersions.Add(version);
            return version;
        }

        var newest = AddVersion(AddFile(owner, project, @"ReportX_Y\Quarter.txt", 0));
        for (var index = 1; index <= 102; index++)
            AddVersion(AddFile(owner, project, $"unrelated-{index}.txt", -index));
        AddVersion(AddFile(owner, project, @"Report%XX\Quarter.txt", -103));
        AddVersion(AddFile(owner, project, @"Report%_Quarter.txt", -104));
        var hiddenFirst = AddFile(owner, project, @"Hidden REPORT%_\Quarter.txt", -110);
        AddVersion(hiddenFirst);
        var first = AddFile(owner, project, @"First REPORT%_\Quarter.txt", -111);
        AddVersion(first);
        var latest = AddVersion(first, 2, FileVersionLifecycle.Quarantined);
        AddVersion(first, 3, FileVersionLifecycle.LogicalDeleted);
        var second = AddVersion(AddFile(owner, project, @"Second report%_\quarter.txt", -112));
        var third = AddVersion(AddFile(owner, project, @"Third report%_\quarter.txt", -113));
        var hiddenLast = AddFile(owner, project, @"Hidden tail report%_\quarter.txt", -114);
        AddVersion(hiddenLast);
        AddVersion(AddFile(owner, project, @"Deleted report%_\quarter.txt", -105, deleted: true));
        AddVersion(AddFile(owner, otherProject, @"Other project report%_\quarter.txt", -106));
        AddVersion(AddFile(otherOwner, project, @"Other owner report%_\quarter.txt", -107));
        AddVersion(AddFile(foreignOwner, project, @"Foreign tenant report%_\quarter.txt", -108));
        await db.SaveChangesAsync();

        services.GetRequiredService<IRequestActorAccessor>().Current =
            new(tenant.Id, owner.Id, owner.Username, TenantUserRole.Member,
                [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [project], true);
        var foundation = services.GetRequiredService<IPlatformFoundationStore>();
        var principal = owner.Id.ToString("D");
        await foundation.UpsertExplicitGrantAsync(
            new(null, project, principal, "metadata", AuthorizationEffect.Allow, "synthetic project metadata grant", 0), default);
        foreach (var denied in new[] { hiddenFirst, hiddenLast })
            await foundation.UpsertExplicitGrantAsync(new(null, project, principal, "metadata", AuthorizationEffect.Deny,
                "synthetic file metadata denial", 0, "File", denied.Id.ToString("D")), default);

        var token = await security.CreateTokenAsync(
            new(owner.TenantId, owner.Id, "synthetic file-name search", Scopes: [SecurityScopes.MemoryRead], AllowedProjectIds: [project]), default);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.PlainToken);
        const string term = @"  rEpOrT%_\qUaRtEr  ";
        var firstPage = await ReadPageAsync(term, offset: 0, limit: 2);
        firstPage.Items.Select(file => file.FileVersionId).Should().Equal(latest.Id, second.Id);
        firstPage.Items[0].Classification.Should().Be(FileClassification.Quarantined);
        firstPage.HasMore.Should().BeTrue();

        var lastPage = await ReadPageAsync(term, offset: 2, limit: 2);
        lastPage.Items.Select(file => file.FileVersionId).Should().Equal(third.Id);
        lastPage.Offset.Should().Be(2);
        lastPage.HasMore.Should().BeFalse();
        (await ReadPageAsync(term, offset: 3, limit: 2)).Items.Should().BeEmpty();
        (await ReadPageAsync("no-synthetic-result", offset: 0, limit: 2)).HasMore.Should().BeFalse();

        foreach (var invalid in new[]
        {
            new ManagedFileNameSearchRequest(project, "  "),
            new ManagedFileNameSearchRequest(project, new string('x', 251)),
            new ManagedFileNameSearchRequest(project, "invalid\0name"),
            new ManagedFileNameSearchRequest("DeFaUlT", term),
            new ManagedFileNameSearchRequest("*", term),
            new ManagedFileNameSearchRequest(" ", term)
        })
        {
            using var response = await client.PostAsJsonAsync("/api/files/inventory/search", invalid);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
        }

        using var forbidden = await client.PostAsJsonAsync("/api/files/inventory/search", new ManagedFileNameSearchRequest(otherProject, term));
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var legacy = await client.GetAsync($"/api/files/inventory?projectId={project}&limit=1");
        legacy.StatusCode.Should().Be(HttpStatusCode.OK);
        (await legacy.Content.ReadFromJsonAsync<ManagedFileMetadataPage>())!.Items.Select(file => file.FileVersionId).Should().Equal(newest.Id);

        async Task<ManagedFileMetadataPage> ReadPageAsync(string name, int offset, int limit)
        {
            using var response = await client.PostAsJsonAsync("/api/files/inventory/search",
                new ManagedFileNameSearchRequest(project.ToUpperInvariant(), name, limit, offset));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var json = await response.Content.ReadAsStringAsync();
            json.Should().NotContain("contentSha256").And.NotContain("storageId");
            return (await response.Content.ReadFromJsonAsync<ManagedFileMetadataPage>())!;
        }
    }

    [DockerRequiredFact]
    public async Task Dlp_summary_counts_only_authorized_latest_versions_across_postgres_batches()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var suffix = Guid.NewGuid().ToString("N");
        var projectId = "dlp-summary-" + suffix;
        var otherProject = "other-dlp-" + suffix;
        var tenant = new Tenant { Slug = "dlp-" + suffix, DisplayName = "DLP monitor fixture" };
        var foreignTenant = new Tenant { Slug = "dlp-foreign-" + suffix, DisplayName = "Foreign tenant fixture" };
        var owner = new TenantUser { TenantId = tenant.Id, Username = "owner" };
        var anotherOwner = new TenantUser { TenantId = tenant.Id, Username = "another-owner" };
        var foreignOwner = new TenantUser { TenantId = foreignTenant.Id, Username = "foreign-owner" };
        db.Tenants.AddRange(tenant, foreignTenant);
        await db.SaveChangesAsync();
        db.TenantUsers.AddRange(owner, anotherOwner, foreignOwner);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        var storage = new ManagedObject
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = projectId,
            StorageId = suffix + suffix,
            State = ManagedObjectState.Ready,
            PlaintextLength = 1,
            ChunkSize = 65536,
            ChunkCount = 1,
            KeyId = "fixture-metadata-only",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            CreatedAt = now,
            UpdatedAt = now,
            StagedUntil = now
        };
        db.ManagedObjects.Add(storage);

        FileAsset AddFile(TenantUser fileOwner, string project, bool deleted = false)
        {
            var name = $"synthetic-{Guid.NewGuid():N}";
            var file = new FileAsset
            {
                TenantId = fileOwner.TenantId,
                OwnerUserId = fileOwner.Id,
                ProjectId = project,
                LogicalFileName = name,
                NormalizedFileName = name,
                State = deleted ? FileAssetState.LogicalDeleted : FileAssetState.Active,
                DeletedAt = deleted ? now : null,
                CreatedByActorId = "dlp-fixture",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.FileAssets.Add(file);
            return file;
        }

        void AddVersion(FileAsset file, FileVersionLifecycle life, bool rescan = false, bool assessed = false, int number = 1)
        {
            db.FileVersions.Add(new FileVersion
            {
                FileAsset = file,
                ManagedObject = storage,
                VersionNumber = number,
                ContentSha256 = new string('a', 64),
                DeduplicationScopeKey = $"{file.Id:D}:{number}",
                Lifecycle = life,
                Classification = life == FileVersionLifecycle.Quarantined ? FileClassification.Quarantined : FileClassification.Restricted,
                NeedsRescan = rescan,
                LastScanAt = assessed ? now : null,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        for (var index = 0; index < 101; index++)
        {
            AddVersion(AddFile(owner, projectId), FileVersionLifecycle.Ready);
        }
        AddVersion(AddFile(owner, projectId), FileVersionLifecycle.IntegrityVerified, rescan: true);
        AddVersion(AddFile(owner, projectId), FileVersionLifecycle.NeedsRescan, rescan: true, assessed: true);
        AddVersion(AddFile(owner, projectId), FileVersionLifecycle.Quarantined, rescan: true, assessed: true);
        var history = AddFile(owner, projectId);
        AddVersion(history, FileVersionLifecycle.Quarantined);
        AddVersion(history, FileVersionLifecycle.Ready, number: 2);
        AddVersion(history, FileVersionLifecycle.LogicalDeleted, rescan: true, number: 3);
        AddVersion(AddFile(owner, projectId), FileVersionLifecycle.LogicalDeleted, rescan: true);
        AddVersion(AddFile(owner, projectId, deleted: true), FileVersionLifecycle.Quarantined);
        var denied = AddFile(owner, projectId);
        AddVersion(denied, FileVersionLifecycle.Quarantined);
        AddVersion(AddFile(anotherOwner, projectId), FileVersionLifecycle.Quarantined);
        AddVersion(AddFile(foreignOwner, projectId), FileVersionLifecycle.Quarantined);
        AddVersion(AddFile(owner, otherProject), FileVersionLifecycle.Quarantined);
        await db.SaveChangesAsync();

        var actor = new SummaryActor(new(tenant.Id, owner.Id, owner.Username, TenantUserRole.Member,
            [SecurityScopes.MemoryRead], [projectId], true));
        var rights = new MetadataRights(denied.Id);
        await using var app = await ManagedFileReadEndpointTests.Host(new ManagedFileReadService(db, actor, rights), actor: actor);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"/api/files/dlp-summary?projectId={projectId.ToUpperInvariant()}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadFromJsonAsync<ManagedFileDlpSummary>()).Should().Be(new ManagedFileDlpSummary(105, 1, 3, 1));
        rights.EvaluatedFileIds.Should().OnlyHaveUniqueItems().And.HaveCount(106).And.Contain(denied.Id);

        foreach (var invalidScope in new[] { "", "?projectId=%20", "?projectId=%2A", "?projectId=DeFaUlT" })
        {
            using var invalid = await client.GetAsync("/api/files/dlp-summary" + invalidScope);
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            invalid.Headers.CacheControl!.NoStore.Should().BeTrue();
        }

        rights.CancelAfter = rights.EvaluatedFileIds.Count + 2;
        using var incomplete = await client.GetAsync($"/api/files/dlp-summary?projectId={projectId}");
        incomplete.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await incomplete.Content.ReadAsStringAsync()).Should().Contain("MetadataReadIncomplete").And.NotContain("visibleLatestVersions");
    }

    [DockerRequiredFact]
    public async Task Canonical_tags_read_only_active_owned_file_bindings_and_never_fall_back_to_an_older_ready_version()
    {
        await using var scope = environment.GetFactory().Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var suffix = Guid.NewGuid().ToString("N");
        var project = "file-tags-" + suffix;
        var foreignProject = "other-" + project;
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Slug = project, DisplayName = "File tag fixture" };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        var owner = new TenantUser { TenantId = tenant.Id, Username = "owner" };
        var otherOwner = new TenantUser { TenantId = tenant.Id, Username = "other-owner" };
        db.TenantUsers.AddRange(owner, otherOwner);
        await db.SaveChangesAsync();
        var storage = new ManagedObject
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = project,
            State = ManagedObjectState.Ready,
            StorageId = suffix + suffix,
            PlaintextLength = 1,
            ChunkSize = 65536,
            ChunkCount = 1,
            KeyId = "fixture",
            WrappedDek = new byte[32],
            WrapNonce = new byte[12],
            WrapTag = new byte[16],
            CreatedAt = now,
            UpdatedAt = now,
            StagedUntil = now
        };
        db.ManagedObjects.Add(storage);
        FileAsset AddAsset(TenantUser fileOwner, string name)
        {
            var asset = new FileAsset
            {
                TenantId = tenant.Id,
                OwnerUserId = fileOwner.Id,
                ProjectId = project,
                State = FileAssetState.Active,
                LogicalFileName = name,
                NormalizedFileName = name,
                CreatedByActorId = "file-tag-fixture",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.FileAssets.Add(asset);
            return asset;
        }
        FileVersion AddVersion(FileAsset asset, int number, FileClassification classification)
        {
            var version = new FileVersion
            {
                FileAsset = asset,
                ManagedObject = storage,
                VersionNumber = number,
                ContentType = "text/plain",
                ContentSha256 = new string('b', 64),
                DeduplicationScopeKey = $"{asset.Id:D}:{number}",
                Classification = classification,
                SearchProjectionAllowed = classification == FileClassification.Normal,
                Lifecycle = classification == FileClassification.Quarantined ? FileVersionLifecycle.Quarantined : FileVersionLifecycle.Ready,
                CreatedAt = now,
                UpdatedAt = now,
                LastScanAt = now
            };
            db.FileVersions.Add(version);
            return version;
        }
        var file = AddAsset(owner, "synthetic-normal.txt");
        var denied = AddAsset(owner, "synthetic-denied.txt");
        var foreign = AddAsset(otherOwner, "synthetic-other-owner.txt");
        var previous = AddVersion(file, 1, FileClassification.Normal);
        AddVersion(denied, 1, FileClassification.Normal);
        AddVersion(foreign, 1, FileClassification.Normal);
        await db.SaveChangesAsync();

        var bindings = new List<CanonicalTagBinding>();
        void AddTag(string name, Guid? tagOwner = null, Guid? bindingOwner = null, string? tagProject = null,
            CanonicalTagStatus tagStatus = CanonicalTagStatus.Active, string bindingStatus = "Active", Guid? resource = null)
        {
            var tag = new CanonicalTagDefinition
            {
                TenantId = tenant.Id,
                OwnerUserId = tagOwner ?? owner.Id,
                ProjectId = tagProject ?? project,
                CanonicalName = name,
                NormalizedName = name.ToLowerInvariant(),
                Status = tagStatus,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.CanonicalTagDefinitions.Add(tag);
            bindings.Add(new CanonicalTagBinding
            {
                TenantId = tenant.Id,
                OwnerUserId = bindingOwner ?? owner.Id,
                DefinitionId = tag.Id,
                ProjectId = project.ToUpperInvariant(),
                ResourceType = "File",
                ResourceId = (resource ?? file.Id).ToString("D"),
                Status = bindingStatus,
                EvidenceRef = "internal-fixture",
                CreatedAt = now
            });
        }
        AddTag("Alpha");
        AddTag("Beta");
        AddTag("Wrong definition owner", tagOwner: otherOwner.Id);
        AddTag("Wrong binding owner", bindingOwner: otherOwner.Id);
        AddTag("Wrong definition project", tagProject: foreignProject);
        AddTag("Inactive definition", tagStatus: CanonicalTagStatus.Deprecated);
        AddTag("Removed binding", bindingStatus: "Removed");
        AddTag("Version id only", resource: previous.Id);
        await db.SaveChangesAsync();
        db.CanonicalTagBindings.AddRange(bindings);
        await db.SaveChangesAsync();

        var actor = new SummaryActor(new(tenant.Id, owner.Id, owner.Username, TenantUserRole.Admin,
            [SecurityScopes.MemoryRead], [project], true));
        var rights = new MetadataRights(denied.Id);
        await using var app = await ManagedFileReadEndpointTests.Host(new ManagedFileReadService(db, actor, rights), actor: actor);
        using var client = app.GetTestClient();
        string PathFor(Guid fileId) => $"/api/files/{fileId:D}/canonical-tags?projectId={project.ToUpperInvariant()}&limit=1";
        var first = await client.GetFromJsonAsync<ManagedFileCanonicalTagPage>(PathFor(file.Id));
        first!.Items.Should().ContainSingle().Which.Name.Should().Be("Alpha");
        first.HasMore.Should().BeTrue();
        var second = await client.GetFromJsonAsync<ManagedFileCanonicalTagPage>(PathFor(file.Id) + "&offset=1");
        second!.Items.Should().ContainSingle().Which.Name.Should().Be("Beta");
        second.HasMore.Should().BeFalse();
        foreach (var hidden in new[] { denied.Id, foreign.Id, Guid.NewGuid() })
        {
            using var missing = await client.GetAsync(PathFor(hidden));
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
            missing.Headers.CacheControl!.NoStore.Should().BeTrue();
            (await missing.Content.ReadAsStringAsync()).Should().BeEmpty();
        }

        var latest = AddVersion(file, 2, FileClassification.Quarantined);
        await db.SaveChangesAsync();
        (await client.GetAsync(PathFor(file.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await db.FileVersions.Where(version => version.Id == latest.Id).ExecuteUpdateAsync(update => update
            .SetProperty(version => version.Classification, FileClassification.Normal)
            .SetProperty(version => version.Lifecycle, FileVersionLifecycle.Ready)
            .SetProperty(version => version.SearchProjectionAllowed, true)
            .SetProperty(version => version.NeedsRescan, true));
        (await client.GetAsync(PathFor(file.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/files/{file.Id:D}/canonical-tags?projectId=default")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private sealed class SummaryActor(ContextHubRequestActor actor) : IRequestActorAccessor
    {
        public ContextHubRequestActor Current { get; set; } = actor;
    }

    private sealed class MetadataRights(Guid denied) : IPlatformFoundationStore
    {
        public List<Guid> EvaluatedFileIds { get; } = [];
        public int? CancelAfter { get; set; }

        public Task<EffectiveRightsResult> EvaluateAsync(string projectId, string principalId, IReadOnlyList<string> rights,
            string? resourceType, string? resourceId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (EvaluatedFileIds.Count == CancelAfter) throw new OperationCanceledException();
            rights.Should().Equal("metadata");
            resourceType.Should().Be("File");
            var fileId = Guid.Parse(resourceId!);
            EvaluatedFileIds.Add(fileId);
            return Task.FromResult(new EffectiveRightsResult(projectId, principalId, new SecurityRevisionVector(1, 1, 1, 1),
                [new("metadata", fileId != denied, "Resource", [], "fixture")]));
        }

        public Task<AuthorizationTopologyEdge> UpsertTopologyEdgeAsync(TopologyEdgeUpsertRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<AuthorizationRule> UpsertPolicyAsync(AuthorizationRuleUpsertRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<AuthorizationRule> UpsertExplicitGrantAsync(AuthorizationRuleUpsertRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<CanonicalTagSuggestion> SuggestTagAsync(CanonicalTagSuggestionRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
