using System.Collections;
using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.McpServer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class TenantMembershipReadEndpointTests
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

    private static string Members(Guid tenantId) => $"{ListPath}/{tenantId:D}/users";

    private static async Task<HttpResponseMessage> SendAsAsync(HttpClient client, string uri, TenantUser user)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BootstrapToken);
        request.Headers.Add(ContextHubActAsHeaders.TenantId, user.TenantId.ToString("D"));
        request.Headers.Add(ContextHubActAsHeaders.UserId, user.Id.ToString("D"));
        return await client.SendAsync(request);
    }

    private sealed class Fixture
    {
        public Tenant OwnTenant { get; } = new() { Slug = "z-own" };
        public Tenant ForeignTenant { get; } = new() { Slug = "a-foreign" };
        public TenantUser Admin { get; }
        public TenantUser[] Members { get; }

        public Fixture()
        {
            Admin = User(OwnTenant, TenantUserRole.Admin, "tenant-admin");
            Members = [User(OwnTenant, TenantUserRole.Member, "first"), User(OwnTenant, TenantUserRole.Member, "second")];
        }

        public async Task<WebApplication> StartAsync()
        {
            var bootstrapOwner = User(ForeignTenant, TenantUserRole.Owner, "bootstrap");
            var db = DispatchProxy.Create<IApplicationDbContext, TenantData>();
            var data = (TenantData)db;
            data.Tenants = new ReadSet<Tenant>([OwnTenant, ForeignTenant]);
            data.Users = new ReadSet<TenantUser>([Admin, .. Members, bootstrapOwner]);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration["ContextHub:Security:BootstrapToken"] = BootstrapToken;
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton<IRequestActorAccessor, RequestActorAccessor>();
            builder.Services.AddScoped<ITenantSecurityService>(services =>
            {
                var proxy = DispatchProxy.Create<ITenantSecurityService, TenantReads>();
                var reads = (TenantReads)proxy;
                reads.Service = new TenantSecurityService(db, null!, null!, services.GetRequiredService<IRequestActorAccessor>());
                reads.Tokens = new Dictionary<string, ApiTokenAuthenticationResult>
                {
                    [AdminToken] = Token(Admin, [SecurityScopes.SecurityManage]),
                    [ScopedMemberToken] = Token(Members[0], [SecurityScopes.SecurityManage]),
                    [BootstrapToken] = Token(bootstrapOwner, [SecurityScopes.SecurityManage, SecurityScopes.DashboardActAs])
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
            var security = app.MapGroup("/api/security").RequireAuthorization();
            security.MapTenantMembershipReads();
            await app.StartAsync();
            return app;
        }

        private static TenantUser User(Tenant tenant, TenantUserRole role, string username)
            => new() { Tenant = tenant, TenantId = tenant.Id, Role = role, Username = username };

        private static ApiTokenAuthenticationResult Token(TenantUser user, IReadOnlyList<string> scopes)
            => new(true, string.Empty, user.TenantId, user.Id, Guid.NewGuid(), user.Tenant!.Slug, user.Username, user.Role, scopes);
    }

    public class TenantReads : DispatchProxy
    {
        public TenantSecurityService Service { get; set; } = null!;
        public IReadOnlyDictionary<string, ApiTokenAuthenticationResult> Tokens { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(ITenantSecurityService.AuthenticateTokenAsync) => Task.FromResult(
                Tokens.TryGetValue((string)args![0]!, out var token) ? token : new(false, "Unknown fixture credential")),
            nameof(ITenantSecurityService.ListTenantsAsync) or nameof(ITenantSecurityService.ListUsersAsync) => method.Invoke(Service, args),
            _ => throw new InvalidOperationException("Membership reads must not use other security operations.")
        };
    }

    public class TenantData : DispatchProxy
    {
        public DbSet<Tenant> Tenants { get; set; } = null!;
        public DbSet<TenantUser> Users { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_Tenants" => Tenants,
            "get_TenantUsers" => Users,
            _ => throw new InvalidOperationException("Membership reads must not persist changes or access other sets.")
        };
    }

    private sealed class ReadSet<T>(IEnumerable<T> items) : DbSet<T>, IQueryable<T> where T : class
    {
        public override Microsoft.EntityFrameworkCore.Metadata.IEntityType EntityType => throw new NotSupportedException();
        private readonly IQueryable<T> query = new ReadQuery<T>(items);
        Type IQueryable.ElementType => typeof(T);
        Expression IQueryable.Expression => query.Expression;
        IQueryProvider IQueryable.Provider => query.Provider;
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => query.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => query.GetEnumerator();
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
