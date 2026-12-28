#!/usr/bin/env bash
set -euo pipefail
native=$1
ref=$2
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
mkdir "$root/cs" "$root/cpp"
dotnet "$ref" "$root/cs" retire
ZONE_RETIREMENT_REFERENCE_OUTPUT="$root/cpp" "$native" --gtest_filter='*/DurableAdmissionConnection.RecheckAfterActiveFlush/13'
for lang in cs cpp; do
    dotnet "$ref" "$root/$lang" retire-proof > "$root/$lang.proof"
done
cmp "$root"/cs/*.outbox "$root"/cpp/*.outbox
cmp "$root/cs.proof" "$root/cpp.proof"
echo 'Normal retirement matched: sealed journal bytes, ReceiptReady and Confirmed checkpoint bodies, receipt replay and final AppliedReceipt'
