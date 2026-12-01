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
