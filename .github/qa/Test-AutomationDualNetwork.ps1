#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceRoot,
    [ValidateSet('Contract', 'Native')][string]$Mode = 'Contract',
    [string]$ProtectedPreflightPath,
    [ValidateSet('default', 'desktop-linux')][string]$DockerContext = 'default'
)

$ErrorActionPreference = 'Stop'
$deployment = Join-Path (Resolve-Path -LiteralPath $SourceRoot).ProviderPath 'tools/deployment'
. (Join-Path $deployment 'TargetDeployment.GeneralGatewayNginx.ps1')
. (Join-Path $deployment 'TargetDeployment.GeneralGatewayHost.ps1')

# Synthetic RFC 2544 benchmark addresses. Existing Docker allocation conflicts stop the fixture.
$legacySubnet = '198.18.234.0/28'
$legacyGateway = '198.18.234.1'
$primaryAddress = '198.18.234.2'
$legacyEdge = '198.18.234.3'
$isolatedSubnet = '198.18.234.32/28'
$dynamicPool = '198.18.234.40/29'
$isolatedGateway = '198.18.234.33'
$secondaryAddress = '198.18.234.34'
$isolatedEdge = '198.18.234.35'
$issuer = 'https://fixture.example.invalid'
$resource = "$issuer/mcp-automation"

function Assert-DualNetworkFixture {
    param([bool]$Condition, [string]$Check)
    if (!$Condition) { throw "Fixture assertion failed ($Check)." }
}

function Assert-DualNetworkFixtureRejection {
    param([scriptblock]$Action, [string]$Expected)
    try { & $Action | Out-Null }
    catch {
        if ($_.Exception.Message -ceq $Expected) { return }
        throw
    }
    throw 'The single-network interface accepted the synthetic dual-network request.'
}

$legacy = [Net.IPNetwork]::Parse($legacySubnet)
$isolated = [Net.IPNetwork]::Parse($isolatedSubnet)
$pool = [Net.IPNetwork]::Parse($dynamicPool)
$primaryIp = [Net.IPAddress]::Parse($primaryAddress)
$secondaryIp = [Net.IPAddress]::Parse($secondaryAddress)
Assert-DualNetworkFixture -Condition ($legacy.Contains($primaryIp) -and !$legacy.Contains($isolated.BaseAddress) -and
    !$isolated.Contains($legacy.BaseAddress) -and $isolated.Contains($secondaryIp) -and
    $isolated.Contains($pool.BaseAddress) -and !$pool.Contains($secondaryIp) -and
    $secondaryAddress -cnotin @($isolatedGateway, $isolatedEdge)) -Check 'separate static reservation'

if ($Mode -ceq 'Contract') {
    $edgeId = 'e' * 64
    $legacyId = 'a' * 64
    $isolatedId = 'b' * 64
    $settings = @{
        NetworkId = $legacyId; NetworkName = 'fixture-legacy'
        Edge = @{ ContainerId = $edgeId; Surface = 'Automation' }
        Addresses = @{ Primary = $primaryAddress; Secondary = $secondaryAddress }
    }
    function Invoke-GatewayNginxDocker {
        param([string[]]$Arguments)
        if ($Arguments[0] -cne 'network' -or $Arguments[-1] -cne $script:inspected.Id) { throw 'Unexpected mock query.' }
        return ConvertTo-Json -InputObject $script:inspected -Depth 8 -Compress
    }
    $script:inspected = @{
        Id = $legacyId; Name = 'fixture-legacy'; Internal = $true
        Containers = @{ $edgeId = @{ IPv4Address = "$legacyEdge/28" } }
        IPAM = @{ Config = @(@{ Subnet = $legacySubnet; Gateway = $legacyGateway }) }
    }
    $expected = 'General Gateway slot addresses are not reserved outside a single dynamic IP pool.'
    Assert-DualNetworkFixtureRejection -Action { Assert-GeneralGatewayHostNetwork -Settings $settings } -Expected $expected
    $settings.NetworkId = $isolatedId
    $settings.NetworkName = 'fixture-isolated'
    $script:inspected = @{
        Id = $isolatedId; Name = 'fixture-isolated'; Internal = $true
        Containers = @{ $edgeId = @{ IPv4Address = "$isolatedEdge/28" } }
        IPAM = @{ Config = @(@{ Subnet = $isolatedSubnet; IPRange = $dynamicPool; Gateway = $isolatedGateway }) }
    }
    Assert-DualNetworkFixtureRejection -Action { Assert-GeneralGatewayHostNetwork -Settings $settings } -Expected $expected
    $privateChecked = $false
    if ($ProtectedPreflightPath) {
        . (Resolve-Path -LiteralPath $ProtectedPreflightPath).ProviderPath
        $oauth = @{ issuer = $issuer; resource = $resource; jwkRfc7638Sha256 = 'F' * 64 }
        $general = @{ primary = '192.0.2.2'; secondary = '192.0.2.3' }
        $ownership = @{
            network = @{ name = 'fixture-legacy'; id = $legacyId }
            edge = @{ containerId = $edgeId; address = $legacyEdge }
            primary = @{ address = $primaryAddress }; generalReservations = $general
        }
        $authorization = @{
            networkName = 'fixture-isolated'; networkId = $isolatedId; address = $secondaryAddress; alias = 'fixture-secondary'
            edgeContainerId = $edgeId; issuer = $issuer; resource = $resource
            oauthPublicKeySha256 = $oauth.jwkRfc7638Sha256; generalReservations = $general
        }
        Assert-DualNetworkFixtureRejection -Action {
            Assert-FormalAutomationSecondaryAvailable -Authorization $authorization -Ownership $ownership -PrimaryNetwork @{} -PrimaryOAuth $oauth
        } -Expected 'AUTOMATION_SLOT_AUTHORIZATION_BINDING_MISMATCH'
        $privateChecked = $true
    }
    return [ordered]@{ mode = 'Contract'; passed = $true; publicSingleNetworkRejections = 2
        privateBindingRejection = $privateChecked; isolatedStaticOutsideDynamicPool = $true; nativeExecuted = $false } | ConvertTo-Json -Compress
}

# Native mode requires an explicitly local Linux engine. It never pulls images or publishes ports.
$docker = Get-Command docker -CommandType Application -ErrorAction Stop | Select-Object -First 1
$context = & $docker.Source context inspect $DockerContext --format '{{.Endpoints.docker.Host}}'
if ($LASTEXITCODE -ne 0 -or $context -cnotin @('unix:///var/run/docker.sock', 'npipe:////./pipe/docker_engine', 'npipe:////./pipe/dockerDesktopLinuxEngine')) {
    throw 'Native fixture requires a supported local Docker socket.'
}
function Invoke-DualNetworkDocker {
    param([string[]]$Arguments)
    $result = & $docker.Source --context $DockerContext @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Fixture Docker operation failed ($($Arguments[0]))." }
    return $result -join [Environment]::NewLine
}
function Invoke-GatewayNginxDocker {
    param([string[]]$Arguments)
    return Invoke-DualNetworkDocker -Arguments $Arguments
}

$os = Invoke-DualNetworkDocker -Arguments @('info', '--format', '{{.OSType}}')
Assert-DualNetworkFixture -Condition ($os -ceq 'linux') -Check 'Linux engine'
$image = 'nginx:1.28-alpine@sha256:a8b39bd9cf0f83869a2162827a0caf6137ddf759d50a171451b335cecc87d236'
[void](Invoke-DualNetworkDocker -Arguments @('image', 'inspect', '--format', '{{.Id}}', $image))
$id = 'contexthub-dual-net-' + [guid]::NewGuid().ToString('N')
$label = "contexthub.isolated-dual-net=$id"
$oldNet = "$id-old"
$newNet = "$id-new"
$createdContainers = [Collections.Generic.List[string]]::new()
$createdNetworks = [Collections.Generic.List[string]]::new()
$scratch = [IO.Directory]::CreateTempSubdirectory('contexthub-dual-net-')
$paths = [Collections.Generic.List[string]]::new()
$cleanupFailures = [Collections.Generic.List[string]]::new()

function Set-DualNetworkFixtureFile {
    [Diagnostics.CodeAnalysis.SuppressMessage('PSUseShouldProcessForStateChangingFunctions', '', Justification='Writes a generated file into this fixture scratch directory only.')]
    param([string]$Name, [string]$Text)
    $path = Join-Path $scratch.FullName $Name
    $paths.Add($path)
    [IO.File]::WriteAllText($path, $Text.Replace([string][char]13, ''), [Text.UTF8Encoding]::new($false))
    return $path
}

function New-DualNetworkFixtureContainer {
    [Diagnostics.CodeAnalysis.SuppressMessage('PSUseShouldProcessForStateChangingFunctions', '', Justification='Creates an exact labeled container owned by this fixture only.')]
    param([string]$Name, [string]$Network, [string]$Address, [string]$Configuration)
    $result = Invoke-DualNetworkDocker -Arguments @('create', '--pull', 'never', '--name', $Name,
        '--label', $label, '--network', $Network, '--ip', $Address, $image)
    $createdContainers.Add($result)
    [void](Invoke-DualNetworkDocker -Arguments @('cp', $Configuration, "$($result):/etc/nginx/nginx.conf"))
    return $result
}

function Get-DualNetworkEndpoint {
    param([string]$Container, [string]$Network, [int]$ExpectedAttachmentCount = 1)
    $networks = Invoke-DualNetworkDocker -Arguments @('inspect', '--format', '{{json .NetworkSettings.Networks}}', $Container) | ConvertFrom-Json -AsHashtable
    if (!$networks.Contains($Network) -or $networks.Count -ne $ExpectedAttachmentCount) {
        throw 'Fixture attachment set differs from the expected network membership.'
    }
    $endpoint = $networks[$Network]
    if ($endpoint['NetworkID'] -cnotmatch '^[0-9a-f]{64}$' -or $endpoint['EndpointID'] -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Fixture endpoint identity is missing.'
    }
    return "$($endpoint['NetworkID'])|$($endpoint['EndpointID'])|$($endpoint['IPAddress'])"
}

function Get-DualNetworkDefaultRoute {
    param([string]$Container)
    return Invoke-DualNetworkDocker -Arguments @('exec', $Container, 'ip', '-4', 'route', 'show', 'default')
}

function Wait-DualNetworkFixtureCondition {
    param([scriptblock]$Condition)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try { & $Condition; return }
        catch {
            if ($timer.Elapsed.TotalSeconds -ge 10) { throw }
            Start-Sleep -Milliseconds 100
        }
    } while ($true)
}

function Assert-DualNetworkOAuthChallenge {
    param($Edge, [string]$Address, [string]$Slot)
    $challenge = Invoke-DualNetworkDocker -Arguments @('exec', $Edge.ContainerId, 'curl', '--noproxy', $Address,
        '-sS', '--max-time', '4', '-D', '-', '-o', '/dev/null', "http://$($Address):8080/mcp-automation")
    $metadata = "$issuer/.well-known/oauth-protected-resource/mcp-automation"
    $expectedChallenge = '(?im)^WWW-Authenticate: Bearer resource_metadata="' + [regex]::Escape($metadata) + '"\r?$'
    Assert-DualNetworkFixture -Condition ($challenge -cmatch '(?m)^HTTP/1[.]1 401 ' -and
        $challenge -cmatch ('(?im)^X-Fixture-Slot: ' + $Slot + '\r?$') -and
        $challenge -cmatch $expectedChallenge) -Check 'protected dedicated challenge preserved'
}

function Assert-DualNetworkPrimaryRoute {
    param($Edge, $Expected)
    $route = Get-GatewayNginxRoute -Edge $Edge
    Assert-DualNetworkFixture -Condition ($route.Slot -ceq $Expected.Slot -and $route.Address -ceq $Expected.Address -and
        $route.Generation -ceq $Expected.Generation) -Check 'live Primary route unchanged'
    Assert-GatewayNginxReady -Edge $Edge -Route $route
    Assert-DualNetworkOAuthChallenge -Edge $Edge -Address '127.0.0.1' -Slot 'Primary'
}

try {
    $legacyId = Invoke-DualNetworkDocker -Arguments @('network', 'create', '--label', $label,
        '--internal', '--subnet', $legacySubnet, '--gateway', $legacyGateway, $oldNet)
    $createdNetworks.Add($legacyId)
    $backend = @'
worker_processes 1;
events {}
http {
  server {
    listen 8080;
    default_type application/json;
    location = /health/ready { return 200 '{"ready":true}'; }
    location = /mcp-automation {
      add_header X-Fixture-Slot @SLOT@ always;
      add_header WWW-Authenticate 'Bearer resource_metadata="@ISSUER@/.well-known/oauth-protected-resource/mcp-automation"' always;
      return 401;
    }
    location = /.well-known/oauth-protected-resource/mcp-automation {
      return 200 '{"resource":"@RESOURCE@","authorization_servers":["@ISSUER@"],"scopes_supported":["governance:scheduled"]}';
    }
    location = /.well-known/openid-configuration/mcp-automation {
      return 200 '{"issuer":"@ISSUER@","jwks_uri":"@ISSUER@/.well-known/jwks.json","authorization_endpoint":"@ISSUER@/oauth/chat/authorize","token_endpoint":"@ISSUER@/oauth/chat/token","userinfo_endpoint":"@ISSUER@/userinfo","id_token_signing_alg_values_supported":["RS256"]}';
    }
    location = /.well-known/jwks.json {
      return 200 '{"keys":[{"kty":"RSA","use":"sig","alg":"RS256","kid":"fixture","n":"synthetic-modulus","e":"AQAB"}]}';
    }
    location / { return 404; }
  }
}
'@
    $backend = $backend.Replace('@RESOURCE@', $resource).Replace('@ISSUER@', $issuer)
    $primaryConf = Set-DualNetworkFixtureFile -Name 'primary.conf' -Text $backend.Replace('@SLOT@', 'Primary')
    $secondaryConf = Set-DualNetworkFixtureFile -Name 'secondary.conf' -Text $backend.Replace('@SLOT@', 'Secondary')
    $edgeConf = Set-DualNetworkFixtureFile -Name 'edge.conf' -Text @'
worker_processes 2;
events {}
http {
  access_log off;
  include /etc/nginx/contexthub-automation-active.inc;
  server {
    listen 8080;
    location / { proxy_pass http://contexthub_automation_gateway; }
  }
}
'@
    $primaryId = New-DualNetworkFixtureContainer -Name "$id-primary" -Network $oldNet -Address $primaryAddress -Configuration $primaryConf
    $edgeId = New-DualNetworkFixtureContainer -Name "$id-edge" -Network $oldNet -Address $legacyEdge -Configuration $edgeConf
    $generation = [guid]::NewGuid().ToString('N')
    $edge = @{ Surface = 'Automation'; ContainerId = $edgeId; ProbePort = 8081; BackendPort = 8080
        BootstrapGeneration = $generation; StatePath = Join-Path $scratch.FullName 'unused-fence.json'
        IncludePath = '/etc/nginx/contexthub-automation-active.inc'; PublicMcpUrl = $resource }
    $pinnedRoute = @{ Slot = 'Primary'; Address = $primaryAddress; Generation = $generation }
    $include = Set-DualNetworkFixtureFile -Name 'active.inc' -Text (Format-GatewayNginxInclude -Edge $edge -Route $pinnedRoute)
    [void](Invoke-DualNetworkDocker -Arguments @('cp', $include, "$($edgeId):$($edge.IncludePath)"))
    [void](Invoke-DualNetworkDocker -Arguments @('start', $primaryId, $edgeId))
    Wait-DualNetworkFixtureCondition -Condition { Assert-DualNetworkPrimaryRoute -Edge $edge -Expected $pinnedRoute }
    $primaryBefore = Get-DualNetworkEndpoint -Container $primaryId -Network $oldNet
    $edgeBefore = Get-DualNetworkEndpoint -Container $edgeId -Network $oldNet
    $edgeDefaultBefore = Get-DualNetworkDefaultRoute -Container $edgeId
    $primaryDefaultBefore = Get-DualNetworkDefaultRoute -Container $primaryId
    $keyBefore = Get-GatewayNginxOAuthIdentity -Edge $edge -Address $primaryAddress

    $newId = Invoke-DualNetworkDocker -Arguments @('network', 'create', '--label', $label,
        '--internal', '--subnet', $isolatedSubnet, '--ip-range', $dynamicPool, '--gateway', $isolatedGateway, $newNet)
    $createdNetworks.Add($newId)
    $reservation = Invoke-DualNetworkDocker -Arguments @('network', 'inspect', '--format', '{{json .}}', $newId) | ConvertFrom-Json -AsHashtable
    $range = @($reservation['IPAM']['Config'])
    Assert-DualNetworkFixture -Condition ($reservation['Internal'] -eq $true -and $range.Count -eq 1 -and
        $range[0]['Subnet'] -ceq $isolatedSubnet -and $range[0]['IPRange'] -ceq $dynamicPool -and
        $range[0]['Gateway'] -ceq $isolatedGateway -and !$reservation['Containers'].Count) -Check 'owned isolated IPAM'
    [void](Invoke-DualNetworkDocker -Arguments @('network', 'connect', '--ip', $isolatedEdge, $newId, $edgeId))
    $secondaryId = New-DualNetworkFixtureContainer -Name "$id-secondary" -Network $newNet -Address $secondaryAddress -Configuration $secondaryConf
    [void](Invoke-DualNetworkDocker -Arguments @('start', $secondaryId))
    Wait-DualNetworkFixtureCondition -Condition {
        [void](Invoke-GatewayNginxGet -Edge $edge -Url "http://$($secondaryAddress):8080/health/ready")
    }
    $secondaryOnNew = Get-DualNetworkEndpoint -Container $secondaryId -Network $newNet
    $edgeOnNew = Get-DualNetworkEndpoint -Container $edgeId -Network $newNet -ExpectedAttachmentCount 2
    Assert-DualNetworkFixture -Condition ($secondaryOnNew.StartsWith("$newId|") -and $secondaryOnNew.EndsWith("|$secondaryAddress") -and
        $edgeOnNew.StartsWith("$newId|") -and $edgeOnNew.EndsWith("|$isolatedEdge")) -Check 'new network endpoint binding'
    Assert-DualNetworkFixture -Condition ((Get-GatewayNginxOAuthIdentity -Edge $edge -Address $primaryAddress) -ceq $keyBefore -and
        (Get-GatewayNginxOAuthIdentity -Edge $edge -Address $secondaryAddress) -ceq $keyBefore) -Check 'dedicated OAuth identity'
    Assert-DualNetworkOAuthChallenge -Edge $edge -Address $secondaryAddress -Slot 'Secondary'
    Assert-DualNetworkPrimaryRoute -Edge $edge -Expected $pinnedRoute
    Assert-DualNetworkFixture -Condition ((Get-DualNetworkDefaultRoute -Container $edgeId) -ceq $edgeDefaultBefore -and
        (Get-DualNetworkDefaultRoute -Container $primaryId) -ceq $primaryDefaultBefore -and
        (Get-DualNetworkEndpoint -Container $primaryId -Network $oldNet) -ceq $primaryBefore -and
        (Get-DualNetworkEndpoint -Container $edgeId -Network $oldNet -ExpectedAttachmentCount 2) -ceq $edgeBefore) -Check 'original endpoints and default routes unchanged'

    # Reverse only the staged endpoint and attachment. The active route has never switched.
    [void](Invoke-DualNetworkDocker -Arguments @('rm', '-f', $secondaryId))
    [void]$createdContainers.Remove($secondaryId)
    [void](Invoke-DualNetworkDocker -Arguments @('network', 'disconnect', $newId, $edgeId))
    [void](Invoke-DualNetworkDocker -Arguments @('network', 'rm', $newId))
    [void]$createdNetworks.Remove($newId)
    Assert-DualNetworkPrimaryRoute -Edge $edge -Expected $pinnedRoute
    Assert-DualNetworkFixture -Condition ((Get-DualNetworkEndpoint -Container $primaryId -Network $oldNet) -ceq $primaryBefore -and
        (Get-DualNetworkEndpoint -Container $edgeId -Network $oldNet) -ceq $edgeBefore -and
        (Get-DualNetworkDefaultRoute -Container $edgeId) -ceq $edgeDefaultBefore -and
        (Get-DualNetworkDefaultRoute -Container $primaryId) -ceq $primaryDefaultBefore -and
        (Get-GatewayNginxOAuthIdentity -Edge $edge -Address $primaryAddress) -ceq $keyBefore) -Check 'rollback preserving base'

    $fixtureResult = [ordered]@{ mode = 'Native'; passed = $true; syntheticOAuth = $true; originalRoutePreserved = $true
        isolatedStageReady = $true; rollbackPreservedPrimary = $true }
}
finally {
    foreach ($container in $createdContainers) {
        try { [void](Invoke-DualNetworkDocker -Arguments @('rm', '-f', $container)) }
        catch { $cleanupFailures.Add('container') }
    }
    foreach ($network in $createdNetworks) {
        try { [void](Invoke-DualNetworkDocker -Arguments @('network', 'rm', $network)) }
        catch { $cleanupFailures.Add('network') }
    }
    foreach ($path in $paths) { [IO.File]::Delete($path) }
    $scratch.Delete()
    if ($cleanupFailures.Count) { throw "Fixture cleanup failed ($($cleanupFailures -join ', ')); fixture label identity $id." }
}
$fixtureResult | ConvertTo-Json -Compress
