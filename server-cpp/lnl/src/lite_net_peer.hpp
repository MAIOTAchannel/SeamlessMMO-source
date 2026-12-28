#pragma once
#include "internal_packets.hpp"
#include "net_statistics.hpp"
#include "seamless/lnl/net_manager.hpp"
#include <atomic>
#include <functional>
#include <vector>
namespace seamless::lnl::port {
enum class ConnectRequestResult { none, p2p_lose, reconnection, new_connection };
enum class DisconnectResult { none, reject, disconnect };
enum class ShutdownResult { none, success, was_connected };
class PeerRuntime {
public:
    virtual ~PeerRuntime()=default;
    virtual const Settings& settings() const=0;
    virtual NetPacketPool& packet_pool()=0;
    virtual void sweep_fragments()=0;
    virtual void purge_fragments(ReleaseReason)=0;
    virtual void force_disconnect(DisconnectReason)=0;
    virtual void update_channels()=0;
    virtual void process_channeled(Packet)=0;
    virtual void receive_unreliable(Packet)=0;
    virtual void latency_updated(int)=0;
};
class LiteNetPeer {
public:
    using SendRaw = std::function<int(const NetPacket&)>;
    LiteNetPeer(Bytes address, int id, bool discover, unsigned mtu_override, SendRaw send);
    LiteNetPeer(Bytes address, int id, bool discover, unsigned mtu_override, SendRaw send,
                unsigned number, View data, std::int64_t now);
    LiteNetPeer(Bytes address, int id, bool discover, unsigned mtu_override, SendRaw send,
                const NetConnectRequestPacket& request);
    void send_connect_accept() const;
    bool has_connect_accept() const {return bool(connect_accept_);}
    bool process_connect_accept(const NetConnectAcceptPacket&);
    ConnectRequestResult process_connect_request(const NetConnectRequestPacket&) const;
    DisconnectResult process_disconnect(const NetPacket&) const;
    void initiate_endpoint_change();
    bool finish_endpoint_change(Bytes address);
    void process_mtu_packet(NetPacket&);
    void update_mtu_logic(float delta_ms);
    void send_user_data(NetPacket& packet);
    void send_merged();
    ShutdownResult shutdown(PeerRuntime&,View reason,bool force);
    void update(PeerRuntime&,float delta_ms);
    void process_packet(PeerRuntime&,Packet);
    void queue_unreliable(Packet);
    int average_rtt() const { return average_rtt_; }
    float resend_delay_ms() const { return resend_delay_; }
    float time_since_last_packet() const { return time_since_last_packet_.load(); }
    bool enable_statistics{};
    NetStatistics statistics;
    ConnectionState state() const { return state_.load(); }
    unsigned mtu() const { return mtu_.load(); }
    unsigned number() const {return connect_num_;}
    std::int64_t connect_time() const {return connect_time_;}
    int remote_id() const {return remote_id_;}
    void restart_mtu_discovery() {reset_mtu();}
private:
    void update_round_trip_time(int);
    Packet shutdown_packet_;
    std::recursive_mutex shutdown_mutex_;
    float shutdown_timer_{},connect_timer_{},ping_send_timer_{},rtt_reset_timer_{};
    unsigned connect_attempts_{};
    int rtt_{},average_rtt_{},rtt_count_{};
    float resend_delay_{27.0F};
    std::optional<std::chrono::steady_clock::time_point> ping_start_;
    int ping_elapsed_{};
    std::int64_t remote_delta_{};
    std::vector<Packet> unreliable_queue_,unreliable_second_queue_;
    std::atomic<bool> unreliable_pending_{};
    std::mutex unreliable_mutex_;
    void reset_mtu();
    void set_mtu(std::size_t index);
    void override_mtu(unsigned value);
    void connection_number(unsigned number);
    SendRaw send_raw_;
    Bytes cached_socket_address_;
    int id_, remote_id_{};
    std::atomic<ConnectionState> state_{ConnectionState::connected};
    std::int64_t connect_time_{};
    unsigned connect_num_{};
    std::atomic<float> time_since_last_packet_{};
    Packet connect_request_, connect_accept_;
    std::size_t merge_position_{}, merge_count_{};
    NetPacket merge_data_{Property::merged,constants::max_packet};
    NetPacket pong_{Property::pong,0}, ping_{Property::ping,0};
    bool discover_;
    unsigned override_;
    std::atomic<unsigned> mtu_{};
    std::size_t mtu_index_{};
    std::atomic<bool> finish_mtu_{};
    float mtu_check_timer_{};
    unsigned mtu_check_attempts_{};
    std::mutex mtu_mutex_;
};
}
