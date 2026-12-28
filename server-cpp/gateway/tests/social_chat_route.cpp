#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/stores_chat.hpp>
#include <seamless/gateway/stores.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
namespace {
struct ChatSink : SendPort {
    std::vector<Frame> sent;
    bool enqueue(PeerKey peer, lnl::View data, unsigned channel, lnl::DeliveryMethod method) override {
        sent.push_back({peer, {data.begin(), data.end()}, channel, method});
        return true;
    }
    void flush() override {}
};
}
TEST(SocialChatRouteTest, SayIsLimitedToSenderZoneManagerAndGuildIsIgnored) {
    ChatSink sink;
    Ports ports(sink);
    install_stores(ports, make_in_memory_stores());
    register_social(ports);
    for (int i = 0; i < 3; ++i) {
        GatewaySession session;
        session.user_id = session.session_id = std::to_string(i);
        session.client_peer = {SocketSide::client, test_peer(i), 1};
        session.current_zone_manager_id = i == 2 ? "other" : "manager";
        ASSERT_TRUE(ports.state.sessions.insert(std::move(session)));
    }
    PacketSource sender{{SocketSide::client,test_peer(0),1},1,lnl::DeliveryMethod::reliable_ordered};
    auto send = [&](int channel) {
        netpacket::NetDataWriter writer;
        EXPECT_TRUE(netpacket::NetPacketProcessor::write(writer, netpacket::packets::ChatSendRequestPacket{channel," hi "}));
        EXPECT_EQ(netpacket::ReadResult::ok,ports.receive(sender,writer.bytes()));
    };
    send(0);
    ASSERT_EQ(2u,sink.sent.size());
    EXPECT_EQ(sender.peer,sink.sent[0].peer);
    EXPECT_EQ((PeerKey{SocketSide::client,test_peer(1),1}),sink.sent[1].peer);
    netpacket::NetDataWriter expected;
    ASSERT_TRUE(netpacket::NetPacketProcessor::write(expected, netpacket::packets::ChatMessagePacket{0,"0","","hi","",false}));
    EXPECT_EQ(lnl::Bytes(expected.bytes().begin(),expected.bytes().end()),sink.sent[0].payload);
    send(3);
    EXPECT_EQ(2u,sink.sent.size());
}
} // namespace seamless::gateway
