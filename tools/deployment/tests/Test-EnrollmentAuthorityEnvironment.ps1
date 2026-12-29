#Requires -Version 7.6
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Broker.ps1')
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
try { $sid=$identity.User.Value } finally { $identity.Dispose() }
# No Files, credential, driver or connection exists: the real factory must reject earlier.
$context=@{Profile=@{expectedSid=$sid;machineName=[Environment]::MachineName}}
foreach ($name in 'PGOPTIONS','PGPASSWORD','PGPASSFILE','pgsslrootcert') {
    $previous=[Environment]::GetEnvironmentVariable($name)
    try {
        [Environment]::SetEnvironmentVariable($name,'isolated-test-value')
        $rejected=$false
        try { $null=Open-EnrollmentBrokerSession $context }
        catch {
            if ($_.Exception.GetBaseException().Message -cne 'Broker PostgreSQL environment rejected') { throw }
            $rejected=$true
        }
        if (!$rejected) { throw 'PostgreSQL environment reached credential factory' }
        Write-Output "PASS $name rejected before credential, driver or connection lookup"
    } finally { [Environment]::SetEnvironmentVariable($name,$previous) }
}
Write-Output 'LIMITATION actual local test token; no production SID, credential, database or launcher exercised'
