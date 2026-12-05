#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$Root,
    [string]$EvidencePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../TargetDeployment.Transaction.ps1')
. (Join-Path $PSScriptRoot '../TargetDeployment.GeneralGatewayNginx.ps1')

$rootPath = [IO.Path]::GetFullPath($Root)
if (Test-Path -LiteralPath $rootPath) { throw 'Fixture directory already exists.' }
[void][IO.Directory]::CreateDirectory($rootPath)
$image = 'nginx:1.28-alpine@sha256:a8b39bd9cf0f83869a2162827a0caf6137ddf759d50a171451b335cecc87d236'
$network = "ctx-nginx-proof-$([guid]::NewGuid().ToString('N').Substring(0,10))"
$containers = [Collections.Generic.List[string]]::new()
$networkId = $null
$http = $null
$stream = $null
$passed = $false

function Assert-GatewayFixtureEqual {
    param($Actual, $Expected, [string]$Case)
    if ($Actual -cne $Expected) { throw "$Case expected [$Expected] but received [$Actual]." }
}

function Assert-GatewayFixtureRejection {
    param([scriptblock]$Action, [string]$ExpectedError)
    try { & $Action }
    catch {
        if ($_.Exception.Message -cnotmatch $ExpectedError) { throw }
        return
    }
    throw 'The Gateway operation unexpectedly succeeded.'
}

function Invoke-GatewayFixtureContainerCreation {
    param([string]$Config, [string]$Alias, [switch]$Publish)
    $options = @('create', '--network', $network, '--network-alias', $Alias)
    if ($Publish) { $options += @('-p', '127.0.0.1::8080') }
    $id = Invoke-GatewayNginxDocker ($options + @($image))
    if ($id -cnotmatch '^[0-9a-f]{64}$') { throw 'Fixture container was not created.' }
    $containers.Add($id)
    $file = Join-Path $rootPath "$Alias.conf"
    [IO.File]::WriteAllText($file, $Config)
    [void](Invoke-GatewayNginxDocker @('cp', $file, "${id}:/etc/nginx/nginx.conf"))
    return $id
}

function Get-GatewayFixtureAddress {
    param([string]$Container)
    Invoke-GatewayNginxDocker @('inspect', '--format', "{{(index .NetworkSettings.Networks `"$network`").IPAddress}}", $Container)
}

function Write-GatewayFixtureInclude {
    param($Edge, $Route)
    $file = Join-Path $rootPath 'seed.inc'
    [IO.File]::WriteAllText($file, (Format-GatewayNginxInclude $Edge $Route))
    [void](Invoke-GatewayNginxDocker @('cp', $file, "$($Edge.ContainerId):$($Edge.IncludePath)"))
}

try {
    [void](Invoke-GatewayNginxDocker @('image','inspect','--format','{{.Id}}',$image))
    $networkId = Invoke-GatewayNginxDocker @('network','create',$network)
    $template = @'
worker_processes 1;
events {}
http {
  access_log off;
  server {
    listen 8080;
    location = /health/ready { return 200 "ready"; }
    location = /who { return 200 "@SLOT@"; }
    location = /.well-known/oauth-protected-resource/mcp-chat {
      return 200 '{"resource":"https://gateway.example.invalid/mcp-chat","authorization_servers":["https://gateway.example.invalid"]}';
    }
    location = /.well-known/openid-configuration/mcp-chat {
      return 200 '{"issuer":"https://gateway.example.invalid","jwks_uri":"https://gateway.example.invalid/.well-known/jwks.json","authorization_endpoint":"https://gateway.example.invalid/oauth/chat/authorize","token_endpoint":"https://gateway.example.invalid/oauth/chat/token","userinfo_endpoint":"https://gateway.example.invalid/userinfo","id_token_signing_alg_values_supported":["RS256"]}';
    }
    location = /.well-known/jwks.json {
      return 200 '{"keys":[{"kid":"fixed-kid","kty":"RSA","use":"sig","alg":"RS256","n":"fixture-modulus","e":"AQAB"}]}';
    }
    location = /stream {
      root /usr/share/nginx/html;
      default_type application/octet-stream;
      limit_rate 1024;
    }
  }
}
'@
    $primaryContainer = Invoke-GatewayFixtureContainerCreation ($template.Replace('@SLOT@','Primary')) 'primary'
    $secondaryContainer = Invoke-GatewayFixtureContainerCreation ($template.Replace('@SLOT@','Secondary')) 'secondary'
    $fixtureBytes = [byte[]]::new(32768)
    [Random]::new(888).NextBytes($fixtureBytes)
    $fixtureStream = Join-Path $rootPath 'stream'
    [IO.File]::WriteAllBytes($fixtureStream, $fixtureBytes)
    [void](Invoke-GatewayNginxDocker @('cp', $fixtureStream, "${primaryContainer}:/usr/share/nginx/html/stream"))
    [void](Invoke-GatewayNginxDocker @('start', $primaryContainer, $secondaryContainer))
    $primary = @{ Slot = 'Primary'; Address = (Get-GatewayFixtureAddress $primaryContainer); Generation = [guid]::NewGuid().ToString('N') }
    $secondary = @{ Slot = 'Secondary'; Address = (Get-GatewayFixtureAddress $secondaryContainer); Generation = [guid]::NewGuid().ToString('N') }
    $config = @'
worker_processes 2;
events {}
http {
  access_log off;
  include /etc/nginx/contexthub-general-active.inc;
  server {
    listen 8080;
    location / {
      proxy_buffering off;
      proxy_next_upstream off;
      proxy_pass http://contexthub_chat_gateway;
    }
  }
}
'@
    $edge = @{
        ContainerId = (Invoke-GatewayFixtureContainerCreation $config 'edge' -Publish)
        StatePath = (Join-Path $rootPath 'worker-fence.json')
        IncludePath = '/etc/nginx/contexthub-general-active.inc'
        ProbePort = 8081
        BackendPort = 8080
        BootstrapGeneration = $primary.Generation
        PublicMcpUrl = 'https://gateway.example.invalid/mcp-chat'
    }
    Write-GatewayFixtureInclude $edge $primary
    [void](Invoke-GatewayNginxDocker @('start', $edge.ContainerId))
    $published = Invoke-GatewayNginxDocker @('port', $edge.ContainerId, '8080/tcp')
    if ($published -cnotmatch '^127[.]0[.]0[.]1:([0-9]+)$') { throw 'Fixture edge was not published only to loopback.' }
    $http = [Net.Http.HttpClient]::new([Net.Http.SocketsHttpHandler]@{ UseProxy = $false })
    $http.BaseAddress = [uri]"http://$published"
    $http.Timeout = [TimeSpan]::FromSeconds(20)
    $http.DefaultRequestHeaders.ConnectionClose = $true

    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try { $live = Get-GatewayNginxRoute $edge; break }
        catch {
            if ($timer.Elapsed.TotalSeconds -gt 10) { throw }
            Start-Sleep -Milliseconds 200
        }
    } while ($true)
    Assert-GatewayNginxReady $edge $live
    Assert-GatewayNginxSlotAvailable $edge 'Secondary'
    Assert-GatewayFixtureRejection { Assert-GatewayNginxSlotAvailable $edge 'Primary' } 'safely inactive'
    $stream = $http.GetAsync('/stream', [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
    [void]$stream.EnsureSuccessStatusCode()
    Invoke-GatewayNginxSwitch $edge $secondary $primary
    Assert-GatewayFixtureEqual ($http.GetStringAsync('/who').GetAwaiter().GetResult()) 'Secondary' 'New connections reach Secondary'
    Assert-GatewayFixtureRejection { Assert-GatewayNginxSlotAvailable $edge 'Primary' } 'still has workers'
    $received = $stream.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
    Assert-GatewayFixtureEqual ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($received))) `
        ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($fixtureBytes))) 'Old response completed across reload'

    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try { Assert-GatewayNginxSlotAvailable $edge 'Primary'; break }
        catch {
            if ($timer.Elapsed.TotalSeconds -gt 10) { throw }
            Start-Sleep -Milliseconds 200
        }
    } while ($true)
    Invoke-GatewayNginxSwitch $edge $primary $secondary -Restore
    Assert-GatewayFixtureEqual ($http.GetStringAsync('/who').GetAwaiter().GetResult()) 'Primary' 'Rollback reaches Primary'

    $staged = $secondary.Clone()
    $staged.Generation = (Get-GatewayNginxRoute $edge).Generation
    Write-GatewayFixtureInclude $edge $staged
    Assert-GatewayFixtureEqual (Get-GatewayNginxRoute $edge).Slot 'Primary' 'Live observation ignores staged disk content'
    Assert-GatewayFixtureRejection { Assert-GatewayNginxSlotAvailable $edge 'Secondary' } 'safely inactive'
    Invoke-GatewayNginxSwitch $edge $primary $secondary -Restore
    $retained = Get-GatewayNginxRoute $edge
    Assert-GatewayFixtureEqual (Get-GatewayNginxDiskRoute $edge).Generation $retained.Generation 'Restore repairs staged disk content'
    Assert-GatewayFixtureEqual (Get-GatewayNginxDiskRoute $edge).Slot 'Primary' 'Equal generation does not hide an incorrect disk slot'
    Assert-GatewayFixtureEqual ($http.GetStringAsync('/who').GetAwaiter().GetResult()) 'Primary' 'Disk recovery retained live route'

    $fenceBackup = Join-Path $rootPath 'saved-fence.json'
    [IO.File]::Move($edge.StatePath, $fenceBackup)
    Assert-GatewayFixtureRejection { Assert-GatewayNginxSlotAvailable $edge 'Secondary' } 'fence is missing'
    [IO.File]::Move($fenceBackup, $edge.StatePath)

    $secondaryConfig = Join-Path $rootPath 'secondary.conf'
    [IO.File]::WriteAllText($secondaryConfig, $template.Replace('@SLOT@','Secondary').Replace('fixture-modulus','other-modulus'))
    [void](Invoke-GatewayNginxDocker @('cp', $secondaryConfig, "${secondaryContainer}:/etc/nginx/nginx.conf"))
    [void](Invoke-GatewayNginxDocker @('exec', $secondaryContainer, 'nginx', '-s', 'reload'))
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ((Get-GatewayNginxOAuthIdentity $edge $secondary.Address) -cnotlike '*|other-modulus|*') {
        if ($timer.Elapsed.TotalSeconds -gt 10) { throw 'Fixture signing key change was not observed.' }
        Start-Sleep -Milliseconds 200
    }
    Assert-GatewayFixtureRejection { Invoke-GatewayNginxSwitch $edge $secondary $primary } 'signing key differs'
    Assert-GatewayFixtureEqual (Get-GatewayNginxRoute $edge).Generation $retained.Generation 'Same key ID with different modulus did not change the route'

    [void](Invoke-GatewayNginxDocker @('stop', $secondaryContainer))
    Assert-GatewayFixtureRejection { Invoke-GatewayNginxSwitch $edge $secondary $primary } 'Nginx command failed'
    Assert-GatewayFixtureEqual (Get-GatewayNginxRoute $edge).Generation $retained.Generation 'Unready candidate did not change the route'
    $passed = $true
}
finally {
    if ($stream) { $stream.Dispose() }
    if ($http) { $http.Dispose() }
    foreach ($container in $containers) {
        [void](Invoke-GatewayNginxDocker @('rm', '-f', $container))
    }
    if ($networkId) { [void](Invoke-GatewayNginxDocker @('network', 'rm', $networkId)) }
    if ($passed) {
        $proof = [ordered]@{ passed = $true; bytes = 32768; rejectedSameKidDifferentModulus = $true
            nginx = $image; removedContainers = $containers.Count; removedNetwork = $network }
        $json = ConvertTo-Json -InputObject $proof -Compress
        if ($EvidencePath) { [IO.File]::WriteAllText($EvidencePath, $json) }
        $json
    }
}
