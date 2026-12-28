#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/session_entity_id.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/transport.hpp>
#include <packets.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
namespace session_test {
extern std::vector<std::string> admission_calls;
extern bool accept_admission;
extern std::shared_ptr<GatewaySession> staged;
}
namespace {
using namespace netpacket::packets;
struct SessionSink final : SendPort {
    lnl::Bytes bytes;
    std::function<void(PeerKey)> on_enqueue;
    bool enqueue(PeerKey peer, lnl::View data, unsigned channel, lnl::DeliveryMethod delivery) override {
        EXPECT_EQ(channel, 1u);
        EXPECT_EQ(delivery, lnl::DeliveryMethod::reliable_ordered);
        bytes.assign(data.begin(), data.end());
        if (on_enqueue)
            on_enqueue(peer);
        return true;
    }
    void flush() override {}
};
TEST(SessionPackets, DisconnectNotifiesZoneWhileClientLinkStillExists) {
    using namespace std::chrono_literals;
    SessionSink sink;
    Transport transport("session-test");
    Ports ports(sink);
    transport.bind(ports);
    register_session(ports);
    transport.start(0, 0);
    PeerKey zone{SocketSide::zone, test_peer(17), 1};
    std::optional<PeerKey> client_key;
    auto successor = std::make_shared<GatewaySession>();
    successor->session_id = "test-session";
    ports.peer_events.push_back([&](PeerKey peer, const lnl::Event &event) {
        if (event.type != lnl::EventType::connected)
            return;
        client_key = peer;
        auto session = std::make_shared<GatewaySession>();
        session->session_id = "test-session";
        session->client_peer = peer;
        session->zone_peer = zone;
        session->retiring_zone_peer = zone;
        ports.state.sessions.publish_session(session);
        ports.state.peers.link(peer, zone);
        for (const auto &reference : {session, successor}) {
            PendingJoin pending;
            pending.session.session_id = reference->session_id;
            pending.session_reference = reference;
            ports.state.routes.handoffs[zone].push_back(pending);
        }
    });
    unsigned notifications{};
    sink.on_enqueue = [&](PeerKey target) {
        EXPECT_EQ(target, zone);
        EXPECT_EQ(ports.state.peers.peers(*client_key).size(), 1u);
        ++notifications;
    };
    lnl::Settings settings;
    settings.channels_count = 3;
    lnl::NetManager client(settings);
    ASSERT_TRUE(client.start(0));
    auto peer = client.connect("127.0.0.1", transport.local_port(SocketSide::client), "session-test");
    ASSERT_TRUE(peer);
    bool connected{};
    auto pump = [&](auto done) {
        auto until = std::chrono::steady_clock::now() + 5s;
        while (!done() && std::chrono::steady_clock::now() < until) {
            transport.poll(SocketSide::client, ports);
            transport.flush();
            client.trigger_update();
            client.poll_events([&](const auto &event) {
                if (event.type == lnl::EventType::connected) connected = true;
            });
            std::this_thread::sleep_for(1ms);
        }
        return done();
    };
    ASSERT_TRUE(pump([&] { return connected && client_key.has_value(); }));
    ASSERT_TRUE(client.disconnect(*peer));
    ASSERT_TRUE(pump([&] { return notifications != 0; }));
    EXPECT_EQ(notifications, 1u);
    EXPECT_TRUE(ports.state.peers.peers(*client_key).empty());
    EXPECT_EQ(ports.state.sessions.find_by_client(*client_key), nullptr);
    const auto &remaining = ports.state.routes.handoffs.at(zone);
    ASSERT_EQ(remaining.size(), 1u);
    EXPECT_EQ(remaining.front().session_reference.lock(), successor);
}
TEST(SessionPackets, TerminateStaleReferenceRemovesBindingAndPreservesCurrentSession) {
    SessionSink sink;
    Ports ports(sink);
    register_session(ports);
    auto previous = std::make_shared<GatewaySession>();
    previous->session_id = "session";
    auto current = std::make_shared<GatewaySession>();
    current->session_id = previous->session_id;
    ports.state.sessions.publish_session(current);
    ports.state.sessions.gameplay_bindings.try_emplace(current->session_id);
    session_test::admission_calls.clear();
    terminate_session(ports, previous);
    EXPECT_EQ(ports.state.sessions.find_by_id(current->session_id), current.get());
    EXPECT_EQ(ports.state.sessions.find_by_client(current->client_peer), current.get());
    EXPECT_FALSE(ports.state.sessions.gameplay_bindings.contains(current->session_id));
    EXPECT_EQ(session_test::admission_calls, (std::vector<std::string>{"CancelSession", "CancelCommands", "RevokePermit", "ForgetAdventure", "RemoveSkill", "Disconnect"}));
}

TEST(SessionPackets, ReplacementCanRestartWithPreviousStageStillRetained) {
    SessionSink sink;
    Ports ports(sink);
    register_session(ports);
    PendingNormalReplacement replacement{};
    replacement.incoming.user_id = "user";
    replacement.incoming.auth_session_id = "session";
    ASSERT_TRUE(try_start_normal_replacement_admission(ports, replacement));
    auto original = replacement.staged;
    ASSERT_TRUE(replacement.admission_started);
    EXPECT_TRUE(try_start_normal_replacement_admission(ports, replacement));
    EXPECT_EQ(original, replacement.staged);
    replacement.admission_started = false;
    session_test::accept_admission = false;
    EXPECT_FALSE(try_start_normal_replacement_admission(ports, replacement));
    EXPECT_FALSE(replacement.admission_started);
    EXPECT_EQ(original, replacement.staged);
    session_test::accept_admission = true;
    ASSERT_TRUE(try_start_normal_replacement_admission(ports, replacement));
    EXPECT_NE(original, replacement.staged);
    EXPECT_TRUE(replacement.admission_started);
    session_test::staged.reset();
}

TEST(SessionPackets, AssignedHellosHaveCSharpRejections) {
    SessionSink sink;
    Ports ports(sink);
    register_session(ports);
    for (auto side : {SocketSide::client, SocketSide::zone}) {
        PacketSource source{{side, test_peer(2), 1}, 1, lnl::DeliveryMethod::reliable_ordered};
        auto check = [&](const auto &hello, std::string reason) {
            netpacket::NetDataWriter request, expected;
            EXPECT_TRUE(netpacket::NetPacketProcessor::write(request, hello));
            EXPECT_TRUE(netpacket::NetPacketProcessor::write(expected, SessionRejectedPacket{reason}));
            sink.bytes.clear();
            EXPECT_EQ(ports.receive(source, request.bytes()), netpacket::ReadResult::ok);
            EXPECT_TRUE(std::ranges::equal(sink.bytes, expected.bytes()));
        };
        check(SessionHelloTradePacket{}, "ProtocolMismatch: trade proof mode is not enabled.");
        check(SessionHello2Packet{}, "ProtocolMismatch");
        SessionHello2Packet bad;
        bad.protocol_version = 2;
        bad.auth_token = "bad";
        check(bad, "Invalid remote authentication.");
        if (side == SocketSide::client)
            check(SessionHelloPacket{}, "ProtocolMismatch");
        else {
            bool disconnected = false;
            ports.disconnect = [&](PeerKey peer) { disconnected = peer == source.peer; return true; };
            netpacket::NetDataWriter request;
            ASSERT_TRUE(netpacket::NetPacketProcessor::write(request, SessionHelloPacket{}));
            EXPECT_EQ(ports.receive(source, request.bytes()), netpacket::ReadResult::ok);
            EXPECT_TRUE(disconnected);
        }
    }
}
TEST(SessionEntityId, ResumeOwnSequenceAndIgnoreForeignIds) {
    GatewayEntityIdGenerator ids("gateway-0", {});
    EXPECT_EQ(ids.next("party"), "party-gateway-0-0-1");
    ids.observe_existing_id("guild", "guild-gateway-1-0-99");
    ids.observe_existing_id("guild", "guild-gateway-0-0-17");
    EXPECT_EQ(ids.next("guild"), "guild-gateway-0-0-18");
}
TEST(SessionPackets, ReplacementRequiresConnectedPeerIncarnation) {
    SessionSink sink;
    Ports ports(sink);
    auto zone = std::make_shared<ZoneConnection>();
    zone->zone_id = 1;
    zone->zone_manager_id = "manager";
    zone->zone_name = "home";
    zone->zone_generation = 1;
    zone->host_generation = static_cast<std::int64_t>(ports.state.generation);
    zone->connection_attempt = 1;
    zone->registration_reference[0] = std::byte{1};
    zone->peer = {SocketSide::zone, test_peer(9), 4};
    ports.state.zones.publish_registration({"127.0.0.1", 9001}, zone);
    EXPECT_FALSE(is_current_zone_registration(ports, *zone));
    auto live = zone->peer;
    ports.peer_is_connected = [&](PeerKey key) { return key == live; };
    EXPECT_TRUE(is_current_zone_registration(ports, *zone));
    ++live.incarnation;
    EXPECT_FALSE(is_current_zone_registration(ports, *zone));
}
TEST(SessionDirectory, ReusesRemovedEntryBeforeLaterLiveSessions) {
    SessionTable table;
    for (std::string id : {"a", "b", "c"}) {
        if (id == "c") {
            ASSERT_TRUE(table.unregister_id("a"));
        }
        auto session = std::make_shared<GatewaySession>();
        session->session_id = id;
        table.register_id(session);
    }
    std::vector<std::string> ids;
    for (auto &session : table.entries())
        ids.push_back(session.session_id);
    EXPECT_EQ(ids, (std::vector<std::string>{"c","b"}));
}
TEST(SessionPackets, ValidRemoteHelloCancelsPriorAdmissionBeforeRegister) {
    using namespace std::chrono_literals;
    SessionSink sink;
    Options options;
    options.auth_secret = "session-unit-test-key";
    Ports ports(sink, options);
    register_session(ports);
    auto token = common::issue_auth_token(common::AuthTokenVersion::v3, "user", "display",
        "48c8e98a-f305-4c9b-b4cb-6f3007a32df1", ports.clock.utc(), 1h, options.auth_secret);
    ASSERT_TRUE(token);
    SessionHello2Packet packet;
    packet.protocol_version = 2;
    packet.auth_token = *token;
    packet.user_id = "user";
    packet.initial_zone_id = 12;
    packet.initial_zone_name = "home";
    netpacket::NetDataWriter writer;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, packet));
    session_test::admission_calls.clear();
    session_test::staged.reset();
    PeerKey peer{SocketSide::client, test_peer(2), 1};
    ASSERT_EQ(ports.receive({peer,1,lnl::DeliveryMethod::reliable_ordered}, writer.bytes()), netpacket::ReadResult::ok);
    EXPECT_EQ(session_test::admission_calls, (std::vector<std::string>{"CancelPeer","CancelAuthSession","Catalog","TryBeginHello"}));
    ASSERT_TRUE(session_test::staged);
    EXPECT_EQ(session_test::staged->client_peer, peer);
    EXPECT_EQ(session_test::staged->display_name, "display");
    EXPECT_EQ(session_test::staged->remote_initial_zone_id, 12);
    EXPECT_EQ(session_test::staged->remote_initial_zone_name, "home");
    EXPECT_TRUE(sink.bytes.empty());
    EXPECT_EQ(ports.state.sessions.client_count(), 0u);
    session_test::staged.reset();
}
TEST(SessionOwnership, ReleaseFromSupersededOwnerPreservesNewLeaseAndPresence) {
    using namespace std::chrono_literals;
    SessionSink sink;
    Options first, second;
    first.gateway_id = "first";
    second.gateway_id = "second";
    Ports a(sink, first), b(sink, second);
    auto memory = make_in_memory_stores();
    install_stores(a, memory);
    install_stores(b, memory);
    GatewaySession old, current;
    current.user_id = old.user_id = "user";
    current.session_id = old.session_id = "session";
    auto now = a.clock.utc();
    SessionOwnership owner;
    ASSERT_TRUE(memory->session_owners->try_acquire(old.session_id, first.gateway_id, -1,
        now - 60s, 30s, owner));
    old.ownership_fencing_token = owner.fencing_token;
    ASSERT_TRUE(acquire_session_ownership(b, current));
    ASSERT_GT(current.ownership_fencing_token, old.ownership_fencing_token);
    ASSERT_TRUE(try_upsert_presence_immediate(b, current, now));
    release_session_ownership(a, old);
    EXPECT_EQ(old.ownership_fencing_token, 0);
    EXPECT_EQ(lookup_session_ownership_safe(b, current.session_id, now).status, SessionOwnershipStatus::owned_by_self);
    PlayerPresence value;
    ASSERT_TRUE(try_get_presence_safe(b, current.user_id, now, value));
    EXPECT_EQ(value.fencing_token, current.ownership_fencing_token);
    release_session_ownership(b, current);
    EXPECT_FALSE(try_get_presence_safe(b, current.user_id, now, value));
}
TEST(SessionOwnership, DeferredPresenceUsesCurrentZoneAndDiscardsStaleFence) {
    SessionSink sink;
    Options options;
    options.gateway_id = "gateway";
    Ports ports(sink, options);
    register_session(ports);
    install_stores(ports, make_in_memory_stores());
    auto session = std::make_shared<GatewaySession>();
    session->user_id = "user";
    session->session_id = "session";
    ASSERT_TRUE(acquire_session_ownership(ports, *session));
    ports.state.sessions.publish_session(session);
    auto now = ports.clock.utc();
    PlayerPresence value;
    ports.state.sends.begin();
    queue_presence_refresh_after_commit(ports, session, now);
    EXPECT_FALSE(try_get_presence_safe(ports, "user", now, value));
    session->current_zone_name = "after";
    ports.state.sends.commit(sink);
    ASSERT_TRUE(try_get_presence_safe(ports, "user", now, value));
    EXPECT_EQ(value.zone_name, "after");
    ports.state.sends.begin();
    queue_presence_refresh_after_commit(ports, session, now);
    session->current_zone_name = "stale";
    ++session->ownership_fencing_token;
    ports.state.sends.commit(sink);
    ASSERT_TRUE(try_get_presence_safe(ports, "user", now, value));
    EXPECT_EQ(value.zone_name, "after");
    EXPECT_EQ(ports.state.sessions.find_by_id("session"), session.get());
}
} // namespace
} // namespace seamless::gateway
