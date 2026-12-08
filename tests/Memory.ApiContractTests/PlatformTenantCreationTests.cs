using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Memory.Application;
using Memory.Domain;
using Memory.McpServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.ApiContractTests;

public sealed class PlatformTenantCreationTests
{
    private const string TenantCreatePath = "/api/security/tenants";
    private static readonly TenantCreateRequest NewTenant = new("synthetic-tenant", "Synthetic tenant");

    [Fact]
    public async Task Enabled_profile_requires_the_private_tls_listener_and_enrolled_certificate()
    {
        using var serverCertificate = CreateCertificate(client: false);
        using var operatorCertificate = CreateCertificate(client: true);
        using var unrecognizedCertificate = CreateCertificate(client: true);
        var (publicPort, privatePort) = SelectLoopbackPorts();
        var builder = WebApplication.CreateBuilder();
        var isolation = Assert.IsType<PlatformTenantCreation>(PlatformTenantCreation.ReadIsolationProfile(
            CreateProfile(publicPort, privatePort, operatorCertificate.GetCertHashString(HashAlgorithmName.SHA256))));
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ConfigureHttpsDefaults(https => https.ServerCertificate = serverCertificate);
            isolation.ConfigureListeners(options);
        });
        var service = RegisterFakeService(builder);
        await using var app = builder.Build();
        app.Use(isolation.EnforceListenerAsync);
        MapFixtureRoutes(app, isolation);
        await app.StartAsync();

        using var tenantClient = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{publicPort}")
        };
        tenantClient.DefaultRequestHeaders.Add("X-Fixture-Tenant-Admin", "authorized");
        using var publicCreate = await tenantClient.PostAsJsonAsync(TenantCreatePath, NewTenant);
        using var publicPlatformCreate = await tenantClient.PostAsJsonAsync(PlatformTenantCreation.TenantCreatePath, NewTenant);
        using var publicRead = await tenantClient.GetAsync(TenantCreatePath);
        Assert.Equal(HttpStatusCode.NotFound, publicCreate.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, publicPlatformCreate.StatusCode);
        Assert.Equal(HttpStatusCode.OK, publicRead.StatusCode);

        using var noCertificate = CreatePrivateClient(privatePort, serverCertificate);
        using var wrongCertificate = CreatePrivateClient(privatePort, serverCertificate, unrecognizedCertificate);
        await Assert.ThrowsAsync<HttpRequestException>(() => noCertificate.PostAsJsonAsync(PlatformTenantCreation.TenantCreatePath, NewTenant));
        await Assert.ThrowsAsync<HttpRequestException>(() => wrongCertificate.PostAsJsonAsync(PlatformTenantCreation.TenantCreatePath, NewTenant));
        Assert.Equal(0, service.Created);

        using var operatorClient = CreatePrivateClient(privatePort, serverCertificate, operatorCertificate);
        using var privateRead = await operatorClient.GetAsync(TenantCreatePath);
        using var privateGet = await operatorClient.GetAsync(PlatformTenantCreation.TenantCreatePath);
        Assert.Equal(HttpStatusCode.NotFound, privateRead.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, privateGet.StatusCode);

        using var privateCreate = await operatorClient.PostAsJsonAsync(PlatformTenantCreation.TenantCreatePath, NewTenant);
        Assert.Equal(HttpStatusCode.OK, privateCreate.StatusCode);
        var created = Assert.IsType<TenantResult>(await privateCreate.Content.ReadFromJsonAsync<TenantResult>());
        Assert.Equal(NewTenant.Slug, created.Slug);
        Assert.Equal(1, service.Created);
    }

    [Fact]
    public async Task Disabled_profile_keeps_creation_on_the_existing_guarded_tenant_route()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var service = RegisterFakeService(builder);
        Assert.Null(PlatformTenantCreation.ReadIsolationProfile(new ConfigurationManager()));
        await using var app = builder.Build();
        MapFixtureRoutes(app, isolation: null);
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var denied = await client.PostAsJsonAsync(TenantCreatePath, NewTenant);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        client.DefaultRequestHeaders.Add("X-Fixture-Tenant-Admin", "authorized");
        using var allowed = await client.PostAsJsonAsync(TenantCreatePath, NewTenant);
        using var privateRoute = await client.PostAsJsonAsync(PlatformTenantCreation.TenantCreatePath, NewTenant);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, privateRoute.StatusCode);
        Assert.Equal(1, service.Created);
    }

    [Theory]
    [InlineData("PrivatePort", "19080")]
    [InlineData("PrivatePort", "0")]
    [InlineData("OperatorCertificateSha256", "")]
    [InlineData("OperatorCertificateSha256", "malformed")]
    public void Malformed_enabled_profile_fails_startup_configuration(string key, string value)
    {
        var settings = CreateProfile(19080, 19443, new string('a', 64));
        settings[$"{PlatformTenantCreation.ConfigurationSection}:{key}"] = value;
        Assert.Throws<InvalidOperationException>(() => PlatformTenantCreation.ReadIsolationProfile(settings));
    }

    [Fact]
    public void Enabled_profile_rejects_additional_configured_listeners()
    {
        var settings = CreateProfile(19080, 19443, new string('a', 64));
        settings["Kestrel:Endpoints:Extra:Url"] = "http://127.0.0.1:19081";
        Assert.Throws<InvalidOperationException>(() => PlatformTenantCreation.ReadIsolationProfile(settings));
    }

    private static ConfigurationManager CreateProfile(int publicPort, int privatePort, string operatorPin)
    {
        var settings = new ConfigurationManager();
        var section = PlatformTenantCreation.ConfigurationSection;
        settings[$"{section}:Enabled"] = "true";
        settings[$"{section}:PublicPort"] = publicPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        settings[$"{section}:PrivatePort"] = privatePort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        settings[$"{section}:OperatorCertificateSha256"] = operatorPin;
        return settings;
    }

    private static void MapFixtureRoutes(WebApplication app, PlatformTenantCreation? isolation)
    {
        var security = app.MapGroup("/api/security");
        security.AddEndpointFilter((context, next) =>
            context.HttpContext.Request.Headers["X-Fixture-Tenant-Admin"] == "authorized"
                ? next(context)
                : ValueTask.FromResult<object?>(Results.StatusCode(StatusCodes.Status403Forbidden)));
        security.MapGet("/tenants", () => Results.Ok());
        PlatformTenantCreation.Map(app, security, isolation);
    }

    private static TenantSecurityFake RegisterFakeService(WebApplicationBuilder builder)
    {
        var service = DispatchProxy.Create<ITenantSecurityService, TenantSecurityFake>();
        builder.Services.AddSingleton(service);
        return (TenantSecurityFake)service;
    }

    private static (int PublicPort, int PrivatePort) SelectLoopbackPorts()
    {
        var first = new TcpListener(IPAddress.Loopback, 0);
        var second = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            first.Start();
            second.Start();
            return (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
        }
        finally
        {
            first.Stop();
            second.Stop();
        }
    }

    private static X509Certificate2 CreateCertificate(bool client)
    {
        using var key = RSA.Create(2048);
        var label = client ? "Synthetic platform operator" : "Synthetic loopback server";
        var request = new CertificateRequest($"CN={label}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(client ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1") }, true));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddHours(-1), now.AddHours(1));
    }

    private static HttpClient CreatePrivateClient(int port, X509Certificate2 server, X509Certificate2? client = null)
    {
        var serverHash = server.GetCertHash(HashAlgorithmName.SHA256);
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) => certificate is not null &&
                CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256), serverHash)
        };
        if (client is not null) handler.ClientCertificates.Add(client);
        return new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{port}") };
    }

    public class TenantSecurityFake : DispatchProxy
    {
        private int _created;
        public int Created => Volatile.Read(ref _created);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(ITenantSecurityService.CreateTenantAsync) || args?[0] is not TenantCreateRequest request)
                throw new InvalidOperationException("Unexpected fixture security operation.");

            Interlocked.Increment(ref _created);
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new TenantResult(Guid.NewGuid(), request.Slug, request.DisplayName, TenantStatus.Active, now, now));
        }
    }
}
