#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RetainedApp,
    [Parameter(Mandatory)][string]$CandidateApp
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) {
    throw 'This rehearsal runs on an isolated GitHub Actions runner.'
}
$proofPath = Join-Path $env:RUNNER_TEMP 'phase1-rollback-proof.json'
$fixtureToken = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
$fixturePassword = [Guid]::NewGuid().ToString('N')
$project = 'phase1-rollback-fixture'
$containers = [Collections.Generic.List[string]]::new()
$phases = [Collections.Generic.List[object]]::new()
$stage = 'fixtures'
$app = $null
$failure = $null
$cleanupSucceeded = $true

function Invoke-LoopbackContainer {
    param([string]$Image, [int]$Port, [string[]]$Options, [string[]]$Command)

    $id = docker run --detach --label contexthub.test=phase1-rollback --publish "127.0.0.1::${Port}" @Options $Image @Command
    if ($LASTEXITCODE -ne 0 -or $id -cnotmatch '^[a-f0-9]{64}$') { throw "Container startup failed for $Image" }
    $containers.Add($id)
    $binding = docker port $id "$Port/tcp"
    if ($LASTEXITCODE -ne 0 -or $binding -cnotmatch '^127\.0\.0\.1:([0-9]+)$') { throw 'Fixture must listen on loopback' }
    return [pscustomobject]@{ Id = $id; Port = [int]$Matches[1] }
}

function Invoke-RehearsalApp {
    param([string]$Directory)

    $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $info.ArgumentList.Add((Join-Path $Directory 'Memory.McpServer.dll'))
    $info.WorkingDirectory = $Directory
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $settings = @{
        ASPNETCORE_ENVIRONMENT = 'Testing'
        ASPNETCORE_URLS = 'http://127.0.0.1:0'
        ConnectionStrings__Postgres = "Host=127.0.0.1;Port=$($postgres.Port);Database=postgres;Username=postgres;Password=$fixturePassword"
        ConnectionStrings__Redis = "127.0.0.1:$($redis.Port),password=$fixturePassword,abortConnect=false"
        Embeddings__Provider = 'Deterministic'
        Embeddings__Profile = 'compact'
        Embeddings__ModelKey = 'deterministic-384'
        Embeddings__Dimensions = '384'
        Memory__Namespace = 'phase1-rollback-test'
        ContextHub__Security__RequireAuthentication = 'true'
        ContextHub__Security__BootstrapToken = $fixtureToken
        ContextHub__Security__BootstrapTenantSlug = $project
        ContextHub__Security__BootstrapUsername = 'rollback-fixture'
        ContextHub__Security__BootstrapAllowedProjectIds = $project
        Logging__LogLevel__Default = 'Warning'
        'Logging__LogLevel__Microsoft.Hosting.Lifetime' = 'Information'
    }
    foreach ($key in $settings.Keys) { $info.Environment[$key] = $settings[$key] }
    $process = [Diagnostics.Process]::Start($info)
    return [pscustomobject]@{ Process = $process; Error = $process.StandardError.ReadToEndAsync(); Url = $null; Output = $null }
}

function Wait-RehearsalApp {
    param($Handle)

    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(60))
    try {
        while ($true) {
            $line = $Handle.Process.StandardOutput.ReadLineAsync($timeout.Token).AsTask().GetAwaiter().GetResult()
            if ($null -eq $line) { throw 'App exited before assigning a loopback port' }
            if ($line -match 'Now listening on: (http://127\.0\.0\.1:[0-9]+)$') {
                $Handle.Url = $Matches[1]
                $Handle.Output = $Handle.Process.StandardOutput.ReadToEndAsync()
                break
            }
        }
    } finally { $timeout.Dispose() }

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(45)
    do {
        if ($Handle.Process.HasExited) { throw 'App exited before readiness' }
        $response = Invoke-WebRequest -Uri "$($Handle.Url)/health/ready" -TimeoutSec 3 -SkipHttpErrorCheck
        if ($response.StatusCode -eq 200) { return }
        Start-Sleep -Milliseconds 300
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw 'App readiness timed out'
}

function Close-RehearsalApp {
    param($Handle)

    if ($null -eq $Handle) { return }
    try {
        if (-not $Handle.Process.HasExited) { $Handle.Process.Kill() }
        if (-not $Handle.Process.WaitForExit(10000)) { throw 'Owned process did not exit' }
    } finally { $Handle.Process.Dispose() }
}

function Read-MigrationLedger {
    param([int]$ExpectedCount)

    $sql = "SELECT name || '|' || EXTRACT(EPOCH FROM applied_at)::text FROM schema_migrations ORDER BY name"
    $rows = @(docker exec $postgres.Id psql -X -U postgres -d postgres -At -v ON_ERROR_STOP=1 -c $sql)
    if ($LASTEXITCODE -ne 0 -or $rows.Count -ne $ExpectedCount) { throw 'Unexpected migration ledger count' }
    return $rows
}

function Invoke-RehearsalMemoryWrite {
    param($Handle, [string]$Content)

    $body = @{
        jsonrpc = '2.0'; id = 1; method = 'tools/call'
        params = @{
            name = 'memory_upsert'
            _meta = @{
                'io.modelcontextprotocol/protocolVersion' = '2026-07-28'
                'io.modelcontextprotocol/clientInfo' = @{ name = 'ContextHub.RollbackTest'; version = '1' }
                'io.modelcontextprotocol/clientCapabilities' = @{}
            }
            arguments = @{ request = @{
                externalKey = 'rollback-proof'; scope = 'Project'; memoryType = 'Fact'
                title = 'Synthetic rollback fixture'; content = $Content; summary = 'Synthetic'
                sourceType = 'document'; sourceRef = 'fixture'; tags = @('rollback-proof')
                importance = 0.5; confidence = 0.9; projectId = $project
            } }
        }
    } | ConvertTo-Json -Depth 8 -Compress
    $headers = @{
        Authorization = "Bearer $fixtureToken"; Accept = 'application/json, text/event-stream'
        'MCP-Protocol-Version' = '2026-07-28'; 'Mcp-Method' = 'tools/call'; 'Mcp-Name' = 'memory_upsert'
    }
    $raw = (Invoke-WebRequest -Uri "$($Handle.Url)/mcp" -Method Post -Body $body -Headers $headers -ContentType 'application/json' -TimeoutSec 25).Content
    if ($raw -is [byte[]]) { $raw = [Text.Encoding]::UTF8.GetString($raw) }
    if (-not $raw.TrimStart().StartsWith('{')) {
        $lines = @($raw -split '\r?\n' | Where-Object { $_.StartsWith('data: ') })
        if ($lines.Count -ne 1) { throw 'Unexpected MCP response' }
        $raw = $lines[0].Substring(6)
    }
    $reply = $raw | ConvertFrom-Json
    if ($reply.error -or $reply.result.isError) { throw 'Synthetic memory write failed' }
    if ($reply.result.structuredContent.id) { return $reply.result.structuredContent }
    $text = @($reply.result.content | Where-Object type -eq 'text')
    if ($text.Count -ne 1) { throw 'Unexpected MCP tool result' }
    return $text[0].text | ConvertFrom-Json
}

function Read-RehearsalMemory {
    param($Handle, [Guid]$Id, [string]$Content)

    $document = Invoke-RestMethod -Uri "$($Handle.Url)/api/memories/$Id" -Headers @{ Authorization = "Bearer $fixtureToken" } -TimeoutSec 15
    if ([Guid]$document.id -ne $Id -or $document.projectId -cne $project -or $document.content -cne $Content) {
        throw 'Synthetic memory readback differs'
    }
    return [int]$document.version
}

try {
    $oldBinary = (Get-FileHash -LiteralPath (Join-Path $RetainedApp 'Memory.Infrastructure.dll')).Hash
    $newBinary = (Get-FileHash -LiteralPath (Join-Path $CandidateApp 'Memory.Infrastructure.dll')).Hash
    if ($oldBinary -eq $newBinary) { throw 'Retained and candidate builds must differ' }
    $postgres = Invoke-LoopbackContainer -Image 'pgvector/pgvector:pg17' -Port 5432 -Options @('--env', "POSTGRES_PASSWORD=$fixturePassword")
    $redis = Invoke-LoopbackContainer -Image 'redis:7.4-alpine' -Port 6379 -Command @('redis-server', '--requirepass', $fixturePassword)
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(40)
    do {
        docker exec $postgres.Id pg_isready -h 127.0.0.1 -U postgres *> $null
        if ($LASTEXITCODE -eq 0) { break }
        if ([DateTimeOffset]::UtcNow -ge $deadline) { throw 'PostgreSQL readiness timed out' }
        Start-Sleep -Milliseconds 300
    } while ($true)

    $oldLedger = $null
    $newLedger = $null
    $memoryId = [Guid]::Empty
    $currentContent = ''
    $currentVersion = 0
    foreach ($spec in @(
            @{ Name = 'retained'; Directory = $RetainedApp; Count = 79; Binary = $oldBinary; Write = 'retained fixture' },
            @{ Name = 'upgrade'; Directory = $CandidateApp; Count = 81; Binary = $newBinary; Write = 'candidate fixture' },
            @{ Name = 'rollback'; Directory = $RetainedApp; Count = 81; Binary = $oldBinary; Write = 'rollback fixture' },
            @{ Name = 'upgrade-again'; Directory = $CandidateApp; Count = 81; Binary = $newBinary; Write = $null })) {
        $stage = $spec.Name
        $app = Invoke-RehearsalApp -Directory $spec.Directory
        Wait-RehearsalApp $app
        $ledger = @(Read-MigrationLedger $spec.Count)
        if ($null -eq $oldLedger) { $oldLedger = $ledger }
        elseif ($null -eq $newLedger) {
            $delta = @(Compare-Object $oldLedger $ledger)
            $expected = @('077_tenant_member_invitations.sql', '078_canonical_tag_telemetry_event_metadata.sql')
            if ($delta.Count -ne 2 -or @($delta | Where-Object { $_.SideIndicator -ne '=>' }).Count -or
                @(Compare-Object $expected @($delta | ForEach-Object { $_.InputObject.Split('|')[0] })).Count) {
                throw 'The composed upgrade did not preserve the original ledger and add exactly 077 and 078'
            }
            $newLedger = $ledger
        }
        elseif (@(Compare-Object $newLedger $ledger).Count) { throw 'The migrated ledger changed during rollback or restart' }

        if ($memoryId -ne [Guid]::Empty -and (Read-RehearsalMemory -Handle $app -Id $memoryId -Content $currentContent) -ne $currentVersion) {
            throw 'Switching builds changed the stored version'
        }
        if ($null -ne $spec.Write) {
            $write = Invoke-RehearsalMemoryWrite -Handle $app -Content $spec.Write
            if ($memoryId -eq [Guid]::Empty) { $memoryId = [Guid]$write.id }
            if ([Guid]$write.id -ne $memoryId -or (Read-RehearsalMemory -Handle $app -Id $memoryId -Content $spec.Write) -ne $currentVersion + 1) {
                throw 'The write did not advance the same synthetic memory once'
            }
            $currentVersion++
            $currentContent = $spec.Write
        }
        $phases.Add([ordered]@{ phase = $stage; ready = $true; ledgerCount = $ledger.Count; memoryVersion = $currentVersion; infrastructureSha256 = $spec.Binary })
        Close-RehearsalApp $app
        $app = $null
    }
} catch {
    $failure = $_.Exception.Message.Replace($fixtureToken, '[fixture credential]').Replace($fixturePassword, '[fixture credential]')
} finally {
    try { Close-RehearsalApp $app } catch { $cleanupSucceeded = $false }
    foreach ($id in $containers) {
        docker rm --force $id *> $null
        if ($LASTEXITCODE -ne 0) { $cleanupSucceeded = $false }
    }
    [ordered]@{ isolated = $true; stage = $stage; phases = @($phases.ToArray()); failure = $failure; cleanupSucceeded = $cleanupSucceeded } |
        ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $proofPath
}
if ($failure -or -not $cleanupSucceeded -or $phases.Count -ne 4) { throw "Rollback rehearsal incomplete at $stage" }
