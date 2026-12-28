#include "net_peer.hpp"
#include "reliable_channel.hpp"
#include "sequenced_channel.hpp"
#include <algorithm>
#include <stdexcept>
namespace seamless::lnl::port {
// NetPeer.cs:23
NetPeerData::NetPeerData(std::unique_ptr<LiteNetPeer> peer,unsigned id,const Settings& cfg,
                         NetPacketPool& pool,PeerListener listener,std::shared_ptr<FragmentStorage> storage,bool rejected)
    :peer_(std::move(peer)),id_(id),settings_(cfg),pool_(pool),listener_(std::move(listener)),
     channels_(rejected ? 0 : cfg.channels_count*constants::channel_types),
     storage_(storage ? std::move(storage) : std::make_shared<FragmentStorage>(cfg.max_incomplete_fragment_bytes)),
     general_(storage_.get()) {peer_->enable_statistics=cfg.enable_statistics;}
// NetPeer.cs:351
BaseChannel* NetPeerData::create_channel(unsigned id) {
    if(id>=channels_.size()) return nullptr;
    if(id==14) { std::lock_guard lock(window_mutex_); if(!window_) return nullptr; }
    std::lock_guard lock(channel_mutex_);
    auto& channel=channels_[id];
    auto method=static_cast<DeliveryMethod>(id%4);
    auto index=static_cast<std::uint8_t>(id);
    if(!channel) {
        if(method==DeliveryMethod::reliable_unordered || method==DeliveryMethod::reliable_ordered)
            channel=std::make_unique<ReliableChannel>(*this,method==DeliveryMethod::reliable_ordered,index);
        else channel=std::make_unique<SequencedChannel>(*this,method==DeliveryMethod::reliable_sequenced,index);
    }
    return channel.get();
}
// NetPeer.cs:348
void NetPeerData::add_channel(BaseChannel& chan) {
    std::lock_guard lock(schedule_mutex_);
    scheduled_.push_back(&chan);channels_pending_=true;
}
// NetPeer.cs:210
void NetPeerData::update_channels() {
    if(!channels_pending_) return;
    std::size_t count;
    {std::lock_guard lock(schedule_mutex_);count=scheduled_.size();}
    while(count--!=0) {
        BaseChannel* next;
        {std::lock_guard lock(schedule_mutex_);
         if(scheduled_.empty()) break;
         next=scheduled_.front();scheduled_.pop_front();channels_pending_=!scheduled_.empty();}
        if(next->send_and_check_queue()) add_channel(*next);
    }
}
// NetPeer.cs:307
bool NetPeerData::activate() {
    auto& policy=settings_.channel_three_policy;
    if(!policy) return false;
    std::lock_guard lock(window_mutex_);
    if(window_) return true;
    try {window_=policy->try_reserve_reorder_window(id_);} catch(...) {return false;}
    return bool(window_);
}
// NetPeer.cs:229
void NetPeerData::process_channeled(Packet p) {
    unsigned id=p->channel_id();
    if(id>=channels_.size()) {pool_.recycle(std::move(p));return;}
    if(id/4==3) {
        bool allowed=false;
        try {allowed=id%4==2 && settings_.channel_three_policy && settings_.channel_three_policy->can_receive(id_);}
        catch(...) {}
        bool active;
        {std::lock_guard lock(window_mutex_);active=bool(window_);}
        if(!allowed || !active) {
            fail_closed(std::move(p),allowed?ReleaseReason::rejected:ReleaseReason::peer_invalidated);
            return;
        }
    }
    // Backpressure: refuse data before the channel acknowledges it. ACKs always pass,
    // and the channel 3 policy checks above still fail closed while the backlog is full.
    if(p->property()!=Property::ack && listener_.admit && !listener_.admit()) {pool_.recycle(std::move(p));return;}
    BaseChannel* channel;
    {std::lock_guard lock(channel_mutex_);channel=channels_[id].get();}
    if(!channel && p->property()!=Property::ack) channel=create_channel(id);
    if(!channel || !channel->process_packet(p)) pool_.recycle(std::move(p));
}
// NetPeer.cs:193
std::size_t NetPeerData::queued(unsigned channel,bool ordered) {
    if(channel>=channels_.size()/constants::channel_types) return 0;
    BaseChannel* ch;
    {
        std::lock_guard lock(channel_mutex_);
        ch=channels_[channel*4+(ordered?2:0)].get();
    }
    return ch?ch->packets_in_queue():0;
}
// LiteNetPeer.cs:614
bool NetPeerData::send(View body,unsigned channel,DeliveryMethod method) {
    // State and MTU are atomic. Outgoing packets are published through the selected queue.
    if(peer_->state()!=ConnectionState::connected || channel>=settings_.channels_count ||
       static_cast<unsigned>(method)>4) return false;
    bool unreliable=method==DeliveryMethod::unreliable;
    auto* chan=unreliable?nullptr:create_channel(channel*4+static_cast<unsigned>(method));
    if(!unreliable && !chan) return false;
    auto prop=unreliable?Property::unreliable:Property::channeled;
    auto header=NetPacket::header_size(prop);
    auto limit=mtu();
    if(limit<header) return false;
    if(body.size()<=limit-header) {
        auto p=pool_.with_data(prop,body);
        if(chan) chan->add_to_queue(std::move(p)); else peer_->queue_unreliable(std::move(p));
        return true;
    }
    if((method!=DeliveryMethod::reliable_ordered && method!=DeliveryMethod::reliable_unordered) ||
       limit<=constants::fragmented_header || body.size()>settings_.max_fragment_bytes) return false;
    auto chunk=limit-constants::fragmented_header;
    auto count=1+(body.size()-1)/chunk;
    if(count>settings_.max_fragments || count>65535) return false;
    auto id=static_cast<std::uint16_t>(++fragment_id_);
    std::vector<Packet> fragments;
    fragments.reserve(count);
    for(std::size_t i=0;i<count;++i) {
        auto size=std::min(chunk,body.size());
        auto p=pool_.with_property(prop,size+constants::fragment_header);
        p->mark_fragmented();
        p->fragment_id(id);p->fragment_part(static_cast<std::uint16_t>(i));
        p->fragments_total(static_cast<std::uint16_t>(count));
        std::copy_n(body.begin(),size,p->raw_data.begin()+constants::fragmented_header);
        body=body.subspan(size);
        fragments.push_back(std::move(p));
    }
    chan->add_to_queue(fragments);
    return true;
}
// ReliableChannel.cs:296
std::int64_t NetPeerData::utc_ticks() const {
    using Ticks=std::chrono::duration<std::int64_t,std::ratio<1,10000000>>;
    return std::chrono::duration_cast<Ticks>(settings_.utc_now().time_since_epoch()).count()+621355968000000000LL;
}
// ReliableChannel.cs:271
void NetPeerData::add_packet_loss(unsigned n) {
    if(settings_.enable_statistics) {peer_->statistics.add_packet_loss(n);if(listener_.loss) listener_.loss(n);}
}
}
