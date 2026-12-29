#Requires -Version 7.4
# Fixed wire vectors, independent of a database or installed broker.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/WorkItem079.ReceiptContract.ps1"

$expected = @{
    requestId=[guid]'11111111-1111-4111-8111-111111111111'
    transactionId=[guid]'22222222-2222-4222-8222-222222222222'
    providerId=[guid]'33333333-3333-4333-8333-333333333333'
    windowId=[guid]'44444444-4444-4444-8444-444444444444'
    epoch=1L;spentRevision=9007199254740993L;manifestSha256=('A' * 64)
}
$vector = '{"version":2,"action":"Receipt","operation":"WorkItem079","requestId":"11111111-1111-4111-8111-111111111111","transactionId":"22222222-2222-4222-8222-222222222222","providerId":"33333333-3333-4333-8333-333333333333","windowId":"44444444-4444-4444-8444-444444444444","epoch":1,"spentRevision":9007199254740993,"manifestSha256":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}'
$query = ConvertTo-WorkItem079ReceiptQuery -Expected $expected
if ($query -isnot [byte[]] -or [Text.Encoding]::UTF8.GetString($query) -cne $vector) { throw 'Wire drift.' }
'PASS exact query with 64-bit revision'
foreach ($code in 0,1) {
    $status = @('Observed','Unproven')[$code]
    $frame = $vector.TrimEnd('}') + ',"status":"' + $status + '"}'
    $bytes = [Text.Encoding]::UTF8.GetBytes($frame)
    $reply = ConvertFrom-WorkItem079Receipt -Expected $expected -Bytes $bytes -ExitCode $code
    if ($reply.WireStatus -cne $status -or $reply.Deployable -or $reply.AdmissionAccepted -or $reply.OperationAccepted) {
        throw 'Unexpected receipt semantics.'
    }
    "PASS $status is diagnostic only"
    try {
        $null = ConvertFrom-WorkItem079Receipt -Expected $expected -Bytes $bytes -ExitCode (1-$code)
        throw 'Mismatched exit accepted.'
    } catch {
        if ($_.Exception.Message -cne 'Receipt does not match the pinned query.') { throw }
    }
    "PASS $status bound to exit $code"
}
