#pragma once
#include "channel_three_policy.hpp"
#include <chrono>
#include <functional>
#include <memory>
#include <string>
namespace seamless::lnl {
namespace port { struct PublicPeerRecord; struct PeerAccess; }
class NetPeer {
    friend struct port::PeerAccess;
    std::shared_ptr<port::PublicPeerRecord> record_;
public:
    NetPeer()=default;
    // Returns UINT32_MAX while a connection request awaits its decision.
    std::uint32_t id() const;
    // BoundedEventChannelPolicy.cs:50-54,79-82 keys its sets by peer reference.
    // Zero denotes an invalid or pending peer. Each process assigns a key once,
    // across all managers, so even integer-only registrations cannot alias.
    // After UINT32_MAX assignments, further admissions fail until process restart.
    std::uint32_t policy_key() const noexcept;
    auto operator<=>(const NetPeer&) const = default;
    std::size_t hash() const noexcept {return std::hash<decltype(record_)>{}(record_);}
};
enum class DeliveryMethod : unsigned {
    reliable_unordered = 0,
    sequenced = 1,
    reliable_ordered = 2,
    reliable_sequenced = 3,
    unreliable = 4
};
enum class ConnectionState : std::uint8_t {
    outgoing = 2,
    connected = 4,
    shutdown_requested = 8,
    disconnected = 16,
    endpoint_change = 32
};
enum class EventType { request, connected, received, disconnected, address_changed };
enum class DisconnectReason {
    local,
    remote,
    timeout,
    rejected,
    attempts,
    invalid_protocol,
    peer_not_found,
    resource_limit,
    channel_three_handler_fault, reconnect, peer_to_peer_connection
};
struct Event {
    EventType type;
    NetPeer peer;
    Bytes data{};
    unsigned channel{};
    DeliveryMethod method{DeliveryMethod::unreliable};
    DisconnectReason reason{};
    std::optional<std::pair<std::string, std::uint16_t>> previous_endpoint{};
    // When the event was queued by the receive path. A consumer that polls once per frame uses it
    // to learn how long the packet waited before it was handled.
    std::chrono::steady_clock::time_point queued_at{};
};
struct Settings {
    std::size_t max_peers = 9999, max_pending_requests = 128;
    unsigned channels_count = 4, max_connect_attempts = 10;
    std::chrono::milliseconds reconnect_delay{500}, disconnect_timeout{5000}, update_time{15};
    unsigned mtu_override = 0;
    bool mtu_discovery = false, enable_statistics = false, allow_peer_address_change = false;
    std::size_t max_retained_peers=32768, max_owned_bytes=16u*1024*1024, max_owned_events=8192;
    // Undelivered receive events across all peers. At this level new data packets are dropped
    // before their channel sees them, so reliable senders retransmit and no peer is disconnected.
    std::size_t max_receive_events = 8192;
    // C# Socket.ReceiveFrom reads at most 1432 bytes, including the 10-byte fragment header.
    static constexpr std::size_t max_wire_fragment_body = std::size_t{65535} * (1432 - 10);
    std::size_t max_fragment_bytes = max_wire_fragment_body;
    unsigned max_fragments = 65535;
    std::shared_ptr<IChannelThreeFragmentPolicy> channel_three_policy;
    std::function<std::chrono::steady_clock::time_point()> monotonic_now =
        std::chrono::steady_clock::now;
    std::function<std::chrono::system_clock::time_point()> utc_now = std::chrono::system_clock::now;
    unsigned max_merge_depth = 0; // Zero uses only the enclosing UDP length bound.
    std::size_t max_incomplete_fragment_bytes = 0; // Shared across peers; zero is unlimited.
    std::size_t minimum_incomplete_fragment_budget() const noexcept;
};
struct Statistics {
    std::uint64_t sent{}, received{}, resent{}, bytes_sent{}, bytes_received{}, packet_loss{};
    // Data packets refused because the receive event backlog was full (Settings::max_receive_events).
    std::uint64_t backpressure_drops{};
};
class NetManager {
  public:
    explicit NetManager(Settings settings = {});
    ~NetManager();
    NetManager(const NetManager&) = delete;
    NetManager& operator=(const NetManager&) = delete;
    bool start(std::uint16_t port, bool ipv6 = true);
    void stop();
    std::uint16_t local_port() const;
    std::optional<std::pair<std::string, std::uint16_t>> remote_endpoint(NetPeer peer) const;
    std::optional<NetPeer> connect(const std::string &host, std::uint16_t port,
                                   const std::string &key);
    std::optional<NetPeer> connect(const std::string &host, std::uint16_t port, View connection_data);
    bool accept(NetPeer peer);
    std::optional<NetPeer> accept_peer(NetPeer request);
    std::optional<NetPeer> accept_peer_if_key(const Event &request, const std::string &key);
    bool activate_channel_three(NetPeer peer);
    void purge_channel_three(NetPeer peer);
    bool accept_if_key(const Event &request, const std::string &key);
    bool reject(NetPeer peer, View reason = {});
    bool send(NetPeer peer, View data, unsigned channel, DeliveryMethod method);
    bool disconnect(NetPeer peer, View reason = {});
    void poll_events(const std::function<void(const Event &)> &listener);
    void poll_events_owned(const std::function<void(std::shared_ptr<const Event>)> &listener);
    void trigger_update();
    bool set_update_time(std::chrono::milliseconds interval);
    std::size_t packets_count_in_reliable_queue(NetPeer peer, unsigned channel,
                                                bool ordered = true) const;
    Statistics statistics() const;
    std::optional<int> mtu(NetPeer peer) const;
    std::optional<ConnectionState> connection_state(NetPeer peer) const;
    bool is_connected(NetPeer peer) const;
    std::optional<int> rtt(NetPeer peer) const;

  private:
    friend class ProtocolFixture;
    friend class ReviewFixture;
    struct Impl;
    std::shared_ptr<Impl> impl_;
};
} // namespace seamless::lnl
template<> struct std::hash<seamless::lnl::NetPeer> {
    std::size_t operator()(const seamless::lnl::NetPeer& peer) const noexcept {return peer.hash();}
};
