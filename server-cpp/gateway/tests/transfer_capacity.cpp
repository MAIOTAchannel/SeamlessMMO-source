#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/transfer_runtime.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <format>
#include <gtest/gtest.h>
namespace seamless::gateway {
namespace {
struct TransferCapacity : testing::Test {
    struct Sink final : SendPort {
        bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override {return true;}
        void flush() override {}
    } sink;
    static Options settings() {
        Options o;
        o.max_placements=1; o.max_zones=2;
        return o;
    }
    Ports p{sink,settings()};
    std::deque<std::pair<PlacementRequest,std::function<void(PlacementResponse)>>> calls;
    std::string guid(int n) {return std::format("00000000-0000-0000-0000-{:012x}",n);}
    void SetUp() override {
        register_gameshared(p);
        p.start();
        p.transfer=std::make_shared<TransferRuntime>();
        p.transfer->skills=std::make_unique<TransferSkillCoordinator>(p,*gameshared::TransferSkillCatalogSnapshot::create({}),std::string(32,'k'),2);
        p.transfer->key=std::string(32,'k');
        p.peer_is_connected=[](PeerKey){return true;};
        p.reliable_queue=[](PeerKey,unsigned,bool){return std::optional<std::size_t>{0};};
        p.transfer->submit=[this](const PlacementRequest &req,std::stop_token,auto,auto done){calls.emplace_back(req,std::move(done));};
        p.current_active_admission=[this](const GatewaySession &s,const ZoneConnection &z) {
            auto &c=*s.remote_progress_consumer;
            return std::make_shared<const ActiveAdmissionSnapshot>(ActiveAdmissionSnapshot{
                s.session_id,c.user_id,c.auth_session_id,c.session_epoch,c.consumer_epoch,c.consumer_claim_id,
                c.gateway_instance_id,c.routing_owner_fencing_token,guid(80),z.zone_manager_id,z.zone_name,z.zone_generation,
                guid(81),"Initial","",z.peer});
        };
    }
    auto zone(int n) {
        auto z=std::make_shared<ZoneConnection>();
        z->zone_id=n; z->zone_manager_id=guid(n); z->zone_name="Zone"+std::to_string(n); z->zone_generation=1;
        z->host_generation=static_cast<std::int64_t>(p.state.generation); z->connection_attempt=1;
        z->registration_reference[0]=std::byte{1}; z->peer={SocketSide::zone,test_peer(n),1};
        p.state.zones.publish_registration({"local",static_cast<std::uint16_t>(n)},z);
        z->registration_is_current=true;
        return z;
    }
    auto session(int n,PeerKey peer) {
        auto s=std::make_shared<GatewaySession>();
        s->session_id="session"+std::to_string(n); s->user_id="user"+std::to_string(n);
        s->zone_peer=peer; s->ownership_fencing_token=1;
        s->remote_progress_consumer=std::make_shared<RemoteProgressConsumer>(
            RemoteProgressConsumer{s->user_id,guid(100+n),1,1,guid(200+n),"gateway",1});
        auto snapshot=std::make_shared<PlayerSnapshot>();
        snapshot->fields={{"Status",{{"Level",1}}}};
        s->remote_progress_snapshot=snapshot;
        p.state.sessions.register_id(s);
        return s;
    }
    bool begin(const std::shared_ptr<GatewaySession> &s,const ZoneConnection &z) {
        PendingJoin join;
        join.session_reference=s;
        return try_begin_remote_transfer(p,*s,join,z);
    }
};
TEST_F(TransferCapacity, DuplicateAndPerZoneCapacityUntilExactCancelCompletionDrains) {
    auto source=zone(1), target=zone(2), other=zone(3);
    auto first=session(1,source->peer), second=session(2,source->peer), third=session(3,source->peer);
    ASSERT_TRUE(begin(first,*target));
    EXPECT_TRUE(begin(first,*target));
    EXPECT_FALSE(begin(first,*other));
    EXPECT_FALSE(begin(second,*target));
    EXPECT_TRUE(begin(second,*other));
    EXPECT_FALSE(begin(third,*target));
    ASSERT_EQ(calls.size(),2u);
    auto prepare=std::move(calls.front()); calls.pop_front();
    prepare.second({"Busy",prepare.first.source.placement_id,{}});
    pump_transfers(p);
    auto t=p.transfer->sessions.get(first->session_id);
    ASSERT_TRUE(t);
    EXPECT_EQ(t->phase,HostTransferPhase::PrepareRetry);
    abort_transfer(p,t);
    pump_transfers(p);
    ASSERT_EQ(calls.size(),2u);
    auto cancel=std::move(calls.back()); calls.pop_back();
    ASSERT_EQ(cancel.first.operation,PlacementOperation::cancel);
    EXPECT_EQ(cancel.first.source.placement_id,prepare.first.source.placement_id);
    cancel.second({"Ok",cancel.first.source.placement_id,{}});
    EXPECT_FALSE(begin(third,*target));
    pump_transfers(p);
    EXPECT_FALSE(has_dedicated_remote_transfer_obligation(p,*first));
    EXPECT_TRUE(begin(third,*target));
}
}
}
