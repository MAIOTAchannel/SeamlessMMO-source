#!/usr/bin/env bash
set -euo pipefail
target=${1:-9999}
cpp_result=
cs_result=
cs=(dotnet /build/lnl-port-interop/bin/Scale/release/Scale.dll)
for role in ${LNL_SCALE_SERVERS:-cpp cs}; do
    dir=$(mktemp -d "/build/lnl-port/scale-${role}-${target}-XXXXXX")
    echo "measurements=$dir"
    cp /proc/net/snmp "$dir/udp-before"
    if [[ $role == cpp ]]; then server=(/build/lnl-port/release/lnl/lnl_scale "$dir" "$target"); else server=("${cs[@]}" server "$dir" "$target"); fi
    "${server[@]}" >"$dir/server.log" 2>&1 &
    pid=$!
    trap 'kill "$pid" 2>/dev/null || true' EXIT
    for i in {1..100}; do [[ -f $dir/ready ]] && break; sleep 0.1; done
    [[ -f $dir/ready ]]
    client_status=0
    server_status=0
    "${cs[@]}" clients "$dir" "$target" >"$dir/client.log" 2>&1 || client_status=$?
    if [[ ! -f $dir/done ]]; then touch "$dir/done"; fi
    wait "$pid" || server_status=$?
    trap - EXIT
    cp /proc/net/snmp "$dir/udp-after"
    tail -1 "$dir/server.log"
    tail -1 "$dir/client.log"
    previous=0
    for phase in before hold before-server-stop after-server-stop after; do
        current=$(awk '$1=="Udp:" && $2 ~ /^[0-9]+$/ {print $6}' "$dir/udp-$phase")
        [[ $current =~ ^[0-9]+$ ]]
        if [[ $phase != before ]]; then echo "UDP phase=$phase RcvbufErrors_delta=$((current-previous))"; fi
        previous=$current
    done
    ((client_status == 0 && server_status == 0))
    if [[ $role == cpp ]]; then cpp_result=$dir; else cs_result=$dir; fi
done
if [[ -n $cpp_result && -n $cs_result ]]; then
    bash "$(dirname "$0")/compare.sh" "$cpp_result" "$cs_result"
fi
