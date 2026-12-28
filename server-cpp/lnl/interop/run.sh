#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=/build/lnl-port-interop
if [[ ${LNL_INTEROP_PREBUILT:-0} != 1 ]]; then
    dotnet build "$here/Interop.csproj" -p:LnlSource=/src/third_party/Seamless.LiteNetLib.Bounded/LiteNetLib/LiteNetLib.csproj --artifacts-path "$out" -p:GeneratePackageOnBuild=false -p:SimulateNetwork=true -p:IsTrimmable=false -p:EnableTrimAnalyzer=false
fi
cs=(dotnet "$out/bin/Interop/debug/Interop.dll")
cpp=("${1:-/build/lnl-port/stage}/lnl/lnl_interop")
if [[ "${1:-}" == /build/lnl-port-tsan* ]]; then cpp=(bash "$here/../tests/tsan_start.sh" "${cpp[@]}"); fi
port=29513
for direction in cs-server cpp-server; do
    for mode in ${LNL_CASES:-reject timeout stop reconnect simultaneous migration limit fixed-mtu state wrap loss}; do
        server=("${cs[@]}"); client=("${cpp[@]}")
        if [[ $direction == cpp-server ]]; then server=("${cpp[@]}"); client=("${cs[@]}"); fi
        "${server[@]}" server "$port" "$mode" &
        pid=$!
        trap 'kill "$pid" 2>/dev/null || true' EXIT
        relay=''
        if [[ $mode == migration ]]; then "${cs[@]}" relay "$port" & relay=$!; fi
        if [[ ( $mode == loss || $mode == wrap ) && -n ${LNL_IMPAIRMENT_SEED:-} ]]; then perl "$here/impaired_relay.pl" "$port" "$LNL_IMPAIRMENT_SEED" "$mode" & relay=$!; fi
        trap 'kill "$pid" ${relay:+"$relay"} 2>/dev/null || true' EXIT
        sleep 1
        "${client[@]}" client "$port" "$mode"
        wait "$pid"
        if [[ -n $relay ]]; then
            kill "$relay"
            if [[ $mode == migration ]]; then wait "$relay" || true; else wait "$relay"; fi
        fi
        trap - EXIT
        ((port+=1))
    done
done
