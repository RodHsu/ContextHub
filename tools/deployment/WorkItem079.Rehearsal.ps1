#requires -Version 7.4
# Offline comparison only. Never use a rehearsal result as deployment authority.
Set-StrictMode -Version Latest

function Get-WorkItem079GitText {
    param([string[]]$Arguments)
    $lines = & git --no-replace-objects @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'Expected Git object or ancestry is missing.' }
    return $lines -join "`n"
}

function Assert-WorkItem079Pair {
    param(
        [Parameter(Mandatory)][System.Collections.IDictionary]$Plan,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Pending
    )
    # The plan represents separately pinned input, not a field from the transaction.
    foreach ($key in 'readerSource','writerSource','readerRevision','writerRevision','authority') {
        if ($Plan[$key] -isnot [string] -or $Plan[$key] -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Invalid release pin.' }
    }
    if ($Plan['target'] -isnot [string] -or $Plan['target'] -cnotmatch '\Atargets/[a-z0-9-]+\z' -or
        $Plan['contract'] -isnot [string] -or [string]::IsNullOrWhiteSpace($Plan.contract) -or
        $Pending['targetRevision'] -isnot [string] -or $Pending.targetRevision -cne $Plan.writerRevision) {
        throw 'Unexpected promotion target.'
    }
    $trees = @{
        reader = 'f5c33577574de1099427ad89268c816110a3fbf7'
        writer = '004514606c9cd17811ede1dacba90f22c6bf932b'
    }
    $migrations = 'src/Memory.Infrastructure/Sql/Migrations'
    foreach ($role in 'reader','writer') {
        $source = $Plan[$role + 'Source']
        $revision = $Plan[$role + 'Revision']
        $version = $Plan[$role + 'Version']
        $release = if ($role -eq 'reader') { $Pending.previous } else { $Pending.candidate }
        if ($release -isnot [System.Collections.IDictionary] -or $version -isnot [string] -or
            $version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+(?:-[a-zA-Z0-9.-]{1,36})?\z' -or
            $release.sourceSha -isnot [string] -or $release.sourceSha -cne $source -or
            $release.revision -isnot [string] -or $release.revision -cne $Plan.writerRevision -or
            $release.version -isnot [string] -or $release.version -cne $version -or
            $release.baseline -isnot [bool] -or $release.baseline -ne ($role -eq 'reader')) {
            throw 'Release identity mismatch.'
        }
        if ((Get-WorkItem079GitText @('cat-file','-t',$source)) -cne 'commit' -or
            (Get-WorkItem079GitText @('cat-file','-t',$revision)) -cne 'commit' -or
            (Get-WorkItem079GitText @('rev-parse',"$source^{tree}")) -cne $trees[$role]) {
            throw 'Unexpected release source tree.'
        }
        $promotion = Get-WorkItem079GitText @('show',"${revision}:promotion.json") | ConvertFrom-Json -AsHashtable -ErrorAction Stop
        foreach ($key in 'target','rollbackContract','sourceSha','version') {
            if ($promotion[$key] -isnot [string]) { throw 'Malformed promotion.' }
        }
        if ($promotion.target -cne $Plan.target -or $promotion.rollbackContract -cne $Plan.contract -or
            $promotion.sourceSha -cne $source -or $promotion.version -cne $version) {
            throw 'Promotion identity mismatch.'
        }
    }
    if ($Plan.readerVersion -ceq $Plan.writerVersion -or
        (Get-WorkItem079GitText @('rev-parse',"$($Plan.writerRevision)^1")) -cne $Plan.readerRevision -or
        (Get-WorkItem079GitText @('cat-file','-t',$Plan.authority)) -cne 'commit') { throw 'Invalid revision lineage.' }
    $null = Get-WorkItem079GitText @('merge-base','--is-ancestor','c9e6f1952557062d8758a80cd0ed7d3a4cc089d8',$Plan.readerSource)
    $null = Get-WorkItem079GitText @('merge-base','--is-ancestor',$Plan.readerSource,$Plan.writerSource)
    $null = Get-WorkItem079GitText @('merge-base','--is-ancestor',$Plan.writerSource,$Plan.authority)
    $added = "$migrations/079_project_work_item_in_development.sql"
    if ((Get-WorkItem079GitText @('rev-parse',"$($Plan.readerSource):$migrations")) -cne '610afa11ed278993f9a0d298df8f771f39dbb320' -or
        (Get-WorkItem079GitText @('rev-parse',"$($Plan.writerSource):$migrations")) -cne '0df97dc2574bb54326acca1c98ec740b4e3061a1' -or
        (Get-WorkItem079GitText @('rev-parse',"$($Plan.writerSource):$added")) -cne 'ce500ff9d5f583716a0f072f977e4682f37f7b6e' -or
        (Get-WorkItem079GitText @('diff','--name-status',$Plan.readerSource,$Plan.writerSource,'--',$migrations)) -cne "A`t$added") {
        throw 'Unapproved migration delta.'
    }
}

function Test-WorkItem079Snapshot {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][System.Collections.IDictionary]$Plan,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Pending,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Evidence,
        [Parameter(Mandatory)][string]$Stage,
        [Parameter(Mandatory)][string[]]$Ledger
    )
    Assert-WorkItem079Pair $Plan $Pending
    # Evidence is a model of independently verified prerequisites. No entry point
    # here can acquire a fence, issue permission, or invoke Docker or a deployment.
    foreach ($key in 'approved','lockHeld','writersDrained','guardVerified','migrationIdle','databaseMatched','imagesMatched') {
        if ($Evidence[$key] -isnot [bool] -or !$Evidence[$key]) { throw 'Missing protected prerequisite.' }
    }
    foreach ($key in 'readerRevision','writerRevision','readerSource','writerSource') {
        if ($Evidence[$key] -isnot [string] -or $Evidence[$key] -cne $Plan[$key]) { throw 'Evidence mismatch.' }
    }
    if ($Evidence['stage'] -isnot [string] -or $Evidence.stage -cne $Stage -or
        $Evidence['outcome'] -isnot [string] -or $Evidence.outcome -cnotin 'Unapplied','Committed') {
        throw 'Unknown or interrupted transition.'
    }
    if ($Stage -cnotin 'BeforeMigration','VerifyUnapplied','BeforeStage','ValidateRecovery','BeforeApply','VerifyWriter','PrepareRollback','VerifyReader','RetainedRestart') {
        throw 'Unknown stage.'
    }
    # Complete the migration before staging. Recovery from Staging can skip
    # PrepareRollback, so ValidateRecovery must require the committed schema too.
    $committed = $Stage -cnotin 'BeforeMigration','VerifyUnapplied'
    $expectedState = if ($committed) { 'Committed' } else { 'Unapplied' }
    if ($Evidence.outcome -cne $expectedState -or $Evidence['protectedOutcome'] -isnot [string] -or
        $Evidence.protectedOutcome -cne $expectedState -or $Evidence['constraintState'] -isnot [string] -or
        $Evidence.constraintState -cne $expectedState) {
        throw 'Migration marker, protected outcome and constraint must agree with the stage.'
    }
    # A retained binary does not imply that the schema was downgraded.
    $source = if ($committed) { $Plan.writerSource } else { $Plan.readerSource }
    $expected = Get-WorkItem079GitText @('ls-tree','--name-only',"${source}:src/Memory.Infrastructure/Sql/Migrations")
    $names = $expected.Split("`n")
    if ($Ledger.Count -ne $names.Count) { throw 'Unexpected migration count.' }
    for ($i = 0; $i -lt $names.Count; $i++) {
        if (![string]::Equals($Ledger[$i], $names[$i], [StringComparison]::Ordinal)) { throw 'Unexpected migration name.' }
    }
    [pscustomobject]@{ Stage = $Stage; ExpectedSchemaSource = $source; Count = $Ledger.Count; Deployable = $false }
}
