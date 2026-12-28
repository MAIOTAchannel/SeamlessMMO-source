#include "test_peer.hpp"
#include <seamless/gateway/recovery_lease.hpp>
#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/recovery_completed_event.hpp>
using seamless::test_support::test_peer;
#include <seamless/gateway/event_policy.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/recovery_event.hpp>
#include <packets.hpp>
#include <gtest/gtest.h>
#include <thread>

namespace seamless::gateway {
TEST(DisconnectBurst, ActiveAdmissionsUserIndexPreservesUniquenessAndReplacement) {
    ActiveAdmissions admissions;
    ActiveAdmissionSnapshot first{};
    first.user_id="alice"; first.session_id="session-1"; first.placement_id="placement-1";
    admissions.set(first);
    ASSERT_TRUE(admissions.has_user("alice"));
    ASSERT_TRUE(admissions.unique_for_user("alice"));
    ActiveAdmissionSnapshot second=first;
    second.session_id="session-2"; second.placement_id="placement-2";
    admissions.set(second);
    EXPECT_FALSE(admissions.unique_for_user("alice"));
    admissions.erase("placement-1");
    ASSERT_TRUE(admissions.unique_for_user("alice"));
    EXPECT_EQ(admissions.unique_for_user("alice")->placement_id,"placement-2");
    second.user_id="bob"; admissions.set(second);
    EXPECT_FALSE(admissions.has_user("alice"));
    ASSERT_TRUE(admissions.unique_for_user("bob"));
    admissions.erase("placement-2");
    EXPECT_FALSE(admissions.has_user("bob"));
}

TEST(RecoveryEvent, SocketRefusesTerminalImmediatelyAfterDisconnect) {
    using namespace std::chrono_literals;
    auto policy = std::make_shared<EventPolicy>(1, 1);
    lnl::Settings settings;
    settings.channel_three_policy = policy;
    lnl::NetManager server, client(settings);
    ASSERT_TRUE(server.start(0, true));
    ASSERT_TRUE(client.start(0, true));
    auto peer = client.connect("::1", server.local_port(), "key");
    ASSERT_TRUE(peer);
    bool connected = false;
    const auto deadline = std::chrono::steady_clock::now() + 5s;
    while (!connected && std::chrono::steady_clock::now() < deadline) {
        server.poll_events([&](const lnl::Event &event) {
            if (event.type == lnl::EventType::request) {
                EXPECT_TRUE(server.accept_if_key(event, "key"));
            }
        });
        client.poll_events([&](const lnl::Event &event) {
            if (event.type == lnl::EventType::connected)
                connected = true;
        });
        std::this_thread::sleep_for(2ms);
    }
    ASSERT_TRUE(connected);
    ASSERT_TRUE(policy->prepare(*peer));
    ASSERT_TRUE(client.activate_channel_three(*peer));
    ASSERT_TRUE(policy->publish(*peer));
    struct NetworkSink final : SendPort {
        lnl::NetManager &client;
        explicit NetworkSink(lnl::NetManager &manager) : client(manager) {}
        bool enqueue(PeerKey key, lnl::View data, unsigned channel, lnl::DeliveryMethod method) override {
            return client.send(key.peer, data, channel, method);
        }
        void flush() override {}
    } sink(client);
    Ports ports(sink);
    unsigned queue_queries{};
    ports.reliable_queue = [&](PeerKey, unsigned, bool) { ++queue_queries; return 0u; };
    PeerKey key{SocketSide::zone, *peer, 1};
    netpacket::packets::ZoneProgressEventTerminal2Packet packet;
    packet.protocol_version = 2;
    packet.attempt_id = packet.event_id = packet.placement_id = "00000000-0000-0000-0000-000000000014";
    packet.runtime_generation = packet.event_sequence = packet.fencing_token = 1;
    packet.event_kind = "ZoneVisited";
    packet.outcome = "NoChange";
    packet.saved_bytes_sha256.assign(64, 'a');
    EXPECT_FALSE(send_zone_event(ports, key, packet));
    ports.zone_event_capability_current = [](PeerKey) { return false; };
    EXPECT_FALSE(send_zone_event(ports, key, packet));
    EXPECT_EQ(queue_queries, 0u);
    ports.zone_event_capability_current = [&](PeerKey candidate) { return policy->is_current(candidate.peer); };
    ASSERT_TRUE(send_zone_event(ports, key, packet));
    ASSERT_TRUE(client.disconnect(*peer));
    EXPECT_FALSE(send_zone_event(ports, key, packet));
}
}
namespace seamless::gateway {
TEST(RecoveryEvent, LeaseAndProgressShareDeadlineAndRetryOnlyAfterDrainingCompletion) {
    using namespace std::chrono_literals;
    using SteadyClock = std::chrono::steady_clock;
    using namespace netpacket::packets;
    for (bool expire_in_lease : {false,true}) {
        SCOPED_TRACE(expire_in_lease);
        struct Sink : SendPort {
            unsigned terminals{};
            bool enqueue(PeerKey,lnl::View bytes,unsigned channel,lnl::DeliveryMethod) override {
                netpacket::NetPacketProcessor decoder;
                decoder.subscribe<ZoneProgressEventTerminal2Packet>([&](const auto &p) {
                    EXPECT_EQ(channel,3u);
                    EXPECT_EQ(p.outcome,"PlacementInactive");
                    ++terminals;
                });
                netpacket::NetDataReader reader(bytes);
                return decoder.read_all_packets(reader)==netpacket::ReadResult::ok;
            }
            void flush() override {}
        } sink;
        const std::string event_id="11111111-1111-1111-1111-111111111111";
        std::atomic<int> validations{}, posts{};
        common::HttpServer service;
        service.route(common::http::verb::post,"/internal/zone-outbox-leases/validate",[&](const auto &,const auto &) {
            if (++validations==1) std::this_thread::sleep_for(expire_in_lease ? 3700ms : 2000ms);
            return common::response(common::http::status::ok,R"({"Outcome":"Valid","FencingToken":"4","ExpiresUnixMilliseconds":253402300799999})","application/json");
        });
        service.route(common::http::verb::post,"/api/progress/events",[&](const auto &,const auto &) {
            if (++posts==1 && !expire_in_lease) std::this_thread::sleep_for(1700ms);
            return common::response(common::http::status::ok,R"({"Outcome":"PlacementInactive","Recorded":true,"EventId":"11111111-1111-1111-1111-111111111111","ProgressRevision":0,"ChangedDomains":[],"Player":null,"Message":""})","application/json");
        });
        Options options;
        options.max_zones=options.max_placements=1;
        options.progress_address=options.zone_manager_address="http://127.0.0.1:"+std::to_string(service.start());
        Ports p(sink,options);
        NormalProgressHttp http(options.progress_address,"test",1s,3s,1,0,[](auto,auto){ADD_FAILURE();});
        create_gather_permits(p,http,{});
        register_outbox_validation(p);
        register_event_bridge(p);
        p.start();
        auto zone=std::make_shared<ZoneConnection>();
        zone->zone_id=1;zone->zone_name="forest";zone->zone_manager_id="zone-a";zone->zone_generation=3;
        zone->host_generation=p.state.generation;zone->connection_attempt=1;zone->registration_reference[0]=std::byte{1};
        zone->peer={SocketSide::zone,test_peer(83),1};
        p.state.zones.publish_registration({"localhost",12345},zone);
        p.peer_is_connected=p.zone_event_capability_current=[](PeerKey){return true;};
        p.reliable_queue=[](auto,auto,auto){return 0u;};
        gameshared::ZoneProgressEvent env;
        env.kind=gameshared::ZoneProgressEventKind::enemy_killed;env.enemy_id="wolf";env.event_id=event_id;
        env.user_id="alice";env.zone_id=zone->zone_manager_id;env.session_epoch=1;env.event_sequence=1;
        env.placement_id="22222222-2222-2222-2222-222222222222";
        auto encoded=gameshared::encode_zone_progress_event(env);
        ASSERT_TRUE(encoded);
        ZoneProgressEventRequest2Packet req;
        req.protocol_version=2;req.attempt_id=event_id;req.holder_id.assign(32,'1');req.request_id.assign(32,'2');
        req.zone_id=env.zone_id;req.placement_id=env.placement_id;req.mode="Active";req.user_id=env.user_id;
        req.session_epoch=1;req.runtime_generation=3;req.fencing_token=4;req.expires_unix_milliseconds=253402300799999;
        req.saved_bytes.assign(encoded->begin(),encoded->end());
        ActiveAdmissionSnapshot active;
        active.placement_id=env.placement_id;active.user_id=env.user_id;active.session_epoch=1;
        active.zone_id=env.zone_id;active.zone_name=zone->zone_name;active.zone_generation=3;
        admission_ledger(p)->active.set(active);
        netpacket::NetDataWriter writer;
        write_packet_or_throw(writer,req);
        auto submit=[&] { EXPECT_EQ(p.receive({zone->peer,3,lnl::DeliveryMethod::reliable_ordered},writer.bytes()),netpacket::ReadResult::ok); };
        auto start=SteadyClock::now();
        submit();
        std::this_thread::sleep_until(start+3300ms);
        submit(); // Expired completion still owns the placement until drained.
        EXPECT_EQ(validations,1);
        EXPECT_EQ(posts,expire_in_lease ? 0 : 1);
        p.run(Stage::zone_event_completion);
        EXPECT_EQ(sink.terminals,0u);
        submit();
        while (!sink.terminals && SteadyClock::now()<start+6s) {
            p.run(Stage::zone_event_completion);
            std::this_thread::sleep_for(5ms);
        }
        EXPECT_EQ(validations,2);
        EXPECT_EQ(posts,expire_in_lease ? 1 : 2);
        EXPECT_EQ(sink.terminals,1u);
        p.stop();service.stop();service.wait_for_handlers();
    }
}
}
