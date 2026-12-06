#Requires -Version 7.4

function Get-GatewayCutoverTarget {
    param($Edge)
    $surface = $Edge['Surface']
    if (!$surface -or $surface -ceq 'General') {
        return @{ Surface='General'; Service='chatgpt-gateway'; Upstream='contexthub_chat_gateway'; ResourcePath='/mcp-chat'; ProbePrefix='' }
    }
    if ($surface -ceq 'Automation') {
        return @{ Surface='Automation'; Service='automation-gateway'; Upstream='contexthub_automation_gateway'; ResourcePath='/mcp-automation'; ProbePrefix='Automation|' }
    }
    throw 'Invalid protected Gateway surface.'
}

function Invoke-GatewayNginxDocker {
    param([string[]]$Arguments)
    $result = & docker @Arguments 2>$null
    if ($LASTEXITCODE -ne 0) { throw 'General Gateway Nginx command failed.' }
    return ($result -join "`n").Trim()
}

function Invoke-GatewayNginxGet {
    param($Edge, [string]$Url, [string[]]$Headers, [switch]$ResponseHeaders)
    $endpoint = $null
    if (![uri]::TryCreate($Url, [UriKind]::Absolute, [ref]$endpoint) -or
        $endpoint.Scheme -cnotin @('http', 'https') -or !$endpoint.IdnHost) {
        throw 'Gateway Nginx probe requires an absolute HTTP URL with a host.'
    }
    # Bypass the proxy for this host without a wildcard that native argv can expand on Unix.
    $options = @('exec', $Edge.ContainerId, 'curl', '--noproxy', $endpoint.IdnHost, '--silent', '--fail',
        '--max-time', '4', '--header', 'Connection: close', '--write-out', '\n%{http_code}')
    foreach ($header in $Headers) { $options += @('--header', $header) }
    if ($ResponseHeaders) { $options += @('--output', '/dev/null', '--dump-header', '-') }
    $result = Invoke-GatewayNginxDocker ($options + $Url)
    $position = $result.LastIndexOf("`n")
    if ($position -lt 0 -or $result.Substring($position + 1) -cne '200') {
        throw 'General Gateway Nginx probe did not return HTTP 200.'
    }
    return $result.Substring(0, $position)
}

function Assert-GatewayNginxSetting {
    param($Edge)
    $probePort = 0
    $backendPort = 0
    if ($Edge.ContainerId -cnotmatch '^[0-9a-f]{64}$' -or
        $Edge.IncludePath -cnotmatch '^/etc/nginx/[a-z0-9-]+[.]inc$' -or
        ![int]::TryParse([string]$Edge.ProbePort, [ref]$probePort) -or
        ![int]::TryParse([string]$Edge.BackendPort, [ref]$backendPort) -or
        $probePort -lt 1024 -or $probePort -gt 65535 -or $backendPort -lt 1 -or $backendPort -gt 65535 -or
        [string]$probePort -cne [string]$Edge.ProbePort -or [string]$backendPort -cne [string]$Edge.BackendPort -or
        $Edge.BootstrapGeneration -cnotmatch '^[0-9a-f]{32}$' -or ![IO.Path]::IsPathFullyQualified($Edge.StatePath)) {
        throw 'Invalid managed Nginx settings.'
    }
}

function Format-GatewayNginxInclude {
    param($Edge, $Route)
    Assert-GatewayNginxSetting $Edge
    $target = Get-GatewayCutoverTarget $Edge
    $address = $null
    if ($Route.Slot -cnotin @('Primary', 'Secondary') -or $Route.Generation -cnotmatch '^[0-9a-f]{32}$' -or
        ![Net.IPAddress]::TryParse([string]$Route.Address, [ref]$address) -or
        $address.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
        $address.ToString() -cne $Route.Address) {
        throw 'Invalid General Gateway route identity.'
    }
    $template = @'
# ContextHub managed route
upstream @UPSTREAM@ {
    server @ADDRESS@:@BACKEND_PORT@;
}
server {
    listen 127.0.0.1:@PROBE_PORT@ reuseport;
    server_name localhost;
    access_log off;

    location = /active {
        default_type text/plain;
        return 200 "@PREFIX@@SLOT@|@ADDRESS@|@GENERATION@|$pid";
    }

    location = /ready {
        proxy_next_upstream off;
        proxy_connect_timeout 2s;
        proxy_read_timeout 3s;
        proxy_hide_header X-ContextHub-Upstream;
        proxy_hide_header X-ContextHub-Generation;
        add_header X-ContextHub-Upstream $upstream_addr always;
        add_header X-ContextHub-Generation @GENERATION@ always;
        proxy_pass http://@UPSTREAM@/health/ready;
    }

    location / { return 404; }
}
'@
    return $template.Replace("`r", '').Replace('@ADDRESS@', $Route.Address).Replace('@BACKEND_PORT@', [string]$Edge.BackendPort).
        Replace('@PROBE_PORT@', [string]$Edge.ProbePort).Replace('@SLOT@', $Route.Slot).Replace('@GENERATION@', $Route.Generation).
        Replace('@UPSTREAM@', $target.Upstream).Replace('@PREFIX@', $target.ProbePrefix)
}

function Get-GatewayNginxRoute {
    param($Edge)
    Assert-GatewayNginxSetting $Edge
    $prefix = [regex]::Escape((Get-GatewayCutoverTarget $Edge).ProbePrefix)
    $active = Invoke-GatewayNginxGet $Edge "http://127.0.0.1:$($Edge.ProbePort)/active"
    $match = [regex]::Match($active, '^' + $prefix + '(Primary|Secondary)\|([0-9.]+)\|([0-9a-f]{32})\|([0-9]+)$')
    if (!$match.Success) { throw 'Unrecognized live General Gateway Nginx generation.' }
    return @{
        Slot = $match.Groups[1].Value
        Address = $match.Groups[2].Value
        Generation = $match.Groups[3].Value
        Worker = $match.Groups[4].Value
    }
}

function Get-GatewayNginxDiskRoute {
    param($Edge)
    $prefix = [regex]::Escape((Get-GatewayCutoverTarget $Edge).ProbePrefix)
    $include = Invoke-GatewayNginxDocker @('exec', $Edge.ContainerId, 'cat', $Edge.IncludePath)
    $match = [regex]::Match($include, 'return 200 "' + $prefix + '(Primary|Secondary)\|([0-9.]+)\|([0-9a-f]{32})\|\$pid";')
    if (!$match.Success) { throw 'Unrecognized managed General Gateway Nginx include.' }
    $disk = @{ Slot = $match.Groups[1].Value; Address = $match.Groups[2].Value; Generation = $match.Groups[3].Value }
    if ((Format-GatewayNginxInclude $Edge $disk).Trim() -cne $include) {
        throw 'Managed General Gateway Nginx include differs from its canonical representation.'
    }
    return $disk
}

function Test-GatewayNginxReady {
    param($Edge, $Route, $PreviousRoute)
    $response = Invoke-GatewayNginxGet $Edge "http://127.0.0.1:$($Edge.ProbePort)/ready" -ResponseHeaders
    $generation = [regex]::Match($response, '(?im)^X-ContextHub-Generation: ([0-9a-f]{32})\r?$').Groups[1].Value
    $upstream = [regex]::Match($response, '(?im)^X-ContextHub-Upstream: ([0-9.:]+)\r?$').Groups[1].Value
    if ($generation -ceq $Route.Generation -and $upstream -ceq "$($Route.Address):$($Edge.BackendPort)") {
        return $true
    }
    if ($null -ne $PreviousRoute -and $generation -ceq $PreviousRoute.Generation -and
        $upstream -ceq "$($PreviousRoute.Address):$($Edge.BackendPort)" -and
        [regex]::Matches($response, '(?im)^X-ContextHub-Generation:').Count -eq 1 -and
        [regex]::Matches($response, '(?im)^X-ContextHub-Upstream:').Count -eq 1) {
        return $false
    }
    throw 'Nginx did not reach the expected General Gateway slot.'
}

function Assert-GatewayNginxReady {
    param($Edge, $Route)
    [void](Test-GatewayNginxReady -Edge $Edge -Route $Route)
}

function Get-GatewayNginxOAuthIdentity {
    param($Edge, [string]$Address)
    $target = Get-GatewayCutoverTarget $Edge
    $publicResource = $null
    if (![uri]::TryCreate([string]$Edge.PublicMcpUrl, [UriKind]::Absolute, [ref]$publicResource) -or
        $publicResource.Scheme -cne 'https' -or $publicResource.AbsolutePath -cne $target.ResourcePath -or
        $publicResource.UserInfo -or $publicResource.Query -or $publicResource.Fragment) {
        throw "The expected Gateway OAuth resource must be an HTTPS $($target.ResourcePath) URL."
    }
    $issuer = $publicResource.GetLeftPart([UriPartial]::Authority)
    $endpoint = "http://${Address}:$($Edge.BackendPort)"
    $headers = @("Host: $($publicResource.Authority)", 'X-Forwarded-Proto: https')
    $resource = (Invoke-GatewayNginxGet $Edge "$endpoint/.well-known/oauth-protected-resource$($target.ResourcePath)" -Headers $headers) |
        ConvertFrom-Json -AsHashtable -ErrorAction Stop
    $oidc = (Invoke-GatewayNginxGet $Edge "$endpoint/.well-known/openid-configuration$($target.ResourcePath)" -Headers $headers) |
        ConvertFrom-Json -AsHashtable -ErrorAction Stop
    $jwks = (Invoke-GatewayNginxGet $Edge "$endpoint/.well-known/jwks.json" -Headers $headers) |
        ConvertFrom-Json -AsHashtable -ErrorAction Stop
    $servers = @($resource['authorization_servers'])
    $keys = @($jwks['keys'])
    if ($resource['resource'] -cne $publicResource.AbsoluteUri -or $servers.Count -ne 1 -or $servers[0] -cne $issuer -or
        ($target.Surface -ceq 'Automation' -and 'governance:scheduled' -cnotin @($resource['scopes_supported'])) -or
        $oidc['issuer'] -cne $issuer -or $oidc['jwks_uri'] -cne "$issuer/.well-known/jwks.json" -or
        $oidc['authorization_endpoint'] -cne "$issuer/oauth/chat/authorize" -or $oidc['token_endpoint'] -cne "$issuer/oauth/chat/token" -or
        $oidc['userinfo_endpoint'] -cne "$issuer/userinfo" -or
        'RS256' -cnotin $oidc['id_token_signing_alg_values_supported'] -or $keys.Count -ne 1) {
        throw 'General Gateway OAuth discovery does not match the protected issuer and resource.'
    }
    $key = $keys[0]
    if ($key['kty'] -cne 'RSA' -or $key['use'] -cne 'sig' -or $key['alg'] -cne 'RS256' -or
        $key['kid'] -cnotmatch '^[A-Za-z0-9._-]{1,128}$' -or
        $key['n'] -cnotmatch '^[A-Za-z0-9_-]+$' -or $key['e'] -cnotmatch '^[A-Za-z0-9_-]+$') {
        throw 'General Gateway OAuth signing key is missing or malformed.'
    }
    return "$($key['kid'])|$($key['n'])|$($key['e'])"
}

function Get-GatewayNginxWorker {
    param($Edge)
    $probe = @'
for process in /proc/[0-9]*; do
    read -r name < "$process/comm" 2>/dev/null || continue
    [ "$name" = nginx ] || continue
    title=$(tr -d '\000' < "$process/cmdline" 2>/dev/null) || continue
    case "$title" in
        'nginx: master process '*) kind=master ;;
        'nginx: worker process is shutting down'*) kind=retiring ;;
        'nginx: worker process'*) kind=worker ;;
        *) continue ;;
    esac
    start=$(awk '{print $22}' "$process/stat" 2>/dev/null) || continue
    printf '%s|%s|%s\n' "$kind" "${process##*/}" "$start"
done
'@
    $output = Invoke-GatewayNginxDocker @('exec', $Edge.ContainerId, 'sh', '-c', $probe.Replace("`r", ''))
    $lines = @($output -split '\r?\n')
    $workers = @(foreach ($line in $lines) {
        $match = [regex]::Match($line, '^(master|worker|retiring)\|([0-9]+)\|([0-9]+)$')
        if (!$match.Success) { throw 'Nginx worker inventory is ambiguous.' }
        [pscustomobject]@{
            Kind = $match.Groups[1].Value
            ProcessId = $match.Groups[2].Value
            Identity = "$($match.Groups[2].Value):$($match.Groups[3].Value)"
        }
    })
    if (@($workers | Where-Object Kind -ceq 'master').Count -ne 1 -or
        @($workers | Where-Object Kind -ceq 'worker').Count -eq 0) {
        throw 'Expected one Nginx master with running web workers.'
    }
    return $workers
}

function Get-GatewayNginxFence {
    param($Edge, $Active)
    $target = Get-GatewayCutoverTarget $Edge
    if (![IO.File]::Exists($Edge.StatePath)) {
        if ($Active.Slot -cne 'Primary' -or $Active.Generation -cne $Edge.BootstrapGeneration) {
            throw 'The durable Nginx drain fence is missing after enrollment.'
        }
        $bootstrap = @{ Container = $Edge.ContainerId; Master = $null; Draining = @{} }
        if ($target.Surface -ceq 'Automation') { $bootstrap['Surface'] = 'Automation' }
        return $bootstrap
    }
    $fence = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($Edge.StatePath)) -AsHashtable -ErrorAction Stop
    $surface = if ($fence.Contains('Surface')) { $fence['Surface'] } else { 'General' }
    if ($surface -cne $target.Surface -or
        $fence.Container -cne $Edge.ContainerId -or $fence['Master'] -cnotmatch '^[0-9]+:[0-9]+$' -or
        $fence.Draining -isnot [Collections.IDictionary]) {
        throw 'Nginx container differs from the durable drain fence.'
    }
    foreach ($entry in $fence.Draining.GetEnumerator()) {
        if ($entry.Key -cnotin @('Primary', 'Secondary') -or @($entry.Value | Where-Object { $_ -cnotmatch '^[0-9]+:[0-9]+$' }).Count) {
            throw 'Nginx drain fence has an unrecognized worker identity.'
        }
    }
    return $fence
}

function Assert-GatewayNginxGeneration {
    param($Edge, $Route, $Workers)
    $ids = @($Workers | Where-Object Kind -ceq 'worker' | ForEach-Object ProcessId)
    $probe = @'
url=$1; prefix=$2; remaining=" $3 "; attempts=$4
while [ "$attempts" -gt 0 ]; do
    observation=$(curl --noproxy '*' -sf --max-time 2 -H 'Connection: close' -w '|%{http_code}' "$url") || exit 1
    case "$observation" in
        "$prefix"*'|200') worker=${observation#"$prefix"}; worker=${worker%|200} ;;
        *) exit 1 ;;
    esac
    case "$worker" in ''|*[!0-9]*) exit 1 ;; esac
    remaining=$(printf '%s' "$remaining" | sed "s/ $worker / /")
    [ "$remaining" = ' ' ] && exit 0
    attempts=$((attempts - 1))
done
exit 1
'@
    $prefix = (Get-GatewayCutoverTarget $Edge).ProbePrefix
    [void](Invoke-GatewayNginxDocker @('exec', $Edge.ContainerId, 'sh', '-c', $probe.Replace("`r", ''), '_gateway_probe',
        "http://127.0.0.1:$($Edge.ProbePort)/active", "$prefix$($Route.Slot)|$($Route.Address)|$($Route.Generation)|",
        ($ids -join ' '), [string](32 + 8 * $ids.Count)))
    $before = @($Workers | ForEach-Object Identity | Sort-Object)
    $after = @(Get-GatewayNginxWorker $Edge | ForEach-Object Identity | Sort-Object)
    if (($before -join ',') -cne ($after -join ',')) { throw 'Nginx workers changed during the generation check.' }
}

function Assert-GatewayNginxSlotAvailable {
    param($Edge, [ValidateSet('Primary', 'Secondary')][string]$Slot, [switch]$FreshSecondary)
    $active = Get-GatewayNginxRoute $Edge
    $disk = Get-GatewayNginxDiskRoute $Edge
    if ($active.Generation -cne $disk.Generation -or $active.Slot -cne $disk.Slot -or
        $active.Address -cne $disk.Address -or $active.Slot -ceq $Slot) {
        throw 'The requested General Gateway slot is not safely inactive.'
    }
    $fence = Get-GatewayNginxFence $Edge $active
    $workers = @(Get-GatewayNginxWorker $Edge)
    $master = ($workers | Where-Object Kind -ceq 'master').Identity
    if ($fence.Master -and $fence.Master -cne $master) { throw 'Nginx master differs from the durable drain fence.' }
    # Only the host ownership check can identify an absent slot with an unused address.
    # No earlier worker could reference that slot while the original Primary is still enrolled.
    $firstStage = $FreshSecondary -and $Slot -ceq 'Secondary' -and $active.Slot -ceq 'Primary' -and
        $active.Generation -ceq $Edge.BootstrapGeneration -and !$fence.Master
    if (@($workers | Where-Object { ($_.Kind -ceq 'retiring' -and !$firstStage) -or
                $_.Identity -cin $fence.Draining[$Slot] }).Count) {
        throw 'Nginx still has workers that can reach the previous General Gateway slot.'
    }
    Assert-GatewayNginxGeneration $Edge $active $workers
}

function Invoke-GatewayNginxSwitch {
    param(
        $Edge, $Desired, $Peer,
        [ValidateRange(1, 120)][int]$WaitSeconds = 15,
        [switch]$Restore
    )
    $active = Get-GatewayNginxRoute $Edge
    $disk = Get-GatewayNginxDiskRoute $Edge
    foreach ($observed in @($active, $disk)) {
        if (!(($observed.Slot -ceq $Desired.Slot -and $observed.Address -ceq $Desired.Address) -or
            ($observed.Slot -ceq $Peer.Slot -and $observed.Address -ceq $Peer.Address))) {
            throw 'Managed Nginx route differs from the journaled Gateway slots.'
        }
    }
    $diskAgrees = $active.Slot -ceq $disk.Slot -and $active.Address -ceq $disk.Address -and $active.Generation -ceq $disk.Generation
    if (!$Restore -and ($active.Slot -cne $Peer.Slot -or !$diskAgrees)) {
        throw 'The active General Gateway route changed before switch.'
    }
    if ($active.Slot -ceq $Desired.Slot -and $diskAgrees) {
        Assert-GatewayNginxReady $Edge $active
        return
    }
    $route = @{ Slot = $Desired.Slot; Address = $Desired.Address; Generation = [guid]::NewGuid().ToString('N') }
    $next = Format-GatewayNginxInclude $Edge $route
    [void](Invoke-GatewayNginxGet $Edge "http://$($route.Address):$($Edge.BackendPort)/health/ready")
    if (!$Restore -and (Get-GatewayNginxOAuthIdentity $Edge $route.Address) -cne
        (Get-GatewayNginxOAuthIdentity $Edge $active.Address)) {
        throw 'The candidate General Gateway OAuth signing key differs from the retained slot.'
    }
    $workers = @(Get-GatewayNginxWorker $Edge)
    if (!($workers | Where-Object { $_.Kind -ceq 'worker' -and $_.ProcessId -ceq $active.Worker })) {
        throw 'The active generation was not reported by a running Nginx worker.'
    }
    $fence = Get-GatewayNginxFence $Edge $active
    $master = ($workers | Where-Object Kind -ceq 'master').Identity
    if ($fence.Master -and $fence.Master -cne $master) { throw 'Nginx master differs from the durable drain fence.' }
    $fence.Master = $master
    $identities = @($workers | Where-Object Kind -cne 'master' | ForEach-Object Identity)
    $fence.Draining[$active.Slot] = @(@($fence.Draining[$active.Slot]) + $identities | Where-Object { $_ } | Sort-Object -Unique)
    Write-TargetDeploymentState $Edge.StatePath $fence

    $surface = (Get-GatewayCutoverTarget $Edge).Surface.ToLowerInvariant()
    $name = ".contexthub-$surface-$($route.Generation).tmp"
    $local = Join-Path ([IO.Path]::GetDirectoryName($Edge.StatePath)) $name
    $remote = "/etc/nginx/$name"
    [IO.File]::WriteAllText($local, $next + "`n")
    try {
        [void](Invoke-GatewayNginxDocker @('cp', $local, "$($Edge.ContainerId):$remote"))
        $current = Get-GatewayNginxDiskRoute $Edge
        if ($current.Generation -cne $disk.Generation -or $current.Address -cne $disk.Address -or $current.Slot -cne $disk.Slot) {
            throw 'Managed Nginx include changed before replacement.'
        }
        [void](Invoke-GatewayNginxDocker @('exec', $Edge.ContainerId, 'mv', '-f', '--', $remote, $Edge.IncludePath))
    } finally {
        [IO.File]::Delete($local)
        [void](Invoke-GatewayNginxDocker @('exec', $Edge.ContainerId, 'rm', '-f', '--', $remote))
    }
    [void](Invoke-GatewayNginxDocker @('exec', $Edge.ContainerId, 'nginx', '-t'))
    [void](Invoke-GatewayNginxDocker @('exec', $Edge.ContainerId, 'nginx', '-s', 'reload'))
    $previousRoute = if ($diskAgrees) { $active }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $current = $null
        try { $current = Get-GatewayNginxRoute $Edge }
        catch {
            if ($_.Exception.Message -cne 'General Gateway Nginx command failed.') { throw }
        }
        # The separate readiness probe can still see the previous worker during reload.
        if ($null -ne $current -and $current.Slot -ceq $route.Slot -and
            $current.Generation -ceq $route.Generation -and $current.Address -ceq $route.Address -and
            (Test-GatewayNginxReady -Edge $Edge -Route $current -PreviousRoute $previousRoute)) {
            return
        }
        Start-Sleep -Milliseconds 200
    } while ($timer.Elapsed.TotalSeconds -lt $WaitSeconds)
    throw [TimeoutException]::new('Nginx did not load the requested General Gateway generation.')
}
