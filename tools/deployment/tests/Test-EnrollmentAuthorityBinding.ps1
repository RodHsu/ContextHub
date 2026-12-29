#Requires -Version 7.6
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Client.ps1')
$fields=[ordered]@{}
foreach ($name in 'HostId','TargetId','TenantId','ActorId','TransactionId','AuthorityId','WindowPolicy') {
    $fields[$name]="fixture/$name"
}
foreach ($name in 'RouteHash','OldCatalogHash','NewCatalogHash','ControllerHash','ManualHash','LockHash',
    'InstallerHash','RecoverHash','RegistrationHash','RollbackHash','SqlHash','ClientHash','ProviderLibraryHash') {
    $fields[$name]='a'*64
}
$baseline=Get-EnrollmentAuthorityBinding -Fields $fields
$reverse=[ordered]@{}
$keys=@($fields.Keys)
for ($i=$keys.Count-1;$i -ge 0;$i--) { $reverse[$keys[$i]]=$fields[$keys[$i]] }
if ((Get-EnrollmentAuthorityBinding -Fields $reverse) -cne $baseline) { throw 'Ordering changed binding' }
Write-Output 'PASS key order independent'
foreach ($name in $keys) {
    $prior=$fields[$name]
    try {
        $fields[$name]=if ($name.EndsWith('Hash',[StringComparison]::Ordinal)) { 'b'*64 } else { 'different' }
        if ((Get-EnrollmentAuthorityBinding -Fields $fields) -ceq $baseline) { throw 'Unbound field' }
    } finally { $fields[$name]=$prior }
}
Write-Output 'PASS all 20 fields bound'
$upper=[ordered]@{}
foreach ($name in $keys) { $upper[$name]=$fields[$name] }
$upper.SqlHash=('A'*64)
if ((Get-EnrollmentAuthorityBinding -Fields $upper) -cne $baseline) { throw 'Hash case changed binding' }
Write-Output 'PASS hash case canonical'
foreach ($mode in 'missing','unknown','invalid-hash','empty','oversize') {
    $invalid=[ordered]@{}
    foreach ($name in $keys) { $invalid[$name]=$fields[$name] }
    switch ($mode) {
        missing { $invalid.Remove('SqlHash') }
        unknown { $invalid.Remove('SqlHash');$invalid.Other='A'*64 }
        invalid-hash { $invalid.SqlHash='invalid' }
        empty { $invalid.HostId='' }
        oversize { $invalid.HostId='x'*4097 }
    }
    $errorSeen=$false
    try { $null=Get-EnrollmentAuthorityBinding -Fields $invalid }
    catch { $errorSeen=$_.Exception.Message -in 'Incomplete authority binding','Unknown authority binding field','Invalid authority binding hash','Invalid authority binding value' }
    if (!$errorSeen) { throw "Accepted $mode" }
    Write-Output "PASS rejected $mode"
}
