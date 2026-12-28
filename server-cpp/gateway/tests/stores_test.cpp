#include <filesystem>
#include <fstream>
#include <cstdlib>
#include <gtest/gtest.h>
#include <seamless/common/crypto.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/stores_chat.hpp>
#include <seamless/gateway/stores_connection.hpp>
#include <thread>

namespace seamless::gateway {
using namespace std::chrono_literals;
namespace {
void verify_fencing(Stores &a, Stores &b) {
    const auto now = std::chrono::time_point_cast<StoreDuration>(std::chrono::system_clock::now());
    const auto after = now + 30s + 1ms;
    SessionOwnership stale, current;
    ASSERT_TRUE(a.session_owners->try_acquire("session", "gateway-a", 1, now, 30s, stale));
    ASSERT_FALSE(b.session_owners->try_acquire("session", "gateway-b", 2, now + 30s, 30s, current));
    EXPECT_EQ(current.fencing_token, stale.fencing_token);
    ASSERT_TRUE(b.session_owners->try_acquire("session", "gateway-b", 9, after, 30s, current));
    EXPECT_FALSE(a.session_owners->try_renew("session", "gateway-a", stale.fencing_token, 3, after, 30s, stale));
    EXPECT_FALSE(a.session_owners->try_release("session", "gateway-a", stale.fencing_token));
    auto result = b.session_owners->lookup("session", "gateway-b", after);
    EXPECT_EQ(result.ownership.zone_id, 9);
    EXPECT_EQ(result.ownership.fencing_token, current.fencing_token);
    EXPECT_EQ(b.session_owners->list_owned_by("gateway-b", after).size(), 1u);
    EXPECT_TRUE(a.chat_rate_limits->try_consume("alice", now, 2s, 1));
    EXPECT_FALSE(b.chat_rate_limits->try_consume("alice", now, 2s, 1));
}
TEST(Stores, InMemoryOwnershipFencing) {
    auto stores = make_in_memory_stores();
    verify_fencing(*stores, *stores);
}
TEST(Stores, RedisOwnershipAcrossConnections) {
    auto endpoint = std::getenv("GW_STORES_TEST_REDIS");
    if (!endpoint)
        GTEST_SKIP() << "Requires dedicated Redis";
    const auto prefix = "gw-stores-" + common::make_guid().value();
    auto a = make_redis_stores(endpoint, prefix), b = make_redis_stores(endpoint, prefix);
    verify_fencing(*a, *b);
}
void verify_social(Stores &a, Stores &b) {
    const auto now = std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now());
    auto &parties = *a.party_store;
    auto created = parties.try_create_party("party", "leader");
    ASSERT_EQ(created.outcome, StoreWriteOutcome::committed);
    ASSERT_TRUE(created.party);
    std::optional<PartyInviteData> replaced;
    ASSERT_TRUE(
        parties.try_save_invite("member", {"party", "leader", now + 30s}, created.party->revision, now, replaced));
    EXPECT_FALSE(replaced);
    PartyInviteData i;
    ASSERT_TRUE(b.party_store->try_get_invite("member", i));
    ASSERT_TRUE(b.party_store->try_consume_invite("member", "party", i.revision, now, i));
    EXPECT_FALSE(parties.try_get_invite("member", i));
    auto added = b.party_store->try_add_member("party", 1, "member", 4);
    ASSERT_TRUE(added.party);
    EXPECT_EQ(added.party->members, (std::vector<std::string>{"leader", "member"}));
    EXPECT_EQ(parties.try_disband("party", 1).outcome, StoreWriteOutcome::stale);
    ASSERT_TRUE(parties.try_disband("party", 2).disbanded);
    auto &invites = *a.guild_invite_store;
    GuildInviteRecord issued;
    std::optional<GuildInviteRecord> previous;
    ASSERT_TRUE(invites.try_issue("member", "guild", "leader", now + 30s, now, issued, previous));
    GuildInviteAcceptanceClaim claim;
    std::string auth = "0689e8b1-4baa-486a-a2bf-25bbf5bfe884", op = "62eaffd7-47cc-49dc-a736-7c1b0b7efdfa";
    ASSERT_TRUE(
        b.guild_invite_store->try_claim_acceptance("member", "guild", "leader", issued.revision, auth, op, now, claim));
    EXPECT_FALSE(invites.try_get("member", now, issued));
    EXPECT_FALSE(invites.try_issue("member", "another", "leader", now + 60s, now, issued, previous));
    ASSERT_TRUE(invites.try_get_pending_acceptance("member", auth, op, claim));
    EXPECT_TRUE(b.guild_invite_store->try_complete_acceptance(claim));
    EXPECT_FALSE(invites.try_complete_acceptance(claim));
    SessionOwnership own;
    ASSERT_TRUE(a.session_owners->try_acquire("s", "a", 1, now, 30s, own));
    PlayerPresence p{"user", "s", "a", own.fencing_token, "zm", "zone", 20, 100, 10, 50, 1, {}}, read;
    ASSERT_TRUE(a.player_presence->try_upsert(p, now, 30s));
    ASSERT_TRUE(b.player_presence->try_get("user", now, read));
    EXPECT_EQ(read.fencing_token, own.fencing_token);
    EXPECT_EQ(b.player_presence->list_live(now).size(), 1u);
    EXPECT_FALSE(b.player_presence->try_remove("user", "other", "a", own.fencing_token));
    EXPECT_TRUE(b.player_presence->try_remove("user", "s", "a", own.fencing_token));
    auto guild = a.guild_store->try_create_guild("guild", "Name", "leader");
    ASSERT_TRUE(guild.guild);
    EXPECT_EQ(guild.guild->revision, 1);
    ASSERT_TRUE(a.guild_store->replace_guild("guild", {}, 2));
    EXPECT_FALSE(a.guild_store->replace_guild("guild", guild.guild, 2));
    EXPECT_TRUE(a.guild_store->restore_guild("guild", guild.guild, 2));
    EXPECT_EQ(a.guild_store->export_guild("guild").source_revision, 2);
}
TEST(Stores, MemorySocialAndPresence) {
    auto stores = make_in_memory_stores();
    verify_social(*stores, *stores);
}
TEST(Stores, CompetingPartyAndGuildWritesRespectObservedRevision) {
    auto s = make_in_memory_stores();
    auto &party = *s->party_store;
    ASSERT_TRUE(party.try_create_party("party", "leader").party);
    ASSERT_TRUE(party.try_add_member("party", 1, "second", 4).party);
    ASSERT_TRUE(party.try_add_member("party", 2, "third", 4).party);
    ASSERT_TRUE(party.try_add_member("party", 3, "winner", 4).party);
    EXPECT_EQ(party.try_add_member("party", 3, "loser", 4).outcome, StoreWriteOutcome::stale);
    EXPECT_EQ(party.try_add_member("party", 4, "loser", 4).rejection, PartyWriteRejection::party_full);
    ASSERT_TRUE(party.try_set_leader("party", 4, "second").party);
    EXPECT_EQ(party.try_set_leader("party", 4, "third").outcome, StoreWriteOutcome::stale);
    auto removed = party.try_remove_member("party", 5, "third", {}, 1);
    ASSERT_TRUE(removed.party);
    EXPECT_EQ(removed.party->members, (std::vector<std::string>{"leader", "second", "winner"}));
    EXPECT_EQ(party.try_remove_member("party", 5, "third", {}, 1).outcome, StoreWriteOutcome::stale);
    auto &guild = *s->guild_store;
    ASSERT_TRUE(guild.try_create_guild("g", "guild", "master").guild);
    ASSERT_TRUE(guild.try_add_member("g", 1, "winner", 2).guild);
    EXPECT_EQ(guild.try_add_member("g", 1, "loser", 2).outcome, StoreWriteOutcome::stale);
    EXPECT_EQ(guild.try_add_member("g", 2, "loser", 2).rejection, GuildWriteRejection::guild_full);
    ASSERT_TRUE(guild.try_remove_member("g", 2, "winner").guild);
    EXPECT_EQ(guild.try_remove_member("g", 2, "winner").outcome, StoreWriteOutcome::stale);
}
TEST(Stores, RedisSocialAndPresence) {
    const char *endpoint = std::getenv("GW_STORES_TEST_REDIS");
    if (!endpoint)
        GTEST_SKIP();
    const auto prefix = "gw-social-" + common::make_guid().value();
    auto a = make_redis_stores(endpoint, prefix, "a"), b = make_redis_stores(endpoint, prefix, "b");
    verify_social(*a, *b);
    RealtimeChatEnvelope chat{"message", "a", ChatChannel::global, "leader", 1, "test", "Hello", "", ""};
    a->realtime_bus->publish(chat);
    std::string received;
    const auto deadline = std::chrono::steady_clock::now() + 2s;
    while (received.empty() && std::chrono::steady_clock::now() < deadline) {
        b->realtime_bus->drain(2, [&](const auto &e) { received = e.text; });
        std::this_thread::sleep_for(5ms);
    }
    EXPECT_EQ(received, "Hello");
    auto now = std::chrono::time_point_cast<StoreDuration>(std::chrono::system_clock::now());
    TargetedForwardEnvelope packet{"packet", "a", "b", "session", 1, 1, 0, TargetedForwardKind::reliable_gameplay,
                                   {0, 255}, now};
    ASSERT_FALSE(a->targeted_forward_publisher->publish(packet, now).empty());
    int delivered = 0;
    EXPECT_EQ(b->targeted_forward_consumer->drain(4, now,
                                                  [&](const auto &e) {
                                                      EXPECT_EQ(e.payload, packet.payload);
                                                      ++delivered;
                                                      return TargetedForwardDisposition::accept;
                                                  }),
              1);
    EXPECT_EQ(delivered, 1);
}
TEST(Stores, RedisDisconnectSeesMembershipWrittenByAnotherGateway) {
    const char *endpoint = std::getenv("GW_STORES_TEST_REDIS");
    if (!endpoint)
        GTEST_SKIP();
    const auto prefix = "gw-disconnect-" + common::make_guid().value();
    auto a = make_redis_stores(endpoint, prefix, "a"), b = make_redis_stores(endpoint, prefix, "b");
    EXPECT_FALSE(b->local_guild_authority);
    EXPECT_FALSE(b->guild_invite_store->locally_has_no_invite("guest"));
    const auto now = std::chrono::time_point_cast<StoreDuration>(std::chrono::system_clock::now());
    auto created = a->party_store->try_create_party("party", "leader");
    ASSERT_TRUE(created.party);
    std::optional<PartyInviteData> replaced;
    ASSERT_TRUE(a->party_store->try_save_invite("guest", {"party", "leader", now + 30s}, created.party->revision, now,
                                                replaced));
    // Gateway b never saw this party or invitation.
    EXPECT_EQ(b->party_store->disconnect_party_id("leader"), "party");
    PartyInviteData invite;
    EXPECT_TRUE(a->party_store->try_get_invite("guest", invite));
    EXPECT_FALSE(b->party_store->disconnect_party_id("guest"));
    EXPECT_FALSE(a->party_store->try_get_invite("guest", invite));
    EXPECT_TRUE(a->party_store->get_all_invites().empty());
    std::optional<PartyData> party;
    EXPECT_TRUE(a->party_store->try_get_party("party", party));
}
template <class F> void expect_redis_io_failure(F action) {
    try {
        action();
        FAIL() << "Expected a Redis I/O failure";
    } catch (const StoreRedisServerError &) {
        FAIL() << "Redis I/O failure classified as a server reply";
    } catch (const std::runtime_error &) {
    }
}

TEST(Stores, ServerReplyClassification) {
    auto ep = std::getenv("GW_STORES_DEDICATED_REDIS");
    if (!ep)
        GTEST_SKIP();
    store_detail::RedisSocket socket(ep);
    for (const auto code : {"LOADING", "ERR", "WRONGTYPE"}) {
        try {
            socket.command({"EVAL", "return redis.error_reply(ARGV[1])", "0", std::string(code) + " fixture"});
            FAIL() << "Expected an error reply";
        } catch (const StoreRedisServerError &e) {
            EXPECT_EQ(e.code(), code);
        }
    }
    auto key = "group-" + common::make_guid().value();
    socket.ensure_group(key, "group");
    EXPECT_NO_THROW(socket.ensure_group(key, "group"));
    socket.command({"SET", key, "wrong type"});
    EXPECT_THROW(socket.ensure_group(key, "group"), StoreRedisServerError);
}

TEST(Stores, LoadingHandshakeDoesNotProduceApplicationServerError) {
    auto port = std::getenv("GW_STORES_LOADING_PORT");
    if (!port)
        GTEST_SKIP() << "Requires a private Redis loading an RDB";
    std::unique_ptr<redisContext, decltype(&redisFree)> wire(redisConnect("127.0.0.1", std::stoi(port)), redisFree);
    ASSERT_TRUE(wire);
    ASSERT_EQ(wire->err, 0);
    store_detail::Reply reply(static_cast<redisReply *>(redisCommand(wire.get(), "PING")), freeReplyObject);
    ASSERT_TRUE(reply);
    ASSERT_EQ(reply->type, REDIS_REPLY_ERROR);
    ASSERT_TRUE(std::string_view(reply->str, reply->len).starts_with("LOADING "));
    expect_redis_io_failure([&] { store_detail::RedisSocket socket(std::string("127.0.0.1:") + port); });
}

TEST(Stores, StoppedRedisDoesNotProduceServerReply) {
    // Only run against a second disposable server dedicated to this shutdown.
    auto ep = std::getenv("GW_STORES_SHUTDOWN_REDIS");
    if (!ep)
        GTEST_SKIP();
    store_detail::RedisSocket client(ep), control(ep);
    store_detail::Connection commands(std::string(ep) + ",syncTimeout=150");
    expect_redis_io_failure([&] { control.command({"SHUTDOWN", "NOSAVE"}); });
    expect_redis_io_failure([&] { client.command({"PING"}); });
    expect_redis_io_failure([&] { client.command({"PING"}); });
    const auto start = std::chrono::steady_clock::now();
    EXPECT_THROW(commands.command({"GET", "missing"}), StoreRedisConnectionError);
    EXPECT_GE(std::chrono::steady_clock::now() - start, std::chrono::milliseconds(149));
}
TEST(Stores, ScriptFlushAndConnectionLoss) {
    const char *endpoint = std::getenv("GW_STORES_DEDICATED_REDIS");
    if (!endpoint)
        GTEST_SKIP() << "Requires disposable Redis";
    store_detail::RedisSocket client(endpoint), control(endpoint);
    const auto key = "counter-" + common::make_guid().value();
    constexpr auto script = "return redis.call('INCR',KEYS[1])";
    ASSERT_EQ(client.eval(script, {key}, {})->integer, 1);
    control.command({"SCRIPT", "FLUSH", "SYNC"});
    EXPECT_EQ(client.eval(script, {key}, {})->integer, 2);
    auto id = store_detail::scalar(*client.command({"CLIENT", "ID"}));
    ASSERT_EQ(control.command({"CLIENT", "KILL", "ID", id})->integer, 1);
    EXPECT_THROW(client.eval(script, {key}, {}), std::runtime_error);
    EXPECT_EQ(store_detail::scalar(*client.command({"GET", key})), "2");
    EXPECT_EQ(client.eval(script, {key}, {})->integer, 3);
    // Cache the script before forcing a timeout on a command which Redis has already applied.
    store_detail::RedisSocket impatient(std::string(endpoint) + ",syncTimeout=50");
    constexpr auto delayed = R"(local n=redis.call('INCR',KEYS[1])
        for i=1,tonumber(ARGV[1]) do n=n+1 end
        return n)";
    ASSERT_EQ(impatient.eval(delayed, {key}, {"0"})->integer, 4);
    expect_redis_io_failure([&] { impatient.eval(delayed, {key}, {"50000000"}); });
    EXPECT_EQ(store_detail::scalar(*control.command({"GET", key})), "5");
    EXPECT_EQ(impatient.eval(delayed, {key}, {"0"})->integer, 6);
}
TEST(Stores, RealtimeChannelsContainBadPayloadAndRespectPrefixAndDrainBudget) {
    auto ep = std::getenv("GW_STORES_TEST_REDIS");
    if (!ep)
        GTEST_SKIP();
    auto prefix = "bus-" + common::make_guid().value();
    auto s = make_redis_stores(ep, prefix);
    store_detail::Connection control(ep);
    RealtimeChatEnvelope message{"id", "gw", ChatChannel::global, "sender", 1, "town", "text", "", ""};
    auto wire = store_detail::serialize_envelope(store_detail::encode(message));
    auto channel = prefix + ":realtime:chat";
    control.command({"PUBLISH", "other-" + channel, wire});
    control.command({"PUBLISH", channel, "broken"});
    control.command({"PUBLISH", channel, wire});
    int delivered = 0;
    auto deadline = std::chrono::steady_clock::now() + 2s;
    while (std::chrono::steady_clock::now() < deadline && s->realtime_bus->invalid_message_count() == 0) {
        s->realtime_bus->drain(1, [&](const auto &) { ++delivered; });
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(s->realtime_bus->invalid_message_count(), 1);
    EXPECT_EQ(delivered, 0);
    while (std::chrono::steady_clock::now() < deadline && delivered == 0) {
        s->realtime_bus->drain(1, [&](const auto &e) {
            EXPECT_EQ(e.sender_user_id, message.sender_user_id);
            ++delivered;
        });
        std::this_thread::sleep_for(1ms);
    }
    EXPECT_EQ(delivered, 1);
}
TEST(Stores, TargetedForwardingOptionsAndNamedPendingClaim) {
    const auto ep = std::getenv("GW_STORES_TEST_REDIS");
    if (!ep)
        GTEST_SKIP();
    const auto prefix = "forward-" + common::make_guid().value();
    TargetedForwardingOptions options;
    options.max_payload_bytes = 4;
    options.max_age = 1s;
    options.pending_idle = 20ms;
    options.max_stream_length = 1;
    const auto now = std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now());
    TargetedForwardEnvelope e{"one", "source", "target", "s", 1, 0, 1,
                              TargetedForwardKind::reliable_gameplay, {1, 2, 3, 4}, now};
    auto publish = make_redis_targeted_forward_publisher(ep, prefix, options);
    auto a = make_redis_targeted_forward_consumer(ep, prefix, "target", "reader-a", options);
    ASSERT_TRUE(TargetedForwardEnvelopeValidator::is_valid(e, "target", now, options));
    EXPECT_FALSE(TargetedForwardEnvelopeValidator::is_valid(e, "target", now + 1s, options));
    e.payload.push_back(5);
    EXPECT_THROW(publish->publish(e, now), std::invalid_argument);
    e.payload.pop_back();
    ASSERT_FALSE(publish->publish(e, now).empty());
    ASSERT_EQ(a->drain(4, now, [](const auto &) { return TargetedForwardDisposition::retry; }), 1);
    store_detail::Connection db(ep);
    auto key = prefix + ":{gateway-forward}:target:target:reliable";
    auto pending = db.command({"XPENDING", key, "target:target:reliable", "-", "+", "4"});
    ASSERT_EQ(pending->elements, 1u);
    ASSERT_EQ(store_detail::scalar(*pending->element[0]->element[1]), "reader-a");
    options.pending_idle = 2s;
    auto b = make_redis_targeted_forward_consumer(ep, prefix, "target", "reader-b", options);
    auto accept = [](const auto &) { return TargetedForwardDisposition::accept; };
    EXPECT_EQ(b->drain(4, now, accept), 0);
    options.pending_idle = 0ms;
    auto c = make_redis_targeted_forward_consumer(ep, prefix, "target", "reader-c", options);
    EXPECT_EQ(c->drain(4, now, accept), 1);
    e.message_id = "two";
    ASSERT_FALSE(publish->publish(e, now).empty());
    EXPECT_EQ(db.command({"XLEN", key})->integer, 1);
}
TEST(Stores, GhostLeaseAndStreams) {
    const char *endpoint = std::getenv("GW_STORES_TEST_REDIS");
    if (!endpoint)
        GTEST_SKIP();
    auto prefix = "ghost-" + common::make_guid().value();
    auto s = make_redis_stores(endpoint, prefix, "g");
    store_detail::Connection db(endpoint);
    const auto now = std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now());
    for (auto zone : {1, 2}) {
        auto manager = "manager" + std::to_string(zone);
        boost::json::object record{{"id", manager},
                                   {"z", zone},
                                   {"g", 1},
                                   {"n", "test"},
                                   {"ip", "127.0.0.1"},
                                   {"p", 9000},
                                   {"e", (now + 5min).time_since_epoch().count()}};
        db.command({"HSET", prefix + ":{zone-registry}:zones", manager, boost::json::serialize(record)});
    }
    GhostRuntimeZoneTopologyEntry entry;
    EXPECT_TRUE(s->zone_epochs->try_resolve(1, "manager1", "test", now, entry));
    auto relay = s->ghost_topology->try_acquire(GhostLeaseRole::relay, {1, "manager1", 1}, "g", 30s);
    auto delivery = s->ghost_topology->try_acquire(GhostLeaseRole::delivery, {2, "manager2", 1}, "target", 30s);
    ASSERT_TRUE(relay);
    ASSERT_TRUE(delivery);
    EXPECT_FALSE(s->ghost_topology->try_acquire(GhostLeaseRole::relay, {1, "manager1", 1}, "other", 30s));
    GhostBusEnvelope e{"message",
                       GhostEnvelopeKind::update,
                       "g",
                       1,
                       "manager1",
                       1,
                       relay->fencing_token,
                       2,
                       "manager2",
                       1,
                       delivery->fencing_token,
                       1,
                       1,
                       {0, 255},
                       now,
                       now + 30s};
    EXPECT_EQ(s->ghost_topology->publish_batch({e, e}), (std::vector<bool>{true, true}));
    EXPECT_EQ(s->ghost_topology->read(2, "0-0", 10).size(), 2u);
    EXPECT_EQ(s->ghost_topology->get_known_targets(1), (std::vector<int>{2}));
    ASSERT_TRUE(s->ghost_topology->try_release(*relay));
    EXPECT_THROW(s->ghost_topology->publish(e), std::runtime_error);
}
TEST(Stores, DirectorySnapshotPreservesReferenceAndReusedSlots) {
    auto store = make_in_memory_stores()->sessions;
    GatewaySession a, b, c;
    a.session_id = "A";
    b.session_id = "a";
    c.session_id = "C";
    store->register_session(a);
    store->register_session(b);
    auto snapshot = store->all_sessions();
    ASSERT_EQ(snapshot, (std::vector<GatewaySession *>{&a, &b}));
    EXPECT_FALSE(store->try_unregister("A", b));
    ASSERT_TRUE(store->try_unregister("A", a));
    store->register_session(c);
    EXPECT_EQ(store->all_sessions(), (std::vector<GatewaySession *>{&c, &b}));
    EXPECT_EQ(snapshot.front(), &a);
    for (auto *s : store->all_sessions())
        store->unregister(s->session_id);
    EXPECT_TRUE(store->all_sessions().empty());
}
TEST(Stores, PreservingRenewUsesExactLiveFenceAndStoredZone) {
    auto owners = make_in_memory_stores()->session_owners;
    StoreTime t{};
    SessionOwnership o;
    ASSERT_TRUE(owners->try_acquire("s", "A", 7, t, 30s, o));
    auto fence = o.fencing_token;
    ASSERT_TRUE(owners->try_renew("s", "A", fence, 42, t, 30s, o));
    EXPECT_FALSE(owners->try_renew_preserving_zone("s", "a", fence, t, 30s, o));
    EXPECT_FALSE(owners->try_renew_preserving_zone("s", "A", fence, t, StoreDuration(1), o));
    EXPECT_FALSE(owners->try_renew_preserving_zone("s", "A", fence, t + 30s + StoreDuration(1), 30s, o));
    EXPECT_TRUE(owners->try_renew_preserving_zone("s", "A", fence, t + 30s, 30s, o));
    EXPECT_EQ(o.zone_id, 42);
    EXPECT_EQ(o.lease_expires_utc, t + 60s);
    EXPECT_TRUE(owners->try_release("s", "A", fence));
    EXPECT_FALSE(owners->try_renew("s", "A", fence, 0, t, 30s, o));
    EXPECT_EQ(o.lease_expires_utc, minimum_utc);
}
TEST(Stores, ChatRouterSkipsSenderEchoAndScopesSayByManager) {
    DeterministicRealtimeBusHub hub;
    auto a = hub.connect(), b = hub.connect();
    RealtimeChatRouter sender("a", *a), receiver("b", *b);
    sender.publish(ChatChannel::say, "alice", 1, "field", "hello", "manager", "Alice");
    int own = 0, remote = 0;
    EXPECT_EQ(sender.drain(8, [&](const auto &) { ++own; }), 1);
    EXPECT_EQ(own, 0);
    EXPECT_EQ(receiver.drain(8,
                             [&](const auto &e) {
                                 std::vector<std::string> recipients{"manager", "elsewhere"};
                                 remote = RealtimeChatDispatcher::dispatch(
                                     e, recipients, [](const auto &) { return 9; },
                                     [](const auto &manager) { return manager; },
                                     [&](const auto &, const auto &packet) {
                                         EXPECT_EQ(packet.sender_display_name, "Alice");
                                         EXPECT_EQ(packet.text, "hello");
                                     });
                             }),
              1);
    EXPECT_EQ(remote, 1);
}
TEST(Stores, ExactGuildInviteDeclineAndOverflow) {
    auto ep = std::getenv("GW_STORES_TEST_REDIS");
    if (!ep)
        GTEST_SKIP();
    auto prefix = "invite-" + common::make_guid().value();
    auto store = make_redis_stores(ep, prefix)->guild_invite_store;
    const auto now = std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now());
    GuildInviteRecord initial, read;
    std::optional<GuildInviteRecord> old;
    ASSERT_TRUE(store->try_issue("u", "g", "master", now + 1min, now, initial, old));
    store_detail::Connection db(ep);
    db.command({"SET", prefix + ":{gateway-realtime}:guild:invite:revision", "9223372036854775807"});
    EXPECT_FALSE(store->try_issue("u", "other", "leader", now + 2min, now, read, old));
    ASSERT_TRUE(store->try_get("u", now, read));
    EXPECT_EQ(read.revision, initial.revision);
    EXPECT_FALSE(store->try_remove_exact("u", "g", "other", read.revision));
    EXPECT_TRUE(store->try_remove_exact("u", "g", "master", initial.revision));
    db.command({"SET", prefix + ":{gateway-realtime}:guild:invite:revision", "9007199254740992"});
    ASSERT_TRUE(store->try_issue("u", "g", "master", now + 1min, now, initial, old));
    ASSERT_EQ(initial.revision, 9007199254740993LL);
    const std::string auth = "0689e8b1-4baa-486a-a2bf-25bbf5bfe884", op = "62eaffd7-47cc-49dc-a736-7c1b0b7efdfa";
    GuildInviteAcceptanceClaim claim;
    ASSERT_TRUE(store->try_claim_acceptance("u", "g", "master", initial.revision, auth, op, now, claim));
    store.reset();
    store = make_redis_stores(ep, prefix)->guild_invite_store;
    ASSERT_TRUE(store->try_get_pending_acceptance("u", auth, op, claim));
    EXPECT_EQ(claim.invite_revision, initial.revision);
    EXPECT_FALSE(store->try_remove_exact("u", "g", "master", initial.revision));
    EXPECT_TRUE(store->try_complete_acceptance(claim));
}
} // namespace
} // namespace seamless::gateway


namespace seamless::gateway {
TEST(Stores, LuaSharesDeadlineAndNeverReplaysUnknownWrites) {
    const char *proxy = std::getenv("GW_STORES_DELAY_PROXY");
    const char *file = std::getenv("GW_STORES_DELAY_FILE");
    const char *direct = std::getenv("GW_STORES_DEDICATED_REDIS");
    if (!proxy || !file || !direct) GTEST_SKIP() << "Use compare/stores/errors.sh with its private Redis proxy";
    struct SlowCommands {
        const char *path;
        explicit SlowCommands(const char *file) : path(file) { std::ofstream flag(path); }
        ~SlowCommands() { std::filesystem::remove(path); }
    };
    store_detail::RedisSocket observer(direct);
    constexpr auto script = "return redis.call('INCR',KEYS[1])";
    const auto config = std::string(proxy) + ",syncTimeout=1000";
    for (std::string scenario : {"cold", "noscript", "batch", "coldbatch", "flushedbatch"}) {
        SCOPED_TRACE(scenario);
        const auto key = "deadline-" + common::make_guid().value();
        store_detail::Connection db(config);
        if (scenario != "cold" && scenario != "coldbatch") {
            ASSERT_EQ(db.eval(script, {key}, {})->integer, 1);
        }
        if (scenario == "noscript" || scenario == "flushedbatch") observer.command({"SCRIPT", "FLUSH", "SYNC"});
        const std::map<std::string,int> counts{{"cold",1},{"noscript",2},{"batch",5},{"coldbatch",4},{"flushedbatch",3}};
        const int applied = counts.at(scenario);
        if (scenario.ends_with("batch")) std::this_thread::sleep_for(150ms); // Away from the heartbeat boundary.
        {
            SlowCommands slow(file);
            const auto started = std::chrono::steady_clock::now();
            if (scenario.ends_with("batch")) {
                std::vector<bool> expected(4);
                expected[0] = scenario != "flushedbatch";
                expected[1] = scenario == "batch";
                EXPECT_EQ(db.eval_batch(script, {key}, std::vector<store_detail::Words>(4)),
                          expected);
            } else {
                EXPECT_THROW(db.eval(script, {key}, {}), StoreRedisTimeout);
                auto elapsed = std::chrono::steady_clock::now() - started;
                if (scenario == "cold") { EXPECT_GE(elapsed, 950ms); EXPECT_LT(elapsed, 1400ms); }
                else { EXPECT_GE(elapsed, 1550ms); EXPECT_LT(elapsed, 2100ms); }
            }
            const auto until = started + 8s;
            std::string value;
            do {
                auto r = observer.command({"GET", key});
                if (r->type != REDIS_REPLY_NIL) value = store_detail::scalar(*r);
                if (value == std::to_string(applied)) break;
                std::this_thread::sleep_for(10ms);
            } while (std::chrono::steady_clock::now() < until);
            EXPECT_EQ(value, std::to_string(applied));
        }
        EXPECT_EQ(db.eval(script, {key}, {})->integer, applied+1);
    }
}
}
namespace seamless::gateway {
TEST(Stores, FragmentedReplyUsesOneCommandDeadline) {
    const char *proxy = std::getenv("GW_STORES_DELAY_PROXY");
    const char *flag = std::getenv("GW_STORES_DELAY_FILE");
    if (!proxy || !flag) GTEST_SKIP() << "Requires the private delay proxy";
    store_detail::Connection db(std::string(proxy) + ",syncTimeout=1000");
    auto key = "fragment-" + common::make_guid().value();
    const std::string value(256,'x');
    db.command({"SET",key,value});
    const auto fragments = std::string(flag) + ".fragments";
    std::ofstream(fragments).close();
    EXPECT_THROW(db.command({"GET",key}), StoreRedisTimeout);
    std::filesystem::remove(fragments);
    EXPECT_EQ(store_detail::scalar(*db.command({"GET",key})),value);
}
}
