#Requires -Version 7.4

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../TargetDeployment.GeneralGatewayNginx.ps1')

function Get-GatewayNginxRoute {
    param($Edge)

    if ($Edge.Surface -cne $script:fixture.Surface) { throw 'Unexpected fixture surface.' }
    if ($script:fixture.Reloads -eq 0) { return $script:fixture.Active }

    $script:fixture.ActiveProbes++
    if ($script:fixture.ActiveProbes -le $script:fixture.OldActiveProbes) { return $script:fixture.Active }
    return $script:fixture.Target
}

function Get-GatewayNginxDiskRoute {
    param($Edge)

    if ($Edge.Surface -cne $script:fixture.Surface) { throw 'Unexpected fixture surface.' }
    return $script:fixture.Disk
}

function Invoke-GatewayNginxGet {
    param($Edge, [string]$Url, [switch]$ResponseHeaders)

    if ($Url -ceq "http://$($script:fixture.Desired.Address):$($Edge.BackendPort)/health/ready" -and !$ResponseHeaders) {
        return ''
    }
    if ($Url -cne "http://127.0.0.1:$($Edge.ProbePort)/ready" -or !$ResponseHeaders) {
        throw 'Unexpected fixture probe.'
    }

    $index = [Math]::Min($script:fixture.ReadyProbes, $script:fixture.Responses.Count - 1)
    $script:fixture.ReadyProbes++
    $oldGeneration = $script:fixture.Active.Generation
    $oldUpstream = "$($script:fixture.Active.Address):$($Edge.BackendPort)"
    $newGeneration = $script:fixture.Target.Generation
    $newUpstream = "$($script:fixture.Desired.Address):$($Edge.BackendPort)"
    $headers = switch ($script:fixture.Responses[$index]) {
        'New'                  { @($newGeneration, $newUpstream) }
        'Old'                  { @($oldGeneration, $oldUpstream) }
        'MixedOldGeneration'   { @($oldGeneration, $newUpstream) }
        'MixedOldUpstream'     { @($newGeneration, $oldUpstream) }
        'Unknown'              { @(('3' * 32), $oldUpstream) }
        'Missing'              { return "HTTP/1.1 200 OK$([Environment]::NewLine)X-ContextHub-Generation: $oldGeneration" }
        'Duplicate'            { @($oldGeneration, $oldUpstream) }
        'NativeError'          { throw 'General Gateway Nginx command failed.' }
        default                { throw 'Unexpected fixture response.' }
    }

    $lines = @('HTTP/1.1 200 OK', "X-ContextHub-Generation: $($headers[0])", "X-ContextHub-Upstream: $($headers[1])")
    if ($script:fixture.Responses[$index] -ceq 'Duplicate') { $lines += 'X-ContextHub-Upstream: invalid' }
    return $lines -join [Environment]::NewLine
}

function Get-GatewayNginxWorker {
    param($Edge)

    if ($Edge.Surface -cne $script:fixture.Surface) { throw 'Unexpected fixture surface.' }
    return @(
        @{ Kind = 'master'; Identity = '1:1'; ProcessId = '1' }
        @{ Kind = 'worker'; Identity = '2:2'; ProcessId = '2' }
    )
}

function Get-GatewayNginxFence {
    param($Edge, $Active)

    if ($Edge.Surface -cne $script:fixture.Surface -or $Active.Generation -cne $script:fixture.Active.Generation) {
        throw 'Unexpected fixture fence request.'
    }
    return @{ Master = '1:1'; Draining = @{} }
}

function Write-TargetDeploymentState {
    param([string]$Path, $State)

    if ($Path -cne $script:fixture.Edge.StatePath -or $State.Master -cne '1:1') { throw 'Unexpected fixture state write.' }
    $script:fixture.FenceWrites++
}

function Invoke-GatewayNginxDocker {
    param([string[]]$Arguments)

    if ($Arguments[0] -ceq 'cp') {
        $include = [IO.File]::ReadAllText($Arguments[1])
        $newGeneration = [regex]::Match($include, '\|([0-9a-f]{32})\|\$pid').Groups[1].Value
        if (!$newGeneration -or $newGeneration -ceq $script:fixture.Active.Generation) {
            throw 'Fixture did not capture a new route generation.'
        }
        $script:fixture.Target.Generation = $newGeneration
    }
    elseif (($Arguments | Select-Object -Last 2) -join ' ' -ceq '-s reload') {
        $script:fixture.Reloads++
    }
    elseif ($Arguments[2] -cnotin @('mv', 'rm', 'nginx')) {
        throw 'Unexpected fixture native command.'
    }
    return ''
}

function Test-GatewayNginxSwitchScenario {
    param(
        [string]$Surface,
        [string[]]$Responses,
        [string]$ExpectedError,
        [int]$ReadyProbeCount = 1,
        [int]$OldActiveProbes = 0,
        [switch]$Timeout,
        [switch]$DivergentDisk,
        [switch]$AlreadySelected
    )

    $scratch = [IO.Directory]::CreateTempSubdirectory('contexthub-nginx-ready-')
    try {
        $bootstrapGeneration = '1' * 32
        $oldSlot = if ($AlreadySelected) { 'Secondary' } else { 'Primary' }
        $active = @{ Slot = $oldSlot; Address = '192.0.2.2'; Generation = $bootstrapGeneration; Worker = '2' }
        $primary = @{ Slot = 'Primary'; Address = '192.0.2.2' }
        $secondary = @{ Slot = 'Secondary'; Address = '192.0.2.3' }
        if ($AlreadySelected) { $active.Address = $secondary.Address }
        $disk = $active.Clone()
        if ($DivergentDisk) { $disk.Generation = '2' * 32 }
        $script:fixture = @{
            Surface = $Surface
            Active = $active
            Disk = $disk
            Desired = $secondary
            Target = @{ Slot = $secondary.Slot; Address = $secondary.Address; Generation = '' }
            Edge = @{
                Surface = $Surface
                ContainerId = 'a' * 64
                IncludePath = '/etc/nginx/test-nginx.inc'
                ProbePort = 8081
                BackendPort = 8080
                BootstrapGeneration = $bootstrapGeneration
                StatePath = Join-Path $scratch.FullName 'worker-fence.json'
            }
            Responses = $Responses
            Reloads = 0
            ReadyProbes = 0
            ActiveProbes = 0
            FenceWrites = 0
            OldActiveProbes = $OldActiveProbes
        }
        $waitSeconds = if ($Timeout) { 1 } else { 5 }
        $failure = $null
        try {
            Invoke-GatewayNginxSwitch $script:fixture.Edge $secondary $primary -WaitSeconds $waitSeconds -Restore
        }
        catch { $failure = $_ }
        if ($ExpectedError) {
            if ($null -eq $failure -or $failure.Exception.Message -cne $ExpectedError) {
                throw "Unexpected exception for $Surface $Responses. $($failure.Exception.Message)"
            }
        }
        elseif ($null -ne $failure) { throw $failure }

        if ($Timeout) {
            if ($failure.Exception -isnot [TimeoutException] -or $script:fixture.ReadyProbes -lt 2) {
                throw 'Persistent predecessor must only leave the strict readiness loop through its timeout.'
            }
        }
        elseif ($script:fixture.ReadyProbes -ne $ReadyProbeCount) {
            throw "Unexpected readiness probe count for $Surface $Responses."
        }

        $expectedWrites = if ($AlreadySelected) { 0 } else { 1 }
        if ($script:fixture.Reloads -ne $expectedWrites -or $script:fixture.FenceWrites -ne $expectedWrites) {
            throw "Unexpected reload or fence count for $Surface $Responses."
        }
        if ($OldActiveProbes -gt 0 -and $script:fixture.ActiveProbes -le $script:fixture.ReadyProbes) {
            throw 'Readiness must wait for active to report the selected generation.'
        }
    }
    finally {
        $scratch.Delete()
    }
}

$wrongSlot = 'Nginx did not reach the expected General Gateway slot.'
$timedOut = 'Nginx did not load the requested General Gateway generation.'
foreach ($surface in @('General', 'Automation')) {
    Test-GatewayNginxSwitchScenario -Surface $surface -Responses @('New')
    Test-GatewayNginxSwitchScenario -Surface $surface -Responses @('Old', 'New') -ReadyProbeCount 2 -OldActiveProbes 1
    foreach ($invalid in @('MixedOldGeneration', 'MixedOldUpstream', 'Unknown', 'Missing', 'Duplicate')) {
        Test-GatewayNginxSwitchScenario -Surface $surface -Responses @($invalid, 'New') -ExpectedError $wrongSlot
    }
    Test-GatewayNginxSwitchScenario -Surface $surface -Responses @('NativeError', 'New') -ExpectedError 'General Gateway Nginx command failed.'
    Test-GatewayNginxSwitchScenario -Surface $surface -Responses @('Old') -ExpectedError $timedOut -Timeout
    Test-GatewayNginxSwitchScenario -Surface $surface -Responses @('Old', 'New') -ExpectedError $wrongSlot -DivergentDisk
    Test-GatewayNginxSwitchScenario -Surface $surface -Responses @('Unknown', 'New') -ExpectedError $wrongSlot -AlreadySelected
    Test-GatewayNginxSwitchScenario -Surface $surface -Responses @('New') -DivergentDisk
    Test-GatewayNginxSwitchScenario -Surface $surface -Responses @('Old') -AlreadySelected
}

'GATEWAY_NGINX_KNOWN_PREDECESSOR_PASS (26 cases)'
