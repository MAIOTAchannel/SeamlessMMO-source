#!/usr/bin/env bash
set -euo pipefail
root=/build/common-ref/interop
mkdir -p "$root"
cp /src/server-cpp/common/tests/interop/{interop.csproj,Program.cs,echo.proto} "$root/"
dotnet build "$root/interop.csproj" -o "$root/out"
peer=/build/common/common/seamless_common_interop
managed="$root/out/interop.dll"
cs_pid=
tls_pid=
cpp_pid=
trap 'for pid in "$cs_pid" "$cpp_pid" "$tls_pid"; do if [[ -n "$pid" ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" || true; fi; done' EXIT
ready() {
    for ((i=0;i<100;i++)); do
        if [[ -s "$1" ]]; then return; fi
        kill -0 "$2"
        sleep 0.1
    done
    return 1
}
run="$(mktemp -d "$root/run.XXXXXXXX")"
dotnet "$managed" serve "$run/cs.url" >"$run/cs.log" 2>&1 &
cs_pid=$!
"$peer" serve "$run/cpp.url" &
cpp_pid=$!
ready "$run/cs.url" "$cs_pid"
ready "$run/cpp.url" "$cpp_pid"
"$peer" call "$(cat "$run/cs.url")"
dotnet "$managed" call "$(cat "$run/cpp.url")"
dotnet "$managed" metrics
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=localhost \
    -addext subjectAltName=IP:127.0.0.1 -keyout "$run/key.pem" -out "$run/cert.pem" \
    >"$run/openssl.log" 2>&1
COMMON_TEST_CERT="$run/cert.pem" COMMON_TEST_KEY="$run/key.pem" "$peer" serve "$run/tls.url" &
tls_pid=$!
ready "$run/tls.url" "$tls_pid"
if "$peer" call "$(cat "$run/tls.url")" >"$run/untrusted.log" 2>&1; then
    echo "Untrusted certificate was accepted" >&2
    exit 1
fi
SSL_CERT_FILE="$run/cert.pem" "$peer" call "$(cat "$run/tls.url")"
echo "C++ HTTPS: trusted peer accepted and untrusted peer rejected"

