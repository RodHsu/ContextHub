using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.McpServer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.ApiContractTests;

public sealed class ManagedTransferContentEndpointTests
{
    private const string Capability = "synthetic-transfer-capability";
    private const string InternalDetail = "synthetic-provider-location";

    [Theory]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, "StorageUnavailable")]
    [InlineData(false, HttpStatusCode.Conflict, "ContentMissing")]
    public async Task Upload_completion_normalizes_storage_failure(bool providerUnavailable, HttpStatusCode expectedStatus, string expectedCode)
    {
        Exception failure = providerUnavailable ? new ManagedObjectReadUnavailableException() : new ManagedObjectContentMissingException();
        var service = new Ranges((_, _) => throw new NotSupportedException(), failure);
        await using var app = await HostAsync(service);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/transfers/{Guid.NewGuid():D}/complete");
        request.Headers.Add("Authorization", "Bearer synthetic-auth");
        request.Headers.Add("X-ContextHub-Capability", Capability);
        request.Headers.Add("X-Transfer-Revision", "2");
        request.Headers.Add("X-Request-Id", "synthetic-complete");
        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(expectedStatus);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.Location.Should().BeNull();
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(InternalDetail).And.NotContain(Capability);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("code").GetString().Should().Be(expectedCode);
        problem.RootElement.TryGetProperty("detail", out _).Should().BeFalse();
        service.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Unavailable_first_read_replaces_binary_headers_with_an_opaque_uncacheable_problem()
    {
        var service = new Ranges((_, _) => Task.FromException<long>(new ManagedObjectReadUnavailableException()));
        await using var app = await HostAsync(service);
        using var client = app.GetTestClient();
        using var request = CreateRequest(length: 4096);
        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        response.Content.Headers.ContentLength.Should().NotBe(4096);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        response.Headers.GetValues("X-Correlation-Id").Should().Equal("synthetic-correlation");
        response.Headers.Location.Should().BeNull();
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(InternalDetail).And.NotContain(Capability);
        response.Headers.ToString().Should().NotContain(InternalDetail).And.NotContain(Capability);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(503);
        problem.RootElement.GetProperty("code").GetString().Should().Be("StorageUnavailable");
        problem.RootElement.GetProperty("title").GetString().Should().Be("Managed object storage is unavailable for reading.");
        problem.RootElement.TryGetProperty("detail", out _).Should().BeFalse();
        service.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Unavailable_later_read_aborts_without_appending_a_problem_to_the_binary_stream()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefix = new byte[] { 1, 2, 3, 4 };
        var service = new Ranges(async (response, ct) =>
        {
            await response.WriteAsync(prefix, ct);
            await response.FlushAsync(ct);
            await gate.Task.WaitAsync(ct);
            throw new ManagedObjectReadUnavailableException();
        });
        await using var app = await HostAsync(service);
        using var client = app.GetTestClient();
        using var request = CreateRequest(length: 64);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
            response.Content.Headers.ContentLength.Should().Be(64);
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            var received = new byte[prefix.Length];
            await body.ReadExactlyAsync(received, timeout.Token);
            received.Should().Equal(prefix);
            gate.TrySetResult();

            var read = () => body.ReadAsync(new byte[128].AsMemory(), timeout.Token).AsTask();
            await read.Should().ThrowAsync<IOException>();
            timeout.IsCancellationRequested.Should().BeFalse();
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_and_integrity_errors_remain_outside_the_unavailable_http_contract(bool integrity)
    {
        var service = new Ranges((_, _) => Task.FromException<long>(integrity
            ? new CryptographicException(InternalDetail)
            : new InvalidOperationException("Managed object content is unavailable.")));
        await using var app = await HostAsync(service);
        using var client = app.GetTestClient();
        using var request = CreateRequest(length: 64);
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("StorageUnavailable")
            .And.NotContain(InternalDetail).And.NotContain(Capability);
    }

    [Fact]
    public async Task Authentication_rejects_before_admitting_any_storage_read()
    {
        var service = new Ranges((_, _) => Task.FromException<long>(new ManagedObjectReadUnavailableException()));
        await using var app = await HostAsync(service);
        using var client = app.GetTestClient();
        using var request = CreateRequest(length: 64);
        request.Headers.Remove("Authorization");
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        service.Calls.Should().Be(0);
    }

    private static HttpRequestMessage CreateRequest(int length)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/transfers/{Guid.NewGuid():D}/content?offset=0&length={length}");
        request.Headers.Add("Authorization", "Bearer synthetic-auth");
        request.Headers.Add("X-ContextHub-Capability", Capability);
        request.Headers.Add("X-Transfer-Revision", "1");
        request.Headers.Add("X-Request-Id", "synthetic-range");
        return request;
    }

    private static async Task<WebApplication> HostAsync(Ranges service)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IManagedTransferService>(service);
        builder.Services.AddProblemDetails();
        builder.Services.AddAuthentication("synthetic").AddScheme<AuthenticationSchemeOptions, SyntheticAuthentication>("synthetic", _ => { });
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Correlation-Id"] = "synthetic-correlation";
            await next(context);
        });
        var transfers = app.MapGroup("/api/transfers").RequireAuthorization();
        transfers.MapManagedTransferContentEndpoint();
        transfers.MapManagedTransferCompletionEndpoint();
        await app.StartAsync();
        return app;
    }

    private sealed class SyntheticAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
            Request.Headers.Authorization == "Bearer synthetic-auth"
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity("synthetic")), "synthetic"))
                : AuthenticateResult.NoResult());
    }

    private sealed class Ranges(Func<Stream, CancellationToken, Task<long>> copy, Exception? completionFailure = null) : IManagedTransferService
    {
        public int Calls { get; private set; }

        public Task<long> CopyRangeAsync(ManagedRangeReadRequest request, Stream destination, CancellationToken cancellationToken)
        {
            Calls++;
            return copy(destination, cancellationToken);
        }

        public Task<ManagedTransferSessionResult> CreateUploadAsync(CreateManagedUploadRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<ManagedTransferSessionResult> CreateDownloadAsync(CreateManagedDownloadRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<ManagedTransferMutationResult> UploadChunkAsync(ManagedChunkWriteRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<ManagedTransferMutationResult> CompleteUploadAsync(Guid sessionId, string capability, long expectedRevision,
            string requestId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromException<ManagedTransferMutationResult>(completionFailure ?? new NotSupportedException());
        }
        public Task RevokeAsync(Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RewrapObjectKeyAsync(Guid objectId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
