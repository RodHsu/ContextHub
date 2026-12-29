#Requires -Version 7.6
[CmdletBinding()]
param([switch]$OperationOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Protocol.ps1')
$requestId=[guid]::NewGuid().ToString('D');$ticket=[guid]::NewGuid().ToString('D')
$valid='{"version":1,"requestId":"'+$requestId+'","ticket":"'+$ticket+'","action":"Consume","operation":"Install","prefix":0}'
function Assert-Rejected([byte[]]$Bytes,[string]$Label) {
    try { $null=ConvertFrom-EnrollmentBrokerRequest -Bytes $Bytes }
    catch { Write-Output "PASS $Label";return }
    throw "Unexpected acceptance: $Label"
}
foreach ($operation in 'Install','Recover','Complete','Reopen') {
    $prefixes=switch ($operation) { 'Install' { @(0) };'Recover' { @(0,1,2,3,4) };default { @(0,4) } }
    foreach ($prefix in $prefixes) {
        $json=$valid.Replace('Install',$operation).Replace('"prefix":0',('"prefix":'+$prefix))
        $stream=[IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($json))
        try { $result=Read-EnrollmentBrokerRequest -Stream $stream } finally { $stream.Dispose() }
        if ($result.Operation -cne $operation -or $result.Prefix -ne $prefix -or
            $result.Ticket -ne [guid]$ticket -or $result.RequestId -ne [guid]$requestId) { throw 'Normalization mismatch' }
    }
}
Write-Output 'PASS fixed consume operations and exact identifiers'
Assert-Rejected ([Text.Encoding]::UTF8.GetBytes($valid.Replace('"prefix":0','"prefix":4'))) 'install nonzero prefix'
if ($OperationOnly) { return }
$admission=$valid.Replace('"action":"Consume","operation":"Install"','"action":"Admission"')
$null=ConvertFrom-EnrollmentBrokerRequest -Bytes ([Text.Encoding]::UTF8.GetBytes($admission))
Write-Output 'PASS admission terminal request'
$negative=[ordered]@{
    duplicate=$valid.Replace('"version":1','"version":1,"version":1')
    unknown=$valid.Replace('"version":1','"version":1,"sql":"select 1"')
    credential=$valid.Replace('"version":1','"version":1,"connectionString":"secret"')
    profile=$valid.Replace('"version":1','"version":1,"profilePath":"other"')
    binding=$valid.Replace('"version":1','"version":1,"binding":"caller"')
    casing=$valid.Replace('"version":1','"Version":1')
    wrongVersion=$valid.Replace('"version":1','"version":2')
    stringVersion=$valid.Replace('"version":1','"version":"1"')
    missing=$valid.Replace('"prefix":0','"other":0')
    fractional=$valid.Replace('"prefix":0','"prefix":0.5')
    stringPrefix=$valid.Replace('"prefix":0','"prefix":"0"')
    overflow=$valid.Replace('"prefix":0','"prefix":2147483648')
    range=$valid.Replace('"prefix":0','"prefix":5')
    emptyId=$valid.Replace($ticket,[guid]::Empty.ToString('D'))
    shortId=$valid.Replace($ticket,([guid]$ticket).ToString('N'))
    array='['+$valid+']'
    extraDocument=$valid+$valid
    depth='{"a":{"b":{"c":{"d":{"e":0}}}}}'
    operation=$valid.Replace('Install','Invoke-Expression')
    action=$valid.Replace('Consume','consume')
    intermediate=$valid.Replace('Install','Complete').Replace('"prefix":0','"prefix":2')
    admissionOperation=$valid.Replace('Consume','Admission')
    admissionPrefix=$admission.Replace('"prefix":0','"prefix":1')
    trailingComma=$valid.Replace('"prefix":0}','"prefix":0,}')
    comment=$valid.Replace('"version":1','/* comment */"version":1')
}
foreach ($case in $negative.GetEnumerator()) {
    Assert-Rejected ([Text.Encoding]::UTF8.GetBytes($case.Value)) $case.Key
}
Assert-Rejected ([byte[]]@(0xC3,0x28)) 'invalid UTF8'
Assert-Rejected ([byte[]]::new(4097)) 'oversized bytes'
# Test the actual stream cap, not only the parser's size precondition.
$stream=[IO.MemoryStream]::new([byte[]]::new(4097))
try {
    $rejected=$false
    try { $null=Read-EnrollmentBrokerRequest -Stream $stream } catch { $rejected=$true }
    if (!$rejected) { throw 'Oversized stream accepted' }
} finally { $stream.Dispose() }
Write-Output 'PASS oversized stream'
$padded=$valid.PadRight(4096,' ')
$stream=[IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($padded))
try { $null=Read-EnrollmentBrokerRequest -Stream $stream } finally { $stream.Dispose() }
Write-Output 'PASS exact byte limit'
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
public sealed class EnrollmentStalledInput : Stream {
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException();
    public override int Read(byte[] b, int o, int n) => throw new NotSupportedException();
    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
    public override void SetLength(long n) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken token = default) {
        await Task.Delay(Timeout.Infinite, token);
        return 0;
    }
}
'@
$stream=[EnrollmentStalledInput]::new()
$watch=[Diagnostics.Stopwatch]::StartNew();$rejected=$false
try {
    try { $null=Read-EnrollmentBrokerRequest -Stream $stream }
    catch {
        if ($_.Exception.GetBaseException() -isnot [OperationCanceledException]) { throw }
        $rejected=$true
    }
} finally { $stream.Dispose();$watch.Stop() }
if (!$rejected -or $watch.Elapsed.TotalSeconds -gt 10) { throw 'Input deadline not enforced' }
Write-Output 'PASS stalled peer deadline'
Write-Output 'Protocol validation passed; no broker entrypoint, identity, SQL or production admission exercised.'
