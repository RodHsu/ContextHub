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
using Microsoft.Extensions.DependencyInjection;
using DashboardApiClient = dashboard::Memory.Dashboard.Services.IContextHubApiClient;

namespace Memory.IntegrationTests;

public sealed class DashboardRetentionAccountAcceptanceTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Dashboard_retention_preview_and_history_stay_with_the_signed_in_tenant()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using var backend = environment.GetFactory().WithWebHostBuilder(_ => { });
        backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var backendHttp = backend.CreateClient();
        await using var seed = backend.Services.CreateAsyncScope();
        var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var first = await CreateTenantAsync();
        var second = await CreateTenantAsync();

        await using var dashboard = SignedInDashboardFixture.Create(backendHttp.BaseAddress!, environment.PostgresConnectionString);
        var firstAccount = await SignedInDashboardFixture.SignInAsync(dashboard, first.Tenant.Slug, first.Admin.Username, first.Password, "/retention", ct);
        var secondAccount = await SignedInDashboardFixture.SignInAsync(dashboard, second.Tenant.Slug, second.Admin.Username, second.Password, "/retention", ct);
        await using var scope = dashboard.Services.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<DashboardApiClient>();

        var firstResult = await client.RunMemoryDataRetentionAsync(new(Mode: MemoryDataRetentionRunMode.PreviewDelete), firstAccount, ct);
        var secondResult = await client.RunMemoryDataRetentionAsync(new(Mode: MemoryDataRetentionRunMode.PreviewDelete), secondAccount, ct);
        firstResult.DeletedMemoryItems.Should().Be(1);
        secondResult.DeletedMemoryItems.Should().Be(1);
        firstResult.AffectedProjectIds.Should().ContainSingle().Which.Should().Be(first.Item.ProjectId);
        secondResult.AffectedProjectIds.Should().ContainSingle().Which.Should().Be(second.Item.ProjectId);
        firstResult.AutoDeleteCandidates.Should().ContainSingle().Which.MemoryId.Should().Be(first.Item.Id);
        secondResult.AutoDeleteCandidates.Should().ContainSingle().Which.MemoryId.Should().Be(second.Item.Id);

        var firstHistory = await client.GetMaintenanceRunsAsync(50, firstAccount, ct);
        var secondHistory = await client.GetMaintenanceRunsAsync(50, secondAccount, ct);
        firstHistory.Should().Contain(run => run.Id == firstResult.RunId);
        firstHistory.Should().NotContain(run => run.Id == secondResult.RunId);
        secondHistory.Should().Contain(run => run.Id == secondResult.RunId);
        secondHistory.Should().NotContain(run => run.Id == firstResult.RunId);

        var remaining = await db.MemoryItems.AsNoTracking()
            .CountAsync(item => item.Id == first.Item.Id || item.Id == second.Item.Id, ct);
        remaining.Should().Be(2);

        async Task<(Tenant Tenant, TenantUser Admin, string Password, MemoryItem Item)> CreateTenantAsync()
        {
            var tenant = new Tenant { Slug = $"retention-scope-{Guid.NewGuid():N}", DisplayName = "Retention scope test tenant" };
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync(ct);
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var admin = SignedInDashboardFixture.CreateAdmin(tenant.Id, "retention-admin", password);
            db.TenantUsers.Add(admin);
            await db.SaveChangesAsync(ct);
            var archivedAt = DateTimeOffset.UtcNow.AddDays(-500);
            var item = new MemoryItem
            {
                TenantId = tenant.Id,
                OwnerUserId = admin.Id,
                ExternalKey = $"archived-{Guid.NewGuid():N}",
                Title = "Archived retention scope fixture",
                Scope = MemoryScope.Project,
                MemoryType = MemoryType.Episode,
                Status = MemoryStatus.Archived,
                CreatedAt = archivedAt,
                UpdatedAt = archivedAt
            };
            db.MemoryItems.Add(item);
            await db.SaveChangesAsync(ct);
            return (tenant, admin, password, item);
        }
    }
}
