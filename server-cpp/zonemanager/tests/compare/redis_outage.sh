#!/usr/bin/env bash
# Run in the dev container with --docker-socket, using a disposable Redis container.
set -euo pipefail
binary=${1:?C++ executable path required}
endpoint=${2:?Redis endpoint required}
container=${3:?disposable Redis container name required}
[[ "$container" == seamless-zm-worker-*-redis ]]
blocked_workers=4

export ZONEMANAGER_GRPC_PORT=17062 ZONE_REGISTRY_STORE=redis
export ZONE_REGISTRY_REDIS_CONNECTION="$endpoint,syncTimeout=2500,connectTimeout=350"
export ZONE_REGISTRY_PREFIX="zm-outage-$$"
export ZONE_OUTBOX_LEASE_ACTIVE_SECRET=test-active-credential
export ZONE_OUTBOX_LEASE_RECOVERY_SECRET=test-recovery-credential
export ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=test-validation-credential
url=http://127.0.0.1:17062
log=/build/zonemanager/redis-outage-server.log

docker_post() {
    curl -fsS --unix-socket /var/run/docker.sock -X POST "http://docker/containers/$container/$1"
}

"$binary" >"$log" 2>&1 &
pid=$!
paused=0
cleanup() {
    if (( paused )); then docker_post unpause || true; fi
    if kill -0 "$pid" 2>/dev/null; then
        kill -TERM "$pid"
        wait "$pid"
    fi
}
trap cleanup EXIT

for (( i=0; i<50; ++i )); do
    if curl -fsS "$url/" >/dev/null 2>&1; then break; fi
    sleep .1
done
curl -fsS "$url/api/zones" >/dev/null
operations() {
    awk '$1 == "zonemanager_redis_operations_total" { print $2 }'
}
before=$(curl -fsS "$url/metrics" | operations)

docker_post pause
paused=1
requests=()
for (( i=0; i<blocked_workers; ++i )); do
    curl --max-time 4 -so /dev/null -w '%{http_code}\n' "$url/api/zones" >"/build/zonemanager/redis-outage-request-$i" &
    requests+=("$!")
done
# Allow longer than connectTimeout. Each worker must still be waiting on a Redis command.
sleep .6
for request in "${requests[@]}"; do kill -0 "$request"; done
curl --max-time .75 -fsS "$url/" | grep -F 'ZoneManagerServer gRPC is running.'
after=$(curl --max-time .75 -fsS "$url/metrics" | operations)
(( after >= before + blocked_workers ))
for request in "${requests[@]}"; do kill -0 "$request"; done
for request in "${requests[@]}"; do wait "$request"; done
for (( i=0; i<blocked_workers; ++i )); do grep -qx 500 "/build/zonemanager/redis-outage-request-$i"; done
echo "PASS / and /metrics respond with $blocked_workers Redis request workers blocked"

body='{"HolderId":"a0000000000000000000000000000001","RequestId":"b0000000000000000000000000000001","ZoneId":"expired","RuntimeGeneration":1,"UserId":"outage-test","SessionEpoch":1,"PlacementId":"abcd0000-0000-0000-0000-000000000001","Mode":"Active","TtlMilliseconds":1000}'
lease() {
    curl -fsS -H "X-Zone-Outbox-Lease-Credential: $ZONE_OUTBOX_LEASE_ACTIVE_SECRET" \
        --data-binary "$body" "$url/internal/zone-outbox-leases/acquire"
}
lease | grep -F '"Outcome":"Unavailable"'
for (( i=0; i<80; ++i )); do
    if grep -qF 'Expiry sweep failed:' "$log"; then break; fi
    sleep .1
done
curl -fsS "$url/" | grep -F 'ZoneManagerServer gRPC is running.'
grep -F 'Expiry sweep failed:' "$log"
kill -0 "$pid"

docker_post unpause
paused=0
curl -fsS "$url/api/zones" | grep -F '"serverCount":0'
lease | grep -F '"Outcome":"NotLive"'
echo "PASS Redis outage, expiry timer and reconnect"

kill -INT "$pid"
wait "$pid"
echo "PASS SIGINT exits cleanly"

"$binary" >>"$log" 2>&1 &
pid=$!
for (( i=0; i<50; ++i )); do
    if curl -fsS "$url/" >/dev/null 2>&1; then break; fi
    sleep .1
done
curl -fsS "$url/" >/dev/null
kill -TERM "$pid"
wait "$pid"
echo "PASS SIGTERM exits cleanly"
