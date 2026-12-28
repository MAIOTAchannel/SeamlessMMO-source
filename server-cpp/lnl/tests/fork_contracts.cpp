#include "../src/lite_net_manager.hpp"
#include <gtest/gtest.h>
#include <cstring>
namespace seamless::lnl {
namespace {
struct Ledger final : IChannelThreeFragmentPolicy {
    struct Assembly : Reservation {std::size_t bytes{};};
    enum class Fault {none,begin,retain,allocate,release};
    Fault fault{};
    unsigned begins{},completions{},release_attempts{},released{},windows{},window_releases{},can_calls{};
    std::size_t active{},retained{};
    bool current{},expired{};
    std::vector<ReleaseReason> reasons;
    bool can_receive(std::uint32_t) override {++can_calls;return current;}
    Token try_reserve_reorder_window(std::uint32_t) override {++windows;return std::make_unique<Reservation>();}
    Token try_begin(std::uint32_t,unsigned,unsigned total,View) override {
        if(fault==Fault::begin) throw 1;
        if(total>35) return {};
        ++begins;return std::make_unique<Assembly>();
    }
    bool try_retain(Reservation& r,unsigned,std::size_t n) override {
        if(fault==Fault::retain) throw 1;
        if(active+n>34816) return false;
        static_cast<Assembly&>(r).bytes+=n; active+=n; retained+=n;return true;
    }
    bool try_allocate_completed(Reservation&,std::size_t n) override {
        if(fault==Fault::allocate) throw 1;
        if(n>34816) return false;
        ++completions;return true;
    }
    bool is_expired(Reservation&) override {return expired;}
    void release(Token r,ReleaseReason why) override {
        active-=static_cast<Assembly&>(*r).bytes;++release_attempts;reasons.push_back(why);
        if(fault==Fault::release) throw 1;
        ++released;
    }
    void release_reorder_window(Token,ReleaseReason) override {++window_releases;}
};
}
class ProtocolFixture : public testing::Test {
protected:
    std::shared_ptr<Ledger> policy=std::make_shared<Ledger>();
    Settings cfg() {Settings s;s.channel_three_policy=policy;return s;}
    NetManager manager{cfg()};
    NetManager::Impl& m=*manager.impl_;
    using Address=port::SocketAddress;
    Address endpoint(unsigned n) {
        sockaddr_in addr{};addr.sin_family=AF_INET;addr.sin_addr.s_addr=htonl(INADDR_LOOPBACK);
        addr.sin_port=htons(static_cast<std::uint16_t>(20000+n));
        Address ep{};std::memcpy(&ep.addr,&addr,sizeof(addr));ep.length=sizeof(addr);return ep;
    }
    NetPeer create(unsigned n=0) {
        auto ep=endpoint(n);auto h=*m.allocate(ep);
        auto p=std::make_unique<port::LiteNetPeer>(ep.serialize(),static_cast<int>(h.id()),false,0,
            [this,ep](const auto& data){return m.send_raw(ep,data);});
        m.add_peer(h,std::move(p));m.peers.at(h).counted=m.peers.at(h).slot=true;++m.admitted;++m.live_count;
        return h;
    }
    void fragment(NetPeer h,unsigned part,unsigned total,std::size_t bytes=10,bool channeled=false,
                  unsigned seq=0,unsigned channel=3) {
        auto p=m.pool.with_property(Property::channeled,10+bytes);
        p->channel_id(static_cast<std::uint8_t>(channel*4+2));p->fragment_id(9);
        p->fragment_part(static_cast<std::uint16_t>(part));p->fragments_total(static_cast<std::uint16_t>(total));
        p->sequence(static_cast<std::uint16_t>(seq));p->mark_fragmented();
        auto peer=m.find(h);
        if(channeled) peer->process_channeled(std::move(p));
        else peer->add_reliable_packet(DeliveryMethod::reliable_ordered,std::move(p));
        m.synchronize(h);
    }
    void discard(){manager.poll_events([](auto&){});}
    void expect_closed(NetPeer h) {
        EXPECT_EQ(manager.connection_state(h),ConnectionState::disconnected);
        EXPECT_EQ(m.find(h)->held_count(),0u);
        EXPECT_EQ(policy->active,0u);
    }
    void failure(Ledger::Fault f) {
        auto h=create();ASSERT_TRUE(manager.activate_channel_three(h));policy->fault=f;
        fragment(h,0,1);
        expect_closed(h);EXPECT_EQ(policy->window_releases,1u);
    }
};
TEST_F(ProtocolFixture, ThreeChannelPeerStopDoesNotAccessTheAbsentChannelThreeSlot) {
    Settings s;s.channels_count=3;NetManager active(s);
    ASSERT_TRUE(active.start(0,false));ASSERT_TRUE(active.connect("127.0.0.1",65534,"unused"));active.stop();
}
TEST_F(ProtocolFixture, ThreeChannelInboundConnectionRejectionDoesNotTouchAnUninitializedChannelThreeSlot) {
    Settings s;s.channels_count=3;NetManager a(s),b(s);
    ASSERT_TRUE(a.start(0,false));ASSERT_TRUE(b.start(0,false));
    ASSERT_TRUE(a.connect("127.0.0.1",b.local_port(),"rejected"));
    std::optional<DisconnectReason> reason;
    auto end=std::chrono::steady_clock::now()+std::chrono::seconds(5);
    while(!reason && std::chrono::steady_clock::now()<end) {
        b.poll_events([&](const Event& e){if(e.type==EventType::request) { ASSERT_TRUE(b.reject(e.peer)); }});
        a.poll_events([&](const Event& e){if(e.type==EventType::disconnected) reason=e.reason;});
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    EXPECT_EQ(reason,DisconnectReason::rejected);
}
TEST_F(ProtocolFixture, AcceptedPeerIsRegisteredBeforeConnectAcceptIsSent) {
    auto ep=endpoint(0);bool observed=false;
    m.test_transport=[&](const Address& addr,const port::NetPacket& p){
        if(p.property()==Property::connect_accept) {
            observed=true;EXPECT_TRUE(m.endpoints.contains(addr));EXPECT_EQ(m.live_count,1u);
            EXPECT_EQ(m.events.back().event.type,EventType::connected);
        }
        return static_cast<int>(p.size);
    };
    m.create_request(ep,{1,0,3,ep.serialize(),{}});auto h=m.request_endpoints.at(ep);
    ASSERT_FALSE(manager.mtu(h));ASSERT_FALSE(manager.connection_state(h));
    EXPECT_TRUE(manager.accept(h));EXPECT_TRUE(observed);EXPECT_TRUE(m.pending.empty());
}
TEST_F(ProtocolFixture, Activation_ReservesWBeforeFirstChannelThreeSend_AndPurgeReleasesOnce) {
    auto h=create();ASSERT_TRUE(manager.activate_channel_three(h));
    EXPECT_EQ(policy->windows,1u);EXPECT_TRUE(manager.send(h,Bytes{1},3,DeliveryMethod::reliable_ordered));
    manager.purge_channel_three(h);manager.purge_channel_three(h);EXPECT_EQ(policy->window_releases,1u);
}
TEST_F(ProtocolFixture, PurgedPeer_CanReserveANewWindowForANewAuthenticatedRegistration) {
    auto h=create();ASSERT_TRUE(manager.activate_channel_three(h));manager.purge_channel_three(h);
    ASSERT_TRUE(manager.activate_channel_three(h));EXPECT_EQ(policy->windows,2u);EXPECT_EQ(policy->window_releases,1u);
}
TEST_F(ProtocolFixture, PreauthChannelThreePacket_FailsBeforeChannelAllocationOrWReservation) {
    auto h=create();fragment(h,0,1,10,true);expect_closed(h);EXPECT_EQ(policy->windows,0u);EXPECT_EQ(policy->begins,0u);
}
TEST_F(ProtocolFixture, R_ThirtyFiveFragments_Total34816_Completes) {
    auto h=create();for(unsigned i=0;i<35;++i) fragment(h,i,35,i==34?948:992);
    EXPECT_EQ(policy->active,34816u);EXPECT_EQ(policy->retained,34816u);EXPECT_EQ(policy->released,0u);
    EXPECT_EQ(policy->completions,1u);discard();EXPECT_EQ(policy->released,1u);EXPECT_EQ(policy->active,0u);
}
TEST_F(ProtocolFixture, R_ThirtySixFragments_RejectsBeforeHeldArray) {
    auto h=create();fragment(h,0,36,1);expect_closed(h);EXPECT_EQ(policy->retained,0u);EXPECT_EQ(policy->released,0u);
}
TEST_F(ProtocolFixture, R_ThirtyFiveFragments_34817Bytes_Rejects) {
    auto h=create();for(unsigned i=0;i<35;++i) fragment(h,i,35,i==34?949:992);
    expect_closed(h);EXPECT_EQ(policy->released,1u);EXPECT_EQ(policy->completions,0u);
}
TEST_F(ProtocolFixture, R_DuplicateFragment_DoesNotIncreaseLedger) {
    auto h=create();fragment(h,0,2);auto retained=policy->retained;fragment(h,0,2);
    expect_closed(h);EXPECT_EQ(policy->retained,retained);EXPECT_EQ(policy->released,1u);
}
TEST_F(ProtocolFixture, PhysicalReorder_IsDeliveredToAddReliableInSequenceOrder) {
    auto h=create();ASSERT_TRUE(manager.activate_channel_three(h));policy->current=true;
    fragment(h,1,2,10,true,1);EXPECT_EQ(policy->retained,0u);fragment(h,0,2,10,true,0);
    EXPECT_EQ(policy->completions,1u);EXPECT_EQ(policy->released,0u);
    discard();EXPECT_EQ(policy->released,1u);EXPECT_EQ(policy->active,0u);EXPECT_TRUE(manager.is_connected(h));
}
TEST_F(ProtocolFixture, ExpectedSequenceStartingAtNonzeroFragment_FailsClosedAndReleasesWindow) {
    auto h=create();ASSERT_TRUE(manager.activate_channel_three(h));policy->current=true;
    fragment(h,1,2,10,true,0);expect_closed(h);EXPECT_EQ(policy->released,0u);EXPECT_EQ(policy->window_releases,1u);
}
TEST_F(ProtocolFixture, Expiry_TickReleasesPartialAssembly_AndSameIdStartsNewGeneration) {
    auto h=create();fragment(h,0,2);EXPECT_EQ(policy->retained,14u);
    policy->expired=true;m.update(0.1F);EXPECT_EQ(policy->released,1u);EXPECT_EQ(m.find(h)->held_count(),0u);
    fragment(h,0,2);EXPECT_EQ(policy->begins,2u);EXPECT_EQ(policy->retained,28u);EXPECT_TRUE(manager.is_connected(h));
}
TEST_F(ProtocolFixture, Invalidate_PurgeReleasesAssemblyAndWindow_AndOldPeerCannotAllocate) {
    auto h=create();ASSERT_TRUE(manager.activate_channel_three(h));fragment(h,0,2);manager.purge_channel_three(h);
    fragment(h,0,2,10,true);expect_closed(h);EXPECT_EQ(policy->begins,1u);EXPECT_EQ(policy->window_releases,1u);
}
TEST_F(ProtocolFixture, PolicyException_FailClosesWithoutLeakingReservation) {failure(Ledger::Fault::retain);EXPECT_EQ(policy->released,1u);}
TEST_F(ProtocolFixture, BeginPolicyException_FailClosesBeforeAssemblyAllocationAndReleasesW) {failure(Ledger::Fault::begin);EXPECT_EQ(policy->released,0u);}
TEST_F(ProtocolFixture, CompletedAllocationPolicyException_RecyclesAssemblyAndReleasesExactlyOnce) {failure(Ledger::Fault::allocate);EXPECT_EQ(policy->release_attempts,1u);}
TEST_F(ProtocolFixture, ReleasePolicyException_RecyclesHeldAssemblyAndContinuesWithWRelease) {
    auto h=create();ASSERT_TRUE(manager.activate_channel_three(h));fragment(h,0,2);policy->fault=Ledger::Fault::release;
    manager.purge_channel_three(h);expect_closed(h);EXPECT_EQ(policy->release_attempts,1u);EXPECT_EQ(policy->window_releases,1u);
}
TEST_F(ProtocolFixture, ChannelThreeListenerException_FailClosesAndRecyclesCompletion) {
    auto h=create();ASSERT_TRUE(manager.activate_channel_three(h));fragment(h,0,1);
    unsigned deliveries{},disconnects{};
    auto handler=[&](const Event& e){
        if(e.type==EventType::received) {++deliveries;throw 1;}
        if(e.type==EventType::disconnected) {++disconnects;throw 1;}
    };
    manager.poll_events(handler);manager.poll_events(handler);
    expect_closed(h);EXPECT_EQ(deliveries,1u);EXPECT_EQ(disconnects,1u);
    EXPECT_EQ(policy->release_attempts,1u);EXPECT_EQ(policy->window_releases,1u);
    auto replacement=create(1);ASSERT_TRUE(manager.activate_channel_three(replacement));
    fragment(replacement,0,1);manager.poll_events([&](const Event&){++deliveries;});
    EXPECT_EQ(deliveries,2u);EXPECT_EQ(policy->release_attempts,2u);EXPECT_EQ(policy->active,0u);
}
TEST_F(ProtocolFixture, ChannelThreeListenerException_DropsOnlySamePeerChannelThreeEventsInTheCurrentPollBatch) {
    auto a=create(),b=create(1);ASSERT_TRUE(manager.activate_channel_three(a));ASSERT_TRUE(manager.activate_channel_three(b));
    fragment(a,0,1);fragment(a,0,1);fragment(a,0,1,10,false,0,0);fragment(b,0,1);
    std::vector<std::pair<NetPeer,unsigned>> seen;
    manager.poll_events([&](const Event& e){seen.emplace_back(e.peer,e.channel);if(e.peer==a && e.channel==3) throw 1;});
    EXPECT_EQ(seen,(std::vector<std::pair<NetPeer,unsigned>>{{a,3},{a,0},{b,3}}));
    EXPECT_EQ(policy->release_attempts,3u);EXPECT_TRUE(manager.is_connected(b));expect_closed(a);
}
TEST_F(ProtocolFixture, CompletedReleaseFailure_AfterDeliveryFailClosesAndRecyclesReader) {
    auto h=create();ASSERT_TRUE(manager.activate_channel_three(h));fragment(h,0,1);
    policy->fault=Ledger::Fault::release;unsigned deliveries{},disconnects{};
    auto handler=[&](const Event& e){if(e.type==EventType::received) ++deliveries;else {++disconnects;throw 1;}};
    manager.poll_events(handler);manager.poll_events(handler);
    expect_closed(h);EXPECT_EQ(deliveries,1u);EXPECT_EQ(disconnects,1u);EXPECT_EQ(policy->release_attempts,1u);
    EXPECT_EQ(policy->window_releases,1u);
    policy->fault=Ledger::Fault::none;auto other=create(1);fragment(other,0,1);manager.poll_events(handler);
    EXPECT_EQ(deliveries,2u);EXPECT_EQ(policy->release_attempts,2u);EXPECT_EQ(policy->released,1u);
}
TEST_F(ProtocolFixture, AutoRecycleFalse_HoldsCompletedReservationUntilApplicationRecyclesExactlyOnce) {
    auto h=create();fragment(h,0,2);fragment(h,1,2);
    std::shared_ptr<const Event> saved;
    manager.poll_events_owned([&](auto e){saved=e;});
    EXPECT_EQ(policy->active,28u);EXPECT_EQ(policy->release_attempts,0u);
    auto second=saved;saved.reset();EXPECT_EQ(policy->active,28u);
    second.reset();EXPECT_EQ(policy->released,1u);EXPECT_EQ(policy->active,0u);
}
TEST_F(ProtocolFixture, PooledReceiveEvent_ResetsRecycleGuardForTheNextCompletedReservation) {
    auto h=create();
    const void* first=nullptr;
    for(unsigned generation=1;generation<=2;++generation) {
        fragment(h,0,1);discard();EXPECT_EQ(policy->released,generation);EXPECT_EQ(policy->active,0u);
        ASSERT_FALSE(m.idle_readers.empty());auto* reader=&m.idle_readers.back()->reader;
        if(first) EXPECT_EQ(first,reader);else first=reader;
    }
}
TEST_F(ProtocolFixture, PurgePendingChannelThree_RecyclesOnlyMatchingPeerAndPreservesOtherQueueOrder) {
    auto a=create(),b=create(1);
    fragment(a,0,1);fragment(b,0,1);fragment(a,0,1,10,false,0,1);
    manager.purge_channel_three(a);
    std::vector<std::pair<NetPeer,unsigned>> seen;
    manager.poll_events([&](const Event& e){seen.emplace_back(e.peer,e.channel);});
    EXPECT_EQ(seen,(std::vector<std::pair<NetPeer,unsigned>>{{b,3},{a,1}}));EXPECT_EQ(policy->released,2u);
}
TEST_F(ProtocolFixture, Stop_RecyclesQueuedCompletedChannelThreeReservation) {
    auto h=create();fragment(h,0,1);ASSERT_TRUE(manager.start(0,false));manager.stop();
    EXPECT_EQ(policy->release_attempts,1u);EXPECT_EQ(policy->active,0u);EXPECT_TRUE(m.events.empty());
}
TEST_F(ProtocolFixture, Stop_DoesNotRecycleCompletedReaderOwnedByTheApplication) {
    auto h=create();fragment(h,0,1);std::shared_ptr<const Event> held;
    manager.poll_events_owned([&](auto e){held=e;});
    ASSERT_TRUE(manager.start(0,false));manager.stop();EXPECT_EQ(policy->release_attempts,0u);
    held.reset();EXPECT_EQ(policy->release_attempts,1u);EXPECT_EQ(policy->active,0u);
}
TEST_F(ProtocolFixture, V1ChannelsZeroThroughTwo_LoopbackLargeFragmentedPayloadBypassesChannelThreePolicy) {
    Settings config;config.channels_count=3;config.channel_three_policy=policy;
    NetManager server(config),client(config);
    ASSERT_TRUE(server.start(0,false));ASSERT_TRUE(client.start(0,false));ASSERT_TRUE(client.connect("127.0.0.1",server.local_port(),"key"));
    Bytes body(50000);for(std::size_t i=0;i<body.size();++i) body[i]=static_cast<std::uint8_t>(i);
    std::array<unsigned,3> received{};
    auto deadline=std::chrono::steady_clock::now()+std::chrono::seconds(5);
    while(std::chrono::steady_clock::now()<deadline && received!=(std::array<unsigned,3>{1,1,1})) {
        server.poll_events([&](const Event& e){
            if(e.type==EventType::request) { ASSERT_TRUE(server.accept_if_key(e,"key")); }
            if(e.type==EventType::received) {
                ASSERT_LT(e.channel,3u);++received[e.channel];EXPECT_EQ(e.data,body);
            }
        });
        client.poll_events([&](const Event& e){if(e.type==EventType::connected) {
            for(unsigned i=0;i<3;++i) { ASSERT_TRUE(client.send(e.peer,body,i,DeliveryMethod::reliable_ordered)); } }});
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    EXPECT_EQ(received,(std::array<unsigned,3>{1,1,1}));EXPECT_EQ(policy->can_calls,0u);EXPECT_EQ(policy->begins,0u);
}
TEST_F(ProtocolFixture, PublicPolicyContract_ContainsActivationAndExactLifecycleHooks) {
    static_assert(std::is_same_v<decltype(&NetManager::activate_channel_three),bool(NetManager::*)(NetPeer)>);
    static_assert(!std::is_abstract_v<Ledger>);
    auto h=create();
    EXPECT_TRUE(manager.activate_channel_three(h));
    fragment(h,0,1);discard();manager.purge_channel_three(h);
    EXPECT_EQ(policy->windows,1u);EXPECT_EQ(policy->begins,1u);EXPECT_EQ(policy->release_attempts,1u);EXPECT_EQ(policy->window_releases,1u);
}
}
