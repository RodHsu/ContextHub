#Requires -Version 7.6
# Executes the new authority schema only in a disposable loopback PostgreSQL instance.
[CmdletBinding()]
param([switch]$AdmissionOnly,[switch]$ConfirmationOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if (!$IsWindows) { throw 'Windows fixture only' }
$base=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../.agent/local/broker'))
for ($d=[IO.DirectoryInfo]::new($base);$d;$d=$d.Parent) {
    if (!$d.Exists -or ($d.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unsafe fixture path' }
}
$id=[guid]::NewGuid()
$root=Join-Path $base "schema-$id"
$native=Join-Path $root 'native'
$cluster=Join-Path $root 'cluster'
$bin=Join-Path $native 'package/native/bin'
$pwFile=Join-Path $root 'password'
$log=Join-Path $root 'pg.log'
$connections=@{}
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Client.ps1')
$logging=Get-ChildItem "$env:DOTNET_ROOT/shared/Microsoft.AspNetCore.App/10.*/Microsoft.Extensions.Logging.Abstractions.dll" | Select-Object -Last 1
[void][Reflection.Assembly]::LoadFrom($logging.FullName)
[void][Reflection.Assembly]::LoadFrom("$env:USERPROFILE/.nuget/packages/npgsql/10.0.3/lib/net10.0/Npgsql.dll")
$password=[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
$listener.Start();$port=$listener.LocalEndpoint.Port;$listener.Stop()
function Open-Fixture([string]$Name,[string]$Database) {
    $settings=[Npgsql.NpgsqlConnectionStringBuilder]::new()
    $settings.Host='127.0.0.1';$settings.Port=$port;$settings.Username=$Name
    $settings.Password=$password;$settings.Database=$Database;$settings.Pooling=$false
    $db=[Npgsql.NpgsqlConnection]::new($settings.ConnectionString);$db.Open()
    $connections[$Name]=$db
    if ((Invoke-Scalar $Name "select current_setting('lab.isolated')") -cne "$id") { throw 'Wrong fixture' }
}
function Invoke-Scalar([string]$Name,[string]$Sql) {
    $cmd=$connections[$Name].CreateCommand()
    try { $cmd.CommandText=$Sql;$cmd.CommandTimeout=5;$cmd.ExecuteScalar() }
    finally { $cmd.Dispose() }
}
function Assert-True([bool]$Condition,[string]$Label) {
    if (!$Condition) { throw $Label };Write-Output "PASS $Label"
}
function Assert-Denied([string]$Name,[string]$Sql) {
    try { $null=Invoke-Scalar $Name $Sql }
    catch {
        if ($_.Exception.GetBaseException().SqlState -ne '42501') { throw }
        Write-Output "PASS $Name denied $($Sql.Split(' ')[0])";return
    }
    throw 'Unexpected privilege'
}
function Start-Window {
    [CmdletBinding(SupportsShouldProcess)]
    [OutputType([hashtable])]
    param()
    if (!$PSCmdlet.ShouldProcess('isolated ledger','Begin window')) { throw 'Fixture window not requested' }
    $cmd=$connections.issuer.CreateCommand()
    try {
        $cmd.CommandText="select * from release_authority.begin_window('$binding',120)"
        $r=$cmd.ExecuteReader()
        try { if (!$r.Read()) { throw 'No window' };@{window=$r.GetGuid(0);epoch=$r.GetInt64(1);revision=$r.GetInt64(2)} }
        finally { $r.Dispose() }
    } finally { $cmd.Dispose() }
}
function New-Grant {
    [CmdletBinding(SupportsShouldProcess)]
    [OutputType([guid])]
    param([string]$Operation,[int]$Prefix)
    if (!$PSCmdlet.ShouldProcess('isolated ledger','Issue grant')) { throw 'Fixture grant not requested' }
    [guid](Invoke-Scalar issuer "select release_authority.issue('$($window.window)',$($window.epoch),'$binding','$Operation',$Prefix,120)")
}
function Use-Grant([guid]$Ticket,[string]$Operation,[int]$Prefix) {
    Invoke-EnrollmentAuthorityGrant -Connection $connections.broker -ConfirmationConnection $connections.observer `
        -ProviderId $providerId -Ticket $Ticket -Window $window.window -Epoch $window.epoch -Binding $binding -Operation $Operation -Prefix $Prefix
}
$package=Join-Path $base 'native.tgz'
if ((Get-FileHash $package).Hash -cne '7ABB702ED3B9B82FE2807E48938F53638EE61F91F9F79454895C28B9205B956A') { throw 'Archive pin' }
New-Item -ItemType Directory $native -Force | Out-Null
try {
    & tar -xzf $package -C $native
    if ($LASTEXITCODE) { throw 'Unpack' }
    [IO.File]::WriteAllText($pwFile,$password)
    & "$bin/initdb.exe" -D $cluster --auth=scram-sha-256 -U fixture --pwfile=$pwFile --locale=C -E UTF8 | Out-Null
    if ($LASTEXITCODE) { throw 'Init' };[IO.File]::Delete($pwFile)
    $argList='-D "{0}" -l "{1}" -o "-h 127.0.0.1 -p {2} -c lab.isolated={3} -c max_connections=10 -c shared_buffers=16MB -c max_parallel_workers=0 -c log_statement=none" -w start' -f $cluster,$log,$port,$id
    $ctl=Start-Process "$bin/pg_ctl.exe" -ArgumentList $argList -WindowStyle Hidden -PassThru
    if (!$ctl.WaitForExit(60000) -or $ctl.ExitCode) { throw 'Start' }
    Open-Fixture fixture postgres
    $null=Invoke-Scalar fixture 'create database ctx_release_approval'
    $connections.fixture.Dispose();Open-Fixture fixture ctx_release_approval
    $sql=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '../EnrollmentAuthority.sql'))
    Write-Output "schema=$((Get-FileHash (Join-Path $PSScriptRoot '../EnrollmentAuthority.sql')).Hash)"
    $null=Invoke-Scalar fixture $sql
    foreach ($role in 'issuer','broker','deployer','observer') {
        $null=Invoke-Scalar fixture "create role $role login password '$password'"
        if ($role -in 'issuer','broker','observer') {
            $group=if ($role -eq 'issuer') { 'issuer' } else { 'broker' }
            $null=Invoke-Scalar fixture "grant ctx_release_$group to $role"
        }
        Open-Fixture $role ctx_release_approval
    }
    $binding='A'*64
    $providerId=Invoke-Scalar broker 'select release_authority.provider_identity()'
    if ($ConfirmationOnly) {
        $window=Start-Window
        $ticket=New-Grant Install 0
        $before=Invoke-Scalar fixture 'select revision from release_authority.state'
        $callerTransaction=$connections.observer.BeginTransaction([Data.IsolationLevel]::RepeatableRead)
        try {
            $null=Invoke-Scalar observer 'select release_authority.provider_identity()'
            $rejected=$false
            try { $null=Use-Grant -Ticket $ticket -Operation Install -Prefix 0 }
            catch { $rejected=$_.Exception.GetBaseException() -is [InvalidOperationException] }
            Assert-True $rejected 'existing confirmation snapshot rejected before consumption'
            Assert-True (Invoke-Scalar fixture "select spent_at is null from release_authority.grants where id='$ticket'") 'confirmation rejection leaves ticket unused'
            Assert-True ((Invoke-Scalar fixture 'select revision from release_authority.state') -eq $before) 'confirmation rejection leaves revision unchanged'
        } finally { $callerTransaction.Rollback();$callerTransaction.Dispose() }
        Assert-True (Use-Grant -Ticket $ticket -Operation Install -Prefix 0) 'same ticket commits with owned confirmation transaction'
        Assert-True (Invoke-Scalar observer "select release_authority.confirmed('$ticket','$($window.window)',$($window.epoch),'$binding','Install',0)") 'committed new receipt visible'
        Write-Output 'PASS confirmation-transaction delta only'
        return
    }
    if ($AdmissionOnly) {
        foreach ($prefix in 0,4) {
            $window=Start-Window
            $complete=New-Grant Complete $prefix
            Assert-True (Use-Grant -Ticket $complete -Operation Complete -Prefix $prefix) "admission Complete/$prefix"
            $reopen=New-Grant Reopen $prefix
            $probe=@{Connection=$connections.broker;Ticket=$reopen;Window=$window.window;ProviderId=$providerId;Epoch=$window.epoch;Binding=$binding;Prefix=$prefix}
            Assert-True (!(Test-EnrollmentAuthorityAdmission @probe)) 'unspent reopen cannot admit'
            Assert-True (Use-Grant -Ticket $reopen -Operation Reopen -Prefix $prefix) "admission Reopen/$prefix"
            Assert-True (Test-EnrollmentAuthorityAdmission @probe) 'durable completed admission'
            $tx=$connections.broker.BeginTransaction([Data.IsolationLevel]::RepeatableRead)
            try {
                $rejected=$false
                try { $null=Test-EnrollmentAuthorityAdmission @probe }
                catch { $rejected=$_.Exception.GetBaseException() -is [InvalidOperationException] }
                Assert-True $rejected 'admission rejects caller snapshot transaction'
            } finally { $tx.Rollback();$tx.Dispose() }
            $null=Invoke-Scalar fixture "update release_authority.grants set deadline=now()-interval '1 second' where id='$reopen';update release_authority.state set deadline=now()-interval '1 second'"
            Assert-True (Test-EnrollmentAuthorityAdmission @probe) 'completed admission survives grant deadline'
            Assert-True (!(Use-Grant -Ticket $reopen -Operation Reopen -Prefix $prefix)) 'completed admission cannot reuse grant'
            $probe.ProviderId=[guid]::NewGuid()
            Assert-True (!(Test-EnrollmentAuthorityAdmission @probe)) 'admission provider mismatch'
            $probe.ProviderId=$providerId
            if ($prefix -eq 0) {
                Assert-True (Invoke-Scalar issuer "select release_authority.close_window('$($window.window)',$($window.epoch))") 'owner revokes completed admission'
                Assert-True (!(Test-EnrollmentAuthorityAdmission @probe)) 'revoked completed admission denied'
            }
            $newWindow=Start-Window
            Assert-True (!(Test-EnrollmentAuthorityAdmission @probe)) 'new maintenance window revokes old admission'
            Assert-True ($newWindow.epoch -gt $window.epoch) 'maintenance epoch advances'
        }
        Write-Output 'PASS admission-only delta'
        return
    }
    $window=Start-Window
    $ticket=New-Grant Install 0
    foreach ($role in 'issuer','broker','deployer') {
        Assert-Denied $role "insert into release_authority.grants(id,spent_at) values(gen_random_uuid(),now())"
        Assert-Denied $role 'update release_authority.grants set spent_at=null'
    }
    Assert-Denied broker "select release_authority.begin_window('$binding',120)"
    Assert-Denied issuer "call release_authority.consume('$ticket','$($window.window)',$($window.epoch),'$binding','Install',0,null)"
    $savedProvider=$providerId
    try {
        $providerId=[guid]::NewGuid()
        try { $null=Use-Grant -Ticket $ticket -Operation Install -Prefix 0;throw 'Wrong provider accepted' }
        catch { if ($_.Exception.Message -cne 'Authority provider mismatch') { throw };Write-Output 'PASS provider pin mismatch denied' }
    } finally { $providerId=$savedProvider }
    Assert-True (!(Use-Grant -Ticket $ticket -Operation Recover -Prefix 0)) 'wrong operation denied'
    Assert-True (!(Use-Grant -Ticket $ticket -Operation Install -Prefix 1)) 'wrong prefix denied'
    $savedBinding=$binding
    try { $binding='B'*64;Assert-True (!(Use-Grant -Ticket $ticket -Operation Install -Prefix 0)) 'wrong binding denied' }
    finally { $binding=$savedBinding }
    $tx=$connections.broker.BeginTransaction()
    try {
        $rejected=$false
        try { $null=Use-Grant -Ticket $ticket -Operation Install -Prefix 0 }
        catch { $rejected=$_.Exception.GetBaseException() -is [InvalidOperationException] }
        Assert-True $rejected 'client rejects caller transaction before consume'
        Assert-True (!(Invoke-Scalar observer "select release_authority.confirmed('$ticket','$($window.window)',$($window.epoch),'$binding','Install',0)")) 'uncommitted receipt invisible'
    } finally { $tx.Rollback();$tx.Dispose() }
    Assert-True (Use-Grant -Ticket $ticket -Operation Install -Prefix 0) 'rolled back ticket remains usable'
    Assert-True (Invoke-Scalar observer "select release_authority.confirmed('$ticket','$($window.window)',$($window.epoch),'$binding','Install',0)") 'committed receipt visible'
    Assert-True (!(Use-Grant -Ticket $ticket -Operation Install -Prefix 0)) 'spent replay denied'
    $durable=New-Grant Recover 4
    $null=Invoke-Scalar broker 'set synchronous_commit=off'
    $rejected=$false
    try { $null=Invoke-Scalar broker "call release_authority.consume('$durable','$($window.window)',$($window.epoch),'$binding','Recover',4,null)" }
    catch { $rejected=$_.Exception.GetBaseException().SqlState -ceq '55000' }
    Assert-True $rejected 'raw asynchronous consume refused'
    Assert-True (Use-Grant -Ticket $durable -Operation Recover -Prefix 4) 'client synchronous transaction overrides async session'
    Assert-True ((Invoke-Scalar broker 'show synchronous_commit') -ceq 'off') 'local setting restored after durable commit'
    & "$bin/pg_ctl.exe" -D $cluster -w -m immediate stop | Out-Null
    if ($LASTEXITCODE) { throw 'Crash stop' }
    foreach ($connection in $connections.Values) { $connection.Dispose() };$connections.Clear()
    $ctl=Start-Process "$bin/pg_ctl.exe" -ArgumentList $argList -WindowStyle Hidden -PassThru
    if (!$ctl.WaitForExit(60000) -or $ctl.ExitCode) { throw 'Crash recovery' }
    foreach ($role in 'fixture','issuer','broker','deployer','observer') { Open-Fixture $role ctx_release_approval }
    Assert-True (!(Use-Grant -Ticket $durable -Operation Recover -Prefix 4)) 'acknowledged ticket survives immediate provider crash'
    Assert-True (Invoke-Scalar observer "select release_authority.confirmed('$durable','$($window.window)',$($window.epoch),'$binding','Recover',4)") 'durable exact receipt survives crash'
    $revoked=New-Grant Recover 4
    Assert-True (Invoke-Scalar issuer "select release_authority.revoke('$revoked')") 'revoke'
    Assert-True (!(Use-Grant -Ticket $revoked -Operation Recover -Prefix 4)) 'revoked denied'
    $race=New-Grant Recover 4
    $commands=@()
    try {
        foreach ($name in 'broker','observer') {
            $cmd=$connections[$name].CreateCommand()
            $cmd.CommandText="call release_authority.consume('$race','$($window.window)',$($window.epoch),'$binding','Recover',4,null)"
            $cmd.CommandTimeout=5;$commands+=$cmd
        }
        $first=$commands[0].ExecuteScalarAsync()
        $second=$commands[1].ExecuteScalarAsync()
        $results=@($first.GetAwaiter().GetResult(),$second.GetAwaiter().GetResult())
        Assert-True (@($results | Where-Object { $_ -eq $true }).Count -eq 1) 'two sessions one consumer'
    } finally { foreach ($cmd in $commands) { $cmd.Dispose() } }
    foreach ($prefix in 0,4) {
        $window=Start-Window
        $complete=New-Grant Complete $prefix
        Assert-True (Use-Grant -Ticket $complete -Operation Complete -Prefix $prefix) "Complete/$prefix"
        $reopen=New-Grant Reopen $prefix
        Assert-True (Use-Grant -Ticket $reopen -Operation Reopen -Prefix $prefix) "Reopen/$prefix"
        Assert-True (!(Use-Grant -Ticket $complete -Operation Complete -Prefix $prefix)) 'closed completion replay denied'
        Assert-True (!(Use-Grant -Ticket $reopen -Operation Reopen -Prefix $prefix)) 'closed reopen replay denied'
    }
    $before=$window
    $window=Start-Window
    Assert-True ($window.epoch -gt $before.epoch -and $window.revision -gt $before.revision) 'epoch and revision increase after terminal window'
    Assert-True (!(Use-Grant -Ticket $reopen -Operation Reopen -Prefix 4)) 'cross-window replay denied'
    $ticket=New-Grant Install 0
    $null=Invoke-Scalar fixture "update release_authority.grants set deadline=now()-interval '1 second' where id='$ticket'"
    Assert-True (!(Use-Grant -Ticket $ticket -Operation Install -Prefix 0)) 'expired denied'
    $spent=New-Grant Install 0
    Assert-True (Use-Grant -Ticket $spent -Operation Install -Prefix 0) 'confirmation lifetime test'
    $null=Invoke-Scalar fixture "update release_authority.grants set deadline=now()-interval '1 second' where id='$spent'"
    Assert-True (!(Invoke-Scalar observer "select release_authority.confirmed('$spent','$($window.window)',$($window.epoch),'$binding','Install',0)")) 'expired confirmation refused without reviving spent grant'
    Assert-True (Invoke-Scalar issuer "select release_authority.close_window('$($window.window)',$($window.epoch))") 'owner closes window'
    Assert-True (!(Use-Grant -Ticket $ticket -Operation Install -Prefix 0)) 'closed window denied'
    Write-Output 'PASS new production-schema candidate only; no controller or host integration acceptance'
} finally {
    foreach ($connection in $connections.Values) { $connection.Dispose() }
    if (Test-Path (Join-Path $cluster 'postmaster.pid')) {
        & "$bin/pg_ctl.exe" -D $cluster -w -m fast stop | Out-Null
        if ($LASTEXITCODE) { throw 'Stop' }
    }
    if ([IO.Path]::GetFullPath($root) -cne (Join-Path $base "schema-$id") -or (Get-Item $root).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Cleanup boundary' }
    Remove-Item -LiteralPath $root -Recurse -Force
}
