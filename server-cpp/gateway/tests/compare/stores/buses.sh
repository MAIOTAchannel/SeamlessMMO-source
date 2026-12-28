#!/usr/bin/env bash
set -euo pipefail
cs=(dotnet /build/gw-stores-ref/bin/StoresReference/debug/GatewayServer.Tests.dll)
cpp=(/build/gw-stores/gateway/seamless_gateway_stores_compare)
ready=$(mktemp -d /build/gw-stores/reader.XXXXXX)
trap 'rm -f "$ready/ready" "$ready/cs" "$ready/cpp"; rmdir "$ready"' EXIT
for receiver in cs cpp; do
    sender=cs
    if [[ "$receiver" == cs ]]; then sender=cpp; fi
    declare -n listen="$receiver" publish="$sender"
    "${listen[@]}" "$1" "bus-$receiver" "$2" listen "$ready/ready" &
    pid=$!
    for ((attempt=0; attempt<200; ++attempt)); do
        [[ -s "$ready/ready" ]] && break
        sleep .05
    done
    if [[ ! -s "$ready/ready" ]]; then wait "$pid"; exit 1; fi
    "${publish[@]}" "$1" "bus-$receiver" "$2" publish
    wait "$pid"
    rm "$ready/ready"
done
for sender in cs cpp; do
    declare -n publisher="$sender"
    "${cs[@]}" "$1" wire "$2" wire "$ready/ready" > "$ready/$sender" &
    pid=$!
    for ((attempt=0; attempt<200; ++attempt)); do
        [[ -s "$ready/ready" ]] && break
        sleep .05
    done
    if [[ ! -s "$ready/ready" ]]; then wait "$pid"; exit 1; fi
    "${publisher[@]}" "$1" wire "$2" publish
    wait "$pid"
    rm "$ready/ready"
done
cmp "$ready/cs" "$ready/cpp"
echo "Raw Redis chat, party, and guild payloads match"
