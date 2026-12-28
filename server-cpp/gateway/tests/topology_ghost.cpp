#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <barrier>
#include <cstdlib>
#include <gtest/gtest.h>
#include <packets.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/stores_connection.hpp>
#include <seamless/gateway/topology.hpp>
#include <seamless/gateway/topology_codec.hpp>
#include <seamless/zone/ghost_system.hpp>

namespace seamless::gateway {
namespace {
using namespace std::chrono_literals;
using namespace netpacket::packets;
class CountingBus final : public IGhostTopology {
  public:
    explicit CountingBus(std::shared_ptr<IGhostTopology> inner) : inner_(std::move(inner)) {}
    std::map<std::pair<GhostLeaseRole, int>, int> reads;
    bool release_enabled{true};
    std::function<void(int, bool)> before_read;
    std::vector<std::vector<GhostBusEnvelope>> batches;
    std::function<void(std::vector<bool> &)> after_publish;
    std::optional<GhostTopologyLease> try_acquire(GhostLeaseRole r, const GhostZoneEpoch &z, std::string_view g,
                                                  common::AuthTime::duration ttl) override {
        return shifted(inner_->try_acquire(r, z, g, ttl));
    }
    // Redis dates leases by its own clock. The skew keeps them valid for a test that moves its clock on.
    std::function<common::AuthTime::duration()> skew;
    std::optional<GhostTopologyLease> shifted(std::optional<GhostTopologyLease> lease) const {
        if (lease && skew)
            lease->expires_utc += skew();
        return lease;
    }
    std::optional<GhostTopologyLease> try_renew(const GhostTopologyLease &l, common::AuthTime::duration ttl) override {
        return shifted(inner_->try_renew(l, ttl));
    }
    std::function<void()> before_release;
    bool try_release(const GhostTopologyLease &l) override {
        if (before_release)
            before_release();
        return release_enabled && inner_->try_release(l);
    }
    bool try_get_lease(GhostLeaseRole r, int id, GhostTopologyLease &l) override {
        ++reads[{r, id}];
        const bool found = inner_->try_get_lease(r, id, l);
        if (found && skew)
            l.expires_utc += skew();
        return found;
    }
    std::string publish(const GhostBusEnvelope &e) override { return inner_->publish(e); }
    std::vector<bool> publish_batch(const std::vector<GhostBusEnvelope> &es) override {
        batches.push_back(es);
        auto result = inner_->publish_batch(es);
        if (after_publish)
            after_publish(result);
        return result;
    }
    bool try_publish_snapshot_request(const GhostBusEnvelope &e, const GhostTopologyLease &l,
                                      common::AuthTime::duration b) override {
        return inner_->try_publish_snapshot_request(e, l, b);
    }
    std::vector<StoreStreamEntry> read(int id, std::string_view cursor, int count) override {
        if (before_read)
            before_read(id, false);
        return inner_->read(id, cursor, count);
    }
    int announcements{};
    GatewayAnnouncement announce_gateway(std::string_view id, common::AuthTime::duration ttl) override {
        ++announcements;
        if (announce_fails)
            throw std::runtime_error("Redis command timed out");
        auto result = inner_->announce_gateway(id, ttl);
        if (!other.empty())
            result.others.push_back(other);
        return result;
    }
    void retire_gateway(std::string_view id) override { inner_->retire_gateway(id); }
    bool announce_fails{};
    std::string other;
    bool has_gameplay_history(int id) override { return inner_->has_gameplay_history(id); }
    std::vector<int> get_known_targets(int id) override { return inner_->get_known_targets(id); }
    std::vector<StoreStreamEntry> read_control(int id, std::string_view cursor, int count) override {
        if (before_read)
            before_read(id, true);
        return inner_->read_control(id, cursor, count);
    }

  private:
    std::shared_ptr<IGhostTopology> inner_;
};
class GhostTestClock final : public Clock {
  public:
    common::AuthTime now = std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now());
    mutable std::chrono::steady_clock::time_point steady{};
    std::chrono::milliseconds step{};
    common::AuthTime utc() const override { return now; }
    std::chrono::steady_clock::time_point monotonic() const override {
        auto result = steady;
        steady += step;
        return result;
    }
};
class TopologyGhost : public testing::Test {
  protected:
    struct Sink final : SendPort {
        std::vector<Frame> frames;
        bool enqueue(PeerKey peer, lnl::View bytes, unsigned channel, lnl::DeliveryMethod mode) override {
            frames.push_back({peer, {bytes.begin(), bytes.end()}, channel, mode});
            return true;
        }
        void flush() override {}
    } sink;
    GhostTestClock clock;
    std::shared_ptr<CountingBus> bus;
    std::string prefix;
    std::unique_ptr<Ports> ports;
    std::unique_ptr<store_detail::Connection> db;
    void SetUp() override {
        const char *endpoint = std::getenv("GW_STORES_TEST_REDIS");
        if (!endpoint)
            GTEST_SKIP() << "Requires dedicated Redis";
        Options o;
        o.gateway_id = "a";
        o.ghost_transport_direct = direct_transport();
        o.redis_connection = endpoint;
        prefix = "ghost-" + common::make_guid().value();
        db = std::make_unique<store_detail::Connection>(endpoint);
        ports = std::make_unique<Ports>(sink, o, &clock);
        ports->stores = make_redis_stores(endpoint, prefix, "a");
        bus = std::make_shared<CountingBus>(ports->stores->ghost_topology);
        ports->stores->ghost_topology = bus;
        register_topology(*ports);
        ports->start();
    }
    virtual bool direct_transport() const { return false; }
    bool add(int id) {
        auto manager = "manager" + std::to_string(id), name = "zone" + std::to_string(id);
        auto expiry = std::chrono::floor<std::chrono::milliseconds>(ports->clock.utc() + 5min);
        boost::json::object record{{"id", manager},
                                   {"z", id},
                                   {"g", 1},
                                   {"n", name},
                                   {"ip", "127.0.0.1"},
                                   {"p", 9000 + id},
                                   {"e", expiry.time_since_epoch().count()}};
        db->command({"HSET", prefix + ":{zone-registry}:zones", manager, boost::json::serialize(record)});
        if (!verify_zone_registration(*ports, id, manager, name, 1))
            return false;
        auto zone = std::make_shared<ZoneConnection>();
        zone->zone_id = id;
        zone->zone_name = name;
        zone->zone_manager_id = manager;
        zone->coordinate_frame = {10.0 * id, 0, 0};
        zone->peer = {SocketSide::zone, test_peer(id), 1};
        ports->state.zones.publish_registration({"127.0.0.1", static_cast<std::uint16_t>(9000 + id)}, zone);
        return true;
    }
    template <class T> void send(const T &packet) {
        netpacket::NetDataWriter w;
        ASSERT_TRUE(netpacket::NetPacketProcessor::write(w, packet));
        auto peer = ports->state.zones.find_by_id(1)->peer;
        EXPECT_EQ(ports->receive({peer, 1, lnl::DeliveryMethod::reliable_ordered}, w.bytes()),
                  netpacket::ReadResult::ok);
    }
};
// Exact output of tests/compare/topology/Program.cs using the original C# packet declarations.
TEST(TopologyGhostCodec, MatchesSystemTextJsonPayloadBytes) {
    EntityGhostUpdatePacket u;
    u.coordinate_protocol_version = 1;
    u.origin_x = 1e16;
    u.origin_y = 1e17;
    u.origin_z = -0.0;
    u.source_zone_id = 1;
    u.source_zone_manager_id = "雪<&+";
    u.source_zone_generation = INT64_MAX;
    u.entity_id = 5;
    u.snapshot_sequence = UINT32_MAX;
    u.session_id = "s";
    u.entity_type = "😀";
    u.x = 0.1f;
    u.y = -1e-5f;
    u.z = 16777216.0f;
    u.velocity_x = 1e8f;
    u.velocity_y = 1e9f;
    u.velocity_z = std::numeric_limits<float>::denorm_min();
    auto update = ghost_codec::encode(u, UINT64_MAX, 2);
    EXPECT_EQ(
        std::string(update.begin(), update.end()),
        R"json({"CoordinateProtocolVersion":1,"OriginX":10000000000000000,"OriginY":1E+17,"OriginZ":-0,"SourceZoneId":1,"SourceZoneManagerId":"\u96EA\u003C\u0026\u002B","SourceZoneGeneration":9223372036854775807,"StreamGeneration":18446744073709551615,"StreamSequence":2,"EntityId":5,"SnapshotSequence":4294967295,"SessionId":"s","EntityType":"\uD83D\uDE00","X":0.1,"Y":-1E-05,"Z":16777216,"VelocityX":100000000,"VelocityY":1E+09,"VelocityZ":1E-45})json");
    EntityGhostRemovePacket r;
    r.source_zone_manager_id = "雪";
    auto remove = ghost_codec::encode(r, 1, UINT64_MAX);
    EXPECT_EQ(
        std::string(remove.begin(), remove.end()),
        R"json({"SourceZoneId":0,"SourceZoneManagerId":"\u96EA","SourceZoneGeneration":0,"StreamGeneration":1,"StreamSequence":18446744073709551615,"EntityId":0})json");
}
TEST_F(TopologyGhost, LeaseExpiryFencesBothOldRoles) {
    ASSERT_TRUE(add(1));
    remove_zone(*ports, 1);
    std::vector<GhostTopologyLease> old;
    for (auto role : {GhostLeaseRole::relay, GhostLeaseRole::delivery}) {
        auto lease = bus->try_acquire(role, {1, "manager1", 1}, "a", 150ms);
        ASSERT_TRUE(lease);
        EXPECT_FALSE(bus->try_acquire(role, lease->zone, "b", 150ms));
        old.push_back(*lease);
    }
    std::this_thread::sleep_for(220ms);
    for (auto &lease : old) {
        auto replacement = bus->try_acquire(lease.role, lease.zone, "b", 2s);
        ASSERT_TRUE(replacement);
        EXPECT_GT(replacement->fencing_token, lease.fencing_token);
        EXPECT_FALSE(bus->try_renew(lease, 2s));
        EXPECT_FALSE(bus->try_release(lease));
    }
}
TEST_F(TopologyGhost, ConcurrentAcquireHasOneOwner) {
    ASSERT_TRUE(add(1));
    remove_zone(*ports, 1);
    auto other = make_redis_stores(std::getenv("GW_STORES_TEST_REDIS"), prefix, "b");
    std::barrier gate(2);
    auto acquire = [&](IGhostTopology &store, std::string_view owner) {
        gate.arrive_and_wait();
        return store.try_acquire(GhostLeaseRole::relay, {1, "manager1", 1}, owner, 2s).has_value();
    };
    auto first = std::async(std::launch::async, [&] { return acquire(*bus, "a"); });
    auto second = acquire(*other->ghost_topology, "b");
    EXPECT_NE(first.get(), second);
}
TEST_F(TopologyGhost, LowerRegistryGenerationPreemptsAnActiveDeliveryLease) {
    ASSERT_TRUE(add(1));
    auto key = prefix + ":{zone-registry}:zones";
    auto record = boost::json::parse(store_detail::scalar(*db->command({"HGET", key, "manager1"})));
    record.as_object()["g"] = 500;
    db->command({"HSET", key, "manager1", boost::json::serialize(record)});
    auto old = bus->try_acquire(GhostLeaseRole::delivery, {1, "manager1", 500}, "a", 2s);
    ASSERT_TRUE(old);
    EXPECT_FALSE(bus->try_acquire(GhostLeaseRole::delivery, old->zone, "b", 2s));
    record.as_object()["g"] = 3;
    db->command({"HSET", key, "manager1", boost::json::serialize(record)});
    auto current = bus->try_acquire(GhostLeaseRole::delivery, {1, "manager1", 3}, "b", 2s);
    ASSERT_TRUE(current);
    EXPECT_GT(current->fencing_token, old->fencing_token);
    EXPECT_FALSE(bus->try_renew(*old, 2s));
    EXPECT_FALSE(bus->try_release(*old));
}
TEST_F(TopologyGhost, StalePublishFencesAndWrongEpochAreRejected) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    GhostTopologyLease s, d;
    ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::relay, 1, s));
    ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::delivery, 2, d));
    EXPECT_FALSE(bus->try_acquire(GhostLeaseRole::relay, {1, "wrong", 1}, "c", 2s));
    ASSERT_TRUE(bus->try_release(s));
    ASSERT_TRUE(bus->try_release(d));
    auto new_s = bus->try_acquire(s.role, s.zone, "a", 2s);
    auto new_d = bus->try_acquire(d.role, d.zone, "b", 2s);
    ASSERT_TRUE(new_s && new_d);
    auto make = [&](const auto &relay, const auto &delivery) {
        return ghost_codec::envelope(relay, delivery, 1, 1, GhostEnvelopeKind::update, {42}, clock.now);
    };
    EXPECT_FALSE(bus->publish(make(*new_s, *new_d)).empty());
    EXPECT_THROW(bus->publish(make(s, *new_d)), std::exception);
    EXPECT_THROW(bus->publish(make(*new_s, d)), std::exception);
    EXPECT_EQ(bus->read(2, "0-0", 10).size(), 1u);
}
TEST_F(TopologyGhost, SnapshotRequestsUseSeparateDeduplicatedControlStream) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    GhostTopologyLease s, d;
    ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::relay, 1, s));
    ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::delivery, 2, d));
    auto request = ghost_codec::envelope(s, d, 100, 1, GhostEnvelopeKind::snapshot_request, {}, clock.now);
    ASSERT_TRUE(bus->try_publish_snapshot_request(request, d, 1s));
    request.message_id = "duplicate";
    EXPECT_FALSE(bus->try_publish_snapshot_request(request, d, 1s));
    EXPECT_EQ(bus->read_control(1, "0-0", 10).size(), 1u);
    EXPECT_TRUE(bus->read(2, "0-0", 10).empty());
}
TEST_F(TopologyGhost, StarterTownUsesRegisteredEdgesAndIsolationInBothDirections) {
    EXPECT_FALSE(named_starter_town_transfer_allowed(*ports, "STARTERTOWNEAST", "StarterTownWest"));
    EXPECT_TRUE(named_starter_town_transfer_allowed(*ports, "startertown", "StarterTownEast"));
    register_zone_pair(*ports, "StarterTownWest", "StarterTownEast");
    EXPECT_TRUE(named_starter_town_transfer_allowed(*ports, "StarterTownEast", "StarterTownWest"));
    EXPECT_THROW(register_isolated_zone(*ports, " "), std::invalid_argument);
    register_isolated_zone(*ports, "startertownwest");
    EXPECT_FALSE(named_starter_town_transfer_allowed(*ports, "StarterTownEast", "StarterTownWest"));
    EXPECT_FALSE(named_starter_town_transfer_allowed(*ports, "StarterTownWest", "StarterTown"));
    EXPECT_TRUE(named_starter_town_transfer_allowed(*ports, "Other", "StarterTownWest"));
}
TEST_F(TopologyGhost, MissingOrMismatchedRegistryEpochFailsClosed) {
    EXPECT_FALSE(verify_zone_registration(*ports, 1, "manager1", "zone1", 1));
    ASSERT_TRUE(add(1));
    EXPECT_FALSE(verify_zone_registration(*ports, 1, "manager1", "zone1", 2));
    EXPECT_FALSE(verify_zone_registration(*ports, 1, "manager2", "zone1", 1));
}
TEST_F(TopologyGhost, UnavailableRegistryDoesNotRequireTheZonePeerToRegisterAgain) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    const auto key = prefix + ":{zone-registry}:zones";
    const auto backup = key + ":backup";
    db->command({"RENAME", key, backup});
    db->command({"SET", key, "temporarily unreadable"});

    EntityGhostUpdatePacket outage;
    outage.entity_id = 71002;
    send(outage);
    EXPECT_NO_THROW(ports->run(Stage::ghost_drain));
    EXPECT_TRUE(bus->batches.empty());
    EXPECT_TRUE(sink.frames.empty());
    EXPECT_FALSE(verify_zone_registration(*ports, 1, "manager1", "zone1", 1));
    send(outage);

    db->command({"RENAME", backup, key});
    clock.now += 300ms;
    ports->run(Stage::ghost_drain);

    EntityGhostUpdatePacket recovered;
    recovered.entity_id = 71003;
    send(recovered);
    clock.now += 300ms;
    ports->run(Stage::ghost_drain);
    ASSERT_FALSE(bus->batches.empty());
    ASSERT_FALSE(sink.frames.empty());
    netpacket::NetPacketProcessor processor;
    bool delivered = false;
    processor.subscribe<EntityGhostUpdatePacket>([&](const auto &update) {
        if (update.entity_id == recovered.entity_id)
            delivered = true;
    });
    for (const auto &frame : sink.frames) {
        netpacket::NetDataReader reader(frame.payload);
        EXPECT_EQ(processor.read_all_packets(reader), netpacket::ReadResult::ok);
    }
    EXPECT_TRUE(delivered);
}
TEST_F(TopologyGhost, ChangedRegistryGenerationDoesNotAuthorizeAnOldPeer) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    const auto key = prefix + ":{zone-registry}:zones";
    auto registered = db->command({"HGET", key, "manager1"});
    auto record = boost::json::parse(store_detail::scalar(*registered));
    record.as_object()["g"] = 2;
    const auto backup = key + ":backup";
    db->command({"RENAME", key, backup});
    db->command({"SET", key, "temporarily unreadable"});

    EntityGhostUpdatePacket update;
    update.entity_id = 71004;
    send(update);
    ports->run(Stage::ghost_drain);
    db->command({"HSET", backup, "manager1", boost::json::serialize(record)});
    db->command({"RENAME", backup, key});
    clock.now += 300ms;
    ports->run(Stage::ghost_drain);
    send(update);
    clock.now += 300ms;
    ports->run(Stage::ghost_drain);
    EXPECT_TRUE(bus->batches.empty());
    EXPECT_TRUE(sink.frames.empty());
}
TEST_F(TopologyGhost, ExpiredRegistryEntryDoesNotAuthorizeAnOldPeerAfterRenewal) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    const auto key = prefix + ":{zone-registry}:zones";
    auto registered = db->command({"HGET", key, "manager1"});
    const auto previous = store_detail::scalar(*registered);
    auto record = boost::json::parse(previous);
    record.as_object()["e"] = 0;
    db->command({"HSET", key, "manager1", boost::json::serialize(record)});
    // A removal can be the only registry read before a heartbeat revives the expired generation.
    EntityGhostRemovePacket expired;
    expired.entity_id = 71005;
    send(expired);
    EXPECT_TRUE(bus->batches.empty());

    db->command({"HSET", key, "manager1", previous});
    EntityGhostUpdatePacket update;
    update.entity_id = 71005;
    send(update);
    clock.now += 300ms;
    ports->run(Stage::ghost_drain);
    EXPECT_TRUE(bus->batches.empty());
    EXPECT_TRUE(sink.frames.empty());
}
TEST_F(TopologyGhost, QueuedUpdatesCoalesceAndUseTheRegistrationFrame) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    EntityGhostUpdatePacket update;
    update.entity_id = 11;
    update.x = 1;
    send(update);
    update.x = 7;
    update.origin_x = 9000;
    send(update);
    EXPECT_TRUE(ports->stores->ghost_topology->read(2, "0-0", 128).empty());
    ports->run(Stage::ghost_drain);
    auto rows = ports->stores->ghost_topology->read(2, "0-0", 128);
    ASSERT_EQ(rows.size(), 3u);
    auto body = parse_ghost_stream_entry(rows[1]);
    ASSERT_TRUE(body);
    EXPECT_EQ(body->kind, GhostEnvelopeKind::update);
    ASSERT_EQ(sink.frames.size(), 1u);
    netpacket::NetPacketProcessor processor;
    bool delivered = false;
    processor.subscribe<EntityGhostUpdatePacket>([&](const auto &a) {
        delivered = true;
        EXPECT_EQ(a.x, -3.f);
        EXPECT_EQ(a.origin_x, 20);
        EXPECT_EQ(a.source_zone_id, 1);
        EXPECT_EQ(a.source_zone_manager_id, "manager1");
        EXPECT_EQ(a.source_zone_generation, 1);
    });
    netpacket::NetDataReader reader(sink.frames.front().payload);
    EXPECT_EQ(processor.read_all_packets(reader), netpacket::ReadResult::ok);
    EXPECT_TRUE(delivered);
}
TEST_F(TopologyGhost, RemoveDropsAnEarlierQueuedUpdate) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    EntityGhostUpdatePacket update;
    update.entity_id = 7;
    send(update);
    EntityGhostRemovePacket remove;
    remove.entity_id = 7;
    send(remove);
    ports->run(Stage::ghost_drain);
    auto rows = ports->stores->ghost_topology->read(2, "0-0", 128);
    ASSERT_EQ(rows.size(), 3u);
    auto body = parse_ghost_stream_entry(rows[1]);
    ASSERT_TRUE(body);
    EXPECT_EQ(body->kind, GhostEnvelopeKind::remove);
    ASSERT_EQ(sink.frames.size(), 1u);
}
TEST_F(TopologyGhost, NonFiniteUpdateDoesNotPoisonNextValidEntity) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    EntityGhostUpdatePacket update;
    update.entity_id = 7;
    update.x = std::numeric_limits<float>::quiet_NaN();
    send(update);
    ports->run(Stage::ghost_drain);
    EXPECT_TRUE(ports->stores->ghost_topology->read(2, "0-0", 128).empty());
    update.x = 14;
    send(update);
    ports->run(Stage::ghost_drain);
    EXPECT_EQ(ports->stores->ghost_topology->read(2, "0-0", 128).size(), 3u);
}
TEST_F(TopologyGhost, WaitingTargetBuffersEvenWhenCurrentZoneBindingIsAcknowledged) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    auto s = std::make_shared<GatewaySession>();
    s->session_id = "session-1";
    s->zone_peer = ports->state.zones.find_by_id(2)->peer;
    s->pending_transfer_zone_peer = ports->state.zones.find_by_id(1)->peer;
    s->pending_transfer_sequence = 4;
    s->current_zone_binding_nonce = "valid";
    s->client_peer = {SocketSide::client, test_peer(10), 1};
    ports->state.sessions.publish_session(s);
    send(TargetedPacket{s->session_id, 3, {0}});
    send(TargetedPacket{s->session_id, 4, {1, 2}});
    EXPECT_EQ(s->pending_transfer_payloads, (std::vector<lnl::Bytes>{{1, 2}}));
    EXPECT_TRUE(sink.frames.empty());
}
TEST_F(TopologyGhost, ReplacedEpochDropsQueuedUpdate) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    EntityGhostUpdatePacket update;
    update.entity_id = 11;
    send(update);
    auto reply = db->command({"HGET", prefix + ":{zone-registry}:zones", "manager1"});
    auto record = boost::json::parse(store_detail::scalar(*reply));
    record.as_object()["g"] = 2;
    db->command({"HSET", prefix + ":{zone-registry}:zones", "manager1", boost::json::serialize(record)});
    ASSERT_TRUE(verify_zone_registration(*ports, 1, "manager1", "zone1", 2));
    ports->run(Stage::ghost_drain);
    EXPECT_TRUE(ports->stores->ghost_topology->read(2, "0-0", 128).empty());
}
TEST_F(TopologyGhost, FrameSerializationFailurePropagatesLocallyAndRetriesStreamDelivery) {
    ASSERT_TRUE(add(1));
    SessionOwnership owner;
    ASSERT_TRUE(ports->stores->session_owners->try_acquire("s", "a", 1, clock.now, 1min, owner));
    auto s = std::make_shared<GatewaySession>();
    s->session_id = "s";
    s->client_peer = {SocketSide::client, test_peer(10), 1};
    s->zone_peer = ports->state.zones.find_by_id(1)->peer;
    s->current_zone_id = 1;
    s->ownership_fencing_token = owner.fencing_token;
    // Inject a value which NetDataWriter cannot serialize.
    s->current_zone_binding_nonce = std::string(65535, 'n');
    ports->state.sessions.publish_session(s);
    ports->peer_is_connected = [](auto) { return true; };
    TargetedMovementSnapshotPacket movement{s->session_id, s->current_transfer_sequence, 1, {1}};
    EXPECT_THROW(send(movement), PacketSerializationError);
    TargetedForwardEnvelope envelope{"retry", "b", "a", "s", owner.fencing_token, 1, s->current_transfer_sequence,
                                     TargetedForwardKind::reliable_gameplay, {1}, clock.now};
    ports->stores->targeted_forward_publisher->publish(envelope, clock.now);
    ports->run(Stage::targeted);
    EXPECT_TRUE(sink.frames.empty());
    s->current_zone_binding_nonce = "valid";
    clock.now += 20ms;
    ports->run(Stage::targeted);
    ASSERT_EQ(sink.frames.size(), 1u);
    EXPECT_EQ(sink.frames[0].channel, 0u);
}
TEST_F(TopologyGhost, RouteValidatorRequiresCurrentOwnerFenceZoneAndTransferBeforeAck) {
    using D = TargetedForwardDisposition;
    SessionOwnership owner;
    ASSERT_TRUE(ports->stores->session_owners->try_acquire("session-1", "a", 2, ports->clock.utc(), 1min, owner));
    TargetedForwardEnvelope envelope{"route",
                                     "b",
                                     "a",
                                     "session-1",
                                     owner.fencing_token,
                                     2,
                                     4,
                                     TargetedForwardKind::reliable_gameplay,
                                     {1},
                                     ports->clock.utc()};
    struct Probe final : ITargetedForwardConsumer {
        std::function<void(const Sink &)> verify;
        int drain(int, common::AuthTime, const Sink &preflight, const Sink &) override {
            verify(preflight);
            return 1;
        }
    };
    auto probe = std::make_shared<Probe>();
    bool ran = false;
    probe->verify = [&](const ITargetedForwardConsumer::Sink &check) {
        ran = true;
        EXPECT_EQ(check(envelope), D::retry);
        auto s = std::make_shared<GatewaySession>();
        s->session_id = "session-1";
        s->ownership_fencing_token = owner.fencing_token;
        s->current_zone_id = 2;
        s->current_transfer_sequence = 4;
        ports->state.sessions.publish_session(s);
        ports->peer_is_connected = [](auto) { return true; };
        EXPECT_EQ(check(envelope), D::accept);
        ports->peer_is_connected = [](auto) { return false; };
        EXPECT_EQ(check(envelope), D::retry);
        ports->peer_is_connected = [](auto) { return true; };
        ++s->ownership_fencing_token;
        EXPECT_EQ(check(envelope), D::reject);
        --s->ownership_fencing_token;
        ++s->current_zone_id;
        EXPECT_EQ(check(envelope), D::reject);
        --s->current_zone_id;
        --s->current_transfer_sequence;
        EXPECT_EQ(check(envelope), D::reject);
        ++s->current_transfer_sequence;
        ASSERT_TRUE(ports->stores->session_owners->try_release("session-1", "a", owner.fencing_token));
        EXPECT_EQ(check(envelope), D::reject);
    };
    ports->stores->targeted_forward_consumer = probe;
    ports->run(Stage::targeted);
    EXPECT_TRUE(ran);
}
TEST_F(TopologyGhost, FlushReadsDeliveryLeaseOncePerFlushAndTickReadsRelayOnce) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    for (int id = 1; id <= 100; ++id) {
        EntityGhostUpdatePacket u;
        u.entity_id = id;
        send(u);
    }
    bus->reads.clear();
    ports->run(Stage::ghost_drain);
    EXPECT_EQ((bus->reads[{GhostLeaseRole::delivery, 2}]), 1);
    EXPECT_EQ((bus->reads[{GhostLeaseRole::relay, 1}]), 1);
    EXPECT_EQ(sink.frames.size(), 100u);
    bus->reads.clear();
    EntityGhostUpdatePacket update;
    update.entity_id = 100;
    send(update);
    clock.now += 250ms;
    ports->run(Stage::ghost_drain);
    EXPECT_EQ((bus->reads[{GhostLeaseRole::delivery, 2}]), 1);
    EXPECT_EQ((bus->reads[{GhostLeaseRole::relay, 1}]), 1);
    bus->reads.clear();
    clock.now += 250ms;
    ports->run(Stage::ghost_drain);
    EXPECT_EQ((bus->reads[{GhostLeaseRole::relay, 1}]), 0);
}
TEST_F(TopologyGhost, RemoveSnapshotPutsSortedUpdatesBeforeRemoveAndEnd) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    for (int id : {42, 9, 12}) {
        EntityGhostUpdatePacket u;
        u.entity_id = id;
        send(u);
    }
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(bus->batches.size(), 1u);
    ASSERT_EQ(bus->batches[0].size(), 5u);
    EntityGhostRemovePacket removed;
    removed.entity_id = 12;
    clock.now += 10s; // The route is due for a restart, which sends the remaining ghosts again.
    send(removed);
    EXPECT_EQ(bus->batches.size(), 1u);
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(bus->batches.size(), 2u);
    const auto &batch = bus->batches[1];
    ASSERT_EQ(batch.size(), 6u);
    EXPECT_EQ(batch[0].kind, GhostEnvelopeKind::snapshot_begin);
    EXPECT_EQ(batch[4].kind, GhostEnvelopeKind::remove);
    EXPECT_EQ(batch[5].kind, GhostEnvelopeKind::snapshot_end);
    for (std::size_t i = 0; i < batch.size(); ++i)
        EXPECT_EQ(batch[i].stream_sequence, i + 1);
    // The removed ghost's last update comes just before its removal: a Zone needs it on this generation.
    for (std::size_t i = 1; i <= 3; ++i) {
        EXPECT_EQ(batch[i].kind, GhostEnvelopeKind::update);
        auto &data = batch[i].payload;
        auto json = boost::json::parse(std::string(data.begin(), data.end()));
        EXPECT_EQ(json.as_object().at("EntityId").as_int64(), i == 1 ? 9 : i == 2 ? 42 : 12);
    }
}
// Feeds everything delivered to zone 2 to the Zone's own receiver.
class GhostRemoval : public TopologyGhost {
  protected:
    zone::GhostSystem receiver{0};
    float zone_time{};
    std::map<int, std::set<std::uint64_t>> generations;
    int updates{}, removes{}, refused{};
    void SetUp() override {
        TopologyGhost::SetUp();
        if (IsSkipped())
            return;
        clock.now -= 25s; // Redis accepts envelopes dated at most 30 s ahead of its own clock.
        bus->skew = [this] {
            return clock.now - std::chrono::time_point_cast<common::AuthTime::duration>(std::chrono::system_clock::now());
        };
        ASSERT_TRUE(add(1));
        ASSERT_TRUE(add(2));
    }
    void put(int id, float x = 0, std::uint32_t snapshot = 1) {
        EntityGhostUpdatePacket u;
        u.entity_id = id;
        u.x = x;
        u.snapshot_sequence = snapshot;
        send(u);
    }
    void remove(int id) {
        EntityGhostRemovePacket r;
        r.entity_id = id;
        send(r);
    }
    void deliver() {
        netpacket::NetPacketProcessor processor;
        processor.subscribe<EntityGhostUpdatePacket>([&](const auto &u) {
            ++updates;
            generations[u.entity_id].insert(u.stream_generation);
            refused += receiver.receive(u, true, 2, false, zone_time) == zone::GhostDecision::reject;
        });
        processor.subscribe<EntityGhostRemovePacket>([&](const auto &r) {
            ++removes;
            refused += !receiver.receive(r, true);
        });
        const auto target = ports->state.zones.find_by_id(2)->peer;
        for (auto &frame : sink.frames)
            if (frame.peer == target) {
                netpacket::NetDataReader reader(frame.payload);
                EXPECT_EQ(processor.read_all_packets(reader), netpacket::ReadResult::ok);
            }
        sink.frames.clear();
    }
    void turn(std::chrono::milliseconds step = 250ms) {
        clock.now += step;
        zone_time += std::chrono::duration<float>(step).count();
        ports->run(Stage::ghost_drain);
        deliver();
    }
    std::size_t rows(std::size_t from) const {
        std::size_t result = 0;
        for (; from < bus->batches.size(); ++from)
            result += bus->batches[from].size();
        return result;
    }
};
TEST_F(GhostRemoval, TenRemovalsOfAHundredGhostsLeaveTheOthersOnTheirGeneration) {
    for (int id = 1; id <= 100; ++id)
        put(id);
    turn();
    turn();
    ASSERT_EQ(updates, 100);
    const auto before = bus->batches.size();
    for (int id = 91; id <= 100; ++id)
        remove(id);
    turn();
    EXPECT_EQ(rows(before), 12u); // Ten removals and the empty snapshot. It was 975.
    EXPECT_EQ(removes, 10);
    EXPECT_EQ(updates, 100);
    for (int id = 1; id <= 100; ++id)
        EXPECT_EQ(receiver.display(id).has_value(), id <= 90) << id;
    for (int id = 1; id <= 90; ++id)
        put(id, 5, 2);
    turn();
    EXPECT_EQ(updates, 190);
    EXPECT_EQ(refused, 0);
    EXPECT_EQ(generations[1].size(), 1u);
    EXPECT_FLOAT_EQ(receiver.display(1)->x, 5 - 10); // Zone 2 lies 10 m further along X.
}
TEST_F(GhostRemoval, AnEntityThatReturnsIsShownAgainWithTheOthers) {
    put(1);
    put(2);
    turn();
    remove(2);
    turn();
    EXPECT_FALSE(receiver.display(2));
    put(2, 7);
    turn();
    ASSERT_TRUE(receiver.display(2));
    // Removed and back between two turns.
    remove(2);
    put(2, 9);
    turn();
    ASSERT_TRUE(receiver.display(2));
    EXPECT_FLOAT_EQ(receiver.display(2)->x, 9 - 10);
    put(1, 3, 2);
    turn();
    EXPECT_FLOAT_EQ(receiver.display(1)->x, 3 - 10);
    EXPECT_EQ(refused, 0);
}
TEST_F(GhostRemoval, ARemovedEntityNeverReturnsFromALaterSnapshot) {
    put(1);
    put(2);
    turn();
    // Redis cannot be reached when the removal arrives.
    const auto key = prefix + ":{zone-registry}:zones";
    db->command({"RENAME", key, key + ":backup"});
    db->command({"SET", key, "unreadable"});
    turn();
    remove(2);
    turn();
    db->command({"RENAME", key + ":backup", key});
    // The leases were taken again meanwhile, so the removal itself may be lost: the Zone's timeout applies.
    for (int i = 0; i < 60; ++i) { // Across several route restarts.
        put(1, static_cast<float>(i), static_cast<std::uint32_t>(i + 2));
        turn();
        receiver.sweep(zone_time);
        ASSERT_FALSE(i >= 13 && receiver.display(2)) << i;
    }
    EXPECT_GT(generations[1].size(), 1u);
    EXPECT_TRUE(receiver.display(1));
}
TEST_F(GhostRemoval, AGhostTheZoneTimedOutComesBackWithinOneRouteLifetime) {
    put(1);
    turn();
    zone_time += 4; // Longer than the Zone's 3 s timeout.
    ASSERT_EQ(receiver.sweep(zone_time), std::vector<int>{1});
    int turns = 0;
    while (!receiver.display(1) && turns < 60) {
        put(1, 1, static_cast<std::uint32_t>(++turns + 1));
        turn();
    }
    EXPECT_LE(turns, 41); // 10 s.
}
TEST_F(GhostRemoval, ARestartedGatewayContinuesAboveTheGenerationsZonesHaveSeen) {
    put(1);
    turn();
    for (int i = 0; i < 5; ++i) { // Each return starts a new generation.
        remove(2);
        put(2);
        turn();
    }
    ports->stop();
    ports->start();
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    refused = 0;
    put(1, 6, 9);
    for (int i = 0; i < 3; ++i)
        turn();
    EXPECT_EQ(refused, 0);
    EXPECT_FLOAT_EQ(receiver.display(1)->x, 6 - 10);
}
TEST_F(GhostRemoval, ASuccessorWhoseClockIsBehindIsAcceptedAtOnce) {
    clock.now += 50s; // 25 s ahead of Redis. Envelopes further off than this are refused by the store.
    put(1);
    turn();
    ASSERT_TRUE(receiver.display(1));
    ports->stop();
    clock.now -= 54s;
    ports->start();
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    refused = 0;
    put(1, 6, 9);
    for (int i = 0; i < 3; ++i)
        turn();
    EXPECT_EQ(refused, 0);
    EXPECT_FLOAT_EQ(receiver.display(1)->x, 6 - 10);
}
TEST_F(GhostRemoval, GenerationsRiseWhileTheClockStepsBack) {
    put(2);
    turn();
    for (int i = 0; i < 5; ++i) {
        clock.now -= 5s;
        clock.steady -= 1s; // Not possible for a real monotonic clock: only the previous generation can help.
        remove(2);
        put(2, static_cast<float>(i));
        turn();
        ASSERT_TRUE(receiver.display(2)) << i;
        EXPECT_FLOAT_EQ(receiver.display(2)->x, static_cast<float>(i) - 10);
    }
    EXPECT_EQ(refused, 0);
}
TEST_F(TopologyGhost, NothingIsSentBeforeTheRedisClockIsKnown) {
    bus->announce_fails = true;
    EXPECT_FALSE(add(1));
    ports->run(Stage::ghost_drain);
    EXPECT_TRUE(bus->batches.empty());
    bus->announce_fails = false;
    clock.now += 1s;
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    EntityGhostUpdatePacket update;
    update.entity_id = 1;
    send(update);
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(bus->batches.size(), 1u);
    // Generations count 100 ns since 1970 on the Redis clock.
    const auto real = std::chrono::system_clock::now().time_since_epoch() / 100ns;
    EXPECT_NEAR(static_cast<double>(bus->batches[0][0].stream_generation), static_cast<double>(real), 1e8);
    const int before = bus->announcements;
    for (int i = 0; i < 1000; ++i) {
        clock.now += 1ms;
        ports->run(Stage::ghost_drain);
    }
    EXPECT_LE(bus->announcements, before + 1); // No round trip per turn.
}
TEST_F(GhostRemoval, ARegainedRelayLeaseDoesNotSendPosesFromBeforeItsLoss) {
    put(1, 1);
    put(3, 1);
    turn();
    ASSERT_TRUE(receiver.display(3));
    GhostTopologyLease held;
    ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::relay, 1, held));
    ASSERT_TRUE(bus->try_release(held));
    auto other = make_redis_stores(std::getenv("GW_STORES_TEST_REDIS"), prefix, "b");
    auto taken = other->ghost_topology->try_acquire(GhostLeaseRole::relay, held.zone, "b", 30s);
    ASSERT_TRUE(taken);
    turn(3s); // The cached lease is due for renewal, which fails.
    ASSERT_TRUE(other->ghost_topology->try_release(*taken));
    generations.clear();
    for (int i = 0; i < 4; ++i)
        turn();
    put(1, 8, 9); // What the Zone repeats within a second.
    for (int i = 0; i < 4; ++i)
        turn();
    EXPECT_FALSE(generations.contains(3)) << "a stale pose was sent";
    ASSERT_TRUE(receiver.display(1));
    EXPECT_FLOAT_EQ(receiver.display(1)->x, 8 - 10);
    EXPECT_EQ(refused, 0);
}
TEST_F(TopologyGhost, StopSkipsTheGhostLeasesOnceRedisIsLost) {
    ASSERT_TRUE(add(1));
    int releases = 0;
    bus->before_release = [&] {
        ++releases;
        throw StoreRedisTimeout("Redis command timed out");
    };
    ports->stop_redis_outages = store_redis_outages.load();
    ports->stop();
    EXPECT_EQ(releases, 1);
}
TEST_F(GhostRemoval, FiveHundredRemovalsArriveInOneTurnAndInSmallBatches) {
    for (int id = 1; id <= 500; ++id)
        put(id);
    for (int i = 0; i < 8; ++i)
        turn();
    ASSERT_EQ(updates, 500);
    const auto before = bus->batches.size();
    for (int id = 1; id <= 500; ++id)
        remove(id);
    for (int i = 0; i < 8; ++i)
        turn();
    EXPECT_EQ(rows(before), 502u);
    for (auto i = before; i < bus->batches.size(); ++i)
        EXPECT_LE(bus->batches[i].size(), 256u);
    EXPECT_EQ(removes, 500);
    EXPECT_EQ(refused, 0);
    EXPECT_FALSE(receiver.display(250));
}
class GhostDirect : public GhostRemoval {
  protected:
    bool direct_transport() const override { return true; }
    void arm() {
        for (int i = 0; i < 65; ++i)
            turn();
    }
    // Whether an update reaches the Zone without the Stream.
    bool bypasses(int id) {
        const auto before = updates;
        put(id, 2, 50);
        deliver();
        return updates == before + 1 && receiver.display(id);
    }
};
TEST_F(GhostDirect, ArmsAfterBeingAloneAndPassesTheZonesRules) {
    put(1);
    put(3);
    EXPECT_TRUE(sink.frames.empty()); // Redis until it has been the only Gateway for 15 s.
    turn();
    ASSERT_TRUE(receiver.display(1));
    testing::internal::CaptureStdout();
    arm();
    EXPECT_NE(testing::internal::GetCapturedStdout().find("Direct ghost transport is active"), std::string::npos);
    refused = 0;
    EXPECT_TRUE(bypasses(1));
    EXPECT_FLOAT_EQ(receiver.display(1)->x, 2 - 10);
    remove(3);
    deliver();
    EXPECT_FALSE(receiver.display(3));
    EXPECT_EQ(refused, 0);
    put(3, 4);
    deliver();
    EXPECT_TRUE(receiver.display(3));
    EXPECT_EQ(refused, 0);
}
TEST_F(GhostDirect, AnotherGatewayStopsItForGood) {
    arm();
    ASSERT_TRUE(bypasses(1));
    bus->other = "b/other";
    testing::internal::CaptureStderr();
    turn(1s);
    EXPECT_NE(testing::internal::GetCapturedStderr().find("[ERROR] GATEWAY_GHOST_TRANSPORT=direct"), std::string::npos);
    bus->other.clear();
    arm();
    EXPECT_FALSE(bypasses(1));
    refused = 0;
    turn();
    turn();
    EXPECT_EQ(refused, 0);
    EXPECT_FLOAT_EQ(receiver.display(1)->x, 2 - 10);
}
TEST_F(GhostDirect, NeverArmsWhileAnotherGatewayRuns) {
    bus->other = "b/other";
    testing::internal::CaptureStderr();
    arm();
    EXPECT_NE(testing::internal::GetCapturedStderr().find("Never use direct with more than one Gateway"),
              std::string::npos);
    EXPECT_FALSE(bypasses(1));
}
TEST_F(GhostDirect, StopsWhenItCanNoLongerCheckForOthers) {
    arm();
    ASSERT_TRUE(bypasses(1));
    bus->announce_fails = true;
    for (int i = 0; i < 14; ++i)
        turn(1s);
    EXPECT_TRUE(bypasses(1));
    turn(1s);
    turn(1s);
    EXPECT_FALSE(bypasses(1));
}
TEST_F(TopologyGhost, GatewaysSeeEachOtherUntilTheyRetire) {
    auto other = make_redis_stores(std::getenv("GW_STORES_TEST_REDIS"), prefix, "b");
    IGhostTopology &first = *bus, &second = *other->ghost_topology;
    EXPECT_TRUE(first.announce_gateway("a/1", 5s).others.empty());
    EXPECT_EQ(second.announce_gateway("a/2", 100ms).others, std::vector<std::string>{"a/1"});
    EXPECT_EQ(first.announce_gateway("a/1", 5s).others, std::vector<std::string>{"a/2"});
    std::this_thread::sleep_for(150ms);
    EXPECT_TRUE(first.announce_gateway("a/1", 5s).others.empty());
    first.retire_gateway("a/1");
    EXPECT_TRUE(second.announce_gateway("a/2", 5s).others.empty());
}
TEST_F(TopologyGhost, RejectedSnapshotStartsANewRoute) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    bus->after_publish = [](auto &result) { result.at(1) = false; };
    EntityGhostUpdatePacket update;
    update.entity_id = 1;
    send(update);
    ports->run(Stage::ghost_drain);
    bus->after_publish = {};
    update.x = 2;
    send(update);
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(bus->batches.size(), 2u);
    EXPECT_EQ(bus->batches[1].front().kind, GhostEnvelopeKind::snapshot_begin);
    EXPECT_GT(bus->batches[1].front().stream_generation, bus->batches[0].front().stream_generation);
}
TEST_F(TopologyGhost, FlushBudgetLeavesUnpublishedEntitiesInOrder) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    EntityGhostUpdatePacket update;
    for (int id = 100; id > 0; --id) {
        update.entity_id = id;
        send(update);
    }
    clock.step = 11ms;
    ports->run(Stage::ghost_drain);
    ASSERT_FALSE(sink.frames.empty());
    EXPECT_LT(sink.frames.size(), 100u);
    clock.step = 0ms;
    clock.now += 250ms;
    ports->run(Stage::ghost_drain);
    EXPECT_EQ(sink.frames.size(), 100u);
    std::vector<int> ids;
    netpacket::NetPacketProcessor processor;
    processor.subscribe<EntityGhostUpdatePacket>([&](const auto &u) { ids.push_back(u.entity_id); });
    for (auto &frame : sink.frames) {
        netpacket::NetDataReader r(frame.payload);
        EXPECT_EQ(processor.read_all_packets(r), netpacket::ReadResult::ok);
    }
    EXPECT_TRUE(std::ranges::is_sorted(ids));
}
TEST_F(TopologyGhost, DeliveryFailureRetriesTheSameBufferedSnapshot) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    auto target = ports->state.zones.retain_by_id(2);
    ports->state.zones.erase(target->peer);
    EntityGhostUpdatePacket update;
    update.entity_id = 11;
    send(update);
    ports->run(Stage::ghost_drain);
    EXPECT_TRUE(sink.frames.empty());
    auto z = std::make_shared<ZoneConnection>();
    z->zone_id = target->zone_id;
    z->zone_name = target->zone_name;
    z->zone_manager_id = target->zone_manager_id;
    z->peer = target->peer;
    z->coordinate_frame = target->coordinate_frame;
    ports->state.zones.publish_registration({"127.0.0.1", 9002}, z);
    clock.now += 250ms;
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(sink.frames.size(), 1u);
}
TEST_F(TopologyGhost, GlobalTopologyRoutesToRemoteOnlyTargetWithoutTakingItsLease) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    remove_zone(*ports, 2);
    ports->state.zones.erase(ports->state.zones.find_by_id(2)->peer);
    auto d = bus->try_acquire(GhostLeaseRole::delivery, {2, "manager2", 1}, "gateway-b", 5s);
    ASSERT_TRUE(d);
    EntityGhostUpdatePacket update;
    update.entity_id = 17;
    send(update);
    ports->run(Stage::ghost_drain);
    auto rows = bus->read(2, "0-0", 128);
    ASSERT_EQ(rows.size(), 3u);
    auto body = parse_ghost_stream_entry(rows[1]);
    ASSERT_TRUE(body);
    EXPECT_EQ(body->target_delivery_fence, d->fencing_token);
    EXPECT_EQ(body->source_gateway_id, "a");
    EXPECT_TRUE(sink.frames.empty());
    GhostTopologyLease current;
    ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::delivery, 2, current));
    EXPECT_EQ(current.gateway_id, "gateway-b");
}
TEST_F(TopologyGhost, LargeSnapshotStopsAfterFirstRejectedBatch) {
    ASSERT_TRUE(add(1));
    EntityGhostUpdatePacket u;
    for (int id = 1; id <= 300; ++id) {
        u.entity_id = id;
        send(u);
    }
    ports->run(Stage::ghost_drain);
    ASSERT_TRUE(add(2));
    bus->after_publish = [](auto &result) { result.at(100) = false; };
    u.entity_id = 301;
    send(u);
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(bus->batches.size(), 1u);
    EXPECT_EQ(bus->batches.front().size(), 256u);
    bus->after_publish = {};
    u.entity_id = 302;
    send(u);
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(bus->batches.size(), 3u);
    EXPECT_EQ(bus->batches[1].size(), 256u);
    EXPECT_EQ(bus->batches[2].size(), 48u);
    EXPECT_EQ(bus->batches[2].back().kind, GhostEnvelopeKind::snapshot_end);
    EXPECT_GT(bus->batches[1][0].stream_generation, bus->batches[0][0].stream_generation);
}
TEST_F(TopologyGhost, StopReleasesLeasesUnderOneSharedDeadline) {
    for (int id : {1, 2, 3})
        ASSERT_TRUE(add(id));
    int releases = 0;
    bus->before_release = [&] {
        ++releases;
        clock.steady += 600ms;
        throw std::runtime_error("Redis command timed out");
    };
    ports->stop();
    EXPECT_EQ(releases, 2); // Of six leases. The third would start after the 1 s deadline.
}
TEST_F(TopologyGhost, DeliveryLeaseFailoverMovesDrainToNewGateway) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    EntityGhostUpdatePacket update;
    update.entity_id = 1;
    send(update);
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(sink.frames.size(), 1u);
    // Simulate the former process disappearing with its Redis leases still live.
    bus->release_enabled = false;
    ports->stop();
    Sink second_sink;
    Options options;
    options.gateway_id = "b";
    auto endpoint = std::getenv("GW_STORES_TEST_REDIS");
    options.redis_connection = endpoint;
    Ports second{second_sink, options, &clock};
    second.stores = make_redis_stores(endpoint, prefix, "b");
    register_topology(second);
    second.start();
    for (int id : {1, 2}) {
        auto zone = std::make_shared<ZoneConnection>();
        zone->zone_id = id;
        zone->zone_manager_id = "manager" + std::to_string(id);
        zone->zone_name = "zone" + std::to_string(id);
        zone->coordinate_frame = {10.0 * id, 0, 0};
        zone->peer = {SocketSide::zone, test_peer(id), 1};
        ASSERT_TRUE(verify_zone_registration(second, id, zone->zone_manager_id, zone->zone_name, 1));
        second.state.zones.publish_registration({"127.0.0.1", static_cast<std::uint16_t>(9000 + id)}, zone);
    }
    second.run(Stage::ghost_drain);
    EXPECT_TRUE(second_sink.frames.empty());
    for (auto suffix : {"Relay:1", "Delivery:1", "Relay:2", "Delivery:2"})
        db->command({"PEXPIRE", prefix + ":{zone-registry}:ghost-topology:lease:" + suffix, "1"});
    std::this_thread::sleep_for(5ms);
    clock.now += 250ms;
    second.run(Stage::ghost_drain);
    GhostTopologyLease current;
    ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::delivery, 2, current));
    EXPECT_EQ(current.gateway_id, "b");
    update.entity_id = 2;
    netpacket::NetDataWriter w;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(w, update));
    ASSERT_EQ(
        second.receive({second.state.zones.find_by_id(1)->peer, 1, lnl::DeliveryMethod::reliable_ordered}, w.bytes()),
        netpacket::ReadResult::ok);
    clock.now += 250ms;
    second.run(Stage::ghost_drain);
    bool received{};
    netpacket::NetPacketProcessor proc;
    proc.subscribe<EntityGhostUpdatePacket>([&](const auto &u) { received |= u.entity_id == 2; });
    for (auto &frame : second_sink.frames) {
        netpacket::NetDataReader r(frame.payload);
        EXPECT_EQ(proc.read_all_packets(r), netpacket::ReadResult::ok);
    }
    EXPECT_TRUE(received);
    EXPECT_EQ(sink.frames.size(), 1u);
}
TEST_F(TopologyGhost, RelayTakeoverBetweenBusReadsInOneTickDeliversNewSnapshot) {
    for (int id : {1, 2, 3})
        ASSERT_TRUE(add(id));
    EntityGhostUpdatePacket u;
    u.entity_id = 1;
    send(u);
    ports->run(Stage::ghost_drain);
    u.x = 1;
    send(u);
    ports->run(Stage::ghost_drain);
    bool replaced{};
    bus->before_read = [&](int id, bool control) {
        if (control || id != 3 || replaced)
            return;
        replaced = true;
        GhostTopologyLease old, d;
        ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::relay, 1, old));
        ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::delivery, 3, d));
        ASSERT_TRUE(bus->try_release(old));
        auto s = bus->try_acquire(old.role, old.zone, "new-relay", 3s);
        ASSERT_TRUE(s);
        EXPECT_GT(s->fencing_token, old.fencing_token);
        u.source_zone_id = 1;
        u.source_zone_manager_id = "manager1";
        u.source_zone_generation = 1;
        u.coordinate_protocol_version = 1;
        u.entity_id = 371;
        bus->publish(ghost_codec::envelope(*s, d, 1, 1, GhostEnvelopeKind::snapshot_begin, {}, clock.now));
        bus->publish(
            ghost_codec::envelope(*s, d, 1, 2, GhostEnvelopeKind::update, ghost_codec::encode(u, 1, 2), clock.now));
        bus->publish(ghost_codec::envelope(*s, d, 1, 3, GhostEnvelopeKind::snapshot_end, {}, clock.now));
    };
    clock.now += 250ms;
    ports->run(Stage::ghost_drain);
    EXPECT_TRUE(replaced);
    bool received{};
    netpacket::NetPacketProcessor proc;
    proc.subscribe<EntityGhostUpdatePacket>([&](const auto &packet) { received |= packet.entity_id == 371; });
    for (const auto &frame : sink.frames)
        if (frame.peer == ports->state.zones.find_by_id(3)->peer) {
            netpacket::NetDataReader r(frame.payload);
            EXPECT_EQ(proc.read_all_packets(r), netpacket::ReadResult::ok);
        }
    EXPECT_TRUE(received);
}
TEST_F(TopologyGhost, DeliveryTakeoverBetweenControlReadsAnswersNewOwner) {
    for (int id : {1, 2, 3})
        ASSERT_TRUE(add(id));
    remove_zone(*ports, 2);
    GhostTopologyLease relay1, relay3;
    ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::relay, 1, relay1));
    ASSERT_TRUE(bus->try_get_lease(GhostLeaseRole::relay, 3, relay3));
    auto first = bus->try_acquire(GhostLeaseRole::delivery, {2, "manager2", 1}, "first", 3s);
    ASSERT_TRUE(first);
    auto request = [&](const auto &s, const auto &d) {
        return bus->try_publish_snapshot_request(
            ghost_codec::envelope(s, d, 1, 1, GhostEnvelopeKind::snapshot_request, {}, clock.now), d, 1s);
    };
    ASSERT_TRUE(request(relay1, *first));
    std::optional<GhostTopologyLease> second;
    bus->before_read = [&](int id, bool control) {
        if (!control || id != 3 || second)
            return;
        ASSERT_TRUE(bus->try_release(*first));
        second = bus->try_acquire(first->role, first->zone, "second", 3s);
        ASSERT_TRUE(second);
        ASSERT_TRUE(request(relay3, *second));
    };
    ports->run(Stage::ghost_drain);
    ASSERT_TRUE(second);
    auto items = bus->read(2, "0-0", 128);
    EXPECT_TRUE(std::ranges::any_of(items, [&](const auto &row) {
        auto e = parse_ghost_stream_entry(row);
        return e && e->kind == GhostEnvelopeKind::snapshot_begin && e->source_zone_id == 3 &&
               e->target_delivery_fence == second->fencing_token;
    }));
}
TEST_F(TopologyGhost, StaleEnvelopeLeaseRereadsAreBoundedPerTick) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    EntityGhostUpdatePacket u;
    u.entity_id = 7;
    send(u);
    ports->run(Stage::ghost_drain);
    auto row = bus->read(2, "0-0", 3).at(1);
    auto base = boost::json::parse(row.values.front().second);
    const auto real = base.as_object().at("SourceRelayFence").as_int64();
    auto key = prefix + ":{zone-registry}:ghost-topology:bus:2";
    for (int variant = 0; variant < 4; ++variant) {
        for (int i = 0; i < 60; ++i) {
            auto e = base.as_object();
            e["MessageId"] = std::to_string(variant) + "-" + std::to_string(i);
            if (variant == 0)
                e["SourceGatewayId"] = "someone-else";
            if (variant == 1)
                e["SourceRelayFence"] = real - 1;
            if (variant == 2)
                e["SourceRelayFence"] = real + 100;
            if (variant == 3)
                e["SourceRelayFence"] = real + 1 + i;
            db->command({"XADD", key, "*", "data", boost::json::serialize(e)});
        }
        clock.now += 250ms;
        bus->reads.clear();
        ports->run(Stage::ghost_drain);
        EXPECT_EQ((bus->reads[{GhostLeaseRole::relay, 1}]), variant == 1 ? 1 : variant == 3 ? 5 : 2);
    }
}
TEST_F(TopologyGhost, MaximumPendingDistinctEntitiesPreservesLatestAtCapacity) {
    ASSERT_TRUE(add(1));
    EntityGhostUpdatePacket u;
    for (int id = 1; id <= 16384; ++id) {
        u.entity_id = id;
        send(u);
    }
    u.entity_id = 0;
    send(u);
    u.entity_id = 1;
    u.x = 2;
    send(u);
    EXPECT_EQ(pending_ghost_updates(*ports), 16384u);
    EXPECT_EQ(dropped_ghost_updates(*ports), 1u);
}
TEST_F(TopologyGhost, SequenceGapRequestsAndAppliesAuthoritativeSnapshot) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    EntityGhostUpdatePacket u;
    u.entity_id = 7;
    send(u);
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(sink.frames.size(), 1u);
    u.x = 13;
    send(u);
    ports->run(Stage::ghost_drain);
    u.x = 17;
    send(u);
    ports->run(Stage::ghost_drain);
    auto rows = bus->read(2, "0-0", 128);
    ASSERT_EQ(rows.size(), 5u);
    db->command({"XDEL", prefix + ":{zone-registry}:ghost-topology:bus:2", rows[3].id});
    clock.now += 250ms;
    ports->run(Stage::ghost_drain);
    EXPECT_EQ(sink.frames.size(), 1u);
    ASSERT_EQ(bus->read_control(1, "0-0", 128).size(), 1u);
    clock.now += 250ms;
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(sink.frames.size(), 2u);
    auto items = bus->read(2, rows.back().id, 128);
    ASSERT_EQ(items.size(), 3u);
    auto body = parse_ghost_stream_entry(items[1]);
    ASSERT_TRUE(body);
    EXPECT_EQ(body->kind, GhostEnvelopeKind::update);
    EXPECT_GT(body->stream_generation, 1u);
    auto packet = boost::json::parse(std::string(body->payload.begin(), body->payload.end()));
    EXPECT_EQ(packet.as_object().at("X").to_number<float>(), 17);
}
TEST_F(TopologyGhost, SnapshotAndResolveGlobalHonorExpiryAndUniqueness) {
    ASSERT_TRUE(add(2));
    ASSERT_TRUE(add(1));
    auto snapshot = snapshot_global(*ports, clock.now);
    ASSERT_EQ(snapshot.size(), 2u);
    EXPECT_EQ(snapshot[0].zone.zone_id, 1);
    EXPECT_EQ(snapshot[1].zone.zone_id, 2);
    auto resolved = resolve_global(*ports, "manager1", "zone1", clock.now);
    ASSERT_TRUE(resolved);
    EXPECT_EQ(resolved->zone.zone_id, 1);
    EXPECT_FALSE(resolve_global(*ports, "manager1", "zone2", clock.now));
    EXPECT_FALSE(resolve_global(*ports, " ", "zone1", clock.now));
    clock.now += 5min;
    EXPECT_TRUE(snapshot_global(*ports, clock.now).empty());
    EXPECT_FALSE(resolve_global(*ports, "manager1", "zone1", clock.now));
}
TEST_F(TopologyGhost, InterruptedSnapshotTimeoutRequestsRecovery) {
    ASSERT_TRUE(add(1));
    ASSERT_TRUE(add(2));
    EntityGhostUpdatePacket u;
    u.entity_id = 7;
    send(u);
    ports->run(Stage::ghost_drain);
    auto rows = bus->read(2, "0-0", 128);
    auto begin = parse_ghost_stream_entry(rows.front());
    ASSERT_TRUE(begin);
    begin->message_id = "interrupted";
    ++begin->stream_generation;
    begin->expires_utc = clock.now + 750ms;
    bus->publish(*begin);
    clock.now += 250ms;
    ports->run(Stage::ghost_drain);
    EXPECT_TRUE(bus->read_control(1, "0-0", 128).empty());
    clock.now += 750ms;
    ports->run(Stage::ghost_drain);
    ASSERT_EQ(bus->read_control(1, "0-0", 128).size(), 1u);
    clock.now += 250ms;
    ports->run(Stage::ghost_drain);
    EXPECT_EQ(sink.frames.size(), 2u);
}

} // namespace

} // namespace seamless::gateway
