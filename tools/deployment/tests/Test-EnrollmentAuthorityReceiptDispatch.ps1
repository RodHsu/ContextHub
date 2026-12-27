#Requires -Version 7.6
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Broker.ps1')
Add-Type -Path (Join-Path $PSScriptRoot 'EnrollmentDispatchFixture.cs')
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
try { $sid=$identity.User.Value } finally { $identity.Dispose() }
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$context=@{Root=$root;Binding=('A'*64);Profile=@{expectedSid=$sid;machineName=[Environment]::MachineName;
    providerId=[guid]::NewGuid();windowId=[guid]::NewGuid();epoch=7}}
$script:mode='Accepted';$script:factoryCalls=0;$script:sessions=@()
function Open-EnrollmentBrokerSession {
    param([hashtable]$Context)
    $script:factoryCalls++
    [EnrollmentDispatchSession]::Provider=if ($script:mode -ceq 'WrongProvider') { [guid]::NewGuid() } else { $Context.Profile.providerId }
    [EnrollmentDispatchSession]::Window=$Context.Profile.windowId
    [EnrollmentDispatchSession]::Epoch=$Context.Profile.epoch
    [EnrollmentDispatchSession]::Binding=$Context.Binding
    [EnrollmentDispatchSession]::Ticket=$Context.Request.Ticket
    [EnrollmentDispatchSession]::Mode=$script:mode
    $script:sessions=@([EnrollmentDispatchSession]::new(),[EnrollmentDispatchSession]::new())
    return ,$script:sessions
}
$requestId=[guid]::NewGuid().ToString('D');$ticket=[guid]::NewGuid().ToString('D')
$valid='{"version":1,"requestId":"'+$requestId+'","ticket":"'+$ticket+'","action":"Receipt","operation":"Install","prefix":0}'
function Invoke-ReceiptCase([string]$Text) {
    $stream=[IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($Text))
    try { Invoke-EnrollmentBrokerDispatch $context $stream } finally { $stream.Dispose() }
}
foreach ($mode in 'Accepted','NotConfirmed','ConfirmationLost','WrongProvider') {
    $script:mode=$mode
    [EnrollmentDispatchSession]::Consumed=0;[EnrollmentDispatchSession]::Admissions=0;[EnrollmentDispatchSession]::ReadOnlyTransactions=0
    if ($mode -in 'Accepted','NotConfirmed') {
        $result=Invoke-ReceiptCase $valid
        $expected=if ($mode -ceq 'Accepted') { 'Confirmed' } else { 'Unproven' }
        if ($result.status -cne $expected -or $result.action -cne 'Receipt' -or $result.ticket -cne $ticket -or
            $result.requestId -cne $requestId -or $result.windowId -cne $context.Profile.windowId.ToString('D')) { throw 'Receipt envelope mismatch' }
        Write-Output "PASS receipt routing-double $expected exact correlation"
    } else {
        $denied=$false
        try { $null=Invoke-ReceiptCase $valid }
        catch {
            $failure=$_.Exception.GetBaseException()
            if ($mode -ceq 'ConfirmationLost' -and $failure -isnot [IO.IOException]) { throw }
            if ($mode -ceq 'WrongProvider' -and $failure.Message -cne 'Authority provider mismatch') { throw }
            $denied=$true
        }
        if (!$denied) { throw 'Unknown or wrong-provider receipt accepted' }
        Write-Output "PASS receipt routing-double $mode fails closed"
    }
    if ([EnrollmentDispatchSession]::Consumed -ne 0 -or [EnrollmentDispatchSession]::Admissions -ne 0 -or
        [EnrollmentDispatchSession]::ReadOnlyTransactions -ne 1 -or @($script:sessions | Where-Object { !$_.Released }).Count) {
        throw 'Receipt was not read-only or sessions leaked'
    }
}
Write-Output 'PASS all receipt paths use read-only transaction, no consume, dispose both sessions'
$before=$script:factoryCalls
foreach ($bad in @($valid.Replace('"prefix":0','"prefix":4'),$valid.Replace('Install','Other'),
    $valid.Replace('"version":1','"binding":"caller","version":1'))) {
    $denied=$false
    try { $null=Invoke-ReceiptCase $bad } catch { $denied=$true }
    if (!$denied) { throw 'Invalid receipt request accepted' }
}
if ($script:factoryCalls -ne $before) { throw 'Invalid receipt reached factory' }
Write-Output 'PASS invalid receipt operation/prefix/caller binding rejected before factory'
Write-Output 'LIMITATION dispatch double only; actual provider receipt readback has separate acceptance evidence'
