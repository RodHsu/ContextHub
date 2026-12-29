#requires -Version 7.4
# Offline test. Requires the two review commits and a full Git history.
[CmdletBinding()]
param([string]$FixtureDirectory, [switch]$ReceiptLab)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../WorkItem079.Rehearsal.ps1"

function ConvertTo-FixtureCommit {
    param([string]$Tree, [string]$Parent)
    $argsForCommit = @('-c','user.name=Fixture','-c','user.email=fixture@example.invalid','commit-tree',$Tree,'-m','Offline rehearsal')
    if ($Parent) { $argsForCommit += @('-p',$Parent) }
    Get-WorkItem079GitText $argsForCommit
}

function ConvertTo-FixtureRevision {
    param([string]$Source, [string]$Version, [string]$Parent)
    $payload = @{target='targets/fixture';sourceSha=$Source;version=$Version;rollbackContract='fixture-v1'}
    $blob = ($payload | ConvertTo-Json -Compress) | git hash-object -w --stdin
    if ($LASTEXITCODE) { throw 'Fixture blob failed.' }
    $beforeIndex = $env:GIT_INDEX_FILE
    try {
        $env:GIT_INDEX_FILE = Join-Path $temp 'promotion-index'
        $null = Get-WorkItem079GitText @('read-tree','--empty')
        $null = Get-WorkItem079GitText @('update-index','--add','--cacheinfo',"100644,$blob,promotion.json")
        $tree = Get-WorkItem079GitText @('write-tree')
    } finally { $env:GIT_INDEX_FILE = $beforeIndex }
    if ($LASTEXITCODE) { throw 'Fixture tree failed.' }
    ConvertTo-FixtureCommit $tree $Parent
}

function Assert-RejectionReason {
    param([string]$Name, [string]$Reason)
    $expected = switch -CaseSensitive ($Name) {
        'interrupted' { 'Unknown or interrupted transition.' }
        'ledger rewind' { 'Unexpected migration count.' }
        'wrong revision' { 'Evidence mismatch.' }
        'duplicate' { 'Unexpected migration name.' }
        '05-names.snapshot.json' { 'Unexpected migration name.' }
        'wrong blob' { 'Unexpected release source tree.' }
        { $_ -cin 'wrong ancestry','authority behind' } { 'Expected Git object or ancestry is missing.' }
        { $_ -cin 'old capture revision','version' } { 'Release identity mismatch.' }
        { $_ -cin 'stale snapshot','wrong constraint','stale approval','04-stale.snapshot.json','06-constraint.snapshot.json' } {
            'Migration marker, protected outcome and constraint must agree with the stage.'
        }
        { $_ -cin 'string boolean','approved','guardVerified','writersDrained','lockHeld','migrationIdle','databaseMatched','imagesMatched' } {
            'Missing protected prerequisite.'
        }
        default { throw "Unregistered rejection case: $Name" }
    }
    if (![string]::Equals($Reason, $expected, [StringComparison]::Ordinal)) { throw "Unexpected rejection for $Name ($Reason)." }
}

function Get-RehearsalFixture {
    param([string]$Directory)
    $stages = [ordered]@{
        '01-pre'='BeforeMigration'; '02-abort'='VerifyUnapplied'; '03-staged'='BeforeStage'
        '04-stale'='ValidateRecovery'; '05-names'='PrepareRollback'; '06-constraint'='VerifyReader'
        '07-after'='PrepareRollback'; '08-reader'='VerifyReader'
    }
    $files = @(Get-ChildItem -LiteralPath $Directory -Filter '*.snapshot.json' -File)
    if ($files.Count -ne $stages.Count) { throw 'Incomplete snapshot inventory.' }
    foreach ($key in $stages.Keys) {
        $name = "$key.snapshot.json"
        if ($name -cnotin $files.Name) { throw 'Missing snapshot.' }
        $case = Get-Content -LiteralPath (Join-Path $Directory $name) -Raw | ConvertFrom-Json -AsHashtable
        $expected = $key -cnotin '04-stale','05-names','06-constraint'
        $state = if ($key -cin '01-pre','02-abort') { 'Unapplied' } else { 'Committed' }
        if ($case.accept -isnot [bool] -or $case.accept -ne $expected -or $case.stage -cne $stages[$key] -or
            $case.state -cne $state -or $case.overrides -isnot [System.Collections.IDictionary] -or
            $case.rows -isnot [array] -or !$case.overrides.Contains('constraintState') -or
            @($case.overrides.Keys | Where-Object { $_ -cnotin 'constraintState','protectedOutcome' }).Count) {
            throw 'Invalid fixture metadata.'
        }
        $case.name = $name
        $case
    }
}

function Assert-RehearsalCase {
    param([string]$Name, [string]$Stage, [string]$State, [string[]]$Rows, [bool]$Accept,
        [hashtable]$Overrides = @{}, [hashtable]$Pins = $plan, [hashtable]$Journal = $pending)
    $evidence = @{
        stage=$Stage; outcome=$State; protectedOutcome=$State; constraintState=$State
        approved=$true; lockHeld=$true; writersDrained=$true; guardVerified=$true
        databaseMatched=$true; imagesMatched=$true; migrationIdle=$true
        readerRevision=$plan.readerRevision; writerRevision=$plan.writerRevision
        readerSource=$plan.readerSource; writerSource=$plan.writerSource
    }
    foreach ($key in $Overrides.Keys) { $evidence[$key] = $Overrides[$key] }
    $reason = 'matched'
    try {
        $result = Test-WorkItem079Snapshot -Plan $Pins -Pending $Journal -Evidence $evidence -Stage $Stage -Ledger $Rows
        $matched = $true
    } catch {
        $reason = $_.Exception.Message
        $matched = $false
    }
    if ($matched -ne $Accept -or ($matched -and ($result.Deployable -or $result.Count -ne $Rows.Count))) {
        throw "Unexpected result for $Name ($reason)."
    }
    if (!$matched) { Assert-RejectionReason -Name $Name -Reason $reason }
    "PASS $Name matched=$matched $reason"
}

$base = 'c9e6f1952557062d8758a80cd0ed7d3a4cc089d8'
$reader = 'd80a99d18b332632289f51cab8bc7b35d48ae901'
$pull = '591fc1f5b6e20f3d46865211ddb31c38a84b7cdb'
$folder = 'src/Memory.Infrastructure/Sql/Migrations'
$objects = Get-WorkItem079GitText @('rev-parse','--path-format=absolute','--git-path','objects')
if ($env:GIT_OBJECT_DIRECTORY -or $env:GIT_ALTERNATE_OBJECT_DIRECTORIES) { throw 'Use an isolated checkout.' }
$temp = Join-Path ([IO.Path]::GetTempPath()) ('work-item-079-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $temp
try {
    $env:GIT_OBJECT_DIRECTORY = $temp
    $env:GIT_ALTERNATE_OBJECT_DIRECTORIES = $objects
    $tree = Get-WorkItem079GitText @('merge-tree','--write-tree',$base,$pull)
    $writer = ConvertTo-FixtureCommit $tree $reader
    $first = ConvertTo-FixtureRevision -Source $reader -Version '0.0.1-test' -Parent ''
    $last = ConvertTo-FixtureRevision -Source $writer -Version '0.0.2-test' -Parent $first
    $plan = @{
        target='targets/fixture';contract='fixture-v1';authority=$writer
        readerSource=$reader;writerSource=$writer;readerRevision=$first;writerRevision=$last
        readerVersion='0.0.1-test';writerVersion='0.0.2-test'
    }
    $pending = @{
        targetRevision=$last
        previous=@{sourceSha=$reader;revision=$last;version=$plan.readerVersion;baseline=$true}
        candidate=@{sourceSha=$writer;revision=$last;version=$plan.writerVersion;baseline=$false}
    }
    $old = (Get-WorkItem079GitText @('ls-tree','--name-only',"${reader}:$folder")).Split("`n")
    $new = (Get-WorkItem079GitText @('ls-tree','--name-only',"${writer}:$folder")).Split("`n")
    if ($old.Count -ne 82 -or $new.Count -ne 83) { throw 'Fixture drift.' }
    if ($ReceiptLab) {
        if ($PSBoundParameters.ContainsKey('FixtureDirectory')) { throw 'Choose only one fixture mode.' }
        Assert-WorkItem079Pair -Plan $plan -Pending $pending
        $initial = (Get-WorkItem079GitText @('show',"${reader}:$folder/044_project_work_item_definition_state.sql")).Split("`n")[35..40] -join "`n"
        $ddl = (Get-WorkItem079GitText @('show',"${writer}:$folder/079_project_work_item_in_development.sql")) + "`n"
        @{plan=$plan;old=$old;next=$new;initial=$initial;ddl=$ddl} |
            ConvertTo-Json -Depth 5 -Compress | node "$PSScriptRoot/WorkItem079.ReceiptLab.cjs"
        if ($LASTEXITCODE) { throw 'Receipt lab failed.' }
        return
    }
    if ($PSBoundParameters.ContainsKey('FixtureDirectory')) {
        foreach ($case in (Get-RehearsalFixture -Directory $FixtureDirectory)) {
            Assert-RehearsalCase -Name $case.name -Stage $case.stage -State $case.state -Rows $case.rows -Accept $case.accept -Overrides $case.overrides
        }
        return
    }
    Assert-RehearsalCase -Name 'old' -Stage BeforeMigration -State Unapplied -Rows $old -Accept $true
    Assert-RehearsalCase -Name 'abort' -Stage VerifyUnapplied -State Unapplied -Rows $old -Accept $true
    foreach ($stage in 'BeforeStage','ValidateRecovery','BeforeApply','VerifyWriter','PrepareRollback','VerifyReader','RetainedRestart') {
        Assert-RehearsalCase -Name $stage -Stage $stage -State Committed -Rows $new -Accept $true
    }
    foreach ($flag in 'approved','guardVerified','writersDrained','lockHeld','migrationIdle','databaseMatched','imagesMatched') {
        Assert-RehearsalCase -Name $flag -Stage BeforeStage -State Committed -Rows $new -Accept $false -Overrides @{$flag=$false}
    }
    Assert-RehearsalCase -Name 'string boolean' -Stage BeforeStage -State Committed -Rows $new -Accept $false -Overrides @{approved='false'}
    Assert-RehearsalCase -Name 'interrupted' -Stage ValidateRecovery -State Unknown -Rows $old -Accept $false
    Assert-RehearsalCase -Name 'ledger rewind' -Stage VerifyReader -State Committed -Rows $old -Accept $false
    Assert-RehearsalCase -Name 'stale snapshot' -Stage RetainedRestart -State Unapplied -Rows $old -Accept $false
    Assert-RehearsalCase -Name 'wrong constraint' -Stage PrepareRollback -State Committed -Rows $new -Accept $false -Overrides @{constraintState='Unapplied'}
    Assert-RehearsalCase -Name 'stale approval' -Stage BeforeMigration -State Unapplied -Rows $old -Accept $false -Overrides @{protectedOutcome='Committed'}
    Assert-RehearsalCase -Name 'wrong revision' -Stage BeforeApply -State Committed -Rows $new -Accept $false -Overrides @{writerRevision=$first}
    $wrong = $new.Clone()
    $wrong[-1] = $new[-2]
    Assert-RehearsalCase -Name 'duplicate' -Stage VerifyWriter -State Committed -Rows $wrong -Accept $false
    $other = $plan.Clone()
    $other.authority = $reader
    Assert-RehearsalCase -Name 'authority behind' -Stage BeforeMigration -State Unapplied -Rows $old -Accept $false -Overrides @{} -Pins $other
    $bad = $pending.Clone()
    $bad.previous = $pending.previous.Clone()
    $bad.previous.revision = $first
    Assert-RehearsalCase -Name 'old capture revision' -Stage BeforeMigration -State Unapplied -Rows $old -Accept $false -Overrides @{} -Pins $plan -Journal $bad
    $bad.previous.revision = $last
    $bad.previous.version = '0.0.3-test'
    Assert-RehearsalCase -Name 'version' -Stage BeforeMigration -State Unapplied -Rows $old -Accept $false -Overrides @{} -Pins $plan -Journal $bad
    foreach ($variant in 'wrong ancestry','wrong blob') {
        if ($variant -eq 'wrong ancestry') {
            $otherSource = ConvertTo-FixtureCommit $tree $base
        } else {
            $index = Join-Path $temp 'test-index'
            $beforeIndex = $env:GIT_INDEX_FILE
            try {
                $env:GIT_INDEX_FILE = $index
                $null = Get-WorkItem079GitText @('read-tree',$tree)
                $blob = Get-WorkItem079GitText @('rev-parse',"${reader}:$folder/079_activity_projection_schedule.sql")
                $null = Get-WorkItem079GitText @('update-index','--cacheinfo',"100644,$blob,$folder/079_project_work_item_in_development.sql")
                $otherSource = ConvertTo-FixtureCommit (Get-WorkItem079GitText @('write-tree')) $reader
            } finally { $env:GIT_INDEX_FILE = $beforeIndex }
        }
        $other = $plan.Clone()
        $other.authority = $other.writerSource = $otherSource
        $other.writerRevision = ConvertTo-FixtureRevision -Source $otherSource -Version $plan.writerVersion -Parent $first
        $bad = @{
            targetRevision=$other.writerRevision
            previous=$pending.previous.Clone()
            candidate=$pending.candidate.Clone()
        }
        $bad.previous.revision = $bad.candidate.revision = $other.writerRevision
        $bad.candidate.sourceSha = $otherSource
        Assert-RehearsalCase -Name $variant -Stage BeforeMigration -State Unapplied -Rows $old -Accept $false -Overrides @{writerSource=$otherSource;writerRevision=$other.writerRevision} -Pins $other -Journal $bad
    }
} finally {
    $env:GIT_OBJECT_DIRECTORY = $null
    $env:GIT_ALTERNATE_OBJECT_DIRECTORIES = $null
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ($resolved -ne $temp -or (Split-Path $resolved -Leaf) -cnotmatch '^work-item-079-[0-9a-f]{32}$') { throw 'Unexpected temporary path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
