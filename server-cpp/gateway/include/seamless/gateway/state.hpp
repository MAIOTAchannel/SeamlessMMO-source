#pragma once
#include <seamless/common/auth_token.hpp>
#include <seamless/lnl/net_manager.hpp>
#include "text.hpp"
#include <array>
#include <atomic>
#include <compare>
#include <deque>
#include <map>
#include <seamless/common/dotnet_dictionary.hpp>
#include <algorithm>
#include <memory>
#include <ranges>

namespace seamless::netpacket::packets {
struct NpcTransferPacket;
}
namespace seamless::gateway {
enum class SocketSide { client, zone };
struct PeerKey {
    SocketSide side{};
    lnl::NetPeer peer{};
    std::uint64_t incarnation{};
    auto operator<=>(const PeerKey &) const = default;
};
struct SessionKey {
    std::string session_id, auth_session_id, user_id;
};
struct ZoneKey {
    std::int32_t runtime_id{};
    std::string manager_id;
    std::int64_t generation{};
};
struct QueryFence {
    std::int64_t owner_fencing_token{};
    std::int32_t query_version{};
};
inline constexpr common::AuthTime minimum_utc{common::AuthTime::duration{-621355968000000000LL}};
struct Clock {
    virtual ~Clock() = default;
    virtual common::AuthTime utc() const = 0;
    virtual std::chrono::steady_clock::time_point monotonic() const = 0;
};
struct Entropy {
    virtual ~Entropy() = default;
    virtual void fill(std::span<std::byte> bytes) = 0;
};
struct RemoteProgressConsumer;
struct RecoveryPlacementHint;
struct PlayerSnapshot;
struct RemoteGuildConsumer;
struct RemoteGuildSnapshot;
struct RemoteGuildPostCommand;
struct RemoteFriendConsumer;
struct FriendSnapshot;
struct ZoneCoordinateFrame {
    double origin_x{}, origin_y{}, origin_z{};
};
enum class RemoteBatchSequenceExhaustionState {
    none,
    awaiting_command_terminal,
    awaiting_invalidation_ack,
    retiring
};
struct GatewaySession {
    std::string session_id{};                                                      // session
    std::string user_id{};                                                         // session
    std::string display_name{};                                                    // session
    PeerKey client_peer{};                                                         // session
    bool is_development_token_session{};                                           // session
    std::int32_t current_zone_id{};                                                // placement
    std::int64_t ownership_fencing_token{};                                        // session
    std::int32_t last_zone_query_version{};                                        // placement
    std::int64_t zone_reservation_owner_fencing_token{};                           // placement
    std::int64_t zone_reservation_query_version{};                                 // placement
    std::optional<PeerKey> zone_peer{};                                            // placement
    std::string current_zone_name{};                                               // placement
    std::string current_zone_manager_id{};                                         // placement
    bool is_transfer_pending{};                                                    // transfer
    common::AuthTime last_transfer_utc{minimum_utc};                               // transfer
    std::optional<PeerKey> prewarm_zone_peer{};                                    // placement
    std::int32_t prewarm_zone_id{-1};                                              // placement
    std::string prewarm_zone_name{};                                               // placement
    std::optional<PeerKey> pending_transfer_zone_peer{};                           // transfer
    std::int32_t pending_transfer_zone_id{-1};                                     // transfer
    std::string pending_transfer_zone_name{};                                      // transfer
    common::AuthTime pending_transfer_started_utc{minimum_utc};                    // transfer
    std::int32_t next_transfer_sequence{};                                         // transfer
    std::int32_t current_transfer_sequence{};                                      // transfer
    bool is_initial_zone_ready{};                                                  // placement
    bool is_initial_full_sync_sent{};                                              // session
    bool is_initial_adventure_permit_issued{};                                     // session
    std::int32_t pending_transfer_sequence{};                                      // transfer
    std::int64_t transfer_start_time_ticks{};                                      // transfer
    std::int64_t recovery_start_time_ticks{};                                      // recovery
    bool is_recovering{};                                                          // recovery
    std::string recovery_zone_name{};                                              // recovery
    common::AuthTime recovery_next_attempt_utc{minimum_utc};                       // recovery
    common::AuthTime recovery_attempt_started_utc{minimum_utc};                    // recovery
    std::int32_t recovery_retry_count{};                                           // recovery
    std::int32_t recovery_generation{};                                            // recovery
    std::string recovery_attempt_zone_manager_id{};                                // recovery
    common::AuthTime recovery_disconnect_utc{minimum_utc};                         // recovery
    common::DotnetDictionary<std::string, common::AuthTime> recovery_excluded_zone_manager_ids{}; // recovery
    std::optional<PeerKey> retiring_zone_peer{};                                   // transfer
    common::AuthTime retiring_zone_until_utc{minimum_utc};                         // transfer
    std::vector<lnl::Bytes> pending_transfer_payloads{};                           // transfer
    bool is_awaiting_zone_binding_acknowledgement{};                               // transport
    std::int32_t pending_zone_binding_zone_id{-1};                                 // transport
    std::string pending_zone_binding_boot_lifecycle_id{};                          // transport
    std::string pending_zone_binding_nonce{};                                      // transport
    std::string current_zone_binding_nonce{};                                      // transport
    common::AuthTime pending_zone_binding_deadline_utc{minimum_utc};               // transport
    bool is_pending_progress_save{};                                               // progress
    std::uint32_t movement_snapshot_fence{};                                       // session
    std::deque<lnl::Bytes> pending_control_packets{};                              // session
    std::optional<std::chrono::steady_clock::time_point> progress_poll_failure_started{};
    std::int64_t progress_poll_failure_generation{};
    std::int64_t remote_attempt_generation{};                                      // progress
    std::shared_ptr<const RemoteProgressConsumer> remote_progress_consumer{};      // progress
    std::shared_ptr<const RecoveryPlacementHint> remote_recovery_placement_hint{}; // progress
    std::shared_ptr<const PlayerSnapshot> remote_progress_snapshot{};              // progress
    std::int64_t remote_command_epoch{};                                           // progress
    std::int64_t remote_next_sequence{};                                           // progress
    std::int64_t remote_batch_sequence{};                                          // progress
    RemoteBatchSequenceExhaustionState remote_batch_sequence_exhaustion{};         // progress
    bool remote_batch_sequence_exhausted() const {
        return remote_batch_sequence_exhaustion != RemoteBatchSequenceExhaustionState::none;
    }
    std::int32_t remote_current_health{-1};                                    // progress
    std::int32_t remote_maximum_health{};                                      // progress
    common::AuthTime remote_next_invalidation_poll_utc{minimum_utc};           // progress
    std::int32_t remote_initial_zone_id{-1};                                   // progress
    std::string remote_initial_zone_name{};                                    // progress
    std::shared_ptr<const RemoteGuildConsumer> remote_guild_consumer{};        // social
    std::shared_ptr<const RemoteGuildSnapshot> remote_guild_snapshot{};        // social
    std::shared_ptr<const RemoteGuildPostCommand> remote_guild_post_command{}; // social
    std::int64_t remote_guild_read_generation{};                               // social
    std::int64_t remote_guild_batch_sequence{};                                // social
    std::shared_ptr<const RemoteFriendConsumer> remote_friend_consumer{};      // social
    std::shared_ptr<const FriendSnapshot> remote_friend_snapshot{};            // social
    std::int64_t remote_friend_batch_sequence{};                               // social
    std::string auth_session_id;                                               // session
    common::AuthTime ownership_renew_due_utc{minimum_utc};                     // session
    common::AuthTime ownership_renew_urgent_utc{minimum_utc};                  // session
};
struct ZoneConnection {
    std::int32_t zone_id{};                             // placement
    std::string zone_manager_id{};                      // placement
    std::int64_t zone_generation{};                     // placement
    std::string zone_name{};                            // placement
    bool is_adventure_mode{};                           // placement
    std::string boot_lifecycle_id{};                    // placement
    ZoneCoordinateFrame coordinate_frame{};             // placement
    PeerKey peer{};                                     // placement
    std::int64_t connection_attempt{};                  // placement
    std::array<std::byte, 16> registration_reference{}; // placement
    std::int64_t host_generation{};                     // placement
    std::atomic_bool registration_is_current{};         // placement
};

using Endpoint = std::pair<std::string, std::uint16_t>;
struct IndexHash {
    template<class K> std::size_t operator()(const K &key) const { return std::hash<K>{}(key); }
    std::size_t operator()(PeerKey key) const {
        return std::hash<std::uint64_t>{}(key.incarnation) ^ (std::hash<lnl::NetPeer>{}(key.peer) << 1) ^ std::size_t(key.side);
    }
    std::size_t operator()(const Endpoint &key) const { return std::hash<std::string>{}(key.first) ^ key.second; }
};
// Managed slots determine enumeration order. Row pointees retain stable identity.
template <class Key, class Value> class OrderedIndex {
    common::DotnetDictionary<Key, Value, common::DotnetRuntime::net10, IndexHash> rows_;
  public:
    OrderedIndex() = default;
    OrderedIndex(const OrderedIndex &) = delete;
    template<class K> Value get(const K &key) const {
        Value value{};
        rows_.try_get_value(Key(key), value);
        return value;
    }
    void set(const Key &key, Value value) { rows_.insert_or_assign(key, std::move(value)); }
    template<class K> void erase(const K &key) { rows_.remove(Key(key)); }
    const OrderedIndex &rows() const { return *this; }
    auto begin() const { return rows_.begin(); }
    auto end() const { return rows_.end(); }
    std::size_t size() const { return rows_.count(); }
};
struct ActiveAdmissionSnapshot;
struct RemoteGameplayBinding {
    std::int32_t entity_id;
    std::shared_ptr<const ActiveAdmissionSnapshot> admission;
    std::int32_t previous_entity_id{-1};
    std::string previous_transfer_id;
};
class SessionTable {
    using Session = std::shared_ptr<GatewaySession>;
    OrderedIndex<std::string, Session> ids_;
    OrderedIndex<PeerKey, Session> clients_;
    // ids_ in enumeration order. Walking ids_ itself copies every key. Emptied by each change of ids_, so that it
    // never keeps a removed session alive.
    mutable std::vector<Session> ordered_;
    void erase_id(std::string_view id) {
        ordered_.clear();
        ids_.erase(id);
    }

  public:
    std::map<std::string, RemoteGameplayBinding, std::less<>> gameplay_bindings; // transport, keyed by session ID
    void register_id(Session s) {
        ordered_.clear();
        ids_.set(s->session_id, s);
    }
    void register_client(Session s) { clients_.set(s->client_peer, s); }
    void publish_session(Session s) {
        register_id(s);
        register_client(s);
    }
    GatewaySession *insert(GatewaySession s) {
        if (find_by_id(s.session_id) || find_by_client(s.client_peer))
            return nullptr;
        auto session = std::make_shared<GatewaySession>(std::move(s));
        publish_session(session);
        return session.get();
    }
    std::shared_ptr<GatewaySession> retain_by_id(std::string_view id) const { return ids_.get(id); }
    std::shared_ptr<GatewaySession> retain_by_client(PeerKey peer) const {
        return clients_.get(peer);
    }
    GatewaySession *find_by_id(std::string_view id) const { return ids_.get(id).get(); }
    GatewaySession *find_by_client(PeerKey peer) const {
        return clients_.get(peer).get();
    }
    bool unregister_id(std::string_view id) {
        if (!find_by_id(id))
            return false;
        gameplay_bindings.erase(std::string(id));
        erase_id(id);
        return true;
    }
    bool unregister_id(std::string_view id, const GatewaySession *expected) {
        if (!expected || find_by_id(id) != expected)
            return false;
        gameplay_bindings.erase(std::string(id));
        erase_id(id);
        return true;
    }
    void erase_client(PeerKey peer) { clients_.erase(peer); }
    void erase(PeerKey peer) {
        if (auto s = find_by_client(peer))
            unregister_id(s->session_id, s);
        erase_client(peer);
    }
    std::size_t client_count() const { return clients_.size(); }
  private:
    static auto snapshot_of(const auto &index) {
        std::vector<Session> snapshot;
        snapshot.reserve(index.size());
        for (const auto &row : index.rows())
            snapshot.push_back(row.second);
        return std::views::all(std::move(snapshot)) |
               std::views::transform([](const Session &s) -> GatewaySession & { return *s; });
    }
  public:
    // The sessions that match, in entries() order. Allocates nothing when none does and no session came or went
    // since the last call, for stages that run on every loop turn. The caller may add and remove sessions while it walks the result, but wanted may not.
    template<class F> std::vector<Session> select(F wanted) const {
        std::vector<Session> result;
        if (ordered_.empty())
            for (const auto &row : ids_) ordered_.push_back(row.second);
        for (const auto &session : ordered_)
            if (wanted(static_cast<const GatewaySession &>(*session))) result.push_back(session);
        return result;
    }
    auto entries() const { return snapshot_of(ids_); }
    auto entries_by_client() const { return snapshot_of(clients_); }
    template<class F> void for_each_by_id(F visit) const {
        for (const auto &row : ids_) visit(*row.second);
    }
    template<class F> void for_each_by_client(F visit) const {
        for (const auto &row : clients_) visit(*row.second);
    }
};
class ZoneTable {
    using Zone = std::shared_ptr<ZoneConnection>;
    OrderedIndex<int, Zone> ids_;
    OrderedIndex<std::string, Zone> names_, managers_;
    OrderedIndex<PeerKey, Zone> peers_;
    OrderedIndex<Endpoint, Zone> addresses_;
    std::map<PeerKey, Endpoint> last_address_;
    template<class Index, class F> static void visit_zones(const Index &index, F &visit) {
        for (const auto &row : index) visit(static_cast<const ZoneConnection &>(*row.second));
    }
    static bool named(const std::string &name) { return !dotnet_is_null_or_whitespace(name); }

  public:
    template<class F> void for_each_by_id(F visit) const { visit_zones(ids_, visit); }
    template<class F> void for_each_by_manager(F visit) const { visit_zones(managers_, visit); }
    template<class F> void for_each_by_address(F visit) const { visit_zones(addresses_, visit); }
    template<class F> void for_each_by_peer(F visit) const { visit_zones(peers_, visit); }
    template<class F> void for_each_by_name(F visit) const { visit_zones(names_, visit); }
    std::vector<PeerKey> peer_keys() const {
        std::vector<PeerKey> result;
        result.reserve(peers_.size());
        for (const auto &row : peers_) result.push_back(row.first);
        return result;
    }
    std::map<Endpoint, PeerKey> pending;
    std::size_t size() const { return ids_.rows().size(); }
    ~ZoneTable() {
        for (const auto &row : peers_.rows())
            row.second->registration_is_current = false;
    }
    std::shared_ptr<const ZoneConnection> retain_by_peer(PeerKey peer) const { return peers_.get(peer); }
    std::shared_ptr<const ZoneConnection> retain_by_id(int id) const { return ids_.get(id); }
    std::shared_ptr<const ZoneConnection> retain_by_manager(std::string_view id) const { return managers_.get(id); }
    std::shared_ptr<const ZoneConnection> retain_by_name(std::string_view name) const { return names_.get(name); }
    std::shared_ptr<const ZoneConnection> retain_by_address(const Endpoint &addr) const { return addresses_.get(addr); }
    ZoneConnection *find_by_id(int id) const { return ids_.get(id).get(); }
    ZoneConnection *find_by_name(std::string_view n) const { return names_.get(n).get(); }
    ZoneConnection *find_by_manager(std::string_view n) const { return managers_.get(n).get(); }
    ZoneConnection *find_by_peer(PeerKey p) const { return peers_.get(p).get(); }
    ZoneConnection *find_by_address(const Endpoint &e) const { return addresses_.get(e).get(); }
    ZoneConnection *cache_name_from_address(const std::string &name, const Endpoint &addr) {
        auto zone = addresses_.get(addr);
        if (zone)
            names_.set(name, zone);
        return zone.get();
    }
    void publish_registration(const Endpoint &addr, Zone z,
                              const std::function<void(PeerKey)> &invalidate_capability = {}) {
        if (!z)
            throw std::invalid_argument("Missing zone registration");
        for (auto old : {ids_.get(z->zone_id), managers_.get(z->zone_manager_id), peers_.get(z->peer)}) {
            if (!old)
                continue;
            if (invalidate_capability)
                invalidate_capability(old->peer);
            old->registration_is_current = false;
        }
        ids_.set(z->zone_id, z);
        if (named(z->zone_name))
            names_.set(z->zone_name, z);
        if (named(z->zone_manager_id))
            managers_.set(z->zone_manager_id, z);
        peers_.set(z->peer, z);
        addresses_.set(addr, z);
        last_address_[z->peer] = addr;
        pending.erase(addr);
        z->registration_is_current = true;
    }
    bool insert(Endpoint addr, Zone z) {
        if (!z || find_by_peer(z->peer) || find_by_manager(z->zone_manager_id) || find_by_id(z->zone_id) ||
            find_by_address(addr))
            return false;
        publish_registration(addr, std::move(z));
        return true;
    }
    void erase(PeerKey peer, const Endpoint &endpoint) {
        auto indexed = peers_.get(peer);
        if (!indexed)
            return;
        indexed->registration_is_current = false;
        peers_.erase(peer);
        Zone removed = ids_.get(indexed->zone_id);
        if (removed && removed->peer == peer)
            ids_.erase(indexed->zone_id);
        else {
            removed.reset();
            for (const auto &row : addresses_.rows())
                if (row.second->peer == peer) {
                    removed = row.second;
                    break;
                }
        }
        if (removed) {
            auto name = names_.get(removed->zone_name);
            if (name && name->peer == peer)
                names_.erase(removed->zone_name);
            if (managers_.get(removed->zone_manager_id) == removed)
                managers_.erase(removed->zone_manager_id);
        }
        auto address = addresses_.get(endpoint);
        if (address && (removed ? address == removed : address->peer == peer))
            addresses_.erase(endpoint);
        last_address_.erase(peer);
    }
    void erase(PeerKey peer) {
        if (auto it = last_address_.find(peer); it != last_address_.end())
            erase(peer, it->second);
    }
};
struct PendingJoin {
    SessionKey session;
    bool initial{}, prewarm{}, recovery{};
    // A drain wave from a stopping zone (target is its own zone name): with nowhere to move the player,
    // log them out normally while the zone can still retire the placement.
    bool drain_logout{};
    std::array<float, 3> spawn{}, velocity{};
    int recovery_generation{};
    std::vector<std::string> failed_manager_ids;
    std::int64_t session_generation{}, owner_fencing_token{};
    std::optional<ZoneCoordinateFrame> source_frame;
    // C#（GatewayServer.cs:5669-5670, 9726-9736）は ID や世代に加えて、元の Session オブジェクトの同一性も検査する。
    // 照会の時点で弱参照を捕捉し、完了の適用と handoff で照合する。
    std::weak_ptr<GatewaySession> session_reference{};
};
struct PendingNpcRelay {
    std::shared_ptr<const netpacket::packets::NpcTransferPacket> packet;
    ZoneCoordinateFrame source_frame;
};
struct PendingRoutes {
    std::map<PeerKey, std::deque<PendingJoin>> handoffs;
    std::map<PeerKey, std::deque<PendingNpcRelay>> npc_relays;
    std::map<std::string, QueryFence, std::less<>> queries;
    bool is_current(const SessionKey &key, QueryFence expected) const {
        auto it = queries.find(key.session_id);
        return it != queries.end() && it->second.owner_fencing_token == expected.owner_fencing_token &&
               it->second.query_version == expected.query_version;
    }
};
class PeerManager {
    using Links = common::DotnetHashSet<PeerKey, common::DotnetRuntime::net10, IndexHash>;
    // Outer dictionaries are lookup-only. Each peer has an independent managed slot order.
    std::map<PeerKey, Links> destinations_, sources_;
    static void remove(std::map<PeerKey, Links> &index, PeerKey from, PeerKey to) {
        if (auto it = index.find(from); it != index.end()) {
            it->second.remove(to);
            if (!it->second.count()) index.erase(it);
        }
    }
  public:
    void link(PeerKey client, PeerKey zone) {
        auto &links = destinations_[client];
        if (links.count() >= 4 && !links.contains(zone)) return;
        links.add(zone);
        sources_[zone].add(client);
    }
    void unlink(PeerKey client, PeerKey zone) {
        remove(destinations_, client, zone);
        remove(sources_, zone, client);
    }
    void unlink_all(PeerKey key) {
        for (auto other : peers(key)) {
            unlink(key, other);
            unlink(other, key);
        }
    }
    std::vector<PeerKey> peers(PeerKey key) const {
        std::vector<PeerKey> result;
        for (auto index : {&destinations_, &sources_})
            if (auto it = index->find(key); it != index->end())
                for (auto peer : it->second)
                    result.push_back(peer);
        return result;
    }
    bool contains(PeerKey from, PeerKey to) const {
        for (auto index : {&destinations_, &sources_})
            if (auto it = index->find(from); it != index->end() && it->second.contains(to)) return true;
        return false;
    }
};
} // namespace seamless::gateway
