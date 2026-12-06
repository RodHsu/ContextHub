#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$Root,
    [string]$EvidencePath,
    [switch]$InterruptAfterSwitch,
    [ValidateSet('General', 'Automation')][string]$Surface = 'General'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $PSScriptRoot
. (Join-Path $source 'TargetDeployment.GeneralGatewayNginx.ps1')
. (Join-Path $source 'TargetDeployment.Transaction.ps1')

$rootPath = [IO.Path]::GetFullPath($Root)
$journal = Join-Path $rootPath 'transaction.json'
$recoveryPlan = Join-Path $rootPath 'recovery-plan.json'
$target = Get-GatewayCutoverTarget @{ Surface=$Surface }
$service = $target.Service
$secondaryService = "$service-secondary"
$otherService = if ($Surface -ceq 'Automation') { 'chatgpt-gateway' } else { 'automation-gateway' }
$surfaceSlug = $Surface.ToLowerInvariant()
$manifestName = "$surfaceSlug-gateway-host.json"
$managedInclude = "contexthub-$surfaceSlug-active.inc"
if ($InterruptAfterSwitch) {
    $plan = Get-Content -LiteralPath $recoveryPlan -Raw | ConvertFrom-Json -AsHashtable
    $controller = Join-Path $rootPath 'Invoke-GeneralGatewayCutover.ps1'
    Invoke-TargetDeploymentTransaction -StatePath $journal `
        -GetCandidate { @{ targetRevision=$plan.candidate.revision; sourceSha=$plan.candidate.sourceSha; version=$plan.candidate.version } } `
        -Build { $plan.candidate } -Capture { $plan.retained } `
        -Apply {
            param($release)
            & $controller -Surface $Surface -Operation Switch -Slot $release.slot -ImageId $release.imageId `
                -PeerImageId $release.peerImageId -Revision $release.revision
            & $controller -Surface $Surface -Operation Verify -Slot $release.slot -ImageId $release.imageId
            [Environment]::Exit(27)
        } `
        -Verify { param($release) & $controller -Surface $Surface -Operation Verify -Slot $release.slot -ImageId $release.imageId } | Out-Null
    throw 'The host fixture did not interrupt after switching ingress.'
}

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
    throw "The host fixture operation did not reject with [$Expected]."
}

function Get-HostFixtureId {
    param([string]$Service)
    Invoke-GatewayNginxDocker @('ps','--all','--quiet','--no-trunc','--filter',"label=com.docker.compose.project=$project",
        '--filter',"label=com.docker.compose.service=$Service")
}

function Invoke-HostFixtureStream {
    param([string]$OutputPath)

    $docker = (Get-Command docker -CommandType Application | Select-Object -First 1).Source
    $command = [Diagnostics.ProcessStartInfo]::new($docker)
    $command.UseShellExecute = $false
    $command.CreateNoWindow = $true
    foreach ($argument in @('exec',$edgeId,'curl','--noproxy','*','--silent','--fail','--max-time','100',
        '--include','--no-buffer','--output',$OutputPath,"http://127.0.0.1:8080$($target.ResourcePath)")) {
        $command.ArgumentList.Add($argument)
    }
    [Diagnostics.Process]::Start($command)
}

function Wait-HostFixtureStreamHeader {
    param([Diagnostics.Process]$Process, [string]$OutputPath)

    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($Process.HasExited) { throw 'The fixture stream exited before the route changed.' }
        $statusLine = Invoke-GatewayNginxDocker @('exec',$edgeId,'sh','-c',
            'if test -f "$1"; then head -n 1 "$1"; fi','sh',$OutputPath)
        if ($statusLine -match '^HTTP/1[.]1 200 ') { return }
        if ($timer.Elapsed.TotalSeconds -gt 8) { throw 'The fixture stream did not send successful response headers.' }
        Start-Sleep -Milliseconds 200
    } while ($true)
}

function Assert-HostFixtureStream {
    param([Diagnostics.Process]$Process, [string]$OutputPath, [string]$ReceivedFile, [byte[]]$Expected)

    if (!$Process.WaitForExit(100000) -or $Process.ExitCode -ne 0) { throw 'The fixture response did not complete.' }
    [void](Invoke-GatewayNginxDocker @('cp',"${edgeId}:$OutputPath",$ReceivedFile))
    $response = [IO.File]::ReadAllBytes($ReceivedFile)
    $headersEnd = [Text.Encoding]::Latin1.GetString($response).IndexOf("`r`n`r`n", [StringComparison]::Ordinal)
    if ($headersEnd -lt 0) { throw 'The fixture stream response headers were incomplete.' }
    $received = [byte[]]$response[($headersEnd + 4)..($response.Length - 1)]
    $expectedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Expected))
    $actualHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($received))
    Assert-HostFixtureEqual $actualHash $expectedHash 'The fixture response completed intact'
    return $received.Length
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
    $gatewayTemplate = @'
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
    location = /.well-known/oauth-protected-resource@RESOURCE@ {
      return 200 '{"resource":"https://gateway.example.invalid@RESOURCE@","authorization_servers":["https://gateway.example.invalid"],"scopes_supported":@SCOPES@}';
    }
    location = /.well-known/openid-configuration@RESOURCE@ {
      return 200 '{"issuer":"https://gateway.example.invalid","jwks_uri":"https://gateway.example.invalid/.well-known/jwks.json","authorization_endpoint":"https://gateway.example.invalid/oauth/chat/authorize","token_endpoint":"https://gateway.example.invalid/oauth/chat/token","userinfo_endpoint":"https://gateway.example.invalid/userinfo","id_token_signing_alg_values_supported":["RS256"]}';
    }
    location = /.well-known/jwks.json {
      return 200 '{"keys":[{"kid":"fixture","kty":"RSA","use":"sig","alg":"RS256","n":"fixture-modulus","e":"AQAB"}]}';
    }
  }
}
'@
    $scopes = if ($Surface -ceq 'Automation') { '["governance:scheduled"]' } else { '[]' }
    [IO.File]::WriteAllText($gatewayFile, $gatewayTemplate.Replace('@RESOURCE@', $target.ResourcePath).Replace('@SCOPES@', $scopes))
    $edgeTemplate = @'
worker_processes 2;
events {}
http {
  access_log off;
  include /etc/nginx/@INCLUDE@;
  server {
    listen 8080;
    location = @RESOURCE@ {
      proxy_buffering off;
      proxy_next_upstream off;
      proxy_pass http://@UPSTREAM@/bootstrap-stream;
    }
  }
}
'@
    [IO.File]::WriteAllText($edgeFile, $edgeTemplate.Replace('@INCLUDE@', $managedInclude).
        Replace('@UPSTREAM@', $target.Upstream).Replace('@RESOURCE@', $target.ResourcePath))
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
    if ($Surface -ceq 'Automation') { $gateway.environment['ChatGptGateway__Surface'] = 'Automation' }
    $model = @{ services = @{
        $service = $gateway
        $otherService = @{ image=$image; networks=@{ data=@{} } }
        'dashboard' = @{ image=$image; networks=@{ data=@{} } }
    }; networks = @{ data = @{ external=$true; name=$dataNetwork } } }
    [IO.File]::WriteAllText($compose, (ConvertTo-Json -InputObject $model -Depth 20))
    [void](Invoke-GatewayNginxDocker @('compose','--project-name',$project,'-f',$compose,
        'up','--detach','--no-deps','--pull','never','--wait'))
    $primaryId = Get-HostFixtureId $service
    $otherGatewayId = Get-HostFixtureId $otherService
    $dashboardId = Get-HostFixtureId 'dashboard'
    if (@($primaryId, $otherGatewayId, $dashboardId | Where-Object { $_ -cnotmatch '^[0-9a-f]{64}$' }).Count) {
        throw 'Fixture baseline services are missing.'
    }
    [void](Invoke-GatewayNginxDocker @('network','connect','--ip',$addresses.Primary,$network,$primaryId))
    $edgeId = Invoke-GatewayNginxDocker @('create','--network',$network,'--ip',"$subnet.10",$image)
    $route = @{ Slot='Primary'; Address=$addresses.Primary; Generation=[Guid]::NewGuid().ToString('N') }
    $settings = @{
        Project=$project; NetworkName=$network; NetworkKey='ingress'; NetworkId=$networkId
        SecondaryAlias='secondary-gateway'; Addresses=$addresses
        Edge=@{ Surface=$Surface; ContainerId=$edgeId; StatePath=(Join-Path $rootPath 'fence.json')
            IncludePath="/etc/nginx/$managedInclude"; BootstrapGeneration=$route.Generation
            ProbePort=8081; BackendPort=8080; PublicMcpUrl="https://gateway.example.invalid$($target.ResourcePath)" }
    }
    [IO.File]::WriteAllText($includeFile, (Format-GatewayNginxInclude $settings.Edge $route))
    [void](Invoke-GatewayNginxDocker @('cp',$edgeFile,"${edgeId}:/etc/nginx/nginx.conf"))
    [void](Invoke-GatewayNginxDocker @('cp',$includeFile,"${edgeId}:/etc/nginx/$managedInclude"))
    [void](Invoke-GatewayNginxDocker @('start',$edgeId))

    $adapter = 'Invoke-HostFixtureCompose.ps1'
    $adapterTemplate = @'
param([string[]]$Command, [AllowNull()][string]$OverlayJson, [string]$Revision)
$ErrorActionPreference = 'Stop'
$settings = Get-Content -LiteralPath (Join-Path $PSScriptRoot '@MANIFEST@') -Raw | ConvertFrom-Json
$base = @('compose','--project-name',$settings.settings.Project,'-f',(Join-Path $PSScriptRoot 'compose.json'))
if ($OverlayJson) {
    $result = $OverlayJson | & docker @base -f - @Command 2>$null
} else {
    $result = & docker @base @Command 2>$null
}
if ($LASTEXITCODE -ne 0) { throw "Fixture Compose $($Command[0]) failed." }
return ($result -join "`n").Trim()
'@
    [IO.File]::WriteAllText((Join-Path $rootPath $adapter), $adapterTemplate.Replace('@MANIFEST@', $manifestName))
    $pinned = @{}
    foreach ($file in @('TargetDeployment.Transaction.ps1','TargetDeployment.GeneralGatewayNginx.ps1','TargetDeployment.GeneralGatewayHost.ps1')) {
        Copy-Item -LiteralPath (Join-Path $source $file) -Destination $rootPath
    }
    foreach ($file in @('TargetDeployment.Transaction.ps1','TargetDeployment.GeneralGatewayNginx.ps1','TargetDeployment.GeneralGatewayHost.ps1',$adapter)) {
        $pinned[$file] = (Get-FileHash -LiteralPath (Join-Path $rootPath $file)).Hash
    }
    $manifest = Join-Path $rootPath $manifestName
    [IO.File]::WriteAllText($manifest, (ConvertTo-Json -InputObject @{ composeAdapter=$adapter; settings=$settings; pinnedScripts=$pinned } -Depth 20))
    $controller = Join-Path $rootPath 'Invoke-GeneralGatewayCutover.ps1'
    $template = [IO.File]::ReadAllText((Join-Path $source 'Invoke-GeneralGatewayCutover.ps1'))
    [IO.File]::WriteAllText($controller, $template.Replace('CONFIG_SHA256_AT_ENROLLMENT', (Get-FileHash -LiteralPath $manifest).Hash))
    $revision = 'a' * 40
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try { $observed = & $controller -Surface $Surface -Operation Observe; break }
        catch { if ($timer.Elapsed.TotalSeconds -gt 8) { throw }; Start-Sleep -Milliseconds 200 }
    } while ($true)
    Assert-HostFixtureEqual $observed "Primary|$baselineId" 'Observe binds the route to the owned baseline image'
    $blockerId = Invoke-GatewayNginxDocker @('create','--network',$network,'--ip',$addresses.Secondary,$image)
    [void](Invoke-GatewayNginxDocker @('start',$blockerId))
    Assert-HostFixtureRejection {
        & $controller -Surface $Surface -Operation Stage -Slot Secondary -ImageId $candidateId -PeerImageId $baselineId -Revision $revision
    } 'unexpected endpoint'
    [void](Invoke-GatewayNginxDocker @('rm','-f',$blockerId))
    $blockerId = $null
    Assert-HostFixtureEqual (Get-HostFixtureId $secondaryService) '' 'Address conflict created no secondary'

    $bytes = [byte[]]::new(65536)
    [Random]::new(731).NextBytes($bytes)
    $streamFile = Join-Path $rootPath 'bootstrap-stream'
    [IO.File]::WriteAllBytes($streamFile, $bytes)
    [void](Invoke-GatewayNginxDocker @('cp',$streamFile,"${primaryId}:/usr/share/nginx/html/bootstrap-stream"))
    $bootstrapOutput = '/tmp/bootstrap-stream.http'
    $stream = Invoke-HostFixtureStream $bootstrapOutput
    Wait-HostFixtureStreamHeader $stream $bootstrapOutput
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
    & $controller -Surface $Surface -Operation Stage -Slot Secondary -ImageId $candidateId -PeerImageId $baselineId -Revision $revision
    $secondaryId = Get-HostFixtureId $secondaryService
    if ($secondaryId -cnotmatch '^[0-9a-f]{64}$') { throw 'The candidate slot was not staged.' }
    $retiringAfterStage = @(Get-GatewayNginxWorker $settings.Edge | Where-Object Kind -CEQ 'retiring')
    if (!($retiringAfterStage | Where-Object { $_.Identity -cin $retiring.Identity })) {
        throw 'The original bootstrap worker drained before the fresh Stage could be verified.'
    }
    Assert-HostFixtureRejection {
        & $controller -Surface $Surface -Operation Stage -Slot Secondary -ImageId $candidateId -PeerImageId $baselineId -Revision $revision
    } 'still has workers'
    Assert-HostFixtureEqual (Get-HostFixtureId $secondaryService) $secondaryId 'Deferral did not replace the existing Secondary'
    $bootstrapBytes = Assert-HostFixtureStream $stream $bootstrapOutput (Join-Path $rootPath 'received-bootstrap-stream') $bytes
    $stream.Dispose()
    $stream = $null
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
    Assert-HostFixtureEqual (& $controller -Surface $Surface -Operation Observe) "Primary|$baselineId" 'Stage kept Primary on ingress'
    $retained = @{ slot='Primary'; imageId=$baselineId; peerImageId=$candidateId; revision=$revision;
        sourceSha=('b' * 40); version='retained' }
    $candidate = @{ slot='Secondary'; imageId=$candidateId; peerImageId=$baselineId; revision=$revision;
        sourceSha=('c' * 40); version='candidate' }
    $older = @{ sourceSha=('d' * 40); version='older' }
    $priorRevision = 'e' * 40
    $knownGood = $retained.Clone()
    $knownGood.revision = $priorRevision
    Write-TargetDeploymentState $journal (Get-TargetDeploymentStateTemplate $priorRevision 'Applied' $knownGood $older)
    Write-TargetDeploymentState $recoveryPlan @{ retained=$retained; candidate=$candidate }
    $pwsh = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
    & $pwsh -NoProfile -NonInteractive -File $PSCommandPath -Root $rootPath -Surface $Surface -InterruptAfterSwitch
    Assert-HostFixtureEqual $LASTEXITCODE 27 'The release runner interrupted after switching ingress'
    $interrupted = Get-TargetDeploymentState $journal
    Assert-HostFixtureEqual $interrupted.pending.phase 'Applying' 'A switched release remains pending on disk'
    Assert-HostFixtureEqual $interrupted.lastProcessedTargetRevision $priorRevision 'The interrupted run did not finalize'
    Assert-HostFixtureEqual (& $controller -Surface $Surface -Operation Observe) "Secondary|$candidateId" 'The interrupted run switched live ingress'

    [Random]::new(732).NextBytes($bytes)
    [IO.File]::WriteAllBytes($streamFile, $bytes)
    [void](Invoke-GatewayNginxDocker @('cp',$streamFile,"${secondaryId}:/usr/share/nginx/html/bootstrap-stream"))
    $recoveryOutput = '/tmp/recovery-stream.http'
    $stream = Invoke-HostFixtureStream $recoveryOutput
    Wait-HostFixtureStreamHeader $stream $recoveryOutput
    $secondaryWorkers = @(Get-GatewayNginxWorker $settings.Edge | Where-Object Kind -CEQ 'worker' | ForEach-Object Identity)

    $callbacks = @{
        StatePath = $journal
        GetCandidate = { @{ targetRevision=$candidate.revision; sourceSha=$candidate.sourceSha; version=$candidate.version } }
        Build = { throw 'Recovery must not build a new release.' }
        Capture = { throw 'Recovery must not capture a new baseline.' }
        ValidateRecovery = {
            param($pending)
            Assert-HostFixtureEqual $pending.targetRevision $revision 'Recovery consumes the interrupted target'
            Assert-HostFixtureEqual $pending.previous.imageId $baselineId 'Recovery retained image'
            Assert-HostFixtureEqual $pending.candidate.imageId $candidateId 'Recovery candidate image'
            Assert-HostFixtureEqual (& $controller -Surface $Surface -Operation Observe) "Secondary|$candidateId" 'Recovery observes the interrupted route'
        }
        Apply = {
            param($release)
            & $controller -Surface $Surface -Operation Restore -Slot $release.slot -ImageId $release.imageId `
                -PeerImageId $release.peerImageId -Revision $release.revision
        }
        Verify = { param($release) & $controller -Surface $Surface -Operation Verify -Slot $release.slot -ImageId $release.imageId }
    }
    $recovered = Invoke-TargetDeploymentTransaction @callbacks
    Assert-HostFixtureEqual $recovered.Status 'Recovered' 'Restart completed the interrupted transaction'
    Assert-HostFixtureEqual $recovered.Stage 'Recovery' 'Restart used the recovery path'
    $settled = Get-TargetDeploymentState $journal
    Assert-HostFixtureEqual $settled.pending $null 'Recovery clears the pending release'
    Assert-HostFixtureEqual $settled.lastOutcome 'Recovered' 'Recovery outcome is recorded'
    Assert-HostFixtureEqual $settled.lastProcessedTargetRevision $revision 'Recovery consumes the interrupted target'
    Assert-HostFixtureEqual $settled.lastGood.imageId $baselineId 'The retained image remains last good'
    Assert-HostFixtureEqual $settled.lastGood.slot 'Primary' 'The retained route remains last good'
    Assert-HostFixtureEqual $settled.previousGood.sourceSha $older.sourceSha 'Recovery preserves the older settled release'
    Assert-HostFixtureEqual (& $controller -Surface $Surface -Operation Observe) "Primary|$baselineId" 'Recovery restored the live route'
    Assert-HostFixtureEqual (Get-HostFixtureId $service) $primaryId 'Recovery reused the retained container'
    Assert-HostFixtureEqual (Get-HostFixtureId $secondaryService) $secondaryId 'Recovery retained the inactive container'
    Assert-HostFixtureEqual (Get-HostFixtureId $otherService) $otherGatewayId 'Recovery preserved the other Gateway'
    Assert-HostFixtureEqual (Get-HostFixtureId 'dashboard') $dashboardId 'Recovery preserved the ordinary service'
    Assert-HostFixtureEqual (Invoke-TargetDeploymentTransaction @callbacks).Status 'NoChange' 'A settled recovery does not replay the target'
    $retiringSecondary = @(Get-GatewayNginxWorker $settings.Edge |
        Where-Object { $_.Kind -ceq 'retiring' -and $_.Identity -cin $secondaryWorkers })
    if ($stream.HasExited -or !$retiringSecondary.Count) { throw 'Recovery did not overlap a retiring Secondary worker and its stream.' }
    $recoveryBytes = Assert-HostFixtureStream $stream $recoveryOutput (Join-Path $rootPath 'received-recovery-stream') $bytes

    if ($Surface -ceq 'Automation') {
        [IO.File]::AppendAllText($manifest, "`n")
        Assert-HostFixtureRejection { & $controller -Surface $Surface -Operation Observe } 'enrollment pin'
        $passed = $true
        return
    }

    $rehearsalJournal = Join-Path $rootPath 'rehearsal-transaction.json'
    $controllerSha = (Get-FileHash -LiteralPath $controller).Hash
    $rehearsalOriginal = [ordered]@{
        revision = $revision; sourceSha = $retained.sourceSha; version = $retained.version
        generalGateway = @{ slot = 'Primary'; imageId = $baselineId; peerImageId = $candidateId; controllerSha = $controllerSha }
    }
    $rehearsalRetained = [ordered]@{
        revision = $revision; sourceSha = $candidate.sourceSha; version = $candidate.version
        generalGateway = @{ slot = 'Secondary'; imageId = $candidateId; peerImageId = $baselineId; controllerSha = $controllerSha }
    }
    Write-TargetDeploymentState $rehearsalJournal (Get-TargetDeploymentStateTemplate $revision 'Applied' $rehearsalOriginal $rehearsalRetained)
    $originalJournal = Get-Content -LiteralPath $rehearsalJournal -Raw
    $originalRoute = Get-GatewayNginxRoute $settings.Edge
    $routeGenerations = [Collections.Generic.List[string]]::new()
    $rehearsalCallbacks = @{
        StatePath = $rehearsalJournal
        GatewayRehearsal = @{ id = [guid]::NewGuid().ToString('D'); activeImage = $baselineId; retainedImage = $candidateId }
        GetCandidate = { throw 'A rehearsal must not read the next release.' }
        Build = { throw 'A rehearsal must not build images.' }
        Capture = { throw 'A rehearsal must not capture a new release.' }
        Apply = { throw 'A rehearsal must not apply a full release.' }
        ValidateGatewayRehearsal = {
            param($original, $target)
            Assert-HostFixtureEqual (Get-FileHash -LiteralPath $controller).Hash $controllerSha 'The controller pin is unchanged'
            Assert-HostFixtureEqual $original.generalGateway.imageId $baselineId 'The rehearsal uses the original image'
            Assert-HostFixtureEqual $target.generalGateway.imageId $candidateId 'The rehearsal uses the retained image'
        }
        RehearseGateway = {
            param($desired, $peer, [bool]$restoringOriginal)
            $operation = if ($restoringOriginal) { 'Restore' } else { 'Switch' }
            $arguments = @{
                Operation = $operation; Slot = $desired.generalGateway.slot; ImageId = $desired.generalGateway.imageId
                PeerImageId = $peer.generalGateway.imageId; Revision = $desired.revision
            }
            & $controller -Surface $Surface @arguments
            & $controller -Surface $Surface -Operation Verify -Slot $arguments.Slot -ImageId $arguments.ImageId
            $route = Get-GatewayNginxRoute $settings.Edge
            Assert-HostFixtureEqual $route.Slot $arguments.Slot 'Real ingress matches the selected rehearsal slot'
            $routeGenerations.Add($route.Generation)
        }
        Verify = {
            param($release)
            & $controller -Surface $Surface -Operation Verify -Slot $release.generalGateway.slot -ImageId $release.generalGateway.imageId
            Assert-HostFixtureEqual (Get-HostFixtureId $service) $primaryId 'Rehearsal preserves Primary'
            Assert-HostFixtureEqual (Get-HostFixtureId $secondaryService) $secondaryId 'Rehearsal preserves Secondary'
            Assert-HostFixtureEqual (Get-HostFixtureId $otherService) $otherGatewayId 'Rehearsal preserves the other Gateway'
            Assert-HostFixtureEqual (Get-HostFixtureId 'dashboard') $dashboardId 'Rehearsal preserves the ordinary service'
        }
    }
    $rehearsed = Invoke-TargetDeploymentTransaction @rehearsalCallbacks
    Assert-HostFixtureEqual $rehearsed.Status 'Rehearsed' 'The completed deployment rehearses a round trip'
    Assert-HostFixtureEqual $rehearsed.TargetRevision $revision 'Rehearsal refers to the original deployment'
    Assert-HostFixtureEqual $routeGenerations.Count 2 'Both real ingress transitions were executed'
    if (@($originalRoute.Generation, $routeGenerations[0], $routeGenerations[1] | Sort-Object -Unique).Count -ne 3) {
        throw 'Both rehearsal transitions must load distinct ingress generations.'
    }
    Assert-HostFixtureEqual (Get-Content -LiteralPath $rehearsalJournal -Raw) $originalJournal 'Rehearsal preserves the settled deployment journal'
    Assert-HostFixtureEqual (Invoke-TargetDeploymentTransaction @rehearsalCallbacks).Status 'Rehearsed' 'The completed rehearsal request is replayable'
    Assert-HostFixtureEqual $routeGenerations.Count 2 'Replay does not execute another transition'
    $rehearsalRouteAfterReplay = Get-GatewayNginxRoute $settings.Edge
    Assert-HostFixtureEqual $rehearsalRouteAfterReplay.Slot 'Primary' 'Replay leaves the original route selected'
    Assert-HostFixtureEqual $rehearsalRouteAfterReplay.Generation $routeGenerations[1] 'Replay keeps the restored ingress generation'

    [IO.File]::AppendAllText($manifest, "`n")
    Assert-HostFixtureRejection { & $controller -Surface $Surface -Operation Observe } 'enrollment pin'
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
        $proof = [ordered]@{ passed=$true; surface=$Surface; network=$network; dataNetwork=$dataNetwork; addressConflictRejected=$true;
            stagedWhilePrimaryDrained=$true; existingSecondaryDeferred=$true; drainedResponseBytes=$bootstrapBytes;
            distinctPrivateAliases=$true; retainedContainerPreserved=$true; otherGatewayPreserved=$true; manifestTamperingRejected=$true;
            interruptedSwitchRecovered=$true; settlementIdempotent=$true; ordinaryServicePreserved=$true; recoveryResponseBytes=$recoveryBytes }
        if ($Surface -ceq 'General') {
            $proof['automationPreserved'] = $true
            $proof['settledRehearsal'] = $rehearsed.Status
            $proof['rehearsalTransitions'] = $routeGenerations.Count
            $proof['rehearsalReplayGenerationUnchanged'] = $true
        }
        $json = ConvertTo-Json -InputObject $proof -Compress
        if ($EvidencePath) { [IO.File]::WriteAllText($EvidencePath, $json) }
        $json
    }
}
