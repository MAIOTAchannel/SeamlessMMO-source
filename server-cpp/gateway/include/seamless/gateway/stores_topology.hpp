#pragma once
#include "state.hpp"
#include <functional>

namespace seamless::gateway {
enum class TargetedForwardKind { reliable_gameplay, movement_latest };
enum class TargetedForwardDisposition { accept, reject, retry };
struct TargetedForwardEnvelope {
    std::string message_id, source_gateway_id, target_gateway_id, session_id;
    std::int64_t target_ownership_fencing_token{};
    int source_zone_id{};
    std::int64_t transfer_sequence{};
    TargetedForwardKind kind{};
    std::vector<std::uint8_t> payload;
    common::AuthTime created_utc{minimum_utc};
};
struct ITargetedForwardPublisher {
    virtual ~ITargetedForwardPublisher() = default;
    virtual std::string publish(const TargetedForwardEnvelope &, common::AuthTime now) = 0;
};
struct ITargetedForwardConsumer {
    using Sink = std::function<TargetedForwardDisposition(const TargetedForwardEnvelope &)>;
    virtual ~ITargetedForwardConsumer() = default;
    virtual int drain(int max_items, common::AuthTime now, const Sink &preflight, const Sink &sink) = 0;
    int drain(int max_items, common::AuthTime now, const Sink &sink) {
        return drain(max_items, now, [](const auto &) { return TargetedForwardDisposition::accept; }, sink);
    }
};
enum class GhostLeaseRole { relay, delivery };
enum class GhostEnvelopeKind { update, remove, snapshot_begin, snapshot_end, snapshot_request };
struct GhostZoneEpoch {
    int zone_id{};
    std::string zone_manager_id;
    std::int64_t generation{};
};
struct GhostRuntimeZoneTopologyEntry {
    GhostZoneEpoch zone;
    std::string zone_name, ip;
    int port{};
    common::AuthTime expires_utc{minimum_utc};
};
struct IGatewayZoneEpochStore {
    virtual ~IGatewayZoneEpochStore() = default;
    virtual bool try_resolve(int zone_id, std::string_view manager, std::string_view name, common::AuthTime now,
                             GhostRuntimeZoneTopologyEntry &entry) = 0;
};
struct GhostTopologyLease {
    GhostLeaseRole role{};
    GhostZoneEpoch zone;
    std::string gateway_id;
    std::int64_t fencing_token{};
    common::AuthTime expires_utc{minimum_utc};
};
struct GhostBusEnvelope {
    std::string message_id;
    GhostEnvelopeKind kind{};
    std::string source_gateway_id;
    int source_zone_id{};
    std::string source_zone_manager_id;
    std::int64_t source_zone_generation{}, source_relay_fence{};
    int target_zone_id{};
    std::string target_zone_manager_id;
    std::int64_t target_zone_generation{}, target_delivery_fence{};
    std::uint64_t stream_generation{}, stream_sequence{};
    std::vector<std::uint8_t> payload;
    common::AuthTime created_utc{minimum_utc}, expires_utc{};
};
struct StoreStreamEntry {
    std::string id;
    std::vector<std::pair<std::string, std::string>> values;
};
std::optional<GhostBusEnvelope> parse_ghost_stream_entry(const StoreStreamEntry &entry);
struct GatewayAnnouncement {
    common::AuthTime store_time; // The clock shared by every Gateway: TIME of the Redis server.
    std::vector<std::string> others;
};
struct IGhostTopology {
    virtual ~IGhostTopology() = default;
    virtual std::optional<GhostTopologyLease> try_acquire(GhostLeaseRole, const GhostZoneEpoch &,
                                                          std::string_view gateway, common::AuthTime::duration ttl) = 0;
    virtual std::optional<GhostTopologyLease> try_renew(const GhostTopologyLease &, common::AuthTime::duration ttl) = 0;
    virtual bool try_release(const GhostTopologyLease &) = 0;
    virtual bool try_get_lease(GhostLeaseRole, int zone_id, GhostTopologyLease &lease) = 0;
    virtual std::string publish(const GhostBusEnvelope &) = 0;
    virtual std::vector<bool> publish_batch(const std::vector<GhostBusEnvelope> &) = 0;
    virtual bool try_publish_snapshot_request(const GhostBusEnvelope &, const GhostTopologyLease &,
                                              common::AuthTime::duration backoff) = 0;
    virtual std::vector<StoreStreamEntry> read(int target_zone_id, std::string_view after, int count) = 0;
    virtual bool has_gameplay_history(int target_zone_id) = 0;
    virtual std::vector<int> get_known_targets(int source_zone_id) = 0;
    virtual std::vector<StoreStreamEntry> read_control(int source_zone_id, std::string_view after, int count) = 0;
    // Marks a Gateway process as running for ttl and returns the other running ones. A C# Gateway never appears.
    virtual GatewayAnnouncement announce_gateway(std::string_view /*instance*/, common::AuthTime::duration /*ttl*/) {
        return {std::chrono::time_point_cast<common::AuthTime::duration>(std::chrono::system_clock::now()), {}};
    }
    virtual void retire_gateway(std::string_view /*instance*/) {}
};
} // namespace seamless::gateway
