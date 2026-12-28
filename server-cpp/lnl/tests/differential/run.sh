#!/usr/bin/env bash
set -euo pipefail
dir=$(cd "$(dirname "$0")" && pwd)
out=/build/lnl-port-interop
dotnet build "$dir/Reference.csproj" --artifacts-path "$out" -p:LnlSource="/src/third_party/Seamless.LiteNetLib.Bounded/LiteNetLib/LiteNetLib.csproj" -p:GeneratePackageOnBuild=false -p:IsTrimmable=false -p:EnableTrimAnalyzer=false
tmp=$(mktemp -d "${1%/*}/trace-XXXXXX")
# The same operation vectors are streamed into independent processes.
perl -e 'my $s=31511; for(1..512){my $v=""; for(1..64){$s=(1664525*$s+1013904223)&0xffffffff;$v.=chr(97+($s>>29))}print "$v\n"}' >"$tmp/traces"
ref=(dotnet "$out/bin/Reference/debug/Reference.dll")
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
echo "512 deterministic sequences, 32768 step snapshots, 0 mismatches"
