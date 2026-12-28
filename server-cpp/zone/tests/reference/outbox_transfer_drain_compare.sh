#!/usr/bin/env bash
set -euo pipefail
native=$1
ref=$2
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
mkdir "$root/cs" "$root/cpp"
scenario=${3:-switch}
dotnet "$ref" "$root/cs" "$scenario"
case "$scenario" in
    switch) variant=14 ;;
    switch-visit) variant=16 ;;
    *) exit 2 ;;
esac
ZONE_SWITCH_REFERENCE_OUTPUT="$root/cpp" "$native" --gtest_filter="*/DurableAdmissionConnection.RecheckAfterActiveFlush/$variant"
for file in "$root"/cs/*.outbox "$root"/cs/*.lifecycle "$root"/cs/ready.bin; do
    cmp "$file" "$root/cpp/$(basename "$file")"
done
echo 'Switch matched at LifecycleIntent: sealed journal, sidecar with exact signed handoff, signed Ready packet'
if [[ "$scenario" == switch-visit ]]; then
    if [[ $# -ge 4 ]]; then
        mkdir "$root/LifecycleIntent"
        cp "$root"/cpp/*.outbox "$root"/cpp/*.lifecycle "$root/LifecycleIntent/"
        dotnet "$4" resume-native-switch "$root"
    fi
    ZONE_RECOVERY_SWITCH_INPUT="$root/cs" "$native" --gtest_filter=ColdRecovery.ReplaysOldestSavedBytesAndRetiresOnlyOnExactCompleted
fi
