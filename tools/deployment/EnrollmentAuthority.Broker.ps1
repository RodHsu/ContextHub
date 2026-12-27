#Requires -Version 7.6
# Imported only by the protected, fixed entrypoint; these functions are not a remote API.
function Assert-EnrollmentBrokerIdentity {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$ExpectedSid,[Parameter(Mandatory)][string]$MachineName)
    if (![OperatingSystem]::IsWindows() -or [Environment]::MachineName -ine $MachineName) { throw 'Broker host mismatch' }
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal=[Security.Principal.WindowsPrincipal]::new($identity)
        if (!$identity.IsAuthenticated -or $identity.User.Value -cne $ExpectedSid -or
            $ExpectedSid -notmatch '^S-1-5-21-\d+-\d+-\d+-\d+$' -or
            $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Broker token mismatch' }
    } finally { $identity.Dispose() }
}

function Assert-EnrollmentBrokerEnvironment {
    [CmdletBinding()]
    param()
    foreach ($name in [Environment]::GetEnvironmentVariables().Keys) {
        if ($name.StartsWith('PG',[StringComparison]::OrdinalIgnoreCase)) { throw 'Broker PostgreSQL environment rejected' }
    }
}

function Open-EnrollmentBrokerProtectedFile {
    [CmdletBinding()]
    [OutputType([IO.FileStream])]
    param([Parameter(Mandatory)][string]$Path,[Parameter(Mandatory)][long]$MaxBytes,[string]$PrivateReaderSid)
    if (![IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\',[StringComparison]::Ordinal) -or
        $Path.Substring(2).Contains(':')) { throw 'Broker local absolute path required' }
    if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path)).DriveType -ne [IO.DriveType]::Fixed) { throw 'Broker fixed local volume required' }
    $item=[IO.FileInfo]::new($Path)
    if (!$item.Exists -or $item.FullName -ine $Path) { throw 'Broker file missing' }
    $trusted=@('S-1-5-18','S-1-5-32-544')
    $write=[Security.AccessControl.FileSystemRights]::Write -bor [Security.AccessControl.FileSystemRights]::Delete -bor
        [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
        [Security.AccessControl.FileSystemRights]::ChangePermissions -bor [Security.AccessControl.FileSystemRights]::TakeOwnership
    for ($node=$item;$null -ne $node;) {
        if ($node.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Broker path reparse point' }
        $acl=[IO.FileSystemAclExtensions]::GetAccessControl($node)
        if ($trusted -notcontains $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value) { throw 'Broker path owner untrusted' }
        foreach ($ace in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
            if ($ace.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) { continue }
            $unsafe=if ($node -is [IO.FileInfo]) { $write } else {
                [Security.AccessControl.FileSystemRights]::Delete -bor [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
                [Security.AccessControl.FileSystemRights]::ChangePermissions -bor [Security.AccessControl.FileSystemRights]::TakeOwnership
            }
            if ($ace.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and
                $trusted -notcontains $ace.IdentityReference.Value -and ($ace.FileSystemRights -band $unsafe)) {
                throw 'Broker path writable by untrusted principal'
            }
            if ($node -is [IO.FileInfo] -and $PrivateReaderSid -and
                $ace.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and
                $trusted -notcontains $ace.IdentityReference.Value -and $ace.IdentityReference.Value -cne $PrivateReaderSid -and
                ($ace.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ReadData)) { throw 'Broker secret reader untrusted' }
        }
        if ($node -is [IO.FileInfo]) { $node=$node.Directory }
        else { $node=$node.Parent }
    }
    $file=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    if ($file.Length -eq 0 -or $file.Length -gt $MaxBytes) { $file.Dispose();throw 'Broker file size' }
    return $file
}

function ConvertFrom-EnrollmentBrokerProfile {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param([Parameter(Mandatory)][byte[]]$Bytes)
    if ($Bytes.Length -eq 0 -or $Bytes.Length -gt 32768) { throw 'Broker profile size' }
    $document=$null
    try {
        $options=[Text.Json.JsonDocumentOptions]::new();$options.MaxDepth=4
        $document=[Text.Json.JsonDocument]::Parse([Text.UTF8Encoding]::new($false,$true).GetString($Bytes),$options)
        function Convert-ProfileObject([Text.Json.JsonElement]$Element,[string[]]$Names) {
            if ($Element.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw 'Broker profile object required' }
            $map=[Collections.Generic.Dictionary[string,Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
            foreach ($p in $Element.EnumerateObject()) {
                if ($Names -cnotcontains $p.Name -or !$map.TryAdd($p.Name,$p.Value)) { throw 'Broker profile field rejected' }
            }
            if ($map.Count -ne $Names.Count) { throw 'Broker profile incomplete' }
            return ,$map
        }
        $keys=@('version','machineName','expectedSid','providerId','windowId','epoch','port','databaseUsername',
            'runtimeVersion','frameworkVersion','bindingFields','artifactHashes')
        $map=Convert-ProfileObject $document.RootElement $keys
        $configuration=@{}
        foreach ($key in $keys) {
            if ($key -in 'bindingFields','artifactHashes') { continue }
            $value=$map[$key]
            if ($key -in 'version','epoch','port') {
                $number=0L
                if ($value.ValueKind -ne [Text.Json.JsonValueKind]::Number -or !$value.TryGetInt64([ref]$number)) { throw 'Broker profile integer required' }
                $configuration[$key]=$number
            } else {
                if ($value.ValueKind -ne [Text.Json.JsonValueKind]::String -or [string]::IsNullOrWhiteSpace($value.GetString()) -or
                    $value.GetString().Length -gt 256) { throw 'Broker profile string required' }
                $configuration[$key]=$value.GetString()
            }
        }
        if ($configuration.version -ne 1 -or $configuration.epoch -lt 1 -or $configuration.port -lt 1024 -or $configuration.port -gt 65535 -or
            $configuration.databaseUsername -cnotmatch '^[a-z][a-z0-9_]{0,62}$' -or
            $configuration.expectedSid -cnotmatch '^S-1-5-21-\d+-\d+-\d+-\d+$') { throw 'Broker profile value rejected' }
        foreach ($key in 'providerId','windowId') {
            $id=[guid]::Empty
            if (![guid]::TryParseExact($configuration[$key],'D',[ref]$id) -or $id -eq [guid]::Empty) { throw 'Broker profile ID rejected' }
            $configuration[$key]=$id
        }
        $hashNames=@('Entry','Broker','Client','Protocol','Sql','Runtime','Npgsql','Logging','DependencyInjection','Credential','ProviderCa','SourceKey')
        $hashes=Convert-ProfileObject $map['artifactHashes'] $hashNames
        $configuration.artifactHashes=@{}
        foreach ($key in $hashNames) {
            if ($hashes[$key].ValueKind -ne [Text.Json.JsonValueKind]::String -or
                $hashes[$key].GetString() -cnotmatch '^[A-F0-9]{64}$') { throw 'Broker artifact hash rejected' }
            $configuration.artifactHashes[$key]=$hashes[$key].GetString()
        }
        $bindingNames=@('HostId','TargetId','TenantId','ActorId','TransactionId','AuthorityId','WindowPolicy',
            'RouteHash','OldCatalogHash','NewCatalogHash','ControllerHash','ManualHash','LockHash',
            'InstallerHash','RecoverHash','RegistrationHash','RollbackHash','SqlHash','ClientHash','ProviderLibraryHash')
        $fields=Convert-ProfileObject $map['bindingFields'] $bindingNames
        $configuration.bindingFields=@{}
        foreach ($key in $bindingNames) {
            if ($fields[$key].ValueKind -ne [Text.Json.JsonValueKind]::String) { throw 'Broker binding string required' }
            $configuration.bindingFields[$key]=$fields[$key].GetString()
        }
        foreach ($pair in @(@('SqlHash','Sql'),@('ClientHash','Client'),@('ProviderLibraryHash','Npgsql'))) {
            if ($configuration.bindingFields[$pair[0]] -cne $configuration.artifactHashes[$pair[1]]) { throw 'Broker binding artifact mismatch' }
        }
        return $configuration
    } finally { if ($document) { $document.Dispose() } }
}

function Assert-EnrollmentBrokerArtifact {
    [CmdletBinding()]
    param([Parameter(Mandatory)][IO.Stream]$Stream,
        [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$ExpectedHash)
    try {
        if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Stream)) -cne $ExpectedHash) { throw 'Broker artifact mismatch' }
    } finally { $Stream.Position=0 }
}

function Get-EnrollmentBrokerContext {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param([Parameter(Mandatory)][string]$Root)
    # Root comes exclusively from the fixed entrypoint's PSScriptRoot, never stdin or a caller argument.
    $files=@{};$succeeded=$false
    try {
        $profileFile=Open-EnrollmentBrokerProtectedFile (Join-Path $Root 'approved-profile.json') 32768
        $files.Profile=$profileFile
        $bytes=[byte[]]::new([int]$profileFile.Length);$profileFile.ReadExactly($bytes)
        $configuration=ConvertFrom-EnrollmentBrokerProfile $bytes
        Assert-EnrollmentBrokerIdentity $configuration.expectedSid $configuration.machineName
        if ($PSVersionTable.PSVersion.ToString() -cne $configuration.runtimeVersion -or
            [Environment]::Version.ToString() -cne $configuration.frameworkVersion -or
            [Environment]::ProcessPath -ine (Join-Path $Root 'runtime/pwsh.exe')) { throw 'Broker runtime mismatch' }
        $names=@{Entry='Invoke-EnrollmentBroker.ps1';Broker='EnrollmentAuthority.Broker.ps1';Client='EnrollmentAuthority.Client.ps1';
            Protocol='EnrollmentAuthority.Protocol.ps1';Sql='EnrollmentAuthority.sql';Runtime='runtime/pwsh.exe';
            Npgsql='driver/Npgsql.dll';Logging='driver/Microsoft.Extensions.Logging.Abstractions.dll';
            DependencyInjection='driver/Microsoft.Extensions.DependencyInjection.Abstractions.dll';
            Credential='broker-secret.bin';ProviderCa='provider-ca.pem';SourceKey='authorized_keys'}
        foreach ($key in $names.Keys) {
            $max=if ($key -eq 'Credential') { 8192 } else { 33554432 }
            $privateSid=if ($key -eq 'Credential') { $configuration.expectedSid } else { $null }
            $file=Open-EnrollmentBrokerProtectedFile (Join-Path $Root $names[$key]) $max -PrivateReaderSid $privateSid
            $files[$key]=$file
            Assert-EnrollmentBrokerArtifact $file $configuration.artifactHashes[$key]
        }
        . (Join-Path $Root $names.Client)
        $binding=Get-EnrollmentAuthorityBinding $configuration.bindingFields
        $succeeded=$true
        return @{Root=$Root;Profile=$configuration;Binding=$binding;Files=$files}
    } finally {
        if (!$succeeded) { foreach ($file in $files.Values) { $file.Dispose() } }
    }
}

function Import-EnrollmentBrokerDriver {
    [CmdletBinding()]
    param([Parameter(Mandatory)][hashtable]$Context)
    foreach ($pair in @(@('DependencyInjection','Microsoft.Extensions.DependencyInjection.Abstractions'),
        @('Logging','Microsoft.Extensions.Logging.Abstractions'),@('Npgsql','Npgsql'))) {
        $path=$Context.Files[$pair[0]].Name
        Assert-EnrollmentBrokerArtifact $Context.Files[$pair[0]] $Context.Profile.artifactHashes[$pair[0]]
        $loaded=@([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -ceq $pair[1] })
        if ($loaded.Count -gt 1 -or ($loaded.Count -eq 1 -and $loaded[0].Location -ine $path)) { throw 'Broker assembly already loaded elsewhere' }
        $assembly=[Reflection.Assembly]::LoadFrom($path)
        if ($assembly.Location -ine $path -or
            $assembly.FullName -cne [Reflection.AssemblyName]::GetAssemblyName($path).FullName -or
            (Get-FileHash -LiteralPath $assembly.Location).Hash -cne $Context.Profile.artifactHashes[$pair[0]]) { throw 'Broker loaded assembly mismatch' }
    }
}

function Get-EnrollmentBrokerCapabilityQuery {
    [CmdletBinding()]
    [OutputType([string])]
    param()
    return @'
select r.rolcanlogin and current_user=session_user and current_user=@expected_user
 and not (r.rolsuper or r.rolcreaterole or r.rolcreatedb or r.rolreplication or r.rolbypassrls)
 and pg_has_role(r.oid,'ctx_release_broker','MEMBER')
 and not exists(select 1 from pg_roles other where other.oid<>r.oid and other.rolname<>'ctx_release_broker' and pg_has_role(r.oid,other.oid,'MEMBER'))
 and not exists(select 1 from pg_database where datname=current_database() and datdba=r.oid)
 and not has_schema_privilege(r.oid,'release_authority','CREATE')
 and not exists(select 1 from pg_class c join pg_namespace n on n.oid=c.relnamespace
   where n.nspname='release_authority' and c.relkind in ('r','p','v','m','f')
   and (has_table_privilege(r.oid,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
     or has_any_column_privilege(r.oid,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))
 and not exists(select 1 from pg_proc p join pg_namespace n on n.oid=p.pronamespace
   where n.nspname='release_authority' and has_function_privilege(r.oid,p.oid,'EXECUTE')
   and p.oid not in ('release_authority.consume(uuid,uuid,bigint,text,text,integer)'::regprocedure,
     'release_authority.confirmed(uuid,uuid,bigint,text,text,integer)'::regprocedure,
     'release_authority.provider_identity()'::regprocedure,
     'release_authority.admission_ready(uuid,uuid,bigint,text,integer,uuid)'::regprocedure))
from pg_roles r where rolname=current_user
'@
}

function Open-EnrollmentBrokerSession {
    [CmdletBinding()]
    [OutputType([object[]])]
    param([Parameter(Mandatory)][hashtable]$Context)
    Assert-EnrollmentBrokerIdentity $Context.Profile.expectedSid $Context.Profile.machineName
    Assert-EnrollmentBrokerEnvironment
    $encrypted=[byte[]]::new([int]$Context.Files.Credential.Length)
    $plain=$null;$settings=$null;$connections=@();$succeeded=$false
    try {
        $Context.Files.Credential.Position=0;$Context.Files.Credential.ReadExactly($encrypted)
        $entropy=[Text.Encoding]::UTF8.GetBytes('ContextHub.ReleaseBroker.Secret.v1')
        $plain=[Security.Cryptography.ProtectedData]::Unprotect($encrypted,$entropy,[Security.Cryptography.DataProtectionScope]::CurrentUser)
        if ($plain.Length -eq 0 -or $plain.Length -gt 4096) { throw 'Broker secret size' }
        Import-EnrollmentBrokerDriver $Context
        $settings=[Npgsql.NpgsqlConnectionStringBuilder]::new()
        $settings.Host='127.0.0.1';$settings.Port=[int]$Context.Profile.port
        $settings.Database='ctx_release_approval';$settings.Username=$Context.Profile.databaseUsername
        $settings.Password=[Text.UTF8Encoding]::new($false,$true).GetString($plain)
        $settings.SslMode=[Npgsql.SslMode]::VerifyFull;$settings.RootCertificate=$Context.Files.ProviderCa.Name
        $settings.GssEncryptionMode=[Npgsql.GssEncryptionMode]::Disable
        $settings.Pooling=$false;$settings.Multiplexing=$false;$settings.Enlist=$false;$settings.PersistSecurityInfo=$false
        $settings.Options=''
        $settings.Timeout=3;$settings.CommandTimeout=5;$settings.IncludeErrorDetail=$false
        foreach ($i in 1..2) {
            $connection=[Npgsql.NpgsqlConnection]::new($settings.ConnectionString);$connections+=,$connection
            $connection.Open()
            $command=$connection.CreateCommand()
            try {
                $command.CommandText=Get-EnrollmentBrokerCapabilityQuery
                $expected=$command.CreateParameter();$expected.ParameterName='expected_user'
                $expected.DbType=[Data.DbType]::String;$expected.Value=$Context.Profile.databaseUsername
                [void]$command.Parameters.Add($expected)
                if ($command.ExecuteScalar() -ne $true) { throw 'Broker database capability mismatch' }
            } finally { $command.Dispose() }
        }
        $succeeded=$true
        return ,$connections
    } finally {
        [Array]::Clear($encrypted)
        if ($plain) { [Array]::Clear($plain) }
        if ($settings) { $settings.Clear() }
        if (!$succeeded) { foreach ($connection in $connections) { $connection.Dispose() } }
    }
}

function Invoke-EnrollmentBrokerDispatch {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param([Parameter(Mandatory)][hashtable]$Context,[Parameter(Mandatory)][IO.Stream]$InputStream,
        [Threading.CancellationToken]$CancellationToken=[Threading.CancellationToken]::None)
    Assert-EnrollmentBrokerIdentity $Context.Profile.expectedSid $Context.Profile.machineName
    if (![string]::IsNullOrEmpty($env:SSH_ORIGINAL_COMMAND)) { throw 'Broker remote command rejected' }
    $CancellationToken.ThrowIfCancellationRequested()
    . (Join-Path $Context.Root 'EnrollmentAuthority.Protocol.ps1')
    $request=Read-EnrollmentBrokerRequest $InputStream
    $Context.Request=$request
    $CancellationToken.ThrowIfCancellationRequested()
    $connections=@()
    try {
        $connections=Open-EnrollmentBrokerSession $Context
        $CancellationToken.ThrowIfCancellationRequested()
        . (Join-Path $Context.Root 'EnrollmentAuthority.Client.ps1')
        $arguments=@{Connection=$connections[0];Ticket=$request.Ticket;Window=$Context.Profile.windowId;
            ProviderId=$Context.Profile.providerId;Epoch=$Context.Profile.epoch;Binding=$Context.Binding;Prefix=$request.Prefix}
        if ($request.Action -ceq 'Consume') {
            $accepted=Invoke-EnrollmentAuthorityGrant @arguments -ConfirmationConnection $connections[1] -Operation $request.Operation
        } elseif ($request.Action -ceq 'Receipt') {
            $accepted=Test-EnrollmentAuthorityReceipt @arguments -Operation $request.Operation
        } else { $accepted=Test-EnrollmentAuthorityAdmission @arguments }
        $status=if ($request.Action -ceq 'Receipt') { if ($accepted) { 'Confirmed' } else { 'Unproven' } }
            elseif ($accepted) { 'Accepted' } else { 'Denied' }
        return @{version=1;requestId=$request.RequestId.ToString('D');ticket=$request.Ticket.ToString('D');
            status=$status;providerId=$Context.Profile.providerId.ToString('D');
            windowId=$Context.Profile.windowId.ToString('D');epoch=$Context.Profile.epoch;binding=$Context.Binding;
            action=$request.Action;operation=$request.Operation;prefix=$request.Prefix}
    } finally { foreach ($connection in $connections) { $connection.Dispose() } }
}
