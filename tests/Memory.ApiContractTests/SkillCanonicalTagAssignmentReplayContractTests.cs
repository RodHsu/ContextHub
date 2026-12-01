using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.McpServer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.ApiContractTests;

public sealed class SkillCanonicalTagAssignmentReplayContractTests
{
    private const string PrivateFailure = "synthetic-unpublished-assignment-detail";
    private static readonly SkillCanonicalTagAssignmentRequest Command = new(Guid.NewGuid(), "Team/Project", Guid.NewGuid(), 7, "original-request");

    [Fact]
    public async Task Unknown_outcome_can_recover_the_original_request_on_the_same_assignment_route()
    {
        var store = new AssignmentService();
        await using var app = await CreateHostAsync(store);
        using var client = CreateClient(app, authenticated: true);
        using var unknown = await client.PostAsJsonAsync(PathFor(Command.SkillId), Command);
        unknown.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        unknown.Headers.CacheControl!.NoStore.Should().BeTrue();
        var errorBody = await unknown.Content.ReadAsStringAsync();
        errorBody.Should().NotContain(PrivateFailure);
        using var error = JsonDocument.Parse(errorBody);
        error.RootElement.GetProperty("code").GetString().Should().Be("RequestOutcomeUnknown");

        using var recovered = await client.PostAsJsonAsync(PathFor(Command.SkillId), Command);
        recovered.StatusCode.Should().Be(HttpStatusCode.OK);
        recovered.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await recovered.Content.ReadFromJsonAsync<SkillCanonicalTagAssignmentReceipt>()).Should().Be(store.OriginalReceipt);
        store.Requests.Should().Equal(Command, Command);
    }

    [Theory]
    [InlineData(false, true, HttpStatusCode.Unauthorized)]
    [InlineData(true, false, HttpStatusCode.Forbidden)]
    public async Task The_existing_assignment_route_checks_authentication_and_management_before_replay(
        bool authenticated, bool canManage, HttpStatusCode expected)
    {
        var store = new AssignmentService();
        await using var app = await CreateHostAsync(store, canManage);
        using var client = CreateClient(app, authenticated);
        using var response = await client.PostAsJsonAsync(PathFor(Command.SkillId), Command);

        response.StatusCode.Should().Be(expected);
        store.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Route_scope_mismatch_is_rejected_before_attempting_receipt_replay()
    {
        var store = new AssignmentService();
        await using var app = await CreateHostAsync(store);
        using var client = CreateClient(app, authenticated: true);
        using var response = await client.PostAsJsonAsync(PathFor(Guid.NewGuid()), Command);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("TargetMismatch");
        store.Requests.Should().BeEmpty();
    }

    private static async Task<WebApplication> CreateHostAsync(AssignmentService service, bool canManage = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<ISkillCanonicalTagAssignmentService>(service);
        builder.Services.AddSingleton<IRequestActorAccessor>(new TestActor(canManage));
        builder.Services.AddAuthentication("synthetic").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("synthetic", _ => { });
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        var skills = app.MapGroup("/api/skills");
        skills.RequireAuthIfEnabled(true);
        skills.MapSkillCanonicalTagAssignment(true);
        await app.StartAsync();
        return app;
    }

    private static HttpClient CreateClient(WebApplication app, bool authenticated)
    {
        var client = app.GetTestClient();
        if (authenticated) client.DefaultRequestHeaders.Add("X-Test-Authentication", "synthetic");
        return client;
    }

    private static string PathFor(Guid skillId) => $"/api/skills/{skillId:D}/canonical-tags";

    private sealed class TestActor(bool canManage) : IRequestActorAccessor
    {
        public ContextHubRequestActor Current { get; set; } = new(Guid.NewGuid(), Guid.NewGuid(), "synthetic", TenantUserRole.Member,
            canManage ? [SecurityScopes.SkillsManage] : [SecurityScopes.SkillsRead], [Command.ProjectId], true);
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            => Task.FromResult(Request.Headers.ContainsKey("X-Test-Authentication")
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(Scheme.Name)), Scheme.Name))
                : AuthenticateResult.NoResult());
    }

    private sealed class AssignmentService : ISkillCanonicalTagAssignmentService
    {
        public List<SkillCanonicalTagAssignmentRequest> Requests { get; } = [];
        public SkillCanonicalTagAssignmentReceipt OriginalReceipt { get; } = new(
            Guid.NewGuid(), Command.SkillId, Command.ProjectId, Command.DefinitionId, Guid.NewGuid(), Command.RequestId,
            Command.ExpectedDefinitionRevision, Command.ExpectedDefinitionRevision + 1, DateTimeOffset.UtcNow, Replayed: true);

        public Task<SkillCanonicalTagAssignmentReceipt> AssignAsync(SkillCanonicalTagAssignmentRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Requests.Count == 1
                ? Task.FromException<SkillCanonicalTagAssignmentReceipt>(new InvalidOperationException(PrivateFailure))
                : Task.FromResult(OriginalReceipt);
        }

        public Task<SkillCanonicalTagCandidatesResult> ListCandidatesAsync(
            Guid skillId, string? projectId, string? search, int offset, int limit, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
