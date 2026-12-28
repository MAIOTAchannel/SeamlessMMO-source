cmake_minimum_required(VERSION 3.28)
project(SeamlessServerCpp LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

if(NOT CMAKE_BUILD_TYPE)
    set(CMAKE_BUILD_TYPE RelWithDebInfo)
endif()

option(SEAMLESS_BUILD_TESTS "単体テストをビルドする" ON)
option(SEAMLESS_SANITIZE "ASan と UBSan を有効にする" OFF)

add_library(seamless_warnings INTERFACE)
if(MSVC)
    target_compile_options(seamless_warnings INTERFACE /W4 /permissive- /utf-8)
else()
    target_compile_options(seamless_warnings INTERFACE -Wall -Wextra -Wpedantic -Wconversion -Wshadow)
endif()
if(SEAMLESS_SANITIZE AND NOT MSVC)
    add_compile_options(-fsanitize=address,undefined -fno-omit-frame-pointer)
    add_link_options(-fsanitize=address,undefined)
endif()

if(SEAMLESS_BUILD_TESTS)
    enable_testing()
    find_package(GTest REQUIRED)
    include(GoogleTest)
endif()

# 各モジュールは自分のディレクトリに CMakeLists.txt を置く。
# 存在するものだけを取り込むので、未着手のモジュールがあってもビルドできる。
# 並びは依存順（上が下に依存されうる）。
set(SEAMLESS_MODULES
    common        # 設定、ログ、暗号、HTTP、gRPC-Web、メトリクス、停止シグナル
    lnl           # LiteNetLib 2.1.4（bounded フォーク）と通信形式互換の UDP 層
    netpacket     # NetDataWriter/Reader、パケットのハッシュ振り分け、生成済みパケット定義
    gameshared
    auth          # AuthServer
    zonemanager   # ZoneManagerServer
    progress      # ProgressServer
    gateway       # GatewayServer
    zone          # ZoneServer
)
# 一部だけを構成したいとき（他のモジュールが作業途中で構成できないときなど）は、
# -DSEAMLESS_ONLY_MODULES="common;auth" のように、依存先を含めて依存順に指定する。
set(SEAMLESS_ONLY_MODULES "" CACHE STRING "構成するモジュールを限定する（空なら全部）")
if(SEAMLESS_ONLY_MODULES)
    set(SEAMLESS_MODULES ${SEAMLESS_ONLY_MODULES})
endif()
foreach(module IN LISTS SEAMLESS_MODULES)
    if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/${module}/CMakeLists.txt")
        add_subdirectory(${module})
    endif()
endforeach()
