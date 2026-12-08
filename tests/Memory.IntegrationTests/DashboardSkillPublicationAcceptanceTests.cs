extern alias dashboard;

using System.Net;
using System.Security.Cryptography;
using System.Text;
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
using Microsoft.Extensions.Options;
using DashboardAccount = dashboard::Memory.Dashboard.Services.DashboardExportAccount;
using DashboardApiClient = dashboard::Memory.Dashboard.Services.IContextHubApiClient;

namespace Memory.IntegrationTests;

public sealed class DashboardSkillPublicationAcceptanceTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Signed_in_admin_imports_and_publishes_the_first_skill_version()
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
        var owner = CreateAdmin(tenant.Id, $"skill-owner-{id}", ownerPassword);
        var other = CreateAdmin(tenant.Id, $"skill-other-{id}", otherPassword);
        db.TenantUsers.AddRange(owner, other);
        await db.SaveChangesAsync(ct);

        await using var dashboard = new WebApplicationFactory<dashboard::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("src/Memory.Dashboard", "ContextHub.slnx");
            builder.UseSetting("ConnectionStrings:Postgres", environment.PostgresConnectionString);
            builder.UseSetting("Dashboard:BaseUrl", backendHttp.BaseAddress!.AbsoluteUri);
            builder.UseSetting("Dashboard:ApiToken", MemoryApplicationFactory.TestBootstrapToken);
            builder.ConfigureServices(services => services.AddDataProtection().UseEphemeralDataProtectionProvider());
        });
        var ownerAccount = await SignInAsync(dashboard, tenant.Slug, owner.Username, ownerPassword, ct);
        var otherAccount = await SignInAsync(dashboard, tenant.Slug, other.Username, otherPassword, ct);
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
    }

    private static TenantUser CreateAdmin(Guid tenantId, string username, string password) => new()
    {
        TenantId = tenantId,
        Username = username,
        DisplayName = username,
        PasswordHash = new PasswordHasher<object>().HashPassword(new object(), password),
        Role = TenantUserRole.Admin
    };

    private static async Task<DashboardAccount> SignInAsync(WebApplicationFactory<dashboard::Program> dashboard,
        string tenant, string username, string password, CancellationToken ct)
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
            ["ReturnUrl"] = "/skills"
        });
        using var login = await browser.PostAsync("/account/login", form, ct);
        login.StatusCode.Should().Be(HttpStatusCode.Redirect);
        login.Headers.Location!.OriginalString.Should().Be("/skills");

        const string cookiePrefix = "contexthub.dashboard=";
        var cookie = login.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(cookiePrefix, StringComparison.Ordinal));
        var options = dashboard.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var ticket = options.TicketDataFormat.Unprotect(cookie.Split(';', 2)[0][cookiePrefix.Length..]);
        ticket.Should().NotBeNull();
        return DashboardAccount.Require(ticket!.Principal);
    }
}
