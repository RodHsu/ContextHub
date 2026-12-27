#Requires -Version 7.6
[CmdletBinding()]
param([Parameter(Mandatory)][string]$DriverDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Broker.ps1')
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Client.ps1')
$current=[Security.Principal.WindowsIdentity]::GetCurrent()
try { $actualSid=$current.User.Value } finally { $current.Dispose() }
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$fields=@{}
foreach ($key in 'HostId','TargetId','TenantId','ActorId','TransactionId','AuthorityId','WindowPolicy') { $fields[$key]='isolated-local-test' }
foreach ($key in 'RouteHash','OldCatalogHash','NewCatalogHash','ControllerHash','ManualHash','LockHash',
    'InstallerHash','RecoverHash','RegistrationHash','RollbackHash','SqlHash','ClientHash','ProviderLibraryHash') { $fields[$key]='A'*64 }
$hashes=@{}
foreach ($key in 'Entry','Broker','Client','Protocol','Sql','Runtime','Npgsql','Logging','DependencyInjection','Credential','ProviderCa','SourceKey') { $hashes[$key]='A'*64 }
$configuration=@{version=1;machineName=[Environment]::MachineName;expectedSid=$actualSid;providerId=[guid]::NewGuid().ToString('D');
    windowId=[guid]::NewGuid().ToString('D');epoch=1;port=15432;databaseUsername='fixture_broker';
    runtimeVersion=$PSVersionTable.PSVersion.ToString();frameworkVersion=[Environment]::Version.ToString();bindingFields=$fields;artifactHashes=$hashes}
$json=$configuration|ConvertTo-Json -Depth 5 -Compress
function Assert-Rejection([scriptblock]$Action,[string]$Label,[string]$ExpectedMessage,[type]$ExpectedException) {
    $rejected=$false
    try { & $Action | Out-Null } catch {
        if ($ExpectedMessage -and $_.Exception.GetBaseException().Message -cne $ExpectedMessage) { throw }
        if ($ExpectedException -and !$ExpectedException.IsInstanceOfType($_.Exception.GetBaseException())) { throw }
        $rejected=$true
    }
    if (!$rejected) { throw "Unexpected acceptance: $Label" }
    Write-Output "PASS $Label"
}
$parsed=ConvertFrom-EnrollmentBrokerProfile ([Text.Encoding]::UTF8.GetBytes($json))
if ($parsed.providerId -isnot [guid] -or (Get-EnrollmentAuthorityBinding $parsed.bindingFields) -notmatch '^[A-F0-9]{64}$') { throw 'Profile normalization' }
Write-Output 'PASS profile normalized without credentials or caller fields'
foreach ($case in @(
    @('unknown profile field',$json.Replace('"version":1','"callerSid":"other","version":1')),
    @('duplicate profile field',$json.Replace('"version":1','"version":1,"version":1')),
    @('nested duplicate',$json.Replace('"Entry":"'+('A'*64)+'"','"Entry":"'+('A'*64)+'","Entry":"'+('A'*64)+'"')),
    @('binding hash disagreement',$json.Replace('"ClientHash":"'+('A'*64)+'"','"ClientHash":"'+('B'*64)+'"')),
    @('caller-selected endpoint',$json.Replace('"version":1','"host":"other","version":1')),
    @('bad profile version',$json.Replace('"version":1','"version":2')),
    @('invalid profile port',$json.Replace('"port":15432','"port":1'))
)) { $bad=$case[1];Assert-Rejection { ConvertFrom-EnrollmentBrokerProfile ([Text.Encoding]::UTF8.GetBytes($bad)) } $case[0] }
Assert-Rejection { Assert-EnrollmentBrokerIdentity 'S-1-5-21-1-2-3-9999' ([Environment]::MachineName) } 'actual token rejects different SID' -ExpectedMessage 'Broker token mismatch'
Assert-Rejection { Assert-EnrollmentBrokerIdentity $actualSid 'unrelated-host' } 'actual host rejects different host' -ExpectedMessage 'Broker host mismatch'
# This identity is the actual local test runner, not the disabled production broker.
Assert-EnrollmentBrokerIdentity $actualSid ([Environment]::MachineName)
Write-Output 'PASS actual non-admin local test token only'
$context=@{Root=$root;Profile=$parsed;Binding=(Get-EnrollmentAuthorityBinding $parsed.bindingFields)}
$script:factoryCalls=0
$script:cancelAfterOpen=$null;$script:testSessions=@()
$script:factoryMode='Unavailable'
Add-Type -Path (Join-Path $PSScriptRoot 'EnrollmentDispatchFixture.cs')
# Failure injection only at the connection boundary; Windows identity is never mocked.
function Open-EnrollmentBrokerSession {
    param([hashtable]$Context)
    $null=$Context
    $script:factoryCalls++
    if ($script:cancelAfterOpen) {
        $script:testSessions=@([IO.MemoryStream]::new(),[IO.MemoryStream]::new())
        $script:cancelAfterOpen.Cancel()
        return ,$script:testSessions
    }
    if ($script:factoryMode -ne 'Unavailable') {
        [EnrollmentDispatchSession]::Provider=$Context.Profile.providerId
        [EnrollmentDispatchSession]::Window=$Context.Profile.windowId
        [EnrollmentDispatchSession]::Epoch=$Context.Profile.epoch
        [EnrollmentDispatchSession]::Binding=$Context.Binding
        [EnrollmentDispatchSession]::Ticket=$Context.Request.Ticket
        [EnrollmentDispatchSession]::Mode=$script:factoryMode
        $script:testSessions=@([EnrollmentDispatchSession]::new(),[EnrollmentDispatchSession]::new())
        return ,$script:testSessions
    }
    throw 'isolated provider unavailable'
}
$valid='{"version":1,"requestId":"'+[guid]::NewGuid().ToString('D')+'","ticket":"'+[guid]::NewGuid().ToString('D')+'","action":"Consume","operation":"Install","prefix":0}'
function Invoke-TestDispatch([string]$Text,[Threading.CancellationToken]$Token=[Threading.CancellationToken]::None) {
    $stream=[IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($Text))
    try { Invoke-EnrollmentBrokerDispatch $context $stream -CancellationToken $Token }
    finally { $stream.Dispose() }
}
foreach ($case in @(@('EOF without request',''),@('caller SID field',$valid.Replace('"version":1','"expectedSid":"other","version":1')))) {
    $text=$case[1];Assert-Rejection { Invoke-TestDispatch $text } $case[0]
}
$cancel=[Threading.CancellationTokenSource]::new();$cancel.Cancel()
try { Assert-Rejection { Invoke-TestDispatch $valid $cancel.Token } 'cancel before dispatch' -ExpectedException ([OperationCanceledException]) } finally { $cancel.Dispose() }
$savedCommand=$env:SSH_ORIGINAL_COMMAND
try {
    $env:SSH_ORIGINAL_COMMAND='arbitrary-command'
    Assert-Rejection { Invoke-TestDispatch $valid } 'remote command rejected'
} finally { $env:SSH_ORIGINAL_COMMAND=$savedCommand }
if ($script:factoryCalls -ne 0) { throw 'Rejected request reached factory' }
Write-Output 'PASS rejected requests do not open a session or consume'
Assert-Rejection { Invoke-TestDispatch $valid } 'provider unavailable fails closed'
if ($script:factoryCalls -ne 1 -or !$context.ContainsKey('Request')) { throw 'Fixed dispatch did not reach expected boundary' }
Write-Output 'PASS valid request correlated before unavailable provider; no consumption'
$context.Profile.expectedSid='S-1-5-21-1-2-3-9999'
Assert-Rejection { Invoke-TestDispatch $valid } 'SID mismatch before factory'
if ($script:factoryCalls -ne 1) { throw 'Wrong SID reached factory' }
$context.Profile.expectedSid=$actualSid
$script:cancelAfterOpen=[Threading.CancellationTokenSource]::new()
try {
    Assert-Rejection { Invoke-TestDispatch $valid $script:cancelAfterOpen.Token } 'cancellation after factory before consume' -ExpectedException ([OperationCanceledException])
    if ($script:factoryCalls -ne 2 -or @($script:testSessions | Where-Object CanRead).Count -ne 0) { throw 'Session cleanup failed' }
    Write-Output 'PASS cancelled dispatch disposes both injected session resources'
} finally { $script:cancelAfterOpen.Dispose();$script:cancelAfterOpen=$null }
# Source-pin checks use actual bytes; they do not pretend the checkout passed host ACL enrollment.
$bytes=[Text.Encoding]::UTF8.GetBytes('pinned-source')
$stream=[IO.MemoryStream]::new($bytes)
try {
    $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    Assert-EnrollmentBrokerArtifact $stream $hash
    if ($stream.Position -ne 0) { throw 'Source stream not reset' }
    Assert-Rejection { Assert-EnrollmentBrokerArtifact $stream ('B'*64) } 'source pin mismatch'
} finally { $stream.Dispose() }
Write-Output 'PASS pinned source bytes read and reset'
$loader=@{Profile=@{artifactHashes=@{
    Npgsql='E2BCAFE1660FE4543FE9DFCABED972EC8D32259E5EA8009462CE1DE23C7034C2';
    Logging='1E28C2090E866EF94BF05C57A7EC934604AB1B69DC080E9AF52D18284D6368ED';
    DependencyInjection='6674A200AE49EE36AF214CFAEF4A511674D0A17828482E0F3EB5F1C21C241C75'}};Files=@{}}
try {
    foreach ($pair in @(@('Npgsql','Npgsql.dll'),@('Logging','Microsoft.Extensions.Logging.Abstractions.dll'),
        @('DependencyInjection','Microsoft.Extensions.DependencyInjection.Abstractions.dll'))) {
        $loader.Files[$pair[0]]=[IO.File]::OpenRead((Join-Path $DriverDirectory $pair[1]))
    }
    $pin=$loader.Profile.artifactHashes.DependencyInjection
    $loader.Profile.artifactHashes.DependencyInjection='B'*64
    Assert-Rejection { Import-EnrollmentBrokerDriver $loader } 'driver pin mismatch before loading' -ExpectedMessage 'Broker artifact mismatch'
    $loader.Profile.artifactHashes.DependencyInjection=$pin
    Import-EnrollmentBrokerDriver $loader
    Write-Output 'PASS official driver locations and identities loaded under actual local test token only'
    $null=[Reflection.Emit.AssemblyBuilder]::DefineDynamicAssembly([Reflection.AssemblyName]::new('Npgsql'),[Reflection.Emit.AssemblyBuilderAccess]::Run)
    Assert-Rejection { Import-EnrollmentBrokerDriver $loader } 'ambiguous preloaded assembly rejected' -ExpectedMessage 'Broker assembly already loaded elsewhere'
} finally { foreach ($file in $loader.Files.Values) { $file.Dispose() } }
foreach ($mode in 'Accepted','Denied','ConfirmationLost') {
    $script:factoryMode=$mode
    [EnrollmentDispatchSession]::Consumed=0;[EnrollmentDispatchSession]::Admissions=0;[EnrollmentDispatchSession]::Commits=0
    if ($mode -eq 'ConfirmationLost') {
        Assert-Rejection { Invoke-TestDispatch $valid } 'lost receipt propagates unknown outcome'
        if ([EnrollmentDispatchSession]::Consumed -ne 1 -or [EnrollmentDispatchSession]::Commits -lt 1) { throw 'Receipt loss path not reached' }
    } else {
        $result=Invoke-TestDispatch $valid
        if ($result.status -cne $mode -or $result.providerId -cne $parsed.providerId.ToString('D') -or
            $result.binding -cne $context.Binding -or $result.requestId -cne $context.Request.RequestId.ToString('D')) { throw 'Fixed response mapping changed' }
        Write-Output "PASS routing-double Consume result $mode with exact correlation"
    }
    if (@($script:testSessions | Where-Object { !$_.Released }).Count) { throw 'Routing-double sessions leaked' }
}
$script:factoryMode='Accepted'
[EnrollmentDispatchSession]::Consumed=0;[EnrollmentDispatchSession]::Admissions=0
$admission=$valid.Replace('"action":"Consume","operation":"Install"','"action":"Admission"')
$result=Invoke-TestDispatch $admission
if ($result.status -cne 'Accepted' -or [EnrollmentDispatchSession]::Consumed -ne 0 -or [EnrollmentDispatchSession]::Admissions -ne 1) { throw 'Admission consumed instead of read' }
Write-Output 'PASS routing-double Admission only reads and never consumes'
# The developer checkout is user-owned, and MUST fail the production protected-path check.
Assert-Rejection { Open-EnrollmentBrokerProtectedFile (Join-Path $root 'EnrollmentAuthority.Broker.ps1') 33554432 } 'developer checkout is not an enrolled root'
# Restore the real factory, then reject a corrupted blob through real CurrentUser DPAPI.
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Broker.ps1')
$stream=[IO.MemoryStream]::new([byte[]]::new(128))
try {
    $context.Files=@{Credential=$stream}
    $denied=$false
    try { $null=Open-EnrollmentBrokerSession $context }
    catch {
        if ($_.Exception.GetBaseException() -isnot [Security.Cryptography.CryptographicException]) { throw }
        $denied=$true
    }
    if (!$denied) { throw 'Corrupt DPAPI accepted' }
    Write-Output 'PASS actual CurrentUser DPAPI rejects corrupted test bytes before driver or DB'
} finally { $stream.Dispose() }
$start=[Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
$start.ArgumentList.Add('-NoProfile');$start.ArgumentList.Add('-NonInteractive');$start.ArgumentList.Add('-File')
$start.ArgumentList.Add((Join-Path $root 'Invoke-EnrollmentBroker.ps1'))
$start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true;$start.UseShellExecute=$false
$process=[Diagnostics.Process]::Start($start)
try {
    if (!$process.WaitForExit(10000)) { $process.Kill($true);throw 'Entry rejection timed out' }
    $output=$process.StandardOutput.ReadToEnd();$errorOutput=$process.StandardError.ReadToEnd()
    $response=$output|ConvertFrom-Json
    if ($process.ExitCode -ne 1 -or $response.status -cne 'Unproven' -or @($response.PSObject.Properties).Count -ne 2 -or $errorOutput) {
        throw 'Entry did not emit the sanitized fail-closed envelope'
    }
} finally { $process.Dispose() }
Write-Output 'PASS actual local entry rejects unenrolled root with sanitized Unproven envelope'
Write-Output 'LIMITATION offline boundary only; production SID, successful credential decryption and DB execution remain unverified'
