using System.Data.Common;
using Memory.Application;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Memory.Dashboard.Services;

internal static class DashboardTenantInvitationRoutes
{
    public const string EnabledKey = "ContextHub:Security:TenantInvitationsEnabled";
    public const string Manage = "/security/invitations";
    public const string Redeem = "/account/invitations/redeem";
    public const string Submit = Redeem + "/submit";

    public static void MapDashboardTenantInvitationRedemption(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Submit, async (
            HttpContext context,
            IAntiforgery antiforgery,
            IPasswordHasher<object> passwordHasher,
            CancellationToken cancellationToken) =>
        {
            if (!context.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(context))
                return Results.Text(DashboardLanguage.Text(
                    "邀請表單驗證失敗。請重新開啟領取邀請頁面。",
                    "Invitation form validation failed. Reopen the invitation page."), statusCode: StatusCodes.Status400BadRequest);

            var form = await context.Request.ReadFormAsync(cancellationToken);
            var password = form["Password"].ToString();
            if (password.Length is < 8 or > 1024 || string.IsNullOrWhiteSpace(password) ||
                !string.Equals(password, form["Confirmation"].ToString(), StringComparison.Ordinal))
                return Results.Redirect($"{Redeem}?error=invalid");

            var invitations = context.RequestServices.GetRequiredService<TenantMemberInvitationService>();
            try
            {
                var redeemed = await invitations.RedeemAsync(form["Code"].ToString(),
                    () => passwordHasher.HashPassword(new object(), password), cancellationToken);
                return Results.Redirect(redeemed ? "/login" : $"{Redeem}?error=invalid");
            }
            catch (Exception exception) when (IsStorageFailure(exception))
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Dashboard.TenantInvitation")
                    .LogWarning(exception, "Dashboard could not confirm the tenant invitation redemption result.");
                return Results.Redirect($"{Redeem}?error=unavailable");
            }
        })
            .AllowAnonymous()
            .RequireRateLimiting("dashboard-login");
    }

    internal static bool IsStorageFailure(Exception exception)
        => exception is DbException or DbUpdateException or TimeoutException
            or InvalidOperationException { InnerException: DbException or DbUpdateException or TimeoutException };
}
