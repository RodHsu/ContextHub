using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Memory.Dashboard.Services;

internal static class DashboardPasskeyLoginEndpoints
{
    internal const string CookieName = "__Host-ContextHub.Passkey";
    private const int MaxCookieLength = 3800;
    private const int MaxReturnUrlLength = 1024;
    private const int MaxCredentialBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static void MapDashboardPasskeyLogin(this IEndpointRouteBuilder routes,
        Func<HttpContext, TenantUser, string?, int, Task<string>> signIn)
    {
        var login = routes.MapGroup("/account/login/passkey").RequireRateLimiting("dashboard-login");
        login.AddEndpointFilter(ValidateRequestAsync);
        login.MapPost("/options", StartAsync).WithMetadata(new RequestSizeLimitAttribute(4096));
        login.MapPost("/complete", (FinishRequest request, HttpContext context) => CompleteAsync(request, context, signIn))
            .WithMetadata(new RequestSizeLimitAttribute(MaxCredentialBytes + 1024));
    }

    internal static bool IsAvailable(HttpContext? context)
    {
        if (context is null || context.User.Identity?.IsAuthenticated == true || !context.Request.IsHttps)
            return false;

        var options = context.RequestServices.GetRequiredService<IOptions<StepUpAuthenticationOptions>>().Value;
        if (string.IsNullOrWhiteSpace(options.WebAuthnRpId) ||
            !Uri.TryCreate(RequestOrigin(context), UriKind.Absolute, out var origin))
            return false;

        var rpId = options.WebAuthnRpId.Trim();
        return (origin.Host.Equals(rpId, StringComparison.OrdinalIgnoreCase) ||
                origin.Host.EndsWith("." + rpId, StringComparison.OrdinalIgnoreCase)) &&
            options.WebAuthnOrigins.Any(allowed => string.Equals(allowed.Trim(), RequestOrigin(context), StringComparison.Ordinal)) &&
            context.RequestServices.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IApplicationDbContext));
    }

    private static async ValueTask<object?> ValidateRequestAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAvailable(context)) return Reject(StatusCodes.Status403Forbidden);

        var origin = context.Request.Headers.Origin;
        var verificationToken = context.Request.Headers["RequestVerificationToken"];
        if (origin.Count != 1 || !string.Equals(origin[0], RequestOrigin(context), StringComparison.Ordinal) ||
            verificationToken.Count != 1 || string.IsNullOrWhiteSpace(verificationToken[0]))
            return Reject(StatusCodes.Status400BadRequest);

        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            return Reject(StatusCodes.Status400BadRequest);
        }

        return await next(invocation);
    }

    private static IResult StartAsync(StartRequest request, HttpContext context)
    {
        var services = context.RequestServices;
        var clock = services.GetRequiredService<IClock>();
        var settings = services.GetRequiredService<IOptions<StepUpAuthenticationOptions>>().Value;
        var authentication = services.GetRequiredService<DashboardPasskeyAuthenticationService>();

        var now = clock.UtcNow;
        var challenge = new DashboardPasskeyChallenge(Guid.NewGuid(), authentication.CreateOptions(), now,
            now + settings.NormalizedWebAuthnChallengeTtl);
        var returnUrl = request.ReturnUrl is { Length: <= MaxReturnUrlLength } ? request.ReturnUrl : null;
        var state = new LoginState(challenge, RequestOrigin(context), DashboardRouting.NormalizeReturnUrl(returnUrl));
        var ticket = GetProtector(services).Protect(JsonSerializer.Serialize(state, JsonOptions));
        if (ticket.Length > MaxCookieLength) return Reject(StatusCodes.Status400BadRequest);

        var cookie = ChallengeCookie();
        cookie.Expires = challenge.ExpiresAt;
        context.Response.Cookies.Append(CookieName, ticket, cookie);
        return Results.Ok(new
        {
            ceremonyId = challenge.Id,
            options = JsonSerializer.Deserialize<JsonElement>(challenge.OptionsJson),
            challenge.ExpiresAt
        });
    }

    private static async Task<IResult> CompleteAsync(FinishRequest request, HttpContext context,
        Func<HttpContext, TenantUser, string?, int, Task<string>> signIn)
    {
        var services = context.RequestServices;
        var ticket = context.Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(ticket)) return Reject(StatusCodes.Status401Unauthorized);
        var state = ReadState(services, ticket);
        if (state is null || state.Challenge.Id != request.CeremonyId ||
            !string.Equals(state.Origin, RequestOrigin(context), StringComparison.Ordinal))
            return Reject(StatusCodes.Status401Unauthorized);

        context.Response.Cookies.Delete(CookieName, ChallengeCookie());
        if (request.Credential.ValueKind != JsonValueKind.Object || !IsAssertionOrigin(request.Credential, state.Origin))
            return Reject(StatusCodes.Status401Unauthorized);

        var credentialJson = request.Credential.GetRawText();
        if (Encoding.UTF8.GetByteCount(credentialJson) > MaxCredentialBytes) return Reject(StatusCodes.Status400BadRequest);

        var settings = await services.GetRequiredService<IInstanceSettingsService>()
            .GetDashboardAuthenticationSettingsAsync(context.RequestAborted);
        var user = await services.GetRequiredService<DashboardPasskeyAuthenticationService>()
            .AuthenticateAsync(state.Challenge, credentialJson, context.RequestAborted);
        if (user is null) return Reject(StatusCodes.Status401Unauthorized);

        var url = await signIn(context, user, state.ReturnUrl, settings.SessionTimeoutMinutes);
        return Results.Ok(new { returnUrl = url });
    }

    private static bool IsAssertionOrigin(JsonElement assertion, string origin)
    {
        if (!assertion.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("clientDataJSON", out var encoded) || encoded.ValueKind != JsonValueKind.String ||
            encoded.GetString() is not { Length: > 0 and <= 8192 } data)
            return false;

        try
        {
            using var document = JsonDocument.Parse(WebEncoders.Base64UrlDecode(data));
            var clientData = document.RootElement;
            return clientData.ValueKind == JsonValueKind.Object &&
                clientData.TryGetProperty("origin", out var signedOrigin) && signedOrigin.ValueKind == JsonValueKind.String &&
                string.Equals(signedOrigin.GetString(), origin, StringComparison.Ordinal) &&
                (!clientData.TryGetProperty("crossOrigin", out var crossOrigin) || crossOrigin.ValueKind == JsonValueKind.False);
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            return false;
        }
    }

    private static LoginState? ReadState(IServiceProvider services, string ticket)
    {
        if (ticket.Length > MaxCookieLength) return null;
        try
        {
            return JsonSerializer.Deserialize<LoginState>(GetProtector(services).Unprotect(ticket), JsonOptions);
        }
        catch (Exception exception) when (exception is JsonException or CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static IResult Reject(int statusCode)
        => Results.Json(new { error = "PasskeySignInUnavailable" }, statusCode: statusCode);

    private static IDataProtector GetProtector(IServiceProvider services)
        => services.GetRequiredService<IDataProtectionProvider>().CreateProtector("ContextHub.Dashboard.PasskeyLogin.v1");

    private static string RequestOrigin(HttpContext context) => $"https://{context.Request.Host.Value}";

    private static CookieOptions ChallengeCookie() => new()
    {
        Path = "/",
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        IsEssential = true
    };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record StartRequest(string? ReturnUrl);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record FinishRequest(Guid CeremonyId, JsonElement Credential);

    private sealed record LoginState(DashboardPasskeyChallenge Challenge, string Origin, string ReturnUrl);
}
