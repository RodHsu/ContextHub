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

public sealed class ManagedFileUploadAdmissionEndpointTests
{
    private const string Path = "/api/files/uploads/admission";
    private static readonly AdmitManagedFileUploadRequest Request = new("ContextHub", "fixture.txt", new string('a', 64), 16, "fixture", "fixture-key");

    [Theory]
    [InlineData(ManagedFileUploadAdmissionOutcome.ExactDuplicate)]
    [InlineData(ManagedFileUploadAdmissionOutcome.RequiresSemanticPurposeDecision)]
    public async Task Known_content_returns_only_logical_outcome_without_transfer_or_content_identity(ManagedFileUploadAdmissionOutcome outcome)
    {
        var fileId = outcome == ManagedFileUploadAdmissionOutcome.ExactDuplicate ? Guid.NewGuid() : (Guid?)null;
        var versionId = fileId.HasValue ? Guid.NewGuid() : (Guid?)null;
        var service = new Admission(new(outcome, fileId, versionId));
        await using var app = await Host(service);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(Path, Request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        service.Request.Should().Be(Request);
        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContain(Request.PlaintextSha256).And.NotContain("provider").And.NotContain("capability");
        var result = JsonSerializer.Deserialize<ManagedFileUploadAdmissionResult>(raw, JsonSerializerOptions.Web);
        result.Should().Be(new ManagedFileUploadAdmissionResult(outcome, fileId, versionId));
    }

    [Fact]
    public async Task Write_scope_is_required_before_admission()
    {
        var service = new Admission(new(ManagedFileUploadAdmissionOutcome.RequiresSemanticPurposeDecision));
        await using var app = await Host(service, writeScope: false);
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(Path, Request);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        service.Request.Should().BeNull();
    }

    [Fact]
    public async Task Invalid_and_consumed_admission_have_generic_uncacheable_errors()
    {
        var service = new Admission(new(ManagedFileUploadAdmissionOutcome.UploadRequired));
        await using var app = await Host(service);
        using var client = app.GetTestClient();
        service.Failure = new ArgumentException("fixture-private-identifier");
        using var invalid = await client.PostAsJsonAsync(Path, Request);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        invalid.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await invalid.Content.ReadAsStringAsync()).Should().Contain("InvalidUploadAdmission").And.NotContain("fixture-private-identifier");

        service.Failure = new ManagedFileUploadAdmissionConsumedException();
        using var consumed = await client.PostAsJsonAsync(Path, Request);
        consumed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        consumed.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await consumed.Content.ReadAsStringAsync()).Should().Contain("UploadAdmissionConsumed").And.NotContain(Request.IdempotencyKey);
    }

    private static async Task<WebApplication> Host(Admission service, bool writeScope = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IManagedFileUploadAdmissionService>(service);
        builder.Services.AddSingleton<IRequestActorAccessor>(new Actor(writeScope));
        builder.Services.AddAuthentication("synthetic").AddScheme<AuthenticationSchemeOptions, SyntheticAuthentication>("synthetic", _ => { });
        var app = builder.Build();
        app.MapGroup("/api/files").MapManagedFileUploadAdmission(true);
        await app.StartAsync();
        return app;
    }

    private sealed class Actor(bool writeScope) : IRequestActorAccessor
    {
        public ContextHubRequestActor Current { get; set; } = new(Guid.NewGuid(), Guid.NewGuid(), "synthetic", TenantUserRole.Member,
            writeScope ? [SecurityScopes.MemoryWrite] : [], ["ContextHub"], true);
    }

    private sealed class SyntheticAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity("synthetic")), "synthetic")));
    }

    private sealed class Admission(ManagedFileUploadAdmissionResult result) : IManagedFileUploadAdmissionService
    {
        public AdmitManagedFileUploadRequest? Request { get; private set; }
        public Exception? Failure { get; set; }

        public Task<ManagedFileUploadAdmissionResult> AdmitAsync(AdmitManagedFileUploadRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            return Failure is null ? Task.FromResult(result) : Task.FromException<ManagedFileUploadAdmissionResult>(Failure);
        }
    }
}
