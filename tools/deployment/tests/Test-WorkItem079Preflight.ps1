#Requires -Version 7.4
# Offline only. Load the reviewed release lock and transaction modules in a
# clean process first. Never import a live controller or accept a target path.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReceiptLog,
    [Parameter(Mandatory)][ValidatePattern('\A[A-F0-9]{64}\z')][string]$ReceiptSha256
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Requires the Windows release mutex.' }

$archivePath = [IO.Path]::GetFullPath($ReceiptLog)
$archivePin = $ReceiptSha256.ToUpperInvariant()

function Read-LabObservation {
    param([string]$Path, [string]$Pin)
    # Hash and parse the same bytes. The input is historical test output, not a permit.
    $bytes = [IO.File]::ReadAllBytes($Path)
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -cne $Pin) {
        throw 'Archive mismatch.'
    }
    $lines = [Text.UTF8Encoding]::new($false,$true).GetString($bytes) -split '\r?\n'
    $record = $lines[0] | ConvertFrom-Json -AsHashtable
    if ($record.plan.target -cne 'targets/fixture' -or $record.plan.contract -cne 'fixture-v1' -or
        $record.localId -ceq $record.remoteId -or $record.binding -cnotmatch '\A[0-9a-f]{64}\z' -or
        $lines -cnotcontains 'PASS lost reconstruction reply, same transaction read back, duplicate write refused' -or
        $lines -cnotcontains 'PASS historical evidence only, deployable=false') { throw 'Unexpected lab evidence.' }
    return $record
}

function Assert-LabPreflight {
    param($Archive, $Scope, [scriptblock]$Read)
    $observations = @(& $Read)
    if ($observations.Count -ne 1 -or $observations[0] -isnot [Collections.IDictionary]) {
        throw 'Missing unique observation.'
    }
    $item = $observations[0]
    if ($item.Count -ne 9 -or $item['purpose'] -isnot [string] -or
        $item.purpose -cne '079-fixture-only') { throw 'Wrong purpose.' }
    foreach ($key in 'epoch','revision') {
        if ($item[$key] -isnot [long] -or $item[$key] -ne $Scope[$key]) { throw 'Generation mismatch.' }
    }
    foreach ($key in 'provider','windowId','binding','tx','localId','remoteId') {
        if ($item[$key] -isnot [string] -or ![string]::Equals($item[$key],$Archive[$key],[StringComparison]::Ordinal)) {
            throw 'Observation mismatch.'
        }
    }
}

function Assert-LabLock {
    # A different thread must not acquire the release mutex during the observation or apply.
    $probe = [powershell]::Create()
    try {
        $null = $probe.AddScript({
            param($Name)
            $other = [Threading.Mutex]::OpenExisting($Name)
            try {
                if ($other.WaitOne(0)) { $other.ReleaseMutex(); return $false }
                return $true
            } finally { $other.Dispose() }
        }).AddArgument($mutexName)
        $answer = $probe.Invoke()
        if ($probe.HadErrors -or $answer.Count -ne 1 -or !$answer[0]) { throw 'Expected held mutex.' }
    } finally { $probe.Dispose() }
}

function Invoke-LabTransaction {
    param($Record)
    $plan = $Record.plan
    $never = { throw 'Recovery not permitted in preflight experiment.' }
    $result = Invoke-TargetDeploymentTransaction -StatePath $statePath -GetCandidate {
        @{targetRevision=$plan.writerRevision;sourceSha=$plan.writerSource;version=$plan.writerVersion}
    } -Build { param($Item) $Item } -Capture {
        @{sourceSha=$plan.readerSource;version=$plan.readerVersion}
    } -StageRelease {
        if ((Get-TargetDeploymentState $statePath).pending.phase -cne 'Staging') { throw 'Missing staging journal.' }
        $events.Add('Stage')
    } -ValidateRecovery $never -PrepareRollback $never -Apply {
        Assert-LabLock
        if ((Get-TargetDeploymentState $statePath).pending.phase -cne 'Applying') { throw 'Missing apply journal.' }
        $events.Add('ApplyFixture')
    } -Verify {
        param($Item)
        $events.Add("Verify-$($Item.version)")
    }
    if ($result.Status -cne 'Applied' -or $result.Stage -cne 'Finalize') { throw "Fixture failed at $($result.Stage)." }
    $end = Get-TargetDeploymentState $statePath
    if ($null -ne $end.pending -or $end.lastGood.sourceSha -cne $plan.writerSource -or
        $end.previousGood.sourceSha -cne $plan.readerSource -or $end.lastProcessedTargetRevision -cne $plan.writerRevision -or
        ($events -join ',') -cne 'Entered,Verify-0.0.1-test,Stage,ApplyFixture,Verify-0.0.2-test') {
        throw 'Unexpected settled fixture.'
    }
}

# Epoch and spent revision are constants of the original receipt experiment.
# The live provider does not supply a 079 operation. All replies below are synthetic.
$scope = @{epoch=1L;revision=1L}
$expected = [ordered]@{
    missing='Missing unique observation.';offline='Fixture disconnected.';generation='Generation mismatch.'
    stale='Generation mismatch.';enrollment='Wrong purpose.';wrongTx='Observation mismatch.'
    duplicate='Missing unique observation.';wrongProvider='Observation mismatch.'
}
$folder = [IO.Directory]::CreateTempSubdirectory('work-item-079-preflight-').FullName
$mutexName = 'Global\ContextHub-lab079-' + [guid]::NewGuid().ToString('N')
$created = $false
$handle = [Threading.Mutex]::new($false,$mutexName,[ref]$created)
try {
    if (!$created) { throw 'Fixture mutex collision.' }
    # A subsequent poll must still take the lock and check the evidence.
    # The transaction module alone should decide that the revision is settled.
    foreach ($case in @($expected.Keys) + 'success','settled') {
        $statePath = Join-Path $folder "$case.json"
        $events = [Collections.Generic.List[string]]::new()
        $prior = '{"pending":{"phase":"Staging"}}'
        if ($case -ceq 'offline') { [IO.File]::WriteAllText($statePath,$prior) }
        if ($case -ceq 'settled') {
            $previous = Read-LabObservation -Path $archivePath -Pin $archivePin
            $state = Get-TargetDeploymentStateTemplate -TargetRevision $previous.plan.writerRevision -Outcome Applied
            Write-TargetDeploymentState $statePath $state
            $before = (Get-FileHash $statePath).Hash
        }
        $action = {
            Assert-LabLock
            $archive = Read-LabObservation -Path $archivePath -Pin $archivePin
            Assert-LabPreflight -Archive $archive -Scope $scope -Read {
                $item = @{purpose='079-fixture-only';epoch=1L;revision=1L}
                foreach ($key in 'provider','windowId','binding','tx','localId','remoteId') { $item[$key]=$archive[$key] }
                switch ($case) {
                    'missing' { return }
                    'offline' { throw 'Fixture disconnected.' }
                    'generation' { $item.epoch++ }
                    'stale' { $item.revision-- }
                    'enrollment' { $item.purpose='Complete' }
                    'wrongTx' { $item.tx=[guid]::NewGuid().ToString() }
                    'wrongProvider' { $item.provider=[guid]::NewGuid().ToString() }
                    'duplicate' { $item }
                }
                $item
            }
            $events.Add('Entered')
            if ($case -ceq 'settled') {
                $deny = { $events.Add('Unexpected'); throw 'Settled release entered a mutation callback.' }
                $poll = Invoke-TargetDeploymentTransaction -StatePath $statePath -GetCandidate {
                    @{targetRevision=$archive.plan.writerRevision}
                } -Build $deny -Capture $deny -Apply $deny -Verify $deny
                if ($poll.Status -cne 'NoChange' -or $poll.Stage -cne 'CandidateRead') { throw 'Unexpected replay.' }
                return
            }
            Invoke-LabTransaction -Record $archive
        }
        $reason = $null
        try { Invoke-TargetDeploymentReleaseLock -Name $mutexName -Action $action }
        catch { $reason = $_.Exception.Message }
        if ($case -ceq 'settled') {
            if ($reason -or $events.Count -ne 1 -or (Get-FileHash $statePath).Hash -cne $before) {
                throw "Settled fixture changed. $reason"
            }
            'PASS seeded settled revision NoChange, journal unchanged'
        } elseif ($case -ceq 'success') {
            if ($reason -or $events.Count -ne 5) { throw "No fixture settlement. $reason" }
            'PASS fixture only, same mutex, settled reader and writer, deployable=false'
        } else {
            if ($reason -cne $expected[$case] -or $events.Count -or [IO.File]::Exists("$statePath.lock")) {
                throw "Unexpected preflight for $case ($reason)."
            }
            if ($case -ceq 'offline') {
                if ([IO.File]::ReadAllText($statePath) -cne $prior) { throw 'Existing journal changed.' }
            } elseif ([IO.File]::Exists($statePath)) { throw 'Unexpected journal.' }
            "PASS $case before journal lock"
        }
    }
} finally {
    $handle.Dispose()
    foreach ($file in [IO.Directory]::GetFiles($folder)) {
        if ([IO.Path]::GetFileName($file) -cin 'offline.json','success.json','success.json.lock','settled.json','settled.json.lock') {
            [IO.File]::Delete($file)
        }
    }
    [IO.Directory]::Delete($folder)
}
