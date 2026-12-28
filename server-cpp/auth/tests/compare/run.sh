#!/usr/bin/env bash
set -euo pipefail
ulimit -c 0
cd /src
dotnet build backend/gateway/AuthServer/AuthServer.csproj --artifacts-path /build/auth-ref -c Release
dotnet build server-cpp/auth/tests/compare/AuthCompare.csproj --artifacts-path /build/auth-ref -c Release
dotnet /build/auth-ref/bin/AuthCompare/release/AuthCompare.dll \
    /build/auth-ref/bin/AuthServer/release/AuthServer.dll /build/auth/auth/seamless-auth
