#Requires -Version 7.4
[CmdletBinding()]
param([string]$CrashStatePath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../TargetDeployment.Transaction.ps1')

$revision = 'a' * 40
$activeImage = 'sha256:' + ('1' * 64)
$retainedImage = 'sha256:' + ('2' * 64)
$controllerPin = 'E' * 64

function Assert-GatewayRehearsalEqual {
    param([AllowNull()][object]$Actual, [AllowNull()][object]$Expected, [string]$Case)
    if ($Actual -cne $Expected) { throw "$Case expected [$Expected], received [$Actual]" }
}

function Get-GatewayRehearsalRequest {
    param([string]$ActivePin = $activeImage, [string]$RetainedPin = $retainedImage)
    @{
        id = [guid]::NewGuid().ToString('D')
        activeImage = $ActivePin
        retainedImage = $RetainedPin
    }
}

function Get-GatewayRehearsalFixture {
    param([string]$StatePath)

    $expectedActiveImage = $activeImage
    $expectedRetainedImage = $retainedImage
    $fixture = @{
        StatePath = $StatePath
        RoutePath = "$StatePath.route"
        EventPath = "$StatePath.events"
        Attempt = 'Normal'
        BlockRestore = $false
    }
    $callbacks = @{
        StatePath = $StatePath
        GetCandidate = { throw 'Gateway rehearsal attempted to read a new promotion.' }
        Build = { throw 'Gateway rehearsal attempted to build an image.' }
        Capture = { throw 'Gateway rehearsal attempted to capture a full deployment baseline.' }
        Apply = { throw 'Gateway rehearsal attempted to apply ordinary services.' }
        Verify = {
            param($release)
            $slot = $release.generalGateway.slot
            $image = $release.generalGateway.imageId
            $route = [IO.File]::ReadAllText($fixture.RoutePath)
            if ($slot -cne 'Secondary' -or $route -cne "$slot|$image") {
                throw 'Full release verification did not run on the original route.'
            }
            [IO.File]::AppendAllText($fixture.EventPath, "Verify|$slot" + [Environment]::NewLine)
        }.GetNewClosure()
        ValidateGatewayRehearsal = {
            param($active, $retained)
            if ($active.generalGateway.imageId -cne $expectedActiveImage -or
                $retained.generalGateway.imageId -cne $expectedRetainedImage -or
                $active.generalGateway.slot -cne 'Secondary' -or $retained.generalGateway.slot -cne 'Primary' -or
                $active.revision -cne $retained.revision) {
                throw 'The settled gateway release pair changed.'
            }
        }.GetNewClosure()
        RehearseGateway = {
            param($desired, $peer, [bool]$restoringOriginal)
            $pending = (Get-Content -LiteralPath $fixture.StatePath -Raw |
                ConvertFrom-Json -AsHashtable -ErrorAction Stop).pending
            if ($pending.phase -cne 'GatewayRehearsal') {
                throw 'A route change started without a durable rehearsal record.'
            }

            $slot = $desired.generalGateway.slot
            $image = $desired.generalGateway.imageId
            if ($restoringOriginal) {
                if ($slot -cne 'Secondary' -or $image -cne $expectedActiveImage -or
                    $peer.generalGateway.imageId -cne $expectedRetainedImage) { throw 'Wrong restoration direction.' }
                [IO.File]::AppendAllText($fixture.EventPath, "Restore|$slot" + [Environment]::NewLine)
                if ($fixture.BlockRestore) { throw 'Original route restoration failed.' }
            }
            else {
                if ($slot -cne 'Primary' -or $image -cne $expectedRetainedImage -or
                    $peer.generalGateway.imageId -cne $expectedActiveImage) { throw 'Wrong rehearsal direction.' }
                [IO.File]::AppendAllText($fixture.EventPath, "Switch|$slot" + [Environment]::NewLine)
            }
            [IO.File]::WriteAllText($fixture.RoutePath, "$slot|$image")
            if (!$restoringOriginal -and $fixture.Attempt -ceq 'Crash') { [Environment]::Exit(27) }
            if (!$restoringOriginal -and $fixture.Attempt -ceq 'SwitchFailure') {
                throw 'Retained route verification failed after switching.'
            }
        }.GetNewClosure()
    }
    [pscustomobject]@{ Fixture = $fixture; Callbacks = $callbacks }
}

function Initialize-GatewayRehearsalFixture {
    param($Test)
    $lastGood = [ordered]@{
        revision = $revision
        version = '1.1.234'
        sourceSha = 'b' * 40
        generalGateway = [ordered]@{
            slot = 'Secondary'
            imageId = $activeImage
            peerImageId = $retainedImage
            controllerSha = $controllerPin
        }
    }
    $previousGood = [ordered]@{
        revision = $revision
        version = '1.1.233'
        sourceSha = 'c' * 40
        generalGateway = [ordered]@{
            slot = 'Primary'
            imageId = $retainedImage
            peerImageId = $activeImage
            controllerSha = $controllerPin
        }
    }
    $state = Get-TargetDeploymentStateTemplate $revision 'Applied' $lastGood $previousGood
    Write-TargetDeploymentState -Path $Test.Fixture.StatePath -State $state
    [IO.File]::WriteAllText($Test.Fixture.RoutePath, "Secondary|$activeImage")
    [IO.File]::WriteAllText($Test.Fixture.EventPath, '')
    Get-TargetDeploymentState $Test.Fixture.StatePath
}

function Assert-GatewayRehearsalSettlement {
    param($Test, [Collections.IDictionary]$Before)
    $state = Get-TargetDeploymentState $Test.Fixture.StatePath
    Assert-GatewayRehearsalEqual $state.pending $null 'Settlement clears the pending record'
    foreach ($key in 'lastProcessedTargetRevision', 'lastOutcome', 'lastGood', 'previousGood') {
        $actual = ConvertTo-Json -InputObject $state[$key] -Depth 24 -Compress
        $expected = ConvertTo-Json -InputObject $Before[$key] -Depth 24 -Compress
        Assert-GatewayRehearsalEqual $actual $expected "Original release field $key is preserved"
    }
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($Test.Fixture.RoutePath)) "Secondary|$activeImage" 'Original route restored'
}

if ($CrashStatePath) {
    $child = Get-GatewayRehearsalFixture $CrashStatePath
    $child.Fixture.Attempt = 'Crash'
    $argsForChild = $child.Callbacks
    Invoke-TargetDeploymentTransaction @argsForChild -GatewayRehearsal (Get-GatewayRehearsalRequest) | Out-Null
    throw 'Process did not exit after the first route switch.'
}

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
$fixtureParent = Join-Path $repoRoot '.agent/local/gateway-rehearsal-transaction-tests'
$fixtureRoot = [IO.Path]::GetFullPath((Join-Path $fixtureParent ([guid]::NewGuid().ToString('N'))))
$null = New-Item -ItemType Directory -Path $fixtureRoot
try {
    $success = Get-GatewayRehearsalFixture (Join-Path $fixtureRoot 'success.json')
    $before = Initialize-GatewayRehearsalFixture $success
    $callbacks = $success.Callbacks
    $request = Get-GatewayRehearsalRequest
    $result = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal $request
    Assert-GatewayRehearsalEqual $result.Status 'Rehearsed' 'Complete rehearsal succeeds'
    $observedOrder = [IO.File]::ReadAllLines($success.Fixture.EventPath) -join ','
    Assert-GatewayRehearsalEqual $observedOrder 'Verify|Secondary,Switch|Primary,Restore|Secondary,Verify|Secondary' 'Safe route and verification order'
    Assert-GatewayRehearsalSettlement $success $before

    $events = [IO.File]::ReadAllText($success.Fixture.EventPath)
    $replay = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal $request
    Assert-GatewayRehearsalEqual $replay.Status 'Rehearsed' 'Same completed request succeeds as a replay'
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($success.Fixture.EventPath)) $events 'Replaying does not switch or verify again'
    Assert-GatewayRehearsalSettlement $success $before

    $conflictingReplay = Get-GatewayRehearsalRequest -RetainedPin ('sha256:' + ('3' * 64))
    $conflictingReplay.id = $request.id
    $result = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal $conflictingReplay
    Assert-GatewayRehearsalEqual $result.Status 'Rejected' 'An existing request ID cannot replay with different image pins'
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($success.Fixture.EventPath)) $events 'Conflicting replay leaves the live route alone'
    Assert-GatewayRehearsalSettlement $success $before

    $contended = Get-GatewayRehearsalFixture (Join-Path $fixtureRoot 'lock-contention.json')
    $before = Initialize-GatewayRehearsalFixture $contended
    $callbacks = $contended.Callbacks
    $lock = [IO.File]::Open("$($contended.Fixture.StatePath).lock", 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        $result = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal (Get-GatewayRehearsalRequest)
        Assert-GatewayRehearsalEqual $result.Status 'Busy' 'Ordinary deployment lock also excludes rehearsals'
    }
    finally {
        $lock.Dispose()
    }
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($contended.Fixture.EventPath)) '' 'Lock contention has no route side effects'
    Assert-GatewayRehearsalSettlement $contended $before

    $deploying = Get-GatewayRehearsalFixture (Join-Path $fixtureRoot 'ordinary-deployment-pending.json')
    $state = Initialize-GatewayRehearsalFixture $deploying
    $state.pending = [ordered]@{
        phase = 'Applying'
        targetRevision = 'd' * 40
        previous = $state.lastGood
        candidate = $state.previousGood
    }
    Write-TargetDeploymentState -Path $deploying.Fixture.StatePath -State $state
    $ordinaryPending = [IO.File]::ReadAllText($deploying.Fixture.StatePath)
    $callbacks = $deploying.Callbacks
    $result = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal (Get-GatewayRehearsalRequest)
    Assert-GatewayRehearsalEqual $result.Status 'Busy' 'A rehearsal leaves ordinary deployment recovery to the scheduler'
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($deploying.Fixture.StatePath)) $ordinaryPending 'The ordinary deployment journal remains untouched'
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($deploying.Fixture.EventPath)) '' 'Ordinary pending contention has no route side effects'

    $stale = Get-GatewayRehearsalFixture (Join-Path $fixtureRoot 'stale.json')
    $before = Initialize-GatewayRehearsalFixture $stale
    $callbacks = $stale.Callbacks
    $wrongPair = Get-GatewayRehearsalRequest -RetainedPin ('sha256:' + ('3' * 64))
    $result = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal $wrongPair
    Assert-GatewayRehearsalEqual $result.Status 'Rejected' 'A different exact image pin is rejected'
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($stale.Fixture.EventPath)) '' 'Incorrect pins have no route side effects'
    Assert-GatewayRehearsalSettlement $stale $before

    $failedSwitch = Get-GatewayRehearsalFixture (Join-Path $fixtureRoot 'switch-failure.json')
    $before = Initialize-GatewayRehearsalFixture $failedSwitch
    $failedSwitch.Fixture.Attempt = 'SwitchFailure'
    $callbacks = $failedSwitch.Callbacks
    $result = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal (Get-GatewayRehearsalRequest)
    Assert-GatewayRehearsalEqual $result.Status 'RehearsalFailed' 'First-leg failure is reported after restoring'
    Assert-GatewayRehearsalSettlement $failedSwitch $before

    $crash = Get-GatewayRehearsalFixture (Join-Path $fixtureRoot 'crash.json')
    $before = Initialize-GatewayRehearsalFixture $crash
    $pwsh = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
    & $pwsh -NoLogo -NoProfile -NonInteractive -File $PSCommandPath -CrashStatePath $crash.Fixture.StatePath
    Assert-GatewayRehearsalEqual $LASTEXITCODE 27 'Child exits after switching the route'
    $state = Get-TargetDeploymentState $crash.Fixture.StatePath
    Assert-GatewayRehearsalEqual $state.pending.phase 'GatewayRehearsal' 'Crash leaves a durable recovery marker'
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($crash.Fixture.RoutePath)) "Primary|$retainedImage" 'Crash leaves retained route selected'
    $callbacks = $crash.Callbacks
    $result = Invoke-TargetDeploymentTransaction @callbacks
    Assert-GatewayRehearsalEqual $result.Status 'RehearsalRecovered' 'An ordinary poll restores a crashed rehearsal before candidate work'
    Assert-GatewayRehearsalSettlement $crash $before

    $blocked = Get-GatewayRehearsalFixture (Join-Path $fixtureRoot 'restore-failure.json')
    $before = Initialize-GatewayRehearsalFixture $blocked
    $blocked.Fixture.BlockRestore = $true
    $callbacks = $blocked.Callbacks
    $blockedRequest = Get-GatewayRehearsalRequest
    $result = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal $blockedRequest
    Assert-GatewayRehearsalEqual $result.Status 'RollbackFailed' 'A restore failure is visible'
    $originalPending = (Get-TargetDeploymentState $blocked.Fixture.StatePath).pending
    Assert-GatewayRehearsalEqual $originalPending.phase 'GatewayRehearsal' 'The pending marker remains after a failed restore'
    $pendingJournal = [IO.File]::ReadAllText($blocked.Fixture.StatePath)
    $pendingEvents = [IO.File]::ReadAllText($blocked.Fixture.EventPath)
    $result = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal (Get-GatewayRehearsalRequest)
    Assert-GatewayRehearsalEqual $result.Status 'Busy' 'A different request cannot claim the pending rehearsal'
    $differentPinnedRequest = Get-GatewayRehearsalRequest -RetainedPin ('sha256:' + ('3' * 64))
    $differentPinnedRequest.id = $blockedRequest.id
    $result = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal $differentPinnedRequest
    Assert-GatewayRehearsalEqual $result.Status 'Rejected' 'A pending request ID cannot recover using different image pins'
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($blocked.Fixture.StatePath)) $pendingJournal 'Competing calls leave the pending journal untouched'
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($blocked.Fixture.EventPath)) $pendingEvents 'Competing calls never execute route actions'

    $result = Invoke-TargetDeploymentTransaction @callbacks
    Assert-GatewayRehearsalEqual $result.Status 'RollbackFailed' 'Subsequent poll still blocks ordinary deployment'
    $pending = (Get-TargetDeploymentState $blocked.Fixture.StatePath).pending
    Assert-GatewayRehearsalEqual $pending.targetRevision $originalPending.targetRevision 'Retry keeps the same pending target'
    Assert-GatewayRehearsalEqual ([IO.File]::ReadAllText($blocked.Fixture.RoutePath)) "Primary|$retainedImage" 'Failure leaves the retained route untouched'
    $blocked.Fixture.BlockRestore = $false
    $result = Invoke-TargetDeploymentTransaction @callbacks -GatewayRehearsal $blockedRequest
    Assert-GatewayRehearsalEqual $result.Status 'RehearsalRecovered' 'An exact request retry recovers using the same pending marker'
    Assert-GatewayRehearsalSettlement $blocked $before

    'GENERAL_GATEWAY_REHEARSAL_PASS'
}
finally {
    $resolved = (Resolve-Path -LiteralPath $fixtureRoot).ProviderPath
    if ($resolved -cne $fixtureRoot -or [IO.Path]::GetDirectoryName($resolved) -cne $fixtureParent -or
        (Get-Item -LiteralPath $resolved).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw 'Could not confirm the rehearsal test fixture path for cleanup.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
