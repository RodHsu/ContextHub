#Requires -Version 7.4

function Get-TargetDeploymentResult {
    param([string]$Status, [AllowNull()][object]$TargetRevision, [string]$Stage, [AllowNull()][object]$FailureKind)

    [pscustomobject]@{ Status = $Status; TargetRevision = $TargetRevision; Stage = $Stage; FailureKind = $FailureKind }
}

function Get-TargetDeploymentStateTemplate {
    param(
        [AllowNull()][object]$TargetRevision,
        [AllowNull()][object]$Outcome,
        [AllowNull()][Collections.IDictionary]$LastGood,
        [AllowNull()][Collections.IDictionary]$PreviousGood
    )

    [ordered]@{
        schemaVersion = 1
        lastProcessedTargetRevision = $TargetRevision
        lastOutcome = $Outcome
        lastGood = $LastGood
        previousGood = $PreviousGood
        pending = $null
    }
}

function Get-TargetDeploymentState {
    param([string]$Path)

    if (-not [IO.File]::Exists($Path)) { return Get-TargetDeploymentStateTemplate $null $null }

    $state = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($Path)) -AsHashtable -ErrorAction Stop
    if ($state -isnot [Collections.IDictionary] -or $state.schemaVersion -ne 1 -or
        -not $state.Contains('lastProcessedTargetRevision') -or -not $state.Contains('lastOutcome') -or
        -not $state.Contains('pending') -or
        ($null -ne $state.lastProcessedTargetRevision -and $state.lastProcessedTargetRevision -isnot [string])) {
        throw 'TARGET_DEPLOYMENT_STATE_INVALID'
    }

    foreach ($name in @('lastGood', 'previousGood')) {
        $release = $state[$name]
        if ($null -ne $release -and ($release -isnot [Collections.IDictionary] -or $release.Count -eq 0)) {
            throw 'TARGET_DEPLOYMENT_SETTLED_RELEASE_INVALID'
        }
        if (-not $state.Contains($name)) { $state[$name] = $null }
    }

    $pending = $state.pending
    if ($null -ne $pending -and (
        $pending -isnot [Collections.IDictionary] -or $pending.phase -cnotin @('Staging', 'Applying', 'RollbackFailed', 'GatewayRehearsal') -or
        $pending.targetRevision -isnot [string] -or [string]::IsNullOrWhiteSpace($pending.targetRevision) -or
        $pending.previous -isnot [Collections.IDictionary] -or $pending.previous.Count -eq 0 -or
        $pending.candidate -isnot [Collections.IDictionary] -or $pending.candidate.Count -eq 0 -or
        ($null -ne $pending['failureKind'] -and $pending['failureKind'] -cnotin @('Timeout', 'Error')))) {
        throw 'TARGET_DEPLOYMENT_PENDING_INVALID'
    }
    return $state
}

function Write-TargetDeploymentState {
    param([string]$Path, [Collections.IDictionary]$State)

    $json = ConvertTo-Json -InputObject $State -Depth 64 -WarningAction Stop -ErrorAction Stop
    $temporary = "$Path.$([Guid]::NewGuid().ToString('N')).tmp"
    try {
        $file = [IO.FileStream]::new($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $bytes = [Text.Encoding]::UTF8.GetBytes($json)
            $file.Write($bytes, 0, $bytes.Length)
            $file.Flush($true)
        } finally {
            $file.Dispose()
        }
        [IO.File]::Move($temporary, $Path, $true)
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

function Invoke-TargetDeploymentRecordCallback {
    param([scriptblock]$Callback, [AllowNull()][object]$Argument, [switch]$AllowEmpty)

    $records = @(& $Callback $Argument 2>$null 3>$null 4>$null 5>$null 6>$null)
    if ($AllowEmpty -and ($records.Count -eq 0 -or ($records.Count -eq 1 -and $null -eq $records[0]))) {
        return $null
    }
    if ($records.Count -ne 1 -or
        ($records[0] -isnot [Collections.IDictionary] -and $records[0] -isnot [pscustomobject])) {
        throw 'TARGET_DEPLOYMENT_RECORD_INVALID'
    }

    $json = ConvertTo-Json -InputObject $records[0] -Depth 60 -WarningAction Stop -ErrorAction Stop
    $record = ConvertFrom-Json -InputObject $json -AsHashtable -ErrorAction Stop
    if ($record -isnot [Collections.IDictionary] -or $record.Count -eq 0) {
        throw 'TARGET_DEPLOYMENT_RECORD_EMPTY'
    }
    return $record
}

function Get-TargetDeploymentFailureKind {
    param([Exception]$Exception)

    while ($null -ne $Exception) {
        if ($Exception -is [TimeoutException]) { return 'Timeout' }
        $Exception = $Exception.InnerException
    }
    return 'Error'
}

function Get-TargetDeploymentPreApplyFailureKind {
    param([Exception]$Exception)

    if ((Get-TargetDeploymentFailureKind -Exception $Exception) -ceq 'Timeout') { return 'Timeout' }

    # Only fixed classifications leave the capture and retained-release verification stages.
    while ($null -ne $Exception) {
        switch -CaseSensitive -Regex ($Exception.Message) {
            '\A(Compose configuration changed during the deployment|Compose settings changed while candidate images were built)\.\z' { return 'ComposeConfigurationDrift' }
            '\A(General Gateway (bootstrap no longer matches the retained Primary|changed during capture)|The protected General Gateway did not return an owned slot and image)\.\z' { return 'GatewayObservationMismatch' }
            '\ATARGET_DEPLOYMENT_RECORD_(INVALID|EMPTY)\z' { return 'InvalidCaptureRecord' }
            '\ALive image identity check failed for [a-z0-9][a-z0-9_.-]*\.\z' { return 'LiveImageMismatch' }
            '\A(The unique worker is not healthy|The running worker mode differs from the release descriptor)\.\z' { return 'WorkerVerificationFailed' }
            '\A(The migration ledger differs from the locked production schema|The migration ledger does not match an approved governance schema|Production migration ledger did not match the accepted 057/058 boundary)\.\z' { return 'MigrationLedgerMismatch' }
        }
        $Exception = $Exception.InnerException
    }
    return 'Error'
}

function Test-GatewayRehearsalRequest {
    param([Collections.IDictionary]$Request)

    return $null -ne $Request -and $Request.Count -eq 3 -and
        $Request['id'] -is [string] -and $Request['id'] -cmatch '\A[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\z' -and
        $Request['id'] -cne [guid]::Empty.ToString('D') -and
        $Request['activeImage'] -is [string] -and $Request['retainedImage'] -is [string] -and
        $Request['activeImage'] -cmatch '\Asha256:[0-9a-f]{64}\z' -and
        $Request['retainedImage'] -cmatch '\Asha256:[0-9a-f]{64}\z' -and
        $Request['activeImage'] -cne $Request['retainedImage']
}

function Get-GatewayRehearsalReceipt {
    param([string]$Path, [Collections.IDictionary]$Request)

    if (![IO.File]::Exists($Path)) { return $null }
    $receipt = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($Path)) -AsHashtable
    if ($receipt -isnot [Collections.IDictionary] -or $receipt['schemaVersion'] -ne 1 -or
        $receipt['id'] -cne $Request.id -or $receipt['activeImage'] -cne $Request.activeImage -or
        $receipt['retainedImage'] -cne $Request.retainedImage -or
        $receipt['status'] -cnotin @('Rehearsed', 'RehearsalFailed', 'RehearsalRecovered') -or
        $receipt['targetRevision'] -isnot [string]) {
        throw 'TARGET_DEPLOYMENT_GATEWAY_REHEARSAL_RECEIPT_MISMATCH'
    }
    return $receipt
}

function Test-GatewayRehearsalPair {
    param([Collections.IDictionary]$State, [Collections.IDictionary]$Request)

    $active = $State.lastGood
    $retained = $State.previousGood
    return $null -ne $active -and $null -ne $retained -and
        $active['generalGateway'] -is [Collections.IDictionary] -and $retained['generalGateway'] -is [Collections.IDictionary] -and
        $active.generalGateway['slot'] -cin @('Primary', 'Secondary') -and
        $retained.generalGateway['slot'] -cin @('Primary', 'Secondary') -and
        $active.generalGateway.slot -cne $retained.generalGateway.slot -and
        $active.generalGateway['imageId'] -ceq $Request.activeImage -and
        $retained.generalGateway['imageId'] -ceq $Request.retainedImage
}

function Complete-TargetDeploymentGatewayRehearsal {
    param(
        [string]$Path, [Collections.IDictionary]$State, [scriptblock]$Verify,
        [scriptblock]$Validate, [scriptblock]$Switch, [string]$Status
    )

    $pending = $State.pending
    try {
        $request = $pending['rehearsal']
        if ($null -eq $Validate -or $null -eq $Switch -or $request -isnot [Collections.IDictionary] -or
            !(Test-GatewayRehearsalRequest $request) -or !(Test-GatewayRehearsalPair $State $request) -or
            $pending.previous['sourceSha'] -cne $State.lastGood['sourceSha'] -or
            $pending.candidate['sourceSha'] -cne $State.previousGood['sourceSha'] -or
            $pending.targetRevision -cne $State.lastProcessedTargetRevision) {
            throw 'TARGET_DEPLOYMENT_GATEWAY_REHEARSAL_RECOVERY_INVALID'
        }
        $receiptPath = "$Path.gateway-rehearsal-$($request.id).json"
        $receipt = Get-GatewayRehearsalReceipt $receiptPath $request
        if ($null -ne $receipt -and $receipt.targetRevision -cne $pending.targetRevision) {
            throw 'TARGET_DEPLOYMENT_GATEWAY_REHEARSAL_RECOVERY_RECEIPT_MISMATCH'
        }
        & $Validate $State.lastGood $State.previousGood $true *> $null
        & $Switch $State.lastGood $State.previousGood $true *> $null
        & $Verify $State.lastGood *> $null
        if ($null -eq $receipt) {
            $receipt = [ordered]@{
                schemaVersion = 1; id = $request.id; status = $Status
                activeImage = $request.activeImage; retainedImage = $request.retainedImage
                targetRevision = $pending.targetRevision; finishedAt = [DateTimeOffset]::UtcNow.ToString('o')
            }
            Write-TargetDeploymentState $receiptPath $receipt
        }
        $State.pending = $null
        Write-TargetDeploymentState $Path $State
        return Get-TargetDeploymentResult -Status $receipt.status -TargetRevision $receipt.targetRevision -Stage 'GatewayRehearsal'
    }
    catch {
        # Leave the pending record on disk. The next poll attempts only the same restoration.
        return Get-TargetDeploymentResult -Status 'RollbackFailed' -TargetRevision $pending.targetRevision `
            -Stage 'GatewayRehearsalRestore' -FailureKind (Get-TargetDeploymentFailureKind $_.Exception)
    }
}

function Invoke-TargetDeploymentGatewayRehearsal {
    param(
        [string]$Path, [Collections.IDictionary]$State, [Collections.IDictionary]$Request,
        [scriptblock]$Verify, [scriptblock]$Validate, [scriptblock]$Switch
    )

    try {
        if (!(Test-GatewayRehearsalRequest $Request) -or !$State.lastProcessedTargetRevision) {
            throw 'TARGET_DEPLOYMENT_GATEWAY_REHEARSAL_REQUEST_INVALID'
        }
        $receipt = Get-GatewayRehearsalReceipt "$Path.gateway-rehearsal-$($Request.id).json" $Request
        if ($null -ne $receipt) {
            return Get-TargetDeploymentResult -Status $receipt.status -TargetRevision $receipt.targetRevision -Stage 'GatewayRehearsal'
        }
        if ($null -eq $Validate -or $null -eq $Switch -or !(Test-GatewayRehearsalPair $State $Request)) {
            throw 'TARGET_DEPLOYMENT_GATEWAY_REHEARSAL_PAIR_INVALID'
        }
        & $Validate $State.lastGood $State.previousGood $false *> $null
        & $Verify $State.lastGood *> $null
        $State.pending = [ordered]@{
            phase = 'GatewayRehearsal'; targetRevision = $State.lastProcessedTargetRevision
            previous = $State.lastGood; candidate = $State.previousGood; rehearsal = $Request
        }
        Write-TargetDeploymentState $Path $State
    }
    catch {
        return Get-TargetDeploymentResult -Status 'Rejected' -TargetRevision $State.lastProcessedTargetRevision `
            -Stage 'GatewayRehearsalAdmission' -FailureKind (Get-TargetDeploymentFailureKind $_.Exception)
    }

    $status = 'Rehearsed'
    try { & $Switch $State.previousGood $State.lastGood $false *> $null }
    catch { $status = 'RehearsalFailed' }
    return Complete-TargetDeploymentGatewayRehearsal $Path $State $Verify $Validate $Switch $status
}

function Restore-TargetDeploymentRelease {
    param(
        [string]$StatePath,
        [Collections.IDictionary]$State,
        [scriptblock]$Apply,
        [scriptblock]$Verify,
        [scriptblock]$PrepareRollback,
        [scriptblock]$ValidateRecovery,
        [string]$Stage,
        [AllowNull()][object]$FailureKind,
        [switch]$Recovering
    )

    $pending = $State.pending
    $rollbackStage = $null
    if ($null -ne $ValidateRecovery) {
        try { & $ValidateRecovery $pending *> $null }
        catch { $rollbackStage = 'RollbackAdmission' }
    }
    if ($null -eq $rollbackStage -and $pending.phase -ceq 'Staging') {
        if ($null -eq $ValidateRecovery) {
            $rollbackStage = 'RollbackAdmission'
        } else {
            try {
                $State.pending = $null
                Write-TargetDeploymentState $StatePath $State
                return Get-TargetDeploymentResult -Status 'Busy' -TargetRevision $pending.targetRevision -Stage 'Stage' -FailureKind $FailureKind
            } catch {
                return Get-TargetDeploymentResult -Status 'RollbackFailed' -TargetRevision $pending.targetRevision -Stage 'StageJournal'
            }
        }
    }
    if ($null -eq $rollbackStage -and $null -ne $PrepareRollback) {
        try { & $PrepareRollback $pending *> $null }
        catch { $rollbackStage = 'RollbackPrepare' }
    }

    if ($null -eq $rollbackStage) {
        try { & $Apply $pending.previous *> $null }
        catch { $rollbackStage = 'RollbackApply' }

        try { & $Verify $pending.previous *> $null }
        catch { if ($null -eq $rollbackStage) { $rollbackStage = 'RollbackVerify' } }
    }

    if ($null -eq $rollbackStage) {
        $status = if ($Recovering) { 'Recovered' } else { 'RolledBack' }
        try {
            $settled = Get-TargetDeploymentStateTemplate -TargetRevision $pending.targetRevision -Outcome $status `
                -LastGood $pending.previous -PreviousGood $State.previousGood
            Write-TargetDeploymentState $StatePath $settled
            return Get-TargetDeploymentResult -Status $status -TargetRevision $pending.targetRevision -Stage $Stage -FailureKind $FailureKind
        } catch {
            $rollbackStage = 'RollbackFinalize'
        }
    }

    $pending.phase = 'RollbackFailed'
    $pending.failureStage = $Stage
    $pending.failureKind = $FailureKind
    $pending.rollbackStage = $rollbackStage
    try { Write-TargetDeploymentState $StatePath $State }
    catch {
        # The prior pending journal was committed before apply. If storage no longer accepts a write,
        # the durable pending entry still gates the next run on recovery.
        return Get-TargetDeploymentResult -Status 'RollbackFailed' -TargetRevision $pending.targetRevision -Stage 'RollbackJournalWrite' -FailureKind $FailureKind
    }
    return Get-TargetDeploymentResult -Status 'RollbackFailed' -TargetRevision $pending.targetRevision -Stage $rollbackStage -FailureKind $FailureKind
}

function Invoke-TargetDeploymentTransaction {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$StatePath,
        [Parameter(Mandatory)][scriptblock]$GetCandidate,
        [Parameter(Mandatory)][scriptblock]$Build,
        [Parameter(Mandatory)][scriptblock]$Capture,
        [Parameter(Mandatory)][scriptblock]$Apply,
        [Parameter(Mandatory)][scriptblock]$Verify,
        [scriptblock]$PrepareRollback,
        [scriptblock]$ValidateRecovery,
        [scriptblock]$StageRelease,
        [scriptblock]$ValidateState,
        [Collections.IDictionary]$GatewayRehearsal,
        [scriptblock]$ValidateGatewayRehearsal,
        [scriptblock]$RehearseGateway
    )

    $ErrorActionPreference = 'Stop'
    if ($null -ne $StageRelease -and $null -eq $ValidateRecovery) { throw 'TARGET_DEPLOYMENT_STAGE_RECOVERY_ADMISSION_REQUIRED' }
    if (-not [IO.Path]::IsPathFullyQualified($StatePath)) { throw 'TARGET_DEPLOYMENT_STATE_PATH_NOT_ABSOLUTE' }
    $path = [IO.Path]::GetFullPath($StatePath)
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))

    try {
        $lock = [IO.File]::Open("$path.lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch [IO.IOException] {
        $code = $_.Exception.HResult -band 0xffff
        if ($code -in @(32, 33) -or (-not $IsWindows -and $code -eq 11)) {
            return Get-TargetDeploymentResult -Status 'Busy' -TargetRevision $null -Stage 'Lock'
        }
        throw
    }

    try {
        try { $state = Get-TargetDeploymentState $path }
        catch { return Get-TargetDeploymentResult -Status 'RollbackFailed' -TargetRevision $null -Stage 'StateRead' }

        if ($null -ne $ValidateState) {
            try { & $ValidateState $state *> $null }
            catch {
                $revision = if ($null -ne $state.pending) { $state.pending.targetRevision } else { $null }
                return Get-TargetDeploymentResult -Status 'Rejected' -TargetRevision $revision -Stage 'Enrollment'
            }
        }

        if ($null -ne $state.pending) {
            if ($null -ne $GatewayRehearsal) {
                if ($state.pending.phase -cne 'GatewayRehearsal' -or
                    $state.pending['rehearsal'] -isnot [Collections.IDictionary] -or
                    $GatewayRehearsal['id'] -cne $state.pending.rehearsal.id) {
                    return Get-TargetDeploymentResult -Status 'Busy' -TargetRevision $state.pending.targetRevision `
                        -Stage 'GatewayRehearsalAdmission'
                }
                if (!(Test-GatewayRehearsalRequest $GatewayRehearsal) -or
                    $GatewayRehearsal.activeImage -cne $state.pending.rehearsal.activeImage -or
                    $GatewayRehearsal.retainedImage -cne $state.pending.rehearsal.retainedImage) {
                    return Get-TargetDeploymentResult -Status 'Rejected' -TargetRevision $state.pending.targetRevision `
                        -Stage 'GatewayRehearsalAdmission'
                }
            }
            if ($state.pending.phase -ceq 'GatewayRehearsal') {
                return Complete-TargetDeploymentGatewayRehearsal $path $state $Verify $ValidateGatewayRehearsal `
                    $RehearseGateway 'RehearsalRecovered'
            }
            if ($state.pending.phase -ceq 'RollbackFailed') {
                return Get-TargetDeploymentResult -Status 'RollbackFailed' -TargetRevision $state.pending.targetRevision `
                    -Stage 'RollbackLatched' -FailureKind $state.pending['failureKind']
            }
            return Restore-TargetDeploymentRelease -StatePath $path -State $state -Apply $Apply -Verify $Verify `
                -PrepareRollback $PrepareRollback -ValidateRecovery $ValidateRecovery -Stage 'Recovery' -Recovering
        }

        if ($null -ne $GatewayRehearsal) {
            return Invoke-TargetDeploymentGatewayRehearsal $path $state $GatewayRehearsal $Verify $ValidateGatewayRehearsal $RehearseGateway
        }

        try { $candidate = Invoke-TargetDeploymentRecordCallback $GetCandidate $state.lastProcessedTargetRevision -AllowEmpty }
        catch { return Get-TargetDeploymentResult -Status 'Rejected' -TargetRevision $null -Stage 'CandidateRead' }
        if ($null -eq $candidate) {
            return Get-TargetDeploymentResult -Status 'NoChange' -TargetRevision $state.lastProcessedTargetRevision -Stage 'CandidateRead'
        }
        $revision = $candidate['targetRevision']
        if ($revision -isnot [string] -or [string]::IsNullOrWhiteSpace($revision)) {
            return Get-TargetDeploymentResult -Status 'Rejected' -TargetRevision $null -Stage 'CandidateValidation'
        }
        if ($revision -ceq $state.lastProcessedTargetRevision) {
            return Get-TargetDeploymentResult -Status 'NoChange' -TargetRevision $revision -Stage 'CandidateRead'
        }

        $stage = 'CandidateValidation'
        try {
            foreach ($name in @('sourceSha', 'version')) {
                if ($candidate[$name] -isnot [string] -or [string]::IsNullOrWhiteSpace($candidate[$name])) {
                    throw 'TARGET_DEPLOYMENT_CANDIDATE_INVALID'
                }
            }
            $stage = 'Build'
            $candidateRelease = Invoke-TargetDeploymentRecordCallback $Build $candidate
            $stage = 'Capture'
            $previousRelease = Invoke-TargetDeploymentRecordCallback $Capture $candidateRelease
            $stage = 'BaselineVerify'
            & $Verify $previousRelease *> $null
        } catch {
            $failureKind = if ($stage -cin @('Capture', 'BaselineVerify')) {
                Get-TargetDeploymentPreApplyFailureKind -Exception $_.Exception
            }
            $settled = Get-TargetDeploymentStateTemplate -TargetRevision $revision -Outcome 'Rejected' `
                -LastGood $state.lastGood -PreviousGood $state.previousGood
            Write-TargetDeploymentState $path $settled
            return Get-TargetDeploymentResult -Status 'Rejected' -TargetRevision $revision -Stage $stage -FailureKind $failureKind
        }

        $state.pending = [ordered]@{
            phase = if ($null -ne $StageRelease) { 'Staging' } else { 'Applying' }
            targetRevision = $revision
            previous = $previousRelease
            candidate = $candidateRelease
        }
        Write-TargetDeploymentState $path $state

        if ($null -ne $StageRelease) {
            try { & $StageRelease $candidateRelease *> $null }
            catch {
                return Restore-TargetDeploymentRelease -StatePath $path -State $state -Apply $Apply -Verify $Verify `
                    -PrepareRollback $PrepareRollback -ValidateRecovery $ValidateRecovery -Stage 'Stage' `
                    -FailureKind (Get-TargetDeploymentFailureKind -Exception $_.Exception)
            }
            $state.pending.phase = 'Applying'
            Write-TargetDeploymentState $path $state
        }

        $stage = 'Apply'
        try {
            & $Apply $candidateRelease *> $null
            $stage = 'Verify'
            & $Verify $candidateRelease *> $null
            $stage = 'Finalize'
            $settled = Get-TargetDeploymentStateTemplate -TargetRevision $revision -Outcome 'Applied' `
                -LastGood $candidateRelease -PreviousGood $previousRelease
            Write-TargetDeploymentState $path $settled
            return Get-TargetDeploymentResult -Status 'Applied' -TargetRevision $revision -Stage $stage
        } catch {
            $failureKind = if ($stage -cin @('Apply', 'Verify')) { Get-TargetDeploymentFailureKind -Exception $_.Exception }
            return Restore-TargetDeploymentRelease -StatePath $path -State $state -Apply $Apply -Verify $Verify `
                -PrepareRollback $PrepareRollback -ValidateRecovery $ValidateRecovery -Stage $stage -FailureKind $failureKind
        }
    } finally {
        $lock.Dispose()
    }
}

function Assert-TargetDeploymentGatewayEnrollment {
    param([Collections.IDictionary]$General, [Collections.IDictionary]$Automation)

    foreach ($binding in @($General, $Automation)) {
        $addresses = @($binding['slotAddresses'])
        if ($binding['contract'] -cne 'ContextHub.GatewaySlots.v1' -or
            $binding['masterContainerId'] -cnotmatch '^[0-9a-f]{64}$' -or
            ($binding['probePort'] -isnot [int] -and $binding['probePort'] -isnot [long]) -or
            $binding['probePort'] -lt 1024 -or $binding['probePort'] -gt 65535 -or
            $binding['includePath'] -cnotmatch '^/etc/nginx/[a-z0-9-]+[.]inc$' -or
            $binding['fenceIdentity'] -cnotmatch '^[A-F0-9]{64}$' -or
            $addresses.Count -ne 2 -or $addresses[0] -ceq $addresses[1]) {
            throw 'Gateway slot enrollment is incomplete or incompatible.'
        }
        foreach ($address in $addresses) {
            $parsed = $null
            if (![Net.IPAddress]::TryParse([string]$address, [ref]$parsed) -or
                $parsed.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
                $parsed.ToString() -cne $address) {
                throw 'Gateway slot enrollment contains an invalid address.'
            }
        }
    }
    if ($General['surface'] -cne 'General' -or $Automation['surface'] -cne 'Automation' -or
        $General['masterContainerId'] -cne $Automation['masterContainerId'] -or
        $General['probePort'] -eq $Automation['probePort'] -or
        $General['includePath'] -ceq $Automation['includePath'] -or
        $General['fenceIdentity'] -ceq $Automation['fenceIdentity'] -or
        @($General['slotAddresses'] | Where-Object { $_ -cin $Automation['slotAddresses'] }).Count) {
        throw 'Gateway slot enrollments must share one Nginx master with distinct routes and fences.'
    }
}

function Get-TargetDeploymentGatewayServiceJournalKey {
    param($Group, [string]$Service, $GeneralEnrollment, $AutomationEnrollment)
    if ($null -ne $GeneralEnrollment -and $Group.project -ceq $GeneralEnrollment.project -and $Service -ceq 'chatgpt-gateway') {
        return 'generalGateway'
    }
    if ($null -ne $AutomationEnrollment -and $Group.project -ceq $AutomationEnrollment.project -and $Service -ceq 'automation-gateway') {
        return 'automationGateway'
    }
}

function Assert-TargetDeploymentGatewayState {
    param($State, [bool]$AutomationEnrolled)
    if (!$AutomationEnrolled) {
        foreach ($release in @($State.lastGood, $State.previousGood)) {
            if ($null -ne $release -and $release.Contains('automationGateway')) {
                throw 'Automation Gateway enrollment cannot be withdrawn while the release journal refers to its slots.'
            }
        }
    }
    if ($null -ne $State.pending -and
        ($State.pending.previous.Contains('automationGateway') -ne $AutomationEnrolled -or
         $State.pending.candidate.Contains('automationGateway') -ne $AutomationEnrolled)) {
        throw 'Automation Gateway enrollment differs from the pending release.'
    }
}

function Get-TargetDeploymentGatewayRecoveryPair {
    param($Pending, [string]$Key, [int]$GroupIndex, [string]$Service, [string]$ControllerSha)

    $previous = $Pending.previous[$Key]
    $candidate = $Pending.candidate[$Key]
    foreach ($release in @($Pending.previous, $Pending.candidate)) {
        $image = @($release.groups[$GroupIndex].images | Where-Object { $_.service -ceq $Service })
        $gateway = $release[$Key]
        if ($release.revision -cne $Pending.targetRevision -or $image.Count -ne 1 -or
            $gateway -isnot [Collections.IDictionary] -or $image[0].id -cne $gateway['imageId'] -or
            $gateway['controllerSha'] -cne $ControllerSha -or
            $gateway['slot'] -cnotin @('Primary', 'Secondary') -or $gateway['imageId'] -cnotmatch '^sha256:[0-9a-f]{64}$') {
            throw 'Gateway image or controller does not match the pending release inventory.'
        }
    }
    if ($previous['slot'] -ceq $candidate['slot'] -or
        $previous['imageId'] -cne $candidate['peerImageId'] -or $candidate['imageId'] -cne $previous['peerImageId']) {
        throw 'Gateway recovery identities do not match the pending release.'
    }
    return @{ Previous=$previous; Candidate=$candidate }
}

function Assert-TargetDeploymentGatewayRecoveryRoute {
    param($Active, $Pair, [string]$Phase)
    $matchesPrevious = $Active.slot -ceq $Pair.Previous.slot -and $Active.imageId -ceq $Pair.Previous.imageId
    $matchesCandidate = $Active.slot -ceq $Pair.Candidate.slot -and $Active.imageId -ceq $Pair.Candidate.imageId
    if (!$matchesPrevious -and ($Phase -ceq 'Staging' -or !$matchesCandidate)) {
        throw 'Gateway active slot does not match the pending release.'
    }
}

function Invoke-TargetDeploymentGatewaySequence {
    param(
        [ValidateSet('Stage', 'Switch', 'Restore')][string]$Operation,
        $Release,
        [scriptblock]$InvokeCutover
    )
    $surfaces = if ($Operation -ceq 'Restore') { @('Automation', 'General') } else { @('General', 'Automation') }
    $restoreFailed = $false
    foreach ($surface in $surfaces) {
        if (!$Release.Contains($surface.ToLowerInvariant() + 'Gateway')) { continue }
        try { & $InvokeCutover $surface $Operation $Release }
        catch {
            if ($Operation -cne 'Restore' -or !$Release.Contains('automationGateway')) { throw }
            $restoreFailed = $true
        }
    }
    if ($restoreFailed) { throw 'A Gateway route could not be restored to its journaled slot.' }
}
