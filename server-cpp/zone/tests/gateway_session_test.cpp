#include <seamless/zone/skill_combat.hpp>
#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/zone/gateway_session.hpp>
#include <seamless/zone/send_queue_gateway.hpp>
#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/netpacket/packet_processor.hpp>
#include <seamless/zone/durable_admission.hpp>
#include <seamless/zone/outbox_runtime_host.hpp>
#include <seamless/zone/outbox_normal_close.hpp>
#include <seamless/zone/outbox_source_retirement.hpp>
#include <seamless/zone/outbox_gather_permit.hpp>
#include <seamless/common/crypto.hpp>
#include <thread>
#include <gtest/gtest.h>
namespace seamless::zone {
TEST(GatewayPeer, AdventureLayoutChecksOwnershipTransferLifeAndPlanarRadius) {
    wire::AdventureZoneInteractionRequestPacket request;
    request.node_id = "trail_grassland_iron_ore_01";
    request.interaction_kind = 3;
    request.user_id = "user-a";
    request.zone_instance_id = "zone-grassland";
    request.transfer_generation = 4;
    const AdventureNode ore{3, 12, {95, 0, 0}, 2};
    auto verify = [&](std::optional<Vec3> local, bool owns = true, std::optional<int> seq = 4,
                      std::optional<AdventureNode> node = {}, Vec3 origin = {}) {
        return validate_adventure_interaction(request, owns, "user-a", seq, 12, "zone-grassland",
                                              node, local, origin);
    };
    EXPECT_EQ(verify(Vec3{95,0,0}, false), "SessionMismatch");
    EXPECT_EQ(verify(Vec3{}, true, 5), "StaleTransfer");
    EXPECT_EQ(verify(Vec3{}, true, std::nullopt), "StaleTransfer");
    request.zone_instance_id = "zone-village";
    EXPECT_EQ(verify(Vec3{}), "ZoneMismatch");
    request.zone_instance_id = "zone-grassland";
    EXPECT_EQ(verify(Vec3{}), "InvalidNode");
    EXPECT_EQ(verify(std::nullopt, true, 4, ore), "PlayerUnavailable");
    EXPECT_EQ(verify(Vec3{150,0,0}, true, 4, ore), "OutOfRange");
    EXPECT_EQ(verify(Vec3{96.5f,8,0}, true, 4, ore), "Verified");
    EXPECT_EQ(verify(Vec3{97.01f,8,0}, true, 4, ore), "OutOfRange");
    EXPECT_EQ(verify(Vec3{7,8,0}, true, 4, ore, {90,0,0}), "Verified");
}
TEST(GatewayPeer, InterleavedMovementAndJoinFollowWireOrder) {
    using Input = wire::NetworkPackets::Movement::MoveInputPacket;
    lnl::NetManager manager;
    std::vector<int> seen;
    GatewayHooks hooks;
    hooks.live_connection = [](auto) { return true; };
    hooks.register_gameplay = [&](netpacket::NetPacketProcessor& processor, auto) {
        processor.subscribe<Input>([&](const Input& p) { seen.push_back(p.entity_id); });
    };
    hooks.spawn = [&](auto) { seen.push_back(2); };
    wire::ZoneRegister4Packet registration;
    registration.server_secret = "test";
    GatewaySession session(manager, "", registration, {}, hooks);
    session.hello(test_peer(1), {"test"});
    netpacket::NetDataWriter writer;
    Input input;
    input.entity_id = 1;
    wire::ClientJoinPacket join;
    join.session_id = "player";
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, input));
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, join));
    input.entity_id = 3;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, input));
    session.on_peer_event({lnl::EventType::received, test_peer(1), {writer.bytes().begin(), writer.bytes().end()},
                           1, lnl::DeliveryMethod::reliable_ordered});
    EXPECT_EQ(seen, (std::vector<int>{1, 2, 3}));
}
TEST(GatewayPeer, TwoLoopbackGatewaysCanPublishOnlyTheLatestJoin) {
    lnl::NetManager server, first, second;
    ASSERT_TRUE(server.start(0, false));
    ASSERT_TRUE(first.start(0, false));
    ASSERT_TRUE(second.start(0, false));
    std::vector<SpawnRequest> joins;
    unsigned leaves{};
    GatewayHooks hooks;
    hooks.spawn = [&](auto r) { joins.push_back(r); };
    hooks.leave = [&](auto, bool) { ++leaves; };
    wire::ZoneRegister4Packet registration;
    registration.server_secret = "test";
    GatewaySession session(server, "test-key", registration, {}, std::move(hooks));
    auto a = first.connect("127.0.0.1", server.local_port(), "test-key");
    auto b = second.connect("127.0.0.1", server.local_port(), "test-key");
    ASSERT_TRUE(a && b);
    auto wait_for = [&](auto predicate) {
        auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (!predicate() && std::chrono::steady_clock::now() < deadline) {
            session.update(0);
            first.poll_events([](const auto&) {});
            second.poll_events([](const auto&) {});
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
        return predicate();
    };
    ASSERT_TRUE(wait_for([&] { return first.is_connected(*a) && second.is_connected(*b); }));
    wire::ClientJoinPacket join;
    join.session_id = "local";
    netpacket::NetDataWriter writer;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, wire::GatewayHelloPacket{"test"}));
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, join));
    ASSERT_TRUE(first.send(*a, writer.bytes(), 1, lnl::DeliveryMethod::reliable_ordered));
    ASSERT_TRUE(wait_for([&] { return joins.size() == 1; }));
    ASSERT_TRUE(second.send(*b, writer.bytes(), 1, lnl::DeliveryMethod::reliable_ordered));
    ASSERT_TRUE(wait_for([&] { return joins.size() == 2; }));
    auto first_capability = session.trusted_connection(joins[0].peer);
    ASSERT_TRUE(first.disconnect(*a));
    ASSERT_TRUE(wait_for([&] { return !first_capability->current(); }));
    EXPECT_FALSE(session.bind_spawn(joins[0], {10}));
    ASSERT_TRUE(session.bind_spawn(joins[1], {20}));
    EXPECT_EQ(leaves, 0u);
    netpacket::NetDataWriter replacement;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(replacement,join));
    ASSERT_TRUE(second.send(*b,replacement.bytes(),1,lnl::DeliveryMethod::reliable_ordered));
    ASSERT_TRUE(wait_for([&] { return joins.size()==3; }));
    ASSERT_TRUE(session.bind_spawn(joins[2],{30}));
    EXPECT_EQ(session.previous_entity(20),30);
    EXPECT_FALSE(session.exact_player_session(20));
    EXPECT_EQ(session.exact_player_session(30),"local");
    EXPECT_FALSE(session.previous_entity(30));
    ASSERT_TRUE(second.disconnect(*b));
    ASSERT_TRUE(wait_for([&] { return leaves == 1; }));
    EXPECT_FALSE(session.entities().sessions.contains_key("local"));
    EXPECT_FALSE(session.previous_entity(20));
    EXPECT_FALSE(session.exact_player_session(30));
}
TEST(GatewayPeer, LiveTransportRevokesSessionBeforeDisconnectPoll) {
    lnl::NetManager transport;
    std::optional<bool> live = true;
    GatewayHooks hooks;
    hooks.live_connection = [&](auto) { return live; };
    std::vector<SpawnRequest> spawns;
    hooks.spawn = [&](SpawnRequest r) { spawns.push_back(std::move(r)); };
    hooks.leave = [](auto, bool) {};
    wire::ZoneRegister4Packet config;
    config.server_secret = "fixture";
    GatewaySession session(transport, "", config, {}, hooks);
    session.hello(test_peer(3), {"wrong"});
    EXPECT_FALSE(session.current_outbox_peer(test_peer(3)));
    session.hello(test_peer(3), {"fixture"});
    EXPECT_TRUE(session.current_outbox_peer(test_peer(3)));
    EXPECT_TRUE(session.can_queue_cleanup(test_peer(3)));
    wire::ClientJoinPacket join;
    join.session_id = "s";
    session.join(test_peer(3), join);
    ASSERT_EQ(spawns.size(), 1u);
    EXPECT_TRUE(session.current(spawns[0]));
    EXPECT_TRUE(session.bind_spawn(spawns[0], {42}));
    for (auto state : {std::optional<bool>{false}, std::optional<bool>{}}) {
        live = state;
        EXPECT_FALSE(session.current_outbox_peer(test_peer(3)));
        EXPECT_FALSE(session.can_queue_cleanup(test_peer(3)));
        EXPECT_FALSE(session.current(spawns[0]));
        EXPECT_FALSE(session.bind_spawn(spawns[0], {99}));
        session.join(test_peer(3), join);
    }
    EXPECT_EQ(spawns.size(), 1u);
    EXPECT_EQ(session.entities().sessions.at("s"), 42);
}
TEST(GatewayPeer, CanQueueInitialAdmissionCleanupControl) {
    EXPECT_TRUE(GatewaySession::cleanup_queue_available(true, 63));
    EXPECT_FALSE(GatewaySession::cleanup_queue_available(true, 64));
    EXPECT_FALSE(GatewaySession::cleanup_queue_available(false, 0));
    EXPECT_FALSE(GatewaySession::cleanup_queue_available(true, -1));
}
TEST(GatewayPeer, Join2RequiresAuthenticatedHelloAndCurrentRegistrarGeneration) {
    GatewayHooks hooks;
    std::vector<lnl::NetPeer> joins;
    hooks.live_connection = [](auto) { return true; };
    hooks.remote_join = [&](auto peer, const auto&) { joins.push_back(peer); };
    wire::ZoneRegister4Packet config;
    config.server_secret = "fixture";
    config.zone_manager_id = "zone";
    config.zone_generation = 7;
    lnl::NetManager manager;
    GatewaySession session(manager, "", config, {}, hooks);
    wire::ClientJoin2Packet join;
    join.zone_id = "zone";
    join.zone_generation = 7;
    wire::ZoneRegisterAckPacket ack;
    ack.accepted = true;
    session.ack(test_peer(1), ack);
    session.join(test_peer(1), join);
    session.hello(test_peer(1), {"wrong"});
    session.join(test_peer(1), join);
    EXPECT_TRUE(joins.empty());
    session.hello(test_peer(1), {"fixture"});
    session.join(test_peer(1), join);
    EXPECT_EQ(joins.size(), 1u);
    session.ack(test_peer(1), ack);
    ++join.zone_generation;
    session.join(test_peer(1), join);
    --join.zone_generation;
    session.join(test_peer(1), join);
    EXPECT_EQ(joins, (std::vector<lnl::NetPeer>{test_peer(1), test_peer(1)}));
}

TEST(GatewayPeer, OnlyCurrentOwnerCanConsumeNormalCloseReadyAndSwitchRequiresDrainProof) {
    struct Close final : DurableNormalCloseCoordinator {
        bool ready{};
        bool allows_source_retirement(const SourceRetirementCoordinator::Request& p) const override {
            return ready && p.placement_id == "placement";
        }
        bool has_placement(std::string_view id) const override { return ready && id == "placement"; }
    } close;
    struct Retirement final : SourceRetirementCoordinator {
        std::vector<OutboxConnection> requests;
        bool request(const Request&, const OutboxConnection& c, std::optional<Receipt>&, bool&) override {
            requests.push_back(c);
            return true;
        }
    } retirement;
    struct Drain final : TransferDrainCoordinator {
        bool proof{};
        bool resolve_switch_retirement(const SourceRetirementCoordinator::Request&, std::string& id) const override {
            if (proof) id = "transfer";
            return proof;
        }
    } drain;
    GatewayHooks hooks;
    hooks.normal_close = &close;
    hooks.retirement = &retirement;
    hooks.drain = &drain;
    hooks.spawn = [](auto) {};
    hooks.live_connection = [](auto) { return true; };
    lnl::NetManager manager;
    wire::ZoneRegister4Packet config;
    config.server_secret = "fixture";
    GatewaySession session(manager, "", config, {}, hooks);
    session.hello(test_peer(1), {"fixture"});
    session.hello(test_peer(2), {"fixture"});
    wire::ClientJoinPacket join;
    join.session_id = "s";
    session.join(test_peer(1), join);
    session.join(test_peer(2), join);
    SourceRetirementCoordinator::Request r;
    r.session_id = "s";
    r.placement_id = "placement";
    r.retirement_reason = "Close";
    session.control(test_peer(2), r);
    close.ready = true;
    session.control(test_peer(1), r);
    EXPECT_TRUE(retirement.requests.empty());
    session.control(test_peer(2), r);
    r.retirement_reason = "Switch";
    drain.proof = true;
    session.control(test_peer(2), r);
    close.ready = false;
    drain.proof = false;
    session.control(test_peer(2), r);
    EXPECT_EQ(retirement.requests.size(), 1u);
    drain.proof = true;
    session.control(test_peer(2), r);
    EXPECT_EQ(retirement.requests, (std::vector<OutboxConnection>(2, session.trusted_connection(test_peer(2)))));
}
TEST(GatewayPeer, GatherDrainsOnlyInitialCountAndReportsRetainedDrafts) {
    struct Registry final : GatherPermitRegistry {
        std::deque<Outbound> packets{Offer{}};
        std::vector<bool> retained;
        std::size_t pending_outbound_count_for_drain() const override { return packets.size(); }
        std::optional<Outbound> dequeue_outbound(std::function<void(bool)>& complete) override {
            if (packets.empty()) return {};
            auto packet = packets.front();
            packets.pop_front();
            complete = [this](bool ok) {
                retained.push_back(ok);
                packets.emplace_back(Grant{});
            };
            return packet;
        }
    } registry;
    lnl::NetManager manager;
    GatewayHooks hooks;
    hooks.gather = &registry;
    GatewaySession session(manager, "", {}, {}, hooks);
    session.pump_admission(0);
    EXPECT_EQ(registry.retained, (std::vector<bool>{true}));
    registry.packets.emplace_back(GatherPermitRegistry::Offer{});
    session.pump_admission(1);
    EXPECT_EQ(registry.retained, (std::vector<bool>{true, false}));
    EXPECT_EQ(registry.packets.size(), 2u);
}

TEST(GatewayPeer, RetirementAbortsLocalClaimWhenTheOriginalSessionWasReplaced) {
    struct Retirement final : SourceRetirementCoordinator {
        Claim claim;
        unsigned completes{}, aborts{};
        bool offered{};
        void drain_main_loop() override { offered = false; }
        Claim claim_local_retirement() override {
            return std::exchange(offered, true) ? Claim{} : claim;
        }
        bool complete_local_retirement(const Claim& current, std::optional<Receipt>&) override {
            EXPECT_EQ(current, claim);
            ++completes;
            return false;
        }
        bool abort_local_retirement(const Claim& current) override {
            EXPECT_EQ(current, claim);
            ++aborts;
            return true;
        }
    } retirement;
    SourceRetirementCoordinator::Request request;
    request.session_id = "s";
    request.placement_id = "placement";
    request.retirement_reason = "Switch";
    retirement.claim = std::make_shared<SourceRetirementCoordinator::LocalLeave>(
        SourceRetirementCoordinator::LocalLeave{request, true});
    lnl::NetManager manager;
    GatewayHooks hooks;
    hooks.retirement = &retirement;
    hooks.live_connection = [](auto) { return true; };
    hooks.spawn = [](auto) {};
    unsigned leaves{};
    hooks.leave = [&](const auto& id, bool transfer) { EXPECT_EQ(id, "s"); EXPECT_TRUE(transfer); ++leaves; };
    wire::ZoneRegister4Packet config;
    config.server_secret = "fixture";
    GatewaySession session(manager, "", config, {}, hooks);
    session.hello(test_peer(1), {"fixture"});
    session.hello(test_peer(2), {"fixture"});
    wire::ClientJoinPacket join;
    join.session_id = "s";
    session.join(test_peer(1), join);
    session.pump_admission(0);
    session.join(test_peer(2), join);
    session.pump_admission(1);
    EXPECT_EQ(leaves, 1u);
    EXPECT_EQ(retirement.completes, 1u);
    EXPECT_EQ(retirement.aborts, 1u);
}
TEST(GatewayPeer, RecoveryReleaseRequiresBoundPeerAndAnAcceptedReplacementClaim) {
    lnl::NetManager manager;
    struct Registry final : GatherPermitRegistry {
        std::vector<OutboxConnection> releases;
        int claims{}, unbinds{};
        bool claim_recovery(const Claim& claim, const OutboxConnection&, std::optional<Receipt>&) override {
            ++claims;
            return claim.command_epoch == 2;
        }
        bool release_recovery(const Release&, const OutboxConnection& connection, std::optional<Receipt>&) override {
            releases.push_back(connection);
            return true;
        }
        bool unbind_recovery_claim(const Claim& claim) override {
            EXPECT_EQ(claim.command_epoch, 2);
            ++unbinds;
            return true;
        }
    } registry;
    const auto& releases = registry.releases;
    const auto& claims = registry.claims;
    const auto& unbinds = registry.unbinds;
    GatewayHooks hooks;
    hooks.gather = &registry;
    hooks.live_connection = [](auto) { return true; };
    wire::ZoneRegister4Packet config;
    config.server_secret = "test";
    GatewaySession session(manager, "", config, {}, hooks);
    session.hello(test_peer(1), {"test"}); session.hello(test_peer(2), {"test"});
    auto first = session.trusted_connection(test_peer(1)), second = session.trusted_connection(test_peer(2));
    wire::ZoneGatherPermitRecoveryClaim2 claim;
    claim.permit_id = "permit"; claim.command_epoch = 2;
    wire::ZoneGatherPermitRelease2Packet release;
    release.permit_id = claim.permit_id;
    session.control(test_peer(1), claim);
    session.control(test_peer(2), claim);
    EXPECT_EQ(claims, 1);
    session.control(test_peer(2), release);
    session.control(test_peer(1), release);
    session.on_peer_event({lnl::EventType::disconnected, test_peer(1), {}});
    EXPECT_EQ(unbinds, 1);
    session.control(test_peer(2), release);
    claim.command_epoch = 3;
    session.control(test_peer(2), claim);
    session.control(test_peer(2), release);
    claim.command_epoch = 2;
    session.control(test_peer(2), claim);
    session.control(test_peer(2), release);
    EXPECT_EQ(releases, (std::vector<OutboxConnection>{first, second}));
}
TEST(GatewayPeer, ReplacementOwnerRejectsFormerPeerControlsAndLateSpawn) {
    lnl::NetManager manager;
    std::vector<SpawnRequest> requests;
    std::vector<int> skills;
    int leaves{};
    GatewayHooks hooks;
    hooks.live_connection = [](auto) { return true; };
    hooks.spawn = [&](auto r) { requests.push_back(r); };
    hooks.leave = [&](auto, bool) { ++leaves; };
    hooks.execute_skill = [&](EntityId entity, const auto&) { skills.push_back(entity.value); return std::string_view{}; };
    wire::ZoneRegister4Packet registration;
    registration.server_secret = "secret";
    GatewaySession session(manager, "", registration, {}, hooks);
    wire::ClientJoinPacket join;
    join.session_id = "s";
    session.hello(test_peer(1), {"secret"});
    session.hello(test_peer(2), {"secret"});
    auto old = session.trusted_connection(test_peer(1));
    ASSERT_TRUE(old && old->current());
    ASSERT_NE(old, session.trusted_connection(test_peer(2)));
    session.join(test_peer(1), join);
    session.join(test_peer(2), join);
    ASSERT_EQ(requests.size(), 2u);
    EXPECT_FALSE(session.bind_spawn(requests[0], {10}));
    ASSERT_TRUE(session.bind_spawn(requests[1], {11}));
    wire::ExecuteSkillPacket skill;
    skill.session_id = "s";
    session.control(test_peer(1), skill);
    session.control(test_peer(2), skill);
    EXPECT_EQ(skills, (std::vector<int>{11}));
    session.on_peer_event({lnl::EventType::disconnected, test_peer(1), {}});
    EXPECT_FALSE(old->current());
    session.hello(test_peer(1), {"secret"});
    ASSERT_TRUE(session.trusted_connection(test_peer(1))->current());
    EXPECT_NE(old, session.trusted_connection(test_peer(1)));
    EXPECT_FALSE(old->current());
    EXPECT_EQ(leaves, 0);
    EXPECT_EQ(session.entities().sessions.at("s"), 11);
    session.on_peer_event({lnl::EventType::disconnected, test_peer(2), {}});
    EXPECT_EQ(leaves, 1);
    EXPECT_FALSE(session.entities().sessions.contains_key("s"));
}
TEST(GatewayEntities, ReusesSlotsBeforeFilteringAndAppendingGhosts) {
    GatewayEntities entities;
    entities.sessions.add("a", 1); entities.sessions.add("b", 2); entities.sessions.add("c", 3);
    entities.sessions.remove("b"); entities.sessions.add("d", 4);
    entities.prewarmed.add("a");
    entities.ghosts.add(8, "Entity/Enemy"); entities.ghosts.add(9, "Entity/Player");
    std::vector<EntityId> ids;
    entities.attackable_players(ids);
    EXPECT_EQ(ids, (std::vector<EntityId>{{4}, {3}, {9}}));
}
}
namespace seamless::zone {
namespace {
class TestAdmission final : public AdmissionCoordinator {
public:
    int opens{}, abandons{}, cancels{}, disposals{};
    void dispose() override { ++disposals; }
    OutboxConnection committed_connection;
    std::optional<Result> ready;
    std::optional<Activation> activation;
    bool try_begin(const Join&) override { ++opens; return true; }
    bool authorize(const gameshared::ZoneTransferAdmissionTuple&, const TransferControl::Handoff&, const OutboxConnection& c) override { return c && c->current(); }
    void cancel(const Join&, std::string_view) override { ++cancels; }
    std::optional<wire::ZoneInitialAdmissionCleanupProof2Packet> cleanup_proof() override { return {}; }
    std::optional<wire::ZoneInitialAdmissionCleanupAckReceipt2Packet> acknowledge(const wire::ZoneInitialAdmissionCleanupAck2Packet&) override { return {}; }
    std::optional<Result> dequeue_result() override { return std::exchange(ready, {}); }
    bool can_publish(const Result&) override { return true; }
    bool mark_ready(const Result&) override { return true; }
    bool retain_prepared_ready(const Result&) override { return true; }
    bool commit(const Committed&, const OutboxConnection& c, std::optional<Receipt>&) override {
        if (!c || !c->current()) return false;
        committed_connection = c;
        return true;
    }
    std::optional<Activation> dequeue_activation() override { return std::exchange(activation, {}); }
    void abandon(const Join&) override { ++abandons; }
    bool complete(const Join&, Receipt&) override { return true; }
    OutboxConnection detached;
    bool detach_committed(const Join&, const OutboxConnection& c) override {
        if (!c || c != committed_connection || detached) return false;
        detached = c;
        return true;
    }
    bool rebind_committed(const Committed&, const OutboxConnection& c) override {
        if (!detached || detached->current() || !c || !c->current()) return false;
        detached.reset();
        committed_connection = c;
        return true;
    }
    bool current_prepared(const gameshared::ZoneTransferAdmissionTuple&) override { return true; }
    bool commit_prepared(const gameshared::OrchestrationRequest&, const OutboxConnection& c) override { return c && c->current(); }
    int visits{};
    bool visit_available{true};
    bool submit_visit(const Join&) override { ++visits; return visit_available; }
    std::size_t reserved_count() const override { return 0; }
    bool ordinary_admission_open() const override { return true; }
};
template<class P> P initial_packet() {
    P p{};
    p.protocol_version = 2;
    p.session_id = "session"; p.user_id = "user";
    p.auth_session_id = "11111111-1111-4111-8111-111111111111"; p.session_epoch = 1;
    p.consumer_epoch = 1; p.consumer_claim_id = "22222222-2222-4222-8222-222222222222";
    p.gateway_instance_id = "gateway"; p.routing_owner_fencing_token = 3;
    p.placement_id = "33333333-3333-4333-8333-333333333333";
    p.zone_id = "44444444-4444-4444-8444-444444444444"; p.zone_name = "zone"; p.zone_generation = 1;
    p.admission_attempt_id = "55555555-5555-4555-8555-555555555555"; p.admission_purpose = "Initial";
    return p;
}
TEST(GatewayPeer, Retires128LegacyPlacementsInFourLocalBatches) {
    constexpr std::size_t count = 128;
    struct Storage {
        std::filesystem::path path = std::filesystem::temp_directory_path() / common::make_guid().value();
        ~Storage() { std::filesystem::remove_all(path); }
    } storage;
    ASSERT_TRUE(std::filesystem::create_directory(storage.path));
    std::atomic<std::size_t> releases{};
    PlacementOutboxRuntime runtime(storage.path, {2, 32768, 100, 65536}, count, 3 * count, [&](auto id) {
        return JournalAuthority{[] { return true; }, {}, LeaseMode::active, [] { return true; },
            [id](auto) { return LeaseProof{id, LeaseMode::active, "holder", "request", 7, INT64_MAX}; },
            [&] { ++releases; }};
    });
    OutboxLifecycleRegistry registry(count);
    PlacementGatherPermitRegistry gather(runtime, registry, count, [] { return 100; });
    PlacementSourceRetirementCoordinator source(runtime, registry, gather, nullptr, count);
    lnl::NetManager manager;
    GatewayHooks hooks;
    std::set<std::string> left;
    hooks.retirement = &source;
    hooks.maximum_active_placements = count;
    hooks.live_connection = [](auto) { return true; };
    hooks.leave = [&](const auto& id, bool switching) {
        EXPECT_TRUE(switching);
        EXPECT_TRUE(left.insert(id).second);
    };
    wire::ZoneRegister4Packet config;
    config.server_secret = "fixture";
    GatewaySession session(manager, "", config, {}, hooks);
    const auto peer = test_peer(1);
    session.hello(peer, {"fixture"});
    const auto capability = session.trusted_connection(peer);
    ASSERT_TRUE(capability);
    std::vector<SourceRetirementCoordinator::Request> requests;
    std::size_t opened{}, sealed{};
    auto drain_until = [&](auto done) {
        const auto limit = std::chrono::steady_clock::now() + std::chrono::seconds(10);
        while (!done() && std::chrono::steady_clock::now() < limit) {
            runtime.pump();
            source.drain_main_loop();
            std::this_thread::yield();
        }
        return done();
    };
    for (std::size_t i = 0; i < count; ++i) {
        auto p = initial_packet<SourceRetirementCoordinator::Request>();
        p.session_id = "session-" + std::to_string(i);
        p.user_id = "user-" + std::to_string(i);
        p.placement_id = common::make_guid().value();
        p.admission_attempt_id = common::make_guid().value();
        p.retirement_id = common::make_guid().value();
        p.retirement_reason = "Switch";
        auto tuple = outbox_tuple(p);
        auto identity = gameshared::lifecycle_placement_identity(tuple);
        ASSERT_EQ(registry.adopt({tuple, identity}, capability), LifecycleAdoption::adopted);
        ASSERT_TRUE(runtime.open_legacy({p.zone_id, p.zone_generation, p.user_id, p.session_epoch, p.placement_id},
                                       true, [&](const auto& c) { EXPECT_TRUE(c.success); ++opened; }));
        requests.push_back(std::move(p));
    }
    ASSERT_TRUE(drain_until([&] { return opened == count; }));
    for (const auto& p : requests)
        ASSERT_TRUE(runtime.post(p.placement_id, [](auto& s) { s.journal->seal(); },
                                 [&](const auto& c) { EXPECT_TRUE(c.success); ++sealed; }));
    ASSERT_TRUE(drain_until([&] { return sealed == count; }));
    for (const auto& p : requests) {
        std::optional<SourceRetirementCoordinator::Receipt> receipt;
        ASSERT_TRUE(static_cast<SourceRetirementCoordinator&>(source).request(p, capability, receipt));
        EXPECT_FALSE(receipt);
    }
    ASSERT_TRUE(drain_until([&] { return registry.count() == 0; }));
    EXPECT_EQ(releases, count);
    for (std::size_t frame = 1; frame <= 4; ++frame) {
        session.pump_admission(100);
        EXPECT_EQ(left.size(), frame * 32);
    }
    session.pump_admission(100);
    EXPECT_EQ(left.size(), count);
    for (const auto& p : requests) {
        std::optional<SourceRetirementCoordinator::Receipt> receipt;
        ASSERT_TRUE(static_cast<SourceRetirementCoordinator&>(source).request(p, capability, receipt));
        ASSERT_TRUE(receipt);
        auto confirm = outbox_packet<SourceRetirementCoordinator::Confirm>(outbox_tuple(p));
        confirm.retirement_id = p.retirement_id;
        confirm.retirement_reason = p.retirement_reason;
        confirm.receipt_id = receipt->receipt_id;
        EXPECT_TRUE(source.confirm(confirm, capability));
    }
    EXPECT_EQ(source.confirmed_count_for_tests(), count);
}
TEST(GatewayPeer, AThrowingRetirementIsTriedOncePerFrameAndDoesNotStarveTheBatch) {
    struct Retirement final : SourceRetirementCoordinator {
        std::deque<Claim> queue;
        std::set<std::string> completed;
        unsigned aborts{};
        void drain_main_loop() override {}
        Claim claim_local_retirement() override {
            if (queue.empty()) return {};
            auto claim = queue.front();
            queue.pop_front();
            return claim;
        }
        bool complete_local_retirement(const Claim& claim, std::optional<Receipt>&) override {
            completed.insert(claim->request.session_id);
            return false;
        }
        bool abort_local_retirement(const Claim& claim) override {
            ++aborts;
            queue.push_back(claim);
            return true;
        }
    } retirement;
    for (int i = 0; i < 10; ++i) {
        SourceRetirementCoordinator::Request request;
        request.session_id = "s" + std::to_string(i);
        request.placement_id = "p" + std::to_string(i);
        request.retirement_reason = "Switch";
        retirement.queue.push_back(std::make_shared<SourceRetirementCoordinator::LocalLeave>(
            SourceRetirementCoordinator::LocalLeave{request, true}));
    }
    lnl::NetManager manager;
    GatewayHooks hooks;
    hooks.retirement = &retirement;
    hooks.maximum_active_placements = 10;
    bool failing = true;
    hooks.leave = [&](const auto& id, bool) {
        if (failing && (id == "s0" || id == "s4")) throw std::runtime_error("leave");
    };
    GatewaySession session(manager, "", {}, {}, hooks);
    session.pump_admission(0);
    EXPECT_EQ(retirement.completed.size(), 8u);
    EXPECT_EQ(retirement.aborts, 2u);
    failing = false;
    session.pump_admission(1);
    EXPECT_EQ(retirement.completed.size(), 10u);
    EXPECT_EQ(retirement.aborts, 2u);
    EXPECT_TRUE(retirement.queue.empty());
}
// Every placement goes through the real authority sidecar, journal and lease callbacks on the default
// persistence threads, from admission to the Applied2 receipt.
TEST(GatewayAdmission, Closes128DurablePlacementsAtOnceWithOneConfirmEach) {
    constexpr std::size_t count = 128;
    struct Storage {
        std::filesystem::path path = std::filesystem::temp_directory_path() / common::make_guid().value();
        ~Storage() { std::filesystem::remove_all(path); }
    } storage;
    ASSERT_TRUE(std::filesystem::create_directory(storage.path));
    std::atomic<int> writing{}, peak{};
    std::atomic<std::size_t> releases{};
    PlacementOutboxRuntime runtime(storage.path, {2, 32768, 100, 65536}, count, 3 * count + 1, [&](auto id) {
        JournalAuthority authority{[] { return true; }, {}, LeaseMode::active, [] { return true; },
            [id](auto) {
                const auto expiry = std::chrono::duration_cast<std::chrono::milliseconds>(
                    std::chrono::system_clock::now().time_since_epoch()).count() + 30000;
                return LeaseProof{id, LeaseMode::active, "holder", "request", 7, expiry};
            }, [&] { ++releases; }};
        authority.sidecar_boundary = [&](int, bool synced) {
            if (synced) {
                --writing;
                return;
            }
            const int now = ++writing;
            for (int seen = peak; seen < now && !peak.compare_exchange_weak(seen, now);) {}
            std::this_thread::sleep_for(std::chrono::microseconds(200)); // Stands in for the disk.
        };
        return authority;
    });
    OutboxLifecycleRegistry registry(count);
    auto catalog = gameshared::TransferSkillCatalogSnapshot::create({}).value();
    DurableAdmissionCoordinator durable(runtime, registry, count, std::string(32, 'k'), catalog, [] { return 100; });
    PlacementGatherPermitRegistry gather(runtime, registry, count, [] { return 100; });
    PlacementNormalCloseCoordinator close(runtime, registry, count);
    PlacementSourceRetirementCoordinator source(runtime, registry, gather, nullptr, count);
    const OutboxConnection peer = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    std::map<std::string, TransferControl::Join> joins;
    std::set<std::string> ready, closed;
    std::map<std::string, SourceRetirementCoordinator::Receipt> receipts;
    std::map<std::string, SourceRetirementCoordinator::Applied> applied;
    const auto until = [&](auto done) {
        const auto limit = std::chrono::steady_clock::now() + std::chrono::seconds(30);
        while (!done() && std::chrono::steady_clock::now() < limit) {
            durable.pump();
            close.drain_main_loop();
            source.drain_main_loop();
            std::this_thread::yield();
        }
        return done();
    };
    for (std::size_t i = 0; i < count; ++i) {
        auto join = initial_packet<TransferControl::Join>();
        join.session_id = "session-" + std::to_string(i);
        join.user_id = "user-" + std::to_string(i);
        join.placement_id = common::make_guid().value();
        join.admission_attempt_id = common::make_guid().value();
        ASSERT_TRUE(durable.try_begin(join));
        joins.emplace(join.placement_id, join);
    }
    ASSERT_TRUE(until([&] {
        while (auto result = durable.dequeue_result()) {
            EXPECT_TRUE(durable.mark_ready(*result));
            std::optional<AdmissionCoordinator::Receipt> receipt;
            const auto& join = joins.at(result->placement_id);
            EXPECT_TRUE(durable.commit(outbox_packet<TransferControl::Committed>(outbox_tuple(join)), peer, receipt));
            ready.insert(result->placement_id);
        }
        return ready.size() == count;
    }));
    std::size_t activated = 0;
    ASSERT_TRUE(until([&] {
        while (durable.dequeue_activation()) ++activated;
        return activated == count;
    }));
    for (const auto& [id, join] : joins) {
        AdmissionCoordinator::Receipt receipt;
        ASSERT_TRUE(durable.complete(join, receipt));
        auto begin = outbox_packet<NormalCloseControl::Begin>(outbox_tuple(join));
        begin.retirement_id = common::make_guid().value();
        std::optional<NormalCloseControl::Ready> early;
        ASSERT_TRUE(close.begin(begin, peer, early));
        EXPECT_FALSE(early);
    }
    ASSERT_TRUE(until([&] {
        while (auto packet = close.dequeue_ready()) {
            auto request = outbox_packet<SourceRetirementCoordinator::Request>(outbox_tuple(joins.at(packet->placement_id)));
            request.retirement_id = packet->retirement_id;
            request.retirement_reason = "Close";
            request.final_event_sequence = packet->final_event_sequence;
            std::optional<SourceRetirementCoordinator::Receipt> receipt;
            EXPECT_TRUE(static_cast<SourceRetirementCoordinator&>(source).request(request, peer, receipt));
            EXPECT_TRUE(close.notify_source_retirement_accepted(request));
            closed.insert(packet->placement_id);
        }
        return closed.size() == count;
    }));
    ASSERT_TRUE(until([&] {
        while (auto claim = source.claim_local_retirement()) {
            std::optional<SourceRetirementCoordinator::Receipt> receipt;
            if (source.complete_local_retirement(claim, receipt) && receipt) {
                EXPECT_TRUE(receipts.emplace(receipt->placement_id, *receipt).second);
            }
        }
        return receipts.size() == count;
    }));
    const auto authority_file = [&](const TransferControl::Join& join) {
        const OutboxIdentity id{join.zone_id, join.zone_generation, join.user_id, join.session_epoch, join.placement_id};
        const auto digest = outbox_digest(id);
        return inspect_authority(read_outbox_snapshot(storage.path, digest, true, 65536), id);
    };
    for (const auto& [id, receipt] : receipts) {
        auto confirm = outbox_packet<SourceRetirementCoordinator::Confirm>(outbox_tuple(joins.at(id)));
        confirm.retirement_id = receipt.retirement_id;
        confirm.retirement_reason = "Close";
        confirm.final_event_sequence = receipt.final_event_sequence;
        confirm.receipt_id = receipt.receipt_id;
        std::optional<SourceRetirementCoordinator::Applied> early;
        EXPECT_FALSE(source.apply_normal_retirement(confirm, peer, early)); // Not durable yet.
        EXPECT_FALSE(early);
    }
    ASSERT_TRUE(until([&] {
        for (const auto& [id, receipt] : receipts) {
            if (applied.contains(id)) continue;
            std::optional<SourceRetirementCoordinator::Applied> packet;
            EXPECT_TRUE(source.poll_normal_retirement(receipt, peer, packet)); // No Receipt2 in between.
            if (!packet) continue;
            const auto saved = authority_file(joins.at(id));
            EXPECT_TRUE(saved.current && saved.current->phase == gameshared::ZoneLifecycleAuthorityPhase::confirmed);
            applied.emplace(id, *packet);
        }
        return applied.size() == count;
    }));
    for (const auto& [id, packet] : applied) {
        std::optional<SourceRetirementCoordinator::Applied> again;
        ASSERT_TRUE(source.poll_normal_retirement(receipts.at(id), peer, again));
        ASSERT_TRUE(again);
        EXPECT_EQ(again->applied_id, packet.applied_id);
        auto receipt = outbox_packet<SourceRetirementCoordinator::AppliedReceipt>(outbox_tuple(joins.at(id)));
        receipt.retirement_id = packet.retirement_id;
        receipt.retirement_reason = "Close";
        receipt.final_event_sequence = packet.final_event_sequence;
        receipt.source_retire_receipt_id = packet.source_retire_receipt_id;
        receipt.applied_id = packet.applied_id;
        EXPECT_TRUE(source.complete_normal_applied_receipt(receipt, peer));
    }
    EXPECT_EQ(source.obligation_count_for_tests(), 0u);
    EXPECT_TRUE(until([&] { return releases == count; }));
    EXPECT_GT(peak, 1); // Distinct placements really were written in parallel.
    EXPECT_LE(peak, 4);
}
enum class DurablePath { cancel, close, shutdown, owner_loss, visibility, retirement };
static void run_durable_path(DurablePath path) {
    struct Storage {
        std::filesystem::path path = std::filesystem::temp_directory_path() / common::make_guid().value();
        ~Storage() { std::filesystem::remove_all(path); }
    } storage;
    ASSERT_TRUE(std::filesystem::create_directory(storage.path));
    std::chrono::steady_clock::time_point now{};
    std::atomic<unsigned> refreshes{};
    PlacementOutboxRuntime runtime(storage.path, {2, 32768, 100, 65536}, 2, 8, [&](auto id) {
        return JournalAuthority{[] { return true; }, {}, LeaseMode::active, [] { return true; },
            [&, id](auto lead) {
                if (lead == std::chrono::seconds(11)) ++refreshes;
                auto expiry = std::chrono::duration_cast<std::chrono::milliseconds>(
                    std::chrono::system_clock::now().time_since_epoch()).count() + 30000;
                return LeaseProof{id, LeaseMode::active, "holder", "request", 7, expiry};
            }};
    }, [&] { return now; });
    OutboxLifecycleRegistry registry(2);
    auto catalog = gameshared::TransferSkillCatalogSnapshot::create({}).value();
    DurableAdmissionCoordinator durable(runtime, registry, 2, std::string(32, 'k'), catalog, [] { return 100; });
    lnl::NetManager server, first, second;
    ASSERT_TRUE(server.start(0, false));
    ASSERT_TRUE(first.start(0, false));
    ASSERT_TRUE(second.start(0, false));
    int spawns{}, first_proofs{}, second_proofs{}, readies{}, registrations{};
    int first_ready{}, second_ready{}, replacements{};
    int owner_spawn{}, observer_spawn{}, observer_health{}, observer_markers{};
    using Health = wire::NetworkPackets::Combat::EntityHealthPacket;
    using Spawn = wire::NetworkPackets::Entity::SpawnEntityPacket;
    std::optional<std::pair<lnl::NetPeer, TransferControl::Join>> spawn;
    PlacementNormalCloseCoordinator close(runtime, registry, 2);
    PlacementGatherPermitRegistry permits(runtime, registry, 2, [] { return 100; });
    PlacementSourceRetirementCoordinator source(runtime, registry, permits, nullptr, 2);
    std::optional<SourceRetirementCoordinator::Receipt> retired;
    std::optional<SourceRetirementCoordinator::Applied> applied;
    int retire_receipts{}, applied_packets{};
    std::int64_t retirement_ticks = 100;
    GatewayHooks hooks;
    hooks.gather = &permits;
    hooks.retirement = &source;
    hooks.normal_close = &close;
    hooks.spawn = [&](const auto&) { ++replacements; };
    hooks.lifecycle = &registry;
    hooks.admission = &durable;
    hooks.transfers = std::make_shared<TransferControl>(durable, 2, std::string(32, 'k'), catalog);
    hooks.spawn_remote = [&](auto peer, const auto& packet, auto) { ++spawns; spawn.emplace(peer, packet); };
    wire::ZoneRegister4Packet config;
    config.server_secret = "test";
    auto join = initial_packet<TransferControl::Join>();
    config.zone_manager_id = join.zone_id;
    config.zone_generation = join.zone_generation;
    GatewaySession session(server, "key", config, {}, hooks);
    OutboxEventSender sender(runtime, registry, session.event_transport(), OutboxEventSender::packet_validation(),
        2, [] { return 0; }, [] { return common::make_guid().value(); });
    session.attach_event_sender(sender);
    OutboxRuntimeHost::Coordinators parts;
    parts.admission = &durable;
    parts.permits = &permits;
    parts.retirement = &source;
    parts.close = &close;
    parts.sender = &sender;
    OutboxRuntimeHost host(runtime, registry, parts);
    session.attach_runtime_host(host);
    auto a = first.connect("127.0.0.1", server.local_port(), "key");
    auto b = second.connect("127.0.0.1", server.local_port(), "key");
    ASSERT_TRUE(a && b);
    auto send = [](auto& manager, auto peer, const auto& packet) {
        netpacket::NetDataWriter writer;
        return netpacket::NetPacketProcessor::write(writer, packet) &&
            manager.send(peer, writer.bytes(), 1, lnl::DeliveryMethod::reliable_ordered);
    };
    auto receive = [&](auto& manager, int& proofs, int& ready_count) {
        manager.poll_events([&](const auto& event) {
            if (event.type != lnl::EventType::received) return;
            netpacket::NetPacketProcessor processor;
            processor.subscribe<wire::ZoneRegister4Packet>([&](const auto&) {
                ++registrations;
                wire::ZoneRegisterAckPacket ack;
                ack.accepted = true;
                EXPECT_TRUE(send(manager, event.peer, ack));
            });
            processor.subscribe<NormalCloseControl::Ready>([&](const auto& p) {
                EXPECT_EQ(p.final_event_sequence, 0); ++ready_count;
            });
            processor.subscribe<wire::TargetedPacket>([&](const auto& p) {
                netpacket::NetPacketProcessor inner;
                inner.subscribe<Spawn>([&](const auto& value) {
                    if (value.entity_id == 42 && value.is_owner) ++observer_markers;
                    if (value.entity_id != 43) return;
                    if (value.is_owner && p.session_id == "new-player") ++owner_spawn;
                    if (!value.is_owner && p.session_id == join.session_id) ++observer_spawn;
                });
                inner.subscribe<Health>([&](const auto& value) {
                    if (value.entity_id == 43 && p.session_id == join.session_id) ++observer_health;
                });
                netpacket::NetDataReader body(p.payload);
                inner.read_all_packets(body);
            });
            processor.subscribe<SourceRetirementCoordinator::Receipt>([&](const auto& packet) {
                ++retire_receipts;
                retired = packet;
            });
            processor.subscribe<SourceRetirementCoordinator::Applied>([&](const auto& packet) {
                ++applied_packets;
                if (applied) { EXPECT_EQ(applied->applied_id, packet.applied_id); }
                applied = packet;
            });
            processor.subscribe<TransferControl::Receipt>([](const auto&) {});
            processor.subscribe<wire::PlayerEntityBinding2Packet>([](const auto&) {});
            processor.subscribe<TransferControl::Result>([&](const auto& r) {
                EXPECT_EQ(r.outcome, "Ready"); ++readies;
            });
            processor.subscribe<wire::ZoneInitialAdmissionCleanupProof2Packet>([&](const auto&) { ++proofs; });
            netpacket::NetDataReader reader(event.data);
            processor.read_all_packets(reader);
        });
    };
    auto tick = [&] {
        session.update(0);
        session.pump_admission(retirement_ticks);
        receive(first, first_proofs, first_ready);
        receive(second, second_proofs, second_ready);
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    };
    auto until = [&](auto done) {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (!done() && std::chrono::steady_clock::now() < deadline) tick();
        return done();
    };
    ASSERT_TRUE(until([&] { return first.is_connected(*a) && second.is_connected(*b); }));
    ASSERT_TRUE(send(first, *a, wire::GatewayHelloPacket{"test"}));
    ASSERT_TRUE(send(second, *b, wire::GatewayHelloPacket{"test"}));
    ASSERT_TRUE(until([&] {
        const auto peers = session.visibility_gateway_peers();
        return registrations == 2 && peers.size() == 2 && session.registered(peers[0]) && session.registered(peers[1]);
    }));
    ASSERT_TRUE(send(first, *a, join));
    ASSERT_TRUE(until([&] { return readies == 1; }));
    if (path == DurablePath::visibility) {
        InterestGrid grid;
        GatewayInterest interest(session, grid);
        const auto actor = [](int id) {
            return InterestActor{id, VisibleKind::player, {}, "Entity/Player",
                {encode_gameplay(Health{id, 100, 100})}};
        };
        ASSERT_TRUE(send(first, *a, initial_packet<TransferControl::Committed>()));
        ASSERT_TRUE(until([&] { return spawn.has_value(); }));
        ASSERT_TRUE(session.complete_spawn(spawn->first, join, true, EntityId{42}));
        send_targeted(session, grid.join(join.session_id, actor(42)));
        interest.set_settings({42, 50.f, 8}, actor, 0.f);
        spawn.reset();
        auto next = join;
        next.session_id = "new-player";
        next.user_id = "new-user";
        next.placement_id = common::make_guid().value();
        next.admission_attempt_id = common::make_guid().value();
        ASSERT_TRUE(send(first, *a, next));
        ASSERT_TRUE(until([&] { return readies == 2; }));
        ASSERT_TRUE(send(first, *a, outbox_packet<TransferControl::Committed>(outbox_tuple(next))));
        ASSERT_TRUE(until([&] { return spawn.has_value(); }));
        interest.refresh_interest(actor, 0.f);
        // An ordered server-to-Gateway marker bounds all visibility packets queued before publication.
        auto marker = grid.join(join.session_id, actor(42));
        send_targeted(session, marker);
        ASSERT_TRUE(until([&] { return observer_markers == 2; }));
        ASSERT_EQ(session.entities().sessions.count(), 1u);
        EXPECT_EQ(observer_spawn, 0);
        EXPECT_EQ(observer_health, 0);
        ASSERT_TRUE(session.complete_spawn(spawn->first, next, true, EntityId{43}));
        send_targeted(session, grid.join(next.session_id, actor(43)));
        interest.refresh_interest(actor, 0.f);
        ASSERT_TRUE(until([&] { return owner_spawn == 1 && observer_spawn == 1 && observer_health == 1; }));
        EXPECT_EQ(session.entities().sessions.count(), 2u);
        return;
    }
    if (path == DurablePath::owner_loss) {
        ASSERT_TRUE(send(first, *a, initial_packet<TransferControl::Committed>()));
        ASSERT_TRUE(until([&] { return spawn.has_value(); }));
        auto replacement = join;
        replacement.admission_attempt_id = common::make_guid().value();
        replacement.placement_id = common::make_guid().value();
        ASSERT_TRUE(send(first, *a, initial_packet<TransferControl::Cancel>()));
        ASSERT_TRUE(send(first, *a, replacement));
        ASSERT_TRUE(send(first, *a, wire::ZoneRegisterAckPacket{}));
        ASSERT_TRUE(until([&] { return !session.registered(spawn->first); }));
        EXPECT_EQ(durable.pending_admission_count(), 0u);
        EXPECT_EQ(durable.pending_gameplay_activation_count(), 1u);
        EXPECT_EQ(registry.count(), 1u);
        EXPECT_FALSE(session.complete_spawn(spawn->first, join, true, EntityId{42}));
        EXPECT_FALSE(hooks.transfers->buffer_payload(join.session_id, {1}).has_value());
        EXPECT_EQ(session.entities().sessions.count(), 0u);
        EXPECT_EQ(spawns, 1);
        EXPECT_EQ(readies, 1);
        return;
    }
    if (path == DurablePath::shutdown) {
        ASSERT_TRUE(send(first, *a, initial_packet<TransferControl::Committed>()));
        ASSERT_TRUE(until([&] { return spawn.has_value(); }));
        ASSERT_FALSE(session.pump_outbox_shutdown());
        session.begin_outbox_shutdown();
        session.begin_outbox_shutdown();
        EXPECT_FALSE(host.ordinary_admission_open());
        EXPECT_EQ(durable.reserved_count(), 0u);
        EXPECT_FALSE(session.complete_spawn(spawn->first, join, true, EntityId{42}));
        EXPECT_EQ(session.entities().sessions.count(), 0u);
        EXPECT_FALSE(session.pump_outbox_shutdown());
        ASSERT_TRUE(until([&] { return session.pump_outbox_shutdown(); }));
        EXPECT_EQ(spawns, 1);
        return;
    }
    if (path == DurablePath::close || path == DurablePath::retirement) {
        ASSERT_TRUE(send(first, *a, initial_packet<TransferControl::Committed>()));
        ASSERT_TRUE(until([&] { return spawn.has_value(); }));
        ASSERT_TRUE(session.complete_spawn(spawn->first, spawn->second, true, EntityId{42}));
        auto original = session.trusted_connection(spawn->first);
        auto begin = initial_packet<NormalCloseControl::Begin>();
        begin.retirement_id = "00000000-0000-4000-8000-000000000022";
        ASSERT_TRUE(send(first, *a, begin));
        ASSERT_TRUE(until([&] { return first_ready == 1; }));
        ASSERT_TRUE(runtime.current(join.placement_id));
        EXPECT_EQ(runtime.current(join.placement_id)->maintenance, begin.retirement_id);
        auto retire = initial_packet<SourceRetirementCoordinator::Request>();
        retire.retirement_id = begin.retirement_id;
        retire.retirement_reason = "Close";
        EXPECT_TRUE(close.allows_source_retirement(retire));
        if (path == DurablePath::retirement) {
            ASSERT_TRUE(send(first, *a, retire));
            ASSERT_TRUE(until([&] { return retired.has_value(); }));
            EXPECT_EQ(session.entities().sessions.count(), 0u);
            auto confirm = initial_packet<SourceRetirementCoordinator::Confirm>();
            confirm.retirement_reason = "Close";
            confirm.retirement_id = retire.retirement_id;
            confirm.receipt_id = retired->receipt_id;
            ASSERT_TRUE(send(first, *a, confirm));
            // Keep time fixed so Receipt2 cannot retry. The first Confirm2 must suffice.
            ASSERT_TRUE(until([&] { return applied.has_value(); }));
            EXPECT_EQ(retire_receipts, 1);
            EXPECT_EQ(applied_packets, 1);
            // Drop the first Applied2 at the application layer, even though UDP reliable delivery succeeded.
            retirement_ticks += 1000000;
            ASSERT_TRUE(until([&] { return applied_packets == 2; }));
            EXPECT_EQ(retire_receipts, 1);
            ASSERT_TRUE(send(first, *a, confirm));
            auto receipt = initial_packet<SourceRetirementCoordinator::AppliedReceipt>();
            receipt.retirement_reason = "Close";
            receipt.retirement_id = retire.retirement_id;
            receipt.source_retire_receipt_id = retired->receipt_id;
            receipt.applied_id = applied->applied_id;
            EXPECT_EQ(source.obligation_count_for_tests(), 1u);
            ASSERT_TRUE(send(first, *a, receipt));
            ASSERT_TRUE(until([&] { return source.obligation_count_for_tests() == 0; }));
            return;
        }
        ++retire.final_event_sequence;
        EXPECT_FALSE(close.allows_source_retirement(retire));

        // Rebind the gameplay session while the first Gateway still owns the durable Ready.
        wire::ClientJoinPacket legacy;
        legacy.session_id = join.session_id;
        legacy.user_id = join.user_id;
        ASSERT_TRUE(send(second, *b, legacy));
        ASSERT_TRUE(send(second, *b, begin));
        ASSERT_TRUE(send(second, *b, wire::ZoneRegisterAckPacket{}));
        ASSERT_TRUE(until([&] {
            auto peers = session.visibility_gateway_peers();
            return replacements == 1 && peers.size() == 2 && (!session.registered(peers[0]) || !session.registered(peers[1]));
        }));
        EXPECT_EQ(second_ready, 0);
        ASSERT_TRUE(first.disconnect(*a));
        ASSERT_TRUE(until([&] { return !original->current(); }));
        wire::ZoneRegisterAckPacket ack;
        ack.accepted = true;
        ASSERT_TRUE(send(second, *b, ack));
        ASSERT_TRUE(send(second, *b, begin));
        ASSERT_TRUE(until([&] { return second_ready == 1; }));
        // The event sender already captured an 11-second proof to read the empty journal.
        // Its clock stays at zero; only the maintenance clock advances below.
        const auto before_maintenance = refreshes.load();
        now += std::chrono::milliseconds(4999);
        tick();
        EXPECT_EQ(refreshes.load(), before_maintenance);
        now += std::chrono::milliseconds(1);
        ASSERT_TRUE(until([&] { return refreshes.load() == before_maintenance + 1; }));
        auto view = runtime.current(join.placement_id);
        ASSERT_TRUE(view && view->authority.current);
        EXPECT_EQ(view->authority.current->phase, gameshared::ZoneLifecycleAuthorityPhase::lifecycle_intent);
        close.dispose();
        EXPECT_TRUE(runtime.current(join.placement_id)->maintenance.empty());
        now += std::chrono::seconds(5);
        tick();
        EXPECT_EQ(refreshes.load(), before_maintenance + 1);
        return;
    }
    auto cancel = initial_packet<TransferControl::Cancel>();
    ASSERT_TRUE(send(first, *a, cancel));
    auto newer = join;
    newer.placement_id = common::make_guid().value();
    newer.admission_attempt_id = common::make_guid().value();
    ASSERT_TRUE(send(first, *a, newer));
    // An ordered marker after Cancel and Join proves both were consumed before inspection.
    ASSERT_TRUE(send(first, *a, wire::ZoneRegisterAckPacket{}));
    ASSERT_TRUE(until([&] {
        const auto peers = session.visibility_gateway_peers();
        return peers.size() == 2 && (!session.registered(peers[0]) || !session.registered(peers[1]));
    }));
    EXPECT_EQ(durable.reserved_count(), 1u);
    EXPECT_EQ(registry.count(), 0u);
    EXPECT_FALSE(durable.cleanup_proof());
    EXPECT_EQ(spawns, 0);
    EXPECT_EQ(readies, 1);
    EXPECT_EQ(first_proofs, 0);
    EXPECT_EQ(second_proofs, 0);
    EXPECT_EQ(session.entities().sessions.count(), 0u);
}
TEST(GatewayAdmission, CancelledDurableReadyHoldsRecoveryAndSendsNeitherGatewayAnEmptyProof) {
    run_durable_path(DurablePath::cancel);
}
TEST(GatewayAdmission, DestroyCancelsPendingBeforeDisposingAndRevokesConnection) {
    TestAdmission durable;
    GatewayHooks hooks;
    hooks.admission = &durable;
    hooks.transfers = std::make_shared<TransferControl>(durable, 2, std::string(32, 'k'),
        *gameshared::TransferSkillCatalogSnapshot::create({}));
    hooks.live_connection = [](auto) { return true; };
    lnl::NetManager manager;
    wire::ZoneRegister4Packet config;
    config.server_secret = "fixture";
    auto join = initial_packet<TransferControl::Join>();
    config.zone_manager_id = join.zone_id;
    config.zone_generation = join.zone_generation;
    GatewaySession session(manager, "", config, {}, hooks);
    session.hello(test_peer(1), {"fixture"});
    auto capability = session.trusted_connection(test_peer(1));
    ASSERT_TRUE(capability && capability->current());
    session.join(test_peer(1), join);
    ASSERT_EQ(durable.opens, 1);
    session.on_destroy();
    session.on_destroy();
    EXPECT_EQ(durable.disposals, 1);
    EXPECT_EQ(durable.cancels, 1);
    EXPECT_FALSE(capability->current());
    EXPECT_TRUE(session.pump_outbox_shutdown());
}
TEST(GatewayAdmission, StagedPlayerRemainsInvisibleToActiveObserverUntilPublished) {
    run_durable_path(DurablePath::visibility);
}
TEST(GatewayAdmission, PostActiveCancelRetainsLifecycleAndRejectsLateSpawn) {
    run_durable_path(DurablePath::owner_loss);
}
TEST(GatewayAdmission, ShutdownDuringSpawnClearsReservationAndWaitsForRuntime) {
    run_durable_path(DurablePath::shutdown);
}
TEST(GatewayAdmission, RealSourceRetirementFinishesOnMatchingAppliedReceipt) {
    run_durable_path(DurablePath::retirement);
}
TEST(GatewayAdmission, DurableCloseRebindsReadyAndRenewsOnlyTheExactReplacementLease) {
    run_durable_path(DurablePath::close);
}
TEST(GatewayAdmission, ReadyThenCommitSpawnsExactlyOnceAndLateCompletionCannotPublish) {
    TestAdmission durable;
    TransferControl control(durable, 2, std::string(32, 'k'), *gameshared::TransferSkillCatalogSnapshot::create({}));
    control.authenticated(test_peer(1), std::make_shared<TrustedOutboxConnection>([](auto) { return true; }));
    auto join = initial_packet<TransferControl::Join>();
    ASSERT_TRUE(control.join(test_peer(1), join));
    EXPECT_FALSE(control.join(test_peer(2), join));
    auto cancel = initial_packet<TransferControl::Cancel>();
    cancel.consumer_epoch++;
    control.cancel(test_peer(1), cancel);
    EXPECT_EQ(durable.cancels, 0);
    int sent{}, spawned{};
    auto send = [&](auto, const auto&) { ++sent; return true; };
    auto pump = [&] { control.pump(1000, [](auto) { return true; }, send, [&](auto, const auto&) { ++spawned; }); };
    durable.ready = initial_packet<TransferControl::Result>();
    durable.ready->outcome = "Ready";
    pump();
    EXPECT_EQ(sent, 1);
    EXPECT_EQ(spawned, 0);
    control.commit(test_peer(1), initial_packet<TransferControl::Committed>(), send);
    durable.activation = AdmissionCoordinator::Activation{join, {}};
    pump();
    durable.activation = AdmissionCoordinator::Activation{join, {}};
    pump();
    EXPECT_EQ(spawned, 1);
    control.disconnected(test_peer(1));
    EXPECT_EQ(durable.abandons, 1);
    EXPECT_FALSE(control.complete_spawn(test_peer(1), join, true, send));
    EXPECT_EQ(sent, 1);
}
TEST(GatewayAdmission, TransferJoinRebindsOnlyDetachedExactTuple) {
    TestAdmission durable;
    TransferControl control(durable, 1, std::string(32, 'k'), *gameshared::TransferSkillCatalogSnapshot::create({}));
    control.authenticated(test_peer(1), std::make_shared<TrustedOutboxConnection>([](auto) { return true; }));
    auto join = initial_packet<TransferControl::Join>();
    join.admission_purpose = "Transfer"; join.transfer_id = join.consumer_claim_id;
    ASSERT_TRUE(control.join(test_peer(1), join));
    EXPECT_FALSE(control.join(test_peer(2), join));
    control.disconnected(test_peer(1));
    auto wrong = join;
    ++wrong.zone_generation;
    EXPECT_FALSE(control.join(test_peer(2), wrong));
    EXPECT_TRUE(control.join(test_peer(2), join));
    EXPECT_EQ(durable.opens, 1);
    EXPECT_EQ(durable.cancels, 0);
}
TEST(GatewayAdmission, DurableRebindReceivesFreshConnectionIncarnation) {
    TestAdmission durable;
    TransferControl control(durable, 2, std::string(32, 'k'), *gameshared::TransferSkillCatalogSnapshot::create({}));
    bool live = true;
    auto old = std::make_shared<TrustedOutboxConnection>([&](auto) { return live; });
    auto fresh = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    control.authenticated(test_peer(1), old);
    auto join = initial_packet<TransferControl::Join>();
    ASSERT_TRUE(control.join(test_peer(1), join));
    auto committed = initial_packet<TransferControl::Committed>();
    auto send = [](auto, const auto&) { return true; };
    control.commit(test_peer(1), committed, send);
    ASSERT_EQ(durable.committed_connection, old);
    control.authenticated(test_peer(2), fresh);
    control.commit(test_peer(2), committed, send);
    EXPECT_EQ(durable.committed_connection, old);
    live = false;
    EXPECT_FALSE(durable.detach_committed(join, fresh));
    control.disconnected(test_peer(1));
    ASSERT_EQ(durable.detached, old);
    EXPECT_FALSE(durable.detached->current());
    control.commit(test_peer(2), committed, send);
    EXPECT_EQ(durable.committed_connection, fresh);
}
TEST(GatewayAdmission, DurableNormalCloseReadyKeepsCadenceOnSamePeerDuplicate) {
    NormalCloseControl control(2);
    auto begin = initial_packet<NormalCloseControl::Begin>();
    auto ready = initial_packet<NormalCloseControl::Ready>();
    begin.retirement_id = ready.retirement_id = "retire";
    ASSERT_EQ(control.bind(begin, test_peer(1)), true);
    control.schedule(ready, test_peer(1), 100, true);
    std::vector<lnl::NetPeer> sent;
    auto pump = [&](std::int64_t now) {
        control.pump(now, [](auto, const auto&) { return true; },
                     [&](auto peer, const auto&) { sent.push_back(peer); return true; });
    };
    pump(100);
    auto duplicate = control.bind(begin, test_peer(1));
    ASSERT_EQ(duplicate, false);
    control.schedule(ready, test_peer(1), 101, *duplicate);
    pump(101);
    EXPECT_EQ(sent.size(), 1u);
    pump(1000100);
    EXPECT_EQ(sent.size(), 2u);
    control.disconnected(test_peer(1));
    auto wrong = begin;
    ++wrong.consumer_epoch;
    EXPECT_FALSE(control.bind(wrong, test_peer(2)).has_value());
    ASSERT_EQ(control.bind(begin, test_peer(2)), true);
    control.schedule(ready, test_peer(2), 1000101, true);
    pump(1000101);
    control.retire(begin.placement_id);
    pump(9999999);
    EXPECT_EQ(sent, (std::vector<lnl::NetPeer>{test_peer(1), test_peer(1), test_peer(2)}));
}
TEST(GatewayAdmission, NormalCloseReadyBatchHonorsBudgetAndReliableQueueHeadroom) {
    NormalCloseControl control(100);
    for (int i = 0; i < 100; ++i) {
        auto begin = initial_packet<NormalCloseControl::Begin>();
        auto ready = initial_packet<NormalCloseControl::Ready>();
        begin.placement_id = ready.placement_id = std::to_string(i);
        begin.retirement_id = ready.retirement_id = "retire";
        ASSERT_EQ(control.bind(begin, test_peer(1)), true);
        control.schedule(ready, test_peer(1), 100, true);
    }
    int queued = 60;
    std::set<std::string> sent;
    auto pump = [&] {
        control.pump(100, [](auto, const auto&) { return true; }, [&](auto, const auto& p) {
            if (queued >= 64) return false;
            ++queued;
            EXPECT_TRUE(sent.insert(p.placement_id).second);
            return true;
        });
    };
    pump();
    EXPECT_EQ(sent.size(), 4u);
    queued = 0;
    pump();
    EXPECT_EQ(sent.size(), 36u);
    queued = 0;
    pump();
    EXPECT_EQ(sent.size(), 68u);
    queued = 0;
    pump();
    EXPECT_EQ(sent.size(), 100u);
}

TEST(GatewayAdmission, OwnerFlushFailureAbandonsWithoutSendingReceipt) {
    TestAdmission durable;
    TransferControl control(durable, 1, std::string(32, 'k'), *gameshared::TransferSkillCatalogSnapshot::create({}));
    control.authenticated(test_peer(1), std::make_shared<TrustedOutboxConnection>([](auto) { return true; }));
    auto join = initial_packet<TransferControl::Join>();
    ASSERT_TRUE(control.join(test_peer(1), join));
    auto ready = initial_packet<TransferControl::Result>();
    ready.outcome = "Ready";
    durable.ready = ready;
    int sent{};
    auto send = [&](auto, const auto&) { ++sent; return true; };
    auto pump = [&] { control.pump(0, [](auto) { return true; }, send, [](auto, const auto&) {}); };
    pump();
    control.commit(test_peer(1), initial_packet<TransferControl::Committed>(), send);
    durable.activation = AdmissionCoordinator::Activation{join, {}};
    pump();
    ASSERT_EQ(control.buffer_payload(join.session_id, {1, 2}), true);
    EXPECT_FALSE(control.complete_spawn(test_peer(1), join, true, send, [](auto, const auto&, const auto& bytes) {
        EXPECT_EQ(bytes, (std::vector<std::uint8_t>{1, 2}));
        return false;
    }));
    EXPECT_EQ(sent, 1);
    EXPECT_EQ(durable.abandons, 1);
    EXPECT_FALSE(control.buffer_payload(join.session_id, {}).has_value());
}
}
}
namespace seamless::zone {
TEST(GatewayAdmission, BuildsSaturatingOrdinalCooldownDeadlines) {
    using C = gameshared::ZoneTransferSkillCooldown;
    const std::vector<C> values{{"skill-a", 500}, {"skill-b", 0}};
    auto deadlines = TransferControl::build_deadlines(values, 1000);
    ASSERT_TRUE(deadlines);
    EXPECT_EQ(deadlines->at("skill-a"), 1500);
    EXPECT_EQ(deadlines->at("skill-b"), 1000);
    TransferControl::SessionDeadlines sessions{{"session", *deadlines}};
    EXPECT_FALSE(TransferControl::cooldown_elapsed(sessions, "session", "skill-a", 1499));
    EXPECT_TRUE(TransferControl::cooldown_elapsed(sessions, "session", "skill-a", 1500));
    EXPECT_TRUE(TransferControl::cooldown_elapsed(sessions, "session", "skill-b", 1000));
    EXPECT_FALSE(sessions.contains("session"));
    constexpr auto max = std::numeric_limits<std::int64_t>::max();
    ASSERT_EQ(TransferControl::build_deadlines(values, max)->at("skill-a"), max);
    EXPECT_FALSE(TransferControl::build_deadlines(values, -1));
    EXPECT_FALSE(TransferControl::build_deadlines(std::vector<C>{{"", 0}}, 0));
    EXPECT_FALSE(TransferControl::build_deadlines(std::vector<C>{{"a", -1}}, 0));
    EXPECT_FALSE(TransferControl::build_deadlines(std::vector<C>{{"a", 1}, {"a", 2}}, 0));
    EXPECT_TRUE(TransferControl::build_deadlines(std::vector<C>{{"a", 1}, {"A", 2}}, 0));
}
TEST(GatewayAdmission, SignedHandoffReplayUsesFirstImportAndRejectsOtherPeer) {
    TestAdmission durable;
    std::int64_t ms = 1000;
    const gameshared::TransferSkillCatalogEntry entries[]{{"skill-a", 500}, {"skill-b", 100}};
    auto transfers = std::make_shared<TransferControl>(durable, 2, std::string(32, 'k'),
        *gameshared::TransferSkillCatalogSnapshot::create(entries),
        [&] { return ms; });
    auto& control = *transfers;
    lnl::NetManager server, client;
    ASSERT_TRUE(server.start(0, false));
    ASSERT_TRUE(client.start(0, false));
    GatewayHooks hooks;
    hooks.transfers = transfers;
    struct Actor {
        int healed{};
        std::optional<Vec3> living_position(EntityId) { return {}; }
        void damage(EntityId, int) { ADD_FAILURE(); }
        void dash(float) { ADD_FAILURE(); }
        void register_active(EntityId) {}
        void heal(int amount) { healed += amount; }
        void action(std::string_view, Vec3) {}
    } actor;
    SkillCombat combat;
    EntityHealth health;
    health.initialize(100);
    PlayerCombatState stats;
    hooks.execute_skill = [&](EntityId id, const wire::ExecuteSkillPacket& skill) {
        EXPECT_EQ(id.value, 42);
        EXPECT_EQ(skill.session_id, "session");
        SkillRequest request{};
        request.effect = skill.effect_kind;
        request.percent = skill.value_percent;
        request.execution = skill.execution_id;
        return combat.execute(&request, {id, true, false, &health, &stats, {}, forward},
                              0.f, {}, {}, actor);
    };
    wire::ZoneRegister4Packet registration;
    registration.server_secret = "test";
    GatewaySession session(server, "key", registration, {}, std::move(hooks));
    auto remote = client.connect("127.0.0.1", server.local_port(), "key");
    ASSERT_TRUE(remote);
    std::vector<wire::ExecuteSkillResultPacket> results;
    auto wait = [&](auto done) {
        auto until = std::chrono::steady_clock::now() + std::chrono::seconds(3);
        while (!done() && std::chrono::steady_clock::now() < until) {
            session.update(0);
            client.poll_events([&](const lnl::Event& event) {
                if (event.type != lnl::EventType::received) return;
                netpacket::NetPacketProcessor processor;
                processor.subscribe<wire::ExecuteSkillResultPacket>([&](const auto& result) { results.push_back(result); });
                netpacket::NetDataReader reader(event.data);
                processor.read_all_packets(reader);
            });
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
        return done();
    };
    auto deliver = [&](const auto& packet) {
        netpacket::NetDataWriter bytes;
        return netpacket::NetPacketProcessor::write(bytes, packet) &&
            client.send(*remote, bytes.bytes(), 1, lnl::DeliveryMethod::reliable_ordered);
    };
    ASSERT_TRUE(wait([&] { return client.is_connected(*remote); }));
    ASSERT_TRUE(deliver(wire::GatewayHelloPacket{"test"}));
    ASSERT_TRUE(wait([&] { return !session.visibility_gateway_peers().empty(); }));
    const auto owner = session.visibility_gateway_peers().front();
    auto join = initial_packet<TransferControl::Join>();
    join.admission_purpose = "Transfer";
    join.transfer_id = "66666666-6666-4666-8666-666666666666";
    auto d = initial_packet<gameshared::ZoneTransferAdmissionTuple>();
    d.admission_purpose = "Transfer"; d.transfer_id = join.transfer_id;
    gameshared::ZoneTransferHandoff payload;
    payload.handoff_id = "77777777-7777-4777-8777-777777777777";
    payload.transfer_id = join.transfer_id;
    payload.destination = d;
    payload.cooldowns = {{"skill-a", 500}, {"skill-b", 0}};
    payload.source = initial_packet<gameshared::ZoneTransferAdmissionTuple>();
    payload.source.placement_id = "88888888-8888-4888-8888-888888888888";
    ASSERT_TRUE(gameshared::handoff_hash(payload));
    TransferControl::Handoff h{2, *gameshared::encode_handoff_base64(payload), *gameshared::handoff_hash(payload),
        *gameshared::sign_handoff(payload, std::string(32, 'k'))};
    std::vector<std::string> acks;
    auto send = [&](auto, const TransferControl::Outbound& value) {
        if (auto* ack = std::get_if<wire::ZoneTransferSkillHandoffAck2Packet>(&value)) acks.push_back(ack->acknowledgement);
        return true;
    };
    auto bad = h;
    bad.mac[0] = bad.mac[0] == '0' ? '1' : '0';
    EXPECT_FALSE(control.handoff(owner, bad, d.zone_id, d.zone_generation, send));
    ASSERT_TRUE(control.handoff(owner, h, d.zone_id, d.zone_generation, send));
    ASSERT_TRUE(control.join(owner, join));
    durable.ready = initial_packet<TransferControl::Result>();
    durable.ready->outcome = "Ready"; durable.ready->admission_purpose = "Transfer"; durable.ready->transfer_id = join.transfer_id;
    control.pump(0, [](auto){return true;}, send, [](auto, const auto&){FAIL();});
    ++ms;
    EXPECT_FALSE(control.handoff(test_peer(2), h, d.zone_id, d.zone_generation, send));
    ASSERT_TRUE(control.handoff(owner, h, d.zone_id, d.zone_generation, send));
    ASSERT_EQ(acks.size(), 2u);
    EXPECT_EQ(acks[0], h.payload_base64 + "." + h.payload_hash);
    EXPECT_EQ(acks[0], acks[1]);
    TransferControl::Switch packet{};
    packet.protocol_version = 2;
    packet.handoff_id = payload.handoff_id; packet.transfer_id = payload.transfer_id;
    packet.handoff_payload_hash = h.payload_hash; packet.final_event_sequence = 1;
    packet.switch_input_hash = std::string(64, 'a');
    packet.source_protocol_version = payload.source.protocol_version;
    packet.source_session_id = payload.source.session_id;
    packet.source_user_id = payload.source.user_id;
    packet.source_auth_session_id = payload.source.auth_session_id;
    packet.source_session_epoch = payload.source.session_epoch;
    packet.source_consumer_epoch = payload.source.consumer_epoch;
    packet.source_consumer_claim_id = payload.source.consumer_claim_id;
    packet.source_gateway_instance_id = payload.source.gateway_instance_id;
    packet.source_routing_owner_fencing_token = payload.source.routing_owner_fencing_token;
    packet.source_placement_id = payload.source.placement_id;
    packet.source_zone_id = payload.source.zone_id;
    packet.source_zone_name = payload.source.zone_name;
    packet.source_zone_generation = payload.source.zone_generation;
    packet.source_admission_attempt_id = payload.source.admission_attempt_id;
    packet.source_admission_purpose = payload.source.admission_purpose;
    packet.source_transfer_id = payload.source.transfer_id;
    packet.destination_protocol_version = payload.destination.protocol_version;
    packet.destination_session_id = payload.destination.session_id;
    packet.destination_user_id = payload.destination.user_id;
    packet.destination_auth_session_id = payload.destination.auth_session_id;
    packet.destination_session_epoch = payload.destination.session_epoch;
    packet.destination_consumer_epoch = payload.destination.consumer_epoch;
    packet.destination_consumer_claim_id = payload.destination.consumer_claim_id;
    packet.destination_gateway_instance_id = payload.destination.gateway_instance_id;
    packet.destination_routing_owner_fencing_token = payload.destination.routing_owner_fencing_token;
    packet.destination_placement_id = payload.destination.placement_id;
    packet.destination_zone_id = payload.destination.zone_id;
    packet.destination_zone_name = payload.destination.zone_name;
    packet.destination_zone_generation = payload.destination.zone_generation;
    packet.destination_admission_attempt_id = payload.destination.admission_attempt_id;
    packet.destination_admission_purpose = payload.destination.admission_purpose;
    packet.destination_transfer_id = payload.destination.transfer_id;
    gameshared::OrchestrationRequest request;
    request.identity = payload; request.kind = gameshared::OrchestrationKind::commit;
    request.handoff_payload_hash = h.payload_hash; request.final_event_sequence = 1;
    request.switch_input_hash = packet.switch_input_hash;
    packet.mac = gameshared::sign_orchestration(request, std::string(32, 'k')).value();
    packet.has_motion_state = true; packet.velocity_x = 2.f; packet.spawn_x = 3.f;
    packet.catch_up_seconds = 0.05f;
    control.commit_transfer(owner, packet, 10.f, send);
    durable.activation = AdmissionCoordinator::Activation{join, {}};
    std::vector<TransferControl::TransferSpawn> spawns;
    control.pump(10, [](auto){return true;}, send, [](auto, const auto&){FAIL();},
        [&](auto spawn) { spawns.push_back(std::move(spawn)); });
    ASSERT_EQ(spawns.size(), 1u);
    EXPECT_EQ(spawns[0].imported_ms, 1000);
    EXPECT_EQ(spawns[0].position.x, 3.f);
    float elapsed{};
    spawns[0].catch_up(10.f, [&](float, float, bool, float dt) { elapsed += dt; });
    EXPECT_FLOAT_EQ(elapsed, 0.05f);
    durable.visit_available = false;
    ASSERT_TRUE(session.complete_spawn(owner, join, true, EntityId{42}));
    auto cast = [&](const std::string& skill, std::int64_t now, bool success) {
        ms = now;
        wire::ExecuteSkillPacket cast_request{};
        cast_request.session_id = join.session_id;
        cast_request.skill_id = skill;
        cast_request.effect_kind = 3; // Heal
        cast_request.value_percent = .25f;
        cast_request.execution_id = static_cast<std::int64_t>(results.size() + 1);
        ASSERT_TRUE(deliver(cast_request));
        ASSERT_TRUE(wait([&] { return std::ssize(results) == cast_request.execution_id; }));
        const auto& result = results.back();
        EXPECT_EQ(result.session_id, join.session_id);
        EXPECT_EQ(result.execution_id, cast_request.execution_id);
        EXPECT_EQ(result.skill_id, skill);
        EXPECT_EQ(result.success, success);
        EXPECT_EQ(result.reason, success ? "" : "TransferredCooldown");
    };
    cast("skill-a", 1499, false);
    EXPECT_EQ(actor.healed, 0);
    cast("skill-a", 1500, true);
    cast("skill-b", 1000, true);
    cast("skill-a", 1000, true); // Elapsed deadline was removed.
    EXPECT_EQ(actor.healed, 75);
    EXPECT_EQ(durable.visits, 1);
    durable.visit_available = true;
    control.commit_transfer(test_peer(2), packet, 11.f, send);
    EXPECT_EQ(durable.visits, 1);
    int completions{};
    control.commit_transfer(owner, packet, 11.f, send, [&](auto, const auto&, bool ok) { EXPECT_TRUE(ok); ++completions; });
    control.commit_transfer(owner, packet, 12.f, send);
    EXPECT_EQ(durable.visits, 2);
    EXPECT_EQ(completions, 1);
    EXPECT_EQ(spawns.size(), 1u);
    EXPECT_FALSE(control.complete_spawn(test_peer(2), join, true, send));
    EXPECT_FALSE(control.abort_import(payload.handoff_id, "wrong", d));
    EXPECT_TRUE(control.release_retired_destination(d));
    EXPECT_FALSE(control.release_retired_destination(d));
}
}
