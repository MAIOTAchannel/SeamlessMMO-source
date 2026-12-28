#!/usr/bin/env bash
# Run in an isolated development container. The three Redis processes are private to this run.
set -euo pipefail
test_binary=${1:?supply the stores test executable}
dir=$(mktemp -d)
pids=()
proxy_pid=""
cleanup() {
    if [[ -n "$proxy_pid" ]]; then kill -- "-$proxy_pid" 2>/dev/null || true; wait "$proxy_pid" 2>/dev/null || true; fi
    for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
    for pid in "${pids[@]}"; do wait "$pid" 2>/dev/null || true; done
    rm -rf -- "$dir"
}
trap cleanup EXIT
server=(redis-server)
cli=(redis-cli)
if [[ -n "${GW_STORES_REDIS_ROOT:-}" ]]; then
    r=$GW_STORES_REDIS_ROOT
    loader=("$r/lib/ld-musl-x86_64.so.1" --library-path "$r/lib:$r/usr/lib")
    server=("${loader[@]}" "$r/usr/local/bin/redis-server")
    cli=("${loader[@]}" "$r/usr/local/bin/redis-cli")
fi
start() {
    local port=$1
    shift
    mkdir -p "$dir/$port"
    "${server[@]}" --bind 127.0.0.1 --port "$port" --save "" --appendonly no --dir "$dir/$port" "$@" >"$dir/$port.log" 2>&1 &
    pids+=("$!")
}
await_reply() {
    local port=$1 expected=$2 reply
    for ((i=0; i<150; ++i)); do
        reply=$("${cli[@]}" -p "$port" --raw PING 2>/dev/null || true)
        [[ "$reply" == "$expected"* ]] && return
        sleep .02
    done
    cat "$dir/$port.log" >&2
    return 1
}
start 16379
start 16380
start 16381 --rdbcompression no
for port in 16379 16380 16381; do await_reply "$port" PONG; done
"${cli[@]}" -p 16381 EVAL "local v=string.rep('x',1024); for i=1,4096 do redis.call('SET',i,v) end; return 1" 0 >/dev/null
"${cli[@]}" -p 16381 SHUTDOWN SAVE
wait "${pids[-1]}"
unset 'pids[-1]'
start 16381 --key-load-delay 4000 --loading-process-events-interval-bytes 8192
await_reply 16381 LOADING
setsid perl "$(dirname "$0")/delay_proxy.pl" 16382 127.0.0.1:16379 "$dir/slow" >"$dir/proxy.log" 2>&1 &
proxy_pid=$!
await_reply 16382 PONG
export GW_STORES_DELAY_PROXY=127.0.0.1:16382 GW_STORES_DELAY_FILE="$dir/slow"
GW_STORES_TEST_REDIS=127.0.0.1:16379 GW_STORES_DEDICATED_REDIS=127.0.0.1:16379 \
    GW_STORES_SHUTDOWN_REDIS=127.0.0.1:16380 GW_STORES_LOADING_PORT=16381 "$test_binary"
