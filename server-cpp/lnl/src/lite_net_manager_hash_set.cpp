#include "lite_net_manager.hpp"
#include <cstring>
namespace seamless::lnl::port {
Bytes SocketAddress::serialize() const {
    const auto* b=reinterpret_cast<const std::uint8_t*>(&addr);
    return {b,b+length};
}
std::pair<std::string,std::uint16_t> SocketAddress::endpoint() const {
    char host[NI_MAXHOST]{};
    if(getnameinfo(reinterpret_cast<const sockaddr*>(&addr),length,host,sizeof(host),nullptr,0,NI_NUMERICHOST)!=0)
        return {};
    auto port=addr.ss_family==AF_INET?reinterpret_cast<const sockaddr_in*>(&addr)->sin_port:
                                      reinterpret_cast<const sockaddr_in6*>(&addr)->sin6_port;
    return {host,ntohs(port)};
}
bool SocketAddress::operator==(const SocketAddress& other) const {
    return length==other.length && std::memcmp(&addr,&other.addr,length)==0;
}
std::size_t SocketHash::operator()(const SocketAddress& ep) const {
    return std::hash<std::string_view>{}({reinterpret_cast<const char*>(&ep.addr),ep.length});
}
}
namespace seamless::lnl {
std::uint32_t NetPeer::id() const {
    if(!record_) throw std::logic_error("Invalid peer has no Id");
    return record_->id;
}
std::uint32_t NetPeer::policy_key() const noexcept {
    return record_ ? record_->policy_key.load() : 0;
}
// LiteNetManager.cs:689-690. Access is serialized by the manager lock.
bool NetManager::Impl::assign_identity(NetPeer h) {
    if(freed_ids.empty() && next_id>INT32_MAX) return false;
    // Integer-only consumers can retain a registration after the handle dies.
    // Permanently retire used keys. Storage stays constant on wrap/exhaustion.
    static std::atomic<std::uint64_t> process_keys{1};
    auto& next_key=test_policy_keys ? *test_policy_keys : process_keys;
    auto key=next_key.load();
    do {
        if(key>UINT32_MAX) return false;
    } while(!next_key.compare_exchange_weak(key,key+1));
    auto& record=*port::PeerAccess::record(h);
    if(freed_ids.empty()) record.id=next_id++;
    else {
        record.id=freed_ids.front();
        freed_ids.pop_front();
    }
    record.policy_key=static_cast<std::uint32_t>(key);
    return true;
}
// LiteNetManager.cs:665-675,1431. Requests have no NetPeer.Id until solved.
std::optional<NetPeer> NetManager::Impl::allocate(const Address& addr,bool pending_request) {
    auto slot=records.reserve(1);
    if(!slot || generation==UINT64_MAX) return {};
    auto rec=std::shared_ptr<port::PublicPeerRecord>(new port::PublicPeerRecord{
        std::move(*slot),UINT32_MAX,0,++generation,weak_from_this(),{},{},{},addr});
    auto h=port::PeerAccess::wrap(std::move(rec));
    if(!pending_request && !assign_identity(h)) return {};
    return h;
}
// LiteNetManager.HashSet.cs:112-125, with C++ handle identity
std::shared_ptr<NetManager::Impl::TransportPeer> NetManager::Impl::find(NetPeer h) const {
    auto it=peers.find(h);return it==peers.end()?nullptr:it->second.peer;
}
std::shared_ptr<NetManager::Impl::TransportPeer> NetManager::Impl::find_transport(const NetPeer& h) const {
    const auto& record=port::PeerAccess::record(h);
    const auto owner=weak_from_this();
    if(!record || record->manager.owner_before(owner) || owner.owner_before(record->manager)) return {};
    return record->transport.load(std::memory_order_acquire).lock();
}
void NetManager::Impl::synchronize(NetPeer h) {
    auto p=find(h);if(!p) return;
    auto& record=*port::PeerAccess::record(h);
    const auto& core=p->core();
    record.state.store(core.state(),std::memory_order_relaxed);
    record.mtu=static_cast<int>(core.mtu());record.rtt=core.average_rtt();
}
// LiteNetManager.HashSet.cs:129
std::shared_ptr<NetManager::Impl::TransportPeer> NetManager::Impl::add_peer(NetPeer h,std::unique_ptr<port::LiteNetPeer> native_peer,bool rejected) {
    port::PeerListener listener;
    listener.completed_allocator=test_completed_allocator;
    listener.disconnect=[this,h](auto reason) {disconnect_peer(h,reason,true);};
    listener.loss=[this](unsigned n){std::lock_guard stats_lock(stats_mutex);stats.packet_loss+=n;};
    listener.resend=[this] {std::lock_guard stats_lock(stats_mutex);++stats.resent;};
    listener.admit=[this] {
        std::lock_guard events_lock(events_mutex);
        // Stay one reorder window of full datagrams below the byte limit that enqueue enforces.
        const auto byte_limit=std::max<std::size_t>(16u*1024*1024,settings.max_fragment_bytes);
        const auto reserve=std::size_t{port::constants::window}*port::constants::max_packet;
        if(receive_events<settings.max_receive_events && event_bytes+reserve<=byte_limit) return true;
        std::lock_guard stats_lock(stats_mutex);++stats.backpressure_drops;return false;
    };
    listener.receive=[this,h](Packet p,DeliveryMethod method,unsigned channel,std::size_t offset) {
        enqueue({EventType::received,h,{},channel,method},std::move(p),offset);
    };
    auto peer=std::make_shared<TransportPeer>(std::move(native_peer),h.policy_key(),settings,pool,std::move(listener),fragment_storage,rejected);
    endpoints.emplace(port::PeerAccess::record(h)->address,h);by_id.emplace(h.id(),h);
    // LiteNetManager.HashSet.cs:130-154. New peers are visited first.
    auto link=std::make_shared<PeerLink>(PeerLink{h,head,{}});
    if(head) head->previous=link;
    head=link;
    std::uint64_t outbound_serial{};
    if(peer->core().state()==ConnectionState::outgoing) {
        std::lock_guard events_lock(events_mutex);
        outbound_serial=++serial;
    }
    peers.emplace(h,Live{h,peer,false,false,false,std::move(link),outbound_serial});
    auto& record=*port::PeerAccess::record(h);
    synchronize(h);
    record.transport.store(std::weak_ptr<TransportPeer>{peer},std::memory_order_release);
    return peer;
}
// LiteNetManager.HashSet.cs:156
void NetManager::Impl::remove_peer(NetPeer h) {
    auto p=find(h);if(!p) return;
    auto& rec=*port::PeerAccess::record(h);
    rec.transport.store({},std::memory_order_release);
    if(p->core().state()==ConnectionState::shutdown_requested || p->core().state()==ConnectionState::disconnected)
        p->purge_fragments(ReleaseReason::peer_disconnected);
    synchronize(h);
    auto ep=endpoints.find(rec.address);
    if(ep!=endpoints.end() && ep->second==h) endpoints.erase(ep);
    if(peers.at(h).counted) --live_count;
    if(peers.at(h).slot) --admitted;
    auto link=peers.at(h).link;
    auto previous=link->previous.lock();
    if(previous) previous->next=link->next;
    else head=link->next;
    if(link->next) link->next->previous=previous;
    link->previous.reset();
    by_id.erase(h.id());freed_ids.push_back(h.id());
    peers.erase(h);
}
}
