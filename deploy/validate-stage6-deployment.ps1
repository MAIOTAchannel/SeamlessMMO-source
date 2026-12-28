# Stage 6 deployment configuration validation. This script never applies resources or starts containers.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$composeDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'docker'))
$composeFile = [IO.Path]::GetFullPath((Join-Path $composeDirectory 'docker-compose.yml'))
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
$temp = [IO.Path]::GetFullPath((Join-Path $tempRoot ('seamless-stage6-config-' + [Guid]::NewGuid().ToString('N'))))
$progressTls = Join-Path $temp 'progress-tls'
$progressCa = Join-Path $temp 'progress-ca.crt'

function Require-Match([string] $text, [string] $pattern, [string] $description) {
    if ($text -notmatch $pattern) { throw "Stage6 deployment validation failed: $description" }
}
function Reject-Match([string] $text, [string] $pattern, [string] $description) {
    if ($text -match $pattern) { throw "Stage6 deployment validation failed: $description" }
}
function Document([string] $render, [string] $kind, [string] $name) {
    $docs = $render -split '(?m)^---\s*$'
    $result = @($docs | Where-Object { $_ -match ("(?m)^kind:\s*" + [regex]::Escape($kind) + "\s*$") -and $_ -match ("(?m)^  name:\s*" + [regex]::Escape($name) + "\s*$") })
    if ($result.Count -ne 1) { throw "Stage6 deployment validation failed: expected one $kind/$name document." }
    return [string]$result[0]
}
function Named-YamlItems([string] $document, [string] $listName, [string] $description) {
    $lines = @($document -split '\r?\n' | ForEach-Object { $_.TrimEnd("`r") })
    $listMatches = @()
    for ($index = 0; $index -lt $lines.Count; $index++) {
        if ($lines[$index] -match ('^(?<indent>[ \t]*)(?:-[ \t]+)?' + [regex]::Escape($listName) + ':[ \t]*$')) {
            $listMatches += [pscustomobject]@{ Index = $index; Indent = $Matches.indent.Length }
        }
    }
    if ($listMatches.Count -ne 1) { throw "Stage6 deployment validation failed: expected one $description $listName list." }

    $list = $listMatches[0]
    $firstItem = $null
    for ($index = $list.Index + 1; $index -lt $lines.Count; $index++) {
        if ($lines[$index] -match '^[ \t]*$') { continue }
        $indent = $lines[$index].Length - $lines[$index].TrimStart().Length
        if ($indent -lt $list.Indent) { break }
        if ($lines[$index] -match '^[ \t]*-[ \t]+') { $firstItem = $index; break }
        throw "Stage6 deployment validation failed: malformed $description $listName list."
    }
    if ($null -eq $firstItem) { throw "Stage6 deployment validation failed: $description $listName has no named item." }
    $itemIndent = $lines[$firstItem].Length - $lines[$firstItem].TrimStart().Length
    $items = @{}
    for ($index = $firstItem; $index -lt $lines.Count;) {
        if ($lines[$index] -notmatch ('^[ \t]{' + $itemIndent + '}-[ \t]+')) {
            throw "Stage6 deployment validation failed: malformed $description $listName item."
        }
        $end = $index + 1
        while ($end -lt $lines.Count) {
            if ($lines[$end] -match '^[ \t]*$') { $end++; continue }
            $indent = $lines[$end].Length - $lines[$end].TrimStart().Length
            if ($indent -lt $list.Indent -or $indent -eq $itemIndent) { break }
            $end++
        }
        $item = ($lines[$index..($end - 1)] -join "`n")
        $nameMatches = @([regex]::Matches($item, '(?m)^[ \t]{' + $itemIndent + '}-[ \t]+name:[ \t]*(?<name>[^ \t#]+)[ \t]*$|^[ \t]{' + ($itemIndent + 2) + '}name:[ \t]*(?<name>[^ \t#]+)[ \t]*$'))
        if ($nameMatches.Count -ne 1) { throw "Stage6 deployment validation failed: malformed $description $listName item name." }
        $name = $nameMatches[0].Groups['name'].Value.Trim()
        if ($items.ContainsKey($name)) { throw "Stage6 deployment validation failed: duplicate $description $listName item $name." }
        $items.Add($name, $item)
        if ($end -ge $lines.Count -or (($lines[$end].Length - $lines[$end].TrimStart().Length) -lt $list.Indent) -or $lines[$end] -notmatch '^[ \t]*-[ \t]+') { break }
        $index = $end
    }
    return $items
}
function Yaml-Field([string] $item, [string] $field, [string] $description) {
    $matches = @([regex]::Matches($item, '(?m)^[ \t]*(?:-[ \t]+)?' + [regex]::Escape($field) + ':[ \t]*(?<value>[^#\r\n]*?)[ \t]*$'))
    if ($matches.Count -ne 1) { throw "Stage6 deployment validation failed: $description must contain exactly one $field field." }
    return $matches[0].Groups['value'].Value.Trim()
}
function Yaml-NestedMapField([string] $item, [string] $mapName, [string] $field, [string] $description) {
    $lines = @($item -split '\r?\n' | ForEach-Object { $_.TrimEnd("`r") })
    $mapMatches = @()
    for ($index = 0; $index -lt $lines.Count; $index++) {
        if ($lines[$index] -match ('^(?<indent>[ \t]*)(?:-[ \t]+)?' + [regex]::Escape($mapName) + ':[ \t]*$')) { $mapMatches += [pscustomobject]@{ Index = $index; Indent = $Matches.indent.Length } }
    }
    if ($mapMatches.Count -ne 1) { throw "Stage6 deployment validation failed: $description must contain exactly one $mapName map." }
    $map = $mapMatches[0]
    $childIndent = $null
    for ($index = $map.Index + 1; $index -lt $lines.Count; $index++) {
        if ($lines[$index] -match '^[ \t]*$') { continue }
        $indent = $lines[$index].Length - $lines[$index].TrimStart().Length
        if ($indent -le $map.Indent) { break }
        $childIndent = $indent
        break
    }
    if ($null -eq $childIndent) { throw "Stage6 deployment validation failed: $description has an empty $mapName map." }
    $fieldMatches = @()
    for ($index = $map.Index + 1; $index -lt $lines.Count; $index++) {
        if ($lines[$index] -match '^[ \t]*$') { continue }
        $indent = $lines[$index].Length - $lines[$index].TrimStart().Length
        if ($indent -le $map.Indent) { break }
        if ($lines[$index] -match ('^[ \t]{' + $childIndent + '}' + [regex]::Escape($field) + ':[ \t]*(?<value>[^#\r\n]*?)[ \t]*$')) { $fieldMatches += $Matches.value.Trim() }
    }
    if ($fieldMatches.Count -ne 1) { throw "Stage6 deployment validation failed: $description must contain exactly one $mapName.$field field." }
    return [string]$fieldMatches[0]
}
function Require-YamlLiteral([hashtable] $items, [string] $name, [string] $expected, [string] $description) {
    if (-not $items.ContainsKey($name) -or $items[$name] -match '(?m)^[ \t]+valueFrom:[ \t]*$' -or (Yaml-Field $items[$name] 'value' $description) -ne $expected) { throw "Stage6 deployment validation failed: $description is incorrect." }
}
function Require-YamlSecretKeyRef([hashtable] $items, [string] $name, [string] $secretName, [string] $key, [string] $description) {
    if (-not $items.ContainsKey($name)) { throw "Stage6 deployment validation failed: $description is missing." }
    $item = [string]$items[$name]
    if ($item -match '(?m)^[ \t]+value:[ \t]*' -or (Yaml-NestedMapField $item 'secretKeyRef' 'name' $description) -ne $secretName -or (Yaml-NestedMapField $item 'secretKeyRef' 'key' $description) -ne $key) { throw "Stage6 deployment validation failed: $description is incorrect." }
}
function Require-YamlConfigMapKeyRef([hashtable] $items, [string] $name, [string] $configMapName, [string] $key, [string] $description) {
    if (-not $items.ContainsKey($name)) { throw "Stage6 deployment validation failed: $description is missing." }
    $item = [string]$items[$name]
    if ($item -match '(?m)^[ \t]+value:[ \t]*' -or (Yaml-NestedMapField $item 'configMapKeyRef' 'name' $description) -ne $configMapName -or (Yaml-NestedMapField $item 'configMapKeyRef' 'key' $description) -ne $key) { throw "Stage6 deployment validation failed: $description is incorrect." }
}
function Reject-YamlItem([hashtable] $items, [string] $name, [string] $description) {
    if ($items.ContainsKey($name)) { throw "Stage6 deployment validation failed: $description" }
}
function Assert-Rejected([scriptblock] $assertion, [string] $description) {
    try { & $assertion } catch { return }
    throw "Stage6 deployment validation failed: policy self-check accepted $description."
}
function Invoke-SyntheticCompose([string] $arguments, [hashtable] $synthetic) {
    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = 'docker'
    $psi.Arguments = $arguments
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $ambientComposeVariables = @($psi.Environment.Keys | Where-Object { $_ -like 'COMPOSE_*' })
    foreach ($ambient in $ambientComposeVariables) { [void]$psi.Environment.Remove([string]$ambient) }
    $psi.Environment['COMPOSE_DISABLE_ENV_FILE'] = '1'
    foreach ($entry in $synthetic.GetEnumerator()) { $psi.Environment[$entry.Key] = [string]$entry.Value }
    $process = $null
    try {
        $process = [Diagnostics.Process]::Start($psi)
        $stdoutTask = $process.StandardOutput.ReadToEndAsync(); $stderrTask = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(30000)) {
            try { $process.Kill($true) } catch { throw 'Stage6 deployment validation failed: docker compose configuration process could not be stopped.' }
            if (-not $process.WaitForExit(5000)) { throw 'Stage6 deployment validation failed: docker compose configuration process did not stop after timeout.' }
            throw 'Stage6 deployment validation failed: docker compose configuration timed out.'
        }
        $stdout = $stdoutTask.GetAwaiter().GetResult(); $null = $stderrTask.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw 'Stage6 deployment validation failed: docker compose rejected the synthetic configuration.' }
        return $stdout
    } catch {
        if ($_.Exception.Message -like 'Stage6 deployment validation failed:*') { throw }
        throw 'Stage6 deployment validation failed: docker compose configuration process failed.'
    } finally { if ($null -ne $process) { $process.Dispose() } }
}
function Environment-Value($service, [string] $name) {
    $property = $service.environment.PSObject.Properties[$name]
    if ($null -eq $property) { throw "Stage6 deployment validation failed: compose service is missing $name." }
    return [string]$property.Value
}
function Optional-Value($object, [string] $name) {
    $property = $object.PSObject.Properties[$name]
    if ($null -eq $property) { return @() }
    return $property.Value
}
# Progress API 7080 stays inside the compose network. The only host publish allowed is the metrics
# port 9185 on a loopback ephemeral port, which the control panel traffic monitor scrapes.
function Assert-ComposeProgressPorts($ports, $expose) {
    if (@($expose) -notcontains '7080') { throw 'Stage6 deployment validation failed: compose Progress must expose, not host-publish, 7080.' }
    foreach ($port in @($ports)) {
        if ("$($port.target)" -ne '9185' -or "$($port.host_ip)" -ne '127.0.0.1' -or ("$($port.protocol)" -notin @('', 'tcp'))) {
            throw 'Stage6 deployment validation failed: compose Progress may only publish metrics 9185 on loopback.'
        }
    }
}
function Assert-ComposeAuth($service, [string] $expectedToken) {
    if ((Environment-Value $service 'AUTH_ENVIRONMENT') -ne 'Development' -or
        (Environment-Value $service 'AUTH_TOKEN_SECRET') -ne $expectedToken -or
        $service.environment.PSObject.Properties['AUTH_TLS_TERMINATED_BY_PROXY']) {
        throw 'Stage6 deployment validation failed: compose Auth security environment is incorrect.'
    }
    $ports = @(Optional-Value $service 'ports')
    if ($ports.Count -ne 1 -or "$($ports[0].target)" -ne '7070' -or "$($ports[0].published)" -ne '7070' -or
        "$($ports[0].host_ip)" -ne '127.0.0.1' -or "$($ports[0].protocol)" -ne 'tcp') {
        throw 'Stage6 deployment validation failed: compose Auth must publish only 7070/tcp on loopback.'
    }
}
function Assert-GatewayPolicy([string] $document, [string] $expectedRedisPrefix = 'seamless-gateway') {
    $environment = Named-YamlItems $document 'env' 'Gateway'
    # direct bypasses Redis and is only for a single Gateway. No committed manifest may enable it.
    Require-YamlLiteral $environment 'GATEWAY_GHOST_TRANSPORT' 'redis' 'Gateway ghost transport'
    Require-YamlLiteral $environment 'GATEWAY_PROGRESS_HTTP_CONCURRENCY' '"16"' 'Gateway Progress concurrency'
    Require-YamlLiteral $environment 'GATEWAY_PROGRESS_POLL_HTTP_CONCURRENCY' '"8"' 'Gateway Progress poll concurrency'
    if (-not $environment.ContainsKey('GATEWAY_ID') -or
        (Yaml-NestedMapField $environment['GATEWAY_ID'] 'fieldRef' 'fieldPath' 'Gateway identity') -ne 'metadata.uid') { throw 'Stage6 deployment validation failed: GATEWAY_ID must be the Pod UID.' }
    if (-not $environment.ContainsKey('POD_NAME') -or
        (Yaml-NestedMapField $environment['POD_NAME'] 'fieldRef' 'fieldPath' 'Gateway log identity') -ne 'metadata.name') { throw 'Stage6 deployment validation failed: Gateway POD_NAME must be the Pod name.' }
    Require-YamlLiteral $environment 'GATEWAY_PROGRESS_MODE' 'remote' 'Gateway remote Progress mode'
    Require-YamlLiteral $environment 'PROGRESS_SERVICE_ADDRESS' 'https://progress:7080/' 'Gateway Progress origin'
    Require-YamlLiteral $environment 'SSL_CERT_FILE' '/run/seamless-progress-ca/ca.crt' 'Gateway Progress CA path'
    Require-YamlLiteral $environment 'GATEWAY_REALTIME_STORE' 'redis' 'Gateway realtime store mode'
    Require-YamlLiteral $environment 'GATEWAY_REDIS_PREFIX' $expectedRedisPrefix 'Gateway Redis prefix'
    Require-YamlSecretKeyRef $environment 'PROGRESS_SERVICE_SECRET' 'progress-secret' 'PROGRESS_SERVICE_SECRET' 'Gateway Progress service credential'
    Require-YamlSecretKeyRef $environment 'GATEWAY_REDIS_CONNECTION_STRING' 'gateway-realtime-secret' 'REDIS_CONNECTION_STRING' 'Gateway Redis connection'
    Require-YamlSecretKeyRef $environment 'ZONE_OUTBOX_LEASE_VALIDATOR_SECRET' 'zone-outbox-lease-secret' 'VALIDATOR_SECRET' 'Gateway validator credential'
    Require-YamlSecretKeyRef $environment 'ZONE_TRANSFER_HANDOFF_SECRET' 'zone-transfer-handoff-secret' 'ZONE_TRANSFER_HANDOFF_SECRET' 'Gateway transfer handoff credential'
    Require-YamlLiteral $environment 'SKILL_CATALOG_PATH' '/run/seamless-skill-catalog/skills.json' 'Gateway skill catalog path'
    Require-YamlConfigMapKeyRef $environment 'ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS' 'event-network-capacity' 'ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS' 'Gateway Zone placement capacity'
    Require-YamlConfigMapKeyRef $environment 'GATEWAY_MAX_REGISTERED_ZONES' 'event-network-capacity' 'GATEWAY_MAX_REGISTERED_ZONES' 'Gateway registered Zone capacity'
    foreach ($forbidden in @('PROGRESS_DB_PATH', 'PROGRESS_STORE', 'PROGRESS_POSTGRES_CONNECTION_STRING', 'ZONE_OUTBOX_LEASE_ACTIVE_SECRET', 'ZONE_OUTBOX_LEASE_RECOVERY_SECRET', 'ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL', 'ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL', 'ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS', 'SSL_CERT_DIR')) { Reject-YamlItem $environment $forbidden "Gateway unexpectedly receives $forbidden." }

    $mounts = Named-YamlItems $document 'volumeMounts' 'Gateway'
    $volumes = Named-YamlItems $document 'volumes' 'Gateway'
    if ($mounts.Count -ne 2 -or $volumes.Count -ne 2) { throw 'Stage6 deployment validation failed: Gateway mount or volume count is incorrect.' }
    if (-not $mounts.ContainsKey('progress-ca') -or -not $volumes.ContainsKey('progress-ca') -or -not $mounts.ContainsKey('skill-catalog') -or -not $volumes.ContainsKey('skill-catalog')) { throw 'Stage6 deployment validation failed: Gateway mount ownership is incorrect.' }
    if ((Yaml-Field $mounts['progress-ca'] 'mountPath' 'Gateway CA mount') -ne '/run/seamless-progress-ca') { throw 'Stage6 deployment validation failed: Gateway CA mount path is incorrect.' }
    if ((Yaml-Field $mounts['progress-ca'] 'readOnly' 'Gateway CA mount') -ne 'true') { throw 'Stage6 deployment validation failed: Gateway CA mount must be read-only.' }
    if ((Yaml-NestedMapField $volumes['progress-ca'] 'configMap' 'name' 'Gateway CA volume') -ne 'progress-ca') { throw 'Stage6 deployment validation failed: Gateway CA ConfigMap is incorrect.' }
    if ($volumes['progress-ca'] -match '(?m)^\s+(secret|persistentVolumeClaim):') { throw 'Stage6 deployment validation failed: Gateway CA volume ownership is incorrect.' }
    if ((Yaml-Field $mounts['skill-catalog'] 'mountPath' 'Gateway skill catalog mount') -ne '/run/seamless-skill-catalog' -or
        (Yaml-Field $mounts['skill-catalog'] 'readOnly' 'Gateway skill catalog mount') -ne 'true' -or
        (Yaml-NestedMapField $volumes['skill-catalog'] 'configMap' 'name' 'Gateway skill catalog volume') -ne 'skill-catalog') { throw 'Stage6 deployment validation failed: Gateway skill catalog mount is incorrect.' }
}
function Assert-ProgressPolicy([string] $document) {
    $environment = Named-YamlItems $document 'env' 'Progress'
    if ($environment.Count -ne 10) { throw 'Stage6 deployment validation failed: Progress receives an unexpected environment setting.' }
    Require-YamlLiteral $environment 'PROGRESS_DB_MAX_POOL_SIZE' '"64"' 'Progress DB max pool size'
    Require-YamlLiteral $environment 'PROGRESS_MAX_CONCURRENT_REQUESTS' '"64"' 'Progress max concurrent requests'
    # Route metrics listen on the Pod network so Prometheus can scrape port 9185.
    Require-YamlLiteral $environment 'PROGRESS_METRICS_HOST' '0.0.0.0' 'Progress metrics host'
    Require-YamlLiteral $environment 'PROGRESS_RUNTIME_MODE' 'canonical' 'Progress runtime mode'
    # 低速ストレージ配備（Pi の SD カード）での正規コマンド遅延対策（A4 2026-11-09）。
    Require-YamlLiteral $environment 'PROGRESS_QUEUE_TIMEOUT_SECONDS' '"15"' 'Progress user queue timeout'
    Require-YamlSecretKeyRef $environment 'PROGRESS_POSTGRES_CONNECTION_STRING' 'progress-secret' 'PROGRESS_POSTGRES_CONNECTION_STRING' 'Progress PostgreSQL credential'
    Require-YamlSecretKeyRef $environment 'PROGRESS_SERVICE_SECRET' 'progress-secret' 'PROGRESS_SERVICE_SECRET' 'Progress service credential'
    Require-YamlLiteral $environment 'ASPNETCORE_Kestrel__Endpoints__Https__Url' 'https://+:7080' 'Progress HTTPS endpoint'
    Require-YamlLiteral $environment 'ASPNETCORE_Kestrel__Endpoints__Https__Certificate__Path' '/run/seamless-progress-tls/tls.crt' 'Progress certificate path'
    Require-YamlLiteral $environment 'ASPNETCORE_Kestrel__Endpoints__Https__Certificate__KeyPath' '/run/seamless-progress-tls/tls.key' 'Progress certificate key path'
    $mounts = Named-YamlItems $document 'volumeMounts' 'Progress'
    $volumes = Named-YamlItems $document 'volumes' 'Progress'
    if ($mounts.Count -ne 1 -or $volumes.Count -ne 1 -or -not $mounts.ContainsKey('progress-tls') -or -not $volumes.ContainsKey('progress-tls')) { throw 'Stage6 deployment validation failed: Progress TLS mount ownership is incorrect.' }
    if ((Yaml-Field $mounts['progress-tls'] 'mountPath' 'Progress TLS mount') -ne '/run/seamless-progress-tls' -or (Yaml-Field $mounts['progress-tls'] 'readOnly' 'Progress TLS mount') -ne 'true' -or (Yaml-NestedMapField $volumes['progress-tls'] 'secret' 'secretName' 'Progress TLS volume') -ne 'progress-tls' -or $volumes['progress-tls'] -match '(?m)^\s+(configMap|persistentVolumeClaim):') { throw 'Stage6 deployment validation failed: Progress TLS volume ownership is incorrect.' }
    if ([regex]::Matches($document, '(?m)^[ \t]+tcpSocket:[ \t]*\r*\n[ \t]+port:[ \t]*7080[ \t]*\r*$').Count -ne 2 -or $document -match '(?m)^[ \t]+httpGet:') { throw 'Stage6 deployment validation failed: Progress must use TCP 7080 liveness and readiness probes.' }
}
function Assert-GatewayReplicas([string] $document, [string] $replicas, [string] $strategy) {
    Require-Match $document ('(?m)^  replicas:[ \t]*' + $replicas + '[ \t]*$') "Gateway must have $replicas replica(s)."
    Require-Match $document ('(?m)^    type:[ \t]*' + $strategy + '[ \t]*$') "Gateway strategy must be $strategy."
}
function Assert-ZoneManagerPolicy([string] $document, [string] $expectedRedisPrefix = 'seamless-gateway') {
    $environment = Named-YamlItems $document 'env' 'ZoneManager'
    if ($environment.Count -ne 8) { throw 'Stage6 deployment validation failed: ZoneManager receives an unexpected environment setting.' }
    Require-YamlLiteral $environment 'DOTNET_ThreadPool_ForceMinWorkerThreads' '"0x10"' 'ZoneManager minimum worker threads'
    Require-YamlLiteral $environment 'ZONE_REGISTRY_STORE' 'redis' 'ZoneManager registry mode'
    Require-YamlLiteral $environment 'ZONE_REGISTRY_PREFIX' $expectedRedisPrefix 'ZoneManager registry prefix'
    Require-YamlSecretKeyRef $environment 'ZONE_REGISTRY_REDIS_CONNECTION' 'gateway-realtime-secret' 'REDIS_CONNECTION_STRING' 'ZoneManager Redis connection'
    Require-YamlSecretKeyRef $environment 'ZONE_OUTBOX_LEASE_ACTIVE_SECRET' 'zone-outbox-lease-secret' 'ACTIVE_SECRET' 'ZoneManager active credential'
    Require-YamlSecretKeyRef $environment 'ZONE_OUTBOX_LEASE_RECOVERY_SECRET' 'zone-outbox-lease-secret' 'RECOVERY_SECRET' 'ZoneManager recovery credential'
    Require-YamlSecretKeyRef $environment 'ZONE_OUTBOX_LEASE_VALIDATOR_SECRET' 'zone-outbox-lease-secret' 'VALIDATOR_SECRET' 'ZoneManager validator credential'
}
function Assert-AgonesZonePolicy([string] $document) {
    $lines = @($document -split '\r?\n' | ForEach-Object { $_.TrimEnd("`r") })
    $environment = @{}
    for ($index = 0; $index -lt $lines.Count; $index++) {
        if ($lines[$index] -notmatch '^(?<indent>[ \t]*)-[ \t]+name:[ \t]*(?<name>ZONE_OUTBOX_(?:LEASE_[^ \t#]+|MAX_ACTIVE_PLACEMENTS|MAX_CURRENT_GATEWAY_PEERS)|ZONE_TRANSFER_HANDOFF_SECRET|SKILL_CATALOG_PATH)[ \t]*$') { continue }
        $name = $Matches.name.Trim()
        $indent = $Matches.indent.Length
        if ($environment.ContainsKey($name)) { throw "Stage6 deployment validation failed: duplicate Agones Zone producer environment item $name." }
        $end = $index + 1
        while ($end -lt $lines.Count -and (($lines[$end].Length - $lines[$end].TrimStart().Length) -gt $indent -or $lines[$end] -match '^[ \t]*$')) { $end++ }
        $environment.Add($name, ($lines[$index..($end - 1)] -join "`n"))
    }
    Require-YamlSecretKeyRef $environment 'ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL' 'zone-outbox-lease-secret' 'ACTIVE_SECRET' 'Agones active producer credential'
    Require-YamlSecretKeyRef $environment 'ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL' 'zone-outbox-lease-secret' 'RECOVERY_SECRET' 'Agones recovery producer credential'
    Require-YamlConfigMapKeyRef $environment 'ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS' 'event-network-capacity' 'ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS' 'Agones Zone placement capacity'
    Require-YamlConfigMapKeyRef $environment 'ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS' 'event-network-capacity' 'ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS' 'Agones Zone current Gateway peer capacity'
    Require-YamlSecretKeyRef $environment 'ZONE_TRANSFER_HANDOFF_SECRET' 'zone-transfer-handoff-secret' 'ZONE_TRANSFER_HANDOFF_SECRET' 'Agones transfer handoff credential'
    Require-YamlLiteral $environment 'SKILL_CATALOG_PATH' '/run/seamless-skill-catalog/skills.json' 'Agones skill catalog path'
    foreach ($forbidden in @('ZONE_OUTBOX_LEASE_VALIDATOR_SECRET', 'ZONE_OUTBOX_LEASE_VALIDATOR_CREDENTIAL', 'ZONE_OUTBOX_LEASE_ACTIVE_SECRET', 'ZONE_OUTBOX_LEASE_RECOVERY_SECRET')) { Reject-YamlItem $environment $forbidden "Agones Zone producer unexpectedly receives $forbidden." }
    $mounts=Named-YamlItems $document 'volumeMounts' 'Agones Zone'
    $volumes=Named-YamlItems $document 'volumes' 'Agones Zone'
    if($mounts.Count -ne 1 -or $volumes.Count -ne 1 -or -not $mounts.ContainsKey('skill-catalog') -or -not $volumes.ContainsKey('skill-catalog') -or
        (Yaml-Field $mounts['skill-catalog'] 'mountPath' 'Agones skill catalog mount') -ne '/run/seamless-skill-catalog' -or
        (Yaml-Field $mounts['skill-catalog'] 'readOnly' 'Agones skill catalog mount') -ne 'true' -or
        (Yaml-NestedMapField $volumes['skill-catalog'] 'configMap' 'name' 'Agones skill catalog volume') -ne 'skill-catalog') { throw 'Stage6 deployment validation failed: Agones skill catalog mount is incorrect.' }
}

try {
    if ([IO.Path]::GetDirectoryName($temp).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) -ne $tempRoot) { throw 'Stage6 deployment validation refused an unsafe temporary directory.' }
    New-Item -ItemType Directory -Path $temp | Out-Null
    New-Item -ItemType Directory -Path $progressTls | Out-Null
    [IO.File]::WriteAllText((Join-Path $progressTls 'tls.crt'), 'synthetic certificate')
    [IO.File]::WriteAllText((Join-Path $progressTls 'tls.key'), 'synthetic key')
    [IO.File]::WriteAllText($progressCa, 'synthetic CA')
    # All interpolation values are synthetic and supplied only to this child. Disable .env discovery and never
    # echo docker compose output, so a developer's real environment cannot enter this check or its logs.
    $synthetic = @{
        AUTH_TOKEN_SECRET = 'synthetic-auth-token-secret-value'
        GATEWAY_SERVER_SECRET = 'synthetic-gateway-server-secret-value'
        GATEWAY_CONNECTION_KEY = 'synthetic-gateway-connection-key'
        PROGRESS_SERVICE_SECRET = 'synthetic-progress-service-secret-value'
        PROGRESS_POSTGRES_CONNECTION_STRING = 'Host=synthetic;Database=progress;Username=synthetic;Password=synthetic'
        GATEWAY_REDIS_CONNECTION_STRING = 'synthetic-redis:6379,password=synthetic'
        ZONE_OUTBOX_LEASE_ACTIVE_SECRET = 'synthetic-zone-active-secret-value'
        ZONE_OUTBOX_LEASE_RECOVERY_SECRET = 'synthetic-zone-recovery-secret-value'
        ZONE_OUTBOX_LEASE_VALIDATOR_SECRET = 'synthetic-zone-validator-secret-value'
        ZONE_TRANSFER_HANDOFF_SECRET = 'AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA='
        ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS = '512'
        ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS = '4'
        GATEWAY_MAX_REGISTERED_ZONES = '2'
        PROGRESS_TLS_DIRECTORY = $progressTls
        PROGRESS_CA_FILE = $progressCa
    }
    $composePrefix = 'compose --file "' + $composeFile + '" --project-directory "' + $composeDirectory + '" --profile zoneserver config '
    $null = Invoke-SyntheticCompose ($composePrefix + '--quiet') $synthetic
    # Resolve the same synthetic compose graph into memory. No resolved configuration or secret value is emitted.
    $compose = (Invoke-SyntheticCompose ($composePrefix + '--format json') $synthetic | ConvertFrom-Json)
    $composeAuth = $compose.services.auth
    $composeGateway = $compose.services.gateway
    $composeProgress = $compose.services.progress
    $composeZoneManager = $compose.services.zonemanager
    $composeZoneServer = $compose.services.zoneserver
    if ($null -eq $composeAuth -or $null -eq $composeGateway -or $null -eq $composeProgress -or $null -eq $composeZoneManager -or $null -eq $composeZoneServer) { throw 'Stage6 deployment validation failed: compose lacks a required service.' }
    if ((Environment-Value $composeGateway 'GATEWAY_PROGRESS_MODE') -ne 'remote' -or
        (Environment-Value $composeGateway 'PROGRESS_SERVICE_ADDRESS') -ne 'https://progress:7080/' -or
        (Environment-Value $composeGateway 'SSL_CERT_FILE') -ne '/run/seamless-progress-ca/ca.crt') { throw 'Stage6 deployment validation failed: compose Gateway remote TLS routing is incorrect.' }
    if ((Environment-Value $composeGateway 'ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS') -ne '512' -or
        (Environment-Value $composeGateway 'GATEWAY_MAX_REGISTERED_ZONES') -ne '2' -or
        (Environment-Value $composeZoneServer 'ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS') -ne '512' -or
        (Environment-Value $composeZoneServer 'ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS') -ne '4') { throw 'Stage6 deployment validation failed: compose event-network capacity is inconsistent.' }
    if((Environment-Value $composeGateway 'ZONE_TRANSFER_HANDOFF_SECRET') -ne $synthetic.ZONE_TRANSFER_HANDOFF_SECRET -or
        (Environment-Value $composeZoneServer 'ZONE_TRANSFER_HANDOFF_SECRET') -ne $synthetic.ZONE_TRANSFER_HANDOFF_SECRET -or
        (Environment-Value $composeGateway 'SKILL_CATALOG_PATH') -ne '/run/seamless-skill-catalog/skills.json' -or
        (Environment-Value $composeZoneServer 'SKILL_CATALOG_PATH') -ne '/run/seamless-skill-catalog/skills.json') { throw 'Stage6 deployment validation failed: compose transfer secret or catalog path is inconsistent.' }
    if ($composeGateway.environment.PSObject.Properties['SSL_CERT_DIR']) { throw 'Stage6 deployment validation failed: compose Gateway replaces SSL_CERT_DIR.' }
    foreach ($forbidden in @('PROGRESS_DB_PATH','PROGRESS_STORE','PROGRESS_POSTGRES_CONNECTION_STRING','ZONE_OUTBOX_LEASE_ACTIVE_SECRET','ZONE_OUTBOX_LEASE_RECOVERY_SECRET','ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL','ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL','ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS')) { if ($composeGateway.environment.PSObject.Properties[$forbidden]) { throw "Stage6 deployment validation failed: compose Gateway unexpectedly receives $forbidden." } }
    if ((Environment-Value $composeProgress 'ASPNETCORE_Kestrel__Endpoints__Https__Url') -ne 'https://+:7080' -or
        (Environment-Value $composeProgress 'ASPNETCORE_Kestrel__Endpoints__Https__Certificate__Path') -ne '/run/seamless-progress-tls/tls.crt' -or
        (Environment-Value $composeProgress 'ASPNETCORE_Kestrel__Endpoints__Https__Certificate__KeyPath') -ne '/run/seamless-progress-tls/tls.key') { throw 'Stage6 deployment validation failed: compose Progress Kestrel TLS configuration is incorrect.' }
    foreach ($required in @('PROGRESS_POSTGRES_CONNECTION_STRING','PROGRESS_SERVICE_SECRET')) { $null = Environment-Value $composeProgress $required }
    foreach ($forbidden in @('GATEWAY_REDIS_CONNECTION_STRING','AUTH_TOKEN_SECRET','GATEWAY_SERVER_SECRET')) { if ($composeProgress.environment.PSObject.Properties[$forbidden]) { throw "Stage6 deployment validation failed: compose Progress unexpectedly receives $forbidden." } }
    if ((Environment-Value $composeZoneManager 'ZONE_REGISTRY_STORE') -ne 'redis' -or [string]::IsNullOrWhiteSpace((Environment-Value $composeZoneManager 'ZONE_REGISTRY_REDIS_CONNECTION'))) { throw 'Stage6 deployment validation failed: compose ZoneManager is not a Redis authority.' }
    foreach ($required in @('ZONE_OUTBOX_LEASE_ACTIVE_SECRET','ZONE_OUTBOX_LEASE_RECOVERY_SECRET','ZONE_OUTBOX_LEASE_VALIDATOR_SECRET')) { $null = Environment-Value $composeZoneManager $required }
    Assert-ComposeAuth $composeAuth $synthetic.AUTH_TOKEN_SECRET
    $extraAuthPort = $composeAuth | ConvertTo-Json -Depth 30 | ConvertFrom-Json
    $extraAuthPort.ports += [pscustomobject]@{ target = 7070; published = '7071'; host_ip = '0.0.0.0'; protocol = 'tcp' }
    Assert-Rejected { Assert-ComposeAuth $extraAuthPort $synthetic.AUTH_TOKEN_SECRET } 'an extra Auth port on every interface'
    $wrongAuthPort = $composeAuth | ConvertTo-Json -Depth 30 | ConvertFrom-Json
    $wrongAuthPort.ports[0].host_ip = '0.0.0.0'
    Assert-Rejected { Assert-ComposeAuth $wrongAuthPort $synthetic.AUTH_TOKEN_SECRET } 'Auth on every interface'
    Assert-ComposeProgressPorts (Optional-Value $composeProgress 'ports') (Optional-Value $composeProgress 'expose')
    Assert-Rejected { Assert-ComposeProgressPorts @([pscustomobject]@{ target = 7080; host_ip = '127.0.0.1'; protocol = 'tcp' }) @('7080') } 'a compose Progress publishing its API'
    Assert-Rejected { Assert-ComposeProgressPorts @([pscustomobject]@{ target = 9185; host_ip = ''; protocol = 'tcp' }) @('7080') } 'a compose Progress publishing metrics on every interface'
    Assert-Rejected { Assert-ComposeProgressPorts @() @() } 'a compose Progress without the private 7080 expose'
    if (@((Optional-Value $composeProgress 'volumes') | Where-Object { $_.target -eq '/run/seamless-progress-tls' -and $_.read_only -eq $true }).Count -ne 1 -or
        @((Optional-Value $composeGateway 'volumes') | Where-Object { $_.target -eq '/run/seamless-progress-ca/ca.crt' -and $_.read_only -eq $true }).Count -ne 1 -or
        @((Optional-Value $composeGateway 'volumes') | Where-Object { $_.target -eq '/run/seamless-skill-catalog/skills.json' -and $_.read_only -eq $true }).Count -ne 1 -or
        @((Optional-Value $composeZoneServer 'volumes') | Where-Object { $_.target -eq '/run/seamless-skill-catalog/skills.json' -and $_.read_only -eq $true }).Count -ne 1) { throw 'Stage6 deployment validation failed: compose TLS, CA, or skill catalog mount ownership is incorrect.' }

    $base = (& kubectl kustomize (Join-Path $PSScriptRoot 'k8s') --load-restrictor LoadRestrictionsNone 2>$null) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw 'Stage6 deployment validation failed: kubectl kustomize deploy/k8s failed.' }
    $multi = (& kubectl kustomize (Join-Path $PSScriptRoot 'k8s-multigateway') --load-restrictor LoadRestrictionsNone 2>$null) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw 'Stage6 deployment validation failed: kubectl kustomize deploy/k8s-multigateway failed.' }
    $cppProd = (& kubectl kustomize (Join-Path $PSScriptRoot 'k8s-cpp-prod') --load-restrictor LoadRestrictionsNone 2>$null) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw 'Stage6 deployment validation failed: kubectl kustomize deploy/k8s-cpp-prod failed.' }
    $cppMulti = (& kubectl kustomize (Join-Path $PSScriptRoot 'k8s-cpp-prod-multigateway') --load-restrictor LoadRestrictionsNone 2>$null) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw 'Stage6 deployment validation failed: kubectl kustomize deploy/k8s-cpp-prod-multigateway failed.' }

    $gateway = Document $base 'Deployment' 'gateway'
    $eventCapacity = Document $base 'ConfigMap' 'event-network-capacity'
    $skillCatalog = Document $base 'ConfigMap' 'skill-catalog'
    $progress = Document $base 'Deployment' 'progress'
    $progressService = Document $base 'Service' 'progress'
    $zoneManager = Document $base 'Deployment' 'zonemanager'
    $gatewayMulti = Document $multi 'Deployment' 'gateway'
    $zoneManagerMulti = Document $multi 'Deployment' 'zonemanager'
    $authBase = Document $base 'Deployment' 'auth'
    $authMulti = Document $multi 'Deployment' 'auth'
    $authBaseService = Document $base 'Service' 'auth'
    $authMultiService = Document $multi 'Service' 'auth'
    $authBasePvc = Document $base 'PersistentVolumeClaim' 'auth-data'
    $authMultiPvc = Document $multi 'PersistentVolumeClaim' 'auth-data'
    $policy = Document $base 'NetworkPolicy' 'progress-gateway-only'
    $agones = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'agones/fleet-zoneserver.yaml'))
    $agonesA = Document $agones 'Fleet' 'zoneserver-zone-default-a'
    $agonesB = Document $agones 'Fleet' 'zoneserver-zone-default-b'

    Assert-GatewayPolicy $gateway
    Assert-ProgressPolicy $progress
    Assert-ZoneManagerPolicy $zoneManager
    Assert-AgonesZonePolicy $agonesA
    Assert-AgonesZonePolicy $agonesB
    Require-Match $eventCapacity '(?m)^  ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS:[ \t]*"512"[ \t]*$' 'Base event-network A capacity is missing.'
    Require-Match $eventCapacity '(?m)^  ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS:[ \t]*"8"[ \t]*$' 'Base Zone current Gateway peer capacity is missing.'
    Require-Match $eventCapacity '(?m)^  GATEWAY_MAX_REGISTERED_ZONES:[ \t]*"4"[ \t]*$' 'Base event-network Z capacity is missing.'
    Require-Match $skillCatalog '(?m)^  skills.json:' 'Generated skill catalog artifact is missing.'
    Require-Match $progressService 'type: ClusterIP' 'Progress service must be ClusterIP.'
    Require-Match $progressService '(?m)^[ \t]*-[ \t]+name:[ \t]*https[ \t]*\r*$' 'Progress service must expose private TCP 7080.'
    Require-Match $progressService '(?m)^[ \t]+port:[ \t]*7080[ \t]*\r*$' 'Progress service must expose private TCP 7080.'
    Require-Match $progressService '(?m)^[ \t]+targetPort:[ \t]*7080[ \t]*\r*$' 'Progress service must expose private TCP 7080.'
    Require-Match $progressService '(?m)^[ \t]+protocol:[ \t]*TCP[ \t]*\r*$' 'Progress service must expose private TCP 7080.'
    Require-Match $policy '(?s)app: seamless-gateway.*port: 7080' 'Progress ingress is not limited to Gateway on 7080.'

    Assert-GatewayPolicy $gatewayMulti 'seamless-multi-gateway'
    Assert-ZoneManagerPolicy $zoneManagerMulti 'seamless-multi-gateway'

    $gatewayCppProd = Document $cppProd 'Deployment' 'gateway'
    $gatewayCppMulti = Document $cppMulti 'Deployment' 'gateway'
    $gatewayServiceCppMulti = Document $cppMulti 'Service' 'gateway'
    # The live manifests run one Gateway. Only the overlays that say so run two.
    Assert-GatewayReplicas $gateway '1' 'Recreate'
    Assert-GatewayReplicas $gatewayCppProd '1' 'Recreate'
    Assert-GatewayReplicas $gatewayCppMulti '2' 'RollingUpdate'
    Assert-GatewayPolicy $gatewayCppProd
    Assert-GatewayPolicy $gatewayCppMulti
    Require-Match $gatewayServiceCppMulti '(?m)^  sessionAffinity:[ \t]*ClientIP[ \t]*$' 'C++ multi-Gateway Service must keep ClientIP affinity.'
    Require-Match $gatewayServiceCppMulti '(?m)^  externalTrafficPolicy:[ \t]*Local[ \t]*$' 'C++ multi-Gateway Service must keep the client source address.'
    foreach ($render in @($base, $multi, $cppProd, $cppMulti)) {
        if ($render -match 'ZONE_GHOST_SINGLE_GATEWAY') { throw 'Stage6 deployment validation failed: ZONE_GHOST_SINGLE_GATEWAY must stay unset (0).' }
    }
    Assert-Rejected { Assert-GatewayPolicy ($gatewayCppMulti -replace '(?m)^(\s+- name: GATEWAY_GHOST_TRANSPORT\s*\n\s+value:\s*)redis\s*$', '${1}direct') } 'a direct ghost transport with several Gateways'
    Assert-Rejected { Assert-GatewayPolicy ($gateway -replace 'metadata\.uid', 'metadata.namespace') } 'a shared GATEWAY_ID'
    Assert-Rejected { Assert-GatewayReplicas $gatewayCppMulti '1' 'Recreate' } 'two replicas in a live manifest'

    Assert-Rejected { Assert-ZoneManagerPolicy ($zoneManager -replace '(?m)^(\s+value:\s*)"0x10"\s*$', '${1}"0x11"') } 'a ZoneManager with a changed minimum worker thread setting'
    Assert-Rejected { Assert-ZoneManagerPolicy ($zoneManager -replace '(?m)^(\s+value:\s*)redis\s*$', '${1}memory') } 'a ZoneManager memory registry'
    Assert-Rejected { Assert-GatewayPolicy ($gateway -replace '(?m)^(\s+key:\s*)VALIDATOR_SECRET\s*$', '${1}WRONG_VALIDATOR_SECRET') } 'a Gateway with a wrong validator key'
    Assert-Rejected { Assert-GatewayPolicy ($gateway -replace '(?m)^(\s+key:\s*)ZONE_TRANSFER_HANDOFF_SECRET\s*$', '${1}GATEWAY_SERVER_SECRET') } 'a Gateway with a reused transfer credential key'
    Assert-Rejected { Assert-GatewayPolicy ($gateway -replace '(?m)^(\s+key:\s*)GATEWAY_MAX_REGISTERED_ZONES\s*$', '${1}ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS') } 'a Gateway with a reused event-network capacity key'
    Assert-Rejected { Assert-AgonesZonePolicy ($agonesA -replace '(?m)^(\s+key:\s*)ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS\s*$', '${1}ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS') } 'an Agones Zone with a reused current Gateway peer capacity key'
    Assert-Rejected { Assert-GatewayPolicy ($gateway -replace 'GATEWAY_UDP_PORT', 'PROGRESS_POSTGRES_CONNECTION_STRING') } 'a Gateway database environment setting'
    Assert-Rejected { Assert-ProgressPolicy ($progress -replace '(?m)^(\s+secretName:\s*)progress-tls\s*$', '${1}wrong-progress-tls') } 'a Progress TLS secret with the wrong name'
    Write-Output 'Stage6 deployment configuration validation passed.'
}
finally {
    if ((Test-Path -LiteralPath $temp) -and [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($temp)).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) -eq $tempRoot) { [IO.Directory]::Delete($temp, $true) }
}
