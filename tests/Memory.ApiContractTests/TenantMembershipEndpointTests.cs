using System.Collections;
using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.McpServer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class TenantMembershipEndpointTests
{
    private const string ListPath = "/api/security/tenants";
    private const string BootstrapToken = "synthetic-bootstrap-credential";
    private const string AdminToken = "synthetic-ordinary-admin-credential";
    private const string ScopedMemberToken = "synthetic-scoped-member-credential";

    [Fact]
    public async Task Tenant_admin_reads_apply_the_tenant_scope_before_paging()
    {
        var fixture = new Fixture();
        await using var app = await fixture.StartAsync();
        using var direct = app.GetTestClient();
        direct.DefaultRequestHeaders.Authorization = new("Bearer", AdminToken);

        // The foreign tenant sorts first and can never displace the tenant's own row.
        var own = await direct.GetFromJsonAsync<TenantResult[]>($"{ListPath}?limit=1&includeArchived=true");
        own.Should().ContainSingle().Which.Id.Should().Be(fixture.OwnTenant.Id);
        var members = await direct.GetFromJsonAsync<TenantUserResult[]>(Members(fixture.OwnTenant.Id));
        members.Should().HaveCount(3).And.OnlyContain(user => user.TenantId == fixture.OwnTenant.Id);
        (await direct.GetAsync(Members(fixture.ForeignTenant.Id))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await direct.GetAsync(Members(Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Delegated_reads_always_use_the_database_role_and_tenant()
    {
        var fixture = new Fixture();
        await using var app = await fixture.StartAsync();
        using var client = app.GetTestClient();

        var adminTenants = await SendAsAsync(client, ListPath, fixture.Admin);
        adminTenants.StatusCode.Should().Be(HttpStatusCode.OK);
        var visible = await adminTenants.Content.ReadFromJsonAsync<TenantResult[]>();
        visible.Should().ContainSingle().Which.Id.Should().Be(fixture.OwnTenant.Id);
        (await SendAsAsync(client, Members(fixture.OwnTenant.Id), fixture.Admin)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsAsync(client, Members(fixture.ForeignTenant.Id), fixture.Admin)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        foreach (var member in fixture.Members)
        {
            (await SendAsAsync(client, ListPath, member)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await SendAsAsync(client, Members(fixture.OwnTenant.Id), member)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Member_delegation_keeps_file_scopes_without_inheriting_privileged_service_scopes()
    {
        var fixture = new Fixture();
        await using var app = await fixture.StartAsync();
        using var client = app.GetTestClient();

        using var ownFile = await SendAsAsync(client, "/fixture/file-management", fixture.Members[0]);
        ownFile.StatusCode.Should().Be(HttpStatusCode.OK);
        var actor = await ownFile.Content.ReadFromJsonAsync<JsonElement>();
        actor.GetProperty("tenantId").GetGuid().Should().Be(fixture.OwnTenant.Id);
        actor.GetProperty("userId").GetGuid().Should().Be(fixture.Members[0].Id);
        actor.GetProperty("isAdmin").GetBoolean().Should().BeFalse();
        actor.GetProperty("scopes").EnumerateArray().Select(value => value.GetString()).Should().BeEquivalentTo(
            new[] { SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.TokenManage });
        (await SendAsAsync(client, "/fixture/file-security", fixture.Members[0])).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SendAsAsync(client, "/fixture/file-security", fixture.Admin)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Direct_member_tokens_cannot_use_privileged_scopes_or_delegate_despite_legacy_token_contents()
    {
        var fixture = new Fixture();
        await using var app = await fixture.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", ScopedMemberToken);

        using var ownFile = await client.GetAsync("/fixture/file-management");
        ownFile.StatusCode.Should().Be(HttpStatusCode.OK);
        var actor = await ownFile.Content.ReadFromJsonAsync<JsonElement>();
        actor.GetProperty("isAdmin").GetBoolean().Should().BeFalse();
        actor.GetProperty("scopes").EnumerateArray().Select(value => value.GetString()).Should().BeEquivalentTo(
            new[] { SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SkillsRead });
        (await client.GetAsync("/fixture/file-security")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var delegation = new HttpRequestMessage(HttpMethod.Get, "/fixture/file-management");
        delegation.Headers.Add(ContextHubActAsHeaders.TenantId, fixture.Admin.TenantId.ToString("D"));
        delegation.Headers.Add(ContextHubActAsHeaders.UserId, fixture.Admin.Id.ToString("D"));
        (await client.SendAsync(delegation)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Member_project_access_preserves_token_scope_and_honors_durable_tenant_denials(bool delegated)
    {
        var fixture = new Fixture();
        await using var app = await fixture.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", ScopedMemberToken);

        foreach (var (project, read, write) in new[]
        {
            ("open", HttpStatusCode.OK, HttpStatusCode.OK),
            ("READ-only", HttpStatusCode.OK, HttpStatusCode.Forbidden),
            ("denied", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden),
            ("foreign-denial", HttpStatusCode.OK, HttpStatusCode.OK),
            ("outside-token", delegated ? HttpStatusCode.OK : HttpStatusCode.Forbidden,
               delegated ? HttpStatusCode.OK : HttpStatusCode.Forbidden)
        })
        {
            (await ReadAsync(project, false)).StatusCode.Should().Be(read, project);
            (await ReadAsync(project, true)).StatusCode.Should().Be(write, project);
        }

        Task<HttpResponseMessage> ReadAsync(string project, bool write)
        {
            var uri = $"/fixture/file-project/{project}?write={write}";
            return delegated ? SendAsAsync(client, uri, fixture.Members[0]) : client.GetAsync(uri);
        }
    }

    [Fact]
    public async Task Direct_bootstrap_read_preserves_initialization_but_no_other_credential_confers_that_access()
    {
        var fixture = new Fixture();
        await using var app = await fixture.StartAsync();
        using var client = app.GetTestClient();
        (await client.GetAsync(ListPath)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        client.DefaultRequestHeaders.Authorization = new("Bearer", ScopedMemberToken);
        (await client.GetAsync(ListPath)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(Members(fixture.OwnTenant.Id))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        client.DefaultRequestHeaders.Authorization = new("Bearer", BootstrapToken);
        var tenants = Assert.IsType<TenantResult[]>(await client.GetFromJsonAsync<TenantResult[]>(ListPath));
        tenants.Select(tenant => tenant.Id).Should().BeEquivalentTo(new[] { fixture.ForeignTenant.Id, fixture.OwnTenant.Id });
        var members = await client.GetFromJsonAsync<TenantUserResult[]>(Members(fixture.ForeignTenant.Id));
        members.Should().ContainSingle().Which.TenantId.Should().Be(fixture.ForeignTenant.Id);
    }

    [Fact]
    public async Task Invitation_mode_blocks_direct_member_creation_and_keeps_bootstrap_initialization()
    {
        var fixture = new Fixture();
        await using var app = await fixture.StartAsync(invitationsEnabled: true);
        using var client = app.GetTestClient();
        var member = new TenantUserCreateBody("invited-member", "Invited member");

        using var delegated = await SendAsAsync(client, Members(fixture.OwnTenant.Id), fixture.Admin, HttpMethod.Post, member);
        delegated.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminToken);
        using var direct = await client.PostAsJsonAsync(Members(fixture.OwnTenant.Id), member);
        direct.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fixture.Data.SaveCount.Should().Be(0);
        fixture.Data.AuditEvents.Should().BeEmpty();

        client.DefaultRequestHeaders.Authorization = new("Bearer", BootstrapToken);
        using var initialization = await client.PostAsJsonAsync(Members(fixture.OwnTenant.Id),
            new TenantUserCreateBody("bootstrap-owner", "Bootstrap owner", Role: TenantUserRole.Owner));
        initialization.StatusCode.Should().Be(HttpStatusCode.OK);
        fixture.Data.SaveCount.Should().Be(1);
    }

    [Fact]
    public async Task Same_tenant_admin_creates_and_edits_a_member_and_preserves_audit_and_cache_writes()
    {
        var fixture = new Fixture();
        await using var app = await fixture.StartAsync();
        using var client = app.GetTestClient();

        using var createdResponse = await SendAsAsync(client, Members(fixture.OwnTenant.Id), fixture.Admin, HttpMethod.Post,
            new TenantUserCreateBody("new-member", "New member", Password: "synthetic-created-password"));
        createdResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var created = Assert.IsType<TenantUserResult>(await createdResponse.Content.ReadFromJsonAsync<TenantUserResult>());
        created.TenantId.Should().Be(fixture.OwnTenant.Id);

        using var updatedResponse = await SendAsAsync(client, UserPath(created.Id), fixture.Admin, HttpMethod.Patch,
            new TenantUserUpdateBody(DisplayName: "Updated member", Password: "synthetic-updated-password"));
        updatedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = Assert.IsType<TenantUserResult>(await updatedResponse.Content.ReadFromJsonAsync<TenantUserResult>());
        updated.Id.Should().Be(created.Id);
        updated.TenantId.Should().Be(fixture.OwnTenant.Id);
        updated.DisplayName.Should().Be("Updated member");

        fixture.Data.SaveCount.Should().Be(2);
        fixture.Cache.SecurityIncrements.Should().Be(1);
        fixture.Data.AuditEvents.Select(audit => audit.Outcome).Should().Equal("Succeeded", "Updated");
        fixture.Data.AuditEvents.Should().OnlyContain(audit => audit.TenantId == fixture.OwnTenant.Id);
    }

    [Fact]
    public async Task Member_and_out_of_tenant_writes_have_no_membership_side_effects_or_existence_signal()
    {
        var fixture = new Fixture();
        await using var app = await fixture.StartAsync();
        using var client = app.GetTestClient();
        var candidate = new TenantUserCreateBody("new-member", "New member");
        var update = new TenantUserUpdateBody(DisplayName: "Updated member");
        var absentId = Guid.NewGuid();

        using var memberCreate = await SendAsAsync(client, Members(fixture.OwnTenant.Id), fixture.Members[0], HttpMethod.Post, candidate);
        using var memberEdit = await SendAsAsync(client, UserPath(fixture.Members[1].Id), fixture.Members[0], HttpMethod.Patch, update);
        memberCreate.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        memberEdit.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        foreach (var tenantId in new[] { fixture.ForeignTenant.Id, absentId })
        {
            using var denied = await SendAsAsync(client, Members(tenantId), fixture.Admin, HttpMethod.Post, candidate);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using var foreign = await SendAsAsync(client, UserPath(fixture.BootstrapOwner.Id), fixture.Admin, HttpMethod.Patch, update);
        using var absent = await SendAsAsync(client, UserPath(absentId), fixture.Admin, HttpMethod.Patch, update);
        foreign.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        absent.StatusCode.Should().Be(foreign.StatusCode);
        var foreignBody = await foreign.Content.ReadFromJsonAsync<JsonElement>();
        var absentBody = await absent.Content.ReadFromJsonAsync<JsonElement>();
        foreignBody.GetProperty("errors").GetRawText().Should().Be(absentBody.GetProperty("errors").GetRawText());

        fixture.Data.Users.Should().HaveCount(4);
        fixture.Data.Users.Should().NotContain(user => user.DisplayName == "Updated member");
        fixture.Data.SaveCount.Should().Be(0);
        fixture.Data.AuditEvents.Should().BeEmpty();
        fixture.Cache.SecurityIncrements.Should().Be(0);
    }

    [Fact]
    public async Task Direct_bootstrap_can_still_initialize_and_update_members_in_another_tenant()
    {
        var fixture = new Fixture();
        await using var app = await fixture.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", BootstrapToken);
        using var createdResponse = await client.PostAsJsonAsync(Members(fixture.OwnTenant.Id),
            new TenantUserCreateBody("seeded-owner", "Seeded owner", Role: TenantUserRole.Owner));
        createdResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var created = Assert.IsType<TenantUserResult>(await createdResponse.Content.ReadFromJsonAsync<TenantUserResult>());
        created.TenantId.Should().Be(fixture.OwnTenant.Id);
        created.Role.Should().Be(TenantUserRole.Owner);

        using var updatedResponse = await client.PatchAsJsonAsync(UserPath(created.Id), new TenantUserUpdateBody(Email: "seeded@example.test"));
        updatedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = Assert.IsType<TenantUserResult>(await updatedResponse.Content.ReadFromJsonAsync<TenantUserResult>());
        updated.Email.Should().Be("seeded@example.test");
        fixture.Data.SaveCount.Should().Be(2);
        fixture.Cache.SecurityIncrements.Should().Be(1);
    }

    private static string Members(Guid tenantId) => $"{ListPath}/{tenantId:D}/users";
    private static string UserPath(Guid userId) => $"/api/security/users/{userId:D}";

    private static async Task<HttpResponseMessage> SendAsAsync(
        HttpClient client, string uri, TenantUser user, HttpMethod? method = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BootstrapToken);
        request.Headers.Add(ContextHubActAsHeaders.TenantId, user.TenantId.ToString("D"));
        request.Headers.Add(ContextHubActAsHeaders.UserId, user.Id.ToString("D"));
        if (body is not null)
            request.Content = JsonContent.Create(body);

        return await client.SendAsync(request);
    }

    private sealed class Fixture
    {
        public Tenant OwnTenant { get; } = new() { Slug = "z-own" };
        public Tenant ForeignTenant { get; } = new() { Slug = "a-foreign" };
        public TenantUser Admin { get; }
        public TenantUser[] Members { get; }
        public TenantUser BootstrapOwner { get; }
        public TenantData Data { get; private set; } = null!;
        public CacheCounter Cache { get; private set; } = null!;

        public Fixture()
        {
            Admin = User(OwnTenant, TenantUserRole.Admin, "tenant-admin");
            Members = [User(OwnTenant, TenantUserRole.Member, "first"), User(OwnTenant, TenantUserRole.Member, "second")];
            BootstrapOwner = User(ForeignTenant, TenantUserRole.Owner, "bootstrap");
        }

        public async Task<WebApplication> StartAsync(bool invitationsEnabled = false)
        {
            var db = DispatchProxy.Create<IApplicationDbContext, TenantData>();
            Data = (TenantData)db;
            Data.Tenants = new FixtureSet<Tenant>([OwnTenant, ForeignTenant]);
            Data.Users = new FixtureSet<TenantUser>([Admin, .. Members, BootstrapOwner]);
            Data.Grants = new FixtureSet<TenantProjectGrant>(
            [
                new() { TenantId = OwnTenant.Id, ProjectId = "read-only", CanRead = true, CanWrite = false },
                new() { TenantId = OwnTenant.Id, ProjectId = "denied", CanRead = false, CanWrite = true },
                new() { TenantId = ForeignTenant.Id, ProjectId = "foreign-denial", CanRead = false, CanWrite = false }
            ]);
            var cache = DispatchProxy.Create<ICacheVersionStore, CacheCounter>();
            Cache = (CacheCounter)cache;

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration["ContextHub:Security:BootstrapToken"] = BootstrapToken;
            builder.Configuration["ContextHub:Security:TenantInvitationsEnabled"] = invitationsEnabled.ToString();
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton<IRequestActorAccessor, RequestActorAccessor>();
            builder.Services.AddSingleton<IPasswordHasher<object>, PasswordHasher<object>>();
            builder.Services.AddScoped<ITenantSecurityService>(services =>
            {
                var proxy = DispatchProxy.Create<ITenantSecurityService, TenantOperations>();
                var operations = (TenantOperations)proxy;
                operations.Service = new TenantSecurityService(db, new FixtureClock(), cache, services.GetRequiredService<IRequestActorAccessor>());
                operations.Tokens = new Dictionary<string, ApiTokenAuthenticationResult>
                {
                    [AdminToken] = Token(Admin, [SecurityScopes.SecurityManage]),
                    [ScopedMemberToken] = Token(Members[0], [SecurityScopes.SecurityManage, SecurityScopes.DashboardActAs,
                        SecurityScopes.GovernanceTrackerManage, SecurityScopes.ScheduledGovernance, SecurityScopes.InternalRetentionDelete,
                        SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.SkillsRead]) with
                    {
                        AllowedProjectIds = ["open", "read-only", "denied", "foreign-denial"]
                    },
                    [BootstrapToken] = Token(BootstrapOwner, [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite,
                        SecurityScopes.TokenManage, SecurityScopes.SecurityManage, SecurityScopes.DashboardActAs])
                };
                return proxy;
            });
            builder.Services.AddAuthentication(ContextHubAuthentication.Scheme)
                .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(ContextHubAuthentication.Scheme, _ => { });
            builder.Services.AddAuthorization();

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseMiddleware<RequestActorMiddleware>();
            app.MapGet("/fixture/file-management", (IRequestActorAccessor actor) => Results.Ok(new
            {
                actor.Current.TenantId,
                actor.Current.UserId,
                actor.Current.IsAdmin,
                actor.Current.Scopes
            }))
                .RequireScopeIfEnabled(true, SecurityScopes.MemoryRead)
                .RequireScopeIfEnabled(true, SecurityScopes.MemoryWrite);
            app.MapGet("/fixture/file-security", () => Results.Ok())
                .RequireScopeIfEnabled(true, SecurityScopes.SecurityManage);
            app.MapGet("/fixture/file-project/{project}", (string project, bool write, IRequestActorAccessor actor) =>
            {
                try
                {
                    ActorAuthorization.EnsureProjectAllowed(actor.Current, project, write);
                    return Results.Ok();
                }
                catch (UnauthorizedAccessException) { return Results.Forbid(); }
            }).RequireScopeIfEnabled(true, SecurityScopes.MemoryRead);
            var security = app.MapGroup("/api/security").RequireAuthorization();
            security.MapTenantMembershipReads();
            security.MapTenantMembershipWrites();
            await app.StartAsync();
            return app;
        }

        private static TenantUser User(Tenant tenant, TenantUserRole role, string username)
            => new() { Tenant = tenant, TenantId = tenant.Id, Role = role, Username = username };

        private static ApiTokenAuthenticationResult Token(TenantUser user, IReadOnlyList<string> scopes)
            => new(true, string.Empty, user.TenantId, user.Id, Guid.NewGuid(), user.Tenant!.Slug, user.Username, user.Role, scopes);
    }

    public class TenantOperations : DispatchProxy
    {
        public TenantSecurityService Service { get; set; } = null!;
        public IReadOnlyDictionary<string, ApiTokenAuthenticationResult> Tokens { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(ITenantSecurityService.AuthenticateTokenAsync) => Task.FromResult(
                Tokens.TryGetValue((string)args![0]!, out var token) ? token : new(false, "Unknown fixture credential")),
            nameof(ITenantSecurityService.ListTenantsAsync) or nameof(ITenantSecurityService.ListUsersAsync) or
            nameof(ITenantSecurityService.CreateUserAsync) or nameof(ITenantSecurityService.UpdateUserAsync) => method.Invoke(Service, args),
            _ => throw new InvalidOperationException("Membership endpoints must not use other security operations.")
        };
    }

    public class TenantData : DispatchProxy
    {
        public DbSet<Tenant> Tenants { get; set; } = null!;
        public DbSet<TenantUser> Users { get; set; } = null!;
        public DbSet<TenantProjectGrant> Grants { get; set; } = null!;
        public DbSet<SecurityAuditEvent> AuditEvents { get; } = new FixtureSet<SecurityAuditEvent>([]);
        public int SaveCount { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_Tenants" => Tenants,
            "get_TenantUsers" => Users,
            "get_TenantProjectGrants" => Grants,
            "get_SecurityAuditEvents" => AuditEvents,
            nameof(IApplicationDbContext.SaveChangesAsync) => Task.FromResult(++SaveCount),
            _ => throw new InvalidOperationException("Membership endpoints must not access other sets.")
        };
    }

    public class CacheCounter : DispatchProxy
    {
        public long SecurityIncrements { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method!.Name == nameof(ICacheVersionStore.IncrementSecurityAsync)
                ? Task.FromResult(++SecurityIncrements)
                : throw new InvalidOperationException("Membership writes must not update other cache versions.");
    }

    private sealed class FixtureClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private sealed class FixtureSet<T> : DbSet<T>, IQueryable<T> where T : class
    {
        private readonly List<T> _items;
        private readonly IQueryable<T> _query;

        public FixtureSet(List<T> items)
        {
            _items = items;
            _query = new ReadQuery<T>(items);
        }

        public override Microsoft.EntityFrameworkCore.Metadata.IEntityType EntityType => throw new NotSupportedException();
        public override ValueTask<EntityEntry<T>> AddAsync(T entity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _items.Add(entity);
            return ValueTask.FromResult<EntityEntry<T>>(null!);
        }

        Type IQueryable.ElementType => typeof(T);
        Expression IQueryable.Expression => _query.Expression;
        IQueryProvider IQueryable.Provider => _query.Provider;
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => _query.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => _query.GetEnumerator();
    }

    private sealed class ReadQuery<T> : EnumerableQuery<T>, IAsyncEnumerable<T>, IQueryable<T>
    {
        public ReadQuery(IEnumerable<T> items) : base(items) { }
        public ReadQuery(Expression expression) : base(expression) { }
        IQueryProvider IQueryable.Provider => new ReadProvider(this);
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => new ReadEnumerator<T>(this.AsEnumerable().GetEnumerator(), cancellationToken);
    }

    private sealed class ReadProvider(IQueryProvider inner) : IAsyncQueryProvider
    {
        public IQueryable CreateQuery(Expression expression) => throw new NotSupportedException();
        public IQueryable<T> CreateQuery<T>(Expression expression) => new ReadQuery<T>(expression);
        public object? Execute(Expression expression) => inner.Execute(expression);
        public T Execute<T>(Expression expression) => inner.Execute<T>(expression);
        public T ExecuteAsync<T>(Expression expression, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = typeof(T).GenericTypeArguments.Single();
            return (T)typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type)
                .Invoke(null, [inner.Execute(expression)])!;
        }
    }

    private sealed class ReadEnumerator<T>(IEnumerator<T> inner, CancellationToken token) : IAsyncEnumerator<T>
    {
        public T Current => inner.Current;
        public ValueTask DisposeAsync() { inner.Dispose(); return ValueTask.CompletedTask; }
        public ValueTask<bool> MoveNextAsync() { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(inner.MoveNext()); }
    }
}
