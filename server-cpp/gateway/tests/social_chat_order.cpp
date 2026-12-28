#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/stores.hpp>
#include <packets.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
namespace {
struct OrderedSink final : SendPort {
    std::vector<std::string> events;
    bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override {
        events.emplace_back("local");
        return true;
    }
    void flush() override {}
};
struct ObservedPartyBus final : IPartyRealtimeBus {
    explicit ObservedPartyBus(OrderedSink &output) : sink(output) {}
    OrderedSink &sink;
    bool is_ready() override { return true; }
    std::int64_t invalid_message_count() override { return 0; }
    int drain(int, const std::function<void(const PartyRealtimeEnvelope &)> &) override { return 0; }
    void publish(PartyRealtimeEnvelope envelope) override {
        EXPECT_EQ(PartyRealtimeKind::party_chat, envelope.kind);
        EXPECT_EQ("party", envelope.party_id);
        EXPECT_EQ("hello", envelope.text);
        sink.events.emplace_back("publish");
    }
};
class SocialChatOrderTest : public testing::Test {
  protected:
    OrderedSink sink;
    Ports ports{sink};
    PacketSource source{{SocketSide::client, test_peer(1), 1}, 1, lnl::DeliveryMethod::reliable_ordered};
    lnl::Bytes encoded;
    void SetUp() override {
        auto storage = make_in_memory_stores();
        storage->party_realtime_bus = std::make_shared<ObservedPartyBus>(sink);
        ASSERT_EQ(StoreWriteOutcome::committed, storage->party_store->try_create_party("party", "user").outcome);
        install_stores(ports, std::move(storage));
        register_social(ports);
        GatewaySession user;
        user.client_peer = source.peer;
        user.session_id = "session";
        user.user_id = "user";
        ASSERT_TRUE(ports.state.sessions.insert(std::move(user)));
        netpacket::NetDataWriter writer;
        ASSERT_TRUE(netpacket::NetPacketProcessor::write(writer,netpacket::packets::ChatSendRequestPacket{1,"hello"}));
        encoded.assign(writer.bytes().begin(), writer.bytes().end());
    }
};
TEST_F(SocialChatOrderTest, LocalPacketIsSentBeforePartyPublication) {
    ASSERT_EQ(netpacket::ReadResult::ok, ports.receive(source, encoded));
    EXPECT_EQ((std::vector<std::string>{"local","publish"}), sink.events);
}
TEST_F(SocialChatOrderTest, TruncatedNextPacketPreservesEarlierDelivery) {
    encoded.push_back(0);
    ASSERT_NE(netpacket::ReadResult::ok, ports.receive(source, encoded));
    EXPECT_EQ((std::vector<std::string>{"local","publish"}), sink.events);
}
TEST_F(SocialChatOrderTest, UnpairedHighSurrogateStopsPartyPublishAndAbortsGlobalDispatch) {
    std::string raw=std::string(199,'a')+"\xf0\x9f\x98\x80";
    auto send=[&](int channel) {
        netpacket::NetDataWriter writer;
        EXPECT_TRUE(netpacket::NetPacketProcessor::write(writer, netpacket::packets::ChatSendRequestPacket{channel,raw}));
        return ports.receive(source,writer.bytes());
    };
    EXPECT_EQ(netpacket::ReadResult::ok,send(1));
    EXPECT_TRUE(sink.events.empty());
    EXPECT_THROW(send(2),PacketSerializationError);
    EXPECT_TRUE(sink.events.empty());
}
} // namespace
} // namespace seamless::gateway
