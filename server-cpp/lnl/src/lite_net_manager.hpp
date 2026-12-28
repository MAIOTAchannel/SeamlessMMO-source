#pragma once
#include "net_peer.hpp"
#include "net_packet_reader.hpp"
#include "connection_request.hpp"
#include "retained_resources.hpp"
#include <condition_variable>
#include <thread>
#include <unordered_map>
#include <netdb.h>
#include <netinet/in.h>
namespace seamless::lnl::port {
struct SocketAddress {
    sockaddr_storage addr{};
    socklen_t length{};
    Bytes serialize() const;
    std::pair<std::string,std::uint16_t> endpoint() const;
    bool operator==(const SocketAddress&) const;
};
struct SocketHash {std::size_t operator()(const SocketAddress&) const;};
struct PublicPeerRecord {
    RetentionBudget::Lease slot;
    std::atomic<std::uint32_t> id{UINT32_MAX};
    std::atomic<std::uint32_t> policy_key{0};
    std::uint64_t generation;
    std::weak_ptr<void> manager;
    std::atomic<ConnectionState> state{}; // Zero means no transport peer was assigned.
    std::optional<int> mtu,rtt;
    SocketAddress address;
    std::atomic<bool> receive_failed{};
    // Senders atomically promote this weak reference before enqueueing outbound data. The
    // manager clears it before erasing routing indexes, so a retained public NetPeer cannot
    // dereference a freed transport peer or keep one alive through a record/listener cycle.
    std::atomic<std::weak_ptr<NetPeerData>> transport{};
};
struct PeerAccess {
    static NetPeer wrap(std::shared_ptr<PublicPeerRecord> p) {
        NetPeer handle;handle.record_=std::move(p);return handle;
    }
    static auto& record(const NetPeer& handle) {return handle.record_;}
};
}
namespace seamless::lnl {
struct NetManager::Impl : std::enable_shared_from_this<Impl> {
    using Address=port::SocketAddress;
    using Packet=port::Packet;
    using TransportPeer=port::NetPeerData;
    struct ReaderSlot final : port::ReaderManager {
        Impl& manager; NetPeer handle; port::NetPacketReader reader;
        explicit ReaderSlot(Impl& m):manager(m),reader(*this) {}
        bool release_completion(port::NetPacket&) noexcept override;
        void mark_receive_failed(const std::shared_ptr<void>&) noexcept override;
        void disconnect_invalid_protocol(const std::shared_ptr<void>&) override;
        void recycle_packet(Packet p) noexcept override {manager.pool.recycle(std::move(p));}
        void recycle_event() noexcept override {}
    };
    std::vector<std::unique_ptr<ReaderSlot>> idle_readers;
    struct PeerLink {NetPeer handle;std::shared_ptr<PeerLink> next;std::weak_ptr<PeerLink> previous;};
    std::shared_ptr<PeerLink> head;
    struct Live {NetPeer handle;std::shared_ptr<TransportPeer> peer;bool disconnect_notified{}, counted{},slot{};std::shared_ptr<PeerLink> link;std::uint64_t outbound_route_serial{};};
    struct Pending {NetPeer handle;std::shared_ptr<port::ConnectionRequest> request;};
    struct Queued {Event event;Packet packet;std::size_t offset{};std::optional<Address> new_address;std::uint64_t serial{};};
    explicit Impl(Settings config):settings(std::move(config)),records(settings.max_retained_peers),bodies(settings.max_owned_bytes,settings.max_owned_events) {}
    Settings settings;
    std::shared_ptr<port::FragmentStorage> fragment_storage=std::make_shared<port::FragmentStorage>(settings.max_incomplete_fragment_bytes);
    Statistics stats;
    mutable std::mutex stats_mutex;
    std::mutex lifecycle;std::recursive_mutex dispatch;
    std::recursive_mutex lock;
    std::mutex wake_mutex;
    std::condition_variable wake;
    std::atomic<bool> running{};
    bool triggered{};
    int fd=-1,family=AF_INET;
    std::uint16_t port_number{};
    std::thread receiver,logic;
    port::NetPacketPool pool;
    std::function<int(const Address&,const port::NetPacket&)> test_transport;
    std::function<Packet(std::size_t)> test_completed_allocator;
    enum class RequestPublication { endpoint_index, event };
    std::function<void(RequestPublication)> test_request_publication;
    port::RetentionBudget records{32768};
    port::OwnedBodies bodies;
    std::uint64_t generation{};
    std::uint32_t next_id{};
    // Tests can exhaust a private counter without consuming the process-wide key space.
    std::atomic<std::uint64_t>* test_policy_keys{};
    std::deque<std::uint32_t> freed_ids;
    std::unordered_map<NetPeer,Live> peers;
    std::unordered_map<Address,NetPeer,port::SocketHash> endpoints;
    std::unordered_map<NetPeer,Pending> pending;
    std::unordered_map<Address,NetPeer,port::SocketHash> request_endpoints;
    std::unordered_map<std::uint32_t,NetPeer> by_id;
    // The peer/index lock intentionally does not protect event delivery. Producers append to
    // events; PollEvents transfers to dispatch_events under this short lock before callbacks.
    std::mutex events_mutex;
    std::deque<Queued> events,dispatch_events;
    std::size_t receive_events{},event_bytes{},live_count{},admitted{};
    std::uint64_t serial{},event_epoch{};
    std::optional<NetPeer> allocate(const Address&,bool pending_request=false);
    bool assign_identity(NetPeer);
    std::shared_ptr<TransportPeer> find(NetPeer) const;
    std::shared_ptr<TransportPeer> find_transport(const NetPeer&) const;
    void synchronize(NetPeer);
    int send_raw(const Address&,const port::NetPacket&);
    void receive(const Address&,Packet);
    void update(float);
    std::atomic<unsigned> receive_turn{};
    void update_one(NetPeer,float);
    void update_locked(float,std::unique_lock<std::recursive_mutex>&);
    void create_request(const Address&,port::NetConnectRequestPacket);
    bool solve(NetPeer,port::ConnectionRequestResult,const port::NetConnectRequestPacket&,View);
    std::shared_ptr<TransportPeer> add_peer(NetPeer,std::unique_ptr<port::LiteNetPeer>,bool rejected=false);
    void remove_peer(NetPeer);
    bool disconnect_peer(NetPeer,DisconnectReason,bool,View={},View={});
    void enqueue(Event,Packet={},std::size_t offset=0,std::optional<Address> next={});
    void recycle(Queued&);
    void purge(NetPeer,ReleaseReason);
    void poll(const std::function<void(const Event&)>*,const std::function<void(std::shared_ptr<const Event>)>*);
    bool start(std::uint16_t,bool);
    void stop();
    void run_receive();
    void run_logic();
};
}
