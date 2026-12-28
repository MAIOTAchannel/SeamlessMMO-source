#!/usr/bin/env bash
# WSL2 with mmap_rnd_bits=32 can place the loader in GCC TSan's reserved
# shadow range. Retry only the runtime's explicit pre-main mapping failure.
set -u
if [[ ${LNL_TSAN_FIXED_LAYOUT:-0} == 1 ]]; then
    setarch "$(uname -m)" -R "$@"
    status=$?
    echo "TSan pre-main restarts=0 exit=$status (fixed layout)" >&2
    exit "$status"
fi
log=$(mktemp /build/lnl-port-tsan/startup-XXXXXX)
trap 'rm -f "$log"' EXIT
for ((attempt=1; attempt<=100; attempt++)); do
    "$@" >"$log" 2>&1
    status=$?
    if [[ $status == 66 && $(wc -l <"$log") == 1 ]] &&
       grep -Eq '^FATAL: ThreadSanitizer: unexpected memory mapping 0x[[:xdigit:]]+-0x[[:xdigit:]]+$' "$log"; then
        echo "TSan pre-main mapping failure attempt=$attempt" >&2
        continue
    fi
    cat "$log"
    echo "TSan pre-main restarts=$((attempt-1)) exit=$status" >&2
    exit "$status"
done
cat "$log" >&2
echo "TSan pre-main restarts=99 exit=66" >&2
exit 66
