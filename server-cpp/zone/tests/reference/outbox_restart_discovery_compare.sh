#!/usr/bin/env bash
set -euo pipefail
native=$1
discovery=$2
reference=$3
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
mkdir "$root/native"
for index in 0 4; do
    ZONE_ADMISSION_REFERENCE_OUTPUT="$root/native" "$native" --gtest_filter="*/DurableAdmissionConnection.RecheckAfterActiveFlush/$index" >/dev/null
done
for stage in active closed gather; do
    dir="$root/$stage"
    mkdir "$dir"
    prefix="$stage-"
    if [[ $stage == active ]]; then prefix=""; fi
    for suffix in lifecycle outbox; do
        matches=("$root/native/$prefix"[a-f0-9]*."$suffix")
        for file in "${matches[@]}"; do
            name=$(basename "$file")
            name=${name#"$prefix"}
            if [[ $name =~ ^[a-f0-9]{64}\.(lifecycle|outbox)$ ]]; then cp -- "$file" "$dir/$name"; fi
        done
    done
    args=(11111111111141118111111111111111 trial 1 2 58260)
    before=$(sha256sum "$dir"/*)
    dotnet "$reference" "$dir" discover "${args[@]}" > "$root/csharp"
    "$discovery" "$dir" "${args[@]}" > "$root/cpp"
    diff -u "$root/csharp" "$root/cpp"
    test "$(grep -c '^candidate 0 ' "$root/cpp")" = 1
    test "$(wc -l < "$root/cpp")" = 2
    test "$(sha256sum "$dir"/*)" = "$before"
done
echo '3 native checkpoints rediscovered by C# and C++ in fresh processes; file hashes unchanged'
