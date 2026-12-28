#include "../src/net_peer.hpp"
#include <gtest/gtest.h>
namespace seamless::lnl::port {
namespace {
struct Receive {Bytes data;DeliveryMethod method;unsigned channel;};
struct Node {
    Settings settings;
    NetPacketPool pool;
    std::deque<Bytes> output;
    std::vector<Receive> received;
    std::vector<DisconnectReason> disconnected;
    std::vector<int> latency;
    std::shared_ptr<NetPeerData> peer;
    std::chrono::milliseconds clock{};
    Node(bool outgoing=false,std::shared_ptr<IChannelThreeFragmentPolicy> policy={}) {
        settings.utc_now=[this]{return std::chrono::system_clock::time_point(clock);};
        settings.monotonic_now=[this]{return std::chrono::steady_clock::time_point(clock);};
        settings.channel_three_policy=std::move(policy);
        Bytes address(16);
        auto send=[this](const NetPacket& p){
            output.emplace_back(p.raw_data.data(),p.raw_data.data()+p.size);
            return static_cast<int>(p.size);
        };
        auto core=outgoing?std::make_unique<LiteNetPeer>(address,0,false,0,send,0,View{},0):
                           std::make_unique<LiteNetPeer>(address,0,false,0,send);
        PeerListener listener;
        listener.receive=[this](Packet p,DeliveryMethod method,unsigned chan,std::size_t offset) {
            received.push_back({Bytes(p->raw_data.data()+offset,p->raw_data.data()+p->size),method,chan});
            EXPECT_TRUE(peer->release_completed(*p));pool.recycle(std::move(p));
        };
        listener.disconnect=[this](DisconnectReason why) {
            disconnected.push_back(why);peer->core().shutdown(*peer,{},true);
        };
        listener.latency=[this](int ms){latency.push_back(ms);};
        peer=std::make_shared<NetPeerData>(std::move(core),0,settings,pool,std::move(listener));
    }
    void tick(int ms) {clock+=std::chrono::milliseconds(ms);peer->core().update(*peer,static_cast<float>(ms));}
    void input(const Bytes& bytes) {
        auto p=pool.get(bytes.size());
        std::copy(bytes.begin(),bytes.end(),p->raw_data.begin());
        peer->core().process_packet(*peer,std::move(p));
    }
    void flush_to(Node& other) {
        while(!output.empty()) {other.input(output.front());output.pop_front();}
    }
};
TEST(PortPeerTraffic, AllDeliveryModesWithReliableFragmentLoss) {
    for(auto method:{DeliveryMethod::reliable_unordered,DeliveryMethod::reliable_ordered,
                     DeliveryMethod::sequenced,DeliveryMethod::reliable_sequenced,DeliveryMethod::unreliable}) {
        Node a,b;
        bool fragments=method==DeliveryMethod::reliable_unordered || method==DeliveryMethod::reliable_ordered;
        Bytes body(fragments?50000:50);
        for(std::size_t i=0;i<body.size();++i) body[i]=static_cast<std::uint8_t>(i/17);
        ASSERT_TRUE(a.peer->send(body,2,method));
        a.tick(1);
        if(fragments) {
            ASSERT_GT(a.output.size(),4u);
            a.output.erase(a.output.begin()+2);
            std::reverse(a.output.begin(),a.output.end());
        }
        a.flush_to(b);
        for(int i=0;i<8;++i) {b.tick(20);b.flush_to(a);a.tick(20);a.flush_to(b);}
        ASSERT_EQ(b.received.size(),1u);
        EXPECT_EQ(b.received.front().data,body);
        EXPECT_EQ(b.received.front().method,method);
        EXPECT_EQ(b.received.front().channel,method==DeliveryMethod::unreliable?0u:2u);
    }
}
TEST(PortPeerTraffic, MigrationKeepsPingsRetransmissionAndIdleClock) {
    Node a,b;
    ASSERT_TRUE(a.peer->send(Bytes{17},0,DeliveryMethod::reliable_ordered));
    a.tick(1);
    a.output.clear();
    a.peer->core().initiate_endpoint_change();
    a.tick(6000);
    EXPECT_EQ(a.peer->core().state(),ConnectionState::endpoint_change);
    EXPECT_EQ(a.peer->core().time_since_last_packet(),6001);
    a.flush_to(b);
    ASSERT_EQ(b.received.size(),1u);
    b.flush_to(a);
    EXPECT_EQ(a.peer->core().time_since_last_packet(),0);
    ASSERT_EQ(a.latency.size(),1u);
    a.peer->core().finish_endpoint_change(Bytes(16));
    a.tick(5000);EXPECT_TRUE(a.disconnected.empty());
    a.tick(1);EXPECT_EQ(a.disconnected,(std::vector{DisconnectReason::timeout}));
}
TEST(PortPeerTraffic, RetryBoundaryAndShutdownAcknowledgement) {
    Node active(true);
    for(unsigned n=0;n<=10;++n) {
        active.tick(500);
        ASSERT_TRUE(active.disconnected.empty());
        active.tick(1);
    }
    EXPECT_EQ(active.output.size(),11u);
    EXPECT_EQ(active.disconnected,(std::vector{DisconnectReason::attempts}));
    Node node;
    node.peer->core().initiate_endpoint_change();
    EXPECT_EQ(node.peer->core().shutdown(*node.peer,Bytes{9},false),ShutdownResult::success);
    ASSERT_EQ(node.output.size(),1u);EXPECT_EQ(node.output.front().back(),9u);
    node.tick(299);EXPECT_EQ(node.output.size(),1u);
    node.tick(1);EXPECT_EQ(node.output.size(),2u);
    node.input(Bytes{static_cast<std::uint8_t>(Property::shutdown_ok)});
    EXPECT_EQ(node.peer->core().state(),ConnectionState::disconnected);
    EXPECT_EQ(node.peer->core().shutdown(*node.peer,{},false),ShutdownResult::none);
}
}
}
