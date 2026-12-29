#Requires -Version 7.6
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Protocol.ps1')
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
public sealed class EnrollmentIgnoringCancellation : Stream {
    readonly TaskCompletionSource<int> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
    public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken token = default) => new(pending.Task);
    protected override void Dispose(bool disposing) { pending.TrySetResult(0); base.Dispose(disposing); }
}
'@
$stream=[EnrollmentIgnoringCancellation]::new();$watch=[Diagnostics.Stopwatch]::StartNew();$denied=$false
try {
    try { $null=Read-EnrollmentBrokerRequest $stream }
    catch {
        if ($_.Exception.GetBaseException() -isnot [OperationCanceledException]) { throw }
        $denied=$true
    }
} finally { $stream.Dispose();$watch.Stop() }
if (!$denied -or $watch.Elapsed.TotalSeconds -gt 10) { throw 'Ignoring peer exceeded deadline' }
Write-Output 'PASS cancellation-ignoring stream wait ends within bounded deadline'
Write-Output 'No SSH pipe, broker identity or SQL was exercised.'
