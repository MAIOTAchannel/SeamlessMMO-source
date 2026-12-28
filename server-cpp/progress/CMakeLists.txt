add_library(seamless_progress src/request_policy.cpp src/runtime_settings.cpp src/progress_metrics.cpp src/normal_command.cpp
    src/routes.cpp src/normal_api.cpp src/trade_api.cpp src/trade_hash.cpp src/lifecycle_recovery_api.cpp
    src/placements_api.cpp src/guild_friends_api.cpp)
target_include_directories(seamless_progress PUBLIC include)
target_sources(seamless_progress PRIVATE src/aspnet_json.cpp)
target_sources(seamless_progress PRIVATE src/normal_invalidations.cpp)
target_sources(seamless_progress PRIVATE src/normal_recovery.cpp)
target_sources(seamless_progress PRIVATE src/normal_kill.cpp)
target_sources(seamless_progress PRIVATE src/normal_snapshot.cpp)
target_sources(seamless_progress PRIVATE src/normal_session.cpp)
target_sources(seamless_progress PRIVATE src/normal_replay.cpp)
target_sources(seamless_progress PRIVATE src/normal_event.cpp)
target_sources(seamless_progress PRIVATE src/normal_mutation.cpp)
if(NOT TARGET seamless_gameshared)
    message(FATAL_ERROR "Progress requires seamless_gameshared. Use -DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress.")
endif()
target_link_libraries(seamless_progress PUBLIC seamless_common seamless_gameshared PRIVATE seamless_warnings)
if(SEAMLESS_BUILD_TESTS)
    add_executable(seamless_progress_tests tests/request_policy_test.cpp tests/runtime_settings_test.cpp tests/normal_command_test.cpp tests/foundation_test.cpp tests/catalogs_test.cpp)
    target_link_libraries(seamless_progress_tests PRIVATE seamless_progress GTest::gtest_main seamless_warnings)
    target_sources(seamless_progress_tests PRIVATE tests/trade_guid_test.cpp)
    target_sources(seamless_progress_tests PRIVATE tests/placements_hash_test.cpp)
    target_sources(seamless_progress_tests PRIVATE tests/lifecycle_recovery_rules_test.cpp)
    target_sources(seamless_progress_tests PRIVATE tests/aspnet_json_test.cpp)
    target_sources(seamless_progress_tests PRIVATE tests/social_rules_test.cpp)
    target_sources(seamless_progress_tests PRIVATE tests/dto_binding_test.cpp)
    target_compile_definitions(seamless_progress_tests PRIVATE
        PROGRESS_BINDING_VECTORS="${CMAKE_CURRENT_SOURCE_DIR}/tests/binding-probe/vectors.json")
    # ProgressTransactions create the same schema in one PostgreSQL instance, so they must not overlap.
    gtest_discover_tests(seamless_progress_tests TEST_FILTER "*-ProgressDtoBinding.*:ProgressTransactions.*")
    gtest_discover_tests(seamless_progress_tests TEST_FILTER "ProgressTransactions.*"
                         PROPERTIES RESOURCE_LOCK progress_test_postgres)
    gtest_discover_tests(seamless_progress_tests TEST_FILTER "ProgressDtoBinding.*" PROPERTIES ENVIRONMENT "TZ=UTC")
endif()




find_package(PostgreSQL REQUIRED)
target_sources(seamless_progress PRIVATE src/database.cpp src/json.cpp src/dispatcher.cpp src/player_store.cpp src/catalogs.cpp src/audit.cpp src/socket_bytes.cpp src/input_rules.cpp)
target_link_libraries(seamless_progress PUBLIC PostgreSQL::PostgreSQL)
add_executable(seamless-progress src/main.cpp)
target_link_libraries(seamless-progress PRIVATE seamless_progress seamless_warnings)
foreach(catalog items.json quests.json skills.json)
    configure_file("../../backend/gateway/GatewayServer/${catalog}" "${catalog}" COPYONLY)
endforeach()
configure_file("../../backend/gateway/ProgressServer/reward-catalog.json" "reward-catalog.json" COPYONLY)








