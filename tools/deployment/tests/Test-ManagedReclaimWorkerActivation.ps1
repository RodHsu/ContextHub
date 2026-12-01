#Requires -Version 7.4

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../TargetDeployment.ManagedReclaimCutover.ps1')

function Get-ManagedForwardFixture {
    param([string]$Situation)
    $target='1'*40
    $old='2'*40
    $next='3'*40
    $id='4'*64
    $image='sha256:'+('5'*64)
    $nextImage='sha256:'+('6'*64)
    $group=@{project='test-fixture';services=@(@{name='worker'},@{name='embedding-service'})}
    $plan=@{targetRevision=$target;retainedSourceSha=$old;candidateSourceSha=$next;composeProject='test-fixture';
        postgresContainerId=('7'*64);database='test_db';databaseUser='fixture';retainedRestartPolicy='unless-stopped'}
    $rollback=@{revision=$target;sourceSha=$old;baseline=$true;groups=@(@{images=@(@{service='worker';id=$image})})}
    $new=@{revision=$target;sourceSha=$next;baseline=$false;workerReclaimMode='Durable';groups=@(@{images=@(@{service='worker';id=$nextImage})})}
    $pending=@{targetRevision=$target;phase='Applying';previous=$rollback;candidate=$new}
    if($Situation -ceq 'target drift'){$new.revision='9'*40}
    if($Situation -ceq 'unapproved mode'){$new.workerReclaimMode='Legacy'}
    $fixture=@{events=[Collections.Generic.List[string]]::new();status='running';restart='unless-stopped';
        exitCode=0;image=$image;env=@();calls=0}
    if($Situation -ceq 'already drained'){$fixture.status='exited';$fixture.restart='no'}
    if($Situation -ceq 'image drift'){$fixture.image=$nextImage}
    if($Situation -ceq 'worker already durable'){
        $fixture.env=@('ManagedTransfers__LegacyPhysicalReclamationEnabled=false','ManagedTransfers__DurablePhysicalReclamationEnabled=true')
    }

    $inputs=@{
        Plan=$plan;Pending=$pending;Groups=@($group)
        StopStaleApply={ $fixture.events.Add('clear-stale-apply') }.GetNewClosure()
        InvokeDocker={
            param($arguments,$seconds)
            if ($seconds -lt 1) { throw 'Docker operation does not have a positive deadline.' }
            switch -Exact ($arguments[0]){
                'ps'{
                    $fixture.events.Add('find-worker')
                    if($Situation -ceq 'duplicate worker'){return "$id "+('a'*64)}
                    return $id
                }
                'inspect'{
                    $fixture.events.Add('inspect-worker')
                    return ('[' + (@{
                        Id=$id;Image=$fixture.image
                        Config=@{Labels=@{'com.docker.compose.project'='test-fixture';'com.docker.compose.service'='worker'};Env=$fixture.env}
                        State=@{Status=$fixture.status;ExitCode=$fixture.exitCode}
                        HostConfig=@{RestartPolicy=@{Name=$fixture.restart}}
                    } | ConvertTo-Json -Depth 8 -Compress) + ']')
                }
                'update'{
                    if(($arguments -join ' ') -cne "update --restart no $id"){throw 'Wrong test restart target'}
                    $fixture.events.Add('disable-restart')
                    if($Situation -cne 'restart still enabled'){$fixture.restart='no'}
                }
                'stop'{
                    if(($arguments -join ' ') -cne "stop --time 60 $id"){throw 'Wrong test stop target'}
                    $fixture.events.Add('graceful-stop')
                    if($fixture.restart -cne 'no' -and $Situation -cne 'restart still enabled'){throw 'Restart not disabled'}
                    $fixture.status='exited'
                    if($Situation -ceq 'forced exit'){$fixture.exitCode=137}
                }
                default{throw 'Unexpected test Docker command'}
            }
        }.GetNewClosure()
        ConfirmAdmission={
            param($request)
            $fixture.events.Add('exact-db-empty-claim-admission')
            $fixture.calls++
            if($request.workerContainerId -cne $id -or $request.postgresContainerId -cne $plan.postgresContainerId -or
               $fixture.status -cne 'exited' -or $fixture.restart -cne 'no' -or $fixture.exitCode -ne 0){throw 'Unsafe mock guard invocation'}
            if($Situation -cne 'nonempty claims'){return 'ManagedReclaimRollbackAdmissionVerified'}
        }.GetNewClosure()
    }
    return [ordered]@{inputs=$inputs;fixture=$fixture;id=$id;image=$image}
}

$old = '1' * 40
$next = '2' * 40
$target = '3' * 40
$caseArgs = @{ CandidateSource = $next; CandidateTarget = $target }
if ($null -ne (Get-TargetManagedReclaimReleaseMode -RetainedRelease @{ sourceSha = $old } @caseArgs) -or
    (Get-TargetManagedReclaimReleaseMode -RetainedRelease @{ sourceSha = $old; workerReclaimMode = 'Durable' } @caseArgs) -cne 'Durable') {
    throw 'The ordinary promotion changed its retained mode.'
}
$plan = @{ workerMode = 'Durable'; targetRevision = $target; candidateSourceSha = $next; retainedSourceSha = $old }
if ((Get-TargetManagedReclaimReleaseMode -RetainedRelease @{ sourceSha = $old } @caseArgs -ApprovedCutover $plan) -cne 'Durable') {
    throw 'An exact approved cutover did not choose the durable mode.'
}
$images = @(
    @{ service = 'worker'; tag = 'fixture/worker:next' }
    @{ service = 'embedding-service'; tag = 'fixture/embed:retained' }
)
$legacy = Get-TargetManagedReclaimImageOverlay -Images $images -WorkerMode Legacy
$durable = Get-TargetManagedReclaimImageOverlay -Images $images -WorkerMode Durable
Assert-TargetManagedReclaimOverlayService -Service $legacy.services.worker -Name worker -ExpectedImage 'fixture/worker:next' -WorkerMode Legacy
Assert-TargetManagedReclaimOverlayService -Service $durable.services.worker -Name worker -ExpectedImage 'fixture/worker:next' -WorkerMode Durable
Assert-TargetManagedReclaimOverlayService -Service $durable.services.'embedding-service' -Name 'embedding-service' -ExpectedImage 'fixture/embed:retained' -WorkerMode Durable
if (($legacy.services.'embedding-service' | ConvertTo-Json -Compress) -cne
    ($durable.services.'embedding-service' | ConvertTo-Json -Compress)) {
    throw 'A worker activation changed another service.'
}
$scenarios = @(
    'valid', 'already drained', 'target drift', 'unapproved mode', 'duplicate worker',
    'image drift', 'worker already durable', 'forced exit', 'restart still enabled', 'nonempty claims'
)
foreach ($scenario in $scenarios) {
    $fixture = Get-ManagedForwardFixture -Situation $scenario
    $inputs = $fixture.inputs
    $admitted = $false
    $expected = $scenario -cin 'valid', 'already drained'
    try {
        $result = Invoke-TargetManagedReclaimForwardAdmission @inputs
        $admitted = $result.RetainedWorkerId -ceq $fixture.id -and $result.RetainedImage -ceq $fixture.image
    } catch {
        if ($expected) { throw }
    }
    if ($admitted -ne $expected) { throw "Unexpected admission result for $scenario." }
    if ($scenario -cin 'target drift', 'unapproved mode', 'duplicate worker', 'image drift', 'worker already durable') {
        $writeEvents = @($fixture.fixture.events | Where-Object { $_ -cin 'disable-restart', 'graceful-stop', 'exact-db-empty-claim-admission' })
        if ($writeEvents.Count) { throw "A rejected worker identity changed state in $scenario." }
    }
    if ($scenario -cin 'forced exit', 'restart still enabled' -and $fixture.fixture.calls) {
        throw 'An unsafe stopped state reached the claim admission guard.'
    }
    if ($scenario -ceq 'nonempty claims' -and $fixture.fixture.calls -ne 1) {
        throw 'The nonempty claim guard was not exercised.'
    }
    if ($scenario -ceq 'valid' -and
        ($fixture.fixture.events -join '|') -cne 'clear-stale-apply|find-worker|inspect-worker|disable-restart|graceful-stop|find-worker|inspect-worker|exact-db-empty-claim-admission') {
        throw 'The admission callbacks ran in the wrong order.'
    }
}
[ordered]@{ verified = $true; forwardCases = $scenarios.Count; modeInheritance = $true; workerOnlyOverlay = $true } |
    ConvertTo-Json -Compress
