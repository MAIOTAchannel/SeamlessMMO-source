param(
    [string]$Build='/build/zone-persist',
    [string]$CsManager='/build/zonemanager-ref/app/ZoneManagerServer.dll',
    [string]$CppManager='/build/zonemanager/isolated/zonemanager/seamless-zonemanager'
)
$ErrorActionPreference='Stop'
# Dedicated test instance, no host-port publishing and no production volumes.
$id=docker run --rm -d redis:7-alpine redis-server --save '""' --appendonly no
if ($LASTEXITCODE -ne 0) { throw 'Could not start disposable Redis.' }
try {
    $ip=docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' $id
    if ($LASTEXITCODE -ne 0 -or !$ip) { throw 'Missing test Redis address.' }
    ./server-cpp/tools/dev.ps1 env PYTHONHOME=/usr /build/zone-persist/isolated/python3 server-cpp/zone/tests/lease_client_compare.py $ip $CsManager $CppManager "$Build/zone/lease_client_peer" /build/zone-persist-ref/bin/PersistenceReference/debug/PersistenceReference.dll "$Build/zone/outbox_journal_peer"
    if ($LASTEXITCODE -ne 0) { throw 'Lease comparison failed.' }
} finally {
    docker stop $id | Out-Null
}
