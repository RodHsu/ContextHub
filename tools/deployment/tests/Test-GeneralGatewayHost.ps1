#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Root, [string]$EvidencePath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $PSScriptRoot
. (Join-Path $source 'TargetDeployment.GeneralGatewayNginx.ps1')

$rootPath = [IO.Path]::GetFullPath($Root)
if (Test-Path -LiteralPath $rootPath) { throw 'Fixture directory already exists.' }
[void][IO.Directory]::CreateDirectory($rootPath)
$project = 'ctx-gateway-host-' + [guid]::NewGuid().ToString('N').Substring(0,10)
$image = 'nginx:1.28-alpine@sha256:a8b39bd9cf0f83869a2162827a0caf6137ddf759d50a171451b335cecc87d236'
$candidateTag = "localhost/${project}:candidate"
$network = $project
$dataNetwork = "$project-data"
$compose = Join-Path $rootPath 'compose.json'
$edgeId = $null
$networkId = $null
$dataNetworkId = $null
$blockerId = $null
$stream = $null
$candidateBuilt = $false
$passed = $false

function Assert-HostFixtureEqual {
    param($Actual, $Expected, [string]$Case)
    if ($Actual -cne $Expected) { throw "$Case expected [$Expected] but received [$Actual]." }
}

function Assert-HostFixtureRejection {
    param([scriptblock]$Action, [string]$Expected)
    try { & $Action }
    catch {
        if ($_.Exception.Message -cnotmatch $Expected) { throw }
        return
    }
    throw 'The host fixture operation unexpectedly succeeded.'
}

function Get-HostFixtureId {
    param([string]$Service)
    Invoke-GatewayNginxDocker @('ps','--all','--quiet','--no-trunc','--filter',"label=com.docker.compose.project=$project",
        '--filter',"label=com.docker.compose.service=$Service")
}

try {
    $baselineId = Invoke-GatewayNginxDocker @('image','inspect','--format','{{.Id}}',$image)
    $subnet = "10.243.$(Get-Random -Minimum 4 -Maximum 249)"
    $networkId = Invoke-GatewayNginxDocker @('network','create','--internal','--subnet',"$subnet.0/24",
        '--ip-range',"$subnet.128/26",$network)
    $dataNetworkId = Invoke-GatewayNginxDocker @('network','create','--internal',$dataNetwork)
    $addresses = @{ Primary = "$subnet.20"; Secondary = "$subnet.21" }
    $gatewayFile = Join-Path $rootPath 'gateway.conf'
    $edgeFile = Join-Path $rootPath 'edge.conf'
    $includeFile = Join-Path $rootPath 'active.inc'
    $fixtureEnv = Join-Path $rootPath 'fixture.env'
    [IO.File]::WriteAllText($fixtureEnv, "CONTEXT_HUB_FIXTURE_ENV=isolated`n")
    [IO.File]::WriteAllText($gatewayFile, @'
events {}
http {
  access_log off;
  server {
    listen 8080;
    location = /health/ready { return 200 "ready"; }
    location = /bootstrap-stream {
      root /usr/share/nginx/html;
      default_type application/octet-stream;
      limit_rate 1024;
    }
    location = /.well-known/oauth-protected-resource/mcp-chat {
      return 200 '{"resource":"https://gateway.example.invalid/mcp-chat","authorization_servers":["https://gateway.example.invalid"]}';
    }
    location = /.well-known/openid-configuration/mcp-chat {
      return 200 '{"issuer":"https://gateway.example.invalid","jwks_uri":"https://gateway.example.invalid/.well-known/jwks.json","authorization_endpoint":"https://gateway.example.invalid/oauth/chat/authorize","token_endpoint":"https://gateway.example.invalid/oauth/chat/token","userinfo_endpoint":"https://gateway.example.invalid/userinfo","id_token_signing_alg_values_supported":["RS256"]}';
    }
    location = /.well-known/jwks.json {
      return 200 '{"keys":[{"kid":"fixture","kty":"RSA","use":"sig","alg":"RS256","n":"fixture-modulus","e":"AQAB"}]}';
    }
  }
}
'@)
    [IO.File]::WriteAllText($edgeFile, @'
worker_processes 2;
events {}
http {
  access_log off;
  include /etc/nginx/contexthub-general-active.inc;
  server {
    listen 8080;
    location = /bootstrap-stream {
      proxy_buffering off;
      proxy_next_upstream off;
      proxy_pass http://contexthub_chat_gateway;
    }
  }
}
'@)
    [IO.File]::WriteAllText((Join-Path $rootPath 'Dockerfile'), "FROM $image`nLABEL org.context-hub.fixture=$project`n")
    [void](Invoke-GatewayNginxDocker @('build','--quiet','--pull=false','--network','none','--tag',$candidateTag,$rootPath))
    $candidateBuilt = $true
    $candidateId = Invoke-GatewayNginxDocker @('image','inspect','--format','{{.Id}}',$candidateTag)
    if ($candidateId -ceq $baselineId) { throw 'Fixture must use distinct retained and candidate image IDs.' }
    $gateway = @{
        image = $image
        networks = @{ data = @{ aliases = @('primary-gateway') } }
        ports = @(@{ target=8080; published='0'; host_ip='127.0.0.1' })
        volumes = @(@{ type='bind'; source='./gateway.conf'; target='/etc/nginx/nginx.conf'; read_only=$true })
        env_file = @('./fixture.env')
        environment = @{ FIXTURE_LITERAL = '$$literal' }
        healthcheck = @{ test=@('CMD','curl','-fsS','http://127.0.0.1:8080/health/ready'); interval='1s'; timeout='2s'; retries=10 }
    }
    $model = @{ services = @{
        'chatgpt-gateway' = $gateway
        'automation-gateway' = @{ image=$image; networks=@{ data=@{} } }
    }; networks = @{ data = @{ external=$true; name=$dataNetwork } } }
    [IO.File]::WriteAllText($compose, (ConvertTo-Json -InputObject $model -Depth 20))
    [void](Invoke-GatewayNginxDocker @('compose','--project-name',$project,'-f',$compose,
        'up','--detach','--no-deps','--pull','never','--wait'))
    $primaryId = Get-HostFixtureId 'chatgpt-gateway'
    $automationId = Get-HostFixtureId 'automation-gateway'
    if ($primaryId -cnotmatch '^[0-9a-f]{64}$' -or $automationId -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Fixture baseline services are missing.'
    }
    [void](Invoke-GatewayNginxDocker @('network','connect','--ip',$addresses.Primary,$network,$primaryId))
    $edgeId = Invoke-GatewayNginxDocker @('create','--network',$network,'--ip',"$subnet.10",$image)
    $route = @{ Slot='Primary'; Address=$addresses.Primary; Generation=[Guid]::NewGuid().ToString('N') }
    $settings = @{
        Project=$project; NetworkName=$network; NetworkKey='ingress'; NetworkId=$networkId
        SecondaryAlias='secondary-gateway'; Addresses=$addresses
        Edge=@{ ContainerId=$edgeId; StatePath=(Join-Path $rootPath 'fence.json')
            IncludePath='/etc/nginx/contexthub-general-active.inc'; BootstrapGeneration=$route.Generation
            ProbePort=8081; BackendPort=8080; PublicMcpUrl='https://gateway.example.invalid/mcp-chat' }
    }
    [IO.File]::WriteAllText($includeFile, (Format-GatewayNginxInclude $settings.Edge $route))
    [void](Invoke-GatewayNginxDocker @('cp',$edgeFile,"${edgeId}:/etc/nginx/nginx.conf"))
    [void](Invoke-GatewayNginxDocker @('cp',$includeFile,"${edgeId}:/etc/nginx/contexthub-general-active.inc"))
    [void](Invoke-GatewayNginxDocker @('start',$edgeId))

    $adapter = 'Invoke-HostFixtureCompose.ps1'
    [IO.File]::WriteAllText((Join-Path $rootPath $adapter), @'
param([string[]]$Command, [AllowNull()][string]$OverlayJson, [string]$Revision)
$ErrorActionPreference = 'Stop'
$settings = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'general-gateway-host.json') -Raw | ConvertFrom-Json
$base = @('compose','--project-name',$settings.settings.Project,'-f',(Join-Path $PSScriptRoot 'compose.json'))
if ($OverlayJson) {
    $result = $OverlayJson | & docker @base -f - @Command 2>$null
} else {
    $result = & docker @base @Command 2>$null
}
if ($LASTEXITCODE -ne 0) { throw "Fixture Compose $($Command[0]) failed." }
return ($result -join "`n").Trim()
'@)
    $pinned = @{}
    foreach ($file in @('TargetDeployment.Transaction.ps1','TargetDeployment.GeneralGatewayNginx.ps1','TargetDeployment.GeneralGatewayHost.ps1')) {
        Copy-Item -LiteralPath (Join-Path $source $file) -Destination $rootPath
    }
    foreach ($file in @('TargetDeployment.Transaction.ps1','TargetDeployment.GeneralGatewayNginx.ps1','TargetDeployment.GeneralGatewayHost.ps1',$adapter)) {
        $pinned[$file] = (Get-FileHash -LiteralPath (Join-Path $rootPath $file)).Hash
    }
    $manifest = Join-Path $rootPath 'general-gateway-host.json'
    [IO.File]::WriteAllText($manifest, (ConvertTo-Json -InputObject @{ composeAdapter=$adapter; settings=$settings; pinnedScripts=$pinned } -Depth 20))
    $controller = Join-Path $rootPath 'Invoke-GeneralGatewayCutover.ps1'
    $template = [IO.File]::ReadAllText((Join-Path $source 'Invoke-GeneralGatewayCutover.ps1'))
    [IO.File]::WriteAllText($controller, $template.Replace('CONFIG_SHA256_AT_ENROLLMENT', (Get-FileHash -LiteralPath $manifest).Hash))
    $revision = 'a' * 40
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try { $observed = & $controller -Operation Observe; break }
        catch { if ($timer.Elapsed.TotalSeconds -gt 8) { throw }; Start-Sleep -Milliseconds 200 }
    } while ($true)
    Assert-HostFixtureEqual $observed "Primary|$baselineId" 'Observe binds the route to the owned baseline image'
    $blockerId = Invoke-GatewayNginxDocker @('create','--network',$network,'--ip',$addresses.Secondary,$image)
    [void](Invoke-GatewayNginxDocker @('start',$blockerId))
    Assert-HostFixtureRejection {
        & $controller -Operation Stage -Slot Secondary -ImageId $candidateId -PeerImageId $baselineId -Revision $revision
    } 'unexpected endpoint'
    [void](Invoke-GatewayNginxDocker @('rm','-f',$blockerId))
    $blockerId = $null
    Assert-HostFixtureEqual (Get-HostFixtureId 'chatgpt-gateway-secondary') '' 'Address conflict created no secondary'

    $bytes = [byte[]]::new(32768)
    [Random]::new(731).NextBytes($bytes)
    $streamFile = Join-Path $rootPath 'bootstrap-stream'
    [IO.File]::WriteAllBytes($streamFile, $bytes)
    [void](Invoke-GatewayNginxDocker @('cp',$streamFile,"${primaryId}:/usr/share/nginx/html/bootstrap-stream"))
    $docker = (Get-Command docker -CommandType Application | Select-Object -First 1).Source
    $streamCommand = [Diagnostics.ProcessStartInfo]::new($docker)
    $streamCommand.UseShellExecute = $false
    $streamCommand.CreateNoWindow = $true
    foreach ($argument in @('exec',$edgeId,'curl','--noproxy','*','--silent','--fail','--max-time','50',
        '--include','--no-buffer','--output','/tmp/bootstrap-stream.http',
        'http://127.0.0.1:8080/bootstrap-stream')) {
        $streamCommand.ArgumentList.Add($argument)
    }
    $stream = [Diagnostics.Process]::Start($streamCommand)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($stream.HasExited) { throw 'The bootstrap stream exited before the reload.' }
        $statusLine = Invoke-GatewayNginxDocker @('exec',$edgeId,'sh','-c',
            'if test -f /tmp/bootstrap-stream.http; then head -n 1 /tmp/bootstrap-stream.http; fi')
        if ($statusLine -match '^HTTP/1[.]1 200 ') { break }
        if ($timer.Elapsed.TotalSeconds -gt 8) { throw 'The bootstrap stream did not send successful response headers.' }
        Start-Sleep -Milliseconds 200
    } while ($true)
    [void](Invoke-GatewayNginxDocker @('exec',$edgeId,'nginx','-s','reload'))
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $retiring = @(Get-GatewayNginxWorker $settings.Edge | Where-Object Kind -CEQ 'retiring')
        if ($retiring.Count) { break }
        if ($timer.Elapsed.TotalSeconds -gt 8) { throw 'The bootstrap stream did not keep a retiring worker alive.' }
        Start-Sleep -Milliseconds 200
    } while ($true)
    Assert-HostFixtureEqual (Get-GatewayNginxRoute $settings.Edge).Generation $route.Generation 'Reload kept the enrolled bootstrap generation'
    Assert-HostFixtureEqual (Test-Path -LiteralPath $settings.Edge.StatePath) $false 'No prior Gateway switch created a drain fence'
    Assert-HostFixtureRejection { Assert-GatewayNginxSlotAvailable $settings.Edge 'Secondary' } 'still has workers'
    & $controller -Operation Stage -Slot Secondary -ImageId $candidateId -PeerImageId $baselineId -Revision $revision
    $secondaryId = Get-HostFixtureId 'chatgpt-gateway-secondary'
    if ($secondaryId -cnotmatch '^[0-9a-f]{64}$') { throw 'The candidate slot was not staged.' }
    $retiringAfterStage = @(Get-GatewayNginxWorker $settings.Edge | Where-Object Kind -CEQ 'retiring')
    if (!($retiringAfterStage | Where-Object { $_.Identity -cin $retiring.Identity })) {
        throw 'The original bootstrap worker drained before the fresh Stage could be verified.'
    }
    Assert-HostFixtureRejection {
        & $controller -Operation Stage -Slot Secondary -ImageId $candidateId -PeerImageId $baselineId -Revision $revision
    } 'still has workers'
    Assert-HostFixtureEqual (Get-HostFixtureId 'chatgpt-gateway-secondary') $secondaryId 'Deferral did not replace the existing Secondary'
    if (!$stream.WaitForExit(50000) -or $stream.ExitCode -ne 0) { throw 'The existing Primary response did not complete.' }
    $receivedFile = Join-Path $rootPath 'received-bootstrap-stream'
    [void](Invoke-GatewayNginxDocker @('cp',"${edgeId}:/tmp/bootstrap-stream.http",$receivedFile))
    $response = [IO.File]::ReadAllBytes($receivedFile)
    $headersEnd = [Text.Encoding]::Latin1.GetString($response).IndexOf("`r`n`r`n", [StringComparison]::Ordinal)
    if ($headersEnd -lt 0) { throw 'The bootstrap stream response headers were incomplete.' }
    $received = [byte[]]$response[($headersEnd + 4)..($response.Length - 1)]
    $expectedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    $actualHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($received))
    Assert-HostFixtureEqual $actualHash $expectedHash 'Existing Primary response completed intact'
    $bindings = Invoke-GatewayNginxDocker @('inspect','--format','{{json .HostConfig.PortBindings}}',$secondaryId) |
        ConvertFrom-Json -AsHashtable
    if ($bindings.Count) { throw 'Secondary unexpectedly published a host port.' }
    $secondaryNetworks = Invoke-GatewayNginxDocker @('inspect','--format','{{json .NetworkSettings.Networks}}',$secondaryId) |
        ConvertFrom-Json -AsHashtable
    if (!$secondaryNetworks.Contains($dataNetwork) -or
        'primary-gateway' -cin $secondaryNetworks[$dataNetwork]['Aliases'] -or
        'secondary-gateway' -cnotin $secondaryNetworks[$network]['Aliases']) {
        throw 'Secondary did not preserve dependency connectivity with a distinct network identity.'
    }
    $environment = Invoke-GatewayNginxDocker @('inspect','--format','{{json .Config.Env}}',$secondaryId) | ConvertFrom-Json
    if ('CONTEXT_HUB_FIXTURE_ENV=isolated' -cnotin $environment -or 'FIXTURE_LITERAL=$literal' -cnotin $environment) {
        throw 'Secondary changed its inherited environment.'
    }
    Assert-HostFixtureEqual (& $controller -Operation Observe) "Primary|$baselineId" 'Stage kept Primary on ingress'
    & $controller -Operation Switch -Slot Secondary -ImageId $candidateId -PeerImageId $baselineId -Revision $revision
    & $controller -Operation Verify -Slot Secondary -ImageId $candidateId
    Assert-HostFixtureEqual (& $controller -Operation Observe) "Secondary|$candidateId" 'Switch selected exact candidate'
    & $controller -Operation Restore -Slot Primary -ImageId $baselineId -PeerImageId $candidateId -Revision $revision
    & $controller -Operation Verify -Slot Primary -ImageId $baselineId
    Assert-HostFixtureEqual (Get-HostFixtureId 'chatgpt-gateway') $primaryId 'Restore reused the retained container'
    Assert-HostFixtureEqual (Get-HostFixtureId 'automation-gateway') $automationId 'Automation was untouched'
    [IO.File]::AppendAllText($manifest, "`n")
    Assert-HostFixtureRejection { & $controller -Operation Observe } 'enrollment pin'
    $passed = $true
}
finally {
    if ($stream) {
        if (!$stream.HasExited) {
            try { $stream.Kill(); [void]$stream.WaitForExit(5000) }
            catch [InvalidOperationException] { if (!$stream.HasExited) { throw } }
        }
        $stream.Dispose()
    }
    if ($blockerId) { [void](Invoke-GatewayNginxDocker @('rm','-f',$blockerId)) }
    if ($edgeId) { [void](Invoke-GatewayNginxDocker @('rm','-f',$edgeId)) }
    $ids = Invoke-GatewayNginxDocker @('ps','--all','--quiet','--no-trunc','--filter',"label=com.docker.compose.project=$project")
    foreach ($id in ($ids -split '\r?\n')) {
        if ($id) { [void](Invoke-GatewayNginxDocker @('rm','-f',$id)) }
    }
    if ($networkId) { [void](Invoke-GatewayNginxDocker @('network','rm',$networkId)) }
    if ($dataNetworkId) { [void](Invoke-GatewayNginxDocker @('network','rm',$dataNetworkId)) }
    if ($candidateBuilt) { [void](Invoke-GatewayNginxDocker @('image','rm',$candidateTag)) }
    if ($passed) {
        $proof = [ordered]@{ passed=$true; network=$network; dataNetwork=$dataNetwork; addressConflictRejected=$true;
            stagedWhilePrimaryDrained=$true; existingSecondaryDeferred=$true; drainedResponseBytes=$received.Length;
            distinctPrivateAliases=$true; retainedContainerPreserved=$true; automationPreserved=$true; manifestTamperingRejected=$true }
        $json = ConvertTo-Json -InputObject $proof -Compress
        if ($EvidencePath) { [IO.File]::WriteAllText($EvidencePath, $json) }
        $json
    }
}
