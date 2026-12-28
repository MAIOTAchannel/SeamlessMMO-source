# Build from repository root, selecting one of the five seamless-* targets.
# Zone additionally requires --build-context world-pack=<export directory>.
ARG BACKEND_TOOLCHAIN=toolchain
FROM ubuntu:24.04 AS toolchain
RUN apt-get update && apt-get install -y --no-install-recommends \
    g++-14 cmake ninja-build pkg-config ccache \
    libboost-json-dev libboost-url-dev libboost-system-dev libprotobuf-dev protobuf-compiler \
    libpq-dev libhiredis-dev libsqlite3-dev libssl-dev \
    && rm -rf /var/lib/apt/lists/*
ENV CXX=g++-14
WORKDIR /src
COPY server-cpp/ server-cpp/
COPY backend/Protos/ backend/Protos/
COPY backend/gateway/GatewayServer/items.json backend/gateway/GatewayServer/quests.json backend/gateway/GatewayServer/skills.json backend/gateway/GatewayServer/
COPY backend/gateway/ProgressServer/reward-catalog.json backend/gateway/ProgressServer/

FROM --platform=$BUILDPLATFORM ubuntu:24.04 AS arm64-cross
RUN apt-get update && apt-get install -y --no-install-recommends \
    g++-14-aarch64-linux-gnu cmake ninja-build pkg-config ccache protobuf-compiler \
    && rm -rf /var/lib/apt/lists/*
COPY --from=toolchain /usr/include/ /arm64/usr/include/
COPY --from=toolchain /usr/lib/aarch64-linux-gnu/ /arm64/usr/lib/aarch64-linux-gnu/
COPY --from=toolchain /src/ /src/
ENV CXX=aarch64-linux-gnu-g++-14 \
    BACKEND_STRIP=aarch64-linux-gnu-strip \
    PKG_CONFIG_SYSROOT_DIR=/arm64 \
    PKG_CONFIG_LIBDIR=/arm64/usr/lib/aarch64-linux-gnu/pkgconfig
RUN printf '%s\n' \
    'set(CMAKE_SYSTEM_NAME Linux)' \
    'set(CMAKE_SYSTEM_PROCESSOR aarch64)' \
    'set(CMAKE_FIND_ROOT_PATH /arm64)' \
    'set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)' \
    'set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)' \
    'set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)' \
    'set(CMAKE_FIND_ROOT_PATH_MODE_PACKAGE ONLY)' \
    'set(CMAKE_LIBRARY_ARCHITECTURE aarch64-linux-gnu)' \
    'set(CMAKE_CXX_FLAGS_INIT "-isystem /arm64/usr/include/aarch64-linux-gnu")' \
    'set(CMAKE_SKIP_RPATH ON)' \
    'set(CMAKE_EXE_LINKER_FLAGS_INIT "-Wl,-rpath-link,/arm64/usr/lib/aarch64-linux-gnu")' \
    > /tmp/arm64-toolchain.cmake
ENV CMAKE_TOOLCHAIN_FILE=/tmp/arm64-toolchain.cmake
WORKDIR /src

FROM ${BACKEND_TOOLCHAIN} AS backend-build
ARG TARGETARCH
ARG BACKEND_TOOLCHAIN
RUN test "$BACKEND_TOOLCHAIN" != arm64-cross || test "$TARGETARCH" = arm64
RUN --mount=type=cache,id=seamless-cpp-${TARGETARCH},target=/ccache,sharing=locked \
    CCACHE_DIR=/ccache cmake -S server-cpp -B /build -G Ninja -DCMAKE_BUILD_TYPE=Release \
      -DCMAKE_CXX_COMPILER_LAUNCHER=ccache -DSEAMLESS_BUILD_TESTS=OFF \
      '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;auth;zonemanager;progress;gateway' \
    && CCACHE_DIR=/ccache cmake --build /build --parallel 2 \
      --target seamless-auth seamless-zonemanager seamless-progress seamless-gateway \
    && "${BACKEND_STRIP:-strip}" /build/auth/seamless-auth /build/zonemanager/seamless-zonemanager \
             /build/progress/seamless-progress /build/seamless-gateway

FROM ubuntu:24.04 AS physx
RUN apt-get update && apt-get install -y --no-install-recommends clang-18 cmake ninja-build curl ca-certificates \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /sdk
# Same pinned SDK and static linking as server-cpp/docker/dev.Dockerfile.
RUN curl -fsSL https://codeload.github.com/NVIDIA-Omniverse/PhysX/tar.gz/fc1018a3745664a1db2b95ce03fb5e91eb585f2e -o sdk.tar.gz \
    && echo '6d997a04248b8c1f53587d7a5d4f9130e9a9184287a9e8df51ef69e41392a74a  sdk.tar.gz' | sha256sum -c - \
    && tar xzf sdk.tar.gz --strip-components=1 \
    && CC=clang-18 CXX=clang++-18 cmake -S physx/compiler/public -B build -G Ninja \
       -DCMAKE_BUILD_TYPE=release -DPHYSX_ROOT_DIR=/sdk/physx -DTARGET_BUILD_PLATFORM=linux \
       -DPX_GENERATE_STATIC_LIBRARIES=ON -DPX_OUTPUT_LIB_DIR=/sdk/out -DPX_OUTPUT_BIN_DIR=/sdk/out \
    && cmake --build build --parallel 2 \
    && mkdir -p /dist/lib /dist/licenses \
    && cp LICENSE.md /dist/licenses/PhysX-LICENSE.md && cp -r physx/include /dist/ \
    && find out -name '*.a' -exec cp {} /dist/lib/ \;

FROM toolchain AS zone-build
ARG TARGETARCH
COPY --from=physx /dist /opt/physx
# Zone's CMake currently discovers Boost.JSON inside its test-only branch.
# Import it at project scope for the production configuration too.
RUN --mount=type=cache,id=seamless-cpp-${TARGETARCH},target=/ccache,sharing=locked \
    printf 'find_package(Boost REQUIRED COMPONENTS json)\n' > /tmp/zone-boost.cmake \
    && CCACHE_DIR=/ccache cmake -S server-cpp -B /build -G Ninja -DCMAKE_BUILD_TYPE=Release \
      -DCMAKE_CXX_COMPILER_LAUNCHER=ccache -DSEAMLESS_BUILD_TESTS=OFF \
      -DCMAKE_PROJECT_SeamlessServerCpp_INCLUDE=/tmp/zone-boost.cmake \
      '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;zone' \
    && CCACHE_DIR=/ccache cmake --build /build --parallel 2 --target seamless-zone \
    && strip /build/zone/seamless-zone

FROM ubuntu:24.04 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends \
    ca-certificates libstdc++6 libssl3t64 libboost-json1.83.0 libboost-url1.83.0 libprotobuf32t64 \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app

FROM runtime AS seamless-auth
RUN apt-get update && apt-get install -y --no-install-recommends libsqlite3-0 \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir /data && chown 1000:1000 /data
COPY --from=backend-build /build/auth/seamless-auth .
USER 1000:1000
EXPOSE 7070
ENTRYPOINT ["/app/seamless-auth"]

FROM runtime AS redis-runtime
RUN apt-get update && apt-get install -y --no-install-recommends libhiredis1.1.0 \
    && rm -rf /var/lib/apt/lists/*

FROM redis-runtime AS seamless-zonemanager
COPY --from=backend-build /build/zonemanager/seamless-zonemanager .
USER 1000:1000
EXPOSE 7060
ENTRYPOINT ["/app/seamless-zonemanager"]

FROM runtime AS seamless-progress
# curl implements the local TLS readiness probe.
RUN apt-get update && apt-get install -y --no-install-recommends libpq5 curl \
    && rm -rf /var/lib/apt/lists/*
COPY --from=backend-build /build/progress/seamless-progress /build/progress/items.json /build/progress/quests.json /build/progress/skills.json /build/progress/reward-catalog.json ./
COPY --chmod=0555 deploy/docker/progress-ready /app/progress-ready
RUN test -s items.json && test -s quests.json && test -s skills.json && test -s reward-catalog.json
USER 1000:1000
EXPOSE 7080 9185
ENTRYPOINT ["/app/seamless-progress"]

FROM redis-runtime AS seamless-gateway
COPY --from=backend-build /build/seamless-gateway /build/items.json /build/quests.json /build/skills.json ./
RUN test -s items.json && test -s quests.json && test -s skills.json \
    && mkdir -p /var/lib/seamless/admin-worlds && chown 1000:1000 /var/lib/seamless/admin-worlds
ENV SEAMLESS_ADMIN_WORLD_STORE=/var/lib/seamless/admin-worlds
USER 1000:1000
EXPOSE 9050/udp 9051/udp 9184
ENTRYPOINT ["/app/seamless-gateway"]

FROM runtime AS seamless-zone
COPY --from=zone-build /build/zone/seamless-zone .
COPY --from=physx /dist/licenses /usr/share/doc/seamless-zone/
COPY backend/gateway/GatewayServer/skills.json .
RUN --mount=from=world-pack,target=/export,readonly \
    mkdir world-pack && cp /export/manifest.json /export/world.json /export/geometry.bin world-pack/ \
    && if [ -f /export/admin-catalog.json ]; then cp /export/admin-catalog.json world-pack/; fi \
    && test -s skills.json && test -s world-pack/manifest.json && test -s world-pack/world.json && test -s world-pack/geometry.bin
ENV ZONE_WORLD_PACK=/app/world-pack SKILL_CATALOG_PATH=/app/skills.json \
    XDG_CONFIG_HOME=/var/lib/seamless-zone/outbox/guardian-config
USER 1000:1000
EXPOSE 10000/udp 11000
ENTRYPOINT ["/app/seamless-zone"]
