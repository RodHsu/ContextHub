#Requires -Version 7.6
# Fixed broker wire contract only. This module opens no database or credential.
function ConvertFrom-EnrollmentBrokerRequest {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param([Parameter(Mandatory)][byte[]]$Bytes)
    if ($Bytes.Length -eq 0 -or $Bytes.Length -gt 4096) { throw 'Invalid broker request size' }
    $document=$null
    try {
        $text=[Text.UTF8Encoding]::new($false,$true).GetString($Bytes)
        $options=[Text.Json.JsonDocumentOptions]::new()
        $options.MaxDepth=4
        $document=[Text.Json.JsonDocument]::Parse($text,$options)
        $root=$document.RootElement
        if ($root.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'Invalid broker request object' }
        $properties=[Collections.Generic.Dictionary[string,Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
        foreach ($property in $root.EnumerateObject()) {
            if (!$properties.TryAdd($property.Name,$property.Value)) { throw 'Duplicate broker request field' }
        }
        foreach ($key in 'version','requestId','ticket','action','prefix') {
            if (!$properties.ContainsKey($key)) { throw 'Missing broker request field' }
        }
        $version=0;$prefix=0
        if ($properties['version'].ValueKind -ne [Text.Json.JsonValueKind]::Number -or
            !$properties['version'].TryGetInt32([ref]$version) -or $version -ne 1 -or
            $properties['prefix'].ValueKind -ne [Text.Json.JsonValueKind]::Number -or
            !$properties['prefix'].TryGetInt32([ref]$prefix) -or $prefix -lt 0 -or $prefix -gt 4) {
            throw 'Invalid broker request version or prefix'
        }
        $ids=@{}
        foreach ($key in 'requestId','ticket') {
            $id=[guid]::Empty
            if ($properties[$key].ValueKind -ne [Text.Json.JsonValueKind]::String -or
                ![guid]::TryParseExact($properties[$key].GetString(),'D',[ref]$id) -or $id -eq [guid]::Empty) {
                throw 'Invalid broker request identifier'
            }
            $ids[$key]=$id
        }
        if ($properties['action'].ValueKind -ne [Text.Json.JsonValueKind]::String) { throw 'Invalid broker action' }
        $action=$properties['action'].GetString()
        $allowed=@('version','requestId','ticket','action','prefix')
        $operation=$null
        if (@('Consume','Receipt') -ccontains $action) {
            $allowed+= 'operation'
            if (!$properties.ContainsKey('operation') -or
                $properties['operation'].ValueKind -ne [Text.Json.JsonValueKind]::String) { throw 'Missing broker operation' }
            $operation=$properties['operation'].GetString()
            if (@('Install','Recover','Complete','Reopen') -cnotcontains $operation -or
                ($operation -ceq 'Install' -and $prefix -ne 0) -or
                (@('Complete','Reopen') -ccontains $operation -and $prefix -notin 0,4)) { throw 'Invalid broker operation' }
        } elseif ($action -cne 'Admission' -or $prefix -notin 0,4) { throw 'Invalid broker action or terminal prefix' }
        foreach ($key in $properties.Keys) {
            if ($allowed -cnotcontains $key) { throw 'Unknown broker request field' }
        }
        return @{ Version=1;RequestId=$ids.requestId;Ticket=$ids.ticket;Action=$action;Operation=$operation;Prefix=$prefix }
    } finally { if ($document) { $document.Dispose() } }
}

function Read-EnrollmentBrokerRequest {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param([Parameter(Mandatory)][IO.Stream]$Stream)
    # A single request needs EOF. Bound bytes and total elapsed time even for a stalled peer.
    $buffer=[byte[]]::new(4097)
    $deadline=[Threading.CancellationTokenSource]::new(5000)
    $length=0
    try {
        while ($length -lt $buffer.Length) {
            $memory=[Memory[byte]]::new($buffer,$length,$buffer.Length-$length)
            $count=$Stream.ReadAsync($memory,$deadline.Token).AsTask().WaitAsync($deadline.Token).GetAwaiter().GetResult()
            if ($count -eq 0) { break }
            $length+=$count
        }
        if ($length -eq 0 -or $length -gt 4096) { throw 'Invalid broker request size' }
        $bytes=[byte[]]::new($length)
        [Array]::Copy($buffer,$bytes,$length)
        ConvertFrom-EnrollmentBrokerRequest -Bytes $bytes
    } finally { $deadline.Dispose() }
}
