extern alias dashboard;

using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using DashboardApiClient = dashboard::Memory.Dashboard.Services.IContextHubApiClient;

namespace Memory.IntegrationTests;

public sealed class DashboardJobsAccountAcceptanceTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Signed_in_jobs_reads_and_reindex_keep_the_dashboard_account_and_role()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        await using var backend = environment.GetFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = MemoryApplicationFactory.TestBootstrapToken })));
        backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var backendHttp = backend.CreateClient();
        await using var seed = backend.Services.CreateAsyncScope();
        var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenant = await db.TenantUsers.Where(user => user.Username == "contract-test-admin")
            .Select(user => user.Tenant!).SingleAsync(token);
        var suffix = Guid.NewGuid().ToString("N");
        var foreignTenant = new Tenant { Slug = $"jobs-foreign-{suffix}", DisplayName = "Isolated jobs tenant" };
        var adminPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var memberPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var foreignPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var admin = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"jobs-admin-{suffix}", adminPassword);
        var member = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"jobs-member-{suffix}", memberPassword);
        member.Role = TenantUserRole.Member;
        var foreign = SignedInDashboardFixture.CreateAdmin(foreignTenant.Id, $"jobs-foreign-{suffix}", foreignPassword);
        db.Tenants.Add(foreignTenant);
        db.TenantUsers.AddRange(admin, member, foreign);
        await db.SaveChangesAsync(token);

        await using var dashboard = SignedInDashboardFixture.Create(backendHttp.BaseAddress!, environment.PostgresConnectionString);
        var adminAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, admin.Username, adminPassword, "/jobs", token);
        var memberAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, member.Username, memberPassword, "/memories", token);
        var foreignAccount = await SignedInDashboardFixture.SignInAsync(dashboard, foreignTenant.Slug, foreign.Username, foreignPassword, "/jobs", token);
        await using var scope = dashboard.Services.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<DashboardApiClient>();
        var project = $"jobs-acceptance-{suffix}";
        var request = new EnqueueReindexRequest(ProjectId: project);
        var page = new JobListRequest(JobType: MemoryJobType.Reindex);

        await AssertForbiddenAsync(() => client.GetJobsAsync(page, memberAccount, token));
        await AssertForbiddenAsync(() => client.GetMaintenanceStatusAsync(memberAccount, token));
        await AssertForbiddenAsync(() => client.GetMaintenanceRunsAsync(25, memberAccount, token));
        await AssertForbiddenAsync(() => client.EnqueueReindexAsync(request, memberAccount, token));

        var enqueued = await client.EnqueueReindexAsync(request, adminAccount, token);
        var adminPage = await client.GetJobsAsync(page, adminAccount, token);
        adminPage.Items.Should().ContainSingle(job => job.Id == enqueued.JobId && job.JobType == MemoryJobType.Reindex);
        var foreignPage = await client.GetJobsAsync(page, foreignAccount, token);
        foreignPage.Items.Should().NotContain(job => job.Id == enqueued.JobId);
        (await client.GetMaintenanceStatusAsync(adminAccount, token)).Should().NotBeNull();
        (await client.GetMaintenanceRunsAsync(25, adminAccount, token)).Should().NotBeNull();

        var stored = await db.MemoryJobs.AsNoTracking().Where(job => job.ProjectId == project).ToListAsync(token);
        var job = stored.Should().ContainSingle().Which;
        (job.Id, job.TenantId, job.OwnerUserId).Should().Be((enqueued.JobId, tenant.Id, admin.Id));
    }

    private static async Task AssertForbiddenAsync(Func<Task> send)
        => (await send.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
}
