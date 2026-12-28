#include "lite_net_manager.hpp"
#include <algorithm>
#include <cstring>
namespace seamless::lnl {
std::size_t Settings::minimum_incomplete_fragment_budget() const noexcept {
    const auto count=std::min<std::size_t>(max_fragments,65535);
    return std::min(max_fragment_bytes,count*(port::constants::max_packet-port::constants::fragmented_header)) + count*128 + 256;
}
// NetManager.cs:152
NetManager::NetManager(Settings cfg):impl_(std::make_shared<Impl>(std::move(cfg))) {}
// LiteNetManager.cs:1487 (RAII cleanup)
NetManager::~NetManager(){stop();}
// LiteNetManager.cs:1226
bool NetManager::start(std::uint16_t port,bool ipv6) {return impl_->start(port,ipv6);}
// LiteNetManager.cs:1487
void NetManager::stop() {impl_->stop();}
// LiteNetManager.cs:223
std::uint16_t NetManager::local_port() const {std::lock_guard lock(impl_->lock);return impl_->port_number;}
// NetManager.cs:499
std::optional<NetPeer> NetManager::connect(const std::string& host,std::uint16_t port,const std::string& key) {
    if(key.size()>65534) return {};
    auto n=key.empty()?0:key.size()+1;
    Bytes data{static_cast<std::uint8_t>(n),static_cast<std::uint8_t>(n>>8)};
    data.insert(data.end(),key.begin(),key.end());return connect(host,port,data);
}
// LiteNetManager.cs:1444
std::optional<NetPeer> NetManager::connect(const std::string& host,std::uint16_t port,View data) {
    auto& m=*impl_;
    std::lock_guard guard(m.lock);
    if(!m.running) return {};
    addrinfo hints{};hints.ai_family=m.family;hints.ai_socktype=SOCK_DGRAM;
    if(m.family==AF_INET6) hints.ai_flags=AI_V4MAPPED;
    addrinfo* info=nullptr;
    if(getaddrinfo(host.c_str(),std::to_string(port).c_str(),&hints,&info)!=0) return {};
    Impl::Address address;
    if(info->ai_addrlen>sizeof(address.addr)) {freeaddrinfo(info);return {};}
    address.length=info->ai_addrlen;std::memcpy(&address.addr,info->ai_addr,address.length);freeaddrinfo(info);
    if(data.size()>65507-18-address.length || m.request_endpoints.contains(address)) return {};
    unsigned number=0;
    if(auto i=m.endpoints.find(address);i!=m.endpoints.end()) {
        auto h=i->second;auto p=m.find(h);
        auto state=p->core().state();
        if(state==ConnectionState::outgoing || state==ConnectionState::connected) return h;
        number=(p->core().number()+1)%4;m.remove_peer(h);
    }
    if(m.admitted>=m.settings.max_peers) return {};
    auto h=m.allocate(address);if(!h) return {};
    using Ticks=std::chrono::duration<std::int64_t,std::ratio<1,10000000>>;
    auto now=std::chrono::duration_cast<Ticks>(m.settings.utc_now().time_since_epoch()).count()+621355968000000000LL;
    auto core=std::make_unique<port::LiteNetPeer>(address.serialize(),static_cast<int>(h->id()),m.settings.mtu_discovery,
        m.settings.mtu_override,[&m,handle=*h](const auto& p){return m.send_raw(port::PeerAccess::record(handle)->address,p);},
        number,data,now);
    m.add_peer(*h,std::move(core));m.peers.at(*h).slot=true;++m.admitted;return h;
}
// ConnectionRequest.cs:90
bool NetManager::accept(NetPeer h) { return accept_peer(h).has_value(); }
std::optional<NetPeer> NetManager::accept_peer(NetPeer h) {
    std::lock_guard guard(impl_->lock);
    auto it=impl_->pending.find(h);
    if(it==impl_->pending.end()) return {};
    const auto ep=port::PeerAccess::record(h)->address;
    if(!impl_->endpoints.contains(ep) && impl_->admitted>=impl_->settings.max_peers) return {};
    auto request=it->second.request;
    if(!request->accept()) return {};
    return impl_->endpoints.at(ep);
}
// ConnectionRequest.cs:65
bool NetManager::accept_if_key(const Event& e,const std::string& key) { return accept_peer_if_key(e,key).has_value(); }
std::optional<NetPeer> NetManager::accept_peer_if_key(const Event& e,const std::string& key) {
    std::lock_guard guard(impl_->lock);
    auto it=impl_->pending.find(e.peer);
    if(e.type!=EventType::request || it==impl_->pending.end()) return {};
    const auto ep=port::PeerAccess::record(e.peer)->address;
    auto request=it->second.request;
    if(!impl_->endpoints.contains(ep) && impl_->admitted>=impl_->settings.max_peers) {request->reject({},false);return {};}
    if(!request->accept_if_key(key)) return {};
    return impl_->endpoints.at(ep);
}
// ConnectionRequest.cs:122
bool NetManager::reject(NetPeer h,View data) {
    std::lock_guard guard(impl_->lock);auto it=impl_->pending.find(h);
    if(it==impl_->pending.end() || data.size()>65507-9) return false;
    auto request=it->second.request;return request->reject(data,false);
}
// LiteNetManager.cs:1652
bool NetManager::disconnect(NetPeer h,View data) {
    std::lock_guard guard(impl_->lock);
    return data.size()<=65507-9 && impl_->disconnect_peer(h,DisconnectReason::local,false,data);
}
// NetManager.cs:114
bool NetManager::activate_channel_three(NetPeer h) {
    std::lock_guard guard(impl_->lock);auto peer=impl_->find(h);
    return peer && peer->activate();
}
// NetManager.cs:99
void NetManager::purge_channel_three(NetPeer h) {
    std::lock_guard guard(impl_->lock);impl_->purge(h,ReleaseReason::peer_invalidated);
}
// NetPeer.cs:170
bool NetManager::send(NetPeer h,View bytes,unsigned channel,DeliveryMethod method) {
    auto peer=impl_->find_transport(h);
    return peer && peer->send(bytes,channel,method);
}
// NetPeer.cs:195
std::size_t NetManager::packets_count_in_reliable_queue(NetPeer h,unsigned channel,bool ordered) const {
    auto peer=impl_->find_transport(h);
    return peer?peer->queued(channel,ordered):0;
}
// LiteNetManager.cs:1324
void NetManager::poll_events(const std::function<void(const Event&)>& listener) {impl_->poll(&listener,nullptr);}
// LiteNetManager.cs:1324 (C++ owned adapter)
void NetManager::poll_events_owned(const std::function<void(std::shared_ptr<const Event>)>& listener) {impl_->poll(nullptr,&listener);}
// LiteNetManager.cs:1315
void NetManager::trigger_update() {
    {
        std::lock_guard wake_lock(impl_->wake_mutex);
        impl_->triggered=true;
    }
    impl_->wake.notify_one();
}
// LiteNetManager.cs:113
bool NetManager::set_update_time(std::chrono::milliseconds interval) {
    if(interval.count()<=0) return false;
    {
        std::lock_guard state_lock(impl_->lock);
        std::lock_guard wake_lock(impl_->wake_mutex);
        impl_->settings.update_time=interval;
        impl_->triggered=true;
    }
    impl_->wake.notify_one();
    return true;
}
// LiteNetPeer.cs:164
std::optional<ConnectionState> NetManager::connection_state(NetPeer h) const {
    const auto& rec=port::PeerAccess::record(h);
    if(!rec || rec->manager.lock()!=impl_) return {};
    const auto state=rec->state.load(std::memory_order_relaxed);
    if(state==ConnectionState{}) return {};
    return state;
}
// LiteNetPeer.cs:164
bool NetManager::is_connected(NetPeer h) const {return connection_state(h)==ConnectionState::connected;}
// LiteNetPeer.cs:194
std::optional<int> NetManager::mtu(NetPeer h) const {
    std::lock_guard guard(impl_->lock);auto& rec=port::PeerAccess::record(h);
    if(!rec || rec->manager.lock()!=impl_) return {};
    return rec->mtu;
}
// LiteNetPeer.cs:189
std::optional<int> NetManager::rtt(NetPeer h) const {
    std::lock_guard guard(impl_->lock);auto& rec=port::PeerAccess::record(h);
    if(!rec || rec->manager.lock()!=impl_) return {};
    return rec->rtt;
}
// LiteNetPeer.cs:53 (IPEndPoint base)
std::optional<std::pair<std::string,std::uint16_t>> NetManager::remote_endpoint(NetPeer h) const {
    std::lock_guard guard(impl_->lock);auto& rec=port::PeerAccess::record(h);
    if(!rec || rec->manager.lock()!=impl_) return {};
    return rec->address.endpoint();
}
// LiteNetManager.cs:196
Statistics NetManager::statistics() const {std::lock_guard lock(impl_->stats_mutex);return impl_->stats;}
}
