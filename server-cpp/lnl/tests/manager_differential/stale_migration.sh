#!/usr/bin/env bash
set -euo pipefail
dir=$(cd "$(dirname "$0")" && pwd)
out=/build/lnl-port-interop
dotnet build "$dir/ManagerReference.csproj" --artifacts-path "$out" -p:LnlSource=/src/third_party/Seamless.LiteNetLib.Bounded/LiteNetLib/LiteNetLib.csproj -p:SimulateNetwork=true -p:GeneratePackageOnBuild=false -p:IsTrimmable=false -p:EnableTrimAnalyzer=false
tmp=$(mktemp -d "${1%/*}/route-check-XXXXXX")
trace='ippmo?p?xpvpubu'
dotnet "$out/bin/ManagerReference/debug/ManagerReference.dll" <<<"$trace" >"$tmp/cs"
"$1" <<<"$trace" >"$tmp/cpp"
perl "$dir/check_stale_migration.pl" "$tmp/cs" "$tmp/cpp"
printf '%s\n' oxpihvp ippihvp >"$tmp/equal-input"
dotnet "$out/bin/ManagerReference/debug/ManagerReference.dll" <"$tmp/equal-input" >"$tmp/equal-cs"
"$1" <"$tmp/equal-input" >"$tmp/equal-cpp"
perl "$dir/check_equal_time.pl" "$tmp/equal-cs" "$tmp/equal-cpp"
trace='ippmy?p?p'
dotnet "$out/bin/ManagerReference/debug/ManagerReference.dll" <<<"$trace" >"$tmp/occupied-cs"
"$1" <<<"$trace" >"$tmp/occupied-cpp"
perl "$dir/check_occupied_destination.pl" cs "$tmp/occupied-cs"
perl "$dir/check_occupied_destination.pl" cpp "$tmp/occupied-cpp"
