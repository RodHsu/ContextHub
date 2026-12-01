#Requires -Version 7.0
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$verifier = Join-Path $PSScriptRoot "verify-conversation-adjudication-evidence.ps1"
$fixturePath = [IO.Path]::GetTempFileName()

function Get-EvidenceFixture {
    $project = "AdjudicationFixture"
    $run = "adjudication-fixture"
    $target = "11111111-1234-4321-8765-111111111111"
    $blocked = "22222222-1234-4321-8765-222222222222"
    $operation = "33333333-1234-4321-8765-333333333333"
    $candidate = @{
        insightId = $target; projectId = $project; status = "RequiresUserDecision"; canReconcile = $true
        evidenceToken = "1" * 64; evidenceFingerprint = "2" * 64; classification = "ResolvedWithoutDelete"
    }
    $blockedCandidate = @{
        insightId = $blocked; projectId = $project; status = 6; canReconcile = $false
        evidenceToken = "3" * 64; evidenceFingerprint = "4" * 64; classification = "HostBlocked"
    }
    $beforePage = @{
        projectId = $project; counterGovernanceRunId = $run; inventoryToken = "5" * 64
        totalCount = 2; unresolvedHumanDecisionCount = 1; resolvedHumanDecisionCount = 0
        newlyResolvedCount = 0; reopenedCount = 0; unchangedCount = 2
    }
    $firstPage = $beforePage + @{ offset = 0; hasMore = $true; items = @($candidate) }
    $secondPage = $beforePage + @{ offset = 1; hasMore = $false; items = @($blockedCandidate) }
    $current = $candidate.Clone()
    $current.status = "Skipped"
    $current.evidenceToken = "6" * 64
    $current.classification = "ResolvedHumanDecision"
    $current.canReconcile = $false

    $receipt = @{
        operationId = $operation; insightId = $target; projectId = $project; governanceRunId = $run
        action = "Reconcile"; outcome = "ResolvedWithoutDelete"; previousStatus = "RequiresUserDecision"; resultStatus = "Skipped"
        reason = "Fixture archive evidence"; evidenceFingerprint = $candidate.evidenceFingerprint
        createdAt = "2026-01-01T01:00:00.100000+00:00"; isReplay = $false
    }
    $replay = $receipt.Clone()
    $replay.isReplay = $true
    return @{
        projectId = $project
        governanceRunId = $run
        before = @($firstPage, $secondPage)
        after = @(@{
                projectId = $project; counterGovernanceRunId = $run; inventoryToken = "7" * 64
                totalCount = 2; unresolvedHumanDecisionCount = 0; resolvedHumanDecisionCount = 1
                newlyResolvedCount = 1; reopenedCount = 0; unchangedCount = 1
                offset = 0; hasMore = $false; items = @($current, $blockedCandidate.Clone())
            })
        operations = @(@{
                request = @{
                    operationId = $operation; insightId = $target; projectId = $project; governanceRunId = $run
                    action = 2; expectedEvidenceToken = $candidate.evidenceToken; reason = " Fixture archive evidence "
                }
                receiptLookup = @{ operationId = $operation; found = $true; receipt = $receipt }
                replayReceipt = $replay
            })
    }
}

function Invoke-EvidenceFixture {
    param([hashtable]$Evidence)

    $Evidence | ConvertTo-Json -Depth 14 -Compress | Set-Content -LiteralPath $fixturePath -Encoding utf8NoBOM
    return (& $verifier -EvidencePath $fixturePath | ConvertFrom-Json -AsHashtable)
}

function Assert-RejectedFixture {
    param([string]$Name, [scriptblock]$Change, [string]$ErrorPattern)

    $evidence = Get-EvidenceFixture
    & $Change $evidence
    try {
        $null = Invoke-EvidenceFixture $evidence
    }
    catch {
        if ($_.Exception.Message -like $ErrorPattern) {
            return
        }
        throw "Fixture '$Name' failed for the wrong reason. $($_.Exception.Message)"
    }
    throw "Fixture '$Name' was unexpectedly accepted."
}

try {
    $fixture = Get-EvidenceFixture
    $complete = Invoke-EvidenceFixture $fixture
    if ($complete.baselineCount -ne 2 -or $complete.finalCount -ne 2 -or $complete.matchedReceipts -ne 1 -or
        $complete.currentlyResolvedOperations -ne 1 -or $complete.operationReceipts -ne "Verified" -or
        $complete.exactReplay -ne "Verified" -or $complete.scopedCounterReconciliation -ne "Verified" -or
        $complete.fullHistoricalReconciliation -ne "Unproven" -or $complete.freshScheduledHostAcceptance -ne "Unproven") {
        throw "Complete scoped fixture did not verify while retaining its production gates."
    }

    $partial = Get-EvidenceFixture
    $partial.Remove("after")
    $partial.operations[0].Remove("replayReceipt")
    $partial.operations[0].receiptLookup.found = $false
    $partial.operations[0].receiptLookup.receipt = $null
    $unknown = Invoke-EvidenceFixture $partial
    if ($unknown.afterInventory -ne "Unproven" -or $unknown.operationReceipts -ne "Unproven" -or
        $unknown.scopedCounterReconciliation -ne "Unproven" -or $unknown.matchedReceipts -ne 0) {
        throw "A 'not found' lookup did not remain unproven."
    }

    $concurrent = Get-EvidenceFixture
    $concurrent.after[0].newlyResolvedCount = 2
    $mismatch = Invoke-EvidenceFixture $concurrent
    if ($mismatch.operationReceipts -ne "Verified" -or $mismatch.scopedCounterReconciliation -ne "Unproven") {
        throw "An unattributed counter transition was accepted as completely reconciled."
    }

    Assert-RejectedFixture -Name "missing page" -Change { param($b) $b.before = @($b.before[0]) } -ErrorPattern "*complete page sequence*"
    Assert-RejectedFixture -Name "noncontiguous offset" -Change { param($b) $b.before[1].offset = 2 } -ErrorPattern "*offsets or size*"
    Assert-RejectedFixture -Name "duplicate insight" -Change {
        param($b) $b.before[1].items[0].insightId = $b.before[0].items[0].insightId
    } -ErrorPattern "*duplicate insight*"
    Assert-RejectedFixture -Name "changed token" -Change {
        param($b) $b.before[1].inventoryToken = "f" * 64
    } -ErrorPattern "*token is missing or changed*"
    Assert-RejectedFixture -Name "changed counters" -Change {
        param($b) $b.before[1].unchangedCount = 1
    } -ErrorPattern "*counters are invalid or changed*"
    Assert-RejectedFixture -Name "mixed project" -Change { param($b) $b.before[1].projectId = "OtherProject" } -ErrorPattern "*page project or run*"
    Assert-RejectedFixture -Name "mixed run" -Change { param($b) $b.before[1].counterGovernanceRunId = "other-run" } -ErrorPattern "*page project or run*"
    Assert-RejectedFixture -Name "wrong receipt operation" -Change {
        param($b) $b.operations[0].receiptLookup.receipt.operationId = $b.before[0].items[0].insightId
    } -ErrorPattern "*receipt does not match*"
    Assert-RejectedFixture -Name "wrong receipt run" -Change {
        param($b) $b.operations[0].receiptLookup.receipt.governanceRunId = "other-run"
    } -ErrorPattern "*receipt does not match*"
    Assert-RejectedFixture -Name "wrong receipt fingerprint" -Change {
        param($b) $b.operations[0].receiptLookup.receipt.evidenceFingerprint = "f" * 64
    } -ErrorPattern "*receipt does not match*"
    Assert-RejectedFixture -Name "wrong request token" -Change {
        param($b) $b.operations[0].request.expectedEvidenceToken = "f" * 64
    } -ErrorPattern "*eligible, exact preview*"
    Assert-RejectedFixture -Name "host-blocked candidate" -Change {
        param($b)
        $b.operations[0].request.insightId = $b.before[1].items[0].insightId
        $b.operations[0].request.expectedEvidenceToken = $b.before[1].items[0].evidenceToken
    } -ErrorPattern "*eligible, exact preview*"
    Assert-RejectedFixture -Name "timestamp changed by replay" -Change {
        param($b) $b.operations[0].replayReceipt.createdAt = "2026-01-01T01:00:00.200000+00:00"
    } -ErrorPattern "*Replay does not preserve*"
    Assert-RejectedFixture -Name "unknown with replay" -Change { param($b) $b.operations[0].receiptLookup.found = $false } -ErrorPattern "*unresolved lookup*"
    Assert-RejectedFixture -Name "wrong unresolved counter on all pages" -Change {
        param($b) $b.before | ForEach-Object { $_.unresolvedHumanDecisionCount = 0 }
    } -ErrorPattern "*counters do not match*"
    Assert-RejectedFixture -Name "resolved status omitted from counters" -Change {
        param($b) $b.after[0].resolvedHumanDecisionCount = 0
    } -ErrorPattern "*counters do not match*"

    [ordered]@{ passed = $true; positiveCases = 3; rejectedCases = 16 } | ConvertTo-Json -Compress
}
finally {
    Remove-Item -LiteralPath $fixturePath
}
