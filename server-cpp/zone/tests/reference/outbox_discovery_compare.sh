#!/usr/bin/env bash
set -euo pipefail
native=$1
reference=$2
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
zone=11111111111141118111111111111111
count=0
compare() {
    local name=$1 lineage=$2 maximum=$3 bytes=$4 expected=$5
    local args=("$lineage" "$name" 1 "$maximum" "$bytes")
    dotnet "$reference" "$root" discover "${args[@]}" >"$root/csharp"
    "$native" "$root" "${args[@]}" >"$root/native"
    diff -u "$root/csharp" "$root/native"
    grep -q "^$expected" "$root/native"
    count=$((count+1))
}
compare zone "$zone" 4 29130 '0 0 0'
dotnet "$reference" "$root" side-create
authority=("$root"/*.lifecycle)
journal=${authority[0]%.lifecycle}.outbox
compare zone "$zone" 4 29130 'issue 6'
echo 'discovery must not replay this file' >"$journal"
compare zone "$zone" 4 29130 'candidate 0 '
compare elsewhere "$zone" 4 29130 'issue 5'
compare zone 22222222222242228222222222222222 4 29130 'issue 8'
fake="$root/$(printf 'a%.0s' {1..64}).lifecycle"
cp "${authority[0]}" "$fake"
compare zone "$zone" 4 58260 'issue 4'
compare zone "$zone" 4 29130 '1 '
rm "$fake"
ln -s "${authority[0]}" "$fake"
compare zone "$zone" 4 29130 'issue 2'
rm "$fake"
mkdir "$fake"
compare zone "$zone" 4 29130 'issue 1'
rmdir "$fake"
touch "$fake"
compare zone "$zone" 4 29130 'issue 3'
compare zone "$zone" 1 29130 '1 '
rm "$fake"
touch "$root/bad.LIFECYCLE"
compare zone "$zone" 4 29130 'issue 0'
mkdir "$journal.lock"
compare zone "$zone" 4 29130 'issue 6'
rmdir "$journal.lock"
ln -s "${authority[0]}" "$journal.lock"
compare zone "$zone" 4 29130 'issue 6'
rm "$journal.lock"
rm "$journal"
ln -s "${authority[0]}" "$journal"
compare zone "$zone" 4 29130 'issue 6'
echo "$count discovery outputs matched"
