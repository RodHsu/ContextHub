#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$ConfigPath,
    [string]$GatewayRehearsalId,
    [string]$ExpectedActiveGatewayImage,
    [string]$ExpectedRetainedGatewayImage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TargetDeployment.Transaction.ps1')

$gatewayRehearsal = $null
$rehearsalOptions = @('GatewayRehearsalId', 'ExpectedActiveGatewayImage', 'ExpectedRetainedGatewayImage')
if (@($rehearsalOptions | Where-Object { $PSBoundParameters.ContainsKey($_) }).Count) {
    $id = [guid]::Empty
    if (![guid]::TryParseExact($GatewayRehearsalId, 'D', [ref]$id) -or $id -eq [guid]::Empty -or
        $ExpectedActiveGatewayImage -cnotmatch '^sha256:[0-9a-f]{64}$' -or
        $ExpectedRetainedGatewayImage -cnotmatch '^sha256:[0-9a-f]{64}$' -or
        $ExpectedActiveGatewayImage -ceq $ExpectedRetainedGatewayImage) {
        throw 'A General Gateway rehearsal requires a request ID and distinct expected active and retained image IDs.'
    }
    $gatewayRehearsal = @{
        id = $id.ToString('D')
        activeImage = $ExpectedActiveGatewayImage
        retainedImage = $ExpectedRetainedGatewayImage
    }
}

$config = Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json -AsHashtable
if ($config.targetBranch -cnotmatch '^targets/[a-z0-9][a-z0-9-]{0,62}$' -or
    $config.schemaBaselineSha -cnotmatch '^[0-9a-f]{40}$' -or
    [string]::IsNullOrWhiteSpace($config.rollbackContract) -or
    ![IO.Path]::IsPathFullyQualified($config.stateDirectory) -or @($config.groups).Count -eq 0) {
    throw 'Invalid target deployment configuration.'
}
$root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($config.stateDirectory))
[void][IO.Directory]::CreateDirectory($root)
$bare = Join-Path $root 'source.git'
$statePath = Join-Path $root 'transaction.json'
$activePath = Join-Path $root 'apply-process.json'
$git = (Get-Command git -CommandType Application | Select-Object -First 1).Source
$docker = (Get-Command docker -CommandType Application | Select-Object -First 1).Source
$pwsh = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
$generalGateway = $null
$generalGatewayScript = $null
$generalGatewayGroupIndex = -1
$automationGateway = $null
$automationGatewayScript = $null
$automationGatewayGroupIndex = -1
$prepareRollback = $null
if ($config.Contains('beforeRollbackScript')) {
    if ($config.beforeRollbackScript -isnot [string] -or
        $config.beforeRollbackScript -cnotmatch '^[a-zA-Z0-9_-]+[.]ps1$') {
        throw 'The rollback preparation script must be a PowerShell file beside the controller.'
    }
    $rollbackScript = Get-Item -LiteralPath (Join-Path $PSScriptRoot $config.beforeRollbackScript)
    if ($rollbackScript.PSIsContainer -or ($rollbackScript.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The rollback preparation script must be a regular file.'
    }
    $prepareRollback = {
        param($pending)
        $retained = $pending.previous['sourceSha']
        $candidate = $pending.candidate['sourceSha']
        if ($retained -cnotmatch '^[0-9a-f]{40}$' -or $candidate -cnotmatch '^[0-9a-f]{40}$' -or
            $pending.targetRevision -cnotmatch '^[0-9a-f]{40}$') {
            throw 'Rollback preparation requires pinned retained and candidate sources.'
        }
        [void](Invoke-Tool $pwsh @('-NoProfile', '-NonInteractive', '-File', $rollbackScript.FullName,
                '-RetainedSourceSha', $retained, '-CandidateSourceSha', $candidate,
                '-TargetRevision', $pending.targetRevision) 30)
    }
}

foreach ($group in $config.groups) {
    if ($group.project -cnotmatch '^[a-z0-9][a-z0-9_-]+$' -or ![IO.Path]::IsPathFullyQualified($group.directory) -or
        @($group.files).Count -eq 0 -or @($group.services).Count -eq 0) { throw 'Invalid Compose group.' }
    foreach ($service in $group.services) {
        if ($service.name -cnotmatch '^[a-z0-9][a-z0-9_.-]+$' -or
            $service.dockerfile -cnotmatch '^[a-zA-Z0-9_./-]+$' -or
            [IO.Path]::IsPathRooted($service.dockerfile) -or ($service.dockerfile -split '/') -contains '..') {
            throw 'Invalid release build path or service name.'
        }
    }
}

if ($config.Contains('generalGatewayCutover')) {
    $generalGateway = $config.generalGatewayCutover
    if ($generalGateway -isnot [Collections.IDictionary] -or
        $generalGateway['script'] -cnotmatch '^[a-zA-Z0-9_-]+[.]ps1$' -or
        $generalGateway['sha256'] -cnotmatch '^[A-F0-9]{64}$' -or
        $generalGateway['project'] -cnotmatch '^[a-z0-9][a-z0-9_-]+$') {
        throw 'Invalid protected General Gateway cutover configuration.'
    }
    $gatewayGroupIndexes = @(for ($index = 0; $index -lt $config.groups.Count; $index++) {
        foreach ($service in $config.groups[$index].services) {
            if ($service.name -ceq 'chatgpt-gateway') { $index }
        }
    })
    if ($gatewayGroupIndexes.Count -ne 1 -or $config.groups[$gatewayGroupIndexes[0]].project -cne $generalGateway.project) {
        throw 'Exactly one owned General Gateway must be declared for cutover.'
    }
    $generalGatewayGroupIndex = $gatewayGroupIndexes[0]
    $generalGatewayScript = Join-Path $PSScriptRoot $generalGateway.script
}
if ($config.Contains('automationGatewayCutover')) {
    $automationGateway = $config.automationGatewayCutover
    if ($null -eq $generalGateway -or $automationGateway -isnot [Collections.IDictionary] -or
        $automationGateway['script'] -cnotmatch '^[a-zA-Z0-9_-]+[.]ps1$' -or $automationGateway['script'] -ieq $generalGateway.script -or
        $automationGateway['sha256'] -cnotmatch '^[A-F0-9]{64}$' -or
        $automationGateway['project'] -cnotmatch '^[a-z0-9][a-z0-9_-]+$') {
        throw 'Automation Gateway cutover requires two separately pinned controllers.'
    }
    $automationGroupIndexes = @(for ($index = 0; $index -lt $config.groups.Count; $index++) {
        foreach ($service in $config.groups[$index].services) {
            if ($service.name -cin @('automation-gateway-secondary', 'chatgpt-gateway-secondary')) {
                throw 'Gateway standby slots cannot be managed by ordinary Compose apply.'
            }
            if ($service.name -ceq 'automation-gateway') { $index }
        }
    })
    if ($automationGroupIndexes.Count -ne 1 -or $config.groups[$automationGroupIndexes[0]].project -cne $automationGateway.project) {
        throw 'Exactly one owned Automation Gateway must be declared for cutover.'
    }
    $automationGatewayGroupIndex = $automationGroupIndexes[0]
    $automationGatewayScript = Join-Path $PSScriptRoot $automationGateway.script
    if ($null -ne $gatewayRehearsal) { throw 'General-only rehearsal is unavailable with dual Gateway cutover enrollment.' }
}
if ($null -ne $gatewayRehearsal -and $null -eq $generalGateway) {
    throw 'A General Gateway rehearsal requires protected cutover enrollment.'
}

function Invoke-StaleApplyRecovery {
    if (!(Test-Path -LiteralPath $activePath)) { return }
    $receipt = Get-Content -LiteralPath $activePath -Raw | ConvertFrom-Json
    $previous = Get-Process -Id $receipt.pid -ErrorAction SilentlyContinue
    if ($null -ne $previous -and !$previous.HasExited -and
        $previous.StartTime.ToUniversalTime().Ticks -eq [long]$receipt.startTicks) {
        $previous.Kill($true)
        if (!$previous.WaitForExit(5000)) { throw 'Previous Compose client could not be stopped.' }
    }
    Remove-Item -LiteralPath $activePath
}

function Invoke-Tool {
    param([string]$Executable, [string[]]$Arguments, [int]$Seconds, [switch]$TracksApply, [switch]$ReturnsStatus)
    if ($Seconds -lt 1 -or $Seconds -gt 7200) { throw 'Invalid command deadline.' }
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['GIT_TERMINAL_PROMPT'] = '0'
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    if ($TracksApply) { Invoke-StaleApplyRecovery }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if ($TracksApply) {
            $temp = "$activePath.$PID.tmp"
            @{ pid = $process.Id; startTicks = [string]$process.StartTime.ToUniversalTime().Ticks } |
                ConvertTo-Json -Compress | Set-Content -LiteralPath $temp
            [IO.File]::Move($temp, $activePath, $true)
        }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit($Seconds * 1000)) {
            $process.Kill($true)
            if (!$process.WaitForExit(5000)) { throw 'Timed-out client could not be stopped.' }
            throw [TimeoutException]::new("$([IO.Path]::GetFileName($Executable)) exceeded the command deadline.")
        }
        if (!$stdout.Wait(5000) -or !$stderr.Wait(5000)) { throw 'A client output stream did not close.' }
        if ($ReturnsStatus) { return $process.ExitCode }
        if ($process.ExitCode -ne 0) { throw "$([IO.Path]::GetFileName($Executable)) returned exit $($process.ExitCode)." }
        return $stdout.Result.Trim()
    }
    finally {
        if (!$process.HasExited) {
            try { $process.Kill($true); [void]$process.WaitForExit(5000) } catch { Write-Verbose 'Apply client is still tracked for recovery.' }
        }
        if ($TracksApply -and $process.HasExited -and (Test-Path -LiteralPath $activePath)) {
            Remove-Item -LiteralPath $activePath
        }
        $process.Dispose()
    }
}

function Get-GatewayServiceJournalKey {
    param($Group, [string]$Service)
    Get-TargetDeploymentGatewayServiceJournalKey -Group $Group -Service $Service `
        -GeneralEnrollment $generalGateway -AutomationEnrollment $automationGateway
}

function Get-GeneralGatewayCutoverScript {
    param([ValidateSet('General', 'Automation')][string]$Surface = 'General')
    $scriptPath, $pin = if ($Surface -ceq 'Automation') { $automationGatewayScript, $automationGateway.sha256 }
    else { $generalGatewayScript, $generalGateway.sha256 }
    $scriptItem = Get-Item -LiteralPath $scriptPath
    if ($scriptItem.PSIsContainer -or $scriptItem.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $scriptItem.FullName -Algorithm SHA256).Hash -cne $pin) {
        throw "$Surface Gateway cutover script integrity check failed."
    }
    return $scriptItem.FullName
}

function Invoke-GeneralGatewayCutover {
    param(
        [ValidateSet('Enrollment', 'Observe', 'Verify', 'Stage', 'Switch', 'Restore')][string]$Operation,
        $Release,
        [int]$Seconds = 30,
        [ValidateSet('General', 'Automation')][string]$Surface = 'General'
    )
    $arguments = @('-NoProfile', '-NonInteractive', '-File', (Get-GeneralGatewayCutoverScript -Surface $Surface), '-Operation', $Operation)
    if ($Surface -ceq 'Automation') { $arguments += @('-Surface', 'Automation') }
    if ($Operation -cnotin @('Enrollment', 'Observe')) {
        $gateway = $Release[$Surface.ToLowerInvariant() + 'Gateway']
        if ($gateway -isnot [Collections.IDictionary] -or $gateway['slot'] -cnotin @('Primary', 'Secondary') -or
            $gateway['imageId'] -cnotmatch '^sha256:[0-9a-f]{64}$' -or
            ($Operation -cin @('Stage', 'Switch', 'Restore') -and
                ($gateway['peerImageId'] -cnotmatch '^sha256:[0-9a-f]{64}$' -or $Release['revision'] -cnotmatch '^[0-9a-f]{40}$'))) {
            throw "$Surface Gateway release identity is invalid."
        }
        $arguments += @('-Slot', $gateway.slot, '-ImageId', $gateway.imageId)
        if ($Operation -cin @('Stage', 'Switch', 'Restore')) {
            $arguments += @('-PeerImageId', $gateway.peerImageId, '-Revision', $Release.revision)
        }
    }
    $result = Invoke-Tool $pwsh $arguments $Seconds -TracksApply:($Operation -cin @('Stage', 'Switch', 'Restore'))
    if ($Operation -ceq 'Enrollment') { return ConvertFrom-Json -InputObject $result -AsHashtable -ErrorAction Stop }
    if ($Operation -ceq 'Observe') {
        $observed = [regex]::Match($result, '^(Primary|Secondary)\|(sha256:[0-9a-f]{64})$')
        if (!$observed.Success) {
            throw "$Surface Gateway active slot could not be observed."
        }
        return @{ slot = $observed.Groups[1].Value; imageId = $observed.Groups[2].Value }
    }
}

function Assert-PairedGatewayCutover {
    if ($null -eq $automationGateway) { return }
    Assert-TargetDeploymentGatewayEnrollment -General (Invoke-GeneralGatewayCutover Enrollment) `
        -Automation (Invoke-GeneralGatewayCutover Enrollment -Surface Automation)
}

function Invoke-Git {
    param([string[]]$Arguments, [switch]$ReturnsStatus)
    Invoke-Tool $git (@("--git-dir=$bare") + $Arguments) 90 -ReturnsStatus:$ReturnsStatus
}

function Get-ComposeArgument {
    param($Group)
    $result = @('compose', '--project-directory', [string]$Group.directory, '--project-name', [string]$Group.project)
    if ($Group.Contains('envFile')) { $result += @('--env-file', [string]$Group.envFile) }
    foreach ($file in $Group.files) { $result += @('-f', [string]$file) }
    return $result
}

function Get-ComposeFingerprint {
    param($Group)
    $rendered = Invoke-Tool $docker ((Get-ComposeArgument $Group) + @('config', '--format', 'json')) 30
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($rendered)))
}

function Get-LiveServiceImage {
    param($Group, [string]$Service)
    $container = Invoke-Tool $docker ((Get-ComposeArgument $Group) + @('ps', '--all', '--quiet', $Service)) 30
    if ($container -cnotmatch '^[0-9a-f]{64}$') { throw "Expected one owned container for $Service." }
    $template = '{{.Image}}|{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}|{{index .Config.Labels "com.docker.compose.project"}}|{{index .Config.Labels "com.docker.compose.service"}}'
    $info = (Invoke-Tool $docker @('inspect', '--type', 'container', '--format', $template, $container) 30).Split('|')
    if ($info.Count -ne 5 -or $info[0] -cnotmatch '^sha256:[0-9a-f]{64}$' -or $info[1] -cne 'running' -or
        $info[2] -cne 'healthy' -or $info[3] -cne $Group.project -or $info[4] -cne $Service) {
        throw "Ownership or health check failed for $Service."
    }
    return $info[0]
}

function Get-ImageId {
    param([string]$Tag)
    $result = Invoke-Tool $docker @('image', 'inspect', '--format', '{{.Id}}', $Tag) 30
    if ($result -cnotmatch '^sha256:[0-9a-f]{64}$') { throw 'Image ID was not verified locally.' }
    return $result
}

function Invoke-ReleasePreparation {
    param([string]$Revision, [switch]$Baseline, [string]$SourcePath, [string]$Version, [string]$SourceSha, $ActiveGateways)
    $nonce = [guid]::NewGuid().ToString('N')
    $release = @{ revision = $Revision; sourceSha = $SourceSha; version = $Version; baseline = [bool]$Baseline; groups = @() }
    for ($i = 0; $i -lt $config.groups.Count; $i++) {
        $group = $config.groups[$i]
        $entry = @{ fingerprint = (Get-ComposeFingerprint $group); images = @() }
        for ($j = 0; $j -lt $group.services.Count; $j++) {
            $service = $group.services[$j]
            $tag = "localhost/contexthub-target-$($group.project):$nonce-$i-$j"
            if ($Baseline) {
                $gatewayKey = Get-GatewayServiceJournalKey $group $service.name
                $live = if ($gatewayKey) { $ActiveGateways[$gatewayKey].imageId }
                else { Get-LiveServiceImage $group $service.name }
                [void](Invoke-Tool $docker @('image', 'tag', $live, $tag) 30)
            }
            else {
                $dockerfile = Join-Path $SourcePath $service.dockerfile
                if (!(Test-Path -LiteralPath $dockerfile -PathType Leaf)) { throw 'Candidate Dockerfile does not exist.' }
                [void](Invoke-Tool $docker @('build', '--quiet', '--label', "org.opencontainers.image.revision=$SourceSha",
                    '--build-arg', "APP_VERSION=$Version", '--build-arg', "BUILD_TIMESTAMP_UTC=$([DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'))", '--file', $dockerfile, '--tag', $tag, $SourcePath) ([int]$config.buildSeconds))
            }
            $entry.images += @{ service = $service.name; tag = $tag; id = (Get-ImageId $tag) }
        }
        $release.groups += $entry
    }
    return $release
}

$getCandidate = {
    param($LastProcessed)
    if (!(Test-Path -LiteralPath (Join-Path $bare 'HEAD'))) {
        [void](Invoke-Tool $git @('init', '--bare', $bare) 30)
    }
    $ref = "+refs/heads/$($config.targetBranch):refs/heads/target"
    [void](Invoke-Git @('fetch', '--no-tags', '--no-recurse-submodules', [string]$config.repository, $ref))
    $head = Invoke-Git @('rev-parse', 'refs/heads/target')
    if ($head -ceq $LastProcessed) { return $null }
    if ($LastProcessed) {
        $chain = (Invoke-Git @('rev-list', '--first-parent', $head)).Split([char]10).Trim()
        $index = [Array]::IndexOf($chain, [string]$LastProcessed)
        if ($index -le 0) { throw 'Target branch history was rewritten.' }
        $head = $chain[$index - 1]
    }
    $candidate = @{ targetRevision = $head; sourceSha = $null; version = $null }
    try {
        $promotion = (Invoke-Git @('show', "$($head):promotion.json")) | ConvertFrom-Json -AsHashtable
        $candidate.sourceSha = $promotion.sourceSha
        $candidate.version = $promotion.version
        $candidate.promotionTarget = $promotion.target
        $candidate.rollbackContract = $promotion.rollbackContract
    }
    catch {
        # Keep the immutable target revision so the transaction records the rejection.
        $candidate.sourceSha = $null
        $candidate.version = $null
    }
    if ($candidate.sourceSha -and $candidate.version) {
        # A failed authority fetch is a read failure. Leave this promotion pending for the next poll.
        [void](Invoke-Git @('fetch', '--no-tags', '--no-recurse-submodules', [string]$config.repository,
            '+refs/heads/main:refs/heads/authority'))
    }
    return $candidate
}

$build = {
    param($Candidate)
    Assert-PairedGatewayCutover
    $revision = $Candidate.targetRevision
    $promotion = $Candidate
    if ($promotion.promotionTarget -cne $config.targetBranch -or $promotion.sourceSha -cnotmatch '^[0-9a-f]{40}$' -or
        $promotion.version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:-[a-zA-Z0-9.-]{1,36})?$' -or
        $promotion.rollbackContract -cne $config.rollbackContract) { throw 'Invalid or incompatible promotion record.' }
    $source = [string]$promotion.sourceSha
    if ((Invoke-Git @('merge-base', '--is-ancestor', $source, 'refs/heads/authority') -ReturnsStatus) -ne 0 -or
        (Invoke-Git @('merge-base', '--is-ancestor', [string]$config.schemaBaselineSha, $source) -ReturnsStatus) -ne 0) {
        throw 'Candidate source is outside the approved Git lineage.'
    }
    $known = (Get-TargetDeploymentState -Path $statePath).lastGood
    if ($null -ne $known -and $known['sourceSha'] -and
        (Invoke-Git @('merge-base', '--is-ancestor', [string]$known.sourceSha, $source) -ReturnsStatus) -ne 0) {
        throw 'Promotion would move behind the current source lineage.'
    }
    $migrations = 'src/Memory.Infrastructure/Sql/Migrations'
    if ((Invoke-Git @('ls-tree', '-r', [string]$config.schemaBaselineSha, '--', $migrations)) -cne
        (Invoke-Git @('ls-tree', '-r', $source, '--', $migrations))) {
        throw 'Candidate changes the approved migration set.'
    }
    $stage = Join-Path $root ("build-" + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($stage)
    try {
        $archive = Join-Path $stage 'source.zip'
        $extract = Join-Path $stage 'source'
        [void](Invoke-Git @('archive', '--format=zip', "--output=$archive", $source))
        [IO.Compression.ZipFile]::ExtractToDirectory($archive, $extract)
        Invoke-ReleasePreparation -Revision $revision -SourcePath $extract -Version $promotion.version -SourceSha $source
    }
    finally {
        $resolved = (Resolve-Path -LiteralPath $stage).Path
        if ([IO.Path]::GetDirectoryName($resolved) -ne $root -or
            (Get-Item -LiteralPath $resolved).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'Build directory could not be safely removed.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

function Get-CapturedGatewaySlot {
    param($Candidate, $Known, [ValidateSet('General', 'Automation')][string]$Surface, $Enrollment, [int]$GroupIndex, [string]$Service)
    $key = $Surface.ToLowerInvariant() + 'Gateway'
    $live = Invoke-GeneralGatewayCutover Observe -Surface $Surface
    if ($null -eq $Known -or !$Known.Contains($key)) {
        if ($live.slot -cne 'Primary' -or $live.imageId -cne (Get-LiveServiceImage $config.groups[$GroupIndex] $Service)) {
            throw "$Surface Gateway bootstrap does not match the owned primary service."
        }
    } elseif ($live.slot -cne $Known[$key].slot -or $live.imageId -cne $Known[$key].imageId) {
        throw "$Surface Gateway changed during capture."
    }
    $candidateImage = @($Candidate.groups[$GroupIndex].images | Where-Object { $_.service -ceq $Service })
    if ($candidateImage.Count -ne 1) { throw "$Surface Gateway candidate image is ambiguous." }
    $live.peerImageId = $candidateImage[0].id
    $live.controllerSha = $Enrollment.sha256
    $Candidate[$key] = @{
        slot = if ($live.slot -ceq 'Primary') { 'Secondary' } else { 'Primary' }
        imageId = $candidateImage[0].id
        peerImageId = $live.imageId
        controllerSha = $Enrollment.sha256
    }
    return $live
}

$capture = {
    param($CandidateRelease)
    $known = (Get-TargetDeploymentState -Path $statePath).lastGood
    if ($null -ne $known) { & $verify $known }
    $activeGateways = @{}
    if ($null -ne $generalGateway) {
        $activeGateways['generalGateway'] = Get-CapturedGatewaySlot -Candidate $CandidateRelease -Known $known -Surface General `
            -Enrollment $generalGateway -GroupIndex $generalGatewayGroupIndex -Service 'chatgpt-gateway'
    }
    if ($null -ne $automationGateway) {
        Assert-PairedGatewayCutover
        $activeGateways['automationGateway'] = Get-CapturedGatewaySlot -Candidate $CandidateRelease -Known $known -Surface Automation `
            -Enrollment $automationGateway -GroupIndex $automationGatewayGroupIndex -Service 'automation-gateway'
    }
    $baseline = Invoke-ReleasePreparation -Revision $CandidateRelease.revision -Baseline -SourceSha $(if ($known) { $known['sourceSha'] }) -Version $(if ($known) { $known['version'] }) -ActiveGateways $activeGateways
    foreach ($key in $activeGateways.Keys) {
        $baseline[$key] = $activeGateways[$key]
    }
    for ($i = 0; $i -lt $config.groups.Count; $i++) {
        if ($baseline.groups[$i].fingerprint -cne $CandidateRelease.groups[$i].fingerprint) {
            throw 'Compose settings changed while candidate images were built.'
        }
    }
    return $baseline
}

$verify = {
    param($Release)
    if ($Release.Contains('generalGateway')) {
        if ($null -eq $generalGateway) { throw 'The recorded General Gateway cutover configuration is missing.' }
        Invoke-GeneralGatewayCutover Verify $Release
    }
    if ($Release.Contains('automationGateway')) {
        if ($null -eq $automationGateway) { throw 'The recorded Automation Gateway cutover configuration is missing.' }
        Invoke-GeneralGatewayCutover Verify $Release -Surface Automation
    }
    for ($i = 0; $i -lt $config.groups.Count; $i++) {
        $group = $config.groups[$i]
        if ((Get-ComposeFingerprint $group) -cne $Release.groups[$i].fingerprint) {
            throw 'Compose configuration changed during the deployment.'
        }
        foreach ($image in $Release.groups[$i].images) {
            $gatewayKey = Get-GatewayServiceJournalKey $group $image.service
            $liveImage = if ($gatewayKey -and $Release.Contains($gatewayKey)) {
                $Release[$gatewayKey].imageId
            } else { Get-LiveServiceImage $group $image.service }
            if ((Get-ImageId $image.tag) -cne $image.id -or $liveImage -cne $image.id) {
                throw "Live image identity check failed for $($image.service)."
            }
        }
    }
}

$validateRecovery = {
    param($Pending)
    $hasCutover = $null -ne $generalGateway
    if ($Pending.previous.Contains('generalGateway') -ne $hasCutover -or
        $Pending.candidate.Contains('generalGateway') -ne $hasCutover -or
        $Pending.previous.Contains('automationGateway') -ne ($null -ne $automationGateway) -or
        $Pending.candidate.Contains('automationGateway') -ne ($null -ne $automationGateway)) {
        throw 'Gateway cutover enrollment changed while a release was pending.'
    }
    if (!$hasCutover) { return }
    [void](Get-GeneralGatewayCutoverScript)
    $pairs = [ordered]@{
        General = Get-TargetDeploymentGatewayRecoveryPair -Pending $Pending -Key 'generalGateway' `
            -GroupIndex $generalGatewayGroupIndex -Service 'chatgpt-gateway' -ControllerSha $generalGateway.sha256
    }
    if ($null -ne $automationGateway) {
        Assert-PairedGatewayCutover
        $pairs['Automation'] = Get-TargetDeploymentGatewayRecoveryPair -Pending $Pending -Key 'automationGateway' `
            -GroupIndex $automationGatewayGroupIndex -Service 'automation-gateway' -ControllerSha $automationGateway.sha256
    }
    Invoke-StaleApplyRecovery
    foreach ($surface in $pairs.Keys) {
        $active = Invoke-GeneralGatewayCutover Observe -Surface $surface
        Assert-TargetDeploymentGatewayRecoveryRoute -Active $active -Pair $pairs[$surface] -Phase $Pending.phase
    }
}

$stageRelease = if ($null -ne $generalGateway) {
    {
        param($Release)
        $timer = [Diagnostics.Stopwatch]::StartNew()
        Invoke-TargetDeploymentGatewaySequence -Operation Stage -Release $Release -InvokeCutover {
            param($Surface, $Operation, $GatewayRelease)
            $remaining = [int]$config.applySeconds - [int][Math]::Floor($timer.Elapsed.TotalSeconds)
            if ($remaining -lt 1) { throw [TimeoutException]::new('Gateway stage deadline elapsed.') }
            Invoke-GeneralGatewayCutover $Operation $GatewayRelease $remaining -Surface $Surface
        }
    }
}

$validateGatewayRehearsal = if ($null -ne $generalGateway) {
    {
        param($Active, $Retained, [bool]$RestoringOriginal)

        [void](Get-GeneralGatewayCutoverScript)
        if (!$RestoringOriginal -and (Test-Path -LiteralPath $activePath)) {
            throw 'A tracked deployment apply must settle before Gateway rehearsal.'
        }
        $approval = $generalGateway['rehearsalApproval']
        $activeGateway = $Active['generalGateway']
        $retainedGateway = $Retained['generalGateway']
        if ($approval -isnot [Collections.IDictionary] -or
            $activeGateway -isnot [Collections.IDictionary] -or $retainedGateway -isnot [Collections.IDictionary] -or
            $activeGateway['imageId'] -cnotmatch '^sha256:[0-9a-f]{64}$' -or
            $retainedGateway['imageId'] -cnotmatch '^sha256:[0-9a-f]{64}$' -or
            $activeGateway['imageId'] -ceq $retainedGateway['imageId'] -or
            $activeGateway.imageId -cne $approval['activeImage'] -or $retainedGateway.imageId -cne $approval['retainedImage'] -or
            $activeGateway['controllerSha'] -cne $generalGateway.sha256 -or
            $retainedGateway['controllerSha'] -cne $generalGateway.sha256 -or
            $activeGateway['slot'] -cnotin @('Primary', 'Secondary') -or
            $retainedGateway['slot'] -cnotin @('Primary', 'Secondary') -or $activeGateway.slot -ceq $retainedGateway.slot -or
            $activeGateway['peerImageId'] -cne $retainedGateway.imageId -or
            $retainedGateway['peerImageId'] -cne $activeGateway.imageId) {
            throw 'The settled General Gateway pair does not match its protected rehearsal approval.'
        }
        $fingerprint = Get-ComposeFingerprint $config.groups[$generalGatewayGroupIndex]
        foreach ($release in @($Active, $Retained)) {
            if ($release['revision'] -cnotmatch '^[0-9a-f]{40}$' -or @($release['groups']).Count -ne $config.groups.Count) {
                throw 'General Gateway rehearsal release inventory is invalid.'
            }
            $group = $release.groups[$generalGatewayGroupIndex]
            $image = @($group['images'] | Where-Object { $_.service -ceq 'chatgpt-gateway' })
            if ($image.Count -ne 1 -or $image[0].id -cne $release.generalGateway.imageId -or
                (Get-ImageId $image[0].tag) -cne $image[0].id -or
                $fingerprint -cne $group['fingerprint']) {
                throw 'General Gateway rehearsal no longer matches the owned release inventory.'
            }
        }
    }
}

$rehearseGateway = if ($null -ne $generalGateway) {
    {
        param($Desired, $Peer, [bool]$RestoringOriginal)

        $destination = @{
            revision = $Desired.revision
            generalGateway = @{
                slot = $Desired.generalGateway.slot
                imageId = $Desired.generalGateway.imageId
                peerImageId = $Peer.generalGateway.imageId
            }
        }
        $operation = if ($RestoringOriginal) { 'Restore' } else { 'Switch' }
        Invoke-GeneralGatewayCutover $operation $destination ([int]$config.rollbackSeconds)
        Invoke-GeneralGatewayCutover Verify $destination
    }
}

$apply = {
    param($Release)
    Invoke-StaleApplyRecovery
    if ($Release.Contains('generalGateway') -ne ($null -ne $generalGateway) -or
        $Release.Contains('automationGateway') -ne ($null -ne $automationGateway)) {
        throw 'The deployment journal and Gateway cutover configuration do not match.'
    }
    for ($i = 0; $i -lt $config.groups.Count; $i++) {
        $group = $config.groups[$i]
        if ((Get-ComposeFingerprint $group) -cne $Release.groups[$i].fingerprint) {
            throw 'The live Compose configuration no longer matches the release.'
        }
        foreach ($image in $Release.groups[$i].images) {
            if ((Get-ImageId $image.tag) -cne $image.id) { throw 'Retained image tag no longer identifies the expected image.' }
        }
    }
    $seconds = if ($Release.baseline) { [int]$config.rollbackSeconds } else { [int]$config.applySeconds }
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $cutover = {
        param($Surface, $Operation, $GatewayRelease)
        $remaining = $seconds - [int][Math]::Floor($elapsed.Elapsed.TotalSeconds)
        if ($remaining -lt 1) { throw [TimeoutException]::new('Gateway cutover deadline elapsed.') }
        Invoke-GeneralGatewayCutover $Operation $GatewayRelease $remaining -Surface $Surface
    }
    if ($Release.Contains('generalGateway') -and $Release.baseline) {
        Invoke-TargetDeploymentGatewaySequence -Operation Restore -Release $Release -InvokeCutover $cutover
    }
    for ($i = 0; $i -lt $config.groups.Count; $i++) {
        $group = $config.groups[$i]
        $overlay = Join-Path $root ("images-" + [guid]::NewGuid().ToString('N') + '.json')
        $services = [ordered]@{}
        foreach ($image in $Release.groups[$i].images) {
            if (!(Get-GatewayServiceJournalKey $group $image.service)) {
                $services[$image.service] = @{ image = $image.tag }
            }
        }
        if ($services.Count -eq 0) { continue }
        @{ services = $services } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $overlay
        # A canceled Compose client can leave an in-flight daemon rename. Retry only the
        # same rollback images, within one deadline, while the daemon settles.
        $attempts = if ($Release.baseline) { 3 } else { 1 }
        for ($attempt = 1; $attempt -le $attempts; $attempt++) {
            $remaining = $seconds - [int][Math]::Floor($elapsed.Elapsed.TotalSeconds)
            if ($remaining -lt 1) { throw [TimeoutException]::new('Compose deployment deadline elapsed.') }
            $composeApply = (Get-ComposeArgument $group) + @('-f', $overlay, 'up', '--detach', '--no-deps', '--no-build',
                '--pull', 'never', '--wait', '--wait-timeout', [string]($remaining + 5)) + @($services.Keys)
            try {
                [void](Invoke-Tool $docker $composeApply $remaining -TracksApply)
                break
            }
            catch {
                if ($attempt -eq $attempts -or $elapsed.Elapsed.TotalSeconds -ge $seconds) { throw }
                Start-Sleep -Seconds 1
            }
        }
    }
    if ($Release.Contains('generalGateway') -and !$Release.baseline) {
        Invoke-TargetDeploymentGatewaySequence -Operation Switch -Release $Release -InvokeCutover $cutover
    }
}


function Invoke-OverlayRetention {
    # Compose stores the applied overlay path in the container label. Include stopped
    # containers and explicit file mounts, and leave all files in place if Docker lookup fails.
    $references = [Collections.Generic.List[string]]::new()
    foreach ($group in $config.groups) {
        foreach ($file in $group.files) { $references.Add([string]$file) }
        if ($group.Contains('envFile')) { $references.Add([string]$group.envFile) }
    }
    $ids = Invoke-Tool $docker @('ps', '--all', '--no-trunc', '--quiet') 30
    $template = '{{index .Config.Labels "com.docker.compose.project.config_files"}}{{range .Mounts}}{{println .Source}}{{end}}'
    foreach ($id in ($ids -split '\r?\n')) {
        if (!$id) { continue }
        $references.Add((Invoke-Tool $docker @('inspect', '--type', 'container', '--format', $template, $id) 30))
    }
    foreach ($file in (Get-ChildItem -LiteralPath $root -Filter 'images-*.json' -File)) {
        if ($file.Name -cnotmatch '^images-[0-9a-f]{32}\.json$' -or
            $file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { continue }
        if ($references.Where({ $_.Contains($file.Name, [StringComparison]::OrdinalIgnoreCase) }, 'First').Count -eq 0) {
            [IO.File]::Delete($file.FullName)
        }
    }
}

function Invoke-ReleaseRetention {
    try {
        $lock = [IO.File]::Open("$statePath.lock", 'OpenOrCreate', 'ReadWrite', 'None')
    }
    catch [IO.IOException] { return }
    try {
        $saved = Get-TargetDeploymentState -Path $statePath
        if ($null -ne $saved.pending -or $null -eq $saved.lastGood) { return }
        Invoke-OverlayRetention
        $retained = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($release in @($saved.lastGood, $saved.previousGood)) {
            if (!$release) { continue }
            foreach ($groupEntry in $release.groups) {
                foreach ($image in $groupEntry.images) { [void]$retained.Add($image.tag) }
            }
        }
        foreach ($group in $config.groups) {
            $prefix = "localhost/contexthub-target-$($group.project)"
            $list = Invoke-Tool $docker @('image', 'ls', '--format', '{{.Repository}}:{{.Tag}}', $prefix) 30
            $pattern = '^' + [regex]::Escape($prefix) + ':[0-9a-f]{32}-[0-9]+-[0-9]+$'
            foreach ($tag in ($list -split '\r?\n')) {
                if ($tag -cmatch $pattern -and !$retained.Contains($tag)) {
                    try { [void](Invoke-Tool $docker @('image', 'rm', $tag) 30) }
                    catch { Write-Verbose 'A retired deployment tag remains in use.' }
                }
            }
        }
    }
    finally { $lock.Dispose() }
}

$result = Invoke-TargetDeploymentTransaction -StatePath $statePath -GetCandidate $getCandidate -Build $build `
    -Capture $capture -Apply $apply -Verify $verify -PrepareRollback $prepareRollback -ValidateRecovery $validateRecovery `
    -StageRelease $stageRelease -ValidateState { param($State) Assert-TargetDeploymentGatewayState $State ($null -ne $automationGateway) } `
    -GatewayRehearsal $gatewayRehearsal -ValidateGatewayRehearsal $validateGatewayRehearsal `
    -RehearseGateway $rehearseGateway
if ($result.Stage -cne 'Enrollment' -and $result.Stage -cnotlike 'GatewayRehearsal*' -and
    ($result.Status -cin @('Applied', 'Recovered', 'RolledBack', 'Rejected') -or
     ($result.Status -ceq 'Busy' -and $result.Stage -ceq 'Stage'))) {
    try { Invoke-ReleaseRetention }
    catch { Write-Verbose 'Deployment is settled, but some generated files or tags were retained.' }
}
$result
