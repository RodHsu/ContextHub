#Requires -Version 7.6
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$LauncherPath,
    [Parameter(Mandatory)][string]$RuntimeDirectory,
    [switch]$ConsoleControlOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows CI fixture only' }

$launcher = (Get-Item -LiteralPath $LauncherPath -ErrorAction Stop).FullName
$runtime = (Get-Item -LiteralPath $RuntimeDirectory -ErrorAction Stop).FullName
$runtimeExecutable = Join-Path $runtime 'pwsh.exe'
if ((Get-FileHash -LiteralPath $runtimeExecutable).Hash -cne '2A6769A3330DC1084D0154BFDE7D164AB750CA7F700F313F9D417C1BE78B2233') {
    throw 'Expected PowerShell 7.6.9 win-x64 fixture executable'
}
# Caller also verifies the official archive before extraction.
Add-Type -Path (Join-Path $PSScriptRoot 'Win32ProcessTestHost.cs')
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try { $runnerSid = $identity.User }
finally { $identity.Dispose() }
if ($runnerSid.Value -notmatch '^S-1-5-21-') { throw 'Fixture runner requires an actual Windows account SID' }

$base = (Get-Item -LiteralPath $env:RUNNER_TEMP -ErrorAction Stop).FullName
for ($node = [IO.DirectoryInfo]::new($base); $node; $node = $node.Parent) {
    if (!$node.Exists -or ($node.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unsafe runner temp anchor' }
}
$sandbox = Join-Path $base ('broker-launcher-ci-' + [guid]::NewGuid().ToString('N'))
$root = Join-Path $sandbox 'fixture'
$other = Join-Path $sandbox 'caller-cwd'
$fixtureExe = Join-Path $root 'BrokerLauncher.exe'
$reparse = Join-Path $root 'runtime\ci-junction'
$ownsSandbox = $false
$utf8 = [Text.UTF8Encoding]::new($false)

function Assert-Smoke([bool]$Passed, [string]$Name, [object]$Diagnostic = $null) {
    if (!$Passed) {
        $detail = if ($null -ne $Diagnostic) { $Diagnostic | ConvertTo-Json -Depth 3 -Compress } else { '' }
        throw "Launcher fixture assertion failed: $Name $detail"
    }
    Write-Output "PASS $Name"
}

function Protect-FixtureNode([IO.FileSystemInfo]$Node) {
    $admin = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $isDirectory = $Node -is [IO.DirectoryInfo]
    $acl = if ($isDirectory) { [Security.AccessControl.DirectorySecurity]::new() }
           else { [Security.AccessControl.FileSecurity]::new() }
    $acl.SetOwner($admin)
    $acl.SetAccessRuleProtection($true, $false)
    # Every node gets explicit rights because the launcher checks each directory's protected DACL.
    foreach ($entry in @(@($system, 'FullControl'), @($admin, 'FullControl'), @($runnerSid, 'ReadAndExecute'))) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            $entry[0], [Security.AccessControl.FileSystemRights]$entry[1], 'None', 'None', 'Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Node.FullName -AclObject $acl
    $check = Get-Acl -LiteralPath $Node.FullName
    if (!$check.AreAccessRulesProtected -or $check.GetOwner([Security.Principal.SecurityIdentifier]).Value -cne $admin.Value) {
        throw 'Runner could not establish fixture-only trusted ACL'
    }
}

function Invoke-Smoke([byte[]]$Bytes, [bool]$Close = $true, [hashtable]$Variables = @{}, [string]$Arguments = '',
    [int]$WaitMs = 22000, [switch]$VerifyGrandchildExit) {
    [Win32ProcessTestHost]::Run($fixtureExe, $Arguments, $other, $Bytes, $Close, $Variables, $WaitMs, $VerifyGrandchildExit.IsPresent)
}

function Assert-Unproven($Result, [string]$Name) {
    $expected = '{"version":1,"status":"Unproven"}'
    Assert-Smoke ($Result.ExitCode -eq 1 -and $Result.Stdout.TrimEnd() -ceq $expected -and
        [string]::IsNullOrEmpty($Result.Stderr)) $Name $Result
}

try {
    if (Test-Path -LiteralPath $sandbox) { throw 'Fixture path collision' }
    # The CI finally step can remove this exact owned fixture if a native API stalls
    # and the helper must end its process before PowerShell finally blocks can run.
    $cleanupRecord = Join-Path ([IO.Path]::GetDirectoryName($launcher)) 'smoke-fixture-path.txt'
    if (Test-Path -LiteralPath $cleanupRecord) { throw 'Fixture cleanup record already exists' }
    [IO.File]::WriteAllText($cleanupRecord, $sandbox, $utf8)
    [void][IO.Directory]::CreateDirectory($sandbox)
    $ownsSandbox = $true
    foreach ($path in $root, $other, (Join-Path $root 'runtime'), (Join-Path $root 'driver')) {
        [void][IO.Directory]::CreateDirectory($path)
    }
    $packaged = @(Get-ChildItem -LiteralPath $runtime -Force -Recurse)
    if (@($packaged | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) {
        throw 'Runtime source contains a reparse point'
    }
    foreach ($item in Get-ChildItem -LiteralPath $runtime -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $root 'runtime') -Recurse -Force
    }
    Copy-Item -LiteralPath $launcher -Destination $fixtureExe

    $child = @'
# LauncherFixture only. This script never opens a provider, SSH session, or credential.
$ErrorActionPreference = 'Stop'
$text = [Console]::In.ReadToEnd()
$mode = ($text | ConvertFrom-Json).Mode
if ($mode -ceq 'Stderr') {
    [Console]::Error.WriteLine('synthetic stderr')
} elseif ($mode -ceq 'Overflow') {
    [Console]::Out.Write(('x' * 4097))
    exit 0
} elseif ($mode -ceq 'Timeout') {
    Start-Sleep -Seconds 65
}
$grandchild = $null
if ($mode -ceq 'Grandchild') {
    $info = [Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($arg in '-NoLogo','-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 60') {
        $info.ArgumentList.Add($arg)
    }
    $descendant = [Diagnostics.Process]::Start($info)
    try { $grandchild = @{ id = $descendant.Id; start = $descendant.StartTime.ToUniversalTime().Ticks.ToString() } }
    finally { $descendant.Dispose() }
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $processArgs = [Environment]::GetCommandLineArgs()
    $result = @{
        marker = 'LauncherFixture'
        sid = $identity.User.Value
        admin = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        cwd = [Environment]::CurrentDirectory
        script = $PSCommandPath
        args = @($args)
        switches = @($processArgs | Select-Object -Skip 1)
        bytes = [Text.Encoding]::UTF8.GetByteCount($text)
        pg = [Environment]::GetEnvironmentVariable('PGOPTIONS')
        hook = [Environment]::GetEnvironmentVariable('DOTNET_STARTUP_HOOKS')
        hookMarker = [Environment]::GetEnvironmentVariable('LAUNCHER_FIXTURE_HOOK')
        psModulePath = [Environment]::GetEnvironmentVariable('PSModulePath')
        grandchild = $grandchild
    }
    [Console]::Out.WriteLine(($result | ConvertTo-Json -Depth 5 -Compress))
} finally { $identity.Dispose() }
'@
    $entry = Join-Path $root 'Invoke-EnrollmentBroker.ps1'
    [IO.File]::WriteAllText($entry, $child, $utf8)

    $stubs = @(
        'EnrollmentAuthority.Broker.ps1', 'EnrollmentAuthority.Client.ps1',
        'EnrollmentAuthority.Protocol.ps1', 'EnrollmentAuthority.sql', 'approved-profile.json',
        'driver/Npgsql.dll', 'driver/Microsoft.Extensions.Logging.Abstractions.dll',
        'driver/Microsoft.Extensions.DependencyInjection.Abstractions.dll', 'provider-ca.pem', 'authorized_keys'
    )
    foreach ($relative in $stubs) {
        [IO.File]::WriteAllText((Join-Path $root $relative), 'LauncherFixture inert stub', $utf8)
    }
    $hookSource = @'
using System;
public static class StartupHook
{
    public static void Initialize()
    {
        Environment.SetEnvironmentVariable("LAUNCHER_FIXTURE_HOOK", "synthetic-hook-ran");
    }
}
'@
    $hook = Join-Path $other 'LauncherFixtureHook.dll'
    Add-Type -TypeDefinition $hookSource -OutputAssembly $hook
    $testModulePath = Join-Path $other 'caller-module-path'
    $manifest = Join-Path $root 'launcher.sha256'
    # Pin the whole private execution tree, including the native executable and driver stubs.
    $inputs = @((Get-ChildItem -LiteralPath $root -File -Recurse -Force).FullName)
    $rows = @('ContextHub.BrokerLauncher.v1', ('SID ' + $runnerSid.Value))
    foreach ($path in $inputs | Sort-Object) {
        $rel = [IO.Path]::GetRelativePath($root, $path).Replace('\','/')
        $rows += (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash + '  ' + $rel
    }
    [IO.File]::WriteAllText($manifest, ($rows -join "`n") + "`n", $utf8)
    foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) { Protect-FixtureNode -Node $item }
    Protect-FixtureNode -Node (Get-Item -LiteralPath $root)
    foreach ($item in Get-ChildItem -LiteralPath $other -Recurse -Force) { Protect-FixtureNode -Node $item }
    Protect-FixtureNode -Node (Get-Item -LiteralPath $other)
    Protect-FixtureNode -Node (Get-Item -LiteralPath $sandbox)

    $probe = $utf8.GetBytes('{"Mode":"Observe"}')
    $injection = @{ PGOPTIONS = '-c role=synthetic_fixture'; DOTNET_STARTUP_HOOKS = $hook; PSModulePath = $testModulePath }
    $plainArgs = '-NoLogo -NoProfile -NonInteractive -Command "[Console]::Write(''synthetic-runtime-ran'')"'
    # The restricted token needs explicit access to every DLL, not merely the downloaded EXE.
    # Controls use the same protected runtime copy that the launcher will execute.
    $fixtureRuntimeExecutable = Join-Path $root 'runtime/pwsh.exe'
    $plain = [Win32ProcessTestHost]::Run($fixtureRuntimeExecutable, $plainArgs, $root, [byte[]]::new(0), $true, @{}, 20000, $false, $ConsoleControlOnly.IsPresent)
    Assert-Smoke ($plain.ExitCode -eq 0 -and $plain.Stdout -ceq 'synthetic-runtime-ran' -and !$plain.Stderr) 'direct PowerShell no-hook baseline' $plain
    if ($ConsoleControlOnly) {
        Write-Output 'LIMITATION direct restricted-token hidden new-console control only; no native launcher or broker acceptance'
        return
    }
    $controlArgs = '-NoLogo -NoProfile -NonInteractive -Command "[Console]::Write([Environment]::GetEnvironmentVariable(''LAUNCHER_FIXTURE_HOOK''))"'
    $control = [Win32ProcessTestHost]::Run($fixtureRuntimeExecutable, $controlArgs, $root, [byte[]]::new(0), $true, @{DOTNET_STARTUP_HOOKS=$hook}, 20000)
    Assert-Smoke ($control.ExitCode -eq 0 -and $control.Stdout -ceq 'synthetic-hook-ran' -and !$control.Stderr) 'direct PowerShell hook positive control' $control

    $ok = Invoke-Smoke -Bytes $probe -Variables $injection
    Assert-Smoke ($ok.ExitCode -eq 0 -and !$ok.Stderr) 'valid EOF reaches fixture child' $ok
    $result = $ok.Stdout | ConvertFrom-Json
    Assert-Smoke ($result.marker -ceq 'LauncherFixture' -and $result.sid -ceq $runnerSid.Value -and !$result.admin) 'actual runner SID, non-administrator token'
    Assert-Smoke ($result.cwd -ieq $root -and $result.script -ieq $entry -and @($result.args).Count -eq 0 -and
        ($result.switches -join '|') -ieq "-NoLogo|-NoProfile|-NonInteractive|-File|$entry") 'fixed directory, script and arguments'
    Assert-Smoke (!$result.pg -and !$result.hook -and !$result.hookMarker -and
        !$result.psModulePath.Contains($testModulePath, [StringComparison]::OrdinalIgnoreCase)) 'pre-runtime launcher excludes injected environment and startup hook'

    $exactInput = $utf8.GetBytes('{"Mode":"Observe"}'.PadRight(4096))
    $exact = Invoke-Smoke -Bytes $exactInput
    Assert-Smoke ($exact.ExitCode -eq 0 -and ($exact.Stdout | ConvertFrom-Json).bytes -eq 4096) 'accepts exactly 4096 bytes with EOF'
    Assert-Unproven (Invoke-Smoke -Bytes ([byte[]]::new(0))) 'empty input rejected'
    Assert-Unproven (Invoke-Smoke -Bytes ($utf8.GetBytes('x' * 4097))) '4097 bytes rejected'
    Assert-Unproven (Invoke-Smoke -Bytes ([byte[]]@(0xC3,0x28))) 'invalid UTF-8 rejected'
    $keptOpen = Invoke-Smoke -Bytes $probe -Close $false -WaitMs 18000
    Assert-Unproven $keptOpen 'no EOF rejected'
    Assert-Smoke ($keptOpen.ElapsedMilliseconds -ge 4500 -and $keptOpen.ElapsedMilliseconds -lt 18000) 'no EOF hits bounded native deadline'
    Assert-Unproven (Invoke-Smoke -Bytes $probe -Arguments 'synthetic-caller-argument') 'caller argument rejected'
    Assert-Unproven (Invoke-Smoke -Bytes $probe -Variables @{SSH_ORIGINAL_COMMAND='synthetic command'}) 'SSH_ORIGINAL_COMMAND rejected'

    $originalBytes = [IO.File]::ReadAllBytes($entry)
    try {
        [IO.File]::AppendAllText($entry, "`n# Fixture deliberate pin mismatch", $utf8)
        Assert-Unproven (Invoke-Smoke -Bytes $probe) 'modified pinned script rejected'
    } finally { [IO.File]::WriteAllBytes($entry, $originalBytes) }
    $uncovered = Join-Path $root 'runtime\extra-ci-file.txt'
    try {
        [IO.File]::WriteAllText($uncovered, 'synthetic uncovered file', $utf8)
        Assert-Unproven (Invoke-Smoke -Bytes $probe) 'extra runtime file outside manifest rejected'
    } finally { [IO.File]::Delete($uncovered) }
    $uncoveredDriver = Join-Path $root 'driver\UnregisteredFixture.dll'
    try {
        [IO.File]::WriteAllText($uncoveredDriver, 'inert unregistered fixture data', $utf8)
        Assert-Unproven (Invoke-Smoke -Bytes $probe) 'extra driver component outside manifest rejected'
    } finally { [IO.File]::Delete($uncoveredDriver) }
    $driverNode = Get-Item -LiteralPath (Join-Path $root 'driver')
    try {
        $unsafeAcl = Get-Acl -LiteralPath $driverNode.FullName
        $unsafeAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new('S-1-1-0'), 'Write', 'None', 'None', 'Allow'))
        Set-Acl -LiteralPath $driverNode.FullName -AclObject $unsafeAcl
        Assert-Unproven (Invoke-Smoke -Bytes $probe) 'untrusted driver-directory write rights rejected'
    } finally { Protect-FixtureNode -Node $driverNode }
    try {
        New-Item -ItemType Junction -Path $reparse -Target $other | Out-Null
        Assert-Unproven (Invoke-Smoke -Bytes $probe) 'runtime reparse point rejected'
    } finally {
        # Directory.Delete without recursion removes only the junction.
        if ([IO.Directory]::Exists($reparse)) { [IO.Directory]::Delete($reparse) }
    }

    Assert-Unproven (Invoke-Smoke -Bytes ($utf8.GetBytes('{"Mode":"Stderr"}'))) 'child stderr becomes Unproven'
    Assert-Unproven (Invoke-Smoke -Bytes ($utf8.GetBytes('{"Mode":"Overflow"}'))) 'child output above 4096 becomes Unproven'
    $expired = Invoke-Smoke -Bytes ($utf8.GetBytes('{"Mode":"Timeout"}')) -WaitMs 70000
    Assert-Unproven $expired 'child deadline becomes Unproven'
    Assert-Smoke ($expired.ElapsedMilliseconds -ge 43000 -and $expired.ElapsedMilliseconds -lt 70000) 'native child timeout precedes outer harness timeout'

    $grand = Invoke-Smoke -Bytes ($utf8.GetBytes('{"Mode":"Grandchild"}')) -VerifyGrandchildExit
    Assert-Smoke ($grand.ExitCode -eq 0 -and !$grand.Stderr) 'native job terminates real grandchild before outer harness cleanup'
    Write-Output 'LIMITATION isolated launcher CI smoke only; no real broker, SSH, DPAPI, provider or receipt'
} finally {
    if ($ownsSandbox) {
        $item = Get-Item -LiteralPath $sandbox -Force
        if ($item.FullName -ine $sandbox -or $item.Parent.FullName -ine $base -or
            ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            @(Get-ChildItem -LiteralPath $sandbox -Force -Recurse -Attributes ReparsePoint).Count) {
            throw 'Unsafe fixture cleanup path'
        }
        Remove-Item -LiteralPath $sandbox -Recurse -Force
        if (Test-Path -LiteralPath $sandbox) { throw 'Fixture directory remains' }
    }
}
