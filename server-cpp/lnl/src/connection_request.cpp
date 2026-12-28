#include "connection_request.hpp"
namespace seamless::lnl::port {
// ConnectionRequest.cs:49
ConnectionRequest::ConnectionRequest(NetConnectRequestPacket packet,Solved listener)
    :packet_(std::move(packet)),solved_(std::move(listener)) {}
// ConnectionRequest.cs:33
void ConnectionRequest::update_request(NetConnectRequestPacket next) {
    std::lock_guard lock(lock_);
    if(next.connection_time<packet_.connection_time) return;
    if(next.connection_time==packet_.connection_time && next.connection_number==packet_.connection_number) return;
    packet_=std::move(next);
}
// ConnectionRequest.cs:46
bool ConnectionRequest::try_activate() {
    bool unused=false;
    return used_.compare_exchange_strong(unused,true);
}
// ConnectionRequest.cs:65
bool ConnectionRequest::accept_if_key(std::string_view key) {
    if(!try_activate()) return false;
    NetConnectRequestPacket data;
    { std::lock_guard lock(lock_); data=std::move(packet_); }
    bool matches=false;
    if(data.data.size()>=2) {
        const auto size=static_cast<std::size_t>(data.data[0] | (data.data[1]<<8));
        const auto length=size==0 ? 0 : size-1;
        if(length<=data.data.size()-2)
            matches=std::string_view(reinterpret_cast<const char*>(data.data.data()+2),length)==key;
    }
    return solved_(matches?ConnectionRequestResult::accept:ConnectionRequestResult::reject,data,{}) && matches;
}
// ConnectionRequest.cs:90
bool ConnectionRequest::accept() {
    if(!try_activate()) return false;
    NetConnectRequestPacket data;
    {std::lock_guard lock(lock_); data=std::move(packet_);}
    return solved_(ConnectionRequestResult::accept,data,{});
}
// ConnectionRequest.cs:108
bool ConnectionRequest::reject(View reason,bool force) {
    if(!try_activate()) return false;
    NetConnectRequestPacket data;
    {std::lock_guard lock(lock_); data=std::move(packet_);}
    return solved_(force?ConnectionRequestResult::reject_force:ConnectionRequestResult::reject,data,reason);
}
}
