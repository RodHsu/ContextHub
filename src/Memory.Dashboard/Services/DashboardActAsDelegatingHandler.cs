using System.Security.Claims;
using Memory.Domain;
using Microsoft.AspNetCore.Components.Authorization;

namespace Memory.Dashboard.Services;

public sealed record DashboardExportAccount
{
    internal static readonly HttpRequestOptionsKey<DashboardExportAccount> RequestOption = new("ContextHub.Dashboard.ExportAccount");
    internal static readonly HttpRequestOptionsKey<bool> RequireCookieSessionOption = new("ContextHub.Dashboard.RequireCookieSession");
    internal const string SessionIdClaim = "contexthub:dashboard_session_id";

    private DashboardExportAccount(Guid tenantId, Guid userId, Guid? sessionId)
    {
        TenantId = tenantId;
        UserId = userId;
        SessionId = sessionId;
    }

    internal Guid TenantId { get; }
    internal Guid UserId { get; }
    internal Guid? SessionId { get; }

    internal static async Task<DashboardExportAccount> RequireAsync(AuthenticationStateProvider provider)
        => Require((await provider.GetAuthenticationStateAsync()).User);

    internal async Task EnsureCurrentAsync(AuthenticationStateProvider provider)
    {
        if (await RequireAsync(provider) != this)
            throw new UnauthorizedAccessException("匯出期間登入帳號已變更，請重新發起匯出。");
    }

    internal static DashboardExportAccount Require(ClaimsPrincipal? user)
    {
        if (user?.Identity is not ClaimsIdentity { IsAuthenticated: true } identity ||
            !Guid.TryParse(identity.FindFirst("contexthub:tenant_id")?.Value, out var tenantId) || tenantId == Guid.Empty ||
            !Guid.TryParse(identity.FindFirst("contexthub:user_id")?.Value, out var userId) || userId == Guid.Empty)
            throw new UnauthorizedAccessException("請以具備帳號識別的使用者重新登入後再匯出。");

        var sessionClaim = identity.FindFirst(SessionIdClaim)?.Value;
        var sessionId = Guid.TryParseExact(sessionClaim, "D", out var session) && session != Guid.Empty
            ? session
            : (Guid?)null;
        return new(tenantId, userId, sessionId);
    }
}

internal sealed record DashboardProjectAccount(DashboardExportAccount? Account, string? LegacyOwner)
{
    internal static async Task<DashboardProjectAccount?> TryReadAsync(AuthenticationStateProvider authentication, CancellationToken cancellationToken)
    {
        try
        {
            var state = await authentication.GetAuthenticationStateAsync().WaitAsync(cancellationToken);
            return Read(state.User);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static DashboardProjectAccount Read(ClaimsPrincipal user)
    {
        if (user.Identity is { IsAuthenticated: true, Name: { Length: > 0 } name } &&
            user.IsInRole(TenantUserRole.Owner.ToString()) &&
            !user.HasClaim(claim => claim.Type is "contexthub:tenant_id" or "contexthub:user_id" or DashboardExportAccount.SessionIdClaim))
        {
            return new(null, name);
        }

        return new(DashboardExportAccount.Require(user), null);
    }
}

public sealed class DashboardActAsDelegatingHandler(IHttpContextAccessor httpContextAccessor) : DelegatingHandler
{
    private const string TenantIdHeader = "X-ContextHub-Act-As-TenantId";
    private const string UserIdHeader = "X-ContextHub-Act-As-UserId";
    private const string UsernameHeader = "X-ContextHub-Act-As-Username";
    private const string SessionIdHeader = "X-ContextHub-Act-As-Dashboard-Session-Id";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var httpContext = httpContextAccessor.HttpContext;
        var user = httpContext?.User;
        request.Headers.Remove(SessionIdHeader);
        request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account);
        var requiresSession = request.Options.TryGetValue(DashboardExportAccount.RequireCookieSessionOption, out var required) && required;
        if (requiresSession && account?.SessionId is null)
            throw new UnauthorizedAccessException("請重新登入以建立可驗證的 Dashboard 工作階段。");

        if (account is not null)
        {
            if (httpContext is not null && DashboardExportAccount.Require(user) != account)
                throw new UnauthorizedAccessException("匯出期間登入帳號已變更，請重新發起匯出。");

            AddHeader(request, TenantIdHeader, account.TenantId.ToString("D"));
            AddHeader(request, UserIdHeader, account.UserId.ToString("D"));
            request.Headers.Remove(UsernameHeader);
            AddHeader(request, UsernameHeader, user?.Identity?.Name);
            if (requiresSession)
                AddHeader(request, SessionIdHeader, account.SessionId!.Value.ToString("D"));
        }
        else if (user?.Identity?.IsAuthenticated == true)
        {
            AddHeader(request, TenantIdHeader, user.FindFirst("contexthub:tenant_id")?.Value);
            AddHeader(request, UserIdHeader, user.FindFirst("contexthub:user_id")?.Value);
            AddHeader(request, UsernameHeader, user.Identity.Name);
        }

        return base.SendAsync(request, cancellationToken);
    }

    private static void AddHeader(HttpRequestMessage request, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }
    }
}
