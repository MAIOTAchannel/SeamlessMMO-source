#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/gameshared_handoff.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress_snapshot.hpp>
#include <seamless/gateway/stores.hpp>
#include <gtest/gtest.h>
#include <packets.hpp>
#include <utility>

namespace seamless::gateway {
namespace {
using namespace netpacket::packets;
namespace town = NetworkPackets::StarterTown;
using namespace std::chrono_literals;
struct TestClock final : Clock {
    common::AuthTime now{};
    common::AuthTime utc() const override { return now; }
    std::chrono::steady_clock::time_point monotonic() const override { return {}; }
};
struct GameSink final : SendPort {
    std::vector<Frame> frames;
    bool fail_permit{};
    bool enqueue(PeerKey peer, lnl::View body, unsigned channel, lnl::DeliveryMethod delivery) override {
        if (fail_permit) {
            netpacket::NetPacketProcessor processor;
            bool is_permit = false;
            processor.subscribe<AdventureOperationPermitPacket>([&](const auto &) { is_permit = true; });
            netpacket::NetDataReader reader(body);
            processor.read_all_packets(reader);
            if (is_permit) return false;
        }
        frames.push_back({peer, {body.begin(), body.end()}, channel, delivery});
        return true;
    }
    void flush() override {}
};
class GameRoutes : public ::testing::Test {
protected:
    TestClock clock;
    GameSink sink;
    PeerKey client{SocketSide::client, test_peer(4), 1}, peer{SocketSide::zone, test_peer(9), 1};
    Ports ports{sink, read_options_for_test(), &clock};
    std::shared_ptr<GatewaySession> session = std::make_shared<GatewaySession>();
    static Options read_options_for_test() {
        Options o;
        o.gateway_id = "gateway";
        o.skill_catalog = "skills.json";
        o.quest_catalog = "quests.json";
        o.item_catalog = "items.json";
        return o;
    }
    void publish_zone() {
        auto zone = std::make_shared<ZoneConnection>();
        zone->zone_id = 21;
        zone->zone_name = "StarterTown";
        zone->zone_manager_id = "manager";
        zone->zone_generation = 1;
        zone->connection_attempt = 1;
        zone->registration_reference[0] = std::byte{1};
        zone->boot_lifecycle_id = "boot";
        zone->peer = peer;
        ports.state.zones.publish_registration({"localhost", 9001}, zone);
    }
    void SetUp() override {
        register_gameshared(ports);
        ports.start();
        ports.peer_is_connected = [](PeerKey) { return true; };
        publish_zone();
        session->session_id = "session";
        session->client_peer = client;
        session->user_id = "user";
        session->zone_peer = peer;
        session->current_zone_id = 21;
        session->current_zone_name = "StarterTown";
        session->current_zone_manager_id = "manager";
        session->current_zone_binding_nonce = "binding";
        auto player = std::make_shared<PlayerSnapshot>();
        player->fields["Status"] = boost::json::object{{"Level", 1}};
        session->remote_progress_snapshot = player;
        ports.state.sessions.publish_session(session);
    }
    template<class Packet> void receive(PeerKey src, const Packet &p) {
        netpacket::NetDataWriter w;
        ASSERT_TRUE(netpacket::NetPacketProcessor::write(w, p));
        ASSERT_EQ(ports.receive({src, 1, lnl::DeliveryMethod::reliable_ordered}, w.bytes()), netpacket::ReadResult::ok);
    }
    template<class Packet> std::optional<Packet> last_packet(PeerKey recipient) {
        if (sink.frames.empty() || sink.frames.back().peer != recipient) return {};
        std::optional<Packet> out;
        netpacket::NetPacketProcessor processor;
        processor.subscribe<Packet>([&](const Packet &p) { out = p; });
        netpacket::NetDataReader reader(sink.frames.back().payload);
        if (processor.read_all_packets(reader) != netpacket::ReadResult::ok) return {};
        return out;
    }
};

TEST_F(GameRoutes, CatalogsMatchThePublishedDotnetAdmissionFingerprint) {
    auto catalog = current_progress_catalog(ports);
    ASSERT_TRUE(catalog);
    EXPECT_EQ(catalog->first, 1);
    EXPECT_EQ(catalog->second, "89186AF147139ED156611347E25F10FA9709D07995727CD78E1D1F0ABCA48C9B");
    auto vitals = resolve_vitals(ports, session->user_id);
    EXPECT_EQ(vitals.current_health, 100);
    EXPECT_EQ(vitals.max_health, 100);
    EXPECT_EQ(vitals.current_mana, 50);
    EXPECT_EQ(vitals.max_mana, 50);
    EXPECT_EQ(vitals.character_class, 0);
}

TEST(GatewayEmptyCatalogs, MissingFilesInstallEmptyBundleUntilStop) {
    GameSink sink;
    Options options;
    options.item_catalog = options.quest_catalog = options.skill_catalog = "missing-gameshared-test-catalog";
    Ports ports{sink, options};
    register_gameshared(ports);
    EXPECT_FALSE(current_progress_catalog(ports));
    ports.start();
    auto bundle = current_progress_catalog(ports);
    ASSERT_TRUE(bundle);
    EXPECT_EQ(bundle->first, 0);
    EXPECT_EQ(bundle->second, "A87CF82E5FE6E90E020500F954375F564AE4D321A5F14587A83A935A07A8F670");
    ports.stop();
    EXPECT_FALSE(current_progress_catalog(ports));
}

TEST_F(GameRoutes, EveryAssignedControlPacketIsRegisteredOnBothSockets) {
    for (auto side : {SocketSide::client, SocketSide::zone}) {
        PeerKey unknown{side, test_peer(81), 2};
        receive(unknown, QuestKillEventPacket{}); // C# registration 939
        receive(unknown, PlayerVitalsReportPacket{}); // C# registration 940
        receive(unknown, CharacterClassChangeRequestPacket{}); // C# registration 941
        receive(unknown, QuestAcceptRequestPacket{}); // C# registration 942
        receive(unknown, QuestAbandonRequestPacket{}); // C# registration 943
        receive(unknown, QuestClaimRequestPacket{}); // C# registration 944
        receive(unknown, InventoryUseRequestPacket{}); // C# registration 951
        receive(unknown, InventoryDiscardRequestPacket{}); // C# registration 952
        receive(unknown, CraftRequestPacket{}); // C# registration 953
        receive(unknown, GatherRequestPacket{}); // C# registration 954
        receive(unknown, town::StarterTownServiceEnterRequestPacket{}); // C# registration 955
        receive(unknown, town::StarterTownServiceValidateResultPacket{}); // C# registration 956
        receive(unknown, EquipmentEquipRequestPacket{}); // C# registration 957
        receive(unknown, EquipmentUnequipRequestPacket{}); // C# registration 958
        receive(unknown, AdventureInteractionRequestPacket{}); // C# registration 959
        receive(unknown, AdventureZoneInteractionResultPacket{}); // C# registration 960
        receive(unknown, AdventureOperationPermitRefreshRequestPacket{}); // C# registration 961
        receive(unknown, PlayerEntityBindingPacket{}); // C# registration 962
        receive(unknown, PlayerEntityBinding2Packet{}); // C# registration 963
        receive(unknown, DevelopmentScenarioCommandRequestPacket{}); // C# registration 964
        receive(unknown, DevelopmentProgressProbeRequestPacket{}); // C# registration 965
        receive(unknown, ShopBuyRequestPacket{}); // C# registration 969
        receive(unknown, ShopSellRequestPacket{}); // C# registration 970
        receive(unknown, SkillUseRequestPacket{}); // C# registration 971
        receive(unknown, ExecuteSkillResultPacket{}); // C# registration 972
        receive(unknown, SkillLoadoutAssignRequestPacket{}); // C# registration 973
        receive(unknown, SkillUnlockRequestPacket{}); // C# registration 974
    }
    EXPECT_TRUE(sink.frames.empty());
}

TEST_F(GameRoutes, MatchingZoneResultStartsSkillCooldown) {
    receive(client, SkillUseRequestPacket{"skill_power_strike"});
    auto execute = last_packet<ExecuteSkillPacket>(peer);
    ASSERT_TRUE(execute);
    EXPECT_EQ(execute->attack, 10);
    EXPECT_EQ(execute->max_health, 100);
    ExecuteSkillResultPacket result;
    result.session_id = session->session_id;
    result.execution_id = execute->execution_id;
    result.skill_id = execute->skill_id;
    result.success = true;
    sink.frames.clear();
    receive(client, result);
    EXPECT_TRUE(sink.frames.empty());
    receive(peer, result);
    auto update = last_packet<SkillStatePacket>(client);
    ASSERT_TRUE(update);
    EXPECT_GT(update->remaining_cooldown_seconds, 0);
    sink.frames.clear();
    receive(client, SkillUseRequestPacket{result.skill_id});
    EXPECT_TRUE(sink.frames.empty());
    remove_skill_execution_session(ports, session->session_id);
    receive(client, SkillUseRequestPacket{result.skill_id});
    EXPECT_TRUE(sink.frames.empty()); // The user's committed cooldown survives session cleanup.
    clock.now += 10min;
    receive(client, SkillUseRequestPacket{result.skill_id});
    auto pending = last_packet<ExecuteSkillPacket>(peer);
    ASSERT_TRUE(pending);
    bool complete = true;
    ASSERT_TRUE(begin_skill_drain(ports, session->session_id, clock.now, complete));
    EXPECT_FALSE(complete);
    remove_skill_execution_session(ports, session->session_id);
    sink.frames.clear();
    result.execution_id = pending->execution_id;
    receive(peer, result);
    EXPECT_TRUE(sink.frames.empty());
    receive(client, SkillUseRequestPacket{result.skill_id});
    ASSERT_TRUE(last_packet<ExecuteSkillPacket>(peer));
}

TEST_F(GameRoutes, AdventurePermitRefreshReplaysReplacementAndFencesOwnership) {
    ports.stores = make_in_memory_stores();
    SessionOwnership owner;
    ASSERT_TRUE(ports.stores->session_owners->try_acquire(session->session_id, ports.config.gateway_id, 21,
                clock.now, 1h, owner));
    session->ownership_fencing_token = owner.fencing_token;
    ports.state.zones.find_by_peer(peer)->is_adventure_mode = true;
    session->is_initial_zone_ready = true;
    session->is_initial_full_sync_sent = true;
    ports.binding_permit(*session);
    auto initial = last_packet<AdventureOperationPermitPacket>(client);
    ASSERT_TRUE(initial);
    ASSERT_TRUE(initial->is_adventure_mode);
    auto token = initial->adventure_operation_permit;
    AdventureOperationPermitRefreshRequestPacket refresh;
    refresh.session_id = session->session_id;
    refresh.zone_instance_id = session->current_zone_manager_id;
    refresh.adventure_operation_permit = token;
    receive(client, refresh);
    auto early = last_packet<AdventureOperationPermitPacket>(client);
    ASSERT_TRUE(early);
    EXPECT_EQ(early->adventure_operation_permit, token);
    clock.now += 18min;
    receive(client, refresh);
    auto replacement = last_packet<AdventureOperationPermitPacket>(client);
    ASSERT_TRUE(replacement);
    EXPECT_NE(replacement->adventure_operation_permit, token);
    EXPECT_EQ(replacement->adventure_permit_epoch, initial->adventure_permit_epoch);
    sink.frames.clear();
    receive(client, refresh);
    auto replay = last_packet<AdventureOperationPermitPacket>(client);
    ASSERT_TRUE(replay);
    EXPECT_EQ(replay->adventure_operation_permit, replacement->adventure_operation_permit);
    AdventureInteractionRequestPacket request;
    request.adventure_operation_permit = replacement->adventure_operation_permit;
    request.session_id = session->session_id;
    request.zone_instance_id = session->current_zone_manager_id;
    request.interaction_execution_id = std::string(32, '0');
    request.operation_sequence = request.command_epoch = request.sequence = 1;
    request.protocol_version = 2;
    request.operation = "Gather";
    request.interaction_kind = 3;
    request.node_id = "trail_grassland_iron_ore_01";
    receive(client, request);
    ASSERT_TRUE(last_packet<AdventureZoneInteractionRequestPacket>(peer));
    session->ownership_fencing_token++;
    receive(client, request);
    auto refused = last_packet<AdventureOperationResultPacket>(client);
    ASSERT_TRUE(refused);
    EXPECT_EQ(refused->result_code, "Rejected");
    EXPECT_EQ(refused->message, "OwnershipLost");
    EXPECT_TRUE(refused->retryable);
    EXPECT_FALSE(refused->sequence_consumed);

    session->ownership_fencing_token = owner.fencing_token;
    clock.now += 20min;
    refresh.adventure_operation_permit = replacement->adventure_operation_permit;
    sink.frames.clear();
    receive(client, refresh);
    auto recovered = last_packet<AdventureOperationPermitPacket>(client);
    ASSERT_TRUE(recovered);
    EXPECT_NE(recovered->adventure_operation_permit, refresh.adventure_operation_permit);
    ASSERT_GT(sink.frames.size(), 1u);
    netpacket::NetPacketProcessor first;
    bool unaccepted_quest = false;
    first.subscribe<QuestStatePacket>([&](const auto &quest) { unaccepted_quest = quest.status == 0; });
    netpacket::NetDataReader reader(sink.frames.front().payload);
    ASSERT_EQ(first.read_all_packets(reader), netpacket::ReadResult::ok);
    EXPECT_TRUE(unaccepted_quest);

    clock.now += 20min;
    refresh.adventure_operation_permit = recovered->adventure_operation_permit;
    sink.fail_permit = true;
    bool disconnected = false;
    ports.disconnect = [&](PeerKey recipient) { disconnected = recipient == client; return true; };
    receive(client, refresh);
    auto rejected = last_packet<SessionRejectedPacket>(client);
    ASSERT_TRUE(rejected);
    EXPECT_EQ(rejected->reason, "Adventure permit recovery requires reconnect.");
    EXPECT_TRUE(disconnected);
}

TEST_F(GameRoutes, TownValidatesRegistrationIdentityAndFiveSecondDeadline) {
    town::StarterTownServiceEnterRequestPacket request{"session", "00000000-0000-0000-0000-000000000000",
        "startertown-service-shop-01", 21, "boot", "binding"};
    auto enter = [&] {
        receive(client, request);
        return last_packet<town::StarterTownServiceValidateRequestPacket>(peer).has_value();
    };
    town::StarterTownServiceValidateResultPacket reply{"session", request.request_id, request.point_id,
        0, 21, "StarterTown", "manager", 1, "boot", "binding", true, ""};
    ASSERT_TRUE(enter());
    publish_zone();
    sink.frames.clear();
    receive(peer, reply);
    EXPECT_TRUE(sink.frames.empty());
    clock.now += 5s;
    ports.run(Stage::starter_town);
    ASSERT_TRUE(enter());
    clock.now += 5s;
    sink.frames.clear();
    receive(peer, reply);
    EXPECT_TRUE(sink.frames.empty());
    ASSERT_TRUE(enter());
    clock.now += 4999ms;
    receive(peer, reply);
    auto accepted = last_packet<town::StarterTownServiceEnterResultPacket>(client);
    ASSERT_TRUE(accepted);
    EXPECT_TRUE(accepted->accepted);
}
}
}
