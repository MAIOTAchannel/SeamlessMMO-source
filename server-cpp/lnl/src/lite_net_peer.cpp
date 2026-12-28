#include "lite_net_peer.hpp"
#include <bit>
namespace seamless::lnl::port {
namespace {
template<class T> T read_le(View src) {
    std::make_unsigned_t<T> bits{};
    for(std::size_t i=0;i<sizeof(T);++i) bits |= static_cast<std::make_unsigned_t<T>>(src[i]) << (i*8);
    return std::bit_cast<T>(bits);
}
void put_size(Bytes& dest,std::size_t pos,unsigned size) {
    for(unsigned i=0;i<4;++i) dest[pos+i]=static_cast<std::uint8_t>(size>>(8*i));
}
}
// LiteNetPeer.cs:256
LiteNetPeer::LiteNetPeer(Bytes addr,int id,bool discover,unsigned override_value,SendRaw send)
    :send_raw_(std::move(send)),cached_socket_address_(std::move(addr)),id_(id),
     discover_(discover),override_(override_value) {
    reset_mtu();
    state_=ConnectionState::connected;
    ping_.sequence(1);
}
// LiteNetPeer.cs:414
LiteNetPeer::LiteNetPeer(Bytes addr,int id,bool discover,unsigned override_value,SendRaw send,
                         unsigned number,View data,std::int64_t now)
    :LiteNetPeer(std::move(addr),id,discover,override_value,std::move(send)) {
    connect_time_=now;
    state_=ConnectionState::outgoing;
    connection_number(number);
    connect_request_=NetConnectRequestPacket::make(data,cached_socket_address_,now,id_);
    connect_request_->connection_number(number);
    send_raw_(*connect_request_);
}
// LiteNetPeer.cs:432
LiteNetPeer::LiteNetPeer(Bytes addr,int id,bool discover,unsigned override_value,SendRaw send,
                         const NetConnectRequestPacket& request)
    :LiteNetPeer(std::move(addr),id,discover,override_value,std::move(send)) {
    connect_time_=request.connection_time;
    connection_number(request.connection_number);
    remote_id_=request.peer_id;
    connect_accept_=NetConnectAcceptPacket::make(connect_time_,connect_num_,id_);
    state_=ConnectionState::connected;
}
// LiteNetPeer.cs:72
void LiteNetPeer::connection_number(unsigned number) {
    connect_num_=number;
    merge_data_.connection_number(number);
    ping_.connection_number(number);
    pong_.connection_number(number);
}
// LiteNetPeer.cs:288
void LiteNetPeer::initiate_endpoint_change() {
    reset_mtu();
    state_=ConnectionState::endpoint_change;
}
// LiteNetPeer.cs:294
bool LiteNetPeer::finish_endpoint_change(Bytes addr) {
    if(state_!=ConnectionState::endpoint_change) return false;
    state_=ConnectionState::connected;
    cached_socket_address_=std::move(addr);
    return true;
}
// LiteNetPeer.cs:317
void LiteNetPeer::reset_mtu() {
    std::lock_guard lock(mtu_mutex_);
    finish_mtu_=!discover_;
    if(override_>0) override_mtu(override_);
    else set_mtu(0);
}
// LiteNetPeer.cs:327
void LiteNetPeer::set_mtu(std::size_t index) {
    mtu_index_=index;
    mtu_=constants::mtu[index];
}
// LiteNetPeer.cs:333
void LiteNetPeer::override_mtu(unsigned value) {
    mtu_=value;
    finish_mtu_=true;
}
// LiteNetPeer.cs:452
void LiteNetPeer::send_connect_accept() const {
    if(connect_accept_) send_raw_(*connect_accept_);
}
// LiteNetPeer.cs:463
bool LiteNetPeer::process_connect_accept(const NetConnectAcceptPacket& packet) {
    if(state_!=ConnectionState::outgoing || packet.connection_time!=connect_time_) return false;
    connection_number(packet.connection_number);
    remote_id_=packet.peer_id;
    time_since_last_packet_=0;
    state_=ConnectionState::connected;
    return true;
}
// LiteNetPeer.cs:711
DisconnectResult LiteNetPeer::process_disconnect(const NetPacket& packet) const {
    auto current=state_.load();
    if((current==ConnectionState::connected || current==ConnectionState::outgoing) &&
       packet.size>=9 && packet.size<=packet.raw_data.size() &&
       read_le<std::int64_t>(View(packet.raw_data).subspan(1))==connect_time_ &&
       packet.connection_number()==connect_num_)
        return current==ConnectionState::connected ? DisconnectResult::disconnect : DisconnectResult::reject;
    return DisconnectResult::none;
}
// LiteNetPeer.cs:1127
void LiteNetPeer::process_mtu_packet(NetPacket& packet) {
    if(packet.size<constants::initial_mtu || packet.size>constants::max_packet ||
       packet.size>packet.raw_data.size()) return;
    View bytes(packet.raw_data);
    auto mtu=read_le<unsigned>(bytes.subspan(1));
    if(mtu!=packet.size || mtu!=read_le<unsigned>(bytes.subspan(packet.size-4))) return;
    std::unique_lock lock(mtu_mutex_);
    if(packet.property()==Property::mtu_check) {
        mtu_check_attempts_=0;
        packet.property(Property::mtu_ok);
        lock.unlock();
        send_raw_(packet);
    } else if(mtu>mtu_ && !finish_mtu_ && mtu_index_+1<constants::mtu.size() &&
              mtu==constants::mtu[mtu_index_+1]) {
        set_mtu(mtu_index_+1);
        if(mtu_index_+1==constants::mtu.size()) finish_mtu_=true;
    }
}
// LiteNetPeer.cs:1167
void LiteNetPeer::update_mtu_logic(float delta) {
    if(finish_mtu_) return;
    mtu_check_timer_+=delta;
    if(mtu_check_timer_<1000) return;
    mtu_check_timer_=0;
    if(++mtu_check_attempts_>=4) { finish_mtu_=true; return; }
    std::lock_guard lock(mtu_mutex_);
    if(mtu_index_+1>=constants::mtu.size()) return;
    auto size=constants::mtu[mtu_index_+1];
    NetPacket packet(size);
    packet.property(Property::mtu_check);
    put_size(packet.raw_data,1,size);
    put_size(packet.raw_data,size-4,size);
    if(send_raw_(packet)<=0) finish_mtu_=true;
}
// LiteNetPeer.cs:1211
ConnectRequestResult LiteNetPeer::process_connect_request(const NetConnectRequestPacket& request) const {
    switch(state_.load()) {
    case ConnectionState::outgoing:
        if(request.connection_time<connect_time_) return ConnectRequestResult::p2p_lose;
        if(request.connection_time==connect_time_ && request.target_address.size()==cached_socket_address_.size()) {
            for(std::size_t i=cached_socket_address_.size();i>0;--i)
                if(cached_socket_address_[i-1]<request.target_address[i-1]) return ConnectRequestResult::p2p_lose;
        }
        break;
    case ConnectionState::connected:
        if(request.connection_time==connect_time_) send_connect_accept();
        else if(request.connection_time>connect_time_) return ConnectRequestResult::reconnection;
        break;
    case ConnectionState::disconnected:
    case ConnectionState::shutdown_requested:
        if(request.connection_time>=connect_time_) return ConnectRequestResult::new_connection;
        break;
    case ConnectionState::endpoint_change: break;
    }
    return ConnectRequestResult::none;
}
// LiteNetPeer.cs:1373
void LiteNetPeer::send_merged() {
    if(merge_count_==0) return;
    int sent;
    if(merge_count_>1) {
        merge_data_.size=1+merge_position_;
        sent=send_raw_(merge_data_);
    } else {
        NetPacket single(merge_position_-2);
        std::copy_n(merge_data_.raw_data.begin()+3,single.size,single.raw_data.begin());
        sent=send_raw_(single);
    }
    if(enable_statistics) {
        statistics.increment_packets_sent();
        if(sent>0) statistics.add_bytes_sent(static_cast<unsigned>(sent));
    }
    merge_position_=0;
    merge_count_=0;
}
// LiteNetPeer.cs:1399
void LiteNetPeer::send_user_data(NetPacket& packet) {
    packet.connection_number(connect_num_);
    auto size=packet.size+3;
    if(size+20>=mtu_) {
        int sent=send_raw_(packet);
        if(enable_statistics) {
            statistics.increment_packets_sent();
            if(sent>0) statistics.add_bytes_sent(static_cast<unsigned>(sent));
        }
        return;
    }
    if(merge_position_+size>mtu_) send_merged();
    if(merge_position_+size>merge_data_.raw_data.size())
        merge_data_.raw_data.resize(merge_position_+size);
    auto* dest=merge_data_.raw_data.data()+1+merge_position_;
    dest[0]=static_cast<std::uint8_t>(packet.size);
    dest[1]=static_cast<std::uint8_t>(packet.size>>8);
    std::copy_n(packet.raw_data.data(),packet.size,dest+2);
    merge_position_+=packet.size+2;
    ++merge_count_;
}
}
