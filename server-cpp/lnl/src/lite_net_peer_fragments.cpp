#include "net_peer.hpp"
#include <algorithm>
namespace seamless::lnl::port {
// LiteNetPeer.cs:804
bool NetPeerData::release(Token token,ReleaseReason why) noexcept {
    if(!token) return true;
    try {settings_.channel_three_policy->release(std::move(token),why);return true;}
    catch(...) {return false;}
}
// LiteNetPeer.cs:823
bool NetPeerData::release_completed(NetPacket& p) noexcept {
    p.completion_peer.reset();
    return release(std::move(p.completion_reservation),ReleaseReason::completed);
}
// LiteNetPeer.cs:828
bool NetPeerData::recycle_assembly(unsigned id,ReleaseReason why) {
    auto node=assemblies_.extract(id);
    if(node.empty()) return true;
    auto& assembly=node.mapped();
    for(auto& p:assembly.fragments) if(p) pool_.recycle(std::move(p));
    return release(std::move(assembly.reservation),why);
}
// LiteNetPeer.cs:838
void NetPeerData::purge_assemblies(ReleaseReason why) {
    bool fault=false;
    for(auto it=assemblies_.begin();it!=assemblies_.end();) {
        auto current=it++;
        if(current->second.channel/4==3 && !recycle_assembly(current->first,why)) fault=true;
    }
    if(fault && peer_->state()==ConnectionState::connected) force_disconnect(DisconnectReason::invalid_protocol);
}
// NetPeer.cs:274
void NetPeerData::purge_fragments(ReleaseReason why) {
    BaseChannel* channel=nullptr;
    {std::lock_guard lock(channel_mutex_);if(channels_.size()>14) channel=channels_[14].get();}
    if(channel) channel->clear_incoming_packets();
    purge_assemblies(why);
    Token window;
    {std::lock_guard lock(window_mutex_);window=std::move(window_);}
    if(window) {
        try {settings_.channel_three_policy->release_reorder_window(std::move(window),why);}
        catch(...) {if(peer_->state()==ConnectionState::connected) force_disconnect(DisconnectReason::invalid_protocol);}
    }
}
// LiteNetPeer.cs:865
void NetPeerData::fail_closed(Packet p,ReleaseReason why) {
    if(p) pool_.recycle(std::move(p));
    purge_fragments(why);
    force_disconnect(DisconnectReason::invalid_protocol);
}
// LiteNetPeer.cs:876
void NetPeerData::sweep_fragments() {
    auto& policy=settings_.channel_three_policy;
    if(!policy) return;
    std::vector<unsigned> expired;
    try {
        for(auto& [id,entry]:assemblies_)
            if(entry.reservation && policy->is_expired(*entry.reservation)) expired.push_back(id);
    } catch(...) {fail_closed({},ReleaseReason::policy_fault);return;}
    for(auto id:expired) {
        if(!recycle_assembly(id,ReleaseReason::expired)) {
            force_disconnect(DisconnectReason::invalid_protocol);
            return;
        }
    }
}
// LiteNetPeer.cs:911
void NetPeerData::add_reliable_packet(DeliveryMethod method,Packet p) {
    unsigned channel=p->channel_id();
    if(!p->is_fragmented()) {
        listener_.receive(std::move(p),method,channel/4,constants::channeled_header);
        return;
    }
    bool bounded=channel/4==3;
    auto& policy=settings_.channel_three_policy;
    unsigned id=p->fragment_id(),part=p->fragment_part(),total=p->fragments_total();
    auto reject=[&](ReleaseReason why) {
        if(bounded) fail_closed(std::move(p),why);else if(p) pool_.recycle(std::move(p));
    };
    if(total==0 || (!bounded && total>settings_.max_fragments)) {pool_.recycle(std::move(p));return;}
    if(part>=total || p->size<constants::fragmented_header || p->size>p->raw_data.size()) {
        reject(ReleaseReason::rejected);return;
    }
    sweep_fragments();
    if(peer_->state()==ConnectionState::disconnected) {pool_.recycle(std::move(p));return;}
    if(!bounded && !assemblies_.contains(id)) {
        add_general_fragment(method,std::move(p),channel,id,part,total);return;
    }
    if(bounded && general_.contains(id)) {reject(ReleaseReason::metadata_mismatch);return;}
    auto payload=View(p->raw_data).first(p->size).subspan(constants::fragmented_header);
    auto it=assemblies_.find(id);
    if(it==assemblies_.end()) {
        Token reservation;
        if(bounded) {
            if(!policy || part!=0) {reject(ReleaseReason::rejected);return;}
            try {reservation=policy->try_begin(id_,id,total,payload);}
            catch(...) {reject(ReleaseReason::policy_fault);return;}
            if(!reservation) {reject(ReleaseReason::rejected);return;}
        }
        auto limit=constants::max_fragments_in_window*settings_.channels_count*constants::fragmented_channels;
        if(held_count()>=limit || total>settings_.max_fragments) {
            release(std::move(reservation),ReleaseReason::rejected);
            reject(ReleaseReason::rejected);return;
        }
        try {
            IncomingFragments entry{std::vector<Packet>(total),channel,0,0,{}};
            it=assemblies_.emplace(id,std::move(entry)).first;
        } catch(const std::bad_alloc&) {
            release(std::move(reservation),ReleaseReason::rejected);throw;
        }
        it->second.reservation=std::move(reservation);
    } else if(it->second.channel!=channel || it->second.fragments.size()!=total) {
        if(it->second.channel/4==3) bounded=true;
        reject(ReleaseReason::metadata_mismatch);return;
    }
    auto& entry=it->second;
    if(entry.fragments[part]) {reject(ReleaseReason::rejected);return;}
    if(payload.size()>settings_.max_fragment_bytes-entry.size) {
        if(!bounded) recycle_assembly(id,ReleaseReason::rejected);
        reject(ReleaseReason::rejected);return;
    }
    if(bounded) {
        try {if(!policy->try_retain(*entry.reservation,part,payload.size())) {reject(ReleaseReason::rejected);return;}}
        catch(...) {reject(ReleaseReason::policy_fault);return;}
    }
    entry.size+=payload.size();entry.fragments[part]=std::move(p);
    if(++entry.received!=total) return;
    if(bounded) {
        try {if(!policy->try_allocate_completed(*entry.reservation,entry.size)) {reject(ReleaseReason::rejected);return;}}
        catch(...) {reject(ReleaseReason::policy_fault);return;}
    }
    auto assembled=listener_.completed_allocator ? listener_.completed_allocator(entry.size) : pool_.get(entry.size);
    auto out=assembled->raw_data.begin();
    for(auto& fragment:entry.fragments) {
        auto chunk=View(fragment->raw_data).first(fragment->size).subspan(constants::fragmented_header);
        out=std::copy(chunk.begin(),chunk.end(),out);
        pool_.recycle(std::move(fragment));
    }
    if(entry.reservation) {
        assembled->completion_peer=shared_from_this();
        assembled->completion_reservation=std::move(entry.reservation);
    }
    assemblies_.erase(it);
    listener_.receive(std::move(assembled),method,channel/4,0);
}
// LiteNetPeer.cs:911–1038. Keep an ordered sparse index for general channels.
// The declaring packet does not allocate a table for unreceived parts.
void NetPeerData::add_general_fragment(DeliveryMethod method,Packet packet,unsigned channel,unsigned id,
                                       unsigned part,unsigned total) {
    const auto payload=View(packet->raw_data).first(packet->size).subspan(constants::fragmented_header);
    auto it=general_.find(id);
    const auto limit=constants::max_fragments_in_window*settings_.channels_count*constants::fragmented_channels;
    if(it==general_.end() && held_count()>=limit) {pool_.recycle(std::move(packet));return;}
    try {
        if(it==general_.end()) {
            GeneralAssembly empty{channel,total,0,std::pmr::map<unsigned,std::pmr::vector<std::uint8_t>>{storage_.get()}};
            it=general_.emplace(id,std::move(empty)).first;
        }
        auto& assembly=it->second;
        if(assembly.total!=total || assembly.channel!=channel || assembly.parts.contains(part)) {
            pool_.recycle(std::move(packet));return;
        }
        if(payload.size()>settings_.max_fragment_bytes-assembly.bytes) {
            general_.erase(it);pool_.recycle(std::move(packet));return;
        }
        std::pmr::vector<std::uint8_t> bytes(payload.begin(),payload.end(),storage_.get());
        assembly.parts.try_emplace(part,std::move(bytes));
        assembly.bytes+=payload.size();
    } catch(const FragmentStorage::LimitReached&) {
        general_.erase(id);pool_.recycle(std::move(packet));
        force_disconnect(DisconnectReason::resource_limit);return;
    } catch(const std::bad_alloc&) {
        if(it!=general_.end() && it->second.parts.empty()) general_.erase(it);
        throw;
    }
    pool_.recycle(std::move(packet));
    auto& assembly=it->second;
    if(assembly.parts.size()!=total) return;
    auto complete=listener_.completed_allocator ? listener_.completed_allocator(assembly.bytes) : pool_.get(assembly.bytes);
    auto out=complete->raw_data.begin();
    for(const auto& item:assembly.parts) out=std::copy(item.second.begin(),item.second.end(),out);
    general_.erase(it);
    listener_.receive(std::move(complete),method,channel/4,0);
}
}
