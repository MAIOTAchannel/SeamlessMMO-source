#include "../src/lite_net_manager.hpp"
#include <cstring>
#include <unistd.h>
#include <utility>
#include <gtest/gtest.h>

namespace seamless::lnl {
using namespace std::chrono_literals;
class ContractPolicy final : public IChannelThreeFragmentPolicy {
  public:
    enum class Fault { none, begin, retain, allocate, release };
    bool authenticated = true, expired = false;
    Fault fault{};
    unsigned windows{}, parts{}, begins{}, allocations{};
    std::uint32_t window_key{},receive_key{},begin_key{};
    std::vector<ReleaseReason> releases;
    bool can_receive(std::uint32_t key) override { receive_key=key; return authenticated; }
    Token try_reserve_reorder_window(std::uint32_t key) override {
        window_key=key;
        ++windows;
        return std::make_unique<Reservation>();
    }
    Token try_begin(std::uint32_t key, unsigned, unsigned count, View) override {
        begin_key=key;
        if (fault == Fault::begin)
            throw std::runtime_error("begin");
        if (count > 35)
            return {};
        ++begins;
        return std::make_unique<Reservation>();
    }
    bool try_retain(Reservation &, unsigned, std::size_t) override {
        if (fault == Fault::retain)
            throw std::runtime_error("retain");
        ++parts;
        return true;
    }
    bool try_allocate_completed(Reservation &, std::size_t n) override {
        if (fault == Fault::allocate)
            throw std::runtime_error("allocate");
        ++allocations;
        return n <= 34816;
    }
    bool is_expired(Reservation &) override { return expired; }
    void release(Token, ReleaseReason r) override {
        releases.push_back(r);
        if (fault == Fault::release)
            throw std::runtime_error("release");
    }
    void release_reorder_window(Token, ReleaseReason) override { --windows; }
};

using namespace std::chrono_literals;
class ReviewFixture : public testing::Test {
protected:
    std::shared_ptr<ContractPolicy> policy=std::make_shared<ContractPolicy>();
    std::chrono::steady_clock::time_point now{};decltype(now) last{};
    Settings config() {
        Settings s;s.channel_three_policy=policy;s.enable_statistics=true;
        s.monotonic_now=[this]{return now;};
        s.utc_now=[this]{return std::chrono::system_clock::time_point(now.time_since_epoch());};return s;
    }
    NetManager manager{config()};NetManager::Impl& m=*manager.impl_;
    using Endpoint=port::SocketAddress;
    std::vector<Bytes> outbound;
    void capture(){m.test_transport=[this](const Endpoint&,const port::NetPacket& p){outbound.emplace_back(p.raw_data.data(),p.raw_data.data()+p.size);return static_cast<int>(p.size);};}
    NetPeer outgoing(unsigned n,unsigned number=0){auto ep=endpoint(n);auto h=*m.allocate(ep);auto p=std::make_unique<port::LiteNetPeer>(ep.serialize(),static_cast<int>(h.id()),false,0,[this,h](const auto& packet){return m.send_raw(port::PeerAccess::record(h)->address,packet);},number,View{},5);m.add_peer(h,std::move(p));++m.admitted;m.peers.at(h).slot=true;return h;}
    void migrate(NetPeer h,unsigned n){m.settings.allow_peer_address_change=true;auto p=m.find(h);auto packet=port::NetConnectAcceptPacket::make_network_changed(p->core().connect_time(),p->core().number(),static_cast<int>(h.id()));receive(endpoint(n),packet->raw_data);}
    Endpoint endpoint(unsigned n) {
        sockaddr_in addr{};addr.sin_family=AF_INET;addr.sin_addr.s_addr=htonl(INADDR_LOOPBACK);
        addr.sin_port=htons(static_cast<std::uint16_t>(1000+n));
        Endpoint ep;ep.length=sizeof(addr);std::memcpy(&ep.addr,&addr,sizeof(addr));return ep;
    }
    NetPeer create(unsigned index=0,bool activate=true) {
        auto ep=endpoint(index);if(auto it=m.endpoints.find(ep);it!=m.endpoints.end()) m.remove_peer(it->second);
        auto h=*m.allocate(ep);
        port::NetConnectRequestPacket req{5,0,1,ep.serialize(),{}};
        auto core=std::make_unique<port::LiteNetPeer>(ep.serialize(),static_cast<int>(h.id()),m.settings.mtu_discovery,
            m.settings.mtu_override,[this,h](const auto& p){return m.send_raw(port::PeerAccess::record(h)->address,p);},req);
        m.add_peer(h,std::move(core));
        ++m.live_count;++m.admitted;m.peers.at(h).slot=m.peers.at(h).counted=true;
        if(activate) { EXPECT_TRUE(manager.activate_channel_three(h)); }
        return h;
    }
    static void put(Bytes& dest,std::size_t pos,std::uint64_t n,unsigned length) {
        for(unsigned i=0;i<length;++i) dest[pos+i]=static_cast<std::uint8_t>(n>>(8*i));
    }
    static Bytes encoded_key(const std::string& s) {
        Bytes result(2);
        put(result,0,s.empty()?0:s.size()+1,2);
        for(unsigned char value:s) result.push_back(value);
        return result;
    }
    Bytes request(unsigned time,unsigned number=0,std::uint8_t payload=0) {
        Bytes b(35);b[0]=static_cast<std::uint8_t>(6|(number<<5));b[1]=13;put(b,5,time,8);b[17]=16;b.back()=payload;return b;
    }
    void receive(const Endpoint& ep,View b) {
        auto p=m.pool.get(b.size());std::copy(b.begin(),b.end(),p->raw_data.begin());m.receive(ep,std::move(p));
    }
    void fragment(NetPeer h,unsigned seq,unsigned part,unsigned count,std::size_t size=1,unsigned ch=3,unsigned id=7) {
        Bytes b(10+size);b[0]=129;put(b,1,seq,2);b[3]=static_cast<std::uint8_t>(4*ch+2);
        put(b,4,id,2);put(b,6,part,2);put(b,8,count,2);receive(port::PeerAccess::record(h)->address,b);
    }
    void update(){m.update(std::chrono::duration<float,std::milli>(now-last).count());last=now;}
    void socket_allocation_failure(bool fail_complete) {
        struct Upstream final : std::pmr::memory_resource {
            std::size_t fail_size{};
            std::atomic<bool> fired{};
            void* do_allocate(std::size_t n,std::size_t align) override {
                if(n==fail_size && !fired.exchange(true)) throw std::bad_alloc{};
                return std::pmr::new_delete_resource()->allocate(n,align);
            }
            void do_deallocate(void* p,std::size_t n,std::size_t a) override {
                std::pmr::new_delete_resource()->deallocate(p,n,a);
            }
            bool do_is_equal(const std::pmr::memory_resource& r) const noexcept override {return this==&r;}
        } upstream;
        // At MTU 1024 the final part of 3000 bytes has 972 bytes after two 1014-byte parts.
        upstream.fail_size=fail_complete ? 0 : 972;
        std::atomic<bool> complete_fault{};
        NetManager server,first,other;
        auto shared=std::make_shared<port::FragmentStorage>(0,&upstream);
        server.impl_->fragment_storage=shared;
        if(fail_complete) server.impl_->test_completed_allocator=[&](std::size_t size) {
            if(size==3000 && !complete_fault.exchange(true)) throw std::bad_alloc{};
            return server.impl_->pool.get(size);
        };
        ASSERT_TRUE(server.start(0,false));ASSERT_TRUE(first.start(0,false));ASSERT_TRUE(other.start(0,false));
        auto a=first.connect("127.0.0.1",server.local_port(),"test");
        auto b=other.connect("127.0.0.1",server.local_port(),"test");
        ASSERT_TRUE(a);ASSERT_TRUE(b);
        bool marker=false;unsigned disconnects=0;
        std::vector<NetPeer> connected;
        auto pump=[&] {
            server.poll_events([&](const Event& e){
                if(e.type==EventType::request) {EXPECT_TRUE(server.accept_if_key(e,"test"));}
                if(e.type==EventType::connected) connected.push_back(e.peer);
                if(e.type==EventType::received) {
                    auto ep=server.remote_endpoint(e.peer);
                    marker=ep && ep->second==other.local_port() && e.data==Bytes{91};
                }
                if(e.type==EventType::disconnected) ++disconnects;
            });
        };
        auto until=[&](auto ready) {
            auto deadline=std::chrono::steady_clock::now()+5s;
            do {pump();if(ready()) return true;std::this_thread::sleep_for(2ms);}
            while(std::chrono::steady_clock::now()<deadline);
            return false;
        };
        ASSERT_TRUE(until([&]{return connected.size()==2 && first.is_connected(*a) && other.is_connected(*b);}));
        ASSERT_TRUE(first.send(*a,Bytes(3000,42),0,DeliveryMethod::reliable_ordered));first.trigger_update();
        ASSERT_TRUE(until([&]{return (complete_fault.load() || upstream.fired.load()) && shared->used()>0;}));
        ASSERT_TRUE(other.send(*b,Bytes{91},0,DeliveryMethod::unreliable));other.trigger_update();
        EXPECT_TRUE(until([&]{return marker;}));EXPECT_EQ(disconnects,0u);
        for(const auto& h:connected) EXPECT_TRUE(server.is_connected(h));
    }
    void discard(){manager.poll_events([](auto&){});}
};
TEST_F(ReviewFixture, CompletionOwnershipOutlivesCallbackAndStop) {
    auto id = create();
    fragment(id, 0, 0, 1);
    EXPECT_TRUE(policy->releases.empty());
    std::shared_ptr<const Event> held;
    manager.poll_events_owned([&](auto e) {
        held = e;
        EXPECT_TRUE(policy->releases.empty());
    });
    ASSERT_TRUE(manager.start(0, false));
    manager.stop();
    ASSERT_TRUE(held);
    EXPECT_TRUE(policy->releases.empty());
    held.reset();
    EXPECT_EQ(policy->releases, (std::vector{ReleaseReason::completed}));
}
TEST_F(ReviewFixture, PurgeDiscardsOnlyMatchingReceivesInOrder) {
    auto a = create(), b = create(1);
    fragment(a, 0, 0, 1);
    fragment(b, 0, 0, 1);
    fragment(a, 0, 0, 1, 1, 1);
    manager.purge_channel_three(a);
    std::vector<std::pair<NetPeer, unsigned>> received;
    manager.poll_events([&](auto &e) { received.emplace_back(e.peer, e.channel); });
    EXPECT_EQ(received, (std::vector<std::pair<NetPeer, unsigned>>{{b, 3}, {a, 1}}));
}
TEST_F(ReviewFixture, CallbackFaultPreservesOtherPeerAndChannels) {
    auto a = create(), b = create(1);
    fragment(a, 0, 0, 1);
    fragment(a, 1, 0, 1);
    fragment(b, 0, 0, 1);
    fragment(a, 0, 0, 1, 1, 0);
    unsigned count = 0;
    manager.poll_events([&](auto &e) {
        ++count;
        if (e.peer == a && e.channel == 3)
            throw std::runtime_error("listener");
    });
    EXPECT_EQ(count, 3u);
    EXPECT_FALSE(manager.is_connected(a));
    EXPECT_TRUE(manager.is_connected(b));
    EXPECT_EQ(policy->releases.size(), 3u);
    bool disconnect = false;
    manager.poll_events(
        [&](auto &e) { disconnect = e.type == EventType::disconnected && e.peer == a; });
    EXPECT_TRUE(disconnect);
}
TEST_F(ReviewFixture, ExpiredAssemblyAllowsSameFragmentIdAgain) {
    auto id = create();
    fragment(id, 0, 0, 2);
    policy->expired = true;
    update();
    EXPECT_TRUE(manager.is_connected(id));
    EXPECT_EQ(policy->releases, (std::vector{ReleaseReason::expired}));
    policy->expired = false;
    fragment(id, 1, 0, 1);
    discard();
    EXPECT_EQ(policy->begins, 2u);
    EXPECT_EQ(policy->releases.back(), ReleaseReason::completed);
}
TEST_F(ReviewFixture, ReorderedAndDuplicateFragmentsChargeUniqueParts) {
    auto id = create();
    fragment(id, 1, 1, 35, 1000);
    fragment(id, 1, 1, 35, 1000);
    EXPECT_EQ(policy->parts, 0u);
    fragment(id, 0, 0, 35, 1000);
    for (unsigned i = 2; i < 35; ++i)
        fragment(id, i, i, 35, i == 34 ? 816 : 1000);
    EXPECT_EQ(policy->parts, 35u);
    EXPECT_EQ(policy->allocations, 1u);
    discard();
    EXPECT_EQ(policy->releases.size(), 1u);
}
TEST_F(ReviewFixture, CompletionSizeAndFragmentCountLimits) {
    auto a = create();
    fragment(a, 0, 0, 36);
    EXPECT_FALSE(manager.is_connected(a));
    EXPECT_EQ(policy->parts, 0u);
    auto b = create();
    for (unsigned i = 0; i < 35; ++i)
        fragment(b, i, i, 35, i == 34 ? 817 : 1000);
    EXPECT_FALSE(manager.is_connected(b));
    EXPECT_EQ(policy->releases.back(), ReleaseReason::rejected);
    auto c = create();
    for (unsigned i = 0; i < 35; ++i)
        fragment(c, i, i, 35, i == 34 ? 816 : 1000);
    std::size_t bytes = 0;
    manager.poll_events([&](auto &e) {
        if (e.peer == c)
            bytes = e.data.size();
    });
    EXPECT_EQ(bytes, 34816u);
}
TEST_F(ReviewFixture, MissingWindowNonzeroFirstAndOrdinaryChannels) {
    auto a = create(0, false);
    fragment(a, 0, 0, 1);
    EXPECT_FALSE(manager.is_connected(a));
    EXPECT_EQ(policy->begins, 0u);
    auto b = create();
    fragment(b, 0, 1, 2);
    EXPECT_FALSE(manager.is_connected(b));
    EXPECT_EQ(policy->windows, 0u);
    auto c = create(0, false);
    for (unsigned ch = 0; ch < 3; ++ch)
        fragment(c, 0, 0, 1, 512, ch);
    EXPECT_EQ(policy->begins, 0u);
    EXPECT_TRUE(manager.is_connected(c));
}
TEST_F(ReviewFixture, ExceptionsAtEachReservationStageRecycleWindow) {
    for (auto stage : {ContractPolicy::Fault::begin, ContractPolicy::Fault::retain,
                       ContractPolicy::Fault::allocate, ContractPolicy::Fault::release}) {
        auto id = create();
        policy->fault = stage;
        fragment(id, 0, 0, 1);
        discard();
        EXPECT_FALSE(manager.is_connected(id));
        EXPECT_EQ(policy->windows, 0u);
    }
}
TEST_F(ReviewFixture, DuplicatePartInDistinctOrderedPacketFailsWithoutSecondCharge) {
    auto id = create();
    fragment(id, 0, 0, 2);
    fragment(id, 1, 0, 2);
    EXPECT_FALSE(manager.is_connected(id));
    EXPECT_EQ(policy->parts, 1u);
    EXPECT_EQ(policy->releases, (std::vector{ReleaseReason::rejected}));
}
TEST_F(ReviewFixture, ReleaseFaultDuringExplicitPurgeReleasesWindow) {
    auto id = create();
    fragment(id, 0, 0, 2);
    policy->fault = ContractPolicy::Fault::release;
    manager.purge_channel_three(id);
    EXPECT_FALSE(manager.is_connected(id));
    EXPECT_EQ(policy->windows, 0u);
}
TEST_F(ReviewFixture, StopRecyclesOnlyQueuedCompletions) {
    auto a = create();
    fragment(a, 0, 0, 1);
    fragment(a, 1, 0, 1);
    ASSERT_TRUE(manager.start(0, false));
    manager.stop();
    EXPECT_EQ(policy->releases, (std::vector{ReleaseReason::completed, ReleaseReason::completed}));
    EXPECT_EQ(policy->windows, 0u);
}
TEST_F(ReviewFixture, RepeatDeliveryRecyclesPerEventOnce) {
    auto a = create();
    for (unsigned seq = 0; seq < 4; ++seq) {
        fragment(a, seq, 0, 1);
        manager.poll_events([&](auto &e) {
            EXPECT_EQ(e.data.size(), 1u);
            EXPECT_EQ(policy->releases.size(), seq);
        });
        EXPECT_EQ(policy->releases.size(), seq + 1);
    }
}
TEST_F(ReviewFixture, AcceptRegistersPeerAndEventBeforeSubsequentInboundData) {
    receive(endpoint(4), request(10));
    auto id = m.pending.begin()->first;
    manager.poll_events([&](const Event &e) {
        EXPECT_EQ(e.peer, id);
        ASSERT_TRUE(manager.accept(e.peer));
    });
    ASSERT_EQ(manager.connection_state(id), ConnectionState::connected);
    receive(endpoint(4), Bytes{0, 77});
    std::vector<EventType> order;
    manager.poll_events([&](const Event &e) { order.push_back(e.type); });
    EXPECT_EQ(order, (std::vector{EventType::connected, EventType::received}));
}
TEST_F(ReviewFixture, PendingRequestKeyChangeAppliesToSameHandle) {
    auto ep = endpoint(3);
    auto b = request(1);
    b.resize(34);
    auto key = encoded_key("old");
    b.insert(b.end(), key.begin(), key.end());
    receive(ep, b);
    Event held{};
    manager.poll_events([&](const Event &e) { held = e; });
    auto updated = request(2);
    updated.resize(34);
    auto replacement = encoded_key("fresh");
    updated.insert(updated.end(), replacement.begin(), replacement.end());
    receive(ep, updated);
    EXPECT_TRUE(m.events.empty());
    EXPECT_FALSE(manager.accept_if_key(held, "old"));
    EXPECT_EQ(manager.connection_state(held.peer), ConnectionState::shutdown_requested);
}
TEST_F(ReviewFixture, UnknownPeerControlPacketsGetPeerNotFound) {
    // An ordinary loopback socket observes the manager's one-byte response.
    int observer = socket(AF_INET, SOCK_DGRAM, 0);
    ASSERT_GE(observer, 0);
    auto ep = endpoint(0);
    reinterpret_cast<sockaddr_in *>(&ep.addr)->sin_port = 0;
    ASSERT_EQ(bind(observer, reinterpret_cast<sockaddr *>(&ep.addr), ep.length), 0);
    ASSERT_EQ(getsockname(observer, reinterpret_cast<sockaddr *>(&ep.addr), &ep.length), 0);
    m.fd = socket(AF_INET, SOCK_DGRAM, 0);
    ASSERT_GE(m.fd, 0);
    for (auto b : {Bytes(13, 0), Bytes(11, 0), Bytes(1024, 0), Bytes{14}, Bytes{18}}) {
        if (b.size() > 1)
            b[0] = static_cast<std::uint8_t>(b.size() == 13 ? 3 : b.size() == 11 ? 5 : 10);
        receive(ep, b);
        std::uint8_t reply{};
        EXPECT_EQ(recv(observer, &reply, 1, MSG_DONTWAIT), 1);
        EXPECT_EQ(reply, 15);
    }
    ::close(m.fd);
    m.fd = -1;
    ::close(observer);
}
TEST_F(ReviewFixture, ReliableUnorderedDeliversEarlyOnceAndAssemblesOutOfOrder) {
    auto id = create(0, false);
    auto ep = port::PeerAccess::record(id)->address;
    auto data = [&](unsigned n) {
        receive(ep, Bytes{1, static_cast<std::uint8_t>(n), 0, 8, static_cast<std::uint8_t>(n)});
    };
    data(2);
    data(2);
    data(0);
    data(1);
    Bytes second{129, 3, 0, 8, 9, 0, 1, 0, 2, 0, 99};
    receive(ep, second);
    Bytes first{129, 4, 0, 8, 9, 0, 0, 0, 2, 0, 88};
    receive(ep, first);
    std::vector<Bytes> deliveries;
    manager.poll_events([&](auto &e) {
        EXPECT_EQ(e.method, DeliveryMethod::reliable_unordered);
        EXPECT_EQ(e.channel, 2u);
        deliveries.push_back(e.data);
    });
    EXPECT_EQ(deliveries, (std::vector<Bytes>{{2}, {0}, {1}, {88, 99}}));
    EXPECT_TRUE(manager.send(id, Bytes(4000), 2, DeliveryMethod::reliable_unordered));
    EXPECT_EQ(manager.packets_count_in_reliable_queue(id, 2, false), 4u);
}
TEST_F(ReviewFixture, ReviewRetainedEventOnListenerException) {
    auto id = create();
    fragment(id, 0, 0, 1);
    std::shared_ptr<const Event> kept;
    manager.poll_events_owned([&](auto e) {
        kept = e;
        throw std::runtime_error("listener");
    });
    EXPECT_FALSE(manager.is_connected(id));
    EXPECT_EQ(policy->releases.size(), 1u);
    kept.reset();
    EXPECT_EQ(policy->releases.size(), 1u);
}
TEST_F(ReviewFixture, ReviewDisconnectExceptionAfterRecycleFault) {
    auto id = create();
    fragment(id, 0, 0, 1);
    policy->fault = ContractPolicy::Fault::release;
    discard();
    ASSERT_FALSE(manager.is_connected(id));
    bool seen = false;
    EXPECT_NO_THROW(manager.poll_events([&](const auto &e) {
        seen = true;
        EXPECT_EQ(e.reason, DisconnectReason::invalid_protocol);
        throw std::runtime_error("disconnect");
    }));
    EXPECT_TRUE(seen);
}
TEST_F(ReviewFixture, ReviewNewConnectionStartsTimeoutAtAcceptance) {
    receive(endpoint(2), request(10));
    auto id = m.pending.begin()->first;
    now += 4900ms;
    update(); // Normal manager frames continue while the request remains undecided.
    ASSERT_TRUE(manager.accept(id));
    now += 150ms;
    update();
    EXPECT_TRUE(manager.is_connected(id));
}
TEST_F(ReviewFixture, ReviewAcceptedRequestStorage) {
    receive(endpoint(2), request(10));
    auto id = m.pending.begin()->first;
    ASSERT_TRUE(manager.accept(id));
    EXPECT_FALSE(m.pending.contains(id));EXPECT_TRUE(m.request_endpoints.empty());
}
TEST_F(ReviewFixture, ExpiryWhenNextFragmentArrivesBeforeUpdate) {
    auto id = create();
    fragment(id, 0, 0, 2);
    policy->expired = true;
    fragment(id, 1, 0, 1);
    EXPECT_TRUE(manager.is_connected(id));
    EXPECT_EQ(policy->begins, 2u);
    EXPECT_EQ(policy->releases, (std::vector{ReleaseReason::expired}));
    discard();
    EXPECT_EQ(policy->releases.back(), ReleaseReason::completed);
}
TEST_F(ReviewFixture, GeneralChannelDiscardsDuplicateAndChangedMetadata) {
    auto id = create();
    fragment(id, 0, 0, 2, 4, 1);
    fragment(id, 1, 0, 2, 4, 1);
    fragment(id, 2, 1, 3, 4, 1);
    fragment(id, 3, 1, 2000, 4, 1);
    fragment(id, 0, 0, 2, 4, 2);
    ASSERT_EQ(m.find(id)->held_count(),1u);
    fragment(id, 4, 1, 2, 4, 1);
    ASSERT_TRUE(manager.is_connected(id));
    unsigned count = 0;
    manager.poll_events([&](const Event &e) {
        EXPECT_EQ(e.type, EventType::received);
        EXPECT_EQ(e.data.size(), 8u);
        ++count;
    });
    EXPECT_EQ(count, 1u);
}
TEST_F(ReviewFixture, ReceiveAndSendBuffersMatchLocalKernelReference) {
    int reference = socket(AF_INET, SOCK_DGRAM, 0);
    ASSERT_GE(reference, 0);
    ASSERT_TRUE(manager.start(0, false));
    for (int option : {SO_RCVBUF, SO_SNDBUF}) {
        int requested = 1024 * 1024, expected = 0, actual = 0;
        socklen_t len = sizeof(int);
        EXPECT_EQ(setsockopt(reference, SOL_SOCKET, option, &requested, len), 0);
        EXPECT_EQ(getsockopt(reference, SOL_SOCKET, option, &expected, &len), 0);
        EXPECT_EQ(getsockopt(m.fd, SOL_SOCKET, option, &actual, &len), 0);
        EXPECT_EQ(actual, expected);
    }
    ::close(reference);
    manager.stop();
}
TEST_F(ReviewFixture, ActivationPurgeAndReactivationPreserveOutgoingAndSequences) {
    auto h=create();fragment(h,0,0,1);discard();
    for(unsigned i=0;i<4;++i) ASSERT_TRUE(manager.send(h,Bytes(1000,1),3,DeliveryMethod::reliable_ordered));
    manager.purge_channel_three(h);EXPECT_EQ(manager.packets_count_in_reliable_queue(h,3),4u);
    EXPECT_EQ(m.find(h)->channel_state(14)->rx,1u);EXPECT_TRUE(manager.activate_channel_three(h));
    update();auto before=*m.find(h)->channel_state(14);ASSERT_EQ(before.pending,4u);
    manager.purge_channel_three(h);EXPECT_EQ(m.find(h)->channel_state(14)->pending,4u);
}
TEST_F(ReviewFixture, AckWindowChecksBeforeBitmapAndCountsMissing) {
    auto h=create();for(int i=0;i<4;++i) ASSERT_TRUE(manager.send(h,Bytes(1000,1),0,DeliveryMethod::reliable_ordered));
    update();Bytes ack(13);ack[0]=3;ack[3]=2;ack[4]=3;receive(endpoint(0),ack);
    auto ch=[&]{return *m.find(h)->channel_state(2);};
    ASSERT_EQ(ch().tx_start,2u);ASSERT_EQ(ch().pending,2u);auto loss=m.stats.packet_loss;
    put(ack,1,3,2);ack[4]=255;receive(endpoint(0),ack);EXPECT_EQ(ch().pending,2u);EXPECT_EQ(loss,m.stats.packet_loss);
    put(ack,1,2,2);ack[4]=4;receive(endpoint(0),ack);EXPECT_EQ(ch().pending,1u);EXPECT_EQ(m.stats.packet_loss,loss+1);
}
TEST_F(ReviewFixture, UpdateDefersAckSequencedAndUnreliable) {
    capture();auto h=create();fragment(h,0,0,1);ASSERT_TRUE(m.find(h)->channel_state(14)->ack);
    ASSERT_TRUE(manager.send(h,Bytes{1},0,DeliveryMethod::sequenced));ASSERT_TRUE(manager.send(h,Bytes{2},0,DeliveryMethod::unreliable));
    EXPECT_TRUE(outbound.empty());update();EXPECT_FALSE(outbound.empty());EXPECT_FALSE(m.find(h)->channel_state(14)->ack);
    EXPECT_EQ(m.find(h)->channel_state(1)->tx,1u);EXPECT_TRUE(manager.set_update_time(3ms));EXPECT_EQ(m.settings.update_time,3ms);
}
TEST_F(ReviewFixture, AdmissionLeavesDecisionToListenerAndCoalescesNewerRequests) {
    m.settings.max_peers=1;m.settings.max_pending_requests=1;create();
    auto addr=endpoint(1);receive(addr,request(10));receive(addr,request(9,0,3));receive(addr,request(11,1,4));receive(endpoint(2),request(12));
    ASSERT_EQ(m.pending.size(),1u);unsigned count{};
    manager.poll_events([&](const Event& e){++count;EXPECT_EQ(e.data,Bytes{4});EXPECT_FALSE(manager.accept(e.peer));EXPECT_TRUE(manager.reject(e.peer,Bytes{5}));});
    EXPECT_EQ(count,1u);
}
TEST_F(ReviewFixture, LifecycleNotificationsUnderReceiveBackpressure) {
    auto h=create();for(unsigned i=0;i<8193;++i) receive(endpoint(0),Bytes{0,1});
    EXPECT_EQ(m.events.size(),8192u);ASSERT_TRUE(manager.disconnect(h));unsigned n{};
    manager.poll_events([&](const Event& e){if(e.type==EventType::disconnected) ++n;});EXPECT_EQ(n,1u);
}
TEST_F(ReviewFixture, SimultaneousRequestsAndClosingTimestamp) {
    auto h=outgoing(2);auto ep=endpoint(2);receive(ep,request(6));EXPECT_EQ(manager.connection_state(h),ConnectionState::outgoing);
    receive(ep,request(4));EXPECT_FALSE(m.find(h));ASSERT_TRUE(m.request_endpoints.contains(ep));
    auto r=m.request_endpoints.at(ep);ASSERT_TRUE(manager.reject(r));receive(ep,request(4));
    ASSERT_TRUE(m.request_endpoints.contains(ep));auto next=m.request_endpoints.at(ep);
    EXPECT_NE(r,next);ASSERT_TRUE(manager.accept(next));EXPECT_EQ(m.find(next)->core().number(),1u);
}
TEST_F(ReviewFixture, EqualTimeTieUsesReverseEndpointBytes) {
    auto h=outgoing(3);auto ep=endpoint(3);auto b=request(5);auto address=ep.serialize();std::copy(address.begin(),address.end(),b.begin()+18);
    receive(ep,b);EXPECT_TRUE(m.find(h));b[18+address.size()-1]=255;receive(ep,b);
    EXPECT_FALSE(m.find(h));EXPECT_TRUE(m.request_endpoints.contains(ep));
}
TEST_F(ReviewFixture, EqualTimeTieScansPastLargerRemoteByte) {
    auto h=outgoing(3);auto ep=endpoint(3);auto b=request(5);auto address=ep.serialize();
    address[7]=0;address[0]=255;std::copy(address.begin(),address.end(),b.begin()+18);
    receive(ep,b);EXPECT_FALSE(m.find(h));EXPECT_TRUE(m.request_endpoints.contains(ep));
}
TEST_F(ReviewFixture, OutgoingAcceptIgnoresReceiveCapacityAndDuplicateAccept) {
    auto h=outgoing(3);auto source=create(2);for(unsigned n=0;n<8192;++n) receive(endpoint(2),Bytes{0});
    auto packet=port::NetConnectAcceptPacket::make(5,0,9);
    receive(endpoint(3),packet->raw_data);EXPECT_TRUE(manager.is_connected(h));
    unsigned connects=0, bodies=0;
    manager.poll_events([&](const Event& event){
        if(event.type==EventType::connected && event.peer==h) ++connects;
        if(event.type==EventType::received && event.peer==source) ++bodies;
    });
    EXPECT_EQ(connects,1u);EXPECT_EQ(bodies,8192u);
    receive(endpoint(3),packet->raw_data);EXPECT_TRUE(m.events.empty());EXPECT_TRUE(manager.is_connected(source));
}
TEST_F(ReviewFixture, ConnectedReconnectAndClosingNumberRollover) {
    auto h=outgoing(2,3);auto accept=port::NetConnectAcceptPacket::make(5,3,3);receive(endpoint(2),accept->raw_data);
    ASSERT_TRUE(manager.start(0,false));EXPECT_EQ(manager.connect("127.0.0.1",1002,"key"),h);
    EXPECT_TRUE(manager.disconnect(h));auto next=manager.connect("127.0.0.1",1002,"key");ASSERT_TRUE(next);ASSERT_NE(h,*next);
    {std::lock_guard guard(m.lock);EXPECT_EQ(m.find(*next)->core().number(),0u);}manager.stop();
}
TEST_F(ReviewFixture, ClosingPeerKeepsConnectionSlotUntilErased) {
    m.settings.max_peers=1;auto h=create();ASSERT_TRUE(manager.disconnect(h));receive(endpoint(1),request(10));
    auto waiting=m.request_endpoints.at(endpoint(1));EXPECT_FALSE(manager.accept(waiting));
    receive(endpoint(0),Bytes{14});EXPECT_TRUE(manager.accept(waiting));EXPECT_EQ(m.admitted,1u);EXPECT_TRUE(m.pending.empty());
}
TEST_F(ReviewFixture, GatewayKeyDecisionRejectsWhenClosingConsumesLastSlot) {
    m.settings.max_peers=1;auto h=create();ASSERT_TRUE(manager.disconnect(h));
    auto bytes=request(1);bytes.resize(34);auto key=encoded_key("gateway");bytes.insert(bytes.end(),key.begin(),key.end());
    receive(endpoint(1),bytes);manager.poll_events([&](const Event& e){if(e.type==EventType::request){
        EXPECT_FALSE(manager.accept_if_key(e,"gateway"));EXPECT_EQ(manager.connection_state(e.peer),ConnectionState::shutdown_requested);
    }});EXPECT_TRUE(m.pending.empty());now+=6s;update();update();EXPECT_TRUE(m.endpoints.empty());
}
TEST_F(ReviewFixture, ThreeChannelRejectAndShutdownSkipReservations) {
    m.settings.channels_count=3;receive(endpoint(0),request(42));ASSERT_TRUE(manager.reject(m.request_endpoints.at(endpoint(0))));
    ASSERT_TRUE(manager.start(0,false));manager.stop();EXPECT_EQ(policy->windows,0u);EXPECT_TRUE(policy->releases.empty());
}
TEST_F(ReviewFixture, AddressChangeAppliedDuringPollWithPreviousAddressAndInitialMtu) {
    auto h=create();auto before=manager.remote_endpoint(h);migrate(h,1);
    EXPECT_EQ(manager.remote_endpoint(h),before);EXPECT_EQ(manager.connection_state(h),ConnectionState::endpoint_change);
    unsigned events{};manager.poll_events([&](const Event& e){++events;EXPECT_EQ(e.previous_endpoint,before);
        EXPECT_EQ(manager.remote_endpoint(h),endpoint(1).endpoint());EXPECT_EQ(manager.mtu(h),1024);});
    EXPECT_EQ(events,1u);EXPECT_EQ(m.endpoints.at(endpoint(1)),h);EXPECT_FALSE(m.endpoints.contains(endpoint(0)));
}
TEST_F(ReviewFixture, MovingPeerSurvivesDelayedPoll) {
    auto h=create();migrate(h,1);now+=6s;update();EXPECT_EQ(manager.connection_state(h),ConnectionState::endpoint_change);
    discard();EXPECT_TRUE(manager.is_connected(h));EXPECT_EQ(manager.remote_endpoint(h),endpoint(1).endpoint());
}
TEST_F(ReviewFixture, MigrationCommitsIndexOnlyIfDestinationStillFree) {
    auto h=create();migrate(h,1);discard();migrate(h,2);auto other=outgoing(2);discard();
    EXPECT_EQ(m.endpoints.at(endpoint(2)),other);EXPECT_EQ(m.endpoints.at(endpoint(1)),h);
    EXPECT_EQ(m.endpoints.size(),m.peers.size());
}
TEST_F(ReviewFixture, DisconnectDuringMigrationReclaimsSlotWithoutShutdownOk) {
    auto h=create();migrate(h,1);ASSERT_TRUE(manager.disconnect(h));discard();
    EXPECT_EQ(manager.remote_endpoint(h),endpoint(0).endpoint());
    now+=6s;update();update();EXPECT_EQ(m.admitted,0u);EXPECT_TRUE(m.endpoints.empty());
}
TEST_F(ReviewFixture, MigrationDoesNotSuspendAssemblyExpiry) {
    auto h=create();fragment(h,0,0,2);migrate(h,1);policy->expired=true;now+=6s;update();
    EXPECT_EQ(manager.connection_state(h),ConnectionState::endpoint_change);EXPECT_EQ(m.find(h)->held_count(),0u);
    EXPECT_EQ(policy->releases,(std::vector{ReleaseReason::expired}));
}
TEST_F(ReviewFixture, NestedMergedUsesPeerScope) {
    auto h=create();receive(endpoint(0),Bytes{13,6,0,13,3,0,0,1,2,1,0,18});
    unsigned n{};manager.poll_events([&](const Event& e){++n;EXPECT_EQ(e.data,(Bytes{1,2}));});EXPECT_EQ(n,1u);
    manager.disconnect(h);receive(endpoint(0),Bytes{13,1,0,14});EXPECT_EQ(manager.connection_state(h),ConnectionState::disconnected);
}
TEST_F(ReviewFixture, MergedValidPrefixAndMtuStop) {
    capture();m.settings.mtu_discovery=true;auto h=create();receive(endpoint(0),Bytes{13,2,0,0,9,3,0,0});
    unsigned n{};manager.poll_events([&](const Event& e){++n;EXPECT_EQ(e.data,Bytes{9});});EXPECT_EQ(n,1u);
    for(int i=0;i<5;++i){now+=1s;update();}
    EXPECT_EQ(std::count_if(outbound.begin(),outbound.end(),[](auto& b){return (b[0]&31)==10;}),3);
    Bytes reply(1164);reply[0]=11;put(reply,1,1164,4);put(reply,1160,1164,4);receive(endpoint(0),reply);
    EXPECT_EQ(manager.mtu(h),1024);
}
TEST_F(ReviewFixture, PingPongUsesStoppedTimerAndMissingPing) {
    capture();auto h=create();now+=1s;update();Bytes pong(11);pong[0]=5;put(pong,1,2,2);
    now+=10ms;receive(endpoint(0),pong);EXPECT_EQ(manager.rtt(h),10);
    now+=90ms;receive(endpoint(0),pong);EXPECT_EQ(manager.rtt(h),10);
    now+=1s;update();now+=1s;update();EXPECT_GT(*manager.rtt(h),10);
    outbound.clear();receive(endpoint(0),Bytes{4,2,0});receive(endpoint(0),Bytes{4,1,0});ASSERT_EQ(outbound.size(),1u);
}
TEST_F(ReviewFixture, RetryIntervalsAndSingleDisconnect) {
    capture();auto h=outgoing(0);for(unsigned i=0;i<10;++i){now+=501ms;update();}EXPECT_EQ(outbound.size(),11u);
    now+=501ms;update();EXPECT_EQ(manager.connection_state(h),ConnectionState::disconnected);
    auto b=create(1);outbound.clear();manager.disconnect(b);now+=299ms;update();EXPECT_EQ(outbound.size(),1u);
    now+=1ms;update();ASSERT_EQ(outbound.size(),2u);auto packet=outbound.back();receive(endpoint(1),packet);
    unsigned n{};manager.poll_events([&](const Event& e){if(e.peer==b && e.type==EventType::disconnected) ++n;});EXPECT_EQ(n,1u);
}
TEST_F(ReviewFixture, ReliableSequencedAcknowledgesLatestAndRetransmitsOnlyLast) {
    capture();auto h=create();auto ch=[&]{return *m.find(h)->channel_state(7);};
    for(unsigned n=0;n<3;++n) ASSERT_TRUE(manager.send(h,Bytes{static_cast<std::uint8_t>(n)},1,DeliveryMethod::reliable_sequenced));
    update();EXPECT_EQ(ch().tx,3u);EXPECT_EQ(ch().pending,1u);
    outbound.clear();now+=100ms;update();ASSERT_EQ(outbound.size(),1u);EXPECT_EQ(outbound.back().back(),2u);
    EXPECT_EQ(manager.statistics().resent,1u);
    receive(endpoint(0),Bytes{3,2,0,7});EXPECT_EQ(ch().pending,1u);receive(endpoint(0),Bytes{3,3,0,7});EXPECT_EQ(ch().pending,0u);
    for(auto b:{Bytes{1,4,0,7,44},Bytes{1,3,0,7,33},Bytes{1,4,0,7,44}}) receive(endpoint(0),b);
    EXPECT_TRUE(ch().ack);EXPECT_EQ(ch().rx,4u);unsigned count{};
    manager.poll_events([&](const Event& e){++count;EXPECT_EQ(e.data,Bytes{44});EXPECT_EQ(e.method,DeliveryMethod::reliable_sequenced);});
    EXPECT_EQ(count,1u);update();EXPECT_FALSE(ch().ack);
}
TEST_F(ReviewFixture, PublicMtuTracksLivePeerAndOverride) {
    auto a=create();EXPECT_EQ(manager.mtu(a),1024);m.settings.mtu_override=1280;auto b=create(1);
    EXPECT_EQ(manager.mtu(b),1280);m.remove_peer(b);now+=6s;update();EXPECT_EQ(manager.mtu(b),1280);EXPECT_FALSE(manager.mtu(NetPeer{}));
}
TEST_F(ReviewFixture, ConnectionStateTracksTransportBeforeEventDispatch) {
    auto a=outgoing(0);EXPECT_EQ(manager.connection_state(a),ConnectionState::outgoing);
    auto h=create(1);migrate(h,2);EXPECT_EQ(manager.connection_state(h),ConnectionState::endpoint_change);
    EXPECT_FALSE(manager.is_connected(h));ASSERT_TRUE(manager.disconnect(h));
    EXPECT_EQ(manager.connection_state(h),ConnectionState::shutdown_requested);receive(endpoint(1),Bytes{14});
    EXPECT_EQ(manager.connection_state(h),ConnectionState::disconnected);now+=6s;update();update();
    EXPECT_EQ(manager.connection_state(h),ConnectionState::disconnected);EXPECT_FALSE(manager.is_connected(h));
}
TEST_F(ReviewFixture, FailedOwnedPayloadAlwaysHasAByteReservation) {
    auto h=create();fragment(h,0,0,1,4);std::shared_ptr<const Event> kept;
    manager.poll_events_owned([&](auto e){kept=e;throw 1;});
    ASSERT_TRUE(kept);EXPECT_EQ(kept->data.size(),4u);EXPECT_GE(m.bodies.bytes(),4u);
    EXPECT_EQ(policy->releases.size(),1u);kept.reset();EXPECT_EQ(m.bodies.bytes(),0u);
}
TEST_F(ReviewFixture, UpdateYieldsToReceiverWithoutKeepingErasedIterator) {
    std::vector<NetPeer> handles;for(unsigned i=0;i<71;++i) handles.push_back(create(i,false));
    std::unique_lock guard(m.lock);m.running=true;m.receive_turn=1;
    std::thread receiver([&]{std::lock_guard locked(m.lock);m.remove_peer(handles[63]);++m.receive_turn;m.receive_turn.notify_one();});
    m.update_locked(1,guard);m.running=false;guard.unlock();receiver.join();
    EXPECT_FALSE(m.find(handles[63]));EXPECT_EQ(m.peers.size(),70u);
}
TEST(Lifecycle, ConcurrentStartStop) {
    NetManager manager;
    std::vector<std::thread> threads;
    for (int i = 0; i < 3; ++i)
        threads.emplace_back([&] {
            for (int j = 0; j < 4; ++j) {
                manager.start(0, false);
                manager.stop();
            }
        });
    for (auto &t : threads)
        t.join();
    EXPECT_TRUE(manager.start(0, false));
    manager.stop();
}
} // namespace seamless::lnl

namespace seamless::lnl {
TEST_F(ReviewFixture, RecycledWireIdsKeepSeparatePolicyIdentities) {
    const auto first=create(0,false);
    const auto second=create(1,false);
    m.remove_peer(second);
    m.remove_peer(first);
    const auto a=create(2,false);
    const auto b=create(3,false);
    EXPECT_EQ(a.id(),second.id());
    EXPECT_EQ(b.id(),first.id());
    EXPECT_NE(a,second);
    EXPECT_NE(a.policy_key(),second.policy_key());
    EXPECT_NE(b.policy_key(),first.policy_key());
    EXPECT_NE(a.policy_key(),b.policy_key());
    EXPECT_EQ(NetPeer{}.policy_key(),0u);
    ASSERT_TRUE(manager.activate_channel_three(a));
    fragment(a,0,0,2);
    EXPECT_EQ(policy->window_key,a.policy_key());
    EXPECT_EQ(policy->receive_key,a.policy_key());
    EXPECT_EQ(policy->begin_key,a.policy_key());
}
static_assert(!std::is_copy_constructible_v<NetManager>);
static_assert(!std::is_copy_assignable_v<NetManager>);
TEST_F(ReviewFixture, FullReceiveBacklogStillEstablishesOutgoingPeer) {
    auto h=outgoing(1);
    for(unsigned i=0;i<8192;++i) m.enqueue({EventType::received,h},m.pool.get(1));
    auto packet=port::NetConnectAcceptPacket::make(5,0,0);
    receive(endpoint(1),packet->raw_data);
    EXPECT_TRUE(manager.is_connected(h));
    EXPECT_EQ(m.events.back().event.type,EventType::connected);
}
TEST_F(ReviewFixture, FailedIdentityAllocationReleasesDecidedRequests) {
    std::atomic<std::uint64_t> exhausted{std::uint64_t{UINT32_MAX}+1};
    m.test_policy_keys=&exhausted;
    for(bool accept : {true,false,true}) {
        receive(endpoint(1),request(10));
        ASSERT_EQ(m.pending.size(),1u);
        auto h=m.pending.begin()->first;
        EXPECT_FALSE(accept?manager.accept(h):manager.reject(h));
        EXPECT_TRUE(m.pending.empty());
        EXPECT_TRUE(m.request_endpoints.empty());
    }
}
TEST_F(ReviewFixture, ExplicitFragmentAndMergeLimits) {
    m.settings.max_fragments=2;
    m.settings.max_fragment_bytes=1900;
    m.settings.max_merge_depth=2;
    auto h=create(0,false);
    EXPECT_TRUE(manager.send(h,Bytes(1900),0,DeliveryMethod::reliable_ordered));
    EXPECT_FALSE(manager.send(h,Bytes(1901),0,DeliveryMethod::reliable_ordered));
    fragment(h,0,0,3,1,0);
    EXPECT_EQ(m.find(h)->held_count(),0u);
    fragment(h,1,0,2,1000,0);
    fragment(h,2,1,2,901,0);
    EXPECT_EQ(m.find(h)->held_count(),0u);
    Bytes wrapped{0,17};
    auto wrap=[&] {Bytes next{13,static_cast<std::uint8_t>(wrapped.size()),0};next.insert(next.end(),wrapped.begin(),wrapped.end());wrapped=std::move(next);};
    wrap();wrap();receive(endpoint(0),wrapped);wrap();receive(endpoint(0),wrapped);
    unsigned received=0;manager.poll_events([&](const Event& e){if(e.type==EventType::received) ++received;});EXPECT_EQ(received,1u);
    m.settings.max_merge_depth=0;
    auto deep=create(1,false);
    for(int i=0;i<39;++i) wrap();
    receive(endpoint(1),wrapped);manager.poll_events([&](const Event& e){if(e.peer==deep && e.type==EventType::received) ++received;});EXPECT_EQ(received,2u);
}
TEST_F(ReviewFixture, FailurePreservesSiblingAndMatchesReliableReplay) {
    struct FaultResource final : std::pmr::memory_resource {
        bool armed{};
        void* do_allocate(std::size_t n,std::size_t a) override {
            if(std::exchange(armed,false)) throw std::bad_alloc{};
            return std::pmr::new_delete_resource()->allocate(n,a);
        }
        void do_deallocate(void* p,std::size_t n,std::size_t a) override {std::pmr::new_delete_resource()->deallocate(p,n,a);}
        bool do_is_equal(const std::pmr::memory_resource& r) const noexcept override{return this==&r;}
    };
    // A resource outlives all peers referring to it, including failure exits.
    static FaultResource upstream;
    for(unsigned site=0;site<3;++site) {
        upstream.armed=false;
        bool complete=false;
        m.fragment_storage=std::make_shared<port::FragmentStorage>(0,&upstream);
        m.test_completed_allocator=[&](std::size_t size){
            if(std::exchange(complete,false)) throw std::bad_alloc{};
            return m.pool.get(size);
        };
        auto h=create(site,false);
        fragment(h,0,0,2,1,1,9);
        if(site!=0) fragment(h,0,0,2,1,0,7);
        const auto before=m.fragment_storage->used();
        unsigned seq=site==0?0:1,part=seq;
        if(site==2) complete=true;else upstream.armed=true;
        EXPECT_THROW(fragment(h,seq,part,2,1,0,7),std::bad_alloc);
        if(site<2) {EXPECT_EQ(m.fragment_storage->used(),before);}
        else {EXPECT_GT(m.fragment_storage->used(),before);}
        fragment(h,1,1,2,1,1,9);
        fragment(h,seq,part,2,1,0,7);fragment(h,seq+1,part,2,1,0,7);
        std::vector<unsigned> delivered;
        manager.poll_events([&](const Event& e){if(e.type==EventType::received) delivered.push_back(e.channel);});
        EXPECT_EQ(delivered,(std::vector<unsigned>{1}));
        EXPECT_EQ(m.find(h)->held_count(),site==0?0u:1u);
        m.remove_peer(h);EXPECT_EQ(m.fragment_storage->used(),0u);
    }
}
TEST_F(ReviewFixture, RequestPublicationRollbackAllowsSameEndpointAgain) {
    using Stage=std::remove_reference_t<decltype(m)>::RequestPublication;
    for(auto stage:{Stage::endpoint_index,Stage::event}) {
        m.test_request_publication=[=](Stage reached){if(reached==stage) throw std::bad_alloc{};};
        EXPECT_THROW(receive(endpoint(1),request(11)),std::bad_alloc);
        EXPECT_TRUE(m.pending.empty());EXPECT_TRUE(m.request_endpoints.empty());EXPECT_TRUE(m.events.empty());
        m.test_request_publication={};receive(endpoint(1),request(11));
        ASSERT_EQ(m.pending.size(),1u);ASSERT_EQ(m.events.size(),1u);
        auto h=m.pending.begin()->first;ASSERT_EQ(m.request_endpoints.at(endpoint(1)),h);
        ASSERT_TRUE(manager.accept(h));m.remove_peer(h);discard();
    }
}
TEST_F(ReviewFixture, UpstreamBadAllocDropsOneDatagramAndKeepsSocketAlive) {socket_allocation_failure(false);}
TEST_F(ReviewFixture, CompletedBodyBadAllocDropsOneDatagramAndKeepsSocketAlive) {socket_allocation_failure(true);}
TEST_F(ReviewFixture, LifecycleDoesNotSpendReceiveSlots) {
    auto source=create(2);auto h=outgoing(3);
    for(unsigned i=0;i<8191;++i) receive(endpoint(2),Bytes{0});
    auto accept=port::NetConnectAcceptPacket::make(5,0,7);receive(endpoint(3),accept->raw_data);
    receive(endpoint(2),Bytes{1,0,0,2,17});
    EXPECT_TRUE(manager.is_connected(h));EXPECT_TRUE(manager.is_connected(source));
    EXPECT_EQ(m.receive_events,8192u);unsigned delivered=0,connected=0;
    manager.poll_events([&](const Event& e){delivered+=e.type==EventType::received;connected+=e.type==EventType::connected;});
    EXPECT_EQ(delivered,8192u);EXPECT_EQ(connected,1u);EXPECT_EQ(m.receive_events,0u);
}
TEST_F(ReviewFixture, ReactivatedClosingWindowReleasedAtRemovalOnce) {
    auto h=create();ASSERT_EQ(policy->windows,1);ASSERT_TRUE(manager.disconnect(h));
    EXPECT_EQ(policy->windows,0);ASSERT_TRUE(manager.activate_channel_three(h));
    EXPECT_EQ(policy->windows,1);fragment(h,0,0,2);ASSERT_EQ(m.find(h)->held_count(),1u);
    m.remove_peer(h);EXPECT_EQ(policy->windows,0);EXPECT_EQ(policy->releases.back(),ReleaseReason::peer_disconnected);
    m.remove_peer(h);EXPECT_EQ(policy->windows,0);
}
TEST_F(ReviewFixture, GeneralFragmentsShareBudgetAndReleaseOnRemoval) {
    m.fragment_storage=std::make_shared<port::FragmentStorage>(3500);
    auto a=create(0,false),b=create(1,false);
    fragment(a,0,0,65535,1000,0);
    const auto first=m.fragment_storage->used();EXPECT_GT(first,1000u);EXPECT_LT(first,1400u);
    std::cout << "C++ PMR assembly + one 1000-byte part = " << first << " bytes\n";
    fragment(b,0,0,2,1000,0);EXPECT_EQ(m.fragment_storage->used(),2*first);
    fragment(b,1,1,2,1422,0);
    EXPECT_FALSE(manager.is_connected(b));EXPECT_EQ(m.fragment_storage->used(),first);
    m.remove_peer(a);EXPECT_EQ(m.fragment_storage->used(),0u);
}
TEST_F(ReviewFixture, GeneralBudgetMinimumAndRejectedPeerLifetime) {
    Settings cfg;cfg.max_incomplete_fragment_bytes=cfg.minimum_incomplete_fragment_budget()-1;
    NetManager undersized(cfg);EXPECT_FALSE(undersized.start(0,false));
    ++cfg.max_incomplete_fragment_bytes;NetManager minimum(cfg);EXPECT_TRUE(minimum.start(0,false));minimum.stop();
    receive(endpoint(2),request(5));auto h=m.pending.begin()->first;ASSERT_TRUE(manager.reject(h));
    ASSERT_EQ(manager.connection_state(h),ConnectionState::shutdown_requested);
    fragment(h,0,0,2,32,0);EXPECT_EQ(m.find(h)->held_count(),0u);
    auto normal=create(1,false);ASSERT_TRUE(manager.disconnect(normal));
    fragment(normal,0,0,2,32,0);EXPECT_EQ(m.find(normal)->held_count(),1u);m.remove_peer(normal);
    m.remove_peer(h);EXPECT_EQ(m.fragment_storage->used(),0u);
}
TEST_F(ReviewFixture, MinimumBudgetCompletesOneMaximumLocalAssembly) {
    const auto minimum=m.settings.minimum_incomplete_fragment_budget();
    m.fragment_storage=std::make_shared<port::FragmentStorage>(minimum);
    auto h=create(0,false);
    constexpr unsigned total=65535;
    for(unsigned part=0;part<total;++part) fragment(h,part%32768,part,total,1422,0);
    EXPECT_EQ(m.fragment_storage->used(),0u);ASSERT_EQ(m.events.size(),1u);
    ASSERT_NE(m.events.back().packet,nullptr);EXPECT_EQ(m.events.back().packet->size,Settings::max_wire_fragment_body);
    EXPECT_TRUE(manager.is_connected(h));
}
// C++ admission control, no C# counterpart: a full backlog refuses data before the channel
// acknowledges it, so the sender retransmits and the peer stays connected.
TEST_F(ReviewFixture, FullReceiveBacklogRefusesReliableDataUntilPolled) {
    m.settings.max_receive_events=2;auto h=create();capture();
    receive(endpoint(0),Bytes{1,0,0,2,17});receive(endpoint(0),Bytes{1,1,0,2,18});receive(endpoint(0),Bytes{1,2,0,2,19});
    EXPECT_EQ(m.receive_events,2u);EXPECT_TRUE(manager.is_connected(h));
    EXPECT_EQ(manager.statistics().backpressure_drops,1u);
    std::vector<Bytes> bodies;
    auto drain=[&]{manager.poll_events([&](const Event& e){
        EXPECT_NE(e.type,EventType::disconnected);if(e.type==EventType::received) bodies.push_back(e.data);});};
    drain();EXPECT_EQ(bodies,(std::vector<Bytes>{{17},{18}}));
    // The refused sequence was never marked received, so its retransmission is new data.
    receive(endpoint(0),Bytes{1,2,0,2,19});drain();
    EXPECT_EQ(bodies,(std::vector<Bytes>{{17},{18},{19}}));
    EXPECT_TRUE(manager.is_connected(h));EXPECT_EQ(manager.statistics().backpressure_drops,1u);
}
} // namespace seamless::lnl
