using Memory.Application;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace Memory.Dashboard.Services;

internal static class DashboardTenantInvitationRoutes
{
    public const string EnabledKey = "ContextHub:Security:TenantInvitationsEnabled";
    public const string Manage = "/security/invitations";
    public const string Redeem = "/account/invitations/redeem";

    public static void MapDashboardTenantInvitationRedemption(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Redeem, async (
            [FromForm] InvitationRedemptionForm form,
            TenantMemberInvitationService invitations,
            IPasswordHasher<object> passwordHasher,
            CancellationToken cancellationToken) =>
        {
            if (form.Password is not { Length: >= 8 and <= 1024 } ||
                string.IsNullOrWhiteSpace(form.Password) ||
                !string.Equals(form.Password, form.Confirmation, StringComparison.Ordinal))
                return Results.Redirect($"{Redeem}?error=invalid");

            var redeemed = await invitations.RedeemAsync(form.Code,
                () => passwordHasher.HashPassword(new object(), form.Password), cancellationToken);
            return Results.Redirect(redeemed ? "/login" : $"{Redeem}?error=invalid");
        }).AllowAnonymous().RequireRateLimiting("dashboard-login");
    }

    internal sealed record InvitationRedemptionForm(string Code, string Password, string Confirmation);
}
