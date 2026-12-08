using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Hosting;

namespace Memory.ApiContractTests;

public sealed class ProjectScopedResourceEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Project_grants_and_execution_dashboards_distinguish_nested_and_literal_percent_ids()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using var backend = environment.GetFactory().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = backend.CreateClient();
        var suffix = Guid.NewGuid().ToString("N");
        var nested = $"Route-{suffix}/child";
        var literal = $"Route-{suffix}%2Fchild";

        using var tenantResponse = await client.PostAsJsonAsync("/api/security/tenants",
            new TenantCreateRequest($"route-{suffix[..16]}", "Route identity isolation fixture"), ct);
        tenantResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var tenant = Assert.IsType<TenantResult>(await tenantResponse.Content.ReadFromJsonAsync<TenantResult>(ct));
        var grantPath = $"/api/security/tenants/{tenant.Id:D}/project-grants";
        var nestedGrant = await GrantAsync(nested, canWrite: false);
        var literalGrant = await GrantAsync(literal, canWrite: true);
        nestedGrant.Id.Should().NotBe(literalGrant.Id);
        var grants = await client.GetFromJsonAsync<TenantProjectGrantResult[]>(grantPath, ct);
        grants.Should().HaveCount(2);
        grants.Should().ContainSingle(row => row.ProjectId == nested && !row.CanWrite);
        grants.Should().ContainSingle(row => row.ProjectId == literal && row.CanWrite);

        var nestedExecution = await PrepareAsync(nested, "nested");
        var literalExecution = await PrepareAsync(literal, "literal");
        var nestedDashboard = await ReadDashboardAsync(nested);
        var literalDashboard = await ReadDashboardAsync(literal);
        nestedDashboard.ProjectId.Should().Be(nested);
        nestedDashboard.Recent.Should().ContainSingle(execution => execution.Id == nestedExecution.Id);
        literalDashboard.ProjectId.Should().Be(literal);
        literalDashboard.Recent.Should().ContainSingle(execution => execution.Id == literalExecution.Id);

        async Task<TenantProjectGrantResult> GrantAsync(string projectId, bool canWrite)
        {
            using var response = await client.PutAsJsonAsync($"{grantPath}/{Uri.EscapeDataString(projectId)}",
                new { CanRead = true, CanWrite = canWrite, CanManageTokens = false }, ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var grant = Assert.IsType<TenantProjectGrantResult>(await response.Content.ReadFromJsonAsync<TenantProjectGrantResult>(ct));
            grant.ProjectId.Should().Be(projectId);
            grant.TenantId.Should().Be(tenant.Id);
            return grant;
        }

        async Task<AgentExecutionResult> PrepareAsync(string projectId, string variant)
        {
            using var workItemResponse = await client.PostAsJsonAsync("/api/work-items",
                new ProjectWorkItemCreateRequest(projectId, $"Route fixture {variant}"), ct);
            workItemResponse.StatusCode.Should().Be(HttpStatusCode.Created);
            var workItem = Assert.IsType<ProjectWorkItemResult>(await workItemResponse.Content.ReadFromJsonAsync<ProjectWorkItemResult>(ct));
            using var prepareResponse = await client.PostAsJsonAsync("/api/agent-executions/prepare",
                new AgentExecutionPrepareRequest(workItem.Id, projectId, "workspace-route-fixture", "Verify the project route.",
                    ["Read the execution dashboard"], ["fixture:work-item"], ["Keep the source state"], ["read"],
                    ["Verify the original ProjectId"], "Codex", [], Priority: 50, MaxAttempts: 2,
                    SkillResolutionId: null, IdempotencyKey: $"route-{variant}-{suffix}"), ct);
            prepareResponse.StatusCode.Should().Be(HttpStatusCode.Created);
            return Assert.IsType<AgentExecutionResult>(await prepareResponse.Content.ReadFromJsonAsync<AgentExecutionResult>(ct));
        }

        async Task<AgentExecutionDashboardResult> ReadDashboardAsync(string projectId)
            => Assert.IsType<AgentExecutionDashboardResult>(await client.GetFromJsonAsync<AgentExecutionDashboardResult>(
                $"/api/agent-executions/dashboard/{Uri.EscapeDataString(projectId)}", ct));
    }
}
