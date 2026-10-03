#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../ScheduledOAuth.Authority.ps1')
function Assert-Rejected {
    param([scriptblock]$Action, [string]$Expected)
    $failure = $null
    try { & $Action } catch { $failure = $_.Exception.Message }
    if (-not $failure -or ($Expected -and $failure -notlike ('*' + $Expected + '*'))) { throw 'EXPECTED_REJECTION_MISSING' }
}
$directory = Join-Path $env:LOCALAPPDATA ('ContextHub-OAuth-Test-' + [Guid]::NewGuid().ToString('N'))
$sentinel = 'synthetic-sensitive-fixture-' + [Guid]::NewGuid().ToString('N')
try {
    $fixture = [pscustomobject]@{ version = 1; issuer = 'https://context-hub.example.com'; resource = 'https://context-hub.example.com/mcp-automation'; clientId = 'contexthub-chatgpt-gateway'; scope = 'offline_access governance:scheduled'; accessToken = $sentinel; refreshToken = $sentinel + '-refresh' }
    Save-ScheduledAuthority $directory $fixture
    $loaded = Read-ScheduledAuthority $directory $fixture.issuer
    if ($loaded.accessToken -cne $sentinel -or $loaded.refreshToken -cne $fixture.refreshToken) { throw 'ROUND_TRIP_FAILED' }
    $bytes = [IO.File]::ReadAllBytes((Join-Path $directory 'authority.dpapi'))
    if ([Text.Encoding]::UTF8.GetString($bytes).Contains($sentinel)) { throw 'PLAINTEXT_PERSISTENCE' }
    Assert-Rejected { Read-ScheduledAuthority $directory 'https://other.example.com' | Out-Null } 'AUTHORITY_BINDING_REJECTED'
    $fixture.refreshToken += '-rotated'
    Save-ScheduledAuthority $directory $fixture
    if ((Read-ScheduledAuthority $directory $fixture.issuer).refreshToken -cne $fixture.refreshToken) { throw 'REPLACEMENT_FAILED' }
    $path = Join-Path $directory 'authority.dpapi'
    $acl = Get-Acl -LiteralPath $path
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new('S-1-1-0'), 'Read', 'Allow'))
    [IO.FileSystemAclExtensions]::SetAccessControl([IO.FileInfo]::new($path), $acl)
    Assert-Rejected { Read-ScheduledAuthority $directory $fixture.issuer | Out-Null } 'AUTHORITY_ACL_REJECTED'
    Assert-Rejected { Save-ScheduledAuthority $directory $fixture } 'AUTHORITY_ACL_REJECTED'
    $acl.RemoveAccessRuleAll([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new('S-1-1-0'), 'Read', 'Allow'))
    [IO.FileSystemAclExtensions]::SetAccessControl([IO.FileInfo]::new($path), $acl)
    [IO.File]::WriteAllBytes($path, [byte[]]@(1, 2, 3))
    Assert-Rejected { Read-ScheduledAuthority $directory $fixture.issuer | Out-Null } ''
    $fixture.scope = 'offline_access memory:read'
    Save-ScheduledAuthority $directory $fixture
    Assert-Rejected { Read-ScheduledAuthority $directory $fixture.issuer | Out-Null } 'AUTHORITY_BINDING_REJECTED'
    $protectedCredential = @{ version = 1; purpose = 'ScheduledDiscoveryTestAccount'; username = 'synthetic'; secret = $sentinel }
    Save-ScheduledAuthority $directory $protectedCredential 'credential.dpapi'
    if ((Read-ScheduledProtectedDocument $directory 'credential.dpapi').secret -cne $sentinel) { throw 'PROTECTED_DOCUMENT_ROUND_TRIP_FAILED' }
    $credentialBytes = [IO.File]::ReadAllBytes((Join-Path $directory 'credential.dpapi'))
    if ([Text.Encoding]::UTF8.GetString($credentialBytes).Contains($sentinel)) { throw 'PROTECTED_DOCUMENT_PLAINTEXT_FAILED' }
    Assert-Rejected { Read-ScheduledProtectedDocument $directory '../credential.json' | Out-Null } ''

    $schema = @{ properties = @{
        serverInvariants = @{ additionalProperties = @{ type = @('boolean', 'null') } }
        serverInvariantProofs = @{ additionalProperties = @{ properties = @{ status = @{ type = 'string'; enum = @('ProvenTrue', 'ProvenFalse', 'NotApplicable', 'Unproven', 'NotObservable') }; reason = @{ type = 'string' }; scope = @{ type = 'string' } } } }
        reliability = @{ properties = @{ runs = @{ items = @{ properties = @{ serverInvariants = @{ additionalProperties = @{ type = @('boolean', 'null') } }; serverInvariantProofs = @{ additionalProperties = @{ '$ref' = '#/properties/serverInvariantProofs/additionalProperties' } } } } } } }
    } }
    $tools = @('scheduled_governance_contract_get', 'scheduled_governance_review', 'scheduled_governance_execute', 'scheduled_governance_run_get') | ForEach-Object { @{ name = $_; outputSchema = $schema } }
    Test-ScheduledCatalog @{ tools = $tools }
    Assert-Rejected { Test-ScheduledCatalog @{ tools = @($tools) + $tools[0] } } 'SCHEDULED_CATALOG_REJECTED'
    $schema.properties.serverInvariantProofs.additionalProperties.properties.status.enum[4] = 'ProvenTrue'
    Assert-Rejected { Test-ScheduledCatalog @{ tools = $tools } } 'SCHEDULED_PROOF_SCHEMA_REJECTED'
    $schema.properties.serverInvariantProofs.additionalProperties.properties.status.enum[4] = 'NotObservable'
    $schema.properties.serverInvariantProofs.additionalProperties.properties.reason.type = 'object'
    Assert-Rejected { Test-ScheduledCatalog @{ tools = $tools } } 'SCHEDULED_PROOF_SCHEMA_REJECTED'
    $schema.properties.serverInvariantProofs.additionalProperties.properties.reason.type = 'string'
    $schema.properties.reliability.properties.runs.items.properties.serverInvariants.additionalProperties.type = @('boolean')
    Assert-Rejected { Test-ScheduledCatalog @{ tools = $tools } } 'SCHEDULED_PROOF_SCHEMA_REJECTED'

    # Regression: no password/token parameter or dependency on historical plaintext.
    $helper = Join-Path $PSScriptRoot '../Use-ScheduledOAuthAuthority.ps1'
    $tokens = $null; $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($helper, [ref]$tokens, [ref]$errors)
    if ($errors.Count -or @($ast.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -match '(?i)password|token' }).Count) { throw 'SECRET_ARGV_REGRESSION' }
    if ($ast.Extent.Text -match 'generated-credentials|smoke-authority|ReadAllText|\.Content\)"|Write-(Host|Output).*\$(tokens|session|password)') { throw 'PLAINTEXT_FALLBACK_REGRESSION' }
    Write-Output 'PASS: DPAPI round-trip/rotation, no plaintext, audience binding, ACL rejection before read/write, corrupt authority, scope rejection, exact-four/typed-schema rejection, no secret argv/fallback.'
} finally {
    $resolved = [IO.Path]::GetFullPath($directory)
    $allowed = [IO.Path]::GetFullPath($env:LOCALAPPDATA).TrimEnd('\') + '\ContextHub-OAuth-Test-'
    if (-not $resolved.StartsWith($allowed, [StringComparison]::OrdinalIgnoreCase)) { throw 'TEST_CLEANUP_PATH_REJECTED' }
    if (Test-Path -LiteralPath $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
    $loaded = $null; $fixture = $null; $sentinel = $null
}
