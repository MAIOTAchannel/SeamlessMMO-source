#include <seamless/gateway/transfer_placement.hpp>
#include <gtest/gtest.h>
#include <format>
namespace seamless::gateway {
namespace {
using namespace transfer_wire;
using Kind = gameshared::OrchestrationKind;
std::string guid(int n) { return std::format("00000000-0000-0000-0000-{:012x}", n); }
struct TransferPlacementTest : testing::Test {
    std::string key = std::string(32, 'k');
    TransferPlacementEntry entry;
    gameshared::ZoneTransferHandoff handoff;
    void SetUp() override {
        auto &id = entry.identity;
        id.handoff_id = guid(80);
        id.transfer_id = guid(81);
        id.source = {2, "session", "user",   guid(1),  1, 1,        guid(2),   "gateway",
                     1, guid(10),  guid(20), "source", 1, guid(30), "Initial", {}};
        id.destination = id.source;
        auto &d = id.destination;
        d.zone_name = "dest";
        d.zone_id = guid(21);
        d.placement_id = guid(11);
        d.zone_generation = 2;
        d.admission_attempt_id = guid(31);
        d.admission_purpose = "Transfer";
        d.transfer_id = id.transfer_id;
        entry.consumer = {"user", guid(1), 1, 1, guid(2), "gateway", 1};
        static_cast<gameshared::ZoneTransferIdentity &>(handoff) = id;
        entry.phase = TransferPlacementPhase::prepared;
        ASSERT_TRUE(entry.bind(handoff));
        ASSERT_TRUE(entry.accept_ready(d));
        ASSERT_TRUE(entry.accept_ack(id.handoff_id, entry.payload_hash));
    }
    auto begin() {
        return entry.drain_begin(guid(90), *gameshared::encode_handoff_base64(handoff),
                                 *gameshared::sign_handoff(handoff, key), key);
    }
    auto ready() {
        netpacket::packets::Seamless::ZoneTransfer::ZoneTransferDrainReady2Packet p;
        populate(p, entry.identity, entry.payload_hash);
        p.final_event_sequence = 9;
        p.mac = gameshared::sign_orchestration(read(p, Kind::drain_ready), key).value();
        return p;
    }
};
TEST_F(TransferPlacementTest, DrainBeginRejectsInvalidOrConflictingFrozenHandoffBeforePhaseMutation) {
    auto encoded = *gameshared::encode_handoff_base64(handoff);
    auto mac = *gameshared::sign_handoff(handoff, key);
    EXPECT_FALSE(entry.drain_begin("", encoded, mac, key));
    EXPECT_FALSE(entry.drain_begin(guid(90), std::string(gameshared::maximum_handoff_encoded_length + 1, 'A'),
                                   mac, key));
    EXPECT_FALSE(entry.drain_begin(guid(90), encoded, std::string(64, '0'), key));
    EXPECT_EQ(entry.phase, TransferPlacementPhase::prepared);
    auto packet = begin();
    ASSERT_TRUE(packet);
    EXPECT_TRUE(gameshared::verify_orchestration(read(*packet, Kind::drain_begin), packet->mac, key));
}
TEST_F(TransferPlacementTest, WrongReadyHasNoEffect) {
    ASSERT_TRUE(begin());
    auto packet = ready();
    packet.source_zone_name = "forged";
    EXPECT_FALSE(entry.drain_ready(packet, key));
    EXPECT_EQ(entry.phase, TransferPlacementPhase::drain_begun);
}
TEST_F(TransferPlacementTest, SwitchAndActivationKeepExactFinalSequenceAndReceipt) {
    ASSERT_TRUE(begin());
    ASSERT_TRUE(entry.drain_ready(ready(), key));
    ASSERT_TRUE(entry.begin_switch(entry.consumer));
    ASSERT_TRUE(entry.switch_request);
    EXPECT_EQ(entry.switch_request->sequence, 9);
    EXPECT_FALSE(entry.commit(key));
    entry.phase = TransferPlacementPhase::switched;
    auto commit = entry.commit(key);
    ASSERT_TRUE(commit);
    EXPECT_EQ(commit->switch_input_hash, entry.switch_hash);
    EXPECT_TRUE(gameshared::verify_orchestration(read(*commit, Kind::commit), commit->mac, key));
    netpacket::packets::Seamless::ZoneTransfer::ZoneTransferActivated2Packet packet;
    populate(packet, entry.identity, entry.payload_hash);
    packet.final_event_sequence = 9;
    packet.switch_input_hash = entry.switch_hash;
    packet.activation_receipt_id = guid(40);
    packet.mac = *gameshared::sign_orchestration(read(packet, Kind::activated), key);
    EXPECT_TRUE(entry.activate(packet, key));
    EXPECT_TRUE(entry.activate(packet, key));
    EXPECT_EQ(entry.phase, TransferPlacementPhase::activated);
    packet.activation_receipt_id = guid(41);
    packet.mac = *gameshared::sign_orchestration(read(packet, Kind::activated), key);
    EXPECT_FALSE(entry.activate(packet, key));
}
} // namespace
} // namespace seamless::gateway
