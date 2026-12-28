#!/usr/bin/env bash
set -euo pipefail
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
ZONE_RECOVERY_REFERENCE_OUTPUT="$root" "$1" --gtest_filter='ColdRecovery.ColdOpenBindsExactProofAndReplaysHelloOnCurrentPeer'
dotnet "$2" "$root" recovery-hello
