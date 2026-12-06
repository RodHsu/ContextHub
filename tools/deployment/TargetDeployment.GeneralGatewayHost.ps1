#Requires -Version 7.4

function Get-GeneralGatewayComposeOverlay {
    param($Settings, [scriptblock]$Compose, [string]$Slot, [string]$ImageId)
    $model = & $Compose @('config', '--no-interpolate', '--no-path-resolution', '--no-env-resolution', '--format', 'json') $null |
        ConvertFrom-Json -AsHashtable -ErrorAction Stop
    $target = Get-GatewayCutoverTarget $Settings.Edge
    $primaryService = $target.Service
    $secondaryService = "$primaryService-secondary"
    $primary = $model['services'][$primaryService]
    $network = $Settings.NetworkKey
    $declaredNetwork = $model['networks'][$network]
    if ($primary -isnot [Collections.IDictionary] -or $model['services'].Contains($secondaryService) -or
        $primary['networks'] -isnot [Collections.IDictionary] -or
        $primary.Contains('container_name') -or $primary.Contains('network_mode') -or
        $primary.Contains('hostname') -or $primary.Contains('domainname') -or $primary.Contains('mac_address') -or
        ($null -ne $declaredNetwork -and
            ($declaredNetwork['name'] -cne $Settings.NetworkName -or !$declaredNetwork['external']))) {
        throw 'General Gateway Compose inputs do not match the protected slot contract.'
    }
    $environment = $primary['environment']
    $composeSurface = if ($environment -is [Collections.IDictionary]) { $environment['ChatGptGateway__Surface'] }
    if (($target.Surface -ceq 'Automation' -and $composeSurface -cne 'Automation') -or
        ($target.Surface -ceq 'General' -and $composeSurface -and $composeSurface -cne 'General')) {
        throw 'Gateway Compose surface does not match its protected route.'
    }
    $primaryNetworks = $primary['networks'][$network]
    if ($null -ne $primaryNetworks -and $primaryNetworks -isnot [Collections.IDictionary]) {
        throw 'General Gateway edge network declaration is invalid.'
    }
    $secondary = ConvertTo-Json -InputObject $primary -Depth 60 -WarningAction Stop | ConvertFrom-Json -AsHashtable
    [void]$secondary.Remove('ports')
    foreach ($attachment in $secondary['networks'].Values) {
        if ($null -eq $attachment) { continue }
        foreach ($identity in @('aliases', 'ipv4_address', 'ipv6_address', 'link_local_ips', 'mac_address')) {
            [void]$attachment.Remove($identity)
        }
    }
    $secondary['networks'][$network] = @{
        aliases = @($Settings.SecondaryAlias)
        ipv4_address = $Settings.Addresses.Secondary
    }
    $primaryOverlay = @{ networks = @{ $network = @{ ipv4_address = $Settings.Addresses.Primary } } }
    $services = @{ $primaryService = $primaryOverlay; $secondaryService = $secondary }
    if ($Slot -ceq 'Primary') {
        $primaryOverlay['image'] = $ImageId
    }
    if ($Slot -ceq 'Secondary') { $secondary['image'] = $ImageId }
    $overlay = @{ services = $services }
    if ($null -eq $declaredNetwork) {
        $overlay['networks'] = @{ $network = @{ external = $true; name = $Settings.NetworkName } }
    }
    return ConvertTo-Json -InputObject $overlay -Depth 64 -Compress -WarningAction Stop
}

function Get-GeneralGatewayHostSlot {
    param($Settings, [scriptblock]$Compose, [string]$Overlay, [ValidateSet('Primary', 'Secondary')][string]$Slot, [switch]$AllowMissing)
    $primaryService = (Get-GatewayCutoverTarget $Settings.Edge).Service
    $service = if ($Slot -ceq 'Primary') { $primaryService } else { "$primaryService-secondary" }
    $id = & $Compose @('ps', '--all', '--quiet', $service) $Overlay
    if (!$id -and $AllowMissing) { return $null }
    if ($id -cnotmatch '^[0-9a-f]{64}$') { throw "Expected one owned General Gateway container in $Slot." }
    $template = '{{.Image}}|{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}|{{index .Config.Labels "com.docker.compose.project"}}|{{index .Config.Labels "com.docker.compose.service"}}|{{index .Config.Labels "com.docker.compose.container-number"}}|{{index .Config.Labels "com.docker.compose.oneoff"}}'
    $owned = (Invoke-GatewayNginxDocker @('inspect', '--type', 'container', '--format', $template, $id)).Split('|')
    if ($owned.Count -ne 7 -or $owned[0] -cnotmatch '^sha256:[0-9a-f]{64}$' -or
        $owned[3] -cne $Settings.Project -or $owned[4] -cne $service -or $owned[5] -cne '1' -or
        $owned[6] -ine 'False') {
        throw "General Gateway container ownership changed in $Slot."
    }
    $networks = Invoke-GatewayNginxDocker @('inspect', '--type', 'container', '--format', '{{json .NetworkSettings.Networks}}', $id) |
        ConvertFrom-Json -AsHashtable -ErrorAction Stop
    $address = $Settings.Addresses[$Slot]
    $network = $networks[$Settings.NetworkName]
    $running = $owned[1] -ceq 'running'
    if ($network['NetworkID'] -cne $Settings.NetworkId -or
        ($running -and ($network['IPAddress'] -cne $address -or $network['EndpointID'] -cnotmatch '^[0-9a-f]{64}$')) -or
        (!$running -and $network['IPAMConfig']['IPv4Address'] -cne $address)) {
        throw "General Gateway network identity changed in $Slot."
    }
    return @{
        Slot = $Slot; Address = $address; ImageId = $owned[0]; ContainerId = $id
        EndpointId = $network['EndpointID']; Healthy = $running -and $owned[2] -ceq 'healthy'
    }
}

function Assert-GeneralGatewayHostNetwork {
    param($Settings, $Slot, [switch]$RequireHealthy)
    $network = Invoke-GatewayNginxDocker @('network', 'inspect', '--format', '{{json .}}', $Settings.NetworkId) |
        ConvertFrom-Json -AsHashtable -ErrorAction Stop
    if ($network['Id'] -cne $Settings.NetworkId -or $network['Name'] -cne $Settings.NetworkName -or !$network['Internal'] -or
        !$network['Containers'].Contains($Settings.Edge.ContainerId)) {
        throw 'Nginx is outside the protected General Gateway internal network.'
    }
    $primary = [Net.IPAddress]::Parse($Settings.Addresses.Primary)
    $secondary = [Net.IPAddress]::Parse($Settings.Addresses.Secondary)
    $reservedSlots = @(foreach ($range in $network['IPAM']['Config']) {
        [Net.IPNetwork]$subnet = [Net.IPNetwork]::new([Net.IPAddress]::Any, 0)
        [Net.IPNetwork]$pool = [Net.IPNetwork]::new([Net.IPAddress]::Any, 0)
        if ([Net.IPNetwork]::TryParse([string]$range['Subnet'], [ref]$subnet) -and
            [Net.IPNetwork]::TryParse([string]$range['IPRange'], [ref]$pool) -and
            $subnet.Contains($primary) -and $subnet.Contains($secondary) -and
            !$pool.Contains($primary) -and !$pool.Contains($secondary) -and
            $range['Gateway'] -cnotin @($Settings.Addresses.Primary, $Settings.Addresses.Secondary)) { $range }
    })
    if ($reservedSlots.Count -ne 1) { throw 'General Gateway slot addresses are not reserved outside a single dynamic IP pool.' }
    if ($null -eq $Slot) { return }
    $expected = if ($Slot.Healthy -or $Slot.EndpointId) { $Slot.ContainerId } else { '' }
    $atAddress = @($network['Containers'].GetEnumerator() | Where-Object { ($_.Value['IPv4Address'] -split '/')[0] -ceq $Slot.Address })
    if (($expected -and ($atAddress.Count -ne 1 -or $atAddress[0].Key -cne $expected -or
            $atAddress[0].Value['EndpointID'] -cne $Slot.EndpointId)) -or (!$expected -and $atAddress.Count)) {
        throw 'The protected General Gateway address belongs to an unexpected endpoint.'
    }
    if ($RequireHealthy -and !$Slot.Healthy) { throw 'The General Gateway slot is not healthy.' }
}

function Assert-GeneralGatewayHostSetting {
    param($Settings)
    Assert-GatewayNginxSetting $Settings.Edge
    if ($Settings.Project -cnotmatch '^[a-z0-9][a-z0-9_-]+$' -or
        $Settings.NetworkKey -cnotmatch '^[a-z0-9][a-z0-9_-]*$' -or
        $Settings.NetworkName -cnotmatch '^[a-z0-9][a-z0-9_.-]*$' -or
        $Settings.NetworkId -cnotmatch '^[0-9a-f]{64}$' -or
        $Settings.SecondaryAlias -cnotmatch '^[a-z0-9][a-z0-9-]*$' -or
        $Settings.Addresses.Primary -ceq $Settings.Addresses.Secondary) {
        throw 'Invalid protected General Gateway host settings.'
    }
    foreach ($slot in @('Primary', 'Secondary')) {
        $address = $null
        if (![Net.IPAddress]::TryParse([string]$Settings.Addresses[$slot], [ref]$address) -or
            $address.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
            $address.ToString() -cne $Settings.Addresses[$slot]) {
            throw 'General Gateway requires a canonical IPv4 address for each owned slot.'
        }
    }
}

function Invoke-GeneralGatewayHostOperation {
    param(
        $Settings,
        [scriptblock]$Compose,
        [ValidateSet('Observe', 'Verify', 'Stage', 'Switch', 'Restore')][string]$Operation,
        [ValidateSet('Primary', 'Secondary')][string]$Slot,
        [string]$ImageId,
        [string]$PeerImageId
    )
    Assert-GeneralGatewayHostSetting $Settings
    # Both surfaces reload the same Nginx master. Hold this across the slot
    # checks and mutation so a second controller cannot replace a checked slot.
    $mutex = [Threading.Mutex]::new($false, "Global\ContextHub.NginxGateway.$($Settings.Edge.ContainerId)")
    $acquired = $false
    try {
        try { $acquired = $mutex.WaitOne(0) }
        catch [Threading.AbandonedMutexException] {
            $acquired = $true
            if ($Operation -cnotin @('Observe', 'Verify', 'Restore')) {
                throw 'The shared Nginx Gateway lock was abandoned; verify or restore before switching.'
            }
        }
        if (!$acquired) { throw 'The shared Nginx Gateway lock is busy.' }
        Invoke-GatewayHostOperationLocked @PSBoundParameters
    } finally {
        if ($acquired) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}

function Invoke-GatewayHostOperationLocked {
    param(
        $Settings,
        [scriptblock]$Compose,
        [ValidateSet('Observe', 'Verify', 'Stage', 'Switch', 'Restore')][string]$Operation,
        [ValidateSet('Primary', 'Secondary')][string]$Slot,
        [string]$ImageId,
        [string]$PeerImageId
    )
    if ($Operation -cne 'Observe' -and (!$Slot -or $ImageId -cnotmatch '^sha256:[0-9a-f]{64}$')) {
        throw 'Expected a protected General Gateway slot and image.'
    }
    if ($Operation -cin @('Stage', 'Switch', 'Restore') -and $PeerImageId -cnotmatch '^sha256:[0-9a-f]{64}$') {
        throw 'Expected a protected peer Gateway image.'
    }
    $edge = $Settings.Edge
    $active = Get-GatewayNginxRoute $edge
    $overlay = Get-GeneralGatewayComposeOverlay $Settings $Compose
    $current = Get-GeneralGatewayHostSlot $Settings $Compose $overlay $active.Slot
    Assert-GeneralGatewayHostNetwork $Settings $current
    if ($current.Address -cne $active.Address) { throw 'The live Nginx route points outside its owned General Gateway slot.' }
    if ($Operation -ceq 'Observe') { return "$($current.Slot)|$($current.ImageId)" }
    if ($Operation -ceq 'Verify') {
        if ($current.Slot -cne $Slot -or $current.ImageId -cne $ImageId -or !$current.Healthy) {
            throw 'The live General Gateway does not match the expected healthy slot and image.'
        }
        Assert-GatewayNginxReady $edge $active
        return
    }

    $peerSlot = if ($Slot -ceq 'Primary') { 'Secondary' } else { 'Primary' }
    $expectedActiveImage = if ($current.Slot -ceq $Slot) { $ImageId } else { $PeerImageId }
    if ($current.ImageId -cne $expectedActiveImage -or
        ($Operation -cne 'Restore' -and ($current.Slot -cne $peerSlot -or !$current.Healthy))) {
        throw 'The active General Gateway no longer matches the release peer.'
    }
    if ($Operation -ceq 'Stage') {
        $inactive = Get-GeneralGatewayHostSlot $Settings $Compose $overlay $Slot -AllowMissing
        $freshSecondary = $Slot -ceq 'Secondary' -and $null -eq $inactive
        if ($null -eq $inactive) {
            $inactive = @{ Address = $Settings.Addresses[$Slot]; Healthy = $false; EndpointId = ''; ContainerId = '' }
        }
        Assert-GeneralGatewayHostNetwork $Settings $inactive
        Assert-GatewayNginxSlotAvailable $edge $Slot -FreshSecondary:$freshSecondary
        if ((Invoke-GatewayNginxDocker @('image', 'inspect', '--format', '{{.Id}}', $ImageId)) -cne $ImageId) {
            throw 'The staged General Gateway image cannot be verified.'
        }
        $overlay = Get-GeneralGatewayComposeOverlay $Settings $Compose $Slot $ImageId
        $primaryService = (Get-GatewayCutoverTarget $edge).Service
        $service = if ($Slot -ceq 'Primary') { $primaryService } else { "$primaryService-secondary" }
        [void](& $Compose @('up', '--detach', '--no-deps', '--no-build', '--pull', 'never', '--wait', $service) $overlay)
    }
    $desired = Get-GeneralGatewayHostSlot $Settings $Compose $overlay $Slot
    Assert-GeneralGatewayHostNetwork $Settings $desired -RequireHealthy
    if ($desired.ImageId -cne $ImageId) { throw 'The desired General Gateway image differs from the journal.' }
    if ($Operation -ceq 'Stage') {
        [void](Invoke-GatewayNginxGet $edge "http://$($desired.Address):$($edge.BackendPort)/health/ready")
        if ((Get-GatewayNginxOAuthIdentity $edge $desired.Address) -cne (Get-GatewayNginxOAuthIdentity $edge $current.Address)) {
            throw 'The staged General Gateway OAuth signing key differs from the retained slot.'
        }
        return
    }
    $peer = Get-GeneralGatewayHostSlot $Settings $Compose $overlay $peerSlot -AllowMissing
    if ($null -eq $peer -and $Operation -ceq 'Restore' -and $current.Slot -ceq $Slot) {
        $peer = @{ Slot = $peerSlot; Address = $Settings.Addresses[$peerSlot] }
    } elseif (!$peer -or $peer.ImageId -cne $PeerImageId) {
        throw 'The peer General Gateway image differs from the journal.'
    } else {
        Assert-GeneralGatewayHostNetwork $Settings $peer
    }
    Invoke-GatewayNginxSwitch $edge $desired $peer -Restore:($Operation -ceq 'Restore')
}
