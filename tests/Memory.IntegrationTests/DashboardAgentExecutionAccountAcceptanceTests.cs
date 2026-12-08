extern alias dashboard;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using DashboardAccount = dashboard::Memory.Dashboard.Services.DashboardExportAccount;
using DashboardActAsHandler = dashboard::Memory.Dashboard.Services.DashboardActAsDelegatingHandler;
using DashboardApiClient = dashboard::Memory.Dashboard.Services.IContextHubApiClient;

namespace Memory.IntegrationTests;

public sealed class DashboardAgentExecutionAccountAcceptanceTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Signed_in_execution_dashboard_and_audit_only_show_the_current_account()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using var backend = environment.GetFactory().WithWebHostBuilder(_ => { });
        backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var backendHttp = backend.CreateClient();
        await using var seed = backend.Services.CreateAsyncScope();
        var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenant = await db.TenantUsers.Where(user => user.Username == "contract-test-admin")
            .Select(user => user.Tenant!).SingleAsync(ct);
        var suffix = Guid.NewGuid().ToString("N");
        var firstPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var secondPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var first = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"execution-first-{suffix}", firstPassword);
        var second = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"execution-second-{suffix}", secondPassword);
        db.TenantUsers.AddRange(first, second);
        await db.SaveChangesAsync(ct);

        await using var dashboard = SignedInDashboardFixture.Create(backendHttp.BaseAddress!, environment.PostgresConnectionString);
        var firstAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, first.Username, firstPassword, "/agent-executions", ct);
        var secondAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, second.Username, secondPassword, "/agent-executions", ct);
        await using var scope = dashboard.Services.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<DashboardApiClient>();
        using var actorHttp = new HttpClient(new DashboardActAsHandler(new HttpContextAccessor())
        {
            InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false }
        })
        { BaseAddress = backendHttp.BaseAddress };
        actorHttp.DefaultRequestHeaders.Authorization = new("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var project = $"Execution-{suffix}/audit";
        var firstExecution = await PrepareAsync(firstAccount, "first-repository");
        var secondExecution = await PrepareAsync(secondAccount, "second-repository");

        await AssertAccountReadsAsync(firstAccount, firstExecution, secondExecution);
        await AssertAccountReadsAsync(secondAccount, secondExecution, firstExecution);
        await AssertAccountReadsAsync(firstAccount, firstExecution, secondExecution);

        async Task<AgentExecutionResult> PrepareAsync(DashboardAccount account, string repository)
        {
            var item = await client.CreateProjectWorkItemAsync(new(project, $"Fixture for {repository}"), account, ct);
            var body = new AgentExecutionPrepareRequest(item.Id, project, repository,
                "Verify execution read-back with an authenticated account.", ["Read the matching package"], ["fixture:work-item"],
                ["Keep item status"], ["read"], ["Verify the audit"], "Codex", [],
                Priority: 50, MaxAttempts: 1, SkillResolutionId: null, IdempotencyKey: $"prepare-{item.Id:N}");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/agent-executions/prepare")
            {
                Content = JsonContent.Create(body)
            };
            request.Options.Set(DashboardAccount.RequestOption, account);
            using var response = await actorHttp.SendAsync(request, ct);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            var execution = Assert.IsType<AgentExecutionResult>(await response.Content.ReadFromJsonAsync<AgentExecutionResult>(ct));
            execution.WorkItemId.Should().Be(item.Id);
            return execution;
        }

        async Task AssertAccountReadsAsync(DashboardAccount account, AgentExecutionResult own, AgentExecutionResult other)
        {
            var summary = await client.GetAgentExecutionDashboardAsync(project, account, ct);
            summary.ProjectId.Should().Be(project);
            var row = summary.Recent.Should().ContainSingle().Which;
            row.Id.Should().Be(own.Id);
            summary.Counts[AgentExecutionStatus.Ready].Should().Be(1);

            var detail = Assert.IsType<AgentExecutionResult>(await client.GetAgentExecutionAsync(own.Id, account, ct));
            (detail.Id, detail.ProjectId, detail.WorkItemId, detail.PackageHash).Should().Be((own.Id, project, own.WorkItemId, own.PackageHash));
            detail.Package.ExecutionId.Should().Be(own.Id);
            detail.Events.Should().ContainSingle(item => item.EventType == AgentExecutionEventType.Prepared);
            (await client.GetAgentExecutionAsync(other.Id, account, ct)).Should().BeNull();
        }
    }
}
