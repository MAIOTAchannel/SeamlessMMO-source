#pragma once
#include "lite_net_peer.hpp"
#include "base_channel.hpp"
#include "fragment_storage.hpp"
#include <map>
namespace seamless::lnl::port {
// Manager dispatch is bound to this specific peer at registration time.
struct PeerListener {
    std::function<void(Packet,DeliveryMethod,unsigned,std::size_t)> receive;
    // False while the manager's receive backlog is full. Not part of the C# source.
    std::function<bool()> admit;
    std::function<void(DisconnectReason)> disconnect;
    std::function<void(int)> latency;
    std::function<void(unsigned)> loss;
    std::function<void()> resend;
    std::function<Packet(std::size_t)> completed_allocator;
};
class NetPeerData final : public PeerRuntime, public ChannelPeer,
                          public std::enable_shared_from_this<NetPeerData> {
public:
    NetPeerData(std::unique_ptr<LiteNetPeer> peer,unsigned id,const Settings& settings,
                NetPacketPool& pool,PeerListener listener,std::shared_ptr<FragmentStorage> storage = {},bool rejected=false);
    LiteNetPeer& core() {return *peer_;}
    bool send(View,unsigned,DeliveryMethod);
    bool activate();
    std::size_t queued(unsigned channel,bool ordered);
    bool release_completed(NetPacket&) noexcept;
    std::size_t held_count() const {return assemblies_.size()+general_.size();}
    std::optional<ChannelState> channel_state(unsigned id) {std::lock_guard lock(channel_mutex_);if(id>=channels_.size() || !channels_[id]) return {};return channels_[id]->channel_state();}
    const Settings& settings() const override {return settings_;}
    NetPacketPool& packet_pool() override {return pool_;}
    void sweep_fragments() override;
    void purge_fragments(ReleaseReason) override;
    void force_disconnect(DisconnectReason reason) override {listener_.disconnect(reason);}
    void update_channels() override;
    void process_channeled(Packet) override;
    void receive_unreliable(Packet p) override {
        if(listener_.admit && !listener_.admit()) {pool_.recycle(std::move(p));return;}
        listener_.receive(std::move(p),DeliveryMethod::unreliable,0,1);
    }
    void latency_updated(int ms) override {if(listener_.latency) listener_.latency(ms);}
    NetPacketPool& pool() override {return pool_;}
    // MTU is atomic in LiteNetPeer and channel send paths may already hold queue_lock.
    std::size_t mtu() const override {return peer_->mtu();}
    std::int64_t utc_ticks() const override;
    double resend_delay() const override {return peer_->resend_delay_ms();}
    void send_user_data(NetPacket& p) override {peer_->send_user_data(p);}
    void add_reliable_packet(DeliveryMethod,Packet) override;
    void add_channel(BaseChannel&) override;
    void add_packet_loss(unsigned) override;
    void count_resend() override {if(settings_.enable_statistics && listener_.resend) listener_.resend();}
    void recycle_and_deliver(Packet p) override {pool_.recycle(std::move(p));}
private:
    struct IncomingFragments {
        std::vector<Packet> fragments;
        unsigned channel{};
        std::size_t size{},received{};
        Token reservation;
    };
    BaseChannel* create_channel(unsigned id);
    bool release(Token,ReleaseReason) noexcept;
    bool recycle_assembly(unsigned,ReleaseReason);
    void fail_closed(Packet,ReleaseReason);
    void purge_assemblies(ReleaseReason);
    std::unique_ptr<LiteNetPeer> peer_;
    unsigned id_;
    Settings settings_;
    NetPacketPool& pool_;
    PeerListener listener_;
    std::vector<std::unique_ptr<BaseChannel>> channels_;
    std::deque<BaseChannel*> scheduled_;
    std::atomic<bool> channels_pending_{};
    std::atomic<unsigned> fragment_id_{};
    std::mutex channel_mutex_,schedule_mutex_,window_mutex_;
    Token window_;
    std::map<unsigned,IncomingFragments> assemblies_;
    struct GeneralAssembly {
        unsigned channel, total;
        std::size_t bytes{};
        std::pmr::map<unsigned,std::pmr::vector<std::uint8_t>> parts;
    };
    void add_general_fragment(DeliveryMethod,Packet,unsigned,unsigned,unsigned,unsigned);
    std::shared_ptr<FragmentStorage> storage_;
    std::pmr::map<unsigned,GeneralAssembly> general_;
    // The manager serializes fragment admission, sweeps, purge and reader recycle.
};
}
