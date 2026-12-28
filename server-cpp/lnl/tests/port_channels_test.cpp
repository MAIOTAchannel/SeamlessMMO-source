#include "../src/reliable_channel.hpp"
#include "../src/sequenced_channel.hpp"
#include <gtest/gtest.h>
namespace seamless::lnl::port {
struct ChannelTestPeer final : ChannelPeer {
    NetPacketPool packets;
    std::int64_t ticks = 10000000;
    std::vector<Bytes> sent;
    std::vector<Bytes> delivered;
    unsigned schedules{}, losses{};
    NetPacketPool &pool() override {return packets;}
    std::size_t mtu() const override {return 1024;}
    std::int64_t utc_ticks() const override {return ticks;}
    double resend_delay() const override {return 25;}
    void send_user_data(NetPacket &p) override {sent.emplace_back(p.raw_data.begin(),p.raw_data.begin()+static_cast<std::ptrdiff_t>(p.size));}
    void add_reliable_packet(DeliveryMethod, Packet p) override {
        delivered.emplace_back(p->raw_data.begin()+4,p->raw_data.begin()+static_cast<std::ptrdiff_t>(p->size));
        packets.recycle(std::move(p));
    }
    void add_channel(BaseChannel &) override {++schedules;}
    void add_packet_loss(unsigned n) override {losses+=n;}
    void recycle_and_deliver(Packet p) override {packets.recycle(std::move(p));}
    Packet incoming(const Bytes &b) {
        auto p=packets.get(b.size());
        std::copy(b.begin(),b.end(),p->raw_data.begin());
        return p;
    }
};
TEST(PortPacket, HeaderAndPoolLifecycle) {
    NetPacketPool pool;
    auto p=pool.with_data(Property::channeled,Bytes{7,8,9,10,11,12,13});
    p->connection_number(3);
    p->mark_fragmented();
    p->fragment_id(512);
    p->fragment_part(1);
    p->fragments_total(2);
    EXPECT_EQ(p->fragment_id(),512u);
    EXPECT_EQ(p->fragment_part(),1u);
    EXPECT_EQ(p->fragments_total(),2u);
    EXPECT_TRUE(p->verify());
    --p->size;
    EXPECT_TRUE(p->verify());
    --p->size;
    EXPECT_FALSE(p->verify());
    auto address=p.get();
    pool.recycle(std::move(p));
    auto reused=pool.with_property(Property::ping);
    EXPECT_EQ(reused.get(),address);
    EXPECT_EQ(reused->size,3u);
    EXPECT_FALSE(reused->is_fragmented());
    EXPECT_EQ(reused->connection_number(),0u);
}
TEST(PortChannels, ReliableMergeAckResendBothOrderings) {
    for(bool ordered: {true,false}) {
        ChannelTestPeer sender, receiver;
        ReliableChannel send(sender,ordered,2), recv(receiver,ordered,2);
        send.add_to_queue(sender.pool().with_data(Property::channeled,Bytes{7}));
        send.add_to_queue(sender.pool().with_data(Property::channeled,Bytes{8}));
        EXPECT_TRUE(send.send_and_check_queue());
        ASSERT_EQ(sender.sent.size(),1u);
        EXPECT_EQ(sender.sent.front(),(Bytes{2,0,0,2,1,0,7,1,0,8}));
        sender.ticks+=250000;
        EXPECT_TRUE(send.send_and_check_queue());
        ASSERT_EQ(sender.sent.size(),2u);
        auto p=receiver.incoming(sender.sent.back());
        EXPECT_TRUE(recv.process_packet(p));
        EXPECT_EQ(receiver.delivered,(std::vector<Bytes>{{7},{8}}));
        auto duplicate=receiver.incoming(sender.sent.back());
        EXPECT_FALSE(recv.process_packet(duplicate));
        EXPECT_FALSE(recv.send_and_check_queue());
        auto ack=sender.incoming(receiver.sent.back());
        EXPECT_FALSE(send.process_packet(ack));
        EXPECT_FALSE(send.send_and_check_queue());
    }
}
TEST(PortChannels, PausedLatestAcrossSequenceWrap) {
    ChannelTestPeer sender, receiver;
    SequencedChannel send(sender,true,7), recv(receiver,true,7);
    for(unsigned seq=1;seq<=32770;++seq) {
        send.add_to_queue(sender.pool().with_data(Property::channeled,Bytes{42}));
        ASSERT_TRUE(send.send_and_check_queue());
        auto p=receiver.incoming(sender.sent.back());
        ASSERT_EQ(p->sequence(),seq%32768);
        ASSERT_TRUE(recv.process_packet(p));
        ASSERT_FALSE(recv.send_and_check_queue());
        if(seq==32767 || seq==32768) {
            sender.ticks+=250000;
            ASSERT_TRUE(send.send_and_check_queue());
            auto retry=receiver.incoming(sender.sent.back());
            ASSERT_FALSE(recv.process_packet(retry));
            ASSERT_FALSE(recv.send_and_check_queue());
        }
        auto ack=sender.incoming(receiver.sent.back());
        ASSERT_FALSE(send.process_packet(ack));
        ASSERT_FALSE(send.send_and_check_queue());
    }
    EXPECT_EQ(receiver.delivered.size(),32770u);
}
}

#include "../src/internal_packets.hpp"
TEST(PortHandshake, RequestRejectsTruncatedSocketAddress) {
    using namespace seamless::lnl::port;
    using seamless::lnl::Bytes;
    for (auto size : {16,28}) {
        Bytes address(static_cast<std::size_t>(size),19), data{0,17,255};
        auto packet = NetConnectRequestPacket::make(data,address,123456789,127);
        packet->connection_number(3);
        EXPECT_EQ(NetConnectRequestPacket::get_protocol_id(*packet),13);
        auto request = NetConnectRequestPacket::from_data(*packet);
        ASSERT_TRUE(request);
        EXPECT_EQ(request->connection_number,3u);
        EXPECT_EQ(request->connection_time,123456789);
        EXPECT_EQ(request->peer_id,127);
        EXPECT_EQ(request->target_address,address);
        EXPECT_EQ(request->data,data);
        packet->size=17+address.size();
        EXPECT_FALSE(NetConnectRequestPacket::from_data(*packet));
    }
}
TEST(PortHandshake, AcceptAndNetworkChangeDecodeWithSameFields) {
    using namespace seamless::lnl::port;
    for (bool changed : {false,true}) {
        auto packet = changed ? NetConnectAcceptPacket::make_network_changed(9876,2,42)
                              : NetConnectAcceptPacket::make(9876,2,42);
        auto accept = NetConnectAcceptPacket::from_data(*packet);
        ASSERT_TRUE(accept);
        EXPECT_EQ(accept->connection_time,9876);
        EXPECT_EQ(accept->connection_number,2u);
        EXPECT_EQ(accept->peer_id,42);
        EXPECT_EQ(accept->peer_network_changed,changed);
        packet->raw_data[10]=2;
        EXPECT_FALSE(NetConnectAcceptPacket::from_data(*packet));
    }
}

#include "../src/lite_net_peer.hpp"
TEST(PortPeer, MigrationKeepsProbeClockAndIgnoresOldRouteDisconnectAndConnectRequest) {
    using namespace seamless::lnl;
    using namespace seamless::lnl::port;
    Bytes addr(16);
    NetConnectRequestPacket request{0,0,1,addr,{}};
    std::vector<Property> sent;
    LiteNetPeer peer(addr,1,true,0,[&](const NetPacket& p) {
        sent.push_back(p.property());
        return static_cast<int>(p.size);
    },request);
    EXPECT_TRUE(sent.empty());
    peer.send_connect_accept();
    NetPacket disc(Property::disconnect,0);
    EXPECT_EQ(peer.process_disconnect(disc),DisconnectResult::disconnect);
    peer.update_mtu_logic(700);
    peer.initiate_endpoint_change();
    EXPECT_EQ(peer.state(),ConnectionState::endpoint_change);
    EXPECT_EQ(peer.process_disconnect(disc),DisconnectResult::none);
    request.connection_time++;
    EXPECT_EQ(peer.process_connect_request(request),ConnectRequestResult::none);
    peer.update_mtu_logic(300);
    EXPECT_EQ(sent,(std::vector<Property>{Property::connect_accept,Property::mtu_check}));
    EXPECT_TRUE(peer.finish_endpoint_change(addr));
    EXPECT_EQ(peer.process_connect_request(request),ConnectRequestResult::reconnection);
}

#include "../src/retained_resources.hpp"
TEST(PortRetention, HeldHandlesBlockAdmissionAndKeepDistinctGenerationsForTheSameId) {
    using namespace seamless::lnl::port;
    static_assert(!std::is_convertible_v<unsigned,PeerHandle>);
    PeerRecords peers(2);
    auto old=peers.create(1);
    ASSERT_TRUE(old);
    auto copy=*old;
    auto replacement=peers.create(1);
    ASSERT_TRUE(replacement);
    EXPECT_EQ(copy.id(),replacement->id());
    EXPECT_NE(copy,*replacement);
    EXPECT_EQ(copy.hash(),old->hash());
    old.reset();
    EXPECT_FALSE(peers.create(2));
    copy=PeerHandle{};
    EXPECT_TRUE(peers.create(2));
}
TEST(PortRetention, KeptOwnedBodyStillConsumesCapacityAfterCallbackThrows) {
    using namespace seamless::lnl;
    using namespace seamless::lnl::port;
    OwnedBodies bodies(100,1);
    std::shared_ptr<const Event> saved;
    Event event{EventType::received,{},Bytes(10)};
    event.data.reserve(60);
    const auto capacity=event.data.capacity();
    try {
        saved=bodies.acquire(std::move(event));
        throw std::runtime_error("handler");
    } catch(const std::runtime_error&) {}
    ASSERT_TRUE(saved);
    EXPECT_EQ(saved->data.size(),10u);
    EXPECT_EQ(bodies.bytes(),capacity);
    EXPECT_FALSE(bodies.acquire(Event{EventType::received,{},Bytes{1}}));
    saved.reset();
    EXPECT_EQ(bodies.bytes(),0u);
    EXPECT_TRUE(bodies.acquire(Event{EventType::received,{},Bytes{1}}));
}

#include "../src/connection_request.hpp"
TEST(PortRequest, UpdatesInPlaceAndSolvesOnlyOnceUsingLatestKey) {
    using namespace seamless::lnl::port;
    NetConnectRequestPacket packet{1,0,1,{},{2,0,'a'}};
    int solved=0;
    ConnectionRequest request(packet,[&](auto result,const auto& data,auto reason){
        EXPECT_EQ(result,ConnectionRequestResult::accept);
        EXPECT_EQ(data.peer_id,9);
        EXPECT_TRUE(reason.empty());
        ++solved;
        return true;
    });
    packet.connection_number=1;
    packet.peer_id=9;
    packet.data={2,0,'b'};
    request.update_request(packet);
    packet.peer_id=2;
    request.update_request(packet);
    EXPECT_TRUE(request.accept_if_key("b"));
    EXPECT_FALSE(request.reject({},false));
    EXPECT_FALSE(request.accept());
    EXPECT_EQ(solved,1);
}

#include "../src/net_packet_reader.hpp"
TEST(PortReader, ClearsBeforeFaultIsolationAndRearmsOnNextUse) {
    using namespace seamless::lnl::port;
    class Manager final:public ReaderManager {
    public:
        std::string calls;
        bool release_completion(NetPacket&) noexcept override { calls+='R'; return false; }
        void mark_receive_failed(const std::shared_ptr<void>&) noexcept override {calls+='F';}
        void disconnect_invalid_protocol(const std::shared_ptr<void>&) override {
            calls+='D'; throw std::runtime_error("disconnect listener");
        }
        void recycle_packet(Packet) noexcept override {calls+='P';}
        void recycle_event() noexcept override {calls+='E';}
    } manager;
    NetPacketReader reader(manager);
    for(int i=0;i<2;++i) {
        reader.set_source(std::make_unique<NetPacket>(10),4);
        EXPECT_EQ(reader.data().size(),6u);
        reader.recycle(true);
        EXPECT_EQ(reader.data().size(),6u);
        reader.recycle_internal();
        reader.recycle(false);
        EXPECT_TRUE(reader.data().empty());
    }
    EXPECT_EQ(manager.calls,"RFDPERFDPE");
}
TEST(PortPeer, SingleIsUnwrappedAndMergedSendsCountDatagrams) {
    using namespace seamless::lnl;
    using namespace seamless::lnl::port;
    Bytes addr(16);
    std::vector<Bytes> sent;
    LiteNetPeer peer(addr,1,false,0,[&](const NetPacket& packet) {
        sent.emplace_back(packet.raw_data.data(),packet.raw_data.data()+packet.size);
        return static_cast<int>(packet.size);
    });
    peer.enable_statistics=true;
    NetPacket p(Property::unreliable,1);
    p.raw_data[1]=33;
    peer.send_user_data(p);
    peer.send_merged();
    peer.send_user_data(p);
    peer.send_user_data(p);
    peer.send_merged();
    ASSERT_EQ(sent.size(),2u);
    EXPECT_EQ(sent[0],(Bytes{0,33}));
    EXPECT_EQ(sent[1],(Bytes{13,2,0,0,33,2,0,0,33}));
    EXPECT_EQ(peer.statistics.packets_sent(),2u);
    EXPECT_EQ(peer.statistics.bytes_sent(),11u);
}
