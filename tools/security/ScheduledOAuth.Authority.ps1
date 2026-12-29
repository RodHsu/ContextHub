#Requires -Version 7.4
# The caller owns all token objects; no credential is returned to the console.
function Assert-ScheduledPrivatePath {
    param([Parameter(Mandatory)][string]$Path, [switch]$CreateDirectory)
    if (-not [OperatingSystem]::IsWindows()) { throw 'WINDOWS_DPAPI_REQUIRED' }
    $full = [IO.Path]::GetFullPath($Path)
    $localRoot = [IO.Path]::GetFullPath($env:LOCALAPPDATA).TrimEnd('\')
    if (-not $full.StartsWith($localRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'AUTHORITY_PATH_REJECTED' }
    $cursor = $full
    while ($cursor) {
        if ((Test-Path -LiteralPath $cursor) -and
            ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'AUTHORITY_REPARSE_REJECTED' }
        $cursor = Split-Path -Parent $cursor
    }
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    if ($CreateDirectory -and -not (Test-Path -LiteralPath $full)) {
        # Install a private DACL as part of directory creation, before writing bytes.
        $acl = [Security.AccessControl.DirectorySecurity]::new()
        $acl.SetOwner($sid)
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($principal in @($sid, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'))) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($principal, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
        }
        [void][IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($full), $acl)
    }
    if (-not (Test-Path -LiteralPath $full)) { throw 'AUTHORITY_MISSING' }
    $actual = Get-Acl -LiteralPath $full
    if (-not $actual.AreAccessRulesProtected -or $actual.GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $sid.Value) { throw 'AUTHORITY_ACL_REJECTED' }
    $readable = $false
    foreach ($rule in $actual.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -ne 'Allow') { continue }
        if ($rule.IdentityReference.Value -notin @($sid.Value, 'S-1-5-18')) { throw 'AUTHORITY_ACL_REJECTED' }
        if ($rule.IdentityReference.Value -eq $sid.Value -and ($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ReadData)) { $readable = $true }
    }
    if (-not $readable) { throw 'AUTHORITY_ACL_REJECTED' }
    return $full
}

function Save-ScheduledAuthority {
    param([string]$Directory, [object]$Authority, [ValidateSet('authority.dpapi', 'credential.dpapi')][string]$FileName = 'authority.dpapi')
    $directoryPath = Assert-ScheduledPrivatePath $Directory -CreateDirectory
    $path = Join-Path $directoryPath $FileName
    if (Test-Path -LiteralPath $path) { $null = Assert-ScheduledPrivatePath $path }
    $plain = $null; $encrypted = $null; $stream = $null
    $temporary = Join-Path $directoryPath ([Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        $plain = [Text.Encoding]::UTF8.GetBytes(($Authority | ConvertTo-Json -Depth 10 -Compress))
        $encrypted = [Security.Cryptography.ProtectedData]::Protect($plain, [Text.Encoding]::UTF8.GetBytes('ContextHub.ScheduledOAuth.v1'), [Security.Cryptography.DataProtectionScope]::CurrentUser)
        $stream = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        $stream.Write($encrypted); $stream.Flush($true); $stream.Dispose(); $stream = $null
        $acl = [Security.AccessControl.FileSecurity]::new()
        $acl.SetOwner([Security.Principal.WindowsIdentity]::GetCurrent().User)
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($principal in @([Security.Principal.WindowsIdentity]::GetCurrent().User, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'))) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($principal, 'FullControl', 'Allow'))
        }
        [IO.FileSystemAclExtensions]::SetAccessControl([IO.FileInfo]::new($temporary), $acl)
        $null = Assert-ScheduledPrivatePath $temporary
        [IO.File]::Move($temporary, $path, $true)
        # Windows rename/replacement may reapply inheritance. The directory is
        # already private; explicitly fence the final file before allowing reads.
        $finalAcl = [Security.AccessControl.FileSecurity]::new()
        $finalAcl.SetOwner([Security.Principal.WindowsIdentity]::GetCurrent().User)
        $finalAcl.SetAccessRuleProtection($true, $false)
        foreach ($principal in @([Security.Principal.WindowsIdentity]::GetCurrent().User, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'))) {
            $finalAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($principal, 'FullControl', 'Allow'))
        }
        [IO.FileSystemAclExtensions]::SetAccessControl([IO.FileInfo]::new($path), $finalAcl)
        $null = Assert-ScheduledPrivatePath $path
    } finally {
        if ($stream) { $stream.Dispose() }
        foreach ($buffer in @($plain, $encrypted)) { if ($buffer) { [Array]::Clear($buffer, 0, $buffer.Length) } }
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
    }
}

function Read-ScheduledProtectedDocument {
    param([string]$Directory, [ValidateSet('authority.dpapi', 'credential.dpapi')][string]$FileName = 'authority.dpapi')
    $null = Assert-ScheduledPrivatePath $Directory
    $path = Assert-ScheduledPrivatePath (Join-Path $Directory $FileName)
    $encrypted = $null; $plain = $null
    try {
        $encrypted = [IO.File]::ReadAllBytes($path)
        $plain = [Security.Cryptography.ProtectedData]::Unprotect($encrypted, [Text.Encoding]::UTF8.GetBytes('ContextHub.ScheduledOAuth.v1'), [Security.Cryptography.DataProtectionScope]::CurrentUser)
        return ([Text.Encoding]::UTF8.GetString($plain) | ConvertFrom-Json)
    } finally {
        foreach ($buffer in @($plain, $encrypted)) { if ($buffer) { [Array]::Clear($buffer, 0, $buffer.Length) } }
    }
}

function Read-ScheduledAuthority {
    param([string]$Directory, [string]$Issuer)
    $value = Read-ScheduledProtectedDocument $Directory
    if ($value.version -ne 1 -or $value.issuer -cne $Issuer -or $value.resource -cne ($Issuer + '/mcp-automation') -or
        $value.clientId -cne 'contexthub-chatgpt-gateway' -or -not $value.refreshToken -or -not $value.accessToken -or
        @($value.scope.Split(' ')) -notcontains 'governance:scheduled') { throw 'AUTHORITY_BINDING_REJECTED' }
    return $value
}

function Invoke-ScheduledHttp {
    param([Net.Http.HttpClient]$Client, [string]$Uri, [string]$Method = 'GET', [hashtable]$Form, [string]$Bearer, [object]$Rpc)
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), $Uri)
    $response = $null
    try {
        if ($Form) {
            $pairs = [Collections.Generic.Dictionary[string,string]]::new()
            foreach ($key in $Form.Keys) { $pairs.Add($key, [string]$Form[$key]) }
            $request.Content = [Net.Http.FormUrlEncodedContent]::new($pairs)
        }
        if ($Rpc) {
            $Rpc.params._meta = @{ 'io.modelcontextprotocol/protocolVersion' = '2026-07-28'; 'io.modelcontextprotocol/clientInfo' = @{ name = 'contexthub-scheduled-discovery'; version = '1.0' }; 'io.modelcontextprotocol/clientCapabilities' = @{} }
            $request.Content = [Net.Http.StringContent]::new(($Rpc | ConvertTo-Json -Depth 20 -Compress), [Text.Encoding]::UTF8, 'application/json')
            $request.Headers.Add('MCP-Protocol-Version', '2026-07-28')
            $request.Headers.Add('Mcp-Method', [string]$Rpc.method)
            $request.Headers.TryAddWithoutValidation('Accept', 'application/json, text/event-stream') | Out-Null
        }
        if ($Bearer) { $request.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Bearer) }
        $response = $Client.SendAsync($request).GetAwaiter().GetResult()
        return @{ status = [int]$response.StatusCode; body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult(); location = [string]$response.Headers.Location }
    } catch { throw 'OAUTH_TRANSPORT_FAILED' }
    finally { if ($response) { $response.Dispose() }; $request.Dispose() }
}

function ConvertFrom-ScheduledRpc {
    param([object]$Response)
    if ($Response.status -ne 200) { throw 'SCHEDULED_HTTP_REJECTED' }
    $json = $Response.body
    if (-not $json.TrimStart().StartsWith('{')) {
        $data = @($json -split "`n" | Where-Object { $_.StartsWith('data:') } | ForEach-Object { $_.Substring(5).Trim() })
        if ($data.Count -ne 1) { throw 'SCHEDULED_RPC_FORMAT_REJECTED' }
        $json = $data[0]
    }
    $result = $json | ConvertFrom-Json -Depth 100
    if ($result.error -or $result.result.isError -or -not $result.result) { throw 'SCHEDULED_RPC_REJECTED' }
    return $result.result
}

function Test-ScheduledCatalog {
    param([object]$Result)
    $names = @('scheduled_governance_contract_get', 'scheduled_governance_review', 'scheduled_governance_execute', 'scheduled_governance_run_get')
    $tools = @($Result.tools)
    if ($tools.Count -ne 4 -or @($tools.name | Sort-Object -Unique).Count -ne 4 -or @($tools.name | Where-Object { $_ -notin $names }).Count) { throw 'SCHEDULED_CATALOG_REJECTED' }
    $schema = @($tools | Where-Object name -eq 'scheduled_governance_run_get')[0].outputSchema.properties
    $proof = $schema.serverInvariantProofs.additionalProperties.properties
    $states = @('ProvenTrue', 'ProvenFalse', 'NotApplicable', 'Unproven', 'NotObservable')
    if ($proof.reason.type -cne 'string' -or $proof.scope.type -cne 'string' -or $proof.status.type -cne 'string' -or @($proof.status.enum).Count -ne 5 -or
        @($proof.status.enum | Sort-Object -Unique).Count -ne 5 -or @($proof.status.enum | Where-Object { $_ -notin $states }).Count -or
        'null' -notin @($schema.serverInvariants.additionalProperties.type) -or
        $schema.reliability.properties.runs.items.properties.serverInvariantProofs.additionalProperties.'$ref' -cne '#/properties/serverInvariantProofs/additionalProperties' -or
        'null' -notin @($schema.reliability.properties.runs.items.properties.serverInvariants.additionalProperties.type) -or
        'boolean' -notin @($schema.reliability.properties.runs.items.properties.serverInvariants.additionalProperties.type)) { throw 'SCHEDULED_PROOF_SCHEMA_REJECTED' }
}
