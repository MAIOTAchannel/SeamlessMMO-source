#include <cstdlib>
#include <gtest/gtest.h>
#include <packets.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/stores_connection.hpp>
#include <thread>

namespace seamless::gateway {
namespace {
using D = TargetedForwardDisposition;
using K = TargetedForwardKind;

class TopologyTargeted : public testing::Test {
  protected:
    std::string endpoint, prefix;
    std::shared_ptr<ITargetedForwardPublisher> producer;
    std::shared_ptr<ITargetedForwardConsumer> consumer;
    void configure(TargetedForwardingOptions options = {}) {
        producer = make_redis_targeted_forward_publisher(endpoint, prefix, options);
        consumer = make_redis_targeted_forward_consumer(endpoint, prefix, "gateway-b", "first", options);
    }
    common::AuthTime now;
    void SetUp() override {
        auto *ep = std::getenv("GW_STORES_TEST_REDIS");
        if (!ep)
            GTEST_SKIP() << "Requires dedicated Redis";
        endpoint = ep;
        prefix = "topology-" + common::make_guid().value();
        configure();

        now = std::chrono::time_point_cast<common::AuthTime::duration>(std::chrono::system_clock::now());
    }
    void publish(std::string id, K kind = K::reliable_gameplay, int sequence = 4) {
        TargetedForwardEnvelope e{std::move(id), "gateway-a", "gateway-b", "session-1", 11, 2,
                                  sequence,      kind,        {1},         now};
        producer->publish(e, now);
    }
    int drain(const ITargetedForwardConsumer::Sink &sink) { return consumer->drain(8, now, sink); }
};

TEST_F(TopologyTargeted, RedisPublishDrainAndAckDoNotRedeliver) {
    publish("message-1");
    std::vector<std::string> received;
    auto sink = [&](const auto &e) {
        received.push_back(e.message_id);
        return D::accept;
    };
    EXPECT_EQ(drain(sink), 1);
    EXPECT_EQ(drain(sink), 0);
    EXPECT_EQ(received, (std::vector<std::string>{"message-1"}));
}
TEST_F(TopologyTargeted, ReliableRetryImmediatelyBlocksLaterReliableForTheSameConsumer) {
    publish("reliable-1");
    EXPECT_EQ(drain([](const auto &) { return D::retry; }), 1);
    publish("reliable-2");
    std::vector<std::string> received;
    EXPECT_EQ(drain([&](const auto &e) {
                  received.push_back(e.message_id);
                  return D::accept;
              }),
              2);
    EXPECT_EQ(received, (std::vector<std::string>{"reliable-1", "reliable-2"}));
}
TEST_F(TopologyTargeted, MovementPreflightRejectsWrongRouteBeforeLatestSelection) {
    publish("valid", K::movement_latest, 4);
    TargetedForwardEnvelope wrong_zone{"wrong-zone", "gateway-a",        "gateway-b", "session-1", 11, 3,
                                       99,           K::movement_latest, {2},         now};
    producer->publish(wrong_zone, now);
    publish("wrong", K::movement_latest, 98);
    std::vector<std::string> received;
    EXPECT_EQ(
        consumer->drain(
            8, now,
            [](const auto &e) { return e.source_zone_id == 2 && e.transfer_sequence == 4 ? D::accept : D::reject; },
            [&](const auto &e) {
                received.push_back(e.message_id);
                return D::accept;
            }),
        3);
    EXPECT_EQ(received, (std::vector<std::string>{"valid"}));
}
TEST_F(TopologyTargeted, RetryDoesNotSuppressAnOlderDeliverableSnapshot) {
    publish("older", K::movement_latest);
    publish("newer", K::movement_latest);
    std::vector<std::string> received;
    auto sink = [&](const auto &e) {
        received.push_back(e.message_id);
        return D::accept;
    };
    EXPECT_EQ(
        consumer->drain(8, now, [](const auto &e) { return e.message_id == "newer" ? D::retry : D::accept; }, sink), 2);
    EXPECT_EQ(received, (std::vector<std::string>{"older"}));
    EXPECT_EQ(drain(sink), 1);
    EXPECT_EQ(received, (std::vector<std::string>{"older", "newer"}));
}
using namespace std::chrono_literals;
TEST(TopologyTargetedValidation, WrongTargetPayloadSizeAndExpiredEnvelope) {
    TargetedForwardingOptions o;
    o.max_payload_bytes = 4;
    o.max_age = 10s;
    auto now = std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now());
    TargetedForwardEnvelope e{"m", "gateway-a", "gateway-b", "session-1", 11, 2, 1, K::reliable_gameplay, {1}, now};
    auto valid = [&](auto packet) { return TargetedForwardEnvelopeValidator::is_valid(packet, "gateway-b", now, o); };
    EXPECT_TRUE(valid(e));
    EXPECT_FALSE(TargetedForwardEnvelopeValidator::is_valid(e, "gateway-c", now, o));
    auto bad = e;
    bad.payload.resize(5);
    EXPECT_FALSE(valid(bad));
    bad = e;
    bad.created_utc -= 10s;
    EXPECT_FALSE(valid(bad));
    bad = e;
    bad.session_id = " bad ";
    EXPECT_FALSE(valid(bad));
    bad = e;
    bad.target_ownership_fencing_token = 0;
    EXPECT_FALSE(valid(bad));
    bad = e;
    bad.source_zone_id = -1;
    EXPECT_FALSE(valid(bad));
}
TEST_F(TopologyTargeted, RedisRetryRemainsPendingAndAnotherConsumerReclaimsIt) {
    TargetedForwardingOptions o;
    o.pending_idle = 20ms;
    configure(o);
    auto second = make_redis_targeted_forward_consumer(endpoint, prefix, "gateway-b", "second", o);
    publish("retry");
    ASSERT_EQ(drain([](auto &) { return D::retry; }), 1);
    auto until = std::chrono::steady_clock::now() + 3s;
    int received = 0;
    while (received == 0 && std::chrono::steady_clock::now() < until) {
        second->drain(8, now, [&](auto &) {
            ++received;
            return D::accept;
        });
        if (!received)
            std::this_thread::sleep_for(2ms);
    }
    EXPECT_EQ(received, 1);
}
TEST_F(TopologyTargeted, ForeignPendingBlocksFreshUntilClaimable) {
    TargetedForwardingOptions o;
    o.pending_idle = 2s;
    configure(o);
    publish("first");
    store_detail::Connection db(endpoint);
    auto reply = db.command({"XREADGROUP", "GROUP", "target:gateway-b:reliable", "crashed", "COUNT", "1", "STREAMS",
                             prefix + ":{gateway-forward}:target:gateway-b:reliable", ">"});
    ASSERT_EQ(reply->elements, 1u);
    publish("second");
    EXPECT_EQ(drain([](auto &) {
                  ADD_FAILURE() << "overtook pending";
                  return D::reject;
              }),
              0);
    o.pending_idle = 0ms;
    auto restarted = make_redis_targeted_forward_consumer(endpoint, prefix, "gateway-b", "after-idle", o);
    std::vector<std::string> ids;
    EXPECT_EQ(restarted->drain(8, now,
                               [&](auto &e) {
                                   ids.push_back(e.message_id);
                                   return D::accept;
                               }),
              2);
    EXPECT_EQ(ids, (std::vector<std::string>{"first", "second"}));
}
class TargetedMovement : public TopologyTargeted {
  protected:
    std::vector<std::string> received;
    std::map<std::string, std::vector<std::uint8_t>> sent, payloads;
    void move(const std::string &id, std::initializer_list<int> entities, int sequence = 4,
              const std::string &session = "session-1") {
        netpacket::NetDataWriter writer;
        for (int entity : entities) {
            netpacket::packets::NetworkPackets::Movement::MoveUpdatePacket packet;
            packet.entity_id = entity;
            ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer, packet));
        }
        sent[id] = {writer.bytes().begin(), writer.bytes().end()};
        producer->publish({id, "gateway-a", "gateway-b", session, 11, 2, sequence, K::movement_latest, sent[id], now},
                          now);
    }
    int receive(int limit = 128) {
        return consumer->drain(limit, now, [&](const auto &e) {
            received.push_back(e.message_id);
            payloads[e.message_id] = e.payload;
            return D::accept;
        });
    }
    using Ids = std::vector<std::string>;
};
TEST_F(TargetedMovement, EveryBatchOfOneFrameArrivesUnchangedAndInOrder) {
    move("one", {1, 2, 3});
    move("two", {4, 5});
    move("three", {6});
    move("other", {1}, 4, "session-2");
    EXPECT_EQ(receive(), 4);
    EXPECT_EQ(received, (Ids{"one", "two", "three", "other"}));
    EXPECT_EQ(payloads, sent);
    EXPECT_EQ(receive(), 0);
}
TEST_F(TargetedMovement, OnlyPayloadsWithNothingNewAreSkipped) {
    move("f1-a", {1, 2});
    move("f1-b", {3, 4});
    move("f2-a", {1, 2});
    move("f2-b", {3}); // Entity 4 did not move again: f1-b still has its newest position.
    EXPECT_EQ(receive(), 4);
    EXPECT_EQ(received, (Ids{"f1-b", "f2-a", "f2-b"}));
}
TEST_F(TargetedMovement, ABacklogIsBoundedByTheEntitiesAndAnOldTransferIsDropped) {
    move("old", {9}, 3);
    for (int frame = 0; frame < 20; ++frame)
        for (int batch = 0; batch < 3; ++batch)
            move(std::to_string(frame) + "-" + std::to_string(batch), {batch * 2, batch * 2 + 1});
    EXPECT_EQ(receive(), 61);
    EXPECT_EQ(received, (Ids{"19-0", "19-1", "19-2"}));
}
TEST_F(TargetedMovement, AnIdleDrainCostsOneCommandAndMissesNothing) {
    store_detail::Connection db(endpoint);
    auto calls = [&] {
        auto info = store_detail::scalar(*db.command({"INFO", "commandstats"}));
        std::map<std::string, long> result;
        std::istringstream lines(info);
        for (std::string line; std::getline(lines, line);)
            if (auto at = line.find(":calls="); at != line.npos)
                result[line.substr(0, at)] = std::stol(line.substr(at + 7));
        return result;
    };
    receive();
    auto before = calls();
    for (int i = 0; i < 100; ++i)
        ASSERT_EQ(receive(), 0);
    auto after = calls();
    // Other test processes may use the same Redis, so only a lower bound is certain.
    EXPECT_GE(after["cmdstat_evalsha"] + after["cmdstat_eval"], before["cmdstat_evalsha"] + before["cmdstat_eval"] + 100);
    move("after-idle", {1});
    EXPECT_EQ(receive(), 1);
    receive();
    publish("reliable");
    EXPECT_EQ(receive(), 1);
    receive();
    // A message another consumer read and never acknowledged is still found.
    publish("abandoned");
    db.command({"XREADGROUP", "GROUP", "target:gateway-b:reliable", "crashed", "COUNT", "1", "STREAMS",
                prefix + ":{gateway-forward}:target:gateway-b:reliable", ">"});
    TargetedForwardingOptions o;
    o.pending_idle = std::chrono::milliseconds(0);
    consumer = make_redis_targeted_forward_consumer(endpoint, prefix, "gateway-b", "first", o);
    EXPECT_EQ(receive(), 1);
    EXPECT_EQ(received, (Ids{"after-idle", "reliable", "abandoned"}));
}
TEST_F(TopologyTargeted, DedupeAndTargetPrefixIsolation) {
    auto other = make_redis_targeted_forward_consumer(endpoint, prefix, "gateway-c", "other");
    auto isolated = make_redis_targeted_forward_consumer(endpoint, prefix + "x", "gateway-b", "other");
    publish("same");
    publish("same");
    int calls = 0;
    auto sink = [&](auto &) {
        ++calls;
        return D::accept;
    };
    EXPECT_EQ(drain(sink), 2);
    EXPECT_EQ(other->drain(8, now, sink), 0);
    EXPECT_EQ(isolated->drain(8, now, sink), 0);
    EXPECT_EQ(calls, 1);
}
TEST_F(TopologyTargeted, ExpiredEntriesAreAckedWithoutCallingSink) {
    TargetedForwardingOptions o;
    o.max_age = 1s;
    configure(o);
    publish("expired");
    now += 2s;
    auto sink = [](auto &) {
        ADD_FAILURE() << "expired";
        return D::reject;
    };
    EXPECT_EQ(drain(sink), 1);
    EXPECT_EQ(drain(sink), 0);
}
TEST_F(TopologyTargeted, MovementOrderSurvivesRestart) {
    TargetedForwardingOptions o;
    o.pending_idle = 2s;
    configure(o);
    publish("movement-1", K::movement_latest, 4);
    publish("movement-2", K::movement_latest, 4);
    publish("movement-old", K::movement_latest, 3);
    publish("reliable-2", K::reliable_gameplay, 2);
    publish("reliable-1", K::reliable_gameplay, 1);
    std::vector<std::string> ids;
    auto sink = [&](auto &e) {
        ids.push_back(e.message_id);
        return D::accept;
    };
    EXPECT_EQ(drain(sink), 5);
    EXPECT_EQ(ids, (std::vector<std::string>{"reliable-2", "reliable-1", "movement-2"}));
    publish("pending", K::movement_latest, 4);
    ASSERT_EQ(consumer->drain(1, now, [](auto &) { return D::retry; }), 1);
    publish("new", K::movement_latest, 4);
    auto accepting = make_redis_targeted_forward_consumer(endpoint, prefix, "gateway-b", "accepting", o);
    EXPECT_EQ(accepting->drain(8, now, sink), 1);
    ASSERT_EQ(ids.back(), "new");
    o.pending_idle = 0ms;
    auto restarted = make_redis_targeted_forward_consumer(endpoint, prefix, "gateway-b", "restarted", o);
    EXPECT_EQ(restarted->drain(8, now,
                               [](auto &) {
                                   ADD_FAILURE() << "older movement";
                                   return D::reject;
                               }),
              1);
}
TEST_F(TopologyTargeted, RejectionDoesNotAdvanceWatermarkAndFenceCanRestartSequence) {
    publish("rejected", K::movement_latest, 99);
    EXPECT_EQ(drain([](auto &) { return D::reject; }), 1);
    publish("accepted", K::movement_latest, 4);
    std::vector<std::string> ids;
    auto sink = [&](auto &e) {
        ids.push_back(e.message_id);
        return D::accept;
    };
    EXPECT_EQ(drain(sink), 1);
    TargetedForwardEnvelope e{"new-fence", "gateway-a", "gateway-b",        "session-1", 12,
                              2,           0,           K::movement_latest, {1},         now};
    producer->publish(e, now);
    EXPECT_EQ(drain(sink), 1);
    EXPECT_EQ(ids, (std::vector<std::string>{"accepted", "new-fence"}));
}
TEST_F(TopologyTargeted, InvalidHigherMovementDoesNotSuppressValidSnapshot) {
    publish("valid", K::movement_latest, 4);
    store_detail::Connection db(endpoint);
    auto key = prefix + ":{gateway-forward}:target:gateway-b:movement";
    auto raw = db.command({"XRANGE", key, "-", "+", "COUNT", "1"});
    ASSERT_EQ(raw->elements, 1u);
    auto object = boost::json::parse(store_detail::scalar(*raw->element[0]->element[1]->element[1]));
    object.as_object()["MessageId"] = "invalid";
    object.as_object()["TransferSequence"] = 99;
    object.as_object()["TargetOwnershipFencingToken"] = 0;
    db.command({"XADD", key, "*", "data", boost::json::serialize(object)});
    std::vector<std::string> ids;
    EXPECT_EQ(drain([&](auto &e) {
                  ids.push_back(e.message_id);
                  return D::accept;
              }),
              2);
    EXPECT_EQ(ids, (std::vector<std::string>{"valid"}));
}
} // namespace
} // namespace seamless::gateway
