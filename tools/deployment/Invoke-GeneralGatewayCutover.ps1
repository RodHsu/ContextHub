#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Enrollment', 'Observe', 'Verify', 'Stage', 'Switch', 'Restore')][string]$Operation,
    [ValidateSet('Primary', 'Secondary')][string]$Slot,
    [string]$ImageId,
    [string]$PeerImageId,
    [string]$Revision,
    [ValidateSet('General', 'Automation')][string]$Surface = 'General'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$expectedConfig = 'CONFIG_SHA256_AT_ENROLLMENT'
$configName = if ($Surface -ceq 'Automation') { 'automation-gateway-host.json' } else { 'general-gateway-host.json' }
$configItem = Get-Item -LiteralPath (Join-Path $PSScriptRoot $configName)
if ($configItem.PSIsContainer -or $configItem.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
    (Get-FileHash -LiteralPath $configItem.FullName -Algorithm SHA256).Hash -cne $expectedConfig) {
    throw 'General Gateway configuration differs from its protected enrollment pin.'
}
$config = Get-Content -LiteralPath $configItem.FullName -Raw | ConvertFrom-Json -AsHashtable
if ($config['composeAdapter'] -cnotmatch '^[a-zA-Z0-9_-]+[.]ps1$' -or
    $config['composeAdapter'] -ieq 'Invoke-GeneralGatewayCutover.ps1' -or
    $config['composeAdapter'] -ieq (Split-Path -Leaf $PSCommandPath) -or
    $config['pinnedScripts'] -isnot [Collections.IDictionary]) {
    throw 'Invalid protected General Gateway Compose adapter.'
}
$dependencies = @('TargetDeployment.Transaction.ps1', 'TargetDeployment.GeneralGatewayNginx.ps1',
    'TargetDeployment.GeneralGatewayHost.ps1', [string]$config.composeAdapter)
foreach ($name in $dependencies) {
    $script = Get-Item -LiteralPath (Join-Path $PSScriptRoot $name)
    $expected = $config.pinnedScripts[$name]
    if ($script.PSIsContainer -or $script.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        $expected -cnotmatch '^[A-F0-9]{64}$' -or
        (Get-FileHash -LiteralPath $script.FullName -Algorithm SHA256).Hash -cne $expected) {
        throw 'A protected General Gateway controller dependency differs from its pin.'
    }
}
if ($Operation -cin @('Stage', 'Switch', 'Restore') -and $Revision -cnotmatch '^[0-9a-f]{40}$') {
    throw 'A pinned target revision is required for a General Gateway mutation.'
}
. (Join-Path $PSScriptRoot 'TargetDeployment.Transaction.ps1')
. (Join-Path $PSScriptRoot 'TargetDeployment.GeneralGatewayNginx.ps1')
. (Join-Path $PSScriptRoot 'TargetDeployment.GeneralGatewayHost.ps1')

if ((Get-GatewayCutoverTarget $config.settings.Edge).Surface -cne $Surface) {
    throw 'Gateway surface differs from its protected enrollment.'
}
if ($Operation -ceq 'Enrollment') {
    $settings = $config.settings
    $edge = $settings.Edge
    Assert-GeneralGatewayHostSetting $settings
    $stateFile = [IO.Path]::GetFullPath($edge.StatePath)
    if ($IsWindows) { $stateFile = $stateFile.ToUpperInvariant() }
    $fenceIdentity = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($stateFile)))
    [ordered]@{
        contract = 'ContextHub.GatewaySlots.v1'
        surface = $Surface
        masterContainerId = $edge.ContainerId
        probePort = [int]$edge.ProbePort
        includePath = $edge.IncludePath
        fenceIdentity = $fenceIdentity
        slotAddresses = @($settings.Addresses.Primary, $settings.Addresses.Secondary)
    } | ConvertTo-Json -Compress
    return
}

$composePath = Join-Path $PSScriptRoot $config.composeAdapter
$invokeCompose = {
    param([string[]]$Command, [AllowNull()][string]$OverlayJson)
    & $composePath -Command $Command -OverlayJson $OverlayJson -Revision $Revision
}
$arguments = @{
    Settings = $config.settings; Compose = $invokeCompose; Operation = $Operation
    ImageId = $ImageId; PeerImageId = $PeerImageId
}
if ($PSBoundParameters.ContainsKey('Slot')) { $arguments.Slot = $Slot }
Invoke-GeneralGatewayHostOperation @arguments
