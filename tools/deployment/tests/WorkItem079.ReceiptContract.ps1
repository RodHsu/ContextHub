#Requires -Version 7.4
# Offline candidate only. No transport, ticket issuance, consumption or admission.
function ConvertTo-WorkItem079ReceiptQuery {
    [CmdletBinding()]
    [OutputType([byte[]])]
    param([Parameter(Mandatory)][Collections.IDictionary]$Expected)

    $fields = 'requestId','transactionId','providerId','windowId','epoch','spentRevision','manifestSha256'
    if ($Expected.Count -ne $fields.Count) { throw 'Unexpected receipt scope.' }
    foreach ($key in $Expected.Keys) {
        if ($key -isnot [string] -or $fields -cnotcontains $key) { throw 'Unexpected receipt field.' }
    }
    $message = [ordered]@{version=2;action='Receipt';operation='WorkItem079'}
    foreach ($key in $fields) {
        $value = $Expected[$key]
        if ($key -cin 'epoch','spentRevision') {
            if ($value -isnot [long] -or $value -le 0) { throw 'Invalid receipt generation.' }
        } elseif ($key -ceq 'manifestSha256') {
            if ($value -isnot [string] -or $value -cnotmatch '\A[A-F0-9]{64}\z') { throw 'Invalid manifest pin.' }
        } else {
            if ($value -isnot [guid] -or $value -eq [guid]::Empty) { throw 'Invalid receipt identifier.' }
            $value = $value.ToString('D')
        }
        $message[$key] = $value
    }
    $json = ConvertTo-Json -InputObject $message -Compress
    $PSCmdlet.WriteObject([Text.Encoding]::UTF8.GetBytes($json), $false)
}

function ConvertFrom-WorkItem079Receipt {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$Expected,
        [Parameter(Mandatory)][byte[]]$Bytes,
        [Parameter(Mandatory)][int]$ExitCode
    )
    if ($Bytes.Length -gt 4096 -or $ExitCode -notin 0,1) { throw 'Invalid receipt frame.' }
    # Compare against the exact closed wire grammar. No parsed response fields
    # can replace expectations, and duplicate names or extra bytes cannot match.
    $query = ConvertTo-WorkItem079ReceiptQuery -Expected $Expected
    $prefix = [Text.Encoding]::UTF8.GetString($query).TrimEnd('}')
    $status = if ($ExitCode -eq 0) { 'Observed' } else { 'Unproven' }
    $frame = [Text.UTF8Encoding]::new($false,$true).GetString($Bytes)
    if (![string]::Equals($frame, ($prefix + ',"status":"' + $status + '"}'), [StringComparison]::Ordinal)) {
        throw 'Receipt does not match the pinned query.'
    }
    [pscustomobject]@{
        RequestId=$Expected.requestId
        TransactionId=$Expected.transactionId
        WireStatus=$status
        OperationAccepted=$false
        AdmissionAccepted=$false
        Deployable=$false
    }
}
