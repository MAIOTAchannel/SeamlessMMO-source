#include "lite_net_manager.hpp"
#include <algorithm>
#include <cerrno>
#include <poll.h>
#include <unistd.h>
namespace seamless::lnl {
// LiteNetManager.Socket.cs:338,400
bool NetManager::Impl::start(std::uint16_t port,bool ipv6) {
    std::lock_guard transition(lifecycle);
    std::lock_guard guard(lock);
    if(running || settings.channels_count==0 || settings.channels_count>4 ||
       (settings.mtu_override && (settings.mtu_override<64 || settings.mtu_override>65507)) ||
       (settings.max_incomplete_fragment_bytes && settings.max_incomplete_fragment_bytes<settings.minimum_incomplete_fragment_budget()) ||
       settings.update_time.count()<=0) return false;
    family=ipv6?AF_INET6:AF_INET;
    fd=::socket(family,SOCK_DGRAM|SOCK_CLOEXEC,0);
    if(fd<0) return false;
    sockaddr_in a4{};a4.sin_family=AF_INET;a4.sin_port=htons(port);
    sockaddr_in6 a6{};a6.sin6_family=AF_INET6;a6.sin6_port=htons(port);
    int n=port::constants::socket_buffer,off=0;
    auto* address=ipv6?reinterpret_cast<sockaddr*>(&a6):reinterpret_cast<sockaddr*>(&a4);
    auto length=static_cast<socklen_t>(ipv6?sizeof(a6):sizeof(a4));
    if(setsockopt(fd,SOL_SOCKET,SO_RCVBUF,&n,sizeof(n))<0 || setsockopt(fd,SOL_SOCKET,SO_SNDBUF,&n,sizeof(n))<0 ||
       (ipv6 && setsockopt(fd,IPPROTO_IPV6,IPV6_V6ONLY,&off,sizeof(off))<0) || bind(fd,address,length)<0 ||
       getsockname(fd,address,&length)<0) {::close(fd);fd=-1;return false;}
    port_number=ntohs(ipv6?a6.sin6_port:a4.sin_port);
    running=true;
    receiver=std::thread([this]{run_receive();});logic=std::thread([this]{run_logic();});
    return true;
}
// LiteNetManager.Socket.cs:514-517
int NetManager::Impl::send_raw(const Address& ep,const port::NetPacket& p) {
    if(test_transport) return test_transport(ep,p);
    auto n=sendto(fd,p.raw_data.data(),p.size,MSG_DONTWAIT,reinterpret_cast<const sockaddr*>(&ep.addr),ep.length);
    if(settings.enable_statistics && n>0) {
        std::lock_guard stats_lock(stats_mutex);
        ++stats.sent;stats.bytes_sent+=static_cast<unsigned>(n);
    }
    return static_cast<int>(n);
}
// LiteNetManager.Socket.cs:246-257,268-278. Receive directly into a pooled packet.
// Keep dispatch in socket order. When the socket already has a backlog, reuse
// the manager lock for a bounded number of nonblocking receives.
void NetManager::Impl::run_receive() {
    pollfd socket{fd,POLLIN,0};
    Packet packet;
    std::unique_lock state_lock(lock,std::defer_lock);
    unsigned dispatched=0;
    while(running) {
        if(!packet) {
            try {packet=pool.get(port::constants::max_packet);}
            catch(const std::bad_alloc&) {
                if(state_lock.owns_lock()) state_lock.unlock();
                dispatched=0;
                std::this_thread::sleep_for(std::chrono::milliseconds(1));
                continue;
            }
        }
        Address ep;
        ep.length=sizeof(ep.addr);
        auto n=recvfrom(fd,packet->raw_data.data(),port::constants::max_packet,
                        MSG_DONTWAIT|MSG_TRUNC,reinterpret_cast<sockaddr*>(&ep.addr),&ep.length);
        if(n<0) {
            if(errno==EINTR) continue;
            if(state_lock.owns_lock()) state_lock.unlock();
            dispatched=0;
            if(errno!=EAGAIN && errno!=EWOULDBLOCK) break;
            ::poll(&socket,1,25);
            continue;
        }
        if(!state_lock.owns_lock()) {
            ++receive_turn;
            state_lock.lock();
            ++receive_turn;
            receive_turn.notify_one();
            if(!running) break;
        }
        // Discard whole truncated datagrams, never parse their prefix.
        if(n>0 && static_cast<std::size_t>(n)<=port::constants::max_packet) {
            packet->size=static_cast<std::size_t>(n);
            if(settings.enable_statistics) {
                std::lock_guard stats_lock(stats_mutex);
                ++stats.received;stats.bytes_received+=packet->size;
            }
            try {receive(ep,std::move(packet));}
            catch(const std::bad_alloc&) {
                // LiteNetManager.Socket.cs:319-323 drops this datagram and continues.
            }
        }
        if(++dispatched==64) {
            state_lock.unlock();
            dispatched=0;
        }
    }
    pool.recycle(std::move(packet));
}
// LiteNetManager.cs:502
void NetManager::Impl::run_logic() {
    std::unique_lock guard(lock);
    auto prev=settings.monotonic_now();
    while(running) {
        guard.unlock();
        {
            std::unique_lock wake_lock(wake_mutex);
            wake.wait_for(wake_lock,settings.update_time,[this]{return triggered || !running;});
            triggered=false;
        }
        guard.lock();
        if(!running) break;
        auto now=settings.monotonic_now();
        auto delta=std::chrono::duration<float,std::milli>(now-prev).count();
        update_locked(delta,guard);
        prev=now;
    }
}
// LiteNetManager.cs:1487
void NetManager::Impl::stop() {
    std::lock_guard transition(lifecycle);
    {
        std::lock_guard guard(lock);
        if(!running) return;
        {
            std::lock_guard wake_lock(wake_mutex);
            running=false;
        }
        wake.notify_all();
        for(auto link=head;link;link=link->next) {
            auto peer=find(link->handle);
            port::PeerAccess::record(link->handle)->transport.store({},std::memory_order_release);
            peer->core().shutdown(*peer,{},false);synchronize(link->handle);
        }
    }
    if(receiver.joinable()) receiver.join();
    if(logic.joinable()) logic.join();
    std::lock_guard guard(lock);
    // A request callback may have accepted a peer while stop was joining the workers.
    for(const auto& [handle,live]:peers)
        port::PeerAccess::record(handle)->transport.store({},std::memory_order_release);
    ::close(fd);fd=-1;port_number=0;
    std::deque<Queued> discarded,discarded_dispatch;
    {
        std::lock_guard events_lock(events_mutex);
        discarded.swap(events);
        discarded_dispatch.swap(dispatch_events);
        receive_events=0;
        event_bytes=0;
        ++event_epoch;
    }
    for(auto& q:discarded_dispatch) recycle(q);
    for(auto& q:discarded) recycle(q);
    for(auto link=head;link;link=link->next) find(link->handle)->purge_fragments(ReleaseReason::manager_stopped);
    while(head) {auto next=std::move(head->next);head=std::move(next);}
    by_id.clear();endpoints.clear();peers.clear();pending.clear();request_endpoints.clear();
    freed_ids.clear();next_id=0;
    live_count=0;admitted=0;
}
}
