# Scheduled OAuth machine authority

Use this manual helper only on a deployment that already supports the predefined public client `contexthub-chatgpt-gateway` and the configured ChatGPT connector callback prefix. Preflight checks metadata only. It cannot confirm the client registration, user role, or callback policy. If the deployment uses a different client, leave the helper disabled. Do not change the deployment to accommodate it.

This Windows operator helper uses the existing public Authorization Code + S256 PKCE flow and predefined public client. Enrollment requires a current Tenant Owner/Admin username and masked password input. It never accepts password, bearer or refresh token arguments. Account roles, passwords and authentication policy are unchanged.

```powershell
./tools/security/Use-ScheduledOAuthAuthority.ps1 -BaseUri https://context-hub.example.com -Operation Preflight
./tools/security/Use-ScheduledOAuthAuthority.ps1 -BaseUri https://context-hub.example.com -Operation Enroll
./tools/security/Use-ScheduledOAuthAuthority.ps1 -BaseUri https://context-hub.example.com -Operation Discover
```

The helper stores access and rotating refresh tokens using CurrentUser DPAPI under `%LOCALAPPDATA%/ContextHub-ScheduledOAuth`. Directory and file ACLs permit only the current user and SYSTEM. Existing authority with permissive ACLs, a different issuer/resource/scope, or reparse points fails closed. No historical password file or default credential fallback is supported.

`EnrollProtected` accepts only a protected local directory reference, never a credential value. An explicitly authorized account provisioner may store a newly generated credential in `credential.dpapi` with `version=1`, the exact `issuer`, `purpose=ScheduledDiscoveryTestAccount`, `username`, `secret`, and a UTC `expiresAt`. The helper checks this binding and expiry before using the same PKCE flow. This does not authorize account creation or modification by itself; those actions require separate operator authority through the existing provisioning API.

Every use refreshes through the official server, which revalidates the active tenant/user and Owner/Admin role for `governance:scheduled`. Refresh exchanges are not retried automatically because a timeout can occur after one-time token consumption; reauthenticate if authority recovery is required. No tokens or response bodies are printed. Managed strings cannot be reliably zeroed; byte buffers and unmanaged password buffers are cleared after use.

Authenticated raw discovery checks exactly four tools, top-level and nested invariant schema compatibility, all five typed proof statuses with reason/scope, and Scheduled-to-General audience rejection. `Discover` retains only the public catalog in the protected directory. General-to-Scheduled isolation and Production health/version/image/catalog validation remain separate release gates. This helper does not review, execute, change Automation, count NaturalSchedule, or establish ChatGPT host acceptance.

```powershell
./tools/security/tests/Test-ScheduledOAuthAuthority.ps1
Invoke-ScriptAnalyzer ./tools/security -Recurse -Severity Warning,Error
```
