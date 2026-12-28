#!/usr/bin/env bash
set -euo pipefail
# The reference .NET process aborts on cold-start connection failure.
ulimit -c 0

: "${1:?C++ executable path required}"
: "${2:?Redis connection string required}"
reference=/build/zonemanager-ref
source=backend/gateway/ZoneManagerServer
mkdir -p "$reference/src/backend/gateway/ZoneManagerServer" "$reference/src/backend/Protos" \
    "$reference/src/backend/Shared" "$reference/compare"
cp "$source"/*.cs "$source"/*.csproj "$reference/src/backend/gateway/ZoneManagerServer/"
cp -r backend/Protos/ZoneManager "$reference/src/backend/Protos/"
cp backend/Shared/PrivateRuntimeControl.cs "$reference/src/backend/Shared/"
cp server-cpp/zonemanager/tests/compare/{Compare.csproj,Program.cs} "$reference/compare/"
dotnet build "$reference/src/backend/gateway/ZoneManagerServer/ZoneManagerServer.csproj" -o "$reference/app"
dotnet build "$reference/compare/Compare.csproj" -o "$reference/driver" \
    -p:ZoneProtoDirectory="$reference/src/backend/Protos/ZoneManager"
dotnet "$reference/driver/Compare.dll" "$reference/app/ZoneManagerServer.dll" "$@"
