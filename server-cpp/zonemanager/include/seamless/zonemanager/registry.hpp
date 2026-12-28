#pragma once
#include <cstdint>
#include <functional>
#include <memory>
#include <optional>
#include <set>
#include <string>
#include <vector>

namespace seamless::zonemanager {
using Number = std::int64_t;
using Clock = std::function<Number()>;
inline constexpr Number online_ttl = 15000;
// How long an expired zone entry is kept before the sweep removes it. While expired the zone is offline for
// every reader, but a heartbeat of the same generation revives it. A short storage stall (Redis on the Pi
// pauses for 10-20 s under I/O pressure) used to expire every zone at once; each then re-registered with a
// new generation and reconnected to the Gateway, and every player still in it could only leave through
// lifecycle recovery. Outbox leases (redis_scripts.hpp outboxlease_*) likewise treat a retained entry of the
// same generation as live, so a stalled zone keeps its leases and recovery cannot take them over until the
// entry is removed or replaced by a new incarnation.
inline constexpr Number expired_retention = 60000;
inline constexpr Number maximum_generation = 9000000000000;
Number utc_ms();
bool blank(std::string_view value);

struct Zone {
    std::string id, name, ip;
    int port{};
    std::optional<int> runtime_id;
    Number generation{}, revision{}, expiry{}, sequence{};
    int players{};
    bool draining{};
};

struct Fence {
    Number owner{}, version{};
    auto operator<=>(const Fence&) const = default;
};

struct Reservation {
    std::string session, zone;
    Number generation{};
    Fence fence;
    Number expiry{};
};

struct Query {
    std::string session, preferred, excluded;
    std::set<std::string> excluded_ids;
    Fence fence;
    Number ttl = online_ttl;
};

// The lineage a live zone held before ZoneManager lost or rejected its entry. Register with a runtime id
// restores exactly this generation when the runtime lineage issued nothing newer since.
struct Resume {
    std::string id;
    Number generation{};
};

struct Snapshot {
    std::vector<Zone> zones;
    std::vector<Reservation> reservations;
};

enum class Status {
    committed, duplicate_id, duplicate_endpoint, duplicate_runtime, not_found, stale,
    no_candidate, lineage_mismatch, generation_overflow, invalid
};

struct Result {
    Status status;
    std::optional<Zone> zone;
    std::optional<Reservation> reservation;
    Result(Status code, std::optional<Zone> entry = {}, std::optional<Reservation> seat = {})
        : status(code), zone(std::move(entry)), reservation(std::move(seat)) {}
};

bool valid_registration(const Zone& zone, Number ttl);
bool valid_query(const Query& query);

class Registry {
public:
    virtual ~Registry() = default;
    virtual Result register_zone(Zone zone, Number ttl, bool runtime_lineage, const std::optional<Resume>& resume = {}) = 0;
    virtual Result heartbeat(const std::string& id, Number generation, Number sequence, int players, Number ttl) = 0;
    virtual Result drain(const std::string& id, Number generation, Number revision, bool enabled) = 0;
    virtual Result select(const Query& query) = 0;
    virtual bool release(const std::string& session, Fence fence) = 0;
    virtual bool remove_expired(const std::string& id, Number generation, Number expiry) = 0;
    virtual int sweep() = 0;
    virtual std::optional<Zone> get(const std::string& id) = 0;
    // Like get, but also returns an expired entry still inside the retention window (for heartbeats).
    virtual std::optional<Zone> get_retained(const std::string& id) = 0;
    virtual std::optional<Reservation> reservation(const std::string& session) = 0;
    virtual Snapshot snapshot() = 0;
};

std::unique_ptr<Registry> make_memory_registry(Clock clock = utc_ms, Number generation_limit = maximum_generation,
    Number retention = expired_retention);
}
