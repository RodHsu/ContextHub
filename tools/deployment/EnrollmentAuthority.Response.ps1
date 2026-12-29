#Requires -Version 7.4
# Credential-free controller-side validation. Expected values must come from protected enrollment.
function ConvertFrom-EnrollmentBrokerResponse {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][byte[]]$Bytes,
        [Parameter(Mandatory)][int]$ExitCode,
        [Parameter(Mandatory)][guid]$RequestId,
        [Parameter(Mandatory)][guid]$Ticket,
        [Parameter(Mandatory)][guid]$ProviderId,
        [Parameter(Mandatory)][guid]$WindowId,
        [Parameter(Mandatory)][long]$Epoch,
        [Parameter(Mandatory)][string]$Binding,
        [Parameter(Mandatory)][string]$Action,
        [AllowNull()][string]$Operation,
        [Parameter(Mandatory)][int]$Prefix
    )
    if ($Bytes.Length -eq 0 -or $Bytes.Length -gt 4096 -or $ExitCode -notin 0,1 -or $Epoch -le 0 -or
        $Binding -cnotmatch '\A[A-F0-9]{64}\z' -or $Prefix -lt 0 -or $Prefix -gt 4) {
        throw 'Invalid expected broker response context'
    }
    foreach ($id in $RequestId,$Ticket,$ProviderId,$WindowId) {
        if ($id -eq [guid]::Empty) { throw 'Invalid expected broker identifier' }
    }
    if (@('Consume','Receipt') -ccontains $Action) {
        if (@('Install','Recover','Complete','Reopen') -cnotcontains $Operation -or
            ($Operation -ceq 'Install' -and $Prefix -ne 0) -or
            (@('Complete','Reopen') -ccontains $Operation -and $Prefix -notin 0,4)) {
            throw 'Invalid expected broker operation'
        }
    } elseif ($Action -cne 'Admission' -or $Operation -or $Prefix -notin 0,4) {
        throw 'Invalid expected broker action'
    }

    $document=$null
    try {
        $text=[Text.UTF8Encoding]::new($false,$true).GetString($Bytes)
        $options=[Text.Json.JsonDocumentOptions]::new();$options.MaxDepth=4
        $document=[Text.Json.JsonDocument]::Parse($text,$options)
        $root=$document.RootElement
        if ($root.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'Invalid broker response object' }
        $properties=[Collections.Generic.Dictionary[string,Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
        $required=@('version','requestId','ticket','status','providerId','windowId','epoch','binding','action','operation','prefix')
        foreach ($property in $root.EnumerateObject()) {
            if ($required -cnotcontains $property.Name -or !$properties.TryAdd($property.Name,$property.Value)) {
                throw 'Unknown or duplicate broker response field'
            }
        }
        if ($properties.Count -ne $required.Count) { throw 'Incomplete broker response' }
        $version=0;$actualPrefix=0;$actualEpoch=[long]0
        if ($properties['version'].ValueKind -ne [Text.Json.JsonValueKind]::Number -or
            !$properties['version'].TryGetInt32([ref]$version) -or $version -ne 1 -or
            $properties['prefix'].ValueKind -ne [Text.Json.JsonValueKind]::Number -or
            !$properties['prefix'].TryGetInt32([ref]$actualPrefix) -or $actualPrefix -ne $Prefix -or
            $properties['epoch'].ValueKind -ne [Text.Json.JsonValueKind]::Number -or
            !$properties['epoch'].TryGetInt64([ref]$actualEpoch) -or $actualEpoch -ne $Epoch) {
            throw 'Broker response numeric scope mismatch'
        }
        $strings=@{requestId=$RequestId.ToString('D');ticket=$Ticket.ToString('D');
            providerId=$ProviderId.ToString('D');windowId=$WindowId.ToString('D');binding=$Binding;action=$Action}
        if ($Action -cne 'Admission') { $strings.operation=$Operation }
        foreach ($key in $strings.Keys) {
            if ($properties[$key].ValueKind -ne [Text.Json.JsonValueKind]::String -or
                $properties[$key].GetString() -cne $strings[$key]) { throw 'Broker response scope mismatch' }
        }
        if ($Action -ceq 'Admission' -and $properties['operation'].ValueKind -ne [Text.Json.JsonValueKind]::Null) {
            throw 'Broker admission response operation mismatch'
        }
        if ($properties['status'].ValueKind -ne [Text.Json.JsonValueKind]::String) { throw 'Invalid broker response status' }
        $status=$properties['status'].GetString()
        $allowed=if ($Action -ceq 'Receipt') { @('Confirmed','Unproven') } else { @('Accepted','Denied') }
        if ($allowed -cnotcontains $status) { throw 'Broker response action/status mismatch' }
        $expectedExitCode=if ($status -ceq 'Unproven') { 1 } else { 0 }
        if ($ExitCode -ne $expectedExitCode) { throw 'Broker response process/status mismatch' }

        # Do not expose a universal success flag: a receipt is never a permit to run again.
        return [pscustomobject]@{RequestId=$RequestId;Status=$status;Action=$Action;
            OperationAccepted=($Action -ceq 'Consume' -and $status -ceq 'Accepted');
            AdmissionAccepted=($Action -ceq 'Admission' -and $status -ceq 'Accepted');
            ReceiptConfirmed=($Action -ceq 'Receipt' -and $status -ceq 'Confirmed')}
    } finally { if ($document) { $document.Dispose() } }
}
