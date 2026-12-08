using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Dashboard.Services;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Memory.DashboardTests;

public sealed class DashboardTenantLoginTests(DashboardApplicationFactory factory) : IClassFixture<DashboardApplicationFactory>
{
    private const string ConfiguredAdminPassword = "synthetic-legacy-dashboard-password";
    private const string AlphaPassword = "synthetic-alpha-password";
    private const string BetaPassword = "synthetic-beta-password";
    private const string UniquePassword = "synthetic-unique-password";
    private const string DashboardCookie = "contexthub.dashboard=";

    [Fact]
    public async Task Password_login_binds_the_selected_account_and_tenant_and_preserves_unambiguous_login()
    {
        await using var scenario = await SeedAsync();

        var alpha = await SignInAsync(scenario.App, "admin", AlphaPassword, "  ALPHA  ");
        AssertAccount(scenario.App, alpha, scenario.AlphaUser);
        var beta = await SignInAsync(scenario.App, "admin", BetaPassword, "beta");
        AssertAccount(scenario.App, beta, scenario.BetaUser);
        var unique = await SignInAsync(scenario.App, "unique", UniquePassword, null);
        AssertAccount(scenario.App, unique, scenario.UniqueUser);
    }

    [Fact]
    public async Task Unresolved_password_logins_share_one_error_and_never_issue_a_session()
    {
        await using var scenario = await SeedAsync();

        foreach (var (username, password, tenant) in new[]
        {
            ("admin", AlphaPassword, (string?)null),
            ("admin", ConfiguredAdminPassword, null),
            ("admin", AlphaPassword, "beta"),
            ("admin", ConfiguredAdminPassword, "beta"),
            ("admin", ConfiguredAdminPassword, "missing"),
            ("unique", UniquePassword, "suspended"),
            ("missing", UniquePassword, "alpha")
        })
        {
            using var response = await SignInAsync(scenario.App, username, password, tenant);
            response.StatusCode.Should().Be(HttpStatusCode.Redirect);
            response.Headers.Location!.ToString().Should().Be("/login?error=invalid&returnUrl=%2Fmemories");
            AuthCookie(response).Should().BeNull();
        }
    }

    private static async Task<HttpResponseMessage> SignInAsync(WebApplicationFactory<Program> app, string username, string password, string? tenant)
    {
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var loginPage = await client.GetAsync("/login");
        loginPage.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await loginPage.Content.ReadAsStringAsync();
        html.Should().Contain("for=\"login-tenant-slug\"").And.Contain("id=\"login-tenant-slug\" name=\"TenantSlug\"");
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        token.Should().NotBeEmpty();
        var fields = new Dictionary<string, string>
        {
            ["Username"] = username,
            ["Password"] = password,
            ["ReturnUrl"] = "/memories",
            ["__RequestVerificationToken"] = token
        };
        if (tenant is not null)
            fields["TenantSlug"] = tenant;
        using var content = new FormUrlEncodedContent(fields);
        return await client.PostAsync("/account/login", content);
    }

    private static void AssertAccount(WebApplicationFactory<Program> app, HttpResponseMessage response, TenantUser expected)
    {
        using (response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Redirect);
            response.Headers.Location!.ToString().Should().Be("/memories");
            var cookie = AuthCookie(response);
            cookie.Should().NotBeNull();
            var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(CookieAuthenticationDefaults.AuthenticationScheme);
            var ticket = options.TicketDataFormat.Unprotect(cookie!);
            ticket.Should().NotBeNull();
            ticket!.Principal.FindFirstValue("contexthub:tenant_id").Should().Be(expected.TenantId.ToString());
            ticket.Principal.FindFirstValue("contexthub:user_id").Should().Be(expected.Id.ToString());
        }
    }

    private static string? AuthCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
            return null;

        var cookie = values.FirstOrDefault(value => value.StartsWith(DashboardCookie, StringComparison.Ordinal));
        return cookie?.Split(';', 2)[0][DashboardCookie.Length..];
    }

    private async Task<Scenario> SeedAsync()
    {
        var databaseName = Guid.NewGuid().ToString();
        using var fixtureContext = new LoginFixtureContext(new DbContextOptionsBuilder()
            .UseInMemoryDatabase(databaseName).Options);
        var database = new DbContextOptionsBuilder<MemoryDbContext>()
            .UseInMemoryDatabase(databaseName)
            .UseModel(fixtureContext.Model)
            .Options;
        var hasher = new PasswordHasher<object>();
        var app = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<MemoryDbContext>();
            services.AddScoped(_ => new MemoryDbContext(database));
            services.PostConfigure<DashboardOptions>(options =>
                options.AdminPasswordHash = hasher.HashPassword(new object(), ConfiguredAdminPassword));
        }));

        try
        {
            var alpha = new Tenant { Slug = "alpha", DisplayName = "Alpha" };
            var beta = new Tenant { Slug = "beta", DisplayName = "Beta" };
            var suspended = new Tenant { Slug = "suspended", DisplayName = "Suspended", Status = TenantStatus.Suspended };
            var alphaUser = CreateUser(alpha, "admin", AlphaPassword);
            var betaUser = CreateUser(beta, "admin", BetaPassword);
            var uniqueUser = CreateUser(alpha, "unique", UniquePassword);
            var suspendedUser = CreateUser(suspended, "unique", UniquePassword);
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            db.Tenants.AddRange(alpha, beta, suspended);
            db.TenantUsers.AddRange(alphaUser, betaUser, uniqueUser, suspendedUser);
            await db.SaveChangesAsync();
            return new(app, alphaUser, betaUser, uniqueUser);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        TenantUser CreateUser(Tenant tenant, string username, string password) => new()
        {
            TenantId = tenant.Id,
            Username = username,
            DisplayName = username,
            PasswordHash = hasher.HashPassword(new object(), password)
        };
    }

    private sealed class LoginFixtureContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Tenant>(tenant =>
            {
                tenant.Ignore(row => row.ProjectGrants);
                tenant.Ignore(row => row.ApiTokens);
                tenant.HasMany(row => row.Users).WithOne(user => user.Tenant).HasForeignKey(user => user.TenantId);
            });
            modelBuilder.Entity<TenantUser>(user =>
            {
                user.Ignore(row => row.ApiTokens);
                user.HasIndex(row => new { row.TenantId, row.Username }).IsUnique();
            });
        }
    }

    private sealed record Scenario(WebApplicationFactory<Program> App, TenantUser AlphaUser, TenantUser BetaUser, TenantUser UniqueUser)
        : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }
}
