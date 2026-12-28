#include <seamless/progress/dispatcher.hpp>
#include <seamless/progress/json.hpp>
#include <gtest/gtest.h>
#include <filesystem>
#include <fstream>
#include <future>
#include <seamless/progress/catalogs.hpp>
#include <seamless/progress/database.hpp>
#include <seamless/progress/normal_snapshot.hpp>
#include <seamless/progress/player_store.hpp>
#include <seamless/progress/progress_metrics.hpp>
#include <seamless/progress/routes.hpp>
#include <cstdlib>

namespace seamless::progress {
using namespace std::chrono_literals;

TEST(ProgressTransactions, ReadOnlyModeDisallowsWritesWithoutAssigningXid) {
    const auto* connection_string = std::getenv("PROGRESS_TEST_METRICS_CONNECTION_STRING");
    if (!connection_string) GTEST_SKIP() << "Set PROGRESS_TEST_METRICS_CONNECTION_STRING to a disposable PostgreSQL instance.";
    Pool pool(connection_string, 1, nullptr);
    auto db = pool.acquire();
    Transaction tx(db.get(), TransactionMode::read_only);
    EXPECT_EQ(field(query(db.get(), "SHOW transaction_read_only"), 0, 0), "on");
    EXPECT_EQ(field(query(db.get(), "SELECT pg_current_xact_id_if_assigned() IS NULL"), 0, 0), "t");
    EXPECT_THROW(query(db.get(), "CREATE TEMP TABLE read_only_must_fail(id int)"), DbError);
}

TEST(ProgressTransactions, ReadOnlyGenerationAndSnapshotAssignZeroXid) {
    const auto* connection_string = std::getenv("PROGRESS_TEST_METRICS_CONNECTION_STRING");
    if (!connection_string) GTEST_SKIP() << "Set PROGRESS_TEST_METRICS_CONNECTION_STRING to a disposable PostgreSQL instance.";
    const auto dir = std::filesystem::read_symlink("/proc/self/exe").parent_path();
    auto read_text = [&](const char* file) {
        std::ifstream input(dir / file);
        return std::string{std::istreambuf_iterator<char>(input), {}};
    };
    auto parse_relaxed = [](const std::string& data, bool relaxed) {
        boost::json::parse_options options;
        options.max_depth = 64;
        options.allow_comments = relaxed;
        options.allow_trailing_commas = relaxed;
        return boost::json::parse(data, {}, options).as_object();
    };
    const auto items_raw = read_text("items.json");
    const auto quests_raw = read_text("quests.json");
    Catalogs catalogs{parse_relaxed(items_raw, false), parse_relaxed(quests_raw, true),
                      parse_relaxed(read_text("skills.json"), true), parse_relaxed(read_text("reward-catalog.json"), false)};
    auto parsed_items = gameshared::parse_items(items_raw, true);
    ASSERT_TRUE(parsed_items);
    catalogs.item_catalog = std::move(parsed_items.value);
    for (auto* doc : {&catalogs.quests, &catalogs.skills, &catalogs.rewards}) {
        boost::json::value v(*doc);
        normalize_catalog_keys(v);
        *doc = std::move(v.as_object());
    }
    normalize_quest_objectives(catalogs.quests, quests_raw);
    catalogs.validate();

    constexpr char base_sql[] =
#include "../src/BaseSql.inc"
    ;
    common::Metrics registry;
    ProgressMetrics metrics(registry);
    Pool pool(connection_string, 1, &metrics);
    UserCommandDispatcher dispatcher({}, 3s);
    const std::string secret = "test-secret";
    Services svc{pool, catalogs, catalogs.fingerprint(), dispatcher, metrics, false, "7", false, secret};
    const std::string user = "read-only-snapshot-user";
    std::vector<std::string> root_skills;
    for (const auto& entry : catalogs.skills.at("skills").as_array()) {
        const auto& skill = entry.as_object();
        const auto* parent = skill.if_contains("parentSkillId");
        if (!parent || parent->is_null() || *parent == "")
            root_skills.emplace_back(skill.at("id").as_string());
    }

    auto db = pool.acquire();
    {
        Transaction setup(db.get());
        query(db.get(), base_sql);
        query(db.get(), "INSERT INTO trade_proof.service_state(id,generation) VALUES(1,7) ON CONFLICT(id) DO UPDATE SET generation=7;");
        for (const char* table : {"player_skill_loadout", "player_learned_skill", "player_quest_objective",
                                  "player_quest", "player_quest_summary", "player_discovered_item",
                                  "enemy_kill_count", "player_equipment", "inventory_stack",
                                  "player_status", "wallet", "player_root"}) {
            query(db.get(), ("DELETE FROM trade_proof." + std::string(table) + " WHERE user_id=$1;").c_str(), {{25, user}});
        }
        query(db.get(), "INSERT INTO trade_proof.player_root(user_id) VALUES($1);", {{25, user}});
        seed_player(db.get(), user, root_skills);
        query(db.get(), "INSERT INTO trade_proof.wallet(user_id,balance) VALUES($1,$2);",
              {{25, user}, {20, std::to_string(catalogs.item_catalog.starting_gold)}});
        setup.commit();
    }
    {
        Transaction ro(db.get(), TransactionMode::read_only);
        pool.ensure_current_generation(db.get(), "7", false);
        const auto snapshot = normal_load_snapshot(db.get(), svc, user, false);
        EXPECT_EQ(snapshot.at("UserId").as_string(), user);
        EXPECT_EQ(snapshot.at("Gold").as_int64(), catalogs.item_catalog.starting_gold);
        EXPECT_EQ(field(query(db.get(), "SELECT pg_current_xact_id_if_assigned() IS NULL"), 0, 0), "t");
        ro.commit();
    }
}

TEST(ProgressTransactions, ReadOnlyGuildSingleSelectReadsAssignZeroXid) {
    const auto* connection_string = std::getenv("PROGRESS_TEST_METRICS_CONNECTION_STRING");
    if (!connection_string) GTEST_SKIP() << "Set PROGRESS_TEST_METRICS_CONNECTION_STRING to a disposable PostgreSQL instance.";

    constexpr char base_sql[] =
#include "../src/BaseSql.inc"
    ;
    common::Metrics registry;
    ProgressMetrics metrics(registry);
    Pool pool(connection_string, 1, &metrics);
    Catalogs catalogs;
    UserCommandDispatcher dispatcher({}, 3s);
    const std::string secret = "test-secret";
    Services svc{pool, catalogs, "fp", dispatcher, metrics, true, "7", false, secret};
    const std::string master = "guild-read-master";
    const std::string member = "guild-read-member";
    const std::string target = "guild-read-target";
    const std::string guild_id = "guild-read-test";
    const std::string auth_master = "00000000-0000-0000-0000-000000000801";
    const std::string auth_member = "00000000-0000-0000-0000-000000000802";
    const std::string claim = "00000000-0000-0000-0000-000000000899";

    {
        auto db = pool.acquire();
        Transaction setup(db.get());
        query(db.get(), base_sql);
        query(db.get(), "ALTER TABLE trade_proof.session_registration ADD COLUMN IF NOT EXISTS auth_session_id uuid NULL;");
        query(db.get(), "CREATE TABLE IF NOT EXISTS trade_proof.player_progress_consumer ("
                        "user_id text PRIMARY KEY REFERENCES trade_proof.player_root(user_id), "
                        "session_epoch bigint NOT NULL, auth_session_id uuid NOT NULL, "
                        "consumer_epoch bigint NOT NULL, consumer_claim_id uuid NOT NULL, "
                        "gateway_instance_id text NOT NULL, routing_owner_fencing_token bigint NOT NULL, "
                        "claimed_at timestamptz NOT NULL DEFAULT clock_timestamp());");
        query(db.get(), "CREATE TABLE IF NOT EXISTS trade_proof.guild_state ("
                        "guild_id text PRIMARY KEY, state text NOT NULL, name text NOT NULL, "
                        "master_user_id text NULL, revision bigint NOT NULL, next_join_order bigint NOT NULL);");
        query(db.get(), "CREATE TABLE IF NOT EXISTS trade_proof.guild_member ("
                        "user_id text PRIMARY KEY, guild_id text NOT NULL REFERENCES trade_proof.guild_state(guild_id), "
                        "join_order bigint NOT NULL);");
        query(db.get(), "CREATE TABLE IF NOT EXISTS trade_proof.guild_cutover_state ("
                        "id smallint PRIMARY KEY CHECK (id = 1), state text NOT NULL);");
        query(db.get(), "INSERT INTO trade_proof.service_state(id,generation) VALUES(1,7) ON CONFLICT(id) DO UPDATE SET generation=7;");
        query(db.get(), "INSERT INTO trade_proof.guild_cutover_state(id,state) VALUES(1,'Ready') ON CONFLICT(id) DO UPDATE SET state='Ready';");
        query(db.get(), "DELETE FROM trade_proof.guild_member WHERE guild_id=$1 OR user_id IN ($2,$3,$4);",
              {{25, guild_id}, {25, master}, {25, member}, {25, target}});
        query(db.get(), "DELETE FROM trade_proof.guild_state WHERE guild_id=$1;", {{25, guild_id}});
        for (const auto& u : {master, member, target}) {
            query(db.get(), "DELETE FROM trade_proof.player_progress_consumer WHERE user_id=$1;", {{25, u}});
            query(db.get(), "DELETE FROM trade_proof.session_registration WHERE user_id=$1;", {{25, u}});
            query(db.get(), "DELETE FROM trade_proof.player_root WHERE user_id=$1;", {{25, u}});
            query(db.get(), "INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES($1,1);", {{25, u}});
        }
        for (const auto& [u, auth] : {std::pair{master, auth_master}, std::pair{member, auth_member}}) {
            query(db.get(), "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES($1,$2,1,$3);",
                  {{25, u}, {25, "auth-v3:" + auth}, {2950, auth}});
            query(db.get(), "INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES($1,1,$2,2,$3,'gw',3);",
                  {{25, u}, {2950, auth}, {2950, claim}});
        }
        query(db.get(), "INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES($1,'Active','ReadGuild',$2,4,3);",
              {{25, guild_id}, {25, master}});
        query(db.get(), "INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES($1,$2,1),($3,$2,2);",
              {{25, master}, {25, guild_id}, {25, member}});
        setup.commit();
    }

    common::HttpServer server;
    register_guild_friends_api(server, svc);
    const auto port = server.start();
    auto post_json = [&](const std::string& path, const boost::json::object& body) {
        common::HttpCall call;
        call.url = "http://127.0.0.1:" + std::to_string(port) + path;
        call.timeout = 3s;
        auto res = common::post_json(std::move(call), body);
        if (res.error || !res.response) {
            ADD_FAILURE() << "HTTP error: " << res.error.message();
            return boost::json::object{};
        }
        EXPECT_EQ(res.response->result(), common::http::status::ok);
        return boost::json::parse(res.response->body()).as_object();
    };

    const auto snap = post_json("/api/guild/own-snapshot", {
        {"ProtocolVersion", 2}, {"UserId", master}, {"SessionEpoch", 1}, {"AuthSessionId", auth_master},
        {"ConsumerEpoch", 2}, {"ConsumerClaimId", claim}, {"GatewayInstanceId", "gw"}, {"RoutingOwnerFencingToken", 3}
    });
    EXPECT_EQ(snap.at("Outcome").as_string(), "Ok");
    EXPECT_EQ(snap.at("GuildId").as_string(), guild_id);
    EXPECT_EQ(snap.at("GuildName").as_string(), "ReadGuild");
    EXPECT_EQ(snap.at("MasterUserId").as_string(), master);
    EXPECT_EQ(snap.at("Revision").as_int64(), 4);
    ASSERT_EQ(snap.at("Members").as_array().size(), 2u);
    EXPECT_EQ(snap.at("Members").as_array()[0].as_object().at("UserId").as_string(), master);
    EXPECT_EQ(snap.at("Members").as_array()[1].as_object().at("UserId").as_string(), member);

    const auto elig = post_json("/api/guild/invite-eligibility", {
        {"ProtocolVersion", 2}, {"UserId", master}, {"TargetUserId", target}, {"SessionEpoch", 1}, {"AuthSessionId", auth_master},
        {"ConsumerEpoch", 2}, {"ConsumerClaimId", claim}, {"GatewayInstanceId", "gw"}, {"RoutingOwnerFencingToken", 3}
    });
    EXPECT_EQ(elig.at("Outcome").as_string(), "Changed");
    EXPECT_EQ(elig.at("GuildId").as_string(), guild_id);
    EXPECT_EQ(elig.at("Revision").as_int64(), 4);

    const auto not_master = post_json("/api/guild/invite-eligibility", {
        {"ProtocolVersion", 2}, {"UserId", member}, {"TargetUserId", target}, {"SessionEpoch", 1}, {"AuthSessionId", auth_member},
        {"ConsumerEpoch", 2}, {"ConsumerClaimId", claim}, {"GatewayInstanceId", "gw"}, {"RoutingOwnerFencingToken", 3}
    });
    EXPECT_EQ(not_master.at("Outcome").as_string(), "NotMaster");

    server.stop();
    server.wait_for_handlers();

    {
        auto db = pool.acquire();
        Transaction ro(db.get(), TransactionMode::read_only);
        query(db.get(), "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));", {{25, "trade-user:" + master}});
        pool.ensure_current_generation(db.get(), "7", false);
        auto rows = query(db.get(),
            "SELECT s.name, s.master_user_id, s.revision, m.user_id, m.join_order "
            "FROM trade_proof.guild_state s "
            "LEFT JOIN trade_proof.guild_member m ON m.guild_id=s.guild_id "
            "WHERE s.guild_id=$1 AND s.state='Active' ORDER BY m.join_order;",
            {{25, guild_id}});
        EXPECT_EQ(PQntuples(rows.get()), 2);
        auto elig_rows = query(db.get(),
            "SELECT s.name, s.master_user_id, s.revision, "
            "(SELECT count(*) FROM trade_proof.guild_member m WHERE m.guild_id=s.guild_id) "
            "FROM trade_proof.guild_state s WHERE s.guild_id=$1 AND s.state='Active';",
            {{25, guild_id}});
        EXPECT_EQ(PQntuples(elig_rows.get()), 1);
        EXPECT_EQ(field(elig_rows, 0, 3), "2");
        EXPECT_EQ(field(query(db.get(), "SELECT pg_current_xact_id_if_assigned() IS NULL"), 0, 0), "t");
        ro.commit();
    }
}

TEST(ProgressTrafficMetrics, SeparatesCommandsFromTransactionTransport) {
    const auto* connection_string = std::getenv("PROGRESS_TEST_METRICS_CONNECTION_STRING");
    if (!connection_string) GTEST_SKIP() << "Set PROGRESS_TEST_METRICS_CONNECTION_STRING to a disposable TCP PostgreSQL instance.";

    common::Metrics registry;
    ProgressMetrics metrics(registry);
    Pool pool(connection_string, 1, &metrics);
    auto db = pool.acquire();

    auto sample = [&](std::string_view key) {
        const auto exposition = registry.render();
        const auto start = exposition.find(std::string(key) + " ");
        if (start == std::string::npos) return 0.0;
        return std::stod(exposition.substr(start + key.size() + 1));
    };
    const std::string_view read_bytes = R"(progress_postgres_bytes_total{direction="read"})";
    const std::string_view written_bytes = R"(progress_postgres_bytes_total{direction="write"})";
    const std::string_view commands = R"(progress_postgres_commands_total{outcome="observed"})";
    const std::string_view commit_count = R"(progress_postgres_transaction_duration_seconds_count{statement="commit"})";
    const std::string_view duration_count = "progress_postgres_duration_seconds_count";

    {
        Transaction tx(db.get());
        EXPECT_EQ(sample(commands), 0);
        EXPECT_EQ(field(query(db.get(), "SELECT 1"), 0, 0), "1");
        EXPECT_EQ(sample(commands), 1);
        const auto before_commit = sample(read_bytes);
        tx.commit();
        EXPECT_EQ(sample(commit_count), 1);
        EXPECT_GT(sample(read_bytes), before_commit);
        EXPECT_EQ(sample(commands), 1);
        EXPECT_EQ(sample(duration_count), 1);
    }
    double before_rollback_read{}, before_rollback_write{};
    {
        Transaction tx(db.get());
        EXPECT_THROW(query(db.get(), "SELECT 1 / 0"), DbError);
        before_rollback_read = sample(read_bytes);
        before_rollback_write = sample(written_bytes);
    }
    EXPECT_EQ(sample(commands), 2);
    EXPECT_EQ(sample(duration_count), 2);
    EXPECT_GT(sample(read_bytes), before_rollback_read);
    EXPECT_GT(sample(written_bytes), before_rollback_write);

    EXPECT_THROW(query(db.get(), "SELECT $1", {{25, std::string("x\0y", 3)}}), DbError);
    EXPECT_EQ(sample(commands), 2);
    EXPECT_EQ(sample(duration_count), 2);
}

TEST(ProgressDispatcher, RejectsPendingAndRetiresIdleUsersWithInjectedTime) {
    UserCommandDispatcher::Clock::time_point now{};
    UserCommandDispatcher dispatcher({1,1,1,1},3s,[&]{return now;});
    std::promise<void> entered, release;
    auto wait=release.get_future();
    auto task=std::async(std::launch::async,[&]{return dispatcher.run("a",[&]{entered.set_value();wait.wait();});});
    entered.get_future().wait();
    EXPECT_FALSE(dispatcher.run("a",[]{}));
    EXPECT_FALSE(dispatcher.run("b",[]{}));
    release.set_value();
    EXPECT_TRUE(task.get());
    EXPECT_FALSE(dispatcher.run("b",[]{}));
    now+=11s;
    EXPECT_TRUE(dispatcher.run("b",[]{}));
}
TEST(ProgressDispatcher, LimitsMutationsWithinCurrentUserLease) {
    UserCommandDispatcher::Clock::time_point now{};
    UserCommandDispatcher d({},3s,[&]{return now;});
    EXPECT_FALSE(d.accept_mutation("a","CreateTrade"));
    EXPECT_TRUE(d.run("a",[&]{
        EXPECT_TRUE(d.accept_mutation("a","CreateTrade"));
        EXPECT_FALSE(d.accept_mutation("a","CreateTrade"));
        EXPECT_TRUE(d.accept_mutation("a","AcceptOffer"));
        EXPECT_TRUE(d.accept_mutation("a","AcceptOffer"));
        EXPECT_FALSE(d.accept_mutation("a","AcceptOffer"));
        now+=500ms;
        EXPECT_TRUE(d.accept_mutation("a","AcceptOffer"));
    }));
}
TEST(ProgressDatabaseSettings, StreamingRowsRenewTheCommandTimeout) {
    const char* connection = std::getenv("PROGRESS_TEST_METRICS_CONNECTION_STRING");
    if (!connection) GTEST_SKIP() << "Requires a disposable TCP PostgreSQL instance.";
    Pool pool(std::string(connection) + ";Command Timeout=1");
    auto lease = pool.acquire();
    auto start = std::chrono::steady_clock::now();
    auto rows = query(lease.get(), "SELECT repeat('x',16384), pg_sleep(0.4) FROM generate_series(1,5)");
    EXPECT_EQ(PQntuples(rows.get()), 5);
    EXPECT_GT(std::chrono::steady_clock::now() - start, 1s);
}
TEST(ProgressDatabaseSettings, ValidatesWholeNumericValuesAndCommandTimeout) {
    EXPECT_EQ(Pool("Host=invalid").command_timeout_seconds(), 30);
    EXPECT_EQ(Pool("Command Timeout=0").command_timeout_seconds(), 0);
    EXPECT_EQ(Pool("CommandTimeout=+2").command_timeout_seconds(), 2);
    EXPECT_THROW(Pool("Maximum Pool Size=8junk"), std::invalid_argument);
    EXPECT_NO_THROW(Pool("Maximum Pool Size=0"));
    EXPECT_THROW(Pool("Command Timeout=1s"), std::invalid_argument);
    EXPECT_THROW(Pool("Timeout=-1"), std::invalid_argument);
}
TEST(ProgressJson, ValidatesOriginalTopLevelKeys) {
    EXPECT_FALSE(exact_object(R"({"UserId":1,"User\u0049d":2})",{"UserId"}));
    EXPECT_FALSE(exact_object(R"({"userid":"a"})",{"UserId"}));
    EXPECT_TRUE(exact_object(R"({"UserId":"a:b","Nested":{"u":1}})",{"UserId","Nested"}));
}
}
