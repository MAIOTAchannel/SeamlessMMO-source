#!/usr/bin/env bash
set -euo pipefail

binary=/build/auth/auth/seamless-auth
scratch="$(mktemp -d /build/auth/runtime.XXXXXX)"
pid=
cleanup() {
    if [[ -n "$pid" ]]; then
        kill -TERM "$pid" 2>/dev/null || true
        wait "$pid" || true
    fi
    rm -r -- "$scratch"
}
trap cleanup EXIT
cd "$scratch"

expect_configuration_error() {
    local label="$1"
    shift
    local result=0
    timeout 5 env "$@" "$binary" >config.out 2>config.err || result=$?
    [[ $result == 78 ]]
    [[ ! -s config.out ]]
    grep -q '^\[FATAL\] AuthServer' config.err
    printf 'PASS configuration rejection (exit %s): %s\n' "$result" "$label"
}

expect_configuration_error "Production defaults" AUTH_ENVIRONMENT=Production
expect_configuration_error "invalid loopback setting" AUTH_ENVIRONMENT=Development AUTH_BIND_LOOPBACK_ONLY=on
expect_configuration_error "Windows certificate-store mode" AUTH_ENVIRONMENT=Development \
    AUTH_TLS_CERT_STORE_THUMBPRINT=0123456789012345678901234567890123456789
expect_configuration_error "loopback with Kestrel endpoints" AUTH_ENVIRONMENT=Development \
    AUTH_BIND_LOOPBACK_ONLY=true Kestrel__Endpoints__External__Url=http://0.0.0.0:9999

openssl req -x509 -newkey rsa:2048 -nodes -keyout server.key -out server.crt -days 1 \
    -subj /CN=localhost -addext subjectAltName=DNS:localhost >openssl.log 2>&1
openssl pkcs12 -export -out server.pfx -inkey server.key -in server.crt -passout pass:test-fixture
expect_configuration_error "invalid PKCS#12 password" AUTH_ENVIRONMENT=Development \
    AUTH_TLS_CERT_PATH=server.pfx AUTH_TLS_CERT_PASSWORD=wrong

probe_tls() {
    local format="$1" signal="$2"
    shift 2
    local port=37070
    env AUTH_ENVIRONMENT=Development AUTH_REQUIRE_HTTPS=true AUTH_BIND_LOOPBACK_ONLY=true \
        AUTH_PORT="$port" AUTH_DB_PATH=auth.db "$@" "$binary" >server.out 2>server.err &
    pid=$!
    for ((attempt=0; attempt<100; ++attempt)); do
        kill -0 "$pid"
        grep -q '^Now listening on:' server.out && break
        sleep 0.05
    done
    grep -Fx "Now listening on: https://127.0.0.1:$port" server.out
    local result
    result="$(curl --noproxy '*' --silent --show-error --fail --max-time 5 --cacert server.crt \
        --resolve "localhost:$port:127.0.0.1" "https://localhost:$port/readyz")"
    [[ "$result" == '"ready"' ]]
    if curl --noproxy '*' --silent --fail --max-time 5 --cacert server.crt \
        "https://127.0.0.1:$port/readyz" > /dev/null; then
        echo "TLS hostname validation should have failed"
        return 1
    fi
    kill "-$signal" "$pid"
    timeout 5 tail --pid="$pid" -f /dev/null
    wait "$pid"
    pid=
    printf 'PASS %s TLS, hostname validation, %s shutdown (exit 0)\n' "$format" "$signal"
}

probe_tls PEM INT AUTH_TLS_CERT_PATH=server.crt AUTH_TLS_KEY_PATH=server.key
probe_tls PKCS12 TERM AUTH_TLS_CERT_PATH=server.pfx AUTH_TLS_CERT_PASSWORD=test-fixture
