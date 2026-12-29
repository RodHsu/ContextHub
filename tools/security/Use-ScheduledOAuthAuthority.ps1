#Requires -Version 7.4
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingPlainTextForPassword', '', Justification = 'ProtectedCredentialDirectory is only a protected directory reference, never a credential value.')]
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaseUri,
    [ValidateSet('Preflight', 'Enroll', 'EnrollProtected', 'Refresh', 'Discover')][string]$Operation = 'Preflight',
    [string]$AuthorityDirectory = (Join-Path $env:LOCALAPPDATA 'ContextHub-ScheduledOAuth'),
    [string]$ProtectedCredentialDirectory = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ScheduledOAuth.Authority.ps1')
$client = $null; $password = $null; $session = $null; $buffer = [IntPtr]::Zero
try {
    $uri = [Uri]$BaseUri
    if ($uri.Scheme -cne 'https' -or $uri.UserInfo -or $uri.Query -or $uri.Fragment -or $uri.AbsolutePath -ne '/') { throw 'ISSUER_REJECTED' }
    $issuer = $uri.GetLeftPart([UriPartial]::Authority)
    $resource = $issuer + '/mcp-automation'
    $handler = [Net.Http.HttpClientHandler]::new(); $handler.AllowAutoRedirect = $false
    $client = [Net.Http.HttpClient]::new($handler); $client.Timeout = [TimeSpan]::FromSeconds(30)
    $metadataResponse = Invoke-ScheduledHttp $client ($issuer + '/.well-known/oauth-authorization-server/mcp-automation')
    $resourceResponse = Invoke-ScheduledHttp $client ($issuer + '/.well-known/oauth-protected-resource/mcp-automation')
    if ($metadataResponse.status -ne 200 -or $resourceResponse.status -ne 200) { throw 'METADATA_HTTP_REJECTED' }
    $metadata = $metadataResponse.body | ConvertFrom-Json
    $protectedResource = $resourceResponse.body | ConvertFrom-Json
    if ($metadata.issuer -cne $issuer -or $metadata.authorization_endpoint -cne ($issuer + '/oauth/chat/authorize') -or
        $metadata.token_endpoint -cne ($issuer + '/oauth/chat/token') -or $protectedResource.resource -cne $resource -or
        @($metadata.code_challenge_methods_supported) -notcontains 'S256' -or
        @($metadata.token_endpoint_auth_methods_supported) -notcontains 'none' -or
        @($protectedResource.scopes_supported) -notcontains 'governance:scheduled') { throw 'METADATA_BINDING_REJECTED' }
    if ($Operation -eq 'Preflight') {
        [pscustomobject]@{ issuer = $issuer; resource = $resource; pkce = 'S256'; credentialsRequested = $false; authorityPresent = (Test-Path -LiteralPath (Join-Path $AuthorityDirectory 'authority.dpapi')) } | ConvertTo-Json -Compress
        exit 0
    }
    if ($Operation -in @('Enroll', 'EnrollProtected')) {
        if ($Operation -eq 'EnrollProtected') {
            if (-not $ProtectedCredentialDirectory) { throw 'PROTECTED_CREDENTIAL_DIRECTORY_REQUIRED' }
            $credentialDocument = Read-ScheduledProtectedDocument $ProtectedCredentialDirectory 'credential.dpapi'
            if ($credentialDocument.version -ne 1 -or $credentialDocument.issuer -cne $issuer -or
                $credentialDocument.purpose -cne 'ScheduledDiscoveryTestAccount' -or
                [DateTimeOffset]::Parse($credentialDocument.expiresAt) -le [DateTimeOffset]::UtcNow -or
                -not $credentialDocument.username -or -not $credentialDocument.secret) { throw 'PROTECTED_CREDENTIAL_BINDING_REJECTED' }
            $username = $credentialDocument.username
            $password = [Security.SecureString]::new()
            foreach ($character in $credentialDocument.secret.ToCharArray()) { $password.AppendChar($character) }
            $credentialDocument = $null
        } else {
            $username = Read-Host 'Current Tenant Owner/Admin username'
            $password = Read-Host 'Current password (masked; never paste into chat)' -AsSecureString
        }
        $verifier = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        $challenge = [Convert]::ToBase64String([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        $state = [Guid]::NewGuid().ToString('N')
        $redirect = 'https://chatgpt.com/connector/oauth/contexthub-predefined-smoke-' + [Guid]::NewGuid().ToString('N')
        $query = @{ response_type = 'code'; client_id = 'contexthub-chatgpt-gateway'; redirect_uri = $redirect; scope = 'openid profile email offline_access governance:scheduled'; state = $state; code_challenge = $challenge; code_challenge_method = 'S256'; resource = $resource }
        $encoded = @($query.Keys | ForEach-Object { [Uri]::EscapeDataString($_) + '=' + [Uri]::EscapeDataString($query[$_]) }) -join '&'
        $authorizeUri = $metadata.authorization_endpoint + '?' + $encoded
        $page = Invoke-ScheduledHttp $client $authorizeUri
        if ($page.status -ne 200) { throw 'OFFICIAL_LOGIN_REJECTED' }
        $buffer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($password)
        $login = Invoke-ScheduledHttp $client $authorizeUri 'POST' @{ username = $username; password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($buffer) }
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($buffer); $buffer = [IntPtr]::Zero
        if ($login.status -ne 302) { throw 'CURRENT_OWNER_ADMIN_REAUTHENTICATION_REQUIRED' }
        $callback = [Uri]$login.location
        if ($callback.GetLeftPart([UriPartial]::Path) -cne $redirect) { throw 'CALLBACK_BINDING_REJECTED' }
        $values = @{}
        foreach ($part in $callback.Query.TrimStart('?').Split('&')) {
            $pair = $part.Split('=', 2)
            $key = [Uri]::UnescapeDataString($pair[0])
            if ($pair.Count -ne 2 -or $values.ContainsKey($key)) { throw 'CALLBACK_FORMAT_REJECTED' }
            $values[$key] = [Uri]::UnescapeDataString($pair[1])
        }
        if ($values.state -cne $state -or -not $values.code -or ($values.iss -and $values.iss -cne $issuer) -or
            ($metadata.authorization_response_iss_parameter_supported -eq $true -and $values.iss -cne $issuer)) { throw 'CALLBACK_BINDING_REJECTED' }
        $exchange = Invoke-ScheduledHttp $client $metadata.token_endpoint 'POST' @{ grant_type = 'authorization_code'; client_id = 'contexthub-chatgpt-gateway'; redirect_uri = $redirect; code = $values.code; code_verifier = $verifier; resource = $resource }
        if ($exchange.status -ne 200) { throw 'CODE_EXCHANGE_REJECTED' }
        $tokens = $exchange.body | ConvertFrom-Json
        $session = [pscustomobject]@{ version = 1; issuer = $issuer; resource = $resource; clientId = 'contexthub-chatgpt-gateway'; scope = $tokens.scope; accessToken = $tokens.access_token; refreshToken = $tokens.refresh_token }
    } else { $session = Read-ScheduledAuthority $AuthorityDirectory $issuer }
    # Every use rotates through the supported server exchange. The server revalidates
    # active user, tenant, Owner/Admin role and original resource/scope binding.
    if (-not $session.refreshToken) { throw 'REFRESH_AUTHORITY_REQUIRED' }
    $refresh = Invoke-ScheduledHttp $client $metadata.token_endpoint 'POST' @{ grant_type = 'refresh_token'; client_id = $session.clientId; refresh_token = $session.refreshToken }
    if ($refresh.status -ne 200) { throw 'CURRENT_OWNER_ADMIN_REAUTHENTICATION_REQUIRED' }
    $tokens = $refresh.body | ConvertFrom-Json
    if ($tokens.token_type -ine 'Bearer' -or -not $tokens.access_token -or -not $tokens.refresh_token -or
        @(([string]$tokens.scope).Split(' ')) -notcontains 'governance:scheduled') { throw 'TOKEN_RESPONSE_REJECTED' }
    $session.accessToken = $tokens.access_token; $session.refreshToken = $tokens.refresh_token; $session.scope = $tokens.scope
    # Persist the rotated authority before optional discovery network calls. A
    # transient read-back failure must not discard the sole usable refresh token.
    Save-ScheduledAuthority $AuthorityDirectory $session
    $catalog = ConvertFrom-ScheduledRpc (Invoke-ScheduledHttp $client $resource 'POST' -Bearer $session.accessToken -Rpc @{ jsonrpc = '2.0'; id = 1; method = 'tools/list'; params = @{} })
    Test-ScheduledCatalog $catalog
    $isolation = Invoke-ScheduledHttp $client ($issuer + '/mcp-chat') 'POST' -Bearer $session.accessToken -Rpc @{ jsonrpc = '2.0'; id = 2; method = 'tools/list'; params = @{} }
    if ($isolation.status -ne 401) { throw 'SCHEDULED_TO_GENERAL_ISOLATION_FAILED' }
    if ($Operation -eq 'Discover') {
        # Catalog is public schema only. It cannot contain a bearer or refresh token.
        $catalogPath = Join-Path $AuthorityDirectory 'public-catalog.json'
        $null = Assert-ScheduledPrivatePath $AuthorityDirectory
        if (Test-Path -LiteralPath $catalogPath) { $null = Assert-ScheduledPrivatePath $catalogPath }
        $catalog | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $catalogPath -Encoding utf8
        $catalogAcl = [Security.AccessControl.FileSecurity]::new()
        $catalogAcl.SetOwner([Security.Principal.WindowsIdentity]::GetCurrent().User)
        $catalogAcl.SetAccessRuleProtection($true, $false)
        foreach ($principal in @([Security.Principal.WindowsIdentity]::GetCurrent().User, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'))) {
            $catalogAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($principal, 'FullControl', 'Allow'))
        }
        [IO.FileSystemAclExtensions]::SetAccessControl([IO.FileInfo]::new($catalogPath), $catalogAcl)
        $null = Assert-ScheduledPrivatePath $catalogPath
    }
    [pscustomobject]@{ operation = $Operation; enrolled = $true; encrypted = 'DPAPI-CurrentUser'; scope = 'governance:scheduled'; rawTools = 4; typedProofStates = 5; scheduledToGeneral = 401; refreshValidated = $true; credentialValuesEmitted = 0; hostAcceptanceClaimed = $false } | ConvertTo-Json -Compress
    exit 0
} catch {
    # Do not print exception bodies/headers: OAuth responses can contain secrets.
    $code = if ($_.Exception.Message -cmatch '^[A-Z][A-Z0-9_]+$') { $_.Exception.Message } else { 'AUTHORITY_OPERATION_FAILED' }
    Write-Output $code
    exit 1
} finally {
    if ($buffer -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($buffer) }
    if ($password) { $password.Dispose() }
    if ($client) { $client.Dispose() }
    $session = $null; $tokens = $null; $login = $null; $exchange = $null; $refresh = $null; $values = $null; $verifier = $null; $credentialDocument = $null
}
