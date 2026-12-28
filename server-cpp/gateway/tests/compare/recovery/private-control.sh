#!/usr/bin/env bash
# Linux executable comparison. Supply an isolated Redis address and published C# / C++ binaries.
set -eu
ref=$1
native=$2
export GATEWAY_REDIS_CONNECTION_STRING=${3:?isolated Redis address required}
out=${4:?output directory required}
mkdir -p "$out"
export GATEWAY_ENVIRONMENT=Development GATEWAY_REALTIME_STORE=redis GATEWAY_PROGRESS_MODE=remote
export GATEWAY_MAX_REGISTERED_ZONES=2 ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS=2
export PROGRESS_SERVICE_ADDRESS=http://127.0.0.1:45230
export ZONE_TRANSFER_HANDOFF_SECRET=$(head -c32 /dev/urandom | base64)
export ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=$(head -c24 /dev/urandom | base64)
export PROGRESS_SERVICE_SECRET=$(head -c24 /dev/urandom | base64)
export SEAMLESS_ADMIN_WORLD_STORE="$out/worlds"
export ITEM_CATALOG_PATH="$(dirname "$ref")/items.json" QUEST_CATALOG_PATH="$(dirname "$ref")/quests.json" SKILL_CATALOG_PATH="$(dirname "$ref")/skills.json"
for scenario in unset empty missing badname name128 name129 token31 token32 token256 token257 unicode malformed-short malformed-long; do
    unset SEAMLESS_RUNTIME_CONTROL_PIPE SEAMLESS_RUNTIME_CONTROL_TOKEN SEAMLESS_RUNTIME_CONTROL_ID
    if [[ "$scenario" != unset ]]; then
        export SEAMLESS_RUNTIME_CONTROL_PIPE=a-b.c_9 SEAMLESS_RUNTIME_CONTROL_ID=x
        export SEAMLESS_RUNTIME_CONTROL_TOKEN=$(printf '%032d' 0)
    fi
    case "$scenario" in
      empty) export SEAMLESS_RUNTIME_CONTROL_PIPE='' ;;
      missing) unset SEAMLESS_RUNTIME_CONTROL_TOKEN ;;
      badname) export SEAMLESS_RUNTIME_CONTROL_ID='bad/name' ;;
      name128) export SEAMLESS_RUNTIME_CONTROL_ID=$(printf '%0128d' 0) ;;
      name129) export SEAMLESS_RUNTIME_CONTROL_ID=$(printf '%0129d' 0) ;;
      token31) export SEAMLESS_RUNTIME_CONTROL_TOKEN=$(printf '%031d' 0) ;;
      token256) export SEAMLESS_RUNTIME_CONTROL_TOKEN=$(printf '%0256d' 0) ;;
      token257) export SEAMLESS_RUNTIME_CONTROL_TOKEN=$(printf '%0257d' 0) ;;
      unicode) export SEAMLESS_RUNTIME_CONTROL_TOKEN=$(printf 'é%.0s' {1..16}) ;;
      malformed-short) export SEAMLESS_RUNTIME_CONTROL_TOKEN="$(printf '%030d\xff' 0)" ;;
      malformed-long) export SEAMLESS_RUNTIME_CONTROL_TOKEN="$(printf '%0254d\xff' 0)" ;;
    esac
    for impl in cs cpp; do
        if [[ "$impl" == cs ]]; then cmd=(dotnet "$ref"); else cmd=("$native"); fi
        log="$out/$scenario-$impl"
        rc=0
        timeout -k 2 3 "${cmd[@]}" </dev/null >"$log.out" 2>"$log.err" || rc=$?
        grep -q '^Gateway listening on UDP' "$log.out" || { cat "$log.err"; exit 1; }
        if [[ "$scenario" == unset ]]; then
            [[ $rc == 124 || $rc == 137 ]] && ! grep -q '^\[FATAL\]' "$log.err" || exit 1
        else
            [[ $rc == 1 ]] || exit 1
        fi
    done
    if [[ "$scenario" != unset ]]; then
        case "$scenario" in name128|token32|token256|unicode|malformed-short) type=PlatformNotSupportedException;; *) type=InvalidOperationException;; esac
        printf '[FATAL] Gateway main loop terminated with unhandled exception: %s\n' "$type" >"$out/expected"
        diff -u "$out/expected" "$out/$scenario-cs.err"
        diff -u "$out/$scenario-cs.err" "$out/$scenario-cpp.err"
    fi
    if [[ "$scenario" == unset ]]; then rc=running-at-timeout; fi
    printf '%s cs=cpp rc=%s\n' "$scenario" "$rc"
done
