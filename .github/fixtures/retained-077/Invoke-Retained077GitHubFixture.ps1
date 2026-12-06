#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$Patch,
    [Parameter(Mandatory)][ValidatePattern('\A[A-Fa-f0-9]{64}\z')][string]$PatchSha256,
    [Parameter(Mandatory)][string]$ResultsDirectory
)

$ErrorActionPreference = 'Stop'
if (!$IsLinux -or $env:GITHUB_ACTIONS -cne 'true' -or !$env:RUNNER_TEMP) {
    throw 'This fixture requires the authorized Linux GitHub Actions runner and its temporary workspace.'
}
$gitPath = (Get-Command git -CommandType Application | Select-Object -First 1).Source
$dotnetPath = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$repo = (Resolve-Path -LiteralPath $Repository).Path
$runnerTemp = (Resolve-Path -LiteralPath $env:RUNNER_TEMP).Path
$patchFile = (Resolve-Path -LiteralPath $Patch).Path
if ((Get-FileHash -LiteralPath $patchFile -Algorithm SHA256).Hash -ine $PatchSha256) {
    throw 'The fixture patch does not match the independently recorded SHA256.'
}

$retainedRevision = '93262610d8903efa17702a75aaabd5e41e8356be'
$retainedTree = 'ebee1763e391be81d629c06b78d93c06e032a239'
$candidateRevision = 'bdf270d91f4fa6175ceea68192ec6c3039dd9ec5'
$candidateTree = '41faa0fc2cac39fbaecbd2f1174d9943ba77f57e'
$migrationFile = 'src/Memory.Infrastructure/Sql/Migrations/077_canonical_tag_telemetry_event_metadata.sql'
$migrationSha256 = '8A533D59C4C41FA1D493BC594B73FA4F6744D9515ADFF475F81FF92136B58AA7'
$fixtureFile = 'tests/Memory.IntegrationTests/RetainedSkillTagAppTests.cs'
$fixtureMethod = 'Retained_v254_app_writes_legacy_telemetry_on_077_and_roll_forward_preserves_metadata'
$filter = "FullyQualifiedName=Memory.IntegrationTests.RetainedSkillTagAppTests.$fixtureMethod"

function Export-PinnedFixtureSource {
    param([string]$Revision, [string]$Tree, [string]$Destination)

    $actual = & $gitPath -C $repo rev-parse --verify "$Revision^{tree}"
    if ($LASTEXITCODE -ne 0 -or $actual -cne $Tree) { throw 'The Git checkout does not contain the exact source tree.' }
    $archive = "$Destination.zip"
    & $gitPath -C $repo archive --format=zip "--output=$archive" $Revision
    if ($LASTEXITCODE -ne 0) { throw 'The exact source archive could not be created.' }
    Expand-Archive -LiteralPath $archive -DestinationPath $Destination
}

$out = [IO.Path]::GetFullPath($ResultsDirectory)
if (![IO.Directory]::Exists($out)) { $null = New-Item -ItemType Directory -Path $out }
if (@(Get-ChildItem -LiteralPath $out -Force).Count) { throw 'The fixture results directory must start empty.' }
$scratch = Join-Path -Path $runnerTemp -ChildPath ('context-hub-retained-077-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $scratch
try {
    $oldSource = Join-Path -Path $scratch -ChildPath 'retained-source'
    $newSource = Join-Path -Path $scratch -ChildPath 'candidate-source'
    Export-PinnedFixtureSource -Revision $retainedRevision -Tree $retainedTree -Destination $oldSource
    Export-PinnedFixtureSource -Revision $candidateRevision -Tree $candidateTree -Destination $newSource
    $primaryParent = & $gitPath -C $repo rev-parse --verify "$candidateRevision^1"
    if ($LASTEXITCODE -ne 0 -or $primaryParent -cne $retainedRevision) {
        throw 'The candidate first parent is not the exact retained v254 source.'
    }
    if (@(Get-ChildItem -LiteralPath $oldSource -Recurse -Force -File).Count -ne 1012 -or
        (Test-Path -LiteralPath (Join-Path -Path $oldSource -ChildPath $migrationFile))) {
        throw 'The retained source must be the intact pre-077 tree.'
    }
    if ((Get-FileHash -LiteralPath (Join-Path -Path $newSource -ChildPath $migrationFile)).Hash -cne $migrationSha256) {
        throw 'The candidate does not contain the reviewed 077 SQL bytes.'
    }
    $patchStats = @(& $gitPath -C $newSource apply --numstat $patchFile)
    if ($LASTEXITCODE -ne 0 -or $patchStats.Count -ne 1 -or $patchStats[0] -cnotmatch "^[0-9]+\t[0-9]+\t$([regex]::Escape($fixtureFile))$") {
        throw 'The QA patch must only add the retained integration fixture.'
    }
    & $gitPath -C $newSource apply --check $patchFile
    if ($LASTEXITCODE -ne 0) { throw 'The fixture patch does not apply to the exact candidate source.' }
    & $gitPath -C $newSource apply $patchFile
    if ($LASTEXITCODE -ne 0) { throw 'The fixture patch was not applied.' }

    $app = Join-Path -Path $scratch -ChildPath 'app'
    $oldProject = Join-Path -Path $oldSource -ChildPath 'src/Memory.McpServer/Memory.McpServer.csproj'
    & $dotnetPath publish $oldProject -c Release -o $app -p:UseAppHost=false -p:Version=1.1.254 -p:InformationalVersion=1.1.254 > (Join-Path -Path $out -ChildPath 'retained-publish.log')
    if ($LASTEXITCODE -ne 0) { throw 'The exact retained source did not publish.' }
    $informationalVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path -Path $app -ChildPath 'Memory.McpServer.dll')).ProductVersion
    if ($informationalVersion -cne '1.1.254') { throw 'The retained fixture assembly has an unexpected informational version.' }
    $bundle = [ordered]@{
        source = $retainedRevision; tree = $retainedTree; trackedFiles = 1012; informationalVersion = $informationalVersion
        files = @(Get-ChildItem -LiteralPath $app -Recurse -Force -File | Sort-Object FullName | ForEach-Object {
            [ordered]@{ path = [IO.Path]::GetRelativePath($app, $_.FullName).Replace('\', '/'); sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
        })
    }
    $bundlePath = Join-Path -Path $scratch -ChildPath 'retained-077-bundle.json'
    $bundle | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $bundlePath -Encoding utf8
    $bundleSha256 = (Get-FileHash -LiteralPath $bundlePath).Hash
    Copy-Item -LiteralPath $bundlePath -Destination $out
    $env:CONTEXTHUB_TAG_TELEMETRY_077_RETAINED_RECEIPT = $bundlePath
    $env:CONTEXTHUB_TAG_TELEMETRY_077_RETAINED_RECEIPT_SHA256 = $bundleSha256
    $env:CONTEXTHUB_SKILL_TAG_RETAINED_DOTNET = $dotnetPath

    $project = Join-Path -Path $newSource -ChildPath 'tests/Memory.IntegrationTests/Memory.IntegrationTests.csproj'
    & $dotnetPath test $project -c Release --filter $filter --logger 'trx;LogFileName=retained-077.trx' --results-directory $out > (Join-Path -Path $out -ChildPath 'retained-077-test.log')
    if ($LASTEXITCODE -ne 0) { throw 'The exact retained integration fixture failed.' }
    [xml]$trx = Get-Content -LiteralPath (Join-Path -Path $out -ChildPath 'retained-077.trx') -Raw
    $results = @($trx.TestRun.Results.UnitTestResult)
    if ($results.Count -ne 1 -or $results[0].outcome -cne 'Passed' -or $results[0].testName -cnotlike "*.$fixtureMethod" -or
        [int]$trx.TestRun.ResultSummary.Counters.total -ne 1 -or [int]$trx.TestRun.ResultSummary.Counters.passed -ne 1) {
        throw 'The result does not prove one exact passing fixture. A skipped or missing test cannot pass this gate.'
    }
    $solution = Join-Path -Path $newSource -ChildPath 'ContextHub.slnx'
    $formatFile = Join-Path -Path $newSource -ChildPath $fixtureFile
    & $dotnetPath format $solution --verify-no-changes --include $formatFile > (Join-Path -Path $out -ChildPath 'retained-077-format.log')
    if ($LASTEXITCODE -ne 0) { throw 'The integration fixture failed the formatter check.' }
    [ordered]@{
        retainedSource = $retainedRevision; retainedTree = $retainedTree
        candidateSource = $candidateRevision; candidateTree = $candidateTree
        retainedBuildVersion = $informationalVersion; migrationSha256 = $migrationSha256
        fixturePatchSha256 = $PatchSha256; retainedBundleManifestSha256 = $bundleSha256
        fixture = $fixtureMethod; passed = 1; skipped = 0; formatterExit = 0
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path -Path $out -ChildPath 'retained-077-result.json') -Encoding utf8
} finally {
    $env:CONTEXTHUB_TAG_TELEMETRY_077_RETAINED_RECEIPT = $null
    $env:CONTEXTHUB_TAG_TELEMETRY_077_RETAINED_RECEIPT_SHA256 = $null
    $env:CONTEXTHUB_SKILL_TAG_RETAINED_DOTNET = $null
    $resolved = (Resolve-Path -LiteralPath $scratch).Path
    if ($resolved -cne $scratch -or [IO.Path]::GetDirectoryName($resolved) -cne $runnerTemp -or
        [IO.Path]::GetFileName($resolved) -cnotmatch '\Acontext-hub-retained-077-[0-9a-f]{32}\z') {
        throw 'The fixture scratch path no longer matches the owned directory.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
    if (Test-Path -LiteralPath $resolved) { throw 'The owned fixture scratch directory was not removed.' }
}
