find_package(Protobuf REQUIRED)
find_package(SQLite3 REQUIRED)
set(auth_proto "${CMAKE_CURRENT_SOURCE_DIR}/../../backend/Protos/Auth/auth.proto")
add_library(seamless_auth_proto STATIC "${auth_proto}")
protobuf_generate(TARGET seamless_auth_proto APPEND_PATH)
target_include_directories(seamless_auth_proto PUBLIC "${CMAKE_CURRENT_BINARY_DIR}")
target_link_libraries(seamless_auth_proto PUBLIC protobuf::libprotobuf)

add_library(seamless_auth src/options.cpp src/user_store.cpp src/cli.cpp src/service.cpp)
target_include_directories(seamless_auth PUBLIC include)
target_link_libraries(seamless_auth PUBLIC seamless_common SQLite::SQLite3
    PRIVATE seamless_auth_proto seamless_warnings)

add_executable(seamless-auth src/main.cpp)
target_link_libraries(seamless-auth PRIVATE seamless_auth seamless_warnings)

if(SEAMLESS_BUILD_TESTS)
    add_executable(seamless_auth_tests tests/auth_test.cpp)
    target_link_libraries(seamless_auth_tests PRIVATE seamless_auth seamless_auth_proto GTest::gtest_main seamless_warnings)
    gtest_discover_tests(seamless_auth_tests)
endif()
