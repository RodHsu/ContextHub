#Requires -Version 7.6
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Executable)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
foreach ($case in @(@('cancel-writer',0),@('blocked-emit',1))) {
    $start=[Diagnostics.ProcessStartInfo]::new([IO.Path]::GetFullPath($Executable))
    $start.UseShellExecute=$false;$start.CreateNoWindow=$true
    $start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
    $start.ArgumentList.Add($case[0])
    $watch=[Diagnostics.Stopwatch]::StartNew();$process=[Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(5000)) { $process.Kill($true);throw 'Native I/O primitive exceeded test deadline' }
        if ($process.ExitCode -ne $case[1] -or $process.StandardOutput.ReadToEnd() -or $process.StandardError.ReadToEnd()) {
            throw 'Native I/O primitive did not fail closed as expected'
        }
    } finally { $process.Dispose();$watch.Stop() }
    Write-Output "PASS $($case[0]) with an unread pipe in $($watch.ElapsedMilliseconds)ms"
}
