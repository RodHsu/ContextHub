#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $PSScriptRoot
. (Join-Path $source 'TargetDeployment.GeneralGatewayNginx.ps1')
. (Join-Path $source 'TargetDeployment.GeneralGatewayHost.ps1')

function Assert-FixtureRejection {
    param([scriptblock]$Action, [string]$Expected)
    try { & $Action }
    catch {
        if ($_.Exception.Message -cnotmatch $Expected) { throw }
        return
    }
    throw "Expected rejection matching [$Expected]."
}

$rootPath = [IO.Path]::GetFullPath($Root)
if (Test-Path -LiteralPath $rootPath) { throw 'Fixture directory already exists.' }
$general = @{
    ContainerId=[guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
    IncludePath='/etc/nginx/contexthub-general-active.inc'; ProbePort=8081; BackendPort=8080
    StatePath=(Join-Path $rootPath 'general-fence.json'); BootstrapGeneration='b' * 32
    PublicMcpUrl='https://gateway.example.invalid/mcp-chat'
}
$automation = $general.Clone()
$automation.Surface = 'Automation'
$automation.IncludePath = '/etc/nginx/contexthub-automation-active.inc'
$automation.StatePath = Join-Path $rootPath 'automation-fence.json'
$automation.ProbePort = 8082
$automation.PublicMcpUrl = 'https://gateway.example.invalid/mcp-automation'
$route = @{ Slot='Primary'; Address='10.243.9.20'; Generation=$general.BootstrapGeneration }
$settings = @{
    Project='fixture'; NetworkName='fixture-ingress'; NetworkKey='ingress'; NetworkId='c' * 64
    SecondaryAlias='fixture-secondary'; Addresses=@{ Primary=$route.Address; Secondary='10.243.9.21' }; Edge=$automation
}
$generalSettings = $settings.Clone()
$generalSettings.Edge = $general
$generalModel = @{ networks=@{ data=@{ aliases=@('general-owned') } }; environment=@{} }
$automationModel = @{
    networks=@{ data=@{ aliases=@('automation-owned') } }
    environment=@{ ChatGptGateway__Surface='Automation' }
    ports=@(@{ target=8080; published='8095' })
}
$composeModel = @{ services=@{ 'chatgpt-gateway'=$generalModel; 'automation-gateway'=$automationModel }; networks=@{} }
$compose = { ConvertTo-Json -InputObject $composeModel -Depth 12 }

$generalInclude = Format-GatewayNginxInclude $general $route
$automationInclude = Format-GatewayNginxInclude $automation $route
if ($generalInclude -cnotmatch 'upstream contexthub_chat_gateway' -or $generalInclude.Contains('Automation|') -or
    $automationInclude -cnotmatch 'upstream contexthub_automation_gateway' -or
    $automationInclude -cnotmatch 'return 200 "Automation\|Primary\|' -or
    $automationInclude.Contains('contexthub_chat_gateway')) { throw 'Gateway routing identities crossed.' }

$overlay = Get-GeneralGatewayComposeOverlay $settings $compose Secondary ('sha256:' + ('d' * 64)) | ConvertFrom-Json -AsHashtable
$secondary = $overlay.services['automation-gateway-secondary']
if ($overlay.services.Count -ne 2 -or !$overlay.services.Contains('automation-gateway') -or $secondary.Contains('ports') -or
    $secondary.environment['ChatGptGateway__Surface'] -cne 'Automation' -or
    @($secondary.networks.data['aliases']).Count -gt 1 -or
    'automation-owned' -cin @($secondary.networks.data['aliases']) -or
    $secondary.networks.ingress.ipv4_address -cne $settings.Addresses.Secondary) {
    throw 'Automation standby did not retain the dedicated surface and isolated identity.'
}
$generalOverlay = Get-GeneralGatewayComposeOverlay $generalSettings $compose | ConvertFrom-Json -AsHashtable
if ($generalOverlay.services.Count -ne 2 -or !$generalOverlay.services.Contains('chatgpt-gateway-secondary')) {
    throw 'General Gateway overlay changed.'
}
$automationModel.environment['ChatGptGateway__Surface'] = 'General'
Assert-FixtureRejection { Get-GeneralGatewayComposeOverlay $settings $compose } 'surface does not match'
$automationModel.environment['ChatGptGateway__Surface'] = 'Automation'

$script:probeArguments = @()
function Invoke-GatewayNginxDocker {
    param([string[]]$Arguments)
    $script:probeArguments = $Arguments
    return "ready`n200"
}
foreach ($probeUrl in @('http://127.0.0.1:8081/ready', 'http://10.243.9.21:8080/health/ready')) {
    if ((Invoke-GatewayNginxGet $automation $probeUrl) -cne 'ready') { throw 'Gateway probe response framing changed.' }
    $proxyIndex = [array]::IndexOf($script:probeArguments, '--noproxy')
    if ($proxyIndex -lt 0 -or $script:probeArguments[$proxyIndex+1] -cne ([uri]$probeUrl).IdnHost -or
        $script:probeArguments[-1] -cne $probeUrl -or '*' -cin $script:probeArguments) {
        throw 'Gateway probe must bypass proxies for one host and preserve the exact URL.'
    }
}

$script:resource = $automation.PublicMcpUrl
$script:scopes = @('governance:scheduled')
$script:activeLine = "Automation|Primary|$($route.Address)|$($route.Generation)|42"
function Invoke-GatewayNginxGet {
    param($Edge, [string]$Url, [string[]]$Headers)
    if ($Url -cnotlike '*/active' -and
        ($Edge['Surface'] -cne 'Automation' -or 'Host: gateway.example.invalid' -cnotin $Headers -or
            'X-Forwarded-Proto: https' -cnotin $Headers)) {
        throw 'OAuth discovery escaped the Automation resource and host.'
    }
    $issuer = 'https://gateway.example.invalid'
    switch -Wildcard ($Url) {
        '*/active' { return $script:activeLine }
        '*/oauth-protected-resource/mcp-automation' {
            return ConvertTo-Json @{ resource=$script:resource; authorization_servers=@($issuer); scopes_supported=$script:scopes } -Compress
        }
        '*/openid-configuration/mcp-automation' {
            return ConvertTo-Json @{
                issuer=$issuer; jwks_uri="$issuer/.well-known/jwks.json"; authorization_endpoint="$issuer/oauth/chat/authorize"
                token_endpoint="$issuer/oauth/chat/token"; userinfo_endpoint="$issuer/userinfo"; id_token_signing_alg_values_supported=@('RS256')
            } -Compress
        }
        '*/jwks.json' { return '{"keys":[{"kid":"fixture","kty":"RSA","use":"sig","alg":"RS256","n":"fixture-modulus","e":"AQAB"}]}' }
        default { throw 'Unexpected fixture route.' }
    }
}
if ((Get-GatewayNginxRoute $automation).Address -cne $route.Address -or
    (Get-GatewayNginxOAuthIdentity $automation $route.Address) -cne 'fixture|fixture-modulus|AQAB') {
    throw 'Valid Automation route or OAuth resource was not admitted.'
}
Assert-FixtureRejection { Get-GatewayNginxRoute $general } 'Unrecognized live'
$script:activeLine = $script:activeLine.Substring('Automation|'.Length)
Assert-FixtureRejection { Get-GatewayNginxRoute $automation } 'Unrecognized live'
$script:resource = $general.PublicMcpUrl
Assert-FixtureRejection { Get-GatewayNginxOAuthIdentity $automation $route.Address } 'protected issuer and resource'
$script:resource = $automation.PublicMcpUrl
$script:scopes = @('openid')
Assert-FixtureRejection { Get-GatewayNginxOAuthIdentity $automation $route.Address } 'protected issuer and resource'

[void][IO.Directory]::CreateDirectory($rootPath)
$mutexJob = $null
try {
    $legacyFence = @{ Container=$general.ContainerId; Master='1:2'; Draining=@{} }
    [IO.File]::WriteAllText($general.StatePath, (ConvertTo-Json $legacyFence -Compress))
    if ((Get-GatewayNginxFence $general $route).Master -cne '1:2') { throw 'Legacy General Gateway fence was rejected.' }
    [IO.File]::WriteAllText($automation.StatePath, (ConvertTo-Json $legacyFence -Compress))
    Assert-FixtureRejection { Get-GatewayNginxFence $automation $route } 'durable drain fence'
    $legacyFence.Surface = 'Automation'
    [IO.File]::WriteAllText($automation.StatePath, (ConvertTo-Json $legacyFence -Compress))
    if ((Get-GatewayNginxFence $automation $route).Surface -cne 'Automation') { throw 'Automation fence was not bound to its surface.' }

    $containerId = $general.ContainerId
    $mutexJob = Start-ThreadJob -ScriptBlock {
        $mutex = [Threading.Mutex]::new($false, "Global\ContextHub.NginxGateway.$using:containerId")
        $locked = $false
        try {
            $locked = $mutex.WaitOne(0)
            if (!$locked) { throw 'Fixture failed to hold the shared lock.' }
            'Locked'
            Start-Sleep -Seconds 15
        } finally {
            if ($locked) { $mutex.ReleaseMutex() }
            $mutex.Dispose()
        }
    }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ('Locked' -cnotin @(Receive-Job -Job $mutexJob -Keep)) {
        if ($timer.Elapsed.TotalSeconds -ge 5) { throw 'Fixture did not acquire the shared lock.' }
        Start-Sleep -Milliseconds 50
    }
    foreach ($candidate in @($generalSettings, $settings)) {
        Assert-FixtureRejection { Invoke-GeneralGatewayHostOperation $candidate { throw 'Unexpected Compose call.' } Observe } 'shared Nginx Gateway lock is busy'
    }
} finally {
    if ($null -ne $mutexJob) {
        Stop-Job -Job $mutexJob
        Remove-Job -Job $mutexJob
    }
}

'{"passed":true,"surfaceBoundOverlay":true,"legacyGeneralFence":true,"automationAudienceAndScope":true,"sharedLock":true,"hostOnlyProbeProxyBypass":true}'
