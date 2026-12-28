# Run after building seamless_gateway_stores_compare and StoresReference.csproj.
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../../../..')).Path
$dev = Join-Path $repo 'server-cpp/tools/dev.ps1'
$cid = docker run -d --rm redis:7-alpine
if ($LASTEXITCODE) {throw 'Could not start dedicated Redis'}
try {
    & $dev dotnet /build/gw-stores-ref/bin/StoresReference/debug/GatewayServer.Tests.dll lua /src/server-cpp/gateway/include/seamless/gateway/stores_scripts.hpp
    if ($LASTEXITCODE) {throw 'Redis Lua source comparison failed'}
    $ip = docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' $cid
    $time = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    function Run-Store([string]$language,[int]$db,[string]$step) {
        $endpoint = "${ip}:6379,defaultDatabase=$db"
        if ($language -eq 'cs') {
            $result = & $dev dotnet /build/gw-stores-ref/bin/StoresReference/debug/GatewayServer.Tests.dll $endpoint interop $time $step
        } else {
            $result = & $dev /build/gw-stores/gateway/seamless_gateway_stores_compare $endpoint interop $time $step
        }
        if ($LASTEXITCODE -or $result -ne '17 1 1') {throw "$language $step failed ($LASTEXITCODE): $result"}
        Write-Host "$language $step $result"
    }
    function Redis([int]$db,[string[]]$command) {
        $line = docker exec $cid redis-cli -n $db --json @command
        if ($LASTEXITCODE) {throw "Could not inspect Redis"}
        return ,(ConvertFrom-Json -AsHashtable -NoEnumerate $line)
    }
    function Snapshot([int]$db) {
        $rows = [ordered]@{}
        foreach ($key in ((Redis $db @('KEYS','interop:*')) | Sort-Object)) {
            $type = Redis $db @('TYPE',$key)
            $value = switch ($type) {
                'hash' {Redis $db @('HGETALL',$key)}
                'string' {Redis $db @('GET',$key)}
                'zset' {
                    $members = Redis $db @('ZRANGE',$key,'0','-1','WITHSCORES')
                    if ($key -like '*:chat-rate:*') {
                        foreach ($pair in $members) {$pair[0] = $pair[0] -replace ':[0-9a-f]{32}$',':GUID'}
                    }
                    ,$members
                }
                'stream' {
                    $entries = Redis $db @('XRANGE',$key,'-','+')
                    foreach ($entry in $entries) {
                        $entry[0]='STREAM-ID'
                    }
                    ,$entries
                }
                default {throw "Unexpected Redis type $type"}
            }
            $rows[$key] = [ordered]@{type=$type;value=$value}
        }
        return ConvertTo-Json -InputObject $rows -Depth 12 -Compress
    }
    Run-Store cs 2 memory
    Run-Store cpp 2 memory
    Run-Store cs 3 faults
    Run-Store cpp 4 faults
    Run-Store cs 0 acquire
    Run-Store cpp 1 acquire
    $a=Snapshot 0
    $b=Snapshot 1
    if($a -cne $b){throw "Redis initial snapshots differ: C# $a C++ $b"}
    Write-Host 'Initial keys, types, and contents match'
    Run-Store cpp 0 continue
    Run-Store cs 1 continue
    $a=Snapshot 0
    $b=Snapshot 1
    if($a -cne $b){throw "Redis continuation snapshots differ: C++ $a C# $b"}
    Write-Host 'Cross-language continuation keys, types, and contents match'
    foreach($db in 0,1) {
        foreach($zone in 1,2) {
            $name=if($zone -eq 1){'one'}else{'two'}
            $record=ConvertTo-Json -Compress ([ordered]@{id=$name;z=$zone;g=1;n='zone';ip='127.0.0.1';p=9000;e=$time+600000})
            $null=Redis $db @('HSET','interop:{zone-registry}:zones',$name,$record)
        }
        $endpoint="${ip}:6379,defaultDatabase=$db"
        foreach($phase in 'ghost-start','ghost-finish') {
            if(($db -eq 0) -eq ($phase -eq 'ghost-start')) {
                & $dev dotnet /build/gw-stores-ref/bin/StoresReference/debug/GatewayServer.Tests.dll $endpoint interop $time $phase
            } else {
                & $dev /build/gw-stores/gateway/seamless_gateway_stores_compare $endpoint interop $time $phase
            }
            if($LASTEXITCODE){throw "Ghost interop failed ($phase)"}
        }
    }
    & $dev bash /src/server-cpp/gateway/tests/compare/stores/buses.sh "${ip}:6379" $time
    if ($LASTEXITCODE) {throw 'Pub/Sub comparison failed'}
} finally {docker stop $cid | Out-Null}
