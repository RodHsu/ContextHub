#Requires -Version 7.6
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if (!$IsWindows) { throw 'Windows MSVC build required' }
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$allowed=[IO.Path]::GetFullPath((Join-Path $repo '.agent/local'))+[IO.Path]::DirectorySeparatorChar
$destination=[IO.Path]::GetFullPath($OutputDirectory)
if (!$destination.StartsWith($allowed,[StringComparison]::OrdinalIgnoreCase)) { throw 'Build output must be inside this worktree .agent/local' }
$compiler=Get-Command cl.exe -CommandType Application -ErrorAction Stop
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$records=@()
foreach ($target in @(@('BrokerLauncher','BrokerLauncher.cpp'),@('BrokerLauncherIoTests','tests/BrokerLauncherIoTests.cpp'))) {
    $executable=Join-Path $destination ($target[0]+'.exe');$object=Join-Path $destination ($target[0]+'.obj')
    $source=Join-Path $PSScriptRoot $target[1]
    $arguments=@('/nologo','/std:c++20','/W4','/WX','/analyze','/EHsc','/MT','/O2','/guard:cf',
        '/DUNICODE','/D_UNICODE','/D_WIN32_WINNT=0x0A00',('/Fe:'+ $executable),('/Fo:'+ $object),$source,
        '/link','/DYNAMICBASE','/NXCOMPAT','/HIGHENTROPYVA','/CETCOMPAT')
    & $compiler.Source @arguments 2>&1 | Tee-Object -FilePath (Join-Path $destination 'build.log') -Append
    if ($LASTEXITCODE) { throw 'Native compiler or static analysis rejected the candidate' }
    $records+=@{name=$target[0];sourceSha256=(Get-FileHash -LiteralPath $source).Hash;
        executableSha256=(Get-FileHash -LiteralPath $executable).Hash;
        executableBytes=(Get-Item -LiteralPath $executable).Length;flags=$arguments}
}
$metadata=@{artifacts=$records;compilerPath=$compiler.Source;
    compilerFileVersion=(Get-Item -LiteralPath $compiler.Source).VersionInfo.FileVersion;
    sourceHead=(& git -C $repo rev-parse HEAD);runnerImage=$env:ImageOS;runnerImageVersion=$env:ImageVersion}
$metadata | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $destination 'build-metadata.json') -Encoding utf8
Write-Output 'Built native candidate and separate I/O test binary; no host enrollment performed.'
