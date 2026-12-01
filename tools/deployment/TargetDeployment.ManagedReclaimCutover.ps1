#requires -Version 7.4

function Assert-TargetManagedReclaimPlan {
    param([Collections.IDictionary]$Plan, [string]$TargetRevision)

    if ($null -eq $Plan -or $Plan.Count -ne 8 -or @($Plan.Values | Where-Object { $_ -isnot [string] }).Count -ne 0 -or
        $Plan['targetRevision'] -cne $TargetRevision -or $TargetRevision -cnotmatch '\A[0-9a-f]{40}\z' -or
        $Plan['retainedSourceSha'] -cnotmatch '\A[0-9a-f]{40}\z' -or
        $Plan['candidateSourceSha'] -cnotmatch '\A[0-9a-f]{40}\z' -or
        $Plan['retainedSourceSha'] -ceq $Plan['candidateSourceSha'] -or
        $Plan['composeProject'] -cnotmatch '\A[a-z0-9][a-z0-9_-]{0,62}\z' -or
        $Plan['postgresContainerId'] -cnotmatch '\A[0-9a-f]{64}\z' -or
        $Plan['database'] -cnotmatch '\A[a-z_][a-z0-9_]{0,62}\z' -or
        $Plan['databaseUser'] -cnotmatch '\A[a-z_][a-z0-9_]{0,62}\z' -or
        $Plan['retainedRestartPolicy'] -cnotin 'no', 'always', 'unless-stopped') {
        throw 'Invalid pinned reclaim rollback plan.'
    }
}

function Get-TargetManagedReclaimWorker {
    param([string]$Project, [string[]]$ExpectedImages, [scriptblock]$InvokeDocker)

    $ids = @((& $InvokeDocker @('ps','--all','--quiet','--no-trunc','--filter',
        "label=com.docker.compose.project=$Project",'--filter','label=com.docker.compose.service=worker') 20) -split '\s+' | Where-Object { $_ })
    if ($ids.Count -ne 1 -or $ids[0] -cnotmatch '\A[0-9a-f]{64}\z') {
        throw 'Cannot identify a unique reclaim writer.'
    }
    $worker = (& $InvokeDocker @('inspect','--type','container',$ids[0]) 20) | ConvertFrom-Json -AsHashtable -NoEnumerate
    if ($worker.Count -ne 1 -or $worker[0].Id -cne $ids[0] -or
        $worker[0].Config.Labels['com.docker.compose.project'] -cne $Project -or
        $worker[0].Config.Labels['com.docker.compose.service'] -cne 'worker' -or
        $worker[0].Image -cnotin $ExpectedImages) {
        throw 'The reclaim writer does not match the pinned release journal.'
    }
    return $worker[0]
}

function Invoke-TargetManagedReclaimRollback {
    param(
        [Collections.IDictionary]$Plan,
        [Collections.IDictionary]$Pending,
        [object[]]$Groups,
        [scriptblock]$StopStaleApply,
        [scriptblock]$InvokeDocker,
        [scriptblock]$ConfirmAdmission
    )

    Assert-TargetManagedReclaimPlan -Plan $Plan -TargetRevision $Pending.targetRevision
    if ($Pending.previous.sourceSha -cne $Plan.retainedSourceSha -or
        $Pending.candidate.sourceSha -cne $Plan.candidateSourceSha -or
        $Pending.previous.groups.Count -ne $Groups.Count -or
        $Pending.candidate.groups.Count -ne $Groups.Count) {
        throw 'The reclaim rollback plan does not match the retained and candidate releases.'
    }
    $workerGroup = @(
        for ($i = 0; $i -lt $Groups.Count; $i++) {
            if ('worker' -cin @($Groups[$i].services.name)) { $i }
        }
    )
    if ($workerGroup.Count -ne 1 -or $Groups[$workerGroup[0]].project -cne $Plan.composeProject) {
        throw 'The release does not contain one pinned reclaim worker group.'
    }
    $expectedImages = @(
        foreach ($release in @($Pending.previous, $Pending.candidate)) {
            $image = @($release.groups[$workerGroup[0]].images | Where-Object service -CEQ 'worker')
            if ($image.Count -ne 1 -or $image[0].id -cnotmatch '\Asha256:[0-9a-f]{64}\z') {
                throw 'The release does not contain a pinned worker image.'
            }
            $image[0].id
        }
    )

    # The caller keeps the existing release mutex and writer-start fence held.
    & $StopStaleApply
    $worker = Get-TargetManagedReclaimWorker -Project $Plan.composeProject -ExpectedImages $expectedImages -InvokeDocker $InvokeDocker
    if ($worker.State.Status -cnotin 'running', 'exited') {
        throw 'The reclaim writer has an unexpected process state.'
    }
    if ($worker.HostConfig.RestartPolicy.Name -cne 'no') {
        [void](& $InvokeDocker @('update','--restart','no',$worker.Id) 20)
    }
    if ($worker.State.Status -ceq 'running') {
        [void](& $InvokeDocker @('stop','--time','60',$worker.Id) 75)
    }
    $configuration = @{}
    foreach ($entry in $Plan.GetEnumerator()) { $configuration[$entry.Key] = $entry.Value }
    $configuration.workerContainerId = $worker.Id
    $signal = @(& $ConfirmAdmission $configuration)
    if ($signal.Count -ne 1 -or $signal[0] -cne 'ManagedReclaimRollbackAdmissionVerified') {
        throw 'The durable reclaim rollback admission receipt could not be verified.'
    }
    return @{ RetainedImage = $expectedImages[0]; Source = $Plan.retainedSourceSha }
}

function Restore-TargetManagedReclaimRestartPolicy {
    param([Collections.IDictionary]$Plan, [Collections.IDictionary]$Admission, [scriptblock]$InvokeDocker)

    if ($Admission.Source -cne $Plan.retainedSourceSha -or $Admission.RetainedImage -cnotmatch '\Asha256:[0-9a-f]{64}\z') {
        throw 'Rollback did not admit the expected retained worker.'
    }
    $worker = Get-TargetManagedReclaimWorker -Project $Plan.composeProject -ExpectedImages @($Admission.RetainedImage) -InvokeDocker $InvokeDocker
    if ($worker.State.Status -cne 'running' -or $worker.State.Health.Status -cne 'healthy') {
        throw 'The retained reclaim worker is not healthy.'
    }
    if ($worker.HostConfig.RestartPolicy.Name -cne $Plan.retainedRestartPolicy) {
        [void](& $InvokeDocker @('update','--restart',$Plan.retainedRestartPolicy,$worker.Id) 20)
        $worker = Get-TargetManagedReclaimWorker -Project $Plan.composeProject -ExpectedImages @($Admission.RetainedImage) -InvokeDocker $InvokeDocker
        if ($worker.HostConfig.RestartPolicy.Name -cne $Plan.retainedRestartPolicy) {
            throw 'The retained reclaim worker did not restore its restart policy.'
        }
    }
}

function Get-TargetManagedReclaimModeEnvironment {
    param([AllowNull()][string]$Mode)

    if ([string]::IsNullOrEmpty($Mode)) { return $null }
    if ($Mode -cnotin 'Legacy', 'Durable') { throw 'Unsupported managed reclaim mode.' }
    return [ordered]@{
        ManagedTransfers__LegacyPhysicalReclamationEnabled  = if ($Mode -ceq 'Legacy') { 'true' } else { 'false' }
        ManagedTransfers__DurablePhysicalReclamationEnabled = if ($Mode -ceq 'Durable') { 'true' } else { 'false' }
    }
}

function Get-TargetManagedReclaimImageOverlay {
    param(
        [Parameter(Mandatory)][object[]]$Images,
        [AllowNull()][string]$WorkerMode
    )

    $environment = Get-TargetManagedReclaimModeEnvironment -Mode $WorkerMode
    $services = [ordered]@{}
    foreach ($entry in $Images) {
        if ($entry.service -cnotmatch '\A[a-z0-9][a-z0-9_.-]{0,62}\z' -or
            [string]::IsNullOrWhiteSpace($entry.tag) -or $services.Contains($entry.service)) {
            throw 'Invalid or duplicate service in the release image overlay.'
        }
        $service = [ordered]@{ image = $entry.tag }
        if ($entry.service -ceq 'worker' -and $null -ne $environment) {
            $service.environment = $environment
        }
        $services.Add($entry.service, $service)
    }
    return [ordered]@{ services = $services }
}

function Assert-TargetManagedReclaimOverlayService {
    param(
        [Collections.IDictionary]$Service,
        [string]$Name,
        [string]$ExpectedImage,
        [AllowNull()][string]$WorkerMode
    )

    if ($null -eq $Service -or $Service['image'] -cne $ExpectedImage -or @($Service.Keys) -cnotcontains 'image') {
        throw 'The retained Compose overlay does not pin the expected image.'
    }
    $expected = Get-TargetManagedReclaimModeEnvironment -Mode $WorkerMode
    if ($null -eq $expected -or $Name -cne 'worker') {
        if ($Service.Count -ne 1) { throw 'Only the worker mode may add environment values to an image overlay.' }
        return
    }
    $actual = $Service['environment']
    if ($Service.Count -ne 2 -or @($Service.Keys) -cnotcontains 'environment' -or
        $actual -isnot [Collections.IDictionary] -or $actual.Count -ne $expected.Count) {
        throw 'The retained worker mode environment shape differs.'
    }
    foreach ($flag in $expected.Keys) {
        if (@($actual.Keys) -cnotcontains $flag -or $actual[$flag] -isnot [string] -or $actual[$flag] -cne $expected[$flag]) {
            throw 'The retained worker flags differ from the recorded mode.'
        }
    }
}

function Assert-TargetManagedReclaimLiveWorkerMode {
    param(
        [string[]]$Environment,
        [AllowNull()][string]$WorkerMode
    )

    $expected = Get-TargetManagedReclaimModeEnvironment -Mode $WorkerMode
    $explicit = $null -ne $expected
    if (!$explicit) { $expected = Get-TargetManagedReclaimModeEnvironment -Mode 'Legacy' }
    foreach ($name in $expected.Keys) {
        $entries = @($Environment | Where-Object { $_ -and $_.StartsWith("$name=", [StringComparison]::OrdinalIgnoreCase) })
        if ($entries.Count -gt 1 -or ($explicit -and $entries.Count -ne 1) -or
            ($entries.Count -eq 1 -and $entries[0] -cne "$name=$($expected[$name])")) {
            throw 'The running worker mode differs from the release descriptor.'
        }
    }
}

function Get-TargetManagedReclaimReleaseMode {
    param(
        [AllowNull()][Collections.IDictionary]$RetainedRelease,
        [string]$CandidateTarget,
        [string]$CandidateSource,
        [AllowNull()][Collections.IDictionary]$ApprovedCutover
    )

    if ($null -ne $RetainedRelease) {
        $modeKeys = @($RetainedRelease.Keys | Where-Object { $_ -ieq 'workerReclaimMode' })
        if ($modeKeys.Count -gt 1 -or ($modeKeys.Count -eq 1 -and $modeKeys[0] -cne 'workerReclaimMode')) {
            throw 'Ambiguous worker mode in the retained release descriptor.'
        }
    }
    $current = if ($null -ne $RetainedRelease) { $RetainedRelease['workerReclaimMode'] }
    if ($null -ne $current -and ($current -isnot [string] -or $current -cnotin 'Legacy', 'Durable')) {
        throw 'Unknown worker mode in the retained release descriptor.'
    }
    if ($null -eq $ApprovedCutover) { return $current }

    $keys = @('workerMode', 'targetRevision', 'candidateSourceSha', 'retainedSourceSha')
    if ($null -eq $RetainedRelease -or $current -ceq 'Durable' -or
        $ApprovedCutover.Count -ne 4 -or @($ApprovedCutover.Values | Where-Object { $_ -isnot [string] }).Count -ne 0 -or
        @($keys | Where-Object { @($ApprovedCutover.Keys) -cnotcontains $_ }).Count -ne 0 -or
        $ApprovedCutover['workerMode'] -cne 'Durable' -or
        $CandidateTarget -cnotmatch '\A[0-9a-f]{40}\z' -or $ApprovedCutover['targetRevision'] -cne $CandidateTarget -or
        $CandidateSource -cnotmatch '\A[0-9a-f]{40}\z' -or $ApprovedCutover['candidateSourceSha'] -cne $CandidateSource -or
        $RetainedRelease['sourceSha'] -cnotmatch '\A[0-9a-f]{40}\z' -or
        $ApprovedCutover['retainedSourceSha'] -cne $RetainedRelease['sourceSha'] -or
        $ApprovedCutover['retainedSourceSha'] -ceq $CandidateSource) {
        throw 'The durable worker cutover does not match the exact retained and candidate releases.'
    }
    return 'Durable'
}

function Invoke-TargetManagedReclaimForwardAdmission {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$Plan,
        [Parameter(Mandatory)][Collections.IDictionary]$Pending,
        [Parameter(Mandatory)][object[]]$Groups,
        [Parameter(Mandatory)][scriptblock]$StopStaleApply,
        [Parameter(Mandatory)][scriptblock]$InvokeDocker,
        [Parameter(Mandatory)][scriptblock]$ConfirmAdmission
    )

    Assert-TargetManagedReclaimPlan -Plan $Plan -TargetRevision $Pending.targetRevision
    $retained = $Pending.previous
    $candidate = $Pending.candidate
    if ($null -eq $retained -or $null -eq $candidate -or
        $Pending.phase -cne 'Applying' -or $retained.sourceSha -cne $Plan.retainedSourceSha -or
        $candidate.sourceSha -cne $Plan.candidateSourceSha -or $candidate.revision -cne $Plan.targetRevision -or
        $retained.revision -cne $Plan.targetRevision -or
        $retained.baseline -ne $true -or $candidate.baseline -ne $false -or
        $retained['workerReclaimMode'] -cnotin $null, 'Legacy' -or $candidate['workerReclaimMode'] -cne 'Durable' -or
        $retained.groups.Count -ne $Groups.Count -or $candidate.groups.Count -ne $Groups.Count) {
        throw 'The pending transaction does not authorize the durable reclaim activation.'
    }
    $workerGroup = @(
        for ($i = 0; $i -lt $Groups.Count; $i++) {
            if ('worker' -cin @($Groups[$i].services.name)) { $i }
        }
    )
    if ($workerGroup.Count -ne 1 -or $Groups[$workerGroup[0]].project -cne $Plan.composeProject) {
        throw 'The forward release does not contain one pinned reclaim writer group.'
    }
    $oldImages = @($retained.groups[$workerGroup[0]].images | Where-Object service -CEQ 'worker')
    if ($oldImages.Count -ne 1 -or $oldImages[0].id -cnotmatch '\Asha256:[0-9a-f]{64}\z') {
        throw 'The retained release does not contain one exact worker image.'
    }

    # The caller keeps the formal release mutex held through admission, apply and verification.
    [void](& $StopStaleApply)
    $image = $oldImages[0].id
    $worker = Get-TargetManagedReclaimWorker -Project $Plan.composeProject -ExpectedImages @($image) -InvokeDocker $InvokeDocker
    if ($worker.State.Status -cnotin 'running', 'exited') { throw 'The retained writer has an unexpected state.' }
    Assert-TargetManagedReclaimLiveWorkerMode -Environment $worker.Config.Env -WorkerMode $retained['workerReclaimMode']
    if ($worker.HostConfig.RestartPolicy.Name -cne 'no') {
        [void](& $InvokeDocker @('update', '--restart', 'no', $worker.Id) 20)
    }
    if ($worker.State.Status -ceq 'running') {
        [void](& $InvokeDocker @('stop', '--time', '60', $worker.Id) 75)
    }
    $drained = Get-TargetManagedReclaimWorker -Project $Plan.composeProject -ExpectedImages @($image) -InvokeDocker $InvokeDocker
    if ($drained.Id -cne $worker.Id -or $drained.State.Status -cne 'exited' -or $drained.State.ExitCode -ne 0 -or
        $drained.HostConfig.RestartPolicy.Name -cne 'no') {
        throw 'The exact retained writer has not exited gracefully with restart disabled.'
    }

    $admission = @{}
    foreach ($entry in $Plan.GetEnumerator()) { $admission[$entry.Key] = $entry.Value }
    $admission.workerContainerId = $drained.Id
    $receipt = @(& $ConfirmAdmission $admission)
    if ($receipt.Count -ne 1 -or $receipt[0] -cne 'ManagedReclaimRollbackAdmissionVerified') {
        throw 'The exact database and empty claim table did not pass forward admission.'
    }
    return [ordered]@{ RetainedImage = $image; RetainedWorkerId = $drained.Id; Source = $Plan.retainedSourceSha }
}
