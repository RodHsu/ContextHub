extern alias dashboard;

using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Domain;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using DashboardAccount = dashboard::Memory.Dashboard.Services.DashboardExportAccount;

namespace Memory.IntegrationTests;

internal static class SignedInDashboardFixture
{
    internal static WebApplicationFactory<dashboard::Program> Create(Uri backend, string? postgresConnection)
        => new WebApplicationFactory<dashboard::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("src/Memory.Dashboard", "ContextHub.slnx");
            builder.UseSetting("ConnectionStrings:Postgres", postgresConnection);
            builder.UseSetting("Dashboard:BaseUrl", backend.AbsoluteUri);
            builder.UseSetting("Dashboard:ApiToken", MemoryApplicationFactory.TestBootstrapToken);
            builder.ConfigureServices(services => services.AddDataProtection().UseEphemeralDataProtectionProvider());
        });

    internal static TenantUser CreateAdmin(Guid tenantId, string username, string password) => new()
    {
        TenantId = tenantId,
        Username = username,
        DisplayName = username,
        PasswordHash = new PasswordHasher<object>().HashPassword(new object(), password),
        Role = TenantUserRole.Admin
    };

    internal static async Task<DashboardAccount> SignInAsync(WebApplicationFactory<dashboard::Program> dashboard,
        string tenant, string username, string password, string returnUrl, CancellationToken ct)
    {
        using var browser = dashboard.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://dashboard.test"),
            AllowAutoRedirect = false
        });
        var html = await browser.GetStringAsync("/login", ct);
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        token.Success.Should().BeTrue();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value),
            ["TenantSlug"] = tenant,
            ["Username"] = username,
            ["Password"] = password,
            ["ReturnUrl"] = returnUrl
        });
        using var login = await browser.PostAsync("/account/login", form, ct);
        login.StatusCode.Should().Be(HttpStatusCode.Redirect);
        login.Headers.Location!.OriginalString.Should().Be(returnUrl);

        const string cookiePrefix = "contexthub.dashboard=";
        var cookie = login.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(cookiePrefix, StringComparison.Ordinal));
        var options = dashboard.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var ticket = options.TicketDataFormat.Unprotect(cookie.Split(';', 2)[0][cookiePrefix.Length..]);
        ticket.Should().NotBeNull();
        return DashboardAccount.Require(ticket!.Principal);
    }
}
