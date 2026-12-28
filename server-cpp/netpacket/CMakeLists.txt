add_library(seamless_netpacket src/net_data.cpp src/packet_processor.cpp)
target_include_directories(seamless_netpacket PUBLIC include generated)
target_link_libraries(seamless_netpacket PRIVATE seamless_warnings)

if(SEAMLESS_BUILD_TESTS)
    find_package(Boost REQUIRED COMPONENTS json)
    add_executable(seamless-netpacket-test tests/netpacket_test.cpp tests/vectors_test.cpp)
    target_link_libraries(seamless-netpacket-test PRIVATE
        seamless_netpacket seamless_warnings GTest::gtest_main Boost::json)
    target_compile_definitions(seamless-netpacket-test PRIVATE
        NETPACKET_VECTORS="${CMAKE_CURRENT_SOURCE_DIR}/tests/vectors/packets.json")
    gtest_discover_tests(seamless-netpacket-test)
endif()
