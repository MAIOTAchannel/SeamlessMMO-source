#!/usr/bin/env bash
set -euo pipefail
native=$1
ref=$2
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
mkdir "$root/cs" "$root/cpp"
dotnet "$ref" "$root/cs" > "$root/cs/trace"
ZONE_ADMISSION_REFERENCE_OUTPUT="$root/cpp" "$native" --gtest_filter='*/DurableAdmissionConnection.RecheckAfterActiveFlush/0'
for file in "$root"/cs/*.lifecycle "$root"/cs/*.outbox "$root"/cs/trace; do
    cmp "$file" "$root/cpp/$(basename "$file")"
done
echo 'Initial Ready, durable Active, receipt, duplicate, journal and sidecar matched'

mkdir "$root/close"
dotnet "$ref" "$root/close" close > "$root/close/trace"
grep -q '^CloseReady 00000000-0000-4000-8000-000000000022 0$' "$root/close/trace"
for file in "$root"/close/*.lifecycle "$root"/close/*.outbox; do
    cmp "$file" "$root/cpp/closed-$(basename "$file")"
done
echo 'Normal CloseReady, duplicate Begin, final sequence, sealed journal and sidecar matched'
mkdir "$root/gather"
dotnet "$ref" "$root/gather" gather > "$root/gather/trace"
ZONE_ADMISSION_REFERENCE_OUTPUT="$root/cpp" "$native" --gtest_filter='*/DurableAdmissionConnection.RecheckAfterActiveFlush/4'
grep -q '^Gather grant, failed send, resend, release, duplicate receipt$' "$root/gather/trace"
for file in "$root"/gather/*.lifecycle "$root"/gather/*.outbox; do
    cmp "$file" "$root/cpp/gather-$(basename "$file")"
done
echo 'Gather grant/release retry and tombstone matched, including journal and sidecar bytes'