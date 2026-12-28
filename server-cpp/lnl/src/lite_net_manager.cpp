#include "lite_net_manager.hpp"
#include <algorithm>
namespace seamless::lnl {
// LiteNetManager.cs:328
bool NetManager::Impl::disconnect_peer(NetPeer h,DisconnectReason why,bool force,View send,View received) {
    auto p=find(h);if(!p) return false;
    auto& live=peers.at(h);
    if(live.disconnect_notified) return false;
    // A policy release hook may synchronously request a force-disconnect.
    live.disconnect_notified=true;
    auto result=p->core().shutdown(*p,send,force);
    synchronize(h);
    if(result==port::ShutdownResult::none) return false;
    if(force && live.slot) {--admitted;live.slot=false;}
    if(live.counted) {--live_count;live.counted=false;}
    enqueue({EventType::disconnected,h,Bytes(received.begin(),received.end()),0,DeliveryMethod::unreliable,why});
    return true;
}
// LiteNetManager.cs:638
bool NetManager::Impl::solve(NetPeer h,port::ConnectionRequestResult decision,
                             const port::NetConnectRequestPacket& req,View rejection) {
    auto& ep=port::PeerAccess::record(h)->address;
    bool accepted=decision==port::ConnectionRequestResult::accept;
    // LiteNetManager.cs:659-684. The route may have changed while waiting for PollEvents.
    request_endpoints.erase(ep);
    pending.erase(h);
    if(endpoints.contains(ep)) return true;
    if((accepted && admitted>=settings.max_peers) || !assign_identity(h)) return false;
    auto sender=[this,h](const port::NetPacket& p){return send_raw(port::PeerAccess::record(h)->address,p);};
    auto core=std::make_unique<port::LiteNetPeer>(ep.serialize(),static_cast<int>(h.id()),settings.mtu_discovery,
                                                settings.mtu_override,sender,req);
    auto p=add_peer(h,std::move(core),!accepted);
    if(accepted) {
        ++admitted;peers.at(h).slot=true;++live_count;peers.at(h).counted=true;
        enqueue({EventType::connected,h});p->core().send_connect_accept();
    } else {
        p->core().shutdown(*p,rejection,false);
        peers.at(h).disconnect_notified=true;synchronize(h);
    }
    return true;
}
// LiteNetManager.cs:692
void NetManager::Impl::create_request(const Address& ep,port::NetConnectRequestPacket req) {
    auto prev=endpoints.find(ep);
    if(prev!=endpoints.end()) {
        auto h=prev->second;auto p=find(h);
        auto reaction=p->core().process_connect_request(req);
        if(reaction==port::ConnectRequestResult::none) return;
        if(reaction!=port::ConnectRequestResult::new_connection) disconnect_peer(h,reaction==port::ConnectRequestResult::p2p_lose?DisconnectReason::peer_to_peer_connection:DisconnectReason::reconnect,true);
        if(reaction!=port::ConnectRequestResult::p2p_lose) req.connection_number=(p->core().number()+1)%4;
        remove_peer(h);
    }
    auto waiting=request_endpoints.find(ep);
    if(waiting!=request_endpoints.end()) {
        pending.at(waiting->second).request->update_request(std::move(req));
        return;
    }
    if(pending.size()>=settings.max_pending_requests) return;
    auto h=allocate(ep,true);if(!h) return;
    auto request=std::make_shared<port::ConnectionRequest>(std::move(req),
        [this,handle=*h](auto decision,const auto& data,View reason){return solve(handle,decision,data,reason);});
    // LiteNetManager.cs:729-746 uses one endpoint dictionary. Publish both C++ indexes
    // together with the request event, or restore their previous state.
    auto pending_it=pending.emplace(*h,Pending{*h,request}).first;
    try {
        if(test_request_publication) test_request_publication(RequestPublication::endpoint_index);
        auto route=request_endpoints.emplace(ep,*h).first;
        try {
            if(test_request_publication) test_request_publication(RequestPublication::event);
            enqueue({EventType::request,*h});
        } catch(...) {request_endpoints.erase(route);throw;}
    } catch(...) {pending.erase(pending_it);throw;}
}
// LiteNetManager.cs:897
void NetManager::Impl::receive(const Address& ep,Packet packet) {
    using namespace port;
    if(!packet->verify()) return;
    auto it=endpoints.find(ep);
    NetPeer h=it==endpoints.end()?NetPeer{}:it->second;
    auto peer=find(h);
    switch(packet->property()) {
    case Property::connect_request:
        if(NetConnectRequestPacket::get_protocol_id(*packet)!=13) {
            NetPacket invalid(Property::invalid_protocol,0);send_raw(ep,invalid);
        } else if(auto req=NetConnectRequestPacket::from_data(*packet)) create_request(ep,std::move(*req));
        break;
    case Property::connect_accept:
        if(peer) if(auto data=NetConnectAcceptPacket::from_data(*packet);data && peer->core().process_connect_accept(*data)) {
            peers.at(h).counted=true;++live_count;synchronize(h);enqueue({EventType::connected,h});
        }
        break;
    case Property::disconnect: {
        if(peer) {
            auto result=peer->core().process_disconnect(*packet);
            if(result==DisconnectResult::none) break;
            if(result!=DisconnectResult::none)
                disconnect_peer(h,result==DisconnectResult::reject?DisconnectReason::rejected:DisconnectReason::remote,
                                true,{},View(packet->raw_data).first(packet->size).subspan(9));
        }
        NetPacket ok(Property::shutdown_ok,0);send_raw(ep,ok);
        break;
    }
    case Property::invalid_protocol:
        if(peer && peer->core().state()==ConnectionState::outgoing) disconnect_peer(h,DisconnectReason::invalid_protocol,true);
        break;
    case Property::peer_not_found:
        if(peer) {
            if(peer->core().state()!=ConnectionState::connected) break;
            if(packet->size==1) {
                peer->core().restart_mtu_discovery();
                auto changed=NetConnectAcceptPacket::make_network_changed(peer->core().connect_time(),
                    peer->core().number(),peer->core().remote_id());
                send_raw(ep,*changed);synchronize(h);
            } else if(packet->size==2 && packet->raw_data[1]==1)
                disconnect_peer(h,DisconnectReason::peer_not_found,true);
        } else if(packet->size>1) {
            auto data=NetConnectAcceptPacket::from_data(*packet);
            if(settings.allow_peer_address_change && data && data->peer_network_changed) {
                auto by=by_id.find(static_cast<unsigned>(data->peer_id));
                if(by!=by_id.end()) {
                    auto target=find(by->second);
                    if(target && target->core().connect_time()==data->connection_time &&
                       target->core().number()==data->connection_number) {
                        if(target->core().state()==ConnectionState::connected) {
                            target->core().initiate_endpoint_change();synchronize(by->second);
                            enqueue({EventType::address_changed,by->second}, {},0,ep);
                        }
                        break;
                    }
                }
            }
            NetPacket missing(Property::peer_not_found,1);missing.raw_data[1]=1;send_raw(ep,missing);
        }
        break;
    case Property::nat_message: case Property::broadcast: case Property::unconnected_message:
        break; // Optional services disabled.
    default:
        if(peer) {peer->core().process_packet(*peer,std::move(packet));synchronize(h);
            if(peer->core().state()==ConnectionState::disconnected && peers.at(h).slot) {peers.at(h).slot=false;--admitted;}}
        else {NetPacket missing(Property::peer_not_found,0);send_raw(ep,missing);}
        break;
    }
    pool.recycle(std::move(packet));
}
// LiteNetManager.cs:604-622
void NetManager::Impl::update(float delta) {
    for(auto link=head;link;link=link->next) update_one(link->handle,delta);
}
void NetManager::Impl::update_one(NetPeer h,float delta) {
        auto p=find(h);if(!p) return;
        if(p->core().state()==ConnectionState::disconnected &&
           p->core().time_since_last_packet()>static_cast<float>(settings.disconnect_timeout.count())) {
            remove_peer(h);return;
        }
        p->core().update(*p,delta);synchronize(h);
        if(p->core().state()==ConnectionState::disconnected && peers.at(h).slot) {peers.at(h).slot=false;--admitted;}
}
// LiteNetManager.cs:502-539. Handles preserve identity while the receive thread runs.
void NetManager::Impl::update_locked(float delta,std::unique_lock<std::recursive_mutex>& guard) {
    unsigned i=0;
    for(auto link=head;link && running;link=link->next,++i) {
        if(i%64==0) {
            auto ticket=receive_turn.load();
            if(ticket%2) {
                guard.unlock();receive_turn.wait(ticket);guard.lock();
            }
        }
        update_one(link->handle,delta);
    }
}
}
