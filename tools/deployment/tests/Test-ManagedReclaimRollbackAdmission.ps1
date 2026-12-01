#requires -Version 7.4
param([Parameter(Mandatory)][string]$ResultDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../TargetDeployment.ManagedReclaimCutover.ps1')
$resultPath = (Resolve-Path -LiteralPath $ResultDirectory).Path
$docker = (Get-Command docker -CommandType Application | Select-Object -First 1).Source
$project = 'ctx-reclaim-guard-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$image = 'pgvector/pgvector:pg17'
$ownerLabel = "contexthub.test.fixture=$project"
$resources = [Collections.Generic.List[string]]::new()
$checks = [Collections.Generic.List[string]]::new()
$retained = 'a' * 40
$candidate = 'b' * 40
$target = 'c' * 40
$guard = Join-Path $resultPath 'Confirm-ManagedReclaimRollbackAdmission.ps1'
$configPath = Join-Path $resultPath 'managed-reclaim-rollback-preparation.json'
if ((Test-Path -LiteralPath $guard) -or (Test-Path -LiteralPath $configPath)) {
    throw 'The fixture result directory is already in use.'
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../Confirm-ManagedReclaimRollbackAdmission.ps1') -Destination $guard

function Invoke-FixtureDocker([string[]]$Arguments) {
    $result = @(& $docker @Arguments)
    if ($LASTEXITCODE -ne 0) { throw "Fixture docker $($Arguments[0]) failed." }
    $result
}

function Invoke-FixtureSql([string]$Sql) {
    $result = @($Sql | & $docker exec -i $postgres psql -X -w -qAt -U postgres -d postgres -v ON_ERROR_STOP=1)
    if ($LASTEXITCODE -ne 0) { throw 'Fixture SQL failed.' }
    $result
}

function New-FixtureContainer {
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Low')]
    param([string]$Service, [string[]]$Arguments)

    if (!$PSCmdlet.ShouldProcess("$project/$Service", 'Create isolated fixture container')) {
        throw 'Fixture container was not created.'
    }
    $head = @('create', '--pull', 'never', '--network', 'none', '--label', $ownerLabel,
        '--label', "com.docker.compose.project=$project", '--label', "com.docker.compose.service=$Service")
    $id = Invoke-FixtureDocker ($head + $Arguments)
    if ($id -cnotmatch '\A[0-9a-f]{64}\z') { throw 'Fixture did not return an exact container ID.' }
    $resources.Add($id)
    $id
}

function Test-Guard([string]$Name, [string]$ExpectedFailure) {
    $failure = $null
    try {
        $output = @(& $guard -RetainedSourceSha $retained -CandidateSourceSha $candidate -TargetRevision $target)
    } catch {
        $failure = $_.Exception.Message
    }
    if ($ExpectedFailure) {
        if ($failure -cne $ExpectedFailure) { throw "Fixture did not reject $Name as expected. Result: $failure" }
    } elseif ($failure -or $output.Count -ne 1 -or $output[0] -cne 'ManagedReclaimRollbackAdmissionVerified') {
        throw "Fixture rejected $Name unexpectedly. Result: $failure"
    }
    $checks.Add($Name)
}

try {
    $postgres = New-FixtureContainer 'postgres' @('-e', 'POSTGRES_HOST_AUTH_METHOD=trust', $image)
    $worker = New-FixtureContainer 'worker' @('--restart', 'no', '--entrypoint', '/bin/sh', $image, '-c', 'exit 0')
    Invoke-FixtureDocker @('start', $postgres, $worker) | Out-Null
    if ((Invoke-FixtureDocker @('wait', $worker)) -cne '0') { throw 'Fixture worker did not exit cleanly.' }
    $ready = $false
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        & $docker exec $postgres pg_isready -h 127.0.0.1 -U postgres -d postgres *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (!$ready) { throw 'Isolated PostgreSQL did not become ready.' }

    $config = [ordered]@{
        retainedSourceSha = $retained; candidateSourceSha = $candidate; targetRevision = $target
        composeProject = $project; workerContainerId = $worker; postgresContainerId = $postgres
        database = 'postgres'; databaseUser = 'postgres'
    }
    $config | ConvertTo-Json | Set-Content -LiteralPath $configPath -Encoding utf8
    Test-Guard 'missing-table' 'Cannot verify the durable reclaim claim table.'
    Invoke-FixtureSql 'CREATE TABLE public.managed_objects (id uuid PRIMARY KEY);'
    $repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
    $migration = Join-Path $repo 'src/Memory.Infrastructure/Sql/Migrations/066_managed_object_reclaim_claims.sql'
    Invoke-FixtureSql (Get-Content -LiteralPath $migration -Raw) | Out-Null
    Test-Guard 'empty-claims' ''

    $objectId = '00000000-0000-0000-0000-000000000001'
    $claimId = '00000000-0000-0000-0000-000000000002'
    $attemptId = '00000000-0000-0000-0000-000000000003'
    Invoke-FixtureSql @"
INSERT INTO public.managed_objects VALUES ('$objectId');
INSERT INTO public.managed_object_reclaim_claims
  (managed_object_id, claim_id, kind, encryption_generation, attempt_count, created_at, updated_at)
VALUES ('$objectId', '$claimId', 'StagedExpiry', 1, 1, now() - interval '3 hours', now() - interval '2 hours');
"@
    Test-Guard 'durable-claim-without-attempt' 'Durable reclaim claims prevent rollback.'
    Invoke-FixtureSql "UPDATE public.managed_object_reclaim_claims SET attempt_id = '$attemptId', lease_expires_at = now() - interval '1 hour';"
    Test-Guard 'expired-attempt' 'Durable reclaim claims prevent rollback.'
    Invoke-FixtureSql "UPDATE public.managed_object_reclaim_claims SET lease_expires_at = now() + interval '1 hour';"
    Test-Guard 'active-attempt' 'Durable reclaim claims prevent rollback.'
    Invoke-FixtureSql 'DELETE FROM public.managed_object_reclaim_claims;'

    $config.postgresContainerId = 'd' * 64
    $config | ConvertTo-Json | Set-Content -LiteralPath $configPath -Encoding utf8
    Test-Guard 'wrong-db-identity' 'Cannot verify the pinned Compose postgres container.'
    $config.postgresContainerId = $postgres
    $config | ConvertTo-Json | Set-Content -LiteralPath $configPath -Encoding utf8
    Invoke-FixtureDocker @('update', '--restart', 'always', $worker) | Out-Null
    Test-Guard 'worker-can-restart' 'The reclaim writer has not exited cleanly with restart disabled.'
    Invoke-FixtureDocker @('update', '--restart', 'no', $worker) | Out-Null
    $duplicate = New-FixtureContainer 'worker' @('--restart', 'no', '--entrypoint', '/bin/sh', $image, '-c', 'exit 0')
    Test-Guard 'additional-writer' 'Cannot verify the pinned Compose worker container.'
    $remaining = @($resources | Where-Object { $_ -cne $duplicate })
    Invoke-FixtureDocker @('rm', $duplicate) | Out-Null
    $resources.RemoveAt($resources.Count - 1)
    if ($resources.Count -ne $remaining.Count) { throw 'Unexpected fixture inventory after duplicate removal.' }
    Test-Guard 'empty-claims-after-drain' ''

    Invoke-FixtureDocker @('rm', $worker) | Out-Null
    $resources.RemoveAt($resources.IndexOf($worker))
    $worker = New-FixtureContainer 'worker' @('--restart', 'unless-stopped', '--stop-signal', 'SIGTERM', '--entrypoint', '/bin/sh', $image,
        '-c', 'trap "exit 0" TERM; touch /tmp/reclaim-drain-ready; while :; do sleep 1 & wait $!; done')
    Invoke-FixtureDocker @('start', $worker) | Out-Null
    $workerReady = $false
    for ($attempt = 0; $attempt -lt 10; $attempt++) {
        & $docker exec $worker test -f /tmp/reclaim-drain-ready *> $null
        if ($LASTEXITCODE -eq 0) { $workerReady = $true; break }
        Start-Sleep -Seconds 1
    }
    if (!$workerReady) { throw 'Isolated worker did not become ready.' }
    $workerImage = Invoke-FixtureDocker @('inspect', '--format', '{{.Image}}', $worker)
    $plan = @{
        targetRevision=$target; retainedSourceSha=$retained; candidateSourceSha=$candidate
        composeProject=$project; postgresContainerId=$postgres; database='postgres'; databaseUser='postgres'
        retainedRestartPolicy='unless-stopped'
    }
    $pending = @{
        targetRevision=$target
        previous=@{sourceSha=$retained;groups=@(@{images=@(@{service='worker';id=$workerImage})})}
        candidate=@{sourceSha=$candidate;groups=@(@{images=@(@{service='worker';id=$workerImage})})}
    }
    $groups = @(@{project=$project;services=@(@{name='worker'})})
    $calls = @{
        Plan=$plan; Pending=$pending; Groups=$groups; StopStaleApply={}
        InvokeDocker={
            param($Items, $Seconds)
            if ($Seconds -lt 1) { throw 'The fixture Docker deadline must be positive.' }
            (Invoke-FixtureDocker $Items) -join "`n"
        }
        ConfirmAdmission={
            param($Identity)
            & $guard -RetainedSourceSha $retained -CandidateSourceSha $candidate -TargetRevision $target -Configuration $Identity
        }
    }
    Invoke-FixtureSql @"
INSERT INTO public.managed_object_reclaim_claims
  (managed_object_id, claim_id, kind, encryption_generation, attempt_count, created_at, updated_at)
VALUES ('$objectId', '$claimId', 'FilePrimary', 1, 0, now(), now());
"@
    $failure = $null
    try { [void](Invoke-TargetManagedReclaimRollback @calls) }
    catch { $failure = $_.Exception.Message }
    if ($failure -cne 'Durable reclaim claims prevent rollback.') {
        throw "Live worker drain did not reject the durable claim. Result: $failure"
    }
    $stopped = Invoke-FixtureDocker @('inspect', '--format', '{{.State.Status}}/{{.State.ExitCode}}/{{.HostConfig.RestartPolicy.Name}}', $worker)
    if ($stopped -cne 'exited/0/no') { throw 'The denied rollback left a running or restarting writer.' }
    $checks.Add('controller-drains-running-worker-and-rejects-claim')
    Invoke-FixtureSql 'DELETE FROM public.managed_object_reclaim_claims;'
    $admitted = Invoke-TargetManagedReclaimRollback @calls
    if ($admitted.Source -cne $retained -or $admitted.RetainedImage -cne $workerImage) {
        throw 'An already drained worker with an empty claim table did not admit the retained image.'
    }
    $checks.Add('controller-admits-empty-table-after-drain')
} finally {
    foreach ($id in $resources) {
        $proof = Invoke-FixtureDocker @('inspect', '--type', 'container', $id) | ConvertFrom-Json
        if ($proof.Id -cne $id -or $proof.Config.Labels.'contexthub.test.fixture' -cne $project) {
            throw 'Fixture refused to remove a container with unexpected ownership.'
        }
        Invoke-FixtureDocker @('rm', '-f', '-v', $id) | Out-Null
    }
    $left = @(Invoke-FixtureDocker @('ps', '-aq', '--filter', "label=$ownerLabel"))
    if ($left.Count) { throw 'Fixture containers remain.' }
    Remove-Item -LiteralPath $configPath,$guard -ErrorAction SilentlyContinue
}

[ordered]@{ passed = $checks.Count; cases = @($checks); fixtureContainersRemain = $false } | ConvertTo-Json -Depth 4
