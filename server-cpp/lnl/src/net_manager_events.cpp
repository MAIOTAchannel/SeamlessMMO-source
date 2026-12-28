#include "lite_net_manager.hpp"
#include "net_packet_reader.hpp"
namespace seamless::lnl {
// LiteNetManager.cs:356,1020
void NetManager::Impl::enqueue(Event event,Packet packet,std::size_t offset,std::optional<Address> next) {
    const auto bytes=packet?packet->size-offset:event.data.size();
    const auto backlog_limit=std::max<std::size_t>(16u*1024*1024,settings.max_fragment_bytes);
    event.queued_at=std::chrono::steady_clock::now();
    Queued queued{std::move(event),std::move(packet),offset,std::move(next),0};
    bool refused=false;
    try {
        std::lock_guard events_lock(events_mutex);
        // Admission stops ordinary data at max_receive_events. One admitted reliable packet can
        // still release a reorder window, so this is only a hard ceiling.
        const auto hard_events=settings.max_receive_events+std::size_t{port::constants::window}*512;
        if(queued.event.type==EventType::received &&
           (receive_events>=hard_events || bytes>backlog_limit-event_bytes)) refused=true;
        else {
            events.push_back(std::move(queued));
            events.back().serial=++serial;
            if(events.back().event.type==EventType::received) {++receive_events;event_bytes+=bytes;}
        }
    }
    catch(const std::bad_alloc&) {
        if(queued.packet && queued.packet->completion_peer) {
            auto peer=std::static_pointer_cast<TransportPeer>(queued.packet->completion_peer);
            peer->release_completed(*queued.packet);
        }
        throw;
    }
    if(!refused) return;
    const auto h=queued.event.peer;
    const auto method=queued.event.method;
    const auto channel=queued.event.channel;
    recycle(queued);
    if(channel==3 || method!=DeliveryMethod::unreliable)
        disconnect_peer(h,channel==3?DisconnectReason::invalid_protocol:DisconnectReason::resource_limit,true);
}
// NetManager.cs:47
bool NetManager::Impl::ReaderSlot::release_completion(port::NetPacket& p) noexcept {
    auto peer=std::static_pointer_cast<TransportPeer>(p.completion_peer);
    return !peer || peer->release_completed(p);
}
void NetManager::Impl::ReaderSlot::mark_receive_failed(const std::shared_ptr<void>&) noexcept {
    if(auto record=port::PeerAccess::record(handle)) record->receive_failed=true;
}
void NetManager::Impl::ReaderSlot::disconnect_invalid_protocol(const std::shared_ptr<void>&) {
    manager.purge(handle,ReleaseReason::policy_fault);
    manager.disconnect_peer(handle,DisconnectReason::invalid_protocol,true);
}
// NetPacketReader.cs:30, LiteNetManager.cs:483
void NetManager::Impl::recycle(Queued& event) {
    if(!event.packet) return;
    if(!event.packet->completion_peer) {
        pool.recycle(std::move(event.packet));
        return;
    }
    // Completion calls the user-supplied policy, which has always been serialized with
    // the other policy hooks. Ordinary receive events only return their packet to the pool.
    std::lock_guard state_lock(lock);
    std::unique_ptr<ReaderSlot> slot;
    if(idle_readers.empty()) slot=std::make_unique<ReaderSlot>(*this);
    else {slot=std::move(idle_readers.back());idle_readers.pop_back();}
    slot->handle=event.event.peer;
    slot->reader.set_source(std::move(event.packet),event.offset);slot->reader.recycle_internal();
    slot->handle={};
    idle_readers.push_back(std::move(slot));
}
// NetManager.cs:99-108
void NetManager::Impl::purge(NetPeer h,ReleaseReason why) {
    std::deque<Queued> removed;
    auto detach=[&](std::deque<Queued>& queue) {
        for(auto it=queue.begin();it!=queue.end();) {
            if(it->event.type!=EventType::received || it->event.peer!=h || it->event.channel!=3) {++it;continue;}
            --receive_events;event_bytes-=it->packet->size-it->offset;
            removed.push_back(std::move(*it));it=queue.erase(it);
        }
    };
    {
        std::lock_guard events_lock(events_mutex);
        detach(events);detach(dispatch_events);
    }
    for(auto& q:removed) recycle(q);
    if(auto p=find(h)) p->purge_fragments(why);
}
// LiteNetManager.cs:1324, NetManager.cs:233
void NetManager::Impl::poll(const std::function<void(const Event&)>* borrowed,
                    const std::function<void(std::shared_ptr<const Event>)>* owned) {
    std::lock_guard dispatch_lock(dispatch);
    std::uint64_t end{},epoch{};
    {
        std::lock_guard events_lock(events_mutex);
        end=serial;
        epoch=event_epoch;
        if(dispatch_events.empty()) dispatch_events.swap(events);
    }
    while(true) {
        Queued q;
        {
            std::lock_guard events_lock(events_mutex);
            if(epoch!=event_epoch) return;
            // An earlier callback may have thrown, leaving a prefix in dispatch_events.
            if(dispatch_events.empty() && !events.empty() && events.front().serial<=end)
                dispatch_events.swap(events);
            if(dispatch_events.empty() || dispatch_events.front().serial>end) break;
            q=std::move(dispatch_events.front());dispatch_events.pop_front();
            if(q.event.type==EventType::received) {
                --receive_events;event_bytes-=q.packet->size-q.offset;
            }
        }
        auto h=q.event.peer;
        auto type=q.event.type;
        auto channel=q.event.channel;
        if(type==EventType::received) {
            auto bytes=View(q.packet->raw_data).first(q.packet->size).subspan(q.offset);
            q.event.data.assign(bytes.begin(),bytes.end());
        }
        bool current=true;
        if(type==EventType::request || type==EventType::address_changed) {
            std::lock_guard state_lock(lock);
            if(type==EventType::request) {
                auto request=pending.find(h);
                if(request==pending.end()) current=false;
                else q.event.data=request->second.request->data();
            }
            if(current && type==EventType::address_changed) {
                auto p=find(h);
                if(!p || !q.new_address) current=false;
                else {
                    auto& record=*port::PeerAccess::record(h);
                    auto source=endpoints.find(record.address);
                    if(source==endpoints.end() || source->second!=h) current=false;
                    else {
                        q.event.previous_endpoint=record.address.endpoint();
                        if(p->core().state()==ConnectionState::endpoint_change) {
                            if(auto occupied=endpoints.find(*q.new_address);
                               occupied!=endpoints.end() && occupied->second!=h &&
                               peers.at(occupied->second).outbound_route_serial>q.serial) {
                                disconnect_peer(h,DisconnectReason::peer_not_found,true);current=false;
                            } else {
                                endpoints.erase(record.address);
                                record.address=*q.new_address;
                                p->core().finish_endpoint_change(record.address.serialize());
                                endpoints.emplace(record.address,h);peers.at(h).outbound_route_serial=0;synchronize(h);
                            }
                        }
                    }
                }
            }
        }
        if(!current) {recycle(q);continue;}
        std::shared_ptr<const Event> deliver;
        std::shared_ptr<Queued> completion;
        if(owned) {
            auto owned_event=bodies.acquire(std::move(q.event));
            if(!owned_event) {
                recycle(q);
                if(type==EventType::received) {
                    std::lock_guard state_lock(lock);
                    disconnect_peer(h,channel==3?DisconnectReason::invalid_protocol:DisconnectReason::resource_limit,true);
                    continue;
                }
                // Lifecycle callbacks carry no receive body quota; preserve notification.
                std::lock_guard events_lock(events_mutex);
                if(epoch==event_epoch) dispatch_events.push_front(std::move(q));
                return;
            } else if(q.packet && q.packet->completion_reservation) {
                auto self=shared_from_this();
                auto lease=std::shared_ptr<Queued>(new Queued{Event{type,h},std::move(q.packet),q.offset,{},0},
                    [self](Queued* p){self->recycle(*p);delete p;});
                struct Owner {std::shared_ptr<const Event> data;std::shared_ptr<Queued> reservation;};
                auto holder=std::make_shared<Owner>(Owner{std::move(owned_event),std::move(lease)});
                completion=holder->reservation;
                auto* event=holder->data.get();
                deliver={std::move(holder),event};
            } else deliver=std::move(owned_event);
        }
        try {
            if(borrowed) (*borrowed)(q.event); else (*owned)(deliver);
        } catch(...) {
            if(completion) recycle(*completion);
            recycle(q);
            if(type==EventType::received && channel==3) {
                if(auto record=port::PeerAccess::record(h)) record->receive_failed=true;
                std::lock_guard state_lock(lock);
                purge(h,ReleaseReason::policy_fault);
                disconnect_peer(h,DisconnectReason::invalid_protocol,true);
                continue;
            }
            if(type==EventType::disconnected && port::PeerAccess::record(h) &&
               port::PeerAccess::record(h)->receive_failed) continue;
            throw;
        }
        recycle(q);
    }
}
}
