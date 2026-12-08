using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Memory.Application;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Memory.McpServer;

internal sealed class PlatformTenantCreation(int publicPort, int privatePort, byte[] operatorCertificateHash)
{
    internal const string ConfigurationSection = "ContextHub:PlatformIsolation";
    internal const string TenantCreatePath = "/internal/platform/tenants";
    private const string TenantSecurityCreatePath = "/api/security/tenants";
    private static readonly object OperatorAuthorization = new();

    internal static PlatformTenantCreation? ReadIsolationProfile(IConfiguration configuration)
    {
        var settings = configuration.GetSection(ConfigurationSection);
        if (!settings.GetValue<bool>("Enabled")) return null;

        var publicPort = settings.GetValue<int>("PublicPort");
        var privatePort = settings.GetValue<int>("PrivatePort");
        var operatorHash = settings["OperatorCertificateSha256"]?.Trim();
        if (publicPort is < 1 or > 65535 || privatePort is < 1 or > 65535 || publicPort == privatePort ||
            operatorHash is not { Length: 64 } || operatorHash.Any(character => !char.IsAsciiHexDigit(character)) ||
            configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
            throw new InvalidOperationException("Platform isolation requires distinct loopback ports and an operator certificate SHA-256 pin. Additional Kestrel endpoints are unavailable in this profile.");

        return new(publicPort, privatePort, Convert.FromHexString(operatorHash));
    }

    internal void ConfigureListeners(KestrelServerOptions options)
    {
        options.Listen(IPAddress.Loopback, publicPort);
        options.Listen(IPAddress.Loopback, privatePort, listener => listener.UseHttps(https =>
        {
            https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
            // The independently enrolled leaf pin is the authority in the isolated profile.
            https.ClientCertificateValidation = (certificate, _, _) => IsOperatorCertificate(certificate);
        }));
    }

    internal async Task EnforceListenerAsync(HttpContext context, RequestDelegate next)
    {
        var privateListener = context.Connection.LocalPort == privatePort;
        var platformPath = context.Request.Path == TenantCreatePath;
        if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path == TenantSecurityCreatePath)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!privateListener && !platformPath)
        {
            await next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        if (!privateListener || !platformPath || !HttpMethods.IsPost(context.Request.Method) ||
            !IsOperatorCertificate(context.Features.Get<ITlsConnectionFeature>()?.ClientCertificate))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Items[OperatorAuthorization] = true;
        await next(context);
    }

    internal static bool IsAuthorizedOperator(HttpContext context)
        => context.Items.TryGetValue(OperatorAuthorization, out var authorized) && authorized is true;

    private bool IsOperatorCertificate(X509Certificate2? certificate)
    {
        var now = DateTime.UtcNow;
        return certificate is not null && certificate.NotBefore.ToUniversalTime() <= now &&
            certificate.NotAfter.ToUniversalTime() >= now &&
            CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256), operatorCertificateHash);
    }

    internal static void Map(WebApplication app, RouteGroupBuilder tenantSecurity, PlatformTenantCreation? isolation)
    {
        if (isolation is null)
        {
            tenantSecurity.MapPost("/tenants", CreateTenantAsync);
            return;
        }

        app.MapPost(TenantCreatePath, (HttpContext context, TenantCreateRequest request, ITenantSecurityService service, CancellationToken ct)
            => IsAuthorizedOperator(context)
                ? CreateTenantAsync(request, service, ct)
                : Task.FromResult<IResult>(Results.NotFound()));
    }

    private static async Task<IResult> CreateTenantAsync(TenantCreateRequest request, ITenantSecurityService service, CancellationToken ct)
    {
        try
        {
            return Results.Ok(await service.CreateTenantAsync(request, ct));
        }
        catch (InvalidOperationException ex)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["tenant"] = [ex.Message] });
        }
    }
}
