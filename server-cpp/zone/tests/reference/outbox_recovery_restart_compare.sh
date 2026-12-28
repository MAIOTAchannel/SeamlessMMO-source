#!/usr/bin/env bash
set -euo pipefail
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
ZONE_RECOVERY_RESTART_OUTPUT="$root" "$1" --gtest_filter=ColdRecovery.ReplaysOldestSavedBytesAndRetiresOnlyOnExactCompleted
dotnet "$2" resume-native "$root"
mkdir "$root/reverse"
dotnet "$2" write-active-combat "$root/reverse"
ZONE_RECOVERY_CSHARP_INPUT="$root/reverse" "$1" --gtest_filter=ColdRecovery.ReplaysOldestSavedBytesAndRetiresOnlyOnExactCompleted
for phase in DrainIntent Draining DrainReady LifecycleIntent LifecycleRecorded RetirementAccepted ReceiptReady; do
    ZONE_RECOVERY_CSHARP_CHECKPOINT="$root/csharp-stages/$phase" "$1" --gtest_filter=ColdRecovery.ReplaysOldestSavedBytesAndRetiresOnlyOnExactCompleted
    echo "C++ resumed C# $phase through exact Completed"
done
