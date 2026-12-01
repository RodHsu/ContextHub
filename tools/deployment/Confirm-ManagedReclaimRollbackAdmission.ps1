#requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$RetainedSourceSha,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$CandidateSourceSha,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$TargetRevision,
    [Collections.IDictionary]$Configuration
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$config = $Configuration
if ($null -eq $config) {
    $configPath = Join-Path $PSScriptRoot 'managed-reclaim-rollback-preparation.json'
    $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json -AsHashtable
}
if ($config['retainedSourceSha'] -cne $RetainedSourceSha -or
    $config['candidateSourceSha'] -cne $CandidateSourceSha -or
    $config['targetRevision'] -cne $TargetRevision -or
    $RetainedSourceSha -ceq $CandidateSourceSha) {
    throw 'The reclaim rollback guard does not match the requested promotion.'
}

$project = $config['composeProject']
$workerId = $config['workerContainerId']
$postgresId = $config['postgresContainerId']
$database = $config['database']
$user = $config['databaseUser']
if ($project -isnot [string] -or $project -cnotmatch '\A[a-z0-9][a-z0-9_-]{0,62}\z' -or
    $workerId -isnot [string] -or $workerId -cnotmatch '\A[0-9a-f]{64}\z' -or
    $postgresId -isnot [string] -or $postgresId -cnotmatch '\A[0-9a-f]{64}\z' -or
    $workerId -ceq $postgresId -or
    $database -isnot [string] -or $database -cnotmatch '\A[a-z_][a-z0-9_]{0,62}\z' -or
    $user -isnot [string] -or $user -cnotmatch '\A[a-z_][a-z0-9_]{0,62}\z') {
    throw 'The reclaim rollback guard requires pinned container and database identities.'
}

$docker = (Get-Command docker -CommandType Application | Select-Object -First 1).Source

function Read-PinnedComposeContainer([string]$Service, [string]$ExpectedId) {
    $ids = @(& $docker ps --all --quiet --no-trunc --filter "label=com.docker.compose.project=$project" `
        --filter "label=com.docker.compose.service=$Service" 2>$null)
    if ($LASTEXITCODE -ne 0 -or $ids.Count -ne 1 -or $ids[0] -cne $ExpectedId) {
        throw "Cannot verify the pinned Compose $Service container."
    }
    $result = @(& $docker inspect --type container $ExpectedId 2>$null)
    if ($LASTEXITCODE -ne 0) { throw "Cannot inspect the pinned Compose $Service container." }
    $containers = ($result -join "`n") | ConvertFrom-Json -AsHashtable -NoEnumerate
    if ($containers.Count -ne 1 -or $containers[0]['Id'] -cne $ExpectedId -or
        $containers[0]['Config']['Labels']['com.docker.compose.project'] -cne $project -or
        $containers[0]['Config']['Labels']['com.docker.compose.service'] -cne $Service) {
        throw "Cannot verify the identity of the pinned Compose $Service container."
    }
    return $containers[0]
}

function Get-DrainedWorkerState {
    $worker = Read-PinnedComposeContainer -Service 'worker' -ExpectedId $workerId
    if ($worker.State.Status -cne 'exited' -or $worker.State.Running -ne $false -or
        $worker.State.Restarting -ne $false -or $worker.State.Pid -ne 0 -or
        $worker.State.OOMKilled -ne $false -or $worker.State.ExitCode -ne 0 -or
        $worker.HostConfig.RestartPolicy.Name -cne 'no') {
        throw 'The reclaim writer has not exited cleanly with restart disabled.'
    }
    return @{ StartedAt = $worker.State.StartedAt; FinishedAt = $worker.State.FinishedAt }
}

# The release controller must hold its writer-start fence across this check and retained Apply.
$before = Get-DrainedWorkerState
$postgres = Read-PinnedComposeContainer -Service 'postgres' -ExpectedId $postgresId
if ($postgres.State.Status -cne 'running' -or $postgres.State.Running -ne $true -or
    $postgres.State.Restarting -ne $false) {
    throw 'The pinned PostgreSQL container is unavailable.'
}

$sql = @'
BEGIN READ ONLY;
SET LOCAL statement_timeout = '5s';
SET LOCAL lock_timeout = '3s';
SELECT NOT EXISTS (SELECT 1 FROM public.managed_object_reclaim_claims);
COMMIT;
'@
$result = @($sql | & $docker exec -i $postgresId psql -X -w -qAt -U $user -d $database -v ON_ERROR_STOP=1 2>$null)
if ($LASTEXITCODE -ne 0 -or $result.Count -ne 1 -or $result[0] -cnotin 't', 'f') {
    throw 'Cannot verify the durable reclaim claim table.'
}
if ($result[0] -ceq 'f') { throw 'Durable reclaim claims prevent rollback.' }
$after = Get-DrainedWorkerState
if ($after.StartedAt -cne $before.StartedAt -or $after.FinishedAt -cne $before.FinishedAt) {
    throw 'The reclaim writer restarted during rollback verification.'
}
'ManagedReclaimRollbackAdmissionVerified'
