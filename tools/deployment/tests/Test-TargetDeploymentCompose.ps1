#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$Root,
    [string]$Branch = 'targets/example',
    [string]$FixtureImage = 'redis:7.4-alpine',
    [switch]$ExerciseGeneralGateway,
    [string]$EvidencePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$runnerSource = Split-Path -Parent $PSScriptRoot
$rootFull = [IO.Path]::GetFullPath($Root)
$parent = (Resolve-Path -LiteralPath (Split-Path -Parent $rootFull)).Path
if (Test-Path -LiteralPath $rootFull) { throw 'Fixture work directory already exists.' }
if ($Branch -cnotmatch '^targets/[a-z0-9][a-z0-9-]+$' -or
    $FixtureImage -cnotmatch '^[a-zA-Z0-9._/:@-]+$') { throw 'Invalid fixture branch or image.' }

function Invoke-FixtureNative {
    param([string]$Executable, [string[]]$Arguments)
    $output = & $Executable @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Fixture $Executable failed with exit $LASTEXITCODE." }
    return ($output -join [Environment]::NewLine).Trim()
}

function Invoke-FixtureGit {
    param([string]$Directory, [string[]]$Arguments)
    Invoke-FixtureNative git (@('-C', $Directory, '-c', 'user.name=Target Deployment Fixture',
        '-c', 'user.email=fixture@example.invalid') + $Arguments)
}

function Assert-FixtureEqual {
    param($Actual, $Expected, [string]$Check)
    if ($Actual -cne $Expected) { throw "$Check expected $Expected but received $Actual." }
}

$source = Join-Path $rootFull 'source'
$target = Join-Path $rootFull 'target'
$remote = Join-Path $rootFull 'origin.git'
$state = Join-Path $rootFull 'state'
$project = 'ctx-target-test-' + [guid]::NewGuid().ToString('N').Substring(0, 10)
$compose = Join-Path $rootFull 'compose.yml'
$config = Join-Path $rootFull 'runner.json'
$runner = Join-Path $rootFull 'Invoke-TargetDeployment.ps1'
$preparationLog = Join-Path $rootFull 'rollback-preparations.jsonl'
$gatewayState = Join-Path $rootFull 'general-gateway.json'
$gatewayLog = Join-Path $rootFull 'general-gateway.jsonl'
[void][IO.Directory]::CreateDirectory($rootFull)

function Get-FixtureLiveImage {
    $container = Invoke-FixtureNative docker @('compose', '-p', $project, '-f', $compose, 'ps', '--quiet', 'canary')
    Invoke-FixtureNative docker @('inspect', '--format', '{{.Image}}|{{.State.Health.Status}}', $container)
}

function Push-FixtureSource {
    param([string]$Mode)
    [IO.File]::WriteAllText((Join-Path $source 'mode'), $Mode + [char]10)
    $command = if ($Mode -eq 'failure') { 'ENTRYPOINT ["/missing-fixture-entrypoint"]' } else { 'CMD ["sh", "-c", "while :; do sleep 1; done"]' }
    $dockerfile = @("FROM $FixtureImage", 'ARG APP_VERSION', 'COPY mode /fixture-mode')
    if ($Mode -eq 'timeout') { $dockerfile += 'RUN touch /fixture-never-ready' }
    $dockerfile += $command
    $dockerfile | Set-Content -LiteralPath (Join-Path $source 'Dockerfile')
    [void](Invoke-FixtureGit $source @('add', '--', 'Dockerfile', 'mode'))
    [void](Invoke-FixtureGit $source @('commit', '-m', $Mode))
    [void](Invoke-FixtureGit $source @('push', $remote, 'HEAD:refs/heads/main'))
    return Invoke-FixtureGit $source @('rev-parse', 'HEAD')
}

function Push-FixtureTarget {
    param([string]$SourceSha, [string]$Version)
    @{ target = $Branch; sourceSha = $SourceSha; version = $Version; rollbackContract = 'fixture-v1' } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $target 'promotion.json')
    [void](Invoke-FixtureGit $target @('add', '--', 'promotion.json'))
    [void](Invoke-FixtureGit $target @('commit', '-m', "Promote $Version"))
    [void](Invoke-FixtureGit $target @('push', $remote, "HEAD:refs/heads/$Branch"))
    return Invoke-FixtureGit $target @('rev-parse', 'HEAD')
}

try {
    foreach ($file in @('Invoke-TargetDeployment.ps1', 'TargetDeployment.Transaction.ps1')) {
        Copy-Item -LiteralPath (Join-Path $runnerSource $file) -Destination $rootFull
    }
    @'
param(
    [Parameter(Mandatory)][string]$RetainedSourceSha,
    [Parameter(Mandatory)][string]$CandidateSourceSha,
    [Parameter(Mandatory)][string]$TargetRevision
)
$ErrorActionPreference = 'Stop'
@{retained=$RetainedSourceSha; candidate=$CandidateSourceSha; target=$TargetRevision} |
    ConvertTo-Json -Compress |
    Add-Content -LiteralPath (Join-Path $PSScriptRoot 'rollback-preparations.jsonl')
'@ | Set-Content -LiteralPath (Join-Path $rootFull 'PrepareRollback.ps1')
    [void](Invoke-FixtureNative docker @('image', 'inspect', '--format', '{{.Id}}', $FixtureImage))
    [void](Invoke-FixtureNative git @('init', '--bare', $remote))
    [void](Invoke-FixtureNative git @('init', '--initial-branch=main', $source))
    [void](Invoke-FixtureNative git @('init', "--initial-branch=$Branch", $target))
    $approved = Push-FixtureSource 'healthy'
    $composeDefinition = @"
services:
  canary:
    image: $FixtureImage
    stop_grace_period: 1s
    healthcheck:
      test: ["CMD-SHELL", "test ! -e /fixture-never-ready"]
      interval: 1s
      timeout: 1s
      retries: 60
"@
    $runnerConfig = @{
        repository = $remote; targetBranch = $Branch; stateDirectory = $state; schemaBaselineSha = $approved;
        rollbackContract = 'fixture-v1'; buildSeconds = 120; applySeconds = 20; rollbackSeconds = 50;
        beforeRollbackScript = 'PrepareRollback.ps1';
        groups = @(@{ project = $project; directory = $rootFull; files = @($compose);
            services = @(@{ name = 'canary'; dockerfile = 'Dockerfile' }) })
    }
    if ($ExerciseGeneralGateway) {
        $composeDefinition += "`n" + @"
  chatgpt-gateway:
    image: $FixtureImage
    healthcheck:
      test: ["CMD", "redis-cli", "ping"]
      interval: 1s
      timeout: 1s
      retries: 20
"@
        $runnerConfig.groups[0].services += @{ name = 'chatgpt-gateway'; dockerfile = 'Dockerfile' }
        $cutover = Join-Path $rootFull 'GeneralGatewayFixture.ps1'
        @'
param($Operation, $Slot, $ImageId, $PeerImageId, $Revision)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$path = Join-Path $PSScriptRoot 'general-gateway.json'
$gateway = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
$journalSlot = $null
if ($Operation -cin @('Stage', 'Switch', 'Restore')) {
    $journal = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'state/transaction.json') -Raw | ConvertFrom-Json -AsHashtable
    $side = if ($Operation -ceq 'Restore') { 'previous' } else { 'candidate' }
    $record = $journal.pending[$side]
    $phase = if ($Operation -ceq 'Stage') { 'Staging' } else { 'Applying' }
    if ($journal.pending.phase -cne $phase -or $record.revision -cne $Revision -or $record.generalGateway.slot -cne $Slot -or
        $record.generalGateway.imageId -cne $ImageId -or $record.generalGateway.peerImageId -cne $PeerImageId) {
        throw 'The exact slot and image must be durable before a mutation.'
    }
    $journalSlot = $record.generalGateway.slot
}
@{operation=$Operation; slot=$Slot; journalSlot=$journalSlot} |
    ConvertTo-Json -Compress | Add-Content -LiteralPath (Join-Path $PSScriptRoot 'general-gateway.jsonl')
switch -CaseSensitive ($Operation) {
    'Observe' { "$($gateway.slot)|$($gateway.imageId)" }
    'Verify' {
        if ($gateway.slot -cne $Slot -or $gateway.imageId -cne $ImageId) { throw 'Live Gateway drift.' }
    }
    'Stage' {
        if ($gateway.slot -ceq $Slot -or $gateway.imageId -cne $PeerImageId) { throw 'Active slot must be retained.' }
        if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'defer-stage')) { throw 'The old worker is still draining.' }
    }
    'Switch' {
        if ($gateway.slot -ceq $Slot -or $gateway.imageId -cne $PeerImageId) { throw 'Active slot changed.' }
        if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'drift-switch')) {
            @{slot=$Slot; imageId=('sha256:' + ('f' * 64))} | ConvertTo-Json -Compress | Set-Content -LiteralPath $path
            throw 'Unknown active image.'
        }
        @{slot=$Slot; imageId=$ImageId} | ConvertTo-Json -Compress | Set-Content -LiteralPath $path
        if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'fail-switch')) { throw 'Live route verification failed.' }
    }
    'Restore' {
        if ($gateway.slot -ceq $Slot) {
            if ($gateway.imageId -cne $ImageId) { throw 'Retained slot identity changed.' }
        } elseif ($gateway.imageId -cne $PeerImageId) {
            throw 'Unknown active slot.'
        }
        @{slot=$Slot; imageId=$ImageId} | ConvertTo-Json -Compress | Set-Content -LiteralPath $path
    }
    default { throw 'Unexpected cutover operation.' }
}
'@ | Set-Content -LiteralPath $cutover
        $runnerConfig.generalGatewayCutover = @{
            project = $project; script = (Split-Path -Leaf $cutover); sha256 = (Get-FileHash -LiteralPath $cutover).Hash
        }
    }
    $composeDefinition | Set-Content -LiteralPath $compose
    $runnerConfig | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $config
    [void](Invoke-FixtureNative docker @('compose', '-p', $project, '-f', $compose, 'up', '--detach',
        '--pull', 'never', '--wait', '--wait-timeout', '25'))
    $bootstrap = Get-FixtureLiveImage
    if ($ExerciseGeneralGateway) {
        $gatewayContainer = Invoke-FixtureNative docker @('compose', '-p', $project, '-f', $compose, 'ps', '--quiet', 'chatgpt-gateway')
        $gatewayImage = Invoke-FixtureNative docker @('inspect', '--format', '{{.Image}}', $gatewayContainer)
        @{ slot = 'Primary'; imageId = $gatewayImage } | ConvertTo-Json | Set-Content -LiteralPath $gatewayState
    }

    $goodRevision = Push-FixtureTarget $approved '1.0.0'
    if ($ExerciseGeneralGateway) {
        $deferMarker = Join-Path $rootFull 'defer-stage'
        [IO.File]::WriteAllText($deferMarker, '')
        $deferred = & $runner -ConfigPath $config
        Assert-FixtureEqual $deferred.Status 'Busy' 'A draining slot defers the entire release'
        Assert-FixtureEqual $deferred.Stage 'Stage' 'Drain deferral occurs before ordinary apply'
        Assert-FixtureEqual (Get-FixtureLiveImage) $bootstrap 'Drain deferral leaves ordinary services unchanged'
        Assert-FixtureEqual (Test-Path -LiteralPath $preparationLog) $false 'Drain deferral does not run rollback preparation'
        Remove-Item -LiteralPath $deferMarker
    }
    $good = & $runner -ConfigPath $config
    Assert-FixtureEqual $good.Status 'Applied' "Healthy push stage $($good.Stage)"
    Assert-FixtureEqual $good.TargetRevision $goodRevision 'Healthy target revision'
    Assert-FixtureEqual (Test-Path -LiteralPath $preparationLog) $false 'Healthy deploy did not invoke rollback preparation'
    $goodImage = Get-FixtureLiveImage
    if ($goodImage -eq $bootstrap) { throw 'The healthy push did not replace the image.' }

    $failedSource = Push-FixtureSource 'failure'
    $failureRevision = Push-FixtureTarget $failedSource '1.0.1'
    $failure = & $runner -ConfigPath $config
    Assert-FixtureEqual $failure.Status 'RolledBack' "Apply error stage $($failure.Stage)"
    Assert-FixtureEqual $failure.FailureKind 'Error' 'Apply error classification'
    Assert-FixtureEqual $failure.TargetRevision $failureRevision 'Failed target revision'
    Assert-FixtureEqual (Get-FixtureLiveImage) $goodImage 'Apply error recovery image'

    $timeoutSource = Push-FixtureSource 'timeout'
    $timeoutRevision = Push-FixtureTarget $timeoutSource '1.0.2'
    $timeout = & $runner -ConfigPath $config
    Assert-FixtureEqual $timeout.Status 'RolledBack' "Apply timeout stage $($timeout.Stage)"
    Assert-FixtureEqual $timeout.FailureKind 'Timeout' 'Apply timeout classification'
    Assert-FixtureEqual $timeout.TargetRevision $timeoutRevision 'Timed-out target revision'
    Assert-FixtureEqual (Get-FixtureLiveImage) $goodImage 'Timeout recovery image'
    $preparations = @(Get-Content -LiteralPath $preparationLog | ForEach-Object { ConvertFrom-Json -InputObject $_ })
    Assert-FixtureEqual $preparations.Count 2 'Preparation invoked once per rollback'
    Assert-FixtureEqual ($preparations.retained -join ',') "$approved,$approved" 'Preparation retained source identities'
    Assert-FixtureEqual ($preparations.candidate -join ',') "$failedSource,$timeoutSource" 'Preparation candidate identities'
    Assert-FixtureEqual ($preparations.target -join ',') "$failureRevision,$timeoutRevision" 'Preparation target revision identities'

    $lastSource = $timeoutSource
    $switchFailure = $null
    $mutations = @()
    if ($ExerciseGeneralGateway) {
        $lastSource = Push-FixtureSource 'switch-failure'
        $switchRevision = Push-FixtureTarget $lastSource '1.0.3'
        [IO.File]::WriteAllText((Join-Path $rootFull 'fail-switch'), '')
        $switchFailure = & $runner -ConfigPath $config
        Assert-FixtureEqual $switchFailure.Status 'RolledBack' 'A failed ingress proof restores the prior slot'
        Assert-FixtureEqual $switchFailure.Stage 'Apply' 'Ingress failure happens after candidate activation'
        Assert-FixtureEqual $switchFailure.TargetRevision $switchRevision 'Failed switch target revision'
        Assert-FixtureEqual (Get-FixtureLiveImage) $goodImage 'Failed switch restores ordinary services'
        $originalGateway = Invoke-FixtureNative docker @('compose', '-p', $project, '-f', $compose, 'ps', '--quiet', 'chatgpt-gateway')
        Assert-FixtureEqual $originalGateway $gatewayContainer 'Ordinary Compose did not replace the retained General Gateway'
        $route = Get-Content -LiteralPath $gatewayState -Raw | ConvertFrom-Json
        Assert-FixtureEqual $route.slot 'Secondary' 'Failures retained the first verified public slot'
        $log = @(Get-Content -LiteralPath $gatewayLog | ForEach-Object { ConvertFrom-Json -InputObject $_ })
        $mutations = @($log | Where-Object journalSlot | ForEach-Object { "$($_.operation)/$($_.journalSlot)" })
        $expected = @('Stage/Secondary', 'Stage/Secondary', 'Switch/Secondary', 'Stage/Primary', 'Restore/Secondary',
            'Stage/Primary', 'Restore/Secondary', 'Stage/Primary', 'Switch/Primary', 'Restore/Secondary')
        Assert-FixtureEqual ($mutations -join ',') ($expected -join ',') 'Runner slot journal and apply order'
        $preparations = @(Get-Content -LiteralPath $preparationLog | ForEach-Object { ConvertFrom-Json -InputObject $_ })
        Assert-FixtureEqual $preparations.Count 3 'Ingress rollback preparation ran exactly once'
    }

    $overlays = @(Get-ChildItem -LiteralPath $state -Filter 'images-*.json' -File)
    Assert-FixtureEqual $overlays.Count 1 'Only the active generated overlay is retained'
    $container = Invoke-FixtureNative docker @('compose', '-p', $project, '-f', $compose, 'ps', '--quiet', 'canary')
    $liveFiles = Invoke-FixtureNative docker @('inspect', '--format', '{{index .Config.Labels "com.docker.compose.project.config_files"}}', $container)
    if (!$liveFiles.Contains($overlays[0].Name, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The retained overlay is not the one used by the running container.'
    }

    [void](Invoke-FixtureGit $remote @('update-ref', '-d', 'refs/heads/main', $lastSource))
    $same = & $runner -ConfigPath $config
    Assert-FixtureEqual $same.Status 'NoChange' 'Processed revision replay without authority lookup'
    $drift = $null
    if ($ExerciseGeneralGateway) {
        $driftSource = Push-FixtureSource 'drift-during-switch'
        $driftRevision = Push-FixtureTarget $driftSource '1.0.4'
        [IO.File]::WriteAllText((Join-Path $rootFull 'drift-switch'), '')
        $drift = & $runner -ConfigPath $config
        Assert-FixtureEqual $drift.Status 'RollbackFailed' 'Unknown route identity latches recovery'
        Assert-FixtureEqual $drift.Stage 'RollbackAdmission' 'Drift rejects before rollback preparation'
        Assert-FixtureEqual $drift.TargetRevision $driftRevision 'Drift target revision'
        Assert-FixtureEqual @(Get-Content -LiteralPath $preparationLog).Count $preparations.Count 'Drift invokes no rollback preparation'
        $lastGatewayOperation = Get-Content -LiteralPath $gatewayLog -Tail 1 | ConvertFrom-Json
        Assert-FixtureEqual $lastGatewayOperation.operation 'Observe' 'Drift invokes no rollback route mutation'
    }
    $evidence = [ordered]@{
        branch = $Branch; isolatedCompose = $project;
        applied = $good; failedAndRolledBack = $failure; timedOutAndRolledBack = $timeout;
        failedSwitchAndRolledBack = $switchFailure; unknownIngressLatched = $drift; gatewayOperations = $mutations;
        replay = $same.Status; recoveredImageAndHealth = $goodImage; rollbackPreparations = $preparations
    }
    if ($EvidencePath) { $evidence | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $EvidencePath }
    $evidence | ConvertTo-Json -Depth 8
}
finally {
    if (Test-Path -LiteralPath $compose) {
        [void](Invoke-FixtureNative docker @('compose', '-p', $project, '-f', $compose, 'down'))
    }
    $tags = Invoke-FixtureNative docker @('image', 'ls', '--format', '{{.Repository}}:{{.Tag}}',
        "localhost/contexthub-target-$project")
    foreach ($tag in ($tags -split '\r?\n')) {
        if ($tag -match ('^localhost/contexthub-target-' + [regex]::Escape($project) + ':[0-9a-f-]+$')) {
            [void](Invoke-FixtureNative docker @('image', 'rm', $tag))
        }
    }

    $resolved = (Resolve-Path -LiteralPath $rootFull).Path
    if ([IO.Path]::GetDirectoryName($resolved) -ne $parent -or
        (Get-Item -LiteralPath $resolved).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw 'Fixture work directory could not be safely removed.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
