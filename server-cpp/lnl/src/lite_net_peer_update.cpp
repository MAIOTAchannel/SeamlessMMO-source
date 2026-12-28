#include "lite_net_peer.hpp"
#include <algorithm>
#include <bit>
#include <limits>

namespace seamless::lnl::port {
namespace {
using Ticks = std::chrono::duration<std::int64_t,std::ratio<1,10000000>>;
std::uint64_t utc_ticks(const Settings& settings) {
    return static_cast<std::uint64_t>(std::chrono::duration_cast<Ticks>(
        settings.utc_now().time_since_epoch()).count()) + 621355968000000000ULL;
}
void write_ticks(Bytes& dest,std::size_t pos,std::uint64_t ticks) {
    for(unsigned i=0;i<8;++i) dest[pos+i]=static_cast<std::uint8_t>(ticks>>(8*i));
}
std::uint64_t read_ticks(View data) {
    std::uint64_t ticks{};
    for(unsigned i=0;i<8;++i) ticks|=static_cast<std::uint64_t>(data[i])<<(8*i);
    return ticks;
}
int elapsed(std::chrono::steady_clock::time_point now,std::chrono::steady_clock::time_point start) {
    return static_cast<int>(std::clamp<std::int64_t>(
        std::chrono::duration_cast<std::chrono::milliseconds>(now-start).count(),0,
        std::numeric_limits<int>::max()));
}
}
// LiteNetPeer.cs:742
ShutdownResult LiteNetPeer::shutdown(PeerRuntime& runtime,View reason,bool force) {
    std::lock_guard lock(shutdown_mutex_);
    if(state_==ConnectionState::disconnected || state_==ConnectionState::shutdown_requested)
        return ShutdownResult::none;
    runtime.purge_fragments(force ? ReleaseReason::peer_disconnected : ReleaseReason::peer_invalidated);
    auto result=state_==ConnectionState::connected ? ShutdownResult::was_connected : ShutdownResult::success;
    if(force) {
        state_=ConnectionState::disconnected;
        return result;
    }
    time_since_last_packet_=0;
    shutdown_packet_=std::make_unique<NetPacket>(Property::disconnect,reason.size());
    shutdown_packet_->connection_number(connect_num_);
    write_ticks(shutdown_packet_->raw_data,1,static_cast<std::uint64_t>(connect_time_));
    if(shutdown_packet_->size<mtu_)
        std::copy(reason.begin(),reason.end(),shutdown_packet_->raw_data.begin()+9);
    state_=ConnectionState::shutdown_requested;
    send_raw_(*shutdown_packet_);
    return result;
}
// LiteNetPeer.cs:790
void LiteNetPeer::update_round_trip_time(int rtt) {
    auto sum=static_cast<std::int64_t>(rtt_)+rtt;
    rtt_=static_cast<int>(std::min<std::int64_t>(sum,std::numeric_limits<int>::max()));
    ++rtt_count_;
    average_rtt_=rtt_/rtt_count_;
    resend_delay_=25.0F+static_cast<float>(average_rtt_)*2.1F;
}
// LiteNetPeer.cs:1275
void LiteNetPeer::process_packet(PeerRuntime& runtime,Packet packet) {
    auto& pool=runtime.packet_pool();
    if(!packet || !packet->verify()) return;
    if(state_==ConnectionState::outgoing || state_==ConnectionState::disconnected) {
        pool.recycle(std::move(packet));
        return;
    }
    if(packet->property()==Property::shutdown_ok) {
        if(state_==ConnectionState::shutdown_requested) state_=ConnectionState::disconnected;
        pool.recycle(std::move(packet));
        return;
    }
    if(packet->connection_number()!=connect_num_) {
        pool.recycle(std::move(packet));
        return;
    }
    time_since_last_packet_=0;
    switch(packet->property()) {
    case Property::merged: {
        // LiteNetPeer.cs:1301-1325. Walk nested frames depth-first over the original datagram.
        std::vector<View> frames{View(packet->raw_data).first(packet->size).subspan(1)};
        while(!frames.empty()) {
            auto& frame=frames.back();
            if(frame.size()<2) {frames.pop_back();continue;}
            const auto size=std::size_t(frame[0]) | (std::size_t(frame[1])<<8);
            if(size>frame.size()-2 || !NetPacket::verify(frame.subspan(2,size))) {frames.pop_back();continue;}
            const auto child=frame.subspan(2,size);
            frame=frame.subspan(2+size);
            if((child[0]&31)==static_cast<unsigned>(Property::merged)) {
                if(state_==ConnectionState::disconnected || state_==ConnectionState::outgoing || ((child[0]>>5)&3)!=connect_num_) continue;
                time_since_last_packet_=0;
                const auto limit=runtime.settings().max_merge_depth;
                if(!limit || frames.size()<limit) frames.push_back(child.subspan(1));
            } else {
                auto inner=pool.get(size);
                std::copy(child.begin(),child.end(),inner->raw_data.begin());
                process_packet(runtime,std::move(inner));
            }
        }
        break;
    }
    case Property::ping:
        if(sequence_distance(packet->sequence(),pong_.sequence())>0) {
            write_ticks(pong_.raw_data,3,utc_ticks(runtime.settings()));
            pong_.sequence(packet->sequence());
            send_raw_(pong_);
        }
        break;
    case Property::pong:
        if(packet->sequence()==ping_.sequence()) {
            if(ping_start_) ping_elapsed_=elapsed(runtime.settings().monotonic_now(),*ping_start_);
            ping_start_.reset();
            auto delta=read_ticks(View(packet->raw_data).subspan(3))+
                static_cast<std::uint64_t>(ping_elapsed_)*5000-utc_ticks(runtime.settings());
            remote_delta_=std::bit_cast<std::int64_t>(delta);
            update_round_trip_time(ping_elapsed_);
            runtime.latency_updated(ping_elapsed_/2);
        }
        break;
    case Property::ack: case Property::channeled: case Property::reliable_merged:
        runtime.process_channeled(std::move(packet));
        return;
    case Property::unreliable:
        runtime.receive_unreliable(std::move(packet));
        return;
    case Property::mtu_check: case Property::mtu_ok: process_mtu_packet(*packet); break;
    default: break;
    }
    pool.recycle(std::move(packet));
}
// LiteNetPeer.cs:669 (unreliable send queue)
void LiteNetPeer::queue_unreliable(Packet packet) {
    std::lock_guard lock(unreliable_mutex_);
    unreliable_queue_.push_back(std::move(packet));
    unreliable_pending_=true;
}
// LiteNetPeer.cs:1434
void LiteNetPeer::update(PeerRuntime& runtime,float delta) {
    time_since_last_packet_.fetch_add(delta);
    runtime.sweep_fragments();
    const auto& config=runtime.settings();
    auto timed_out=[&]{return time_since_last_packet_>static_cast<float>(config.disconnect_timeout.count());};
    switch(state_.load()) {
    case ConnectionState::connected:
        if(timed_out()) { runtime.force_disconnect(DisconnectReason::timeout); return; }
        break;
    case ConnectionState::shutdown_requested:
        if(timed_out()) state_=ConnectionState::disconnected;
        else if((shutdown_timer_+=delta)>=300) { shutdown_timer_=0; send_raw_(*shutdown_packet_); }
        return;
    case ConnectionState::outgoing:
        if((connect_timer_+=delta)>static_cast<float>(config.reconnect_delay.count())) {
            connect_timer_=0;
            if(++connect_attempts_>config.max_connect_attempts) runtime.force_disconnect(DisconnectReason::attempts);
            else send_raw_(*connect_request_);
        }
        return;
    case ConnectionState::disconnected: return;
    case ConnectionState::endpoint_change: break;
    }
    if((ping_send_timer_+=delta)>=1000) {
        ping_send_timer_=0;
        ping_.sequence(static_cast<std::uint16_t>(ping_.sequence()+1));
        auto now=config.monotonic_now();
        if(ping_start_) update_round_trip_time(elapsed(now,*ping_start_));
        ping_start_=now;
        ping_elapsed_=0;
        send_raw_(ping_);
    }
    if((rtt_reset_timer_+=delta)>=3000) {
        rtt_reset_timer_=0; rtt_=average_rtt_; rtt_count_=1;
    }
    update_mtu_logic(delta);
    runtime.update_channels();
    if(unreliable_pending_) {
        {
            std::lock_guard lock(unreliable_mutex_);
            unreliable_queue_.swap(unreliable_second_queue_);
            unreliable_pending_=false;
        }
        for(auto& packet:unreliable_second_queue_) {
            send_user_data(*packet);
            runtime.packet_pool().recycle(std::move(packet));
        }
        unreliable_second_queue_.clear();
    }
    send_merged();
}
}
