# The caller supplies authenticated, separately opened and version-pinned database connections.
# This module neither loads credentials nor grants authority to a deployment process.
function Get-EnrollmentAuthorityBinding {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][System.Collections.IDictionary]$Fields)
    [string[]]$required='HostId','TargetId','TenantId','ActorId','TransactionId','AuthorityId','WindowPolicy',
        'RouteHash','OldCatalogHash','NewCatalogHash','ControllerHash','ManualHash','LockHash',
        'InstallerHash','RecoverHash','RegistrationHash','RollbackHash','SqlHash','ClientHash','ProviderLibraryHash'
    if ($Fields.Count -ne $required.Count) { throw 'Incomplete authority binding' }
    foreach ($key in $Fields.Keys) {
        if ($required -cnotcontains $key) { throw 'Unknown authority binding field' }
    }
    [Array]::Sort($required,[StringComparer]::Ordinal)
    $stream=[IO.MemoryStream]::new()
    $writer=[IO.BinaryWriter]::new($stream,[Text.UTF8Encoding]::new($false,$true),$true)
    try {
        $writer.Write('ContextHub.ReleaseAuthority.Binding.v1')
        foreach ($key in $required) {
            $value=$Fields[$key]
            if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value) -or $value.Length -gt 4096) {
                throw 'Invalid authority binding value'
            }
            if ($key.EndsWith('Hash',[StringComparison]::Ordinal)) {
                if ($value -cnotmatch '\A[A-Fa-f0-9]{64}\z') { throw 'Invalid authority binding hash' }
                $value=$value.ToUpperInvariant()
            }
            $writer.Write($key);$writer.Write($value)
        }
        $writer.Flush()
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream.ToArray()))
    } finally { $writer.Dispose();$stream.Dispose() }
}

function Test-EnrollmentAuthorityAdmission {
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][System.Data.Common.DbConnection]$Connection,
        [Parameter(Mandatory)][guid]$Ticket,
        [Parameter(Mandatory)][guid]$Window,
        [Parameter(Mandatory)][guid]$ProviderId,
        [Parameter(Mandatory)][long]$Epoch,
        [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$Binding,
        [Parameter(Mandatory)][ValidateSet(0,4)][int]$Prefix
    )
    if ([Transactions.Transaction]::Current -or $Ticket -eq [guid]::Empty -or
        $Window -eq [guid]::Empty -or $ProviderId -eq [guid]::Empty -or $Epoch -lt 1 -or
        $Connection.State -ne [Data.ConnectionState]::Open -or
        $Connection.Database -cne 'ctx_release_approval') { throw 'Invalid admission session' }
    $transaction=$Connection.BeginTransaction([Data.IsolationLevel]::ReadCommitted)
    $command=$null
    try {
        $command=$Connection.CreateCommand();$command.Transaction=$transaction;$command.CommandTimeout=5
        $command.CommandText='select release_authority.admission_ready(@ticket,@window,@epoch,@binding,@prefix,@provider)'
        foreach ($entry in @(
            @('ticket',[Data.DbType]::Guid,$Ticket),@('window',[Data.DbType]::Guid,$Window),
            @('epoch',[Data.DbType]::Int64,$Epoch),@('binding',[Data.DbType]::String,$Binding),
            @('prefix',[Data.DbType]::Int32,$Prefix),@('provider',[Data.DbType]::Guid,$ProviderId)
        )) {
            $parameter=$command.CreateParameter()
            $parameter.ParameterName=$entry[0];$parameter.DbType=$entry[1];$parameter.Value=$entry[2]
            [void]$command.Parameters.Add($parameter)
        }
        $accepted=$command.ExecuteScalar() -eq $true
        $transaction.Commit()
        return $accepted
    } finally { if ($command) { $command.Dispose() };$transaction.Dispose() }
}

function Test-EnrollmentAuthorityReceipt {
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][System.Data.Common.DbConnection]$Connection,
        [Parameter(Mandatory)][guid]$Ticket,
        [Parameter(Mandatory)][guid]$Window,
        [Parameter(Mandatory)][guid]$ProviderId,
        [Parameter(Mandatory)][long]$Epoch,
        [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$Binding,
        [Parameter(Mandatory)][ValidateSet('Install','Recover','Complete','Reopen')][string]$Operation,
        [Parameter(Mandatory)][ValidateRange(0,4)][int]$Prefix
    )
    if ([Transactions.Transaction]::Current -or $Ticket -eq [guid]::Empty -or $Window -eq [guid]::Empty -or
        $ProviderId -eq [guid]::Empty -or $Epoch -lt 1 -or $Connection.State -ne [Data.ConnectionState]::Open -or
        $Connection.Database -cne 'ctx_release_approval') { throw 'Invalid receipt session' }
    $transaction=$Connection.BeginTransaction([Data.IsolationLevel]::ReadCommitted);$command=$null
    try {
        $command=$Connection.CreateCommand();$command.Transaction=$transaction;$command.CommandTimeout=5
        $command.CommandText='set transaction read only';[void]$command.ExecuteNonQuery()
        $command.CommandText='select release_authority.provider_identity()'
        if ($command.ExecuteScalar() -ne $ProviderId) { throw 'Authority provider mismatch' }
        foreach ($entry in @(
            @('ticket',[Data.DbType]::Guid,$Ticket),@('window',[Data.DbType]::Guid,$Window),
            @('epoch',[Data.DbType]::Int64,$Epoch),@('binding',[Data.DbType]::String,$Binding),
            @('operation',[Data.DbType]::String,$Operation),@('prefix',[Data.DbType]::Int32,$Prefix)
        )) {
            $parameter=$command.CreateParameter();$parameter.ParameterName=$entry[0]
            $parameter.DbType=$entry[1];$parameter.Value=$entry[2];[void]$command.Parameters.Add($parameter)
        }
        $command.CommandText='select release_authority.confirmed(@ticket,@window,@epoch,@binding,@operation,@prefix)'
        $confirmed=$command.ExecuteScalar() -eq $true
        $transaction.Commit()
        return $confirmed
    } finally { if ($command) { $command.Dispose() };$transaction.Dispose() }
}

function Invoke-EnrollmentAuthorityGrant {
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][System.Data.Common.DbConnection]$Connection,
        [Parameter(Mandatory)][System.Data.Common.DbConnection]$ConfirmationConnection,
        [Parameter(Mandatory)][guid]$Ticket,
        [Parameter(Mandatory)][guid]$Window,
        [Parameter(Mandatory)][guid]$ProviderId,
        [Parameter(Mandatory)][long]$Epoch,
        [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$Binding,
        [Parameter(Mandatory)][ValidateSet('Install','Recover','Complete','Reopen')][string]$Operation,
        [Parameter(Mandatory)][ValidateRange(0,4)][int]$Prefix
    )
    if ([object]::ReferenceEquals($Connection,$ConfirmationConnection) -or
        [Transactions.Transaction]::Current -or $Ticket -eq [guid]::Empty -or
        $Window -eq [guid]::Empty -or $ProviderId -eq [guid]::Empty -or $Epoch -lt 1 -or
        $Connection.Database -cne 'ctx_release_approval' -or $ConfirmationConnection.Database -cne 'ctx_release_approval' -or
        $Connection.DataSource -cne $ConfirmationConnection.DataSource -or
        $Connection.State -ne [Data.ConnectionState]::Open -or
        $ConfirmationConnection.State -ne [Data.ConnectionState]::Open) { throw 'Invalid authority session' }
    $commands=@()
    $transaction=$null
    $confirmationTransaction=$null
    try {
        # BeginTransaction rejects a caller-owned transaction before consuming anything.
        $transaction=$Connection.BeginTransaction([Data.IsolationLevel]::ReadCommitted)
        $confirmationTransaction=$ConfirmationConnection.BeginTransaction([Data.IsolationLevel]::ReadCommitted)
        foreach ($session in $Connection,$ConfirmationConnection) {
            $cmd=$session.CreateCommand();$commands+=$cmd;$cmd.CommandTimeout=5
            if ([object]::ReferenceEquals($session,$Connection)) { $cmd.Transaction=$transaction }
            else { $cmd.Transaction=$confirmationTransaction }
            $cmd.CommandText="select release_authority.provider_identity() where current_setting('fsync')='on' and current_setting('full_page_writes')='on'"
            if ($cmd.ExecuteScalar() -ne $ProviderId) { throw 'Authority provider mismatch' }
            foreach ($entry in @(
                @('ticket',[Data.DbType]::Guid,$Ticket),@('window',[Data.DbType]::Guid,$Window),
                @('epoch',[Data.DbType]::Int64,$Epoch),@('binding',[Data.DbType]::String,$Binding),
                @('operation',[Data.DbType]::String,$Operation),@('prefix',[Data.DbType]::Int32,$Prefix)
            )) {
                $parameter=$cmd.CreateParameter()
                $parameter.ParameterName=$entry[0];$parameter.DbType=$entry[1];$parameter.Value=$entry[2]
                [void]$cmd.Parameters.Add($parameter)
            }
        }
        $argsSql='@ticket,@window,@epoch,@binding,@operation,@prefix'
        $commands[0].CommandText="set local synchronous_commit=on"
        [void]$commands[0].ExecuteNonQuery()
        $commands[0].CommandText="call release_authority.consume($argsSql,null)"
        if ($commands[0].ExecuteScalar() -ne $true) { $transaction.Rollback();return $false }
        $transaction.Commit()
        $commands[1].CommandText="select release_authority.confirmed($argsSql)"
        if ($commands[1].ExecuteScalar() -ne $true) { throw 'Authority consumption not committed' }
        $confirmationTransaction.Commit()
        return $true
    } finally {
        foreach ($command in $commands) { $command.Dispose() }
        if ($transaction) { $transaction.Dispose() }
        if ($confirmationTransaction) { $confirmationTransaction.Dispose() }
    }
}
