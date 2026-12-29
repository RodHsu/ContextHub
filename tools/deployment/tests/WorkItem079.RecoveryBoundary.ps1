#Requires -Version 7.4
# Test-only ValidateRecovery callback. Returning normally here would admit
# rollback, even if the returned value were $false or Deployable=false.
function Assert-WorkItem079RecoveryBoundary {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][System.Collections.IDictionary]$Pending,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Plan,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Enrollment,
        [Parameter(Mandatory)][scriptblock]$ReadReceipt
    )

    $ErrorActionPreference = 'Stop'
    foreach ($key in 'readerSource','writerSource','writerRevision') {
        if ($Plan[$key] -isnot [string] -or $Plan[$key] -cnotmatch '\A[0-9a-f]{40}\z') {
            throw 'Missing recovery pin.'
        }
    }
    if ($Pending.targetRevision -cne $Plan.writerRevision -or
        $Pending.previous.sourceSha -cne $Plan.readerSource -or
        $Pending.candidate.sourceSha -cne $Plan.writerSource -or
        $Pending.previous.revision -cne $Plan.writerRevision -or
        $Pending.candidate.revision -cne $Plan.writerRevision -or
        $Pending.previous.version -cne $Plan.readerVersion -or
        $Pending.candidate.version -cne $Plan.writerVersion) {
        throw 'Pending identity differs from the archived plan.'
    }

    # Keep enrollment scope separate from the migration transaction. A trusted
    # host would also have to bind a fresh, authenticated evidence transport.
    $reply = @(& $ReadReceipt)
    if ($reply.Count -ne 1 -or $reply[0].Bytes -isnot [byte[]] -or $reply[0].ExitCode -isnot [int]) {
        throw 'Missing unique receipt response.'
    }
    $receipt = ConvertFrom-EnrollmentBrokerResponse -Bytes $reply[0].Bytes -ExitCode $reply[0].ExitCode `
        -RequestId $Enrollment.requestId -Ticket $Enrollment.ticket -ProviderId $Enrollment.providerId `
        -WindowId $Enrollment.windowId -Epoch $Enrollment.epoch -Binding $Enrollment.binding `
        -Action Receipt -Operation Complete -Prefix 4
    if (!$receipt.ReceiptConfirmed -or $receipt.AdmissionAccepted -or $receipt.OperationAccepted) {
        throw 'Enrollment history unconfirmed.'
    }
    Assert-SchemaLockedMigrationReadback
    # No 079 decision exists in the enrollment protocol. Never let a diagnostic
    # observation clear Staging or enter PrepareRollback.
    throw 'Enrollment history and ledger cannot authorize migration recovery.'
}
