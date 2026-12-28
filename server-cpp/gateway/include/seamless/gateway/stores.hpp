#pragma once
#include "state.hpp"
#include "stores_social.hpp"
#include "stores_topology.hpp"
#include <atomic>
#include <stdexcept>

namespace seamless::gateway {
class Ports;
struct GatewayMetrics;
using StoreTime = common::AuthTime;
using StoreDuration = StoreTime::duration;

struct TargetedForwardingOptions {
    int max_stream_length{10000};
    int max_payload_bytes{64 * 1024};
    std::optional<StoreDuration> max_age, pending_idle, dedupe_ttl;
    StoreDuration effective_max_age() const { return max_age.value_or(std::chrono::seconds(30)); }
    StoreDuration effective_pending_idle() const { return pending_idle.value_or(std::chrono::seconds(5)); }
    StoreDuration effective_dedupe_ttl() const { return dedupe_ttl.value_or(std::chrono::minutes(10)); }
};
struct TargetedForwardEnvelopeValidator {
    static bool is_valid(const TargetedForwardEnvelope &, std::string_view target_gateway_id, StoreTime now,
                         const TargetedForwardingOptions &options = {});
    static void validate_for_publish(const TargetedForwardEnvelope &, StoreTime now,
                                     const TargetedForwardingOptions &options = {});
};
std::shared_ptr<ITargetedForwardPublisher> make_redis_targeted_forward_publisher(
    const std::string &connection, const std::string &prefix, const TargetedForwardingOptions &options = {});
std::shared_ptr<ITargetedForwardConsumer> make_redis_targeted_forward_consumer(
    const std::string &connection, const std::string &prefix, const std::string &target_gateway_id,
    const std::string &consumer_name, const TargetedForwardingOptions &options = {});

// A Redis error reply to an application command (StackExchange.Redis.RedisServerException).
class StoreRedisServerError final : public std::runtime_error {
    std::string code_;

  public:
    explicit StoreRedisServerError(std::string code)
        : std::runtime_error("Redis rejected command"), code_(std::move(code)) {}
    const std::string &code() const noexcept { return code_; }
};

// ConnectionMultiplexer distinguishes a missing physical connection from a sent command timing out.
// Either one counts here, so that the stop sequence also notices errors that a caller handled.
inline std::atomic<std::uint64_t> store_redis_outages{};
class StoreRedisConnectionError final : public std::runtime_error {
  public:
    explicit StoreRedisConnectionError(const std::string &message) : std::runtime_error(message) { ++store_redis_outages; }
};
class StoreRedisTimeout final : public std::runtime_error {
  public:
    explicit StoreRedisTimeout(const std::string &message) : std::runtime_error(message) { ++store_redis_outages; }
};

struct StoreRetry {
    static constexpr int max_attempts = 8;
};

enum class SessionOwnershipStatus { unknown, owned_by_self, owned_by_other };
struct SessionOwnership {
    std::string session_id, gateway_id;
    std::int32_t zone_id{};
    StoreTime lease_expires_utc{minimum_utc};
    std::int64_t fencing_token{};
    bool is_lease_expired(StoreTime now) const { return now > lease_expires_utc; }
};
struct SessionOwnershipLookup {
    SessionOwnershipStatus status{};
    SessionOwnership ownership;
};
struct ISessionOwnershipStore {
    virtual ~ISessionOwnershipStore() = default;
    virtual bool try_acquire(std::string_view session, std::string_view gateway, int zone, StoreTime now,
                             StoreDuration lease, SessionOwnership &ownership) = 0;
    virtual bool try_renew(std::string_view session, std::string_view gateway, std::int64_t fence, int zone,
                           StoreTime now, StoreDuration lease, SessionOwnership &ownership) = 0;
    virtual bool try_renew_preserving_zone(std::string_view session, std::string_view gateway, std::int64_t fence,
                                           StoreTime now, StoreDuration lease, SessionOwnership &ownership) = 0;
    virtual SessionOwnershipLookup lookup(std::string_view session, std::string_view gateway, StoreTime now) = 0;
    virtual bool try_release(std::string_view session, std::string_view gateway, std::int64_t fence) = 0;
    virtual std::vector<SessionOwnership> list_owned_by(std::string_view gateway, StoreTime now) = 0;
};

struct PlayerPresence {
    std::string user_id, session_id, gateway_id;
    std::int64_t fencing_token{};
    std::string zone_manager_id, zone_name;
    int current_health{}, max_health{}, current_mana{}, max_mana{}, character_class{};
    StoreTime expires_utc{minimum_utc};
};
struct IPlayerPresenceStore {
    virtual ~IPlayerPresenceStore() = default;
    virtual bool try_upsert(const PlayerPresence &, StoreTime now, StoreDuration ttl) = 0;
    virtual bool try_remove(std::string_view user, std::string_view session, std::string_view gateway,
                            std::int64_t fence) = 0;
    virtual bool try_get(std::string_view user, StoreTime now, PlayerPresence &presence) = 0;
    virtual std::vector<PlayerPresence> list_live(StoreTime now) = 0;
};
struct IChatRateLimitStore {
    virtual ~IChatRateLimitStore() = default;
    virtual bool try_consume(std::string_view user, StoreTime now, StoreDuration window, int max_messages) = 0;
};
struct IChatRateLimitCleanup {
    virtual ~IChatRateLimitCleanup() = default;
    virtual void forget(std::string_view user) = 0;
};
struct ISessionDirectory {
    virtual ~ISessionDirectory() = default;
    virtual GatewaySession *try_get_session(std::string_view id) = 0;
    virtual void register_session(GatewaySession &session) = 0;
    virtual bool unregister(std::string_view id) = 0;
    virtual bool try_unregister(std::string_view id, GatewaySession &expected) = 0;
    virtual std::vector<GatewaySession *> all_sessions() = 0;
};
class Stores {
  public:
    std::shared_ptr<ISessionDirectory> sessions;
    std::shared_ptr<ISessionOwnershipStore> session_owners;
    std::shared_ptr<IPlayerPresenceStore> player_presence;
    std::shared_ptr<IChatRateLimitStore> chat_rate_limits;
    std::shared_ptr<IPartyStore> party_store;
    std::shared_ptr<IGuildStore> guild_store;
    bool local_guild_authority{}; // Membership and invitations both belong to this process.
    std::shared_ptr<IGuildInviteStore> guild_invite_store;
    std::shared_ptr<IRealtimeMessageBus> realtime_bus;
    std::shared_ptr<IGuildRealtimeBus> guild_realtime_bus;
    std::shared_ptr<IPartyRealtimeBus> party_realtime_bus;
    std::shared_ptr<ITargetedForwardPublisher> targeted_forward_publisher;
    std::shared_ptr<ITargetedForwardConsumer> targeted_forward_consumer;
    std::shared_ptr<IGhostTopology> ghost_topology;
    std::shared_ptr<IGatewayZoneEpochStore> zone_epochs;
};
Stores &stores(Ports &);
std::shared_ptr<Stores> make_in_memory_stores();
std::shared_ptr<Stores> make_redis_stores(const std::string &connection, const std::string &prefix,
                                          const std::string &gateway = "gateway", GatewayMetrics *metrics = nullptr);
void install_stores(Ports &, std::shared_ptr<Stores>);
void register_stores(Ports &);
} // namespace seamless::gateway

