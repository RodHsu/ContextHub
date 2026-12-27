#Requires -Version 7.4
param([switch]$BindingAnchorOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Response.ps1')
$utf8=[Text.UTF8Encoding]::new($false,$true)
$expected=@{ExitCode=0;RequestId=[guid]::NewGuid();Ticket=[guid]::NewGuid();ProviderId=[guid]::NewGuid();
    WindowId=[guid]::NewGuid();Epoch=[long]5;Binding='A'*64;Action='Consume';Operation='Install';Prefix=0}
$baseline=[ordered]@{version=1;requestId=$expected.RequestId.ToString('D');ticket=$expected.Ticket.ToString('D');
    status='Accepted';providerId=$expected.ProviderId.ToString('D');windowId=$expected.WindowId.ToString('D');
    epoch=5;binding=$expected.Binding;action='Consume';operation='Install';prefix=0}
$script:count=0
function Check([bool]$Passed,[string]$Name) {
    if (!$Passed) { throw "Response assertion failed: $Name" }
    $script:count++;Write-Output "PASS $Name"
}
function Reject([byte[]]$Bytes,[string]$Name) {
    $rejected=$false
    try { $null=ConvertFrom-EnrollmentBrokerResponse @expected -Bytes $Bytes }
    catch { $rejected=$true }
    Check $rejected $Name
}
function Encode($Value) { return ,$utf8.GetBytes(($Value | ConvertTo-Json -Depth 8 -Compress)) }
function Test-BindingAnchor {
    $scope=@{};foreach ($key in $expected.Keys) { $scope[$key]=$expected[$key] }
    $scope.Binding+="`n"
    $copy=[ordered]@{};foreach ($name in $baseline.Keys) { $copy[$name]=$baseline[$name] }
    $copy.binding=$scope.Binding
    $failureText=$null
    try { $null=ConvertFrom-EnrollmentBrokerResponse @scope -Bytes (Encode $copy) }
    catch { $failureText=$_.Exception.Message }
    Check ($failureText -ceq 'Invalid expected broker response context') 'expected and response binding with trailing LF rejected'
}
if ($BindingAnchorOnly) { Test-BindingAnchor;return }
$result=ConvertFrom-EnrollmentBrokerResponse @expected -Bytes (Encode $baseline)
Check ($result.OperationAccepted -and !$result.AdmissionAccepted -and !$result.ReceiptConfirmed) 'exact Consume classified as operation acceptance only'
foreach ($key in @($baseline.Keys)) {
    $copy=[ordered]@{};foreach ($name in $baseline.Keys) { $copy[$name]=$baseline[$name] }
    switch ($key) {
        version {$copy[$key]=2}
        epoch {$copy[$key]=6}
        prefix {$copy[$key]=1}
        status {$copy[$key]='Confirmed'}
        binding {$copy[$key]='B'*64}
        action {$copy[$key]='Receipt'}
        operation {$copy[$key]='Recover'}
        default {$copy[$key]=[guid]::NewGuid().ToString('D')}
    }
    Reject (Encode $copy) "reject mismatched $key"
}
foreach ($key in @($baseline.Keys)) {
    $copy=[ordered]@{};foreach ($name in $baseline.Keys) { if ($name -cne $key) { $copy[$name]=$baseline[$name] } }
    Reject (Encode $copy) "reject missing $key"
}
$json=$utf8.GetString((Encode $baseline))
Reject ($utf8.GetBytes($json.Insert(1,'"status":"Accepted",'))) 'reject duplicate field'
Reject ($utf8.GetBytes($json.Insert(1,'"Status":"Accepted",'))) 'reject case-variant unknown field'
Reject ($utf8.GetBytes($json.Insert(1,'"extra":true,'))) 'reject unknown field'
foreach ($key in 'version','epoch','prefix') {
    $copy=[ordered]@{};foreach ($name in $baseline.Keys) { $copy[$name]=$baseline[$name] }
    $copy[$key]=[string]$copy[$key];Reject (Encode $copy) "reject string $key"
}
Reject ($utf8.GetBytes($json+'{}')) 'reject trailing JSON'
Reject ($utf8.GetBytes('[]')) 'reject array root'
Reject ($utf8.GetBytes('{"version":1,"status":"Unproven"}')) 'minimal Unproven cannot be classified as accepted'
Reject ([byte[]]@(0xC3,0x28)) 'reject invalid UTF8'
Reject ([byte[]]::new(4097)) 'reject oversized body'
Reject ([byte[]]::new(0)) 'reject empty body'
foreach ($key in 'requestId','ticket','status','providerId','windowId','binding','action','operation') {
    $copy=[ordered]@{};foreach ($name in $baseline.Keys) { $copy[$name]=$baseline[$name] }
    $copy[$key]=$null;Reject (Encode $copy) "reject null $key"
}
Reject ($utf8.GetBytes($json.Replace('"epoch":5','"epoch":5.0'))) 'reject fractional epoch representation'
Reject ($utf8.GetBytes($json.Replace('"epoch":5','"epoch":9223372036854775808'))) 'reject epoch overflow'
$max=$json.PadRight(4096)
$result=ConvertFrom-EnrollmentBrokerResponse @expected -Bytes ($utf8.GetBytes($max))
Check $result.OperationAccepted 'exact 4096-byte correlated response accepted'

foreach ($action in 'Consume','Admission','Receipt') {
    foreach ($positive in $true,$false) {
        $scope=@{};foreach ($name in $expected.Keys) { $scope[$name]=$expected[$name] }
        $scope.Action=$action;$scope.Prefix=4
        $scope.Operation=if ($action -ceq 'Admission') { $null } else { 'Complete' }
        $copy=[ordered]@{};foreach ($name in $baseline.Keys) { $copy[$name]=$baseline[$name] }
        $copy.action=$action;$copy.prefix=4;$copy.operation=$scope.Operation
        $copy.status=if ($action -ceq 'Receipt') { if ($positive) { 'Confirmed' } else { 'Unproven' } }
            elseif ($positive) { 'Accepted' } else { 'Denied' }
        $scope.ExitCode=if ($copy.status -ceq 'Unproven') { 1 } else { 0 }
        $result=ConvertFrom-EnrollmentBrokerResponse @scope -Bytes (Encode $copy)
        Check ($result.OperationAccepted -eq ($positive -and $action -ceq 'Consume') -and
            $result.AdmissionAccepted -eq ($positive -and $action -ceq 'Admission') -and
            $result.ReceiptConfirmed -eq ($positive -and $action -ceq 'Receipt')) "$action $positive has separate response semantics"
    }
}
foreach ($name in 'ExitCode','RequestId','Ticket','ProviderId','WindowId','Epoch','Binding','Action','Operation','Prefix') {
    $scope=@{};foreach ($key in $expected.Keys) { $scope[$key]=$expected[$key] }
    switch ($name) {
        ExitCode {$scope[$name]=255}
        Epoch {$scope[$name]=0}
        Binding {$scope[$name]='a'*64}
        Action {$scope[$name]='consume'}
        Operation {$scope[$name]=' Install '}
        Prefix {$scope[$name]=4} # Install must begin at prefix zero.
        default {$scope[$name]=[guid]::Empty}
    }
    $rejected=$false
    try { $null=ConvertFrom-EnrollmentBrokerResponse @scope -Bytes (Encode $baseline) }
    catch { $rejected=$true }
    Check $rejected "reject invalid expected $name"
}
foreach ($exitCode in 1,-1) {
    $scope=@{};foreach ($key in $expected.Keys) { $scope[$key]=$expected[$key] }
    $scope.ExitCode=$exitCode
    $rejected=$false
    try { $null=ConvertFrom-EnrollmentBrokerResponse @scope -Bytes (Encode $baseline) }
    catch { $rejected=$true }
    Check $rejected "Accepted payload with process exit $exitCode rejected"
}
Test-BindingAnchor
Write-Output "Completed $script:count new response contract assertions; no transport, provider or controller executed."
