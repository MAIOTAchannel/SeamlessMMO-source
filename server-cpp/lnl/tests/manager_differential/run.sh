#!/usr/bin/env bash
set -euo pipefail
dir=$(cd "$(dirname "$0")" && pwd)
out=/build/lnl-port-interop
dotnet build "$dir/ManagerReference.csproj" --artifacts-path "$out" -p:LnlSource="/src/third_party/Seamless.LiteNetLib.Bounded/LiteNetLib/LiteNetLib.csproj" -p:SimulateNetwork=true -p:GeneratePackageOnBuild=false -p:IsTrimmable=false -p:EnableTrimAnalyzer=false
tmp=$(mktemp -d "${1%/*}/trace-XXXXXX")
export LNL_DIFF_EPISODES=1
# The same operation vectors are streamed into independent processes.
perl "$dir/sequences.pl" >"$tmp/traces"
printf "%s\n" "ippmIpp?" "oA" "oT" "ippmA" "oxpbUW" "oUUT" "MippB" >>"$tmp/traces"
ref=(dotnet "$out/bin/ManagerReference/debug/ManagerReference.dll")
"${ref[@]}" --storage-contract >"$tmp/storage-contract.log"
cat "$tmp/storage-contract.log"
bash "$dir/observe_allocation.sh"
"${ref[@]}" <"$tmp/traces" >"$tmp/ref"
"$1" <"$tmp/traces" >"$tmp/cpp"
if ! cmp -s "$tmp/ref" "$tmp/cpp"; then
    line=$(awk 'NR==FNR{ref[NR]=$0;next}ref[FNR]!=$0{print FNR;exit}' "$tmp/ref" "$tmp/cpp")
    trace=$(sed -n "${line}p" "$tmp/traces")
    # Delta-debug by deleting one operation at a time to a 1-minimal reproducer.
    i=0
    while ((i<${#trace})); do
        trial=${trace:0:i}${trace:i+1}
        "${ref[@]}" <<<"$trial" >"$tmp/min-ref"
        "$1" <<<"$trial" >"$tmp/min-cpp"
        if cmp -s "$tmp/min-ref" "$tmp/min-cpp"; then ((i+=1)); else trace=$trial; i=0; fi
    done
    echo "First failing sequence $line, 1-minimal trace [$trace], outputs $tmp" >&2
    exit 1
fi
echo "536 seeded sequences plus 7 boundary, route, activation, manager clock and retransmission traces, 0 mismatches"
