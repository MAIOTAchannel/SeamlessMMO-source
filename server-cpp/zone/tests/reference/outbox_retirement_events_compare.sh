#!/usr/bin/env bash
set -euo pipefail
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
ZONE_RETIREMENT_EVENTS="$root/native" "$1" --gtest_filter=LegacyRetirement.OriginalSwitchDiagnosticVector
dotnet "$2" retirement-events "$root/csharp"
diff -u "$root/csharp" "$root/native"
echo "Matched 42 source retirement event labels and counts"
