#Requires -Version 7.6
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$context=$null
try {
    # An enrolled native/OS launcher must sanitize the environment BEFORE starting this runtime.
    # Checking hooks here cannot undo code that ran before the entrypoint.
    foreach ($name in @('DOTNET_STARTUP_HOOKS','DOTNET_ADDITIONAL_DEPS','DOTNET_SHARED_STORE',
        'CORECLR_ENABLE_PROFILING','COR_ENABLE_PROFILING','CORECLR_PROFILER','COR_PROFILER')) {
        if (![string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable($name))) { throw 'Broker environment rejected' }
    }
    . (Join-Path $PSScriptRoot 'EnrollmentAuthority.Broker.ps1')
    Assert-EnrollmentBrokerEnvironment
    $context=Get-EnrollmentBrokerContext $PSScriptRoot
    $inputStream=[Console]::OpenStandardInput()
    try { $response=Invoke-EnrollmentBrokerDispatch $context $inputStream }
    finally { $inputStream.Dispose() }
    [Console]::Out.WriteLine(($response | ConvertTo-Json -Compress))
    [Console]::Out.Flush()
    if ($response.status -ceq 'Unproven') { exit 1 }
} catch {
    # No exception text, provider connection string, secret, or caller-controlled data is emitted.
    $response=@{version=1;status='Unproven'}
    if ($context -and $context.ContainsKey('Request')) { $response.requestId=$context.Request.RequestId.ToString('D') }
    [Console]::Out.WriteLine(($response | ConvertTo-Json -Compress))
    [Console]::Out.Flush()
    exit 1
} finally {
    if ($context) { foreach ($file in $context.Files.Values) { $file.Dispose() } }
}
