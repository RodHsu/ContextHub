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

    [Fact]
    public async Task Upload_status_binds_page_without_a_mutation_header_and_returns_only_its_contract()
    {
        var id = Guid.NewGuid();
        ManagedUploadStatusRequest? received = null;
        var service = new Ranges((_, _) => throw new NotSupportedException(), status: request =>
        {
            received = request;
            return new ManagedUploadStatusResult(id, "Active", 7, 42, 100, DateTimeOffset.UnixEpoch, [3, 5], null, null);
        });
        await using var app = await HostAsync(service);
        using var client = app.GetTestClient();
        using var http = new HttpRequestMessage(HttpMethod.Get,
            $"/api/transfers/{id:D}/status?afterChunkIndex=2&limit=2&expectedRevision=7");
        http.Headers.Add("Authorization", "Bearer synthetic-auth");
        http.Headers.Add("X-ContextHub-Capability", Capability);
        using var response = await client.SendAsync(http);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        received.Should().Be(new ManagedUploadStatusRequest(id, Capability, 2, 2, 7));
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(Capability);
        using var json = JsonDocument.Parse(body);
        json.RootElement.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(
            ["sessionId", "state", "revision", "usedBytes", "totalBytes", "expiresAt", "committedChunkIndexes",
                "nextAfterChunkIndex", "plaintextSha256"]);
        json.RootElement.GetProperty("committedChunkIndexes").EnumerateArray().Select(item => item.GetInt32()).Should().Equal(3, 5);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task Upload_status_normalizes_errors_without_echoing_capabilities_or_private_details(HttpStatusCode expected)
    {
        var service = new Ranges((_, _) => throw new NotSupportedException(), status: _ => throw expected switch
        {
            HttpStatusCode.NotFound => new UnauthorizedAccessException(InternalDetail),
            HttpStatusCode.BadRequest => new ArgumentException(InternalDetail),
            _ => new ManagedUploadStatusRevisionChangedException()
        });
        await using var app = await HostAsync(service);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/transfers/{Guid.NewGuid():D}/status");
        request.Headers.Add("Authorization", "Bearer synthetic-auth");
        request.Headers.Add("X-ContextHub-Capability", Capability);
        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(expected);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(InternalDetail).And.NotContain(Capability);
        if (expected == HttpStatusCode.Conflict)
        {
            using var json = JsonDocument.Parse(body);
            json.RootElement.GetProperty("code").GetString().Should().Be("UploadStatusRevisionChanged");
        }
        else
        {
            body.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "StorageUnavailable")]
    [InlineData(HttpStatusCode.Conflict, "ContentMissing")]
    [InlineData(HttpStatusCode.Conflict, "IntegrityFailure")]
    public async Task Upload_completion_normalizes_storage_failure(HttpStatusCode expectedStatus, string expectedCode)
    {
        var service = new Ranges((_, _) => throw new NotSupportedException(), ReadFailure(expectedCode));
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

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "InvalidRange", "Requested managed file range is invalid.")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "StorageUnavailable", "Managed object storage is unavailable for reading.")]
    [InlineData(HttpStatusCode.Conflict, "ContentMissing", "Managed object content is unavailable.")]
    [InlineData(HttpStatusCode.Conflict, "IntegrityFailure", "Managed object content failed integrity validation.")]
    public async Task Failed_first_read_replaces_binary_headers_with_an_opaque_uncacheable_problem(
        HttpStatusCode expectedStatus, string expectedCode, string expectedTitle)
    {
        var service = new Ranges((_, _) => Task.FromException<long>(ReadFailure(expectedCode)));
        await using var app = await HostAsync(service);
        using var client = app.GetTestClient();
        using var request = CreateRequest(length: 4096);
        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(expectedStatus);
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
        problem.RootElement.GetProperty("status").GetInt32().Should().Be((int)expectedStatus);
        problem.RootElement.GetProperty("code").GetString().Should().Be(expectedCode);
        problem.RootElement.GetProperty("title").GetString().Should().Be(expectedTitle);
        problem.RootElement.TryGetProperty("detail", out _).Should().BeFalse();
        service.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Negative_length_is_checked_by_the_transfer_service_without_setting_a_negative_content_length()
    {
        var service = new Ranges((_, _) => Task.FromException<long>(new ManagedRangeOutsideBoundaryException()));
        await using var app = await HostAsync(service);
        using var client = app.GetTestClient();
        using var request = CreateRequest(length: -1);
        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentLength.Should().NotBe(-1);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        service.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData("InvalidRange")]
    [InlineData("StorageUnavailable")]
    [InlineData("ContentMissing")]
    [InlineData("IntegrityFailure")]
    public async Task Failed_later_read_aborts_without_appending_a_problem_to_the_binary_stream(string errorCode)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefix = new byte[] { 1, 2, 3, 4 };
        var service = new Ranges(async (response, ct) =>
        {
            await response.WriteAsync(prefix, ct);
            await response.FlushAsync(ct);
            await gate.Task.WaitAsync(ct);
            throw ReadFailure(errorCode);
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

    private static Exception ReadFailure(string errorCode)
        => errorCode switch
        {
            "InvalidRange" => new ManagedRangeOutsideBoundaryException(),
            "StorageUnavailable" => new ManagedObjectReadUnavailableException(),
            "ContentMissing" => new ManagedObjectContentMissingException(),
            "IntegrityFailure" => new ManagedObjectContentIntegrityException(),
            _ => throw new InvalidOperationException("Unexpected contract fixture code.")
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unclassified_errors_do_not_use_the_provider_or_integrity_contract(bool cryptographic)
    {
        var service = new Ranges((_, _) => Task.FromException<long>(cryptographic
            ? new CryptographicException(InternalDetail)
            : new InvalidOperationException("Managed object content is unavailable.")));
        await using var app = await HostAsync(service);
        using var client = app.GetTestClient();
        using var request = CreateRequest(length: 64);
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("StorageUnavailable")
            .And.NotContain("ContentMissing").And.NotContain("IntegrityFailure").And.NotContain(InternalDetail).And.NotContain(Capability);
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
        transfers.MapManagedUploadStatusEndpoint();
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

    private sealed class Ranges(Func<Stream, CancellationToken, Task<long>> copy, Exception? completionFailure = null,
        Func<ManagedUploadStatusRequest, ManagedUploadStatusResult>? status = null) : IManagedTransferService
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
        public Task<ManagedUploadStatusResult> GetUploadStatusAsync(ManagedUploadStatusRequest request, CancellationToken cancellationToken)
            => Task.FromResult(status is null ? throw new NotSupportedException() : status(request));
        public Task<ManagedTransferMutationResult> UploadChunkAsync(ManagedChunkWriteRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<ManagedTransferMutationResult> CompleteUploadAsync(Guid sessionId, string capability, long expectedRevision,
            string requestId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromException<ManagedTransferMutationResult>(completionFailure ?? new NotSupportedException());
        }
        public Task RevokeAsync(Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CancelUploadAsync(Guid sessionId, string capability, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RewrapObjectKeyAsync(Guid objectId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
