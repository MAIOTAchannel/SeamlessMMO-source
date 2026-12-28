add_library(seamless_gameshared src/zone_geometry.cpp src/bounded_event_channel_policy.cpp src/lifecycle_recovery.cpp src/lifecycle_authority.cpp src/catalogs.cpp src/catalog_json.cpp src/starter_town.cpp src/contracts.cpp src/canonical.cpp src/zone_progress_event.cpp src/zone_transfer.cpp src/gateway_control_validation.cpp)
target_sources(seamless_gameshared PRIVATE src/dotnet_text.cpp)
target_include_directories(seamless_gameshared PUBLIC include)
target_link_libraries(seamless_gameshared PUBLIC seamless_netpacket PRIVATE seamless_common seamless_warnings)
if(MSVC)
    target_compile_options(seamless_gameshared PRIVATE /fp:strict)
else()
    target_compile_options(seamless_gameshared PRIVATE -fno-fast-math -ffp-contract=off)
endif()

if(SEAMLESS_BUILD_TESTS)
    find_package(Boost REQUIRED COMPONENTS json)
    add_executable(seamless-gameshared-test tests/reference_test.cpp tests/dotnet_text_test.cpp ../progress/src/normal_command.cpp)
    target_include_directories(seamless-gameshared-test PRIVATE ../progress/include)
    target_link_libraries(seamless-gameshared-test PRIVATE
        seamless_gameshared seamless_common seamless_warnings GTest::gtest_main Boost::json)
    target_compile_definitions(seamless-gameshared-test PRIVATE
        GAMESHARED_REFERENCE_JSON="${CMAKE_CURRENT_SOURCE_DIR}/tests/vectors/reference.json"
        GAMESHARED_DOTNET_TEXT_JSON="${CMAKE_CURRENT_SOURCE_DIR}/tests/vectors/dotnet_text.json"
        GAMESHARED_CANONICAL_CATALOG_DIR="${CMAKE_CURRENT_SOURCE_DIR}/../../backend/gateway/GatewayServer")
    gtest_discover_tests(seamless-gameshared-test)
endif()
