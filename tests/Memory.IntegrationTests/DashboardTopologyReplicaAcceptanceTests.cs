extern alias dashboard;

using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using DashboardAccount = dashboard::Memory.Dashboard.Services.DashboardExportAccount;
using DashboardApiClient = dashboard::Memory.Dashboard.Services.IContextHubApiClient;

namespace Memory.IntegrationTests;

public sealed class DashboardTopologyReplicaAcceptanceTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Authenticated_topology_disable_revokes_warm_rights_on_both_backends_before_reconciliation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using var backendA = CreateReplica();
        using var httpA = backendA.CreateClient();
        await using var backendB = CreateReplica();
        using var httpB = backendB.CreateClient();
        httpA.BaseAddress.Should().NotBe(httpB.BaseAddress);
        backendA.Services.GetRequiredService<IEffectiveRightsEvaluator>().Should()
            .NotBeSameAs(backendB.Services.GetRequiredService<IEffectiveRightsEvaluator>());

        await using var seed = backendA.Services.CreateAsyncScope();
        var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenant = await db.TenantUsers.Where(user => user.Username == "contract-test-admin")
            .Select(user => user.Tenant!).SingleAsync(ct);
        var prefix = $"topology-acceptance-{Guid.NewGuid():N}";
        var parent = $"{prefix}-parent";
        var child = $"{prefix}-child";
        var control = $"{prefix}-control";
        const string dimension = "repository";
        const string right = "metadata";
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var owner = new TenantUser
        {
            TenantId = tenant.Id,
            Username = prefix,
            DisplayName = "Synthetic topology administrator",
            PasswordHash = new PasswordHasher<object>().HashPassword(new object(), password),
            Role = TenantUserRole.Admin
        };
        db.TenantUsers.Add(owner);
        await db.SaveChangesAsync(ct);
        seed.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
            tenant.Id, owner.Id, owner.Username, owner.Role,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.DashboardActAs], [], IsAuthenticated: true);
        var foundation = seed.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
        var edge = await foundation.UpsertTopologyEdgeAsync(new(parent, child, dimension, true, 0), ct);
        var grant = new AuthorizationRuleUpsertRequest(Guid.NewGuid(), parent, "*", right,
            AuthorizationEffect.Allow, "synthetic inherited topology policy", 0);
        await foundation.UpsertPolicyAsync(grant, ct);
        await foundation.UpsertPolicyAsync(grant with { Id = Guid.NewGuid(), ProjectId = control }, ct);

        await using var dashboardA = CreateDashboard(httpA.BaseAddress!);
        await using var dashboardB = CreateDashboard(httpB.BaseAddress!);
        var sessionA = await SignInAsync(dashboardA, tenant.Slug, owner.Username, password, ct);
        var sessionB = await SignInAsync(dashboardA, tenant.Slug, owner.Username, password, ct);
        sessionA.TenantId.Should().Be(owner.TenantId);
        sessionA.UserId.Should().Be(owner.Id);
        sessionB.UserId.Should().Be(owner.Id);
        Assert.IsType<Guid>(sessionA.SessionId).Should().NotBe(Assert.IsType<Guid>(sessionB.SessionId));

        await using var clientScopeA = dashboardA.Services.CreateAsyncScope();
        await using var clientScopeB = dashboardB.Services.CreateAsyncScope();
        var clientA = clientScopeA.ServiceProvider.GetRequiredService<DashboardApiClient>();
        var clientB = clientScopeB.ServiceProvider.GetRequiredService<DashboardApiClient>();
        var beforeA = await ReadRightAsync(clientA, child);
        var beforeB = await ReadRightAsync(clientB, child);
        beforeA.Decisions.Should().ContainSingle().Which.Allowed.Should().BeTrue();
        beforeB.Should().BeEquivalentTo(beforeA);
        var originalControlA = await ReadRightAsync(clientA, control);
        var originalControlB = await ReadRightAsync(clientB, control);
        originalControlA.Decisions.Should().ContainSingle().Which.Allowed.Should().BeTrue();

        var coverage = new TopologyImpactCoverageRequest(parent, child, dimension, edge.Revision);
        var preview = await clientA.PreviewTopologyImpactCoverageAsync(coverage, sessionA, ct);
        preview.PreviewToken.Should().NotBeNullOrWhiteSpace();
        var apply = new TopologyImpactApplyRequest(parent, child, dimension, edge.Revision, preview.PreviewToken!);
        var beforeCrossSession = await ReadEdgeAuditsAsync();
        var wrongSession = () => clientA.ApplyTopologyImpactAsync(apply, sessionB, ct);
        (await wrongSession.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadEdgeAuditsAsync()).Should().BeEquivalentTo(beforeCrossSession);
        (await CurrentEdgeAsync()).AuthorizationInheritable.Should().BeTrue();

        await foundation.UpsertPolicyAsync(grant with { ExpectedRevision = 1, EvidenceRef = "reviewed synthetic owner policy" }, ct);
        var beforeConfirmation = await ReadEdgeAuditsAsync();
        var outdated = () => clientA.ApplyTopologyImpactAsync(apply, sessionA, ct);
        (await outdated.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadEdgeAuditsAsync()).Should().BeEquivalentTo(beforeConfirmation);
        var unchanged = await CurrentEdgeAsync();
        unchanged.AuthorizationInheritable.Should().BeTrue();
        unchanged.Revision.Should().Be(edge.Revision);
        var reviewedA = await ReadRightAsync(clientA, child);
        var reviewedB = await ReadRightAsync(clientB, child);
        reviewedA.Decisions.Should().ContainSingle().Which.Allowed.Should().BeTrue();
        reviewedB.Should().BeEquivalentTo(reviewedA);

        var fresh = await clientA.PreviewTopologyImpactCoverageAsync(coverage, sessionA, ct);
        fresh.PreviewToken.Should().NotBeNullOrWhiteSpace();
        var applied = await clientA.ApplyTopologyImpactAsync(apply with { PreviewToken = fresh.PreviewToken! }, sessionA, ct);
        applied.Revision.Should().Be(edge.Revision + 1);
        applied.AuthorizationInheritable.Should().BeFalse();
        var updated = await CurrentEdgeAsync();
        updated.AuthorizationInheritable.Should().BeFalse();
        updated.Revision.Should().Be(applied.Revision);
        (await ReadEdgeAuditsAsync()).Except(beforeConfirmation).Should().ContainSingle().Which.Should().Be(applied.AuditId);

        var afterA = await ReadRightAsync(clientA, child);
        var afterB = await ReadRightAsync(clientB, child);
        afterA.Decisions.Should().ContainSingle().Which.Allowed.Should().BeFalse();
        afterA.Revisions.Should().NotBe(reviewedA.Revisions);
        afterB.Should().BeEquivalentTo(afterA);
        (await ReadRightAsync(clientA, control)).Should().BeEquivalentTo(originalControlA);
        (await ReadRightAsync(clientB, control)).Should().BeEquivalentTo(originalControlB);

        async Task<EffectiveRightsResult> ReadRightAsync(DashboardApiClient client, string project)
            => Assert.IsType<EffectiveRightsResult>(await client.GetCurrentProjectRightsAsync(project, [right], sessionA, ct));

        Task<ProjectHierarchy> CurrentEdgeAsync() => db.ProjectHierarchies.AsNoTracking().SingleAsync(row =>
            row.ParentProjectId == parent && row.ChildProjectId == child && row.OwnerUserId == owner.Id, ct);

        Task<Guid[]> ReadEdgeAuditsAsync() => db.AuthorityOutboxEvents.AsNoTracking()
            .Where(row => row.ProjectId == child && row.AggregateType == nameof(ProjectHierarchy))
            .Select(row => row.Id).ToArrayAsync(ct);
    }

    private WebApplicationFactory<Program> CreateReplica()
    {
        var factory = environment.GetFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = MemoryApplicationFactory.TestBootstrapToken }));
            builder.ConfigureServices(services =>
            {
                // The request path must observe the authority commit even before either periodic cleanup.
                var reconciler = services.Single(descriptor => descriptor.ServiceType == typeof(IHostedService) &&
                    descriptor.ImplementationType == typeof(EffectiveRightsReconciliationHostedService));
                services.Remove(reconciler);
            });
        });
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        return factory;
    }

    private WebApplicationFactory<dashboard::Program> CreateDashboard(Uri backend)
        => new WebApplicationFactory<dashboard::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("src/Memory.Dashboard", "ContextHub.slnx");
            builder.UseSetting("ConnectionStrings:Postgres", environment.PostgresConnectionString);
            builder.UseSetting("Dashboard:BaseUrl", backend.AbsoluteUri);
            builder.UseSetting("Dashboard:ApiToken", MemoryApplicationFactory.TestBootstrapToken);
            builder.ConfigureServices(services => services.AddDataProtection().UseEphemeralDataProtectionProvider());
        });

    private static async Task<DashboardAccount> SignInAsync(WebApplicationFactory<dashboard::Program> dashboardFactory,
        string tenant, string username, string password, CancellationToken ct)
    {
        using var client = dashboardFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://dashboard.test"),
            AllowAutoRedirect = false
        });
        var html = await client.GetStringAsync("/login", ct);
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        token.Success.Should().BeTrue();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value),
            ["TenantSlug"] = tenant,
            ["Username"] = username,
            ["Password"] = password,
            ["ReturnUrl"] = "/project-tree"
        });
        using var login = await client.PostAsync("/account/login", form, ct);
        login.StatusCode.Should().Be(HttpStatusCode.Redirect);
        login.Headers.Location!.OriginalString.Should().Be("/project-tree");

        const string cookiePrefix = "contexthub.dashboard=";
        var cookie = login.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(cookiePrefix, StringComparison.Ordinal));
        var options = dashboardFactory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var ticket = options.TicketDataFormat.Unprotect(cookie.Split(';', 2)[0][cookiePrefix.Length..]);
        ticket.Should().NotBeNull();
        return DashboardAccount.Require(ticket!.Principal);
    }
}
