#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EvidencePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$counterNames = @("totalCount", "unresolvedHumanDecisionCount", "resolvedHumanDecisionCount",
    "newlyResolvedCount", "reopenedCount", "unchangedCount")
$promotionStatuses = @("Pending", "Promoted", "Skipped", "Failed", "Deferred", "RequiresUserDecision", "HostBlocked")
$reconcileOutcomes = @("ResolvedWithoutDelete", "ResolvedAlreadyArchived", "ResolvedRejectedProposal", "ResolvedAppliedProposal")

function Get-EvidenceId {
    param($Value, [string]$Label)

    $id = [guid]::Empty
    if ($Value -isnot [string] -or -not [guid]::TryParseExact($Value, "D", [ref]$id) -or $id -eq [guid]::Empty) {
        throw "$Label requires a non-empty UUID."
    }
    return $id
}

function Get-PreviewStatus {
    param($Value)

    # REST may serialize the domain enum as a number. MCP uses names.
    if (($Value -is [int] -or $Value -is [long]) -and $Value -ge 0 -and $Value -lt $promotionStatuses.Count) {
        return $promotionStatuses[$Value]
    }
    if ($Value -is [string] -and $Value -cin $promotionStatuses) {
        return $Value
    }
    throw "A preview item has an invalid status."
}

function Read-AdjudicationInventory {
    param($Pages, [string]$ProjectId, [string]$RunId, [string]$Label)

    if ($Pages -isnot [array] -or $Pages.Count -eq 0) {
        throw "$Label requires a nonempty array of guarded preview pages."
    }
    $items = [System.Collections.Generic.Dictionary[guid, object]]::new()
    $counts = @{}
    $token = $null
    $offset = 0
    for ($i = 0; $i -lt $Pages.Count; $i++) {
        $page = $Pages[$i]
        if ($page -isnot [System.Collections.IDictionary] -or
            $page["projectId"] -cne $ProjectId -or $page["counterGovernanceRunId"] -cne $RunId) {
            throw "$Label page project or run does not match."
        }
        if ($page["inventoryToken"] -cnotmatch '^[a-f0-9]{64}$' -or
            ($i -gt 0 -and $page["inventoryToken"] -cne $token)) {
            throw "$Label inventory token is missing or changed."
        }
        $token = $page["inventoryToken"]
        foreach ($name in $counterNames) {
            $value = $page[$name]
            if (($value -isnot [int] -and $value -isnot [long]) -or $value -lt 0 -or
                ($i -gt 0 -and $value -ne $counts[$name])) {
                throw "$Label inventory counters are invalid or changed."
            }
            $counts[$name] = $value
        }
        if (($page["offset"] -isnot [int] -and $page["offset"] -isnot [long]) -or
            $page["offset"] -ne $offset -or $page["items"] -isnot [array] -or $page["items"].Count -gt 200) {
            throw "$Label inventory page offsets or size are invalid."
        }
        foreach ($candidate in $page["items"]) {
            if ($candidate -isnot [System.Collections.IDictionary] -or $candidate["projectId"] -cne $ProjectId -or
                $candidate["evidenceToken"] -cnotmatch '^[a-f0-9]{64}$' -or
                $candidate["evidenceFingerprint"] -cnotmatch '^[a-f0-9]{64}$' -or
                $candidate["canReconcile"] -isnot [bool] -or
                $candidate["classification"] -isnot [string] -or [string]::IsNullOrWhiteSpace($candidate["classification"])) {
                throw "$Label inventory item evidence is invalid."
            }
            $id = Get-EvidenceId $candidate["insightId"] "$Label inventory item"
            $status = Get-PreviewStatus $candidate["status"]
            if (-not $items.TryAdd($id, @{ Raw = $candidate; Status = $status })) {
                throw "$Label inventory contains a duplicate insight."
            }
        }
        $offset += $page["items"].Count
        $more = $offset -lt $counts["totalCount"]
        if ($offset -gt $counts["totalCount"] -or $page["hasMore"] -isnot [bool] -or
            $page["hasMore"] -ne $more -or ($more -and $page["items"].Count -eq 0) -or
            $more -ne ($i -lt $Pages.Count - 1)) {
            throw "$Label inventory does not form a complete page sequence."
        }
    }
    $requiresDecision = @($items.Values | Where-Object { $_.Status -ceq "RequiresUserDecision" }).Count
    $terminal = @($items.Values | Where-Object { $_.Status -cin @("Promoted", "Skipped") }).Count
    $resolved = @($items.Values | Where-Object { $_.Raw["classification"] -ceq "ResolvedHumanDecision" }).Count
    if ($counts["unresolvedHumanDecisionCount"] -ne $requiresDecision -or
        $counts["resolvedHumanDecisionCount"] -lt $resolved -or $counts["resolvedHumanDecisionCount"] -gt $terminal -or
        $counts["unchangedCount"] -gt $items.Count) {
        throw "$Label inventory counters do not match the reported items."
    }
    return @{ Items = $items; Counts = $counts }
}

function Assert-ReconcileReceipt {
    param($Receipt, $Request, $Candidate, [bool]$Replay)

    if ($Receipt -isnot [System.Collections.IDictionary] -or
        (Get-EvidenceId $Receipt["operationId"] "Receipt operation") -ne $Request.OperationId -or
        (Get-EvidenceId $Receipt["insightId"] "Receipt insight") -ne $Request.InsightId -or
        $Receipt["projectId"] -cne $Request.ProjectId -or $Receipt["governanceRunId"] -cne $Request.RunId -or
        $Receipt["action"] -cne "Reconcile" -or $Receipt["outcome"] -cne $Candidate.Raw["classification"] -or
        $Receipt["previousStatus"] -cne $Candidate.Status -or $Receipt["resultStatus"] -cne "Skipped" -or
        $Receipt["reason"] -cne $Request.Reason -or
        $Receipt["evidenceFingerprint"] -cne $Candidate.Raw["evidenceFingerprint"] -or
        $Receipt["isReplay"] -isnot [bool] -or $Receipt["isReplay"] -ne $Replay) {
        throw "The committed receipt does not match the operation and preview evidence."
    }
    $timestamp = $Receipt["createdAt"]
    if ($timestamp -is [datetimeoffset] -or ($timestamp -is [datetime] -and $timestamp.Kind -ne [DateTimeKind]::Unspecified)) {
        return [datetimeoffset]$timestamp
    }
    $createdAt = [datetimeoffset]::MinValue
    if ($timestamp -isnot [string] -or $timestamp -cnotmatch '(Z|[+-][0-9]{2}:[0-9]{2})$' -or
        -not [datetimeoffset]::TryParse($timestamp, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::None, [ref]$createdAt)) {
        throw "The committed receipt timestamp is invalid."
    }
    return $createdAt
}

$bundle = Get-Content -LiteralPath $EvidencePath -Raw | ConvertFrom-Json -AsHashtable
if ($bundle -isnot [System.Collections.IDictionary] -or
    $bundle["projectId"] -isnot [string] -or [string]::IsNullOrWhiteSpace($bundle["projectId"]) -or
    $bundle["governanceRunId"] -isnot [string] -or [string]::IsNullOrWhiteSpace($bundle["governanceRunId"])) {
    throw "An explicit projectId and governanceRunId are required."
}
$projectId = $bundle["projectId"]
$runId = $bundle["governanceRunId"]
$before = Read-AdjudicationInventory -Pages $bundle["before"] -ProjectId $projectId -RunId $runId -Label "Before"
$after = if ($null -ne $bundle["after"]) {
    Read-AdjudicationInventory -Pages $bundle["after"] -ProjectId $projectId -RunId $runId -Label "After"
}

$operations = $bundle["operations"]
if ($null -eq $operations) {
    $operations = @()
}
if ($operations -isnot [array]) {
    throw "Operations must be an array."
}

$operationIds = [System.Collections.Generic.HashSet[guid]]::new()
$insightIds = [System.Collections.Generic.HashSet[guid]]::new()
$matchedCount = 0
$replayCount = 0
$currentResolvedCount = 0
foreach ($operation in $operations) {
    if ($operation -isnot [System.Collections.IDictionary] -or $operation["request"] -isnot [System.Collections.IDictionary]) {
        throw "Each operation must include its original request."
    }
    $request = $operation["request"]
    $operationId = Get-EvidenceId $request["operationId"] "Request operation"
    $insightId = Get-EvidenceId $request["insightId"] "Request insight"
    $action = $request["action"]
    if ($request["projectId"] -cne $projectId -or $request["governanceRunId"] -cne $runId -or
        ($action -cne "Reconcile" -and -not (($action -is [int] -or $action -is [long]) -and $action -eq 2)) -or
        $request["reason"] -isnot [string] -or [string]::IsNullOrWhiteSpace($request["reason"])) {
        throw "The original Reconcile request does not match the project or run."
    }
    if (-not $operationIds.Add($operationId) -or -not $insightIds.Add($insightId)) {
        throw "Duplicate operation or insight in the reconciliation evidence."
    }
    if (-not $before.Items.ContainsKey($insightId)) {
        throw "The request targets an insight outside the baseline inventory."
    }
    $candidate = $before.Items[$insightId]
    if (-not $candidate.Raw["canReconcile"] -or $candidate.Raw["classification"] -cnotin $reconcileOutcomes -or
        $candidate.Status -cnotin @("Deferred", "Failed", "RequiresUserDecision") -or
        $request["expectedEvidenceToken"] -cne $candidate.Raw["evidenceToken"]) {
        throw "The original request lacks eligible, exact preview evidence."
    }

    $lookup = $operation["receiptLookup"]
    if ($null -eq $lookup) {
        if ($null -ne $operation["replayReceipt"]) {
            throw "Replay evidence requires a found receipt lookup."
        }
        continue
    }
    if ($lookup -isnot [System.Collections.IDictionary] -or $lookup["found"] -isnot [bool] -or
        (Get-EvidenceId $lookup["operationId"] "Lookup operation") -ne $operationId) {
        throw "The receipt lookup does not match the original operation."
    }
    if (-not $lookup["found"]) {
        if ($null -ne $lookup["receipt"] -or $null -ne $operation["replayReceipt"]) {
            throw "An unresolved lookup cannot contain receipt or replay evidence."
        }
        continue
    }
    $requestEvidence = @{
        OperationId = $operationId; InsightId = $insightId; ProjectId = $projectId; RunId = $runId; Reason = $request["reason"].Trim()
    }
    $time = Assert-ReconcileReceipt -Receipt $lookup["receipt"] -Request $requestEvidence -Candidate $candidate -Replay $false
    $matchedCount++
    if ($null -ne $operation["replayReceipt"]) {
        $replayedAt = Assert-ReconcileReceipt -Receipt $operation["replayReceipt"] -Request $requestEvidence -Candidate $candidate -Replay $true
        if ($replayedAt -ne $time) {
            throw "Replay does not preserve the original receipt timestamp."
        }
        $replayCount++
    }
    if ($null -ne $after -and $after.Items.ContainsKey($insightId) -and
        $after.Items[$insightId].Status -ceq "Skipped" -and
        $after.Items[$insightId].Raw["classification"] -ceq "ResolvedHumanDecision") {
        $currentResolvedCount++
    }
}

$hasAllReceipts = $operations.Count -gt 0 -and $matchedCount -eq $operations.Count
$hasCounterMatch = $hasAllReceipts -and $null -ne $after -and
    $currentResolvedCount -eq $matchedCount -and
    ($after.Counts["newlyResolvedCount"] - $before.Counts["newlyResolvedCount"]) -eq $matchedCount -and
    $after.Counts["reopenedCount"] -eq $before.Counts["reopenedCount"]

[ordered]@{
    projectId = $projectId
    governanceRunId = $runId
    beforeInventory = "Verified"
    afterInventory = if ($null -ne $after) { "Verified" } else { "Unproven" }
    baselineCount = $before.Items.Count
    finalCount = if ($null -ne $after) { $after.Items.Count } else { $null }
    addedCount = if ($null -ne $after) { @($after.Items.Keys | Where-Object { -not $before.Items.ContainsKey($_) }).Count } else { $null }
    removedCount = if ($null -ne $after) { @($before.Items.Keys | Where-Object { -not $after.Items.ContainsKey($_) }).Count } else { $null }
    submittedOperations = $operations.Count
    matchedReceipts = $matchedCount
    matchedReplays = $replayCount
    currentlyResolvedOperations = $currentResolvedCount
    operationReceipts = if ($hasAllReceipts) { "Verified" } else { "Unproven" }
    exactReplay = if ($hasAllReceipts -and $replayCount -eq $matchedCount) { "Verified" } else { "Unproven" }
    scopedCounterReconciliation = if ($hasCounterMatch) { "Verified" } else { "Unproven" }
    fullHistoricalReconciliation = "Unproven"
    freshScheduledHostAcceptance = "Unproven"
} | ConvertTo-Json
