using System.Net;

namespace Memory.Dashboard.Services;

internal sealed class SecurityCommandValidationException(string message)
    : HttpRequestException(message, null, HttpStatusCode.BadRequest)
{
    public static string? Translate(string field, string? message)
    {
        const string scopes = "Cannot delegate scopes not held by the current actor: ";
        const string projects = "Cannot delegate projects not allowed for the current actor: ";

        return message switch
        {
            "value is required." when field == "tenant" => DashboardLanguage.Text("請輸入租戶識別碼。", "Enter a tenant slug."),
            "value is required." when field == "user" => DashboardLanguage.Text("請輸入帳號。", "Enter a username."),
            "DisplayName is required." => DashboardLanguage.Text("請輸入顯示名稱。", "Enter a display name."),
            "Tenant slug may only contain ASCII letters, digits, and hyphens."
                => DashboardLanguage.Text("租戶識別碼只能包含英文字母、數字和連字號。", "Use only ASCII letters, numbers, and hyphens in the tenant slug."),
            "Username may only contain ASCII letters, digits, dash, underscore, and dot."
                => DashboardLanguage.Text("帳號只能包含英文字母、數字、連字號、底線和句點。", "Use only ASCII letters, numbers, hyphens, underscores, and periods in the username."),
            "Tenant not found." => DashboardLanguage.Text("找不到租戶，請重新讀取清單。", "Tenant not found. Reload the list."),
            "Tenant is not active." => DashboardLanguage.Text("此租戶未啟用。", "This tenant is inactive."),
            _ when field == "tenant" && message?.StartsWith("Tenant '", StringComparison.Ordinal) == true &&
                message.EndsWith("' already exists.", StringComparison.Ordinal)
                => DashboardLanguage.Text("此租戶識別碼已存在。", "This tenant slug already exists."),
            _ when field == "user" && message?.StartsWith("User '", StringComparison.Ordinal) == true &&
                message.EndsWith("' already exists in this tenant.", StringComparison.Ordinal)
                => DashboardLanguage.Text("此帳號已存在於租戶中。", "This username already exists in the tenant."),
            "Name is required." => DashboardLanguage.Text("請輸入存取權杖名稱。", "Enter an access token name."),
            "At least one scope is required." => DashboardLanguage.Text("請至少選擇一個權限範圍。", "Select at least one scope."),
            "Privileged scopes can only be delegated by an owner or admin."
                => DashboardLanguage.Text("只有擁有者或管理員可以委派管理權限。", "Only owners or admins can grant privileged scopes."),
            "All-project tokens can only be created by an unrestricted owner or admin."
                => DashboardLanguage.Text("只有專案存取未受限制的擁有者或管理員可以建立適用於所有專案的權杖。",
                    "Only unrestricted owners or admins can create tokens for all projects."),
            "A project-scoped token must include at least one allowed project."
                => DashboardLanguage.Text("請至少選擇一個允許存取的專案。", "Select at least one allowed project."),
            "API token not found." => DashboardLanguage.Text("找不到存取權杖，請重新讀取清單。", "Access token not found. Reload the list."),
            "Revoked API tokens cannot be updated."
                => DashboardLanguage.Text("已撤銷的存取權杖無法更新。", "Revoked access tokens cannot be updated."),
            "Revoked API tokens cannot be regenerated."
                => DashboardLanguage.Text("已撤銷的存取權杖無法重新產生。", "Revoked access tokens cannot be regenerated."),
            "Tenant user not found." or "Tenant user is not active."
                => DashboardLanguage.Text("租戶帳號不存在或未啟用，請確認帳號狀態。", "The tenant account was not found or is inactive. Check its status."),
            "Authenticated user context is required."
                => DashboardLanguage.Text("無法確認有效的登入帳號，請重新登入。", "Could not confirm an active account. Sign in again."),
            _ when message?.StartsWith(scopes, StringComparison.Ordinal) == true
                => Delegation(message[scopes.Length..], "無法委派目前帳號未持有的權限", "You cannot grant scopes your account does not have"),
            _ when message?.StartsWith(projects, StringComparison.Ordinal) == true
                => Delegation(message[projects.Length..], "無法委派目前帳號未獲授權的專案", "You cannot grant access to projects outside your account permissions"),
            _ => null
        };
    }

    private static string Delegation(string identifiers, string traditionalChinese, string english)
        => identifiers.Length <= 280 && !identifiers.Contains('\n') && !identifiers.Contains('\r')
            ? DashboardLanguage.Text($"{traditionalChinese}：{(identifiers.EndsWith('.') ? identifiers[..^1] : identifiers)}。", $"{english}: {identifiers}")
            : DashboardLanguage.Text($"{traditionalChinese}。", $"{english}.");
}
