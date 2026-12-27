#Requires -Version 7.4
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../EnrollmentAuthority.Client.ps1')
$fields=[ordered]@{}
foreach ($name in 'HostId','TargetId','TenantId','ActorId','TransactionId','AuthorityId','WindowPolicy') {
    $fields[$name]='fixture/'+$name
}
$hashFields=@('RouteHash','OldCatalogHash','NewCatalogHash','ControllerHash','ManualHash','LockHash',
    'InstallerHash','RecoverHash','RegistrationHash','RollbackHash','SqlHash','ClientHash','ProviderLibraryHash')
foreach ($name in $hashFields) { $fields[$name]='a'*64 }
# Captured from the unchanged, well-formed fixture before the strict-anchor correction.
$expected='2A42228E7488F37741B180A4E9DBB9AEAB4E502827F8B4F61A149B6A116C61E6'
if ((Get-EnrollmentAuthorityBinding -Fields $fields) -cne $expected) { throw 'Well-formed binding changed' }
Write-Output 'PASS well-formed binding unchanged'
foreach ($name in $hashFields) {
    $original=$fields[$name];$failureText=$null
    try {
        $fields[$name]+="`n"
        try { $null=Get-EnrollmentAuthorityBinding -Fields $fields }
        catch { $failureText=$_.Exception.Message }
        if ($failureText -cne 'Invalid authority binding hash') { throw "Trailing LF accepted in $name" }
    } finally { $fields[$name]=$original }
    Write-Output "PASS $name trailing LF rejected"
}
Write-Output 'Completed one source-hash regression across 13 fields plus the unchanged canonical binding check; no provider or transport.'
