using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using FluentAssertions;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.DashboardTests;

public sealed class DashboardFileDownloadEndpointTests
{
    private static readonly Guid TenantId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid UserId = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid FileId = Guid.Parse("10000000-0000-0000-0000-000000000003");
    private static readonly Guid VersionId = Guid.Parse("10000000-0000-0000-0000-000000000004");

    [Fact]
    public async Task Download_uses_the_authenticated_account_and_selected_version_and_returns_only_a_local_attachment()
    {
        byte[] expected = [9, 21, 37, 42];
        var upstream = new FixtureDownloadClient(() => CreateAttachment(expected, expected.Length));
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var (token, cookie) = await ReadTokenAsync(client);
        using var request = CreateSubmission(token, cookie);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle("nosniff");
        response.Headers.Should().NotContain(header => header.Key == "X-ContextHub-Capability");
        response.Content.Headers.ContentLength.Should().Be(expected.Length);
        response.Content.Headers.ContentDisposition!.FileNameStar.Should().Be("folder_版本.txt");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(expected);
        upstream.LastRequest.Should().Be(new DownloadInvocation("approved-project", FileId, VersionId, "review copy", TenantId, UserId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_token_or_token_for_a_different_account_does_not_open_the_stream(bool switchAccount)
    {
        var upstream = new FixtureDownloadClient(() => CreateAttachment([1], 1));
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var (token, cookie) = await ReadTokenAsync(client);
        using var request = CreateSubmission(switchAccount ? token : null, cookie);
        if (switchAccount) request.Headers.Add("X-Fixture-User", Guid.NewGuid().ToString("D"));

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        upstream.LastRequest.Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "unavailable")]
    [InlineData(HttpStatusCode.Found, "unavailable")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "retry")]
    public async Task Upstream_failures_redirect_only_to_the_local_files_page(HttpStatusCode status, string expectedMessage)
    {
        var upstream = new FixtureDownloadClient(() => new HttpResponseMessage(status)
        {
            Content = new StringContent("Synthetic private transport error."),
            Headers = { Location = new Uri("https://storage.example.test/hidden") }
        });
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var (token, cookie) = await ReadTokenAsync(client);
        using var request = CreateSubmission(token, cookie);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be($"/files?downloadStatus={expectedMessage}");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Content.Headers.ContentDisposition.Should().BeNull();
    }

    [Fact]
    public async Task A_stream_that_ends_before_the_first_byte_returns_a_retry_without_an_attachment()
    {
        var upstream = new FixtureDownloadClient(() => CreateAttachment([], expectedLength: 4));
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var (token, cookie) = await ReadTokenAsync(client);
        using var request = CreateSubmission(token, cookie);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/files?downloadStatus=retry");
        response.Content.Headers.ContentDisposition.Should().BeNull();
    }

    [Fact]
    public async Task A_short_stream_after_headers_never_completes_as_a_full_attachment()
    {
        var upstream = new FixtureDownloadClient(() => CreateAttachment([1, 2], expectedLength: 4));
        await using var app = await CreateAppAsync(upstream);
        using var client = app.GetTestClient();
        var (token, cookie) = await ReadTokenAsync(client);
        using var request = CreateSubmission(token, cookie);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.Content.Headers.ContentLength.Should().Be(4);
        var incomplete = await Record.ExceptionAsync(() => response.Content.ReadAsByteArrayAsync());
        incomplete.Should().Match<Exception>(failure =>
            failure is IOException || failure is HttpRequestException || failure is OperationCanceledException);
    }

    private static async Task<WebApplication> CreateAppAsync(FixtureDownloadClient upstream)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        builder.Services.AddAntiforgery();
        builder.Services.AddSingleton<IDashboardFileDownloadClient>(upstream);

        var app = builder.Build();
        app.UseRouting();
        app.Use(async (context, next) =>
        {
            var user = context.Request.Headers["X-Fixture-User"].FirstOrDefault() ?? UserId.ToString("D");
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new(ClaimTypes.Name, "fixture-admin"), new("contexthub:tenant_id", TenantId.ToString("D")), new("contexthub:user_id", user)],
                "fixture"));
            await next();
        });
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapGet("/fixture-token", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Text(antiforgery.GetAndStoreTokens(context).RequestToken!));
        app.MapDashboardFileDownload();
        await app.StartAsync();
        return app;
    }

    private static async Task<(string Token, string Cookie)> ReadTokenAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/fixture-token");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync(), response.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0]);
    }

    private static HttpRequestMessage CreateSubmission(string? token, string cookie)
    {
        var fields = new Dictionary<string, string> { ["ProjectId"] = " approved-project ", ["Purpose"] = " review copy " };
        if (token is not null) fields["__RequestVerificationToken"] = token;
        var request = new HttpRequestMessage(HttpMethod.Post, $"/files/{FileId:D}/versions/{VersionId:D}/download")
        {
            Content = new FormUrlEncodedContent(fields)
        };
        request.Headers.Add("Cookie", cookie);
        return request;
    }

    private static HttpResponseMessage CreateAttachment(byte[] bytes, int expectedLength)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentLength = expectedLength;
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = "folder/版本.txt" };
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        response.Headers.Add("X-ContextHub-Capability", "synthetic-internal-header");
        return response;
    }

    private sealed record DownloadInvocation(string Project, Guid File, Guid Version, string Purpose, Guid Tenant, Guid User);

    private sealed class FixtureDownloadClient(Func<HttpResponseMessage> createResponse) : IDashboardFileDownloadClient
    {
        public DownloadInvocation? LastRequest { get; private set; }

        public Task<HttpResponseMessage> OpenManagedFileDownloadAsync(string projectId, Guid fileId, Guid versionId, string purpose,
            DashboardExportAccount account, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastRequest = new DownloadInvocation(projectId, fileId, versionId, purpose, account.TenantId, account.UserId);
            return Task.FromResult(createResponse());
        }
    }
}
