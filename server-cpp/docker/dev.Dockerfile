FROM ubuntu:24.04 AS physx-builder
RUN apt-get update && apt-get install -y --no-install-recommends clang-18 cmake ninja-build curl ca-certificates
WORKDIR /sdk
RUN curl -fsSL https://codeload.github.com/NVIDIA-Omniverse/PhysX/tar.gz/fc1018a3745664a1db2b95ce03fb5e91eb585f2e -o sdk.tar.gz \
 && echo "6d997a04248b8c1f53587d7a5d4f9130e9a9184287a9e8df51ef69e41392a74a  sdk.tar.gz" | sha256sum -c - \
 && test "$(tar tzf sdk.tar.gz | head -1)" = "PhysX-fc1018a3745664a1db2b95ce03fb5e91eb585f2e/" \
 && tar xzf sdk.tar.gz --strip-components=1
RUN CC=clang-18 CXX=clang++-18 cmake -S physx/compiler/public -B build -G Ninja \
 -DCMAKE_BUILD_TYPE=release -DPHYSX_ROOT_DIR=/sdk/physx -DTARGET_BUILD_PLATFORM=linux \
 -DPX_GENERATE_STATIC_LIBRARIES=ON -DPX_OUTPUT_LIB_DIR=/sdk/out -DPX_OUTPUT_BIN_DIR=/sdk/out \
 && cmake --build build --parallel 6 \
 && mkdir -p /sdk/dist/lib /sdk/dist/licenses && cp LICENSE.md /sdk/dist/licenses/PhysX-LICENSE.md && cp -r physx/include /sdk/dist/ && find out -name '*.a' -exec cp {} /sdk/dist/lib/ \;
# C++ サーバーの開発用イメージ。ビルド、単体テスト、既存 C# E2E の実行に使う。
# dotnet SDK は E2E とパケット定義の生成のために入れている。本番イメージには含めない。
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble

ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends \
        build-essential g++-14 cmake ninja-build pkg-config git ca-certificates curl \
        libboost-dev libboost-system-dev libboost-json-dev libboost-url-dev \
        libprotobuf-dev protobuf-compiler \
        libpq-dev libhiredis-dev libsqlite3-dev libssl-dev \
        libgtest-dev libgmock-dev \
        gdb ccache \
    && rm -rf /var/lib/apt/lists/*

ENV CC=gcc-14 CXX=g++-14 \
    CCACHE_DIR=/build/.ccache \
    CMAKE_C_COMPILER_LAUNCHER=ccache CMAKE_CXX_COMPILER_LAUNCHER=ccache \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

WORKDIR /src

COPY --from=physx-builder /sdk/dist /opt/physx
