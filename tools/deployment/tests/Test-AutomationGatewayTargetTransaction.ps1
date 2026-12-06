#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $PSScriptRoot
. (Join-Path $source 'TargetDeployment.Transaction.ps1')
$rootPath = [IO.Path]::GetFullPath($Root)
if (Test-Path -LiteralPath $rootPath) { throw 'Fixture directory already exists.' }
[void][IO.Directory]::CreateDirectory($rootPath)

function Assert-Fixture {
    param([bool]$Condition, [string]$Reason)
    if (!$Condition) { throw $Reason }
}

function Assert-FixtureRejection {
    param([scriptblock]$Action)
    try { & $Action }
    catch { return }
    throw 'Expected enrollment to be rejected.'
}

$general = @{
    contract='ContextHub.GatewaySlots.v1'; surface='General'; masterContainerId='a' * 64
    probePort=8081; includePath='/etc/nginx/general.inc'; fenceIdentity='A' * 64; slotAddresses=@('10.0.0.5','10.0.0.6')
}
$automation = @{
    contract='ContextHub.GatewaySlots.v1'; surface='Automation'; masterContainerId='a' * 64
    probePort=8082; includePath='/etc/nginx/automation.inc'; fenceIdentity='B' * 64; slotAddresses=@('10.0.0.7','10.0.0.8')
}
Assert-TargetDeploymentGatewayEnrollment -General $general -Automation $automation
foreach ($field in @('contract', 'surface', 'probePort', 'includePath', 'fenceIdentity', 'slotAddresses', 'masterContainerId')) {
    $conflict = $automation.Clone()
    $conflict[$field] = if ($field -cin @('contract','masterContainerId')) { 'b' * 64 } else { $general[$field] }
    Assert-FixtureRejection { Assert-TargetDeploymentGatewayEnrollment -General $general -Automation $conflict }
}

$pinned = @{}
$adapter = 'Reject-FixtureCompose.ps1'
[IO.File]::WriteAllText((Join-Path $rootPath $adapter), "throw 'Enrollment must be read-only.'")
$pinned[$adapter] = (Get-FileHash -LiteralPath (Join-Path $rootPath $adapter)).Hash
foreach ($dependency in @('TargetDeployment.Transaction.ps1', 'TargetDeployment.GeneralGatewayHost.ps1', 'TargetDeployment.GeneralGatewayNginx.ps1')) {
    Copy-Item -LiteralPath (Join-Path $source $dependency) -Destination $rootPath
    $pinned[$dependency] = (Get-FileHash -LiteralPath (Join-Path $rootPath $dependency)).Hash
}
$template = [IO.File]::ReadAllText((Join-Path $source 'Invoke-GeneralGatewayCutover.ps1'))
$enrollmentProofs = @{}
foreach ($binding in @($general, $automation)) {
    $surface = $binding.surface
    $resource = if ($surface -ceq 'General') { 'mcp-chat' } else { 'mcp-automation' }
    $edge = @{
        Surface=$surface; ContainerId=$binding.masterContainerId; IncludePath=$binding.includePath
        ProbePort=$binding.probePort; BackendPort=8080; PublicMcpUrl="https://fixture.invalid/$resource"
        StatePath=(Join-Path $rootPath "$surface-fence.json"); BootstrapGeneration='c' * 32
    }
    $settings = @{
        Project='fixture'; NetworkName='fixture-ingress'; NetworkKey='ingress'; NetworkId='c' * 64
        SecondaryAlias='fixture-secondary'; Addresses=@{Primary=$binding.slotAddresses[0];Secondary=$binding.slotAddresses[1]}; Edge=$edge
    }
    $manifest = Join-Path $rootPath ($surface.ToLowerInvariant()+'-gateway-host.json')
    $launcher = Join-Path $rootPath "$surface-Cutover.ps1"
    $enrollment = @{ composeAdapter=$adapter; pinnedScripts=$pinned; settings=$settings }
    [IO.File]::WriteAllText($manifest, (ConvertTo-Json $enrollment -Depth 10))
    [IO.File]::WriteAllText($launcher, $template.Replace('CONFIG_SHA256_AT_ENROLLMENT', (Get-FileHash -LiteralPath $manifest).Hash))
    $enrollmentProofs[$surface] = & $launcher -Operation Enrollment -Surface $surface | ConvertFrom-Json -AsHashtable
}
Assert-TargetDeploymentGatewayEnrollment -General $enrollmentProofs.General -Automation $enrollmentProofs.Automation

$group = @{ project='fixture' }
$serviceArgs = @{ Group=$group; Service='automation-gateway' }
Assert-Fixture ((Get-TargetDeploymentGatewayServiceJournalKey @serviceArgs -AutomationEnrollment $group) -ceq 'automationGateway') 'Enrolled Automation must be excluded from ordinary Compose apply.'
Assert-Fixture ($null -eq (Get-TargetDeploymentGatewayServiceJournalKey @serviceArgs)) 'Legacy Automation must remain an ordinary Compose service.'
Assert-Fixture ((Get-TargetDeploymentGatewayServiceJournalKey -Group $group -Service 'chatgpt-gateway' -GeneralEnrollment $group) -ceq 'generalGateway') 'General service classification must be preserved.'

function Get-ReleaseFixture {
    param([string]$TestName, [switch]$FailSwitch, [switch]$FailRestore)
    $revision = 'd' * 40
    $previous = @{ revision=$revision; sourceSha='a' * 40; version='1.0.0'; baseline=$true }
    $candidate = @{ revision=$revision; sourceSha='b' * 40; version='1.0.1'; baseline=$false }
    $previousImages = @()
    $candidateImages = @()
    $live = @{}
    foreach ($surface in @('General', 'Automation')) {
        $key = $surface.ToLowerInvariant()+'Gateway'
        $service, $previousDigit, $candidateDigit, $controllerDigit = if ($surface -ceq 'General') {
            'chatgpt-gateway','1','2','A'
        } else { 'automation-gateway','3','4','B' }
        $previous[$key] = @{ slot='Primary'; imageId='sha256:'+($previousDigit*64); peerImageId='sha256:'+($candidateDigit*64); controllerSha=$controllerDigit*64 }
        $candidate[$key] = @{ slot='Secondary'; imageId=$previous[$key].peerImageId; peerImageId=$previous[$key].imageId; controllerSha=$previous[$key].controllerSha }
        $previousImages += @{ service=$service; id=$previous[$key].imageId }
        $candidateImages += @{ service=$service; id=$candidate[$key].imageId }
        $live[$surface] = $previous[$key]
    }
    $previous.groups = @(@{ images=$previousImages })
    $candidate.groups = @(@{ images=$candidateImages })
    return @{
        Path=(Join-Path $rootPath "$TestName.json"); Previous=$previous; Candidate=$candidate; Live=$live
        Calls=[Collections.Generic.List[string]]::new(); FailSwitch=[bool]$FailSwitch; FailRestore=[bool]$FailRestore
    }
}

function Invoke-ReleaseFixture {
    param($Fixture, [bool]$AutomationEnrolled = $true)
    $enrolled = $AutomationEnrolled
    $cutover = {
        param($Surface, $Operation, $Release)
        $Fixture.Calls.Add("$Operation/$Surface")
        if ($Operation -ceq 'Stage') {
            $pending = (Get-TargetDeploymentState $Fixture.Path).pending
            if ($pending.phase -cne 'Staging' -or !$pending.previous.Contains('automationGateway') -or !$pending.candidate.Contains('automationGateway')) {
                throw 'Staging started before both gateway identities were journaled.'
            }
            return
        }
        if ($Operation -ceq 'Restore' -and $Fixture.FailRestore -and $Surface -ceq 'Automation') {
            throw 'Injected Automation restore failure.'
        }
        $Fixture.Live[$Surface] = $Release[$Surface.ToLowerInvariant()+'Gateway']
        if ($Operation -ceq 'Switch' -and $Fixture.FailSwitch -and $Surface -ceq 'Automation') {
            throw 'Injected failure after Automation switched.'
        }
    }
    $callbacks = @{
        StatePath=$Fixture.Path
        ValidateState={ param($state) Assert-TargetDeploymentGatewayState -State $state -AutomationEnrolled $enrolled }
        GetCandidate={
            $Fixture.Calls.Add('Candidate')
            @{ targetRevision=$Fixture.Candidate.revision; sourceSha=$Fixture.Candidate.sourceSha; version=$Fixture.Candidate.version }
        }
        Build={ $Fixture.Candidate }
        Capture={ $Fixture.Previous }
        StageRelease={ param($release) Invoke-TargetDeploymentGatewaySequence -Operation Stage -Release $release -InvokeCutover $cutover }
        Apply={
            param($release)
            $operation = if ($release.baseline) { 'Restore' } else { 'Switch' }
            Invoke-TargetDeploymentGatewaySequence -Operation $operation -Release $release -InvokeCutover $cutover
        }
        Verify={
            param($release)
            foreach ($surface in @('General', 'Automation')) {
                $slot = $release[$surface.ToLowerInvariant()+'Gateway']
                if ($Fixture.Live[$surface].slot -cne $slot.slot -or $Fixture.Live[$surface].imageId -cne $slot.imageId) {
                    throw 'Fixture route differs from its release.'
                }
            }
        }
        ValidateRecovery={
            param($pending)
            foreach ($surface in @('General','Automation')) {
                $key = $surface.ToLowerInvariant()+'Gateway'
                $service = if ($surface -ceq 'General') { 'chatgpt-gateway' } else { 'automation-gateway' }
                $pairArgs = @{ Pending=$pending; Key=$key; GroupIndex=0; Service=$service; ControllerSha=$Fixture.Previous[$key].controllerSha }
                $pair = Get-TargetDeploymentGatewayRecoveryPair @pairArgs
                Assert-TargetDeploymentGatewayRecoveryRoute -Active $Fixture.Live[$surface] -Pair $pair -Phase $pending.phase
            }
        }
    }
    Invoke-TargetDeploymentTransaction @callbacks
}

$happy = Get-ReleaseFixture -TestName 'happy'
Assert-Fixture ((Invoke-ReleaseFixture $happy).Status -ceq 'Applied') 'Both gateways must settle together.'
$happyState = Get-TargetDeploymentState $happy.Path
Assert-Fixture ($happyState.lastGood.Contains('automationGateway') -and $happyState.previousGood.Contains('automationGateway') -and
    ($happy.Calls -join ',') -ceq 'Candidate,Stage/General,Stage/Automation,Switch/General,Switch/Automation') 'Gateway ordering or applied journal was incorrect.'
$old = [IO.File]::ReadAllText($happy.Path)
$happy.Calls.Clear()
$withdrawn = Invoke-ReleaseFixture $happy -AutomationEnrolled:$false
Assert-Fixture ($withdrawn.Stage -ceq 'Enrollment' -and !$happy.Calls.Count -and [IO.File]::ReadAllText($happy.Path) -ceq $old) 'Withdrawal must preserve the journal and precede candidate reads.'

$rollback = Get-ReleaseFixture -TestName 'rollback' -FailSwitch
Assert-Fixture ((Invoke-ReleaseFixture $rollback).Status -ceq 'RolledBack') 'Switch failure must roll back both gateways.'
Assert-Fixture ((($rollback.Calls -join ',') -ceq 'Candidate,Stage/General,Stage/Automation,Switch/General,Switch/Automation,Restore/Automation,Restore/General') -and
    $rollback.Live.General.slot -ceq 'Primary' -and $rollback.Live.Automation.slot -ceq 'Primary') 'Rollback order or route identities were incorrect.'

$failedRestore = Get-ReleaseFixture -TestName 'failed-restore' -FailSwitch -FailRestore
Assert-Fixture ((Invoke-ReleaseFixture $failedRestore).Status -ceq 'RollbackFailed') 'A failed restore must leave the journal pending.'
Assert-Fixture ($failedRestore.Calls[-1] -ceq 'Restore/General' -and $failedRestore.Live.General.slot -ceq 'Primary' -and
    $failedRestore.Live.Automation.slot -ceq 'Secondary') 'A failed Automation restore must still attempt the journaled General restore.'

foreach ($testName in @('recovery','foreign-route','partial-enrollment')) {
    $recover = Get-ReleaseFixture -TestName $testName
    $state = Get-TargetDeploymentStateTemplate -TargetRevision $null -Outcome $null -LastGood $null -PreviousGood $null
    $state.pending = @{ phase='Applying'; targetRevision=$recover.Candidate.revision; previous=$recover.Previous; candidate=$recover.Candidate }
    if ($testName -ceq 'partial-enrollment') { $state.pending.previous.Remove('automationGateway') }
    Write-TargetDeploymentState $recover.Path $state
    $recover.Live.General = $recover.Candidate.generalGateway
    if ($testName -ceq 'foreign-route') { $recover.Live.Automation = @{ slot='Secondary'; imageId='sha256:'+('9'*64) } }
    $outcome = Invoke-ReleaseFixture $recover
    if ($testName -ceq 'foreign-route') {
        Assert-Fixture ($outcome.Status -ceq 'RollbackFailed' -and !$recover.Calls.Count) 'Foreign route drift must prevent restore.'
    } elseif ($testName -ceq 'partial-enrollment') {
        Assert-Fixture ($outcome.Stage -ceq 'Enrollment' -and !$recover.Calls.Count) 'Partial enrollment in a pending journal must prevent restore.'
    } else {
        Assert-Fixture ($outcome.Status -ceq 'Recovered' -and ($recover.Calls -join ',') -ceq 'Restore/Automation,Restore/General') 'A partially switched process must recover both gateways before reading the next candidate.'
    }
}

'AUTOMATION_GATEWAY_TARGET_TRANSACTION_PASS'
