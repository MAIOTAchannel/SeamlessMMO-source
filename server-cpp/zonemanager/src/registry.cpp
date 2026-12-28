#include <seamless/zonemanager/registry.hpp>
#include <algorithm>
#include <chrono>
#include <limits>
#include <map>
#include <mutex>
#include <stdexcept>

namespace seamless::zonemanager {
Number utc_ms() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::system_clock::now().time_since_epoch()).count();
}

bool blank(std::string_view value) {
    // Unicode White_Space accepted by System.String.IsNullOrWhiteSpace.
    while (!value.empty()) {
        if (value.front() == ' ' || (value.front() >= '\t' && value.front() <= '\r')) {
            value.remove_prefix(1);
            continue;
        }
        constexpr std::string_view spaces[] = {
            "\xc2\x85", "\xc2\xa0", "\xe1\x9a\x80",
            "\xe2\x80\x80", "\xe2\x80\x81", "\xe2\x80\x82", "\xe2\x80\x83",
            "\xe2\x80\x84", "\xe2\x80\x85", "\xe2\x80\x86", "\xe2\x80\x87",
            "\xe2\x80\x88", "\xe2\x80\x89", "\xe2\x80\x8a", "\xe2\x80\xa8",
            "\xe2\x80\xa9", "\xe2\x80\xaf", "\xe2\x81\x9f", "\xe3\x80\x80"
        };
        const auto found = std::ranges::find_if(spaces, [&](auto space) { return value.starts_with(space); });
        if (found == std::end(spaces)) return false;
        value.remove_prefix(found->size());
    }
    return true;
}

bool valid_registration(const Zone& zone, Number ttl) {
    return !blank(zone.id) && !blank(zone.name) && !blank(zone.ip) &&
        zone.generation > 0 && zone.port >= 1 && zone.port <= 65535 &&
        (!zone.runtime_id || (*zone.runtime_id >= 1 && *zone.runtime_id <= 255)) && ttl > 0;
}

bool valid_query(const Query& query) {
    return !blank(query.session) && query.fence.owner >= 0 && query.fence.version >= 0 &&
        (query.fence.owner == 0 || query.fence.version > 0) && query.ttl > 0;
}

namespace {
class MemoryRegistry final : public Registry {
public:
    MemoryRegistry(Clock clock, Number limit, Number retention)
        : now_(std::move(clock)), limit_(limit), retention_(retention) {}

    Result register_zone(Zone zone, Number ttl, bool runtime_lineage, const std::optional<Resume>& resume) override {
        if (!valid_registration(zone, ttl) || (runtime_lineage && !zone.runtime_id)) return {Status::invalid};
        if (resume && (blank(resume->id) || resume->generation <= 0 || resume->generation > limit_)) return {Status::invalid};
        std::lock_guard lock(mutex_);
        bool resumed = false;
        if (runtime_lineage) {
            const auto lineage = lineages_.find(*zone.runtime_id);
            zone.generation = 1;
            if (lineage != lineages_.end()) {
                if (lineage->second.name != zone.name) return {Status::lineage_mismatch};
                if (resume && lineage->second.id == resume->id && lineage->second.generation == resume->generation) {
                    zone.id = resume->id;
                    zone.generation = resume->generation;
                    resumed = true;
                } else {
                    if (lineage->second.generation >= limit_) return {Status::generation_overflow};
                    zone.id = lineage->second.id;
                    zone.generation = lineage->second.generation + 1;
                }
            } else if (resume) {
                // The lineage itself was lost (ZoneManager restarted without durable state): nothing newer exists.
                zone.id = resume->id;
                zone.generation = resume->generation;
                resumed = true;
            }
        }
        prune();
        if (resumed) {
            // The previous Register reached ZoneManager but its reply was lost: return the same live entry.
            const auto live = zones_.find(zone.id);
            if (live != zones_.end() && live->second.generation == zone.generation &&
                live->second.ip == zone.ip && live->second.port == zone.port) {
                ++live->second.revision;
                live->second.expiry = now_() + ttl;
                live->second.sequence = 0;
                return {Status::committed, live->second};
            }
        }
        const bool duplicate_endpoint = std::ranges::any_of(zones_, [&](const auto& item) {
            return item.second.ip == zone.ip && item.second.port == zone.port;
        });
        const bool duplicate_runtime = zone.runtime_id && std::ranges::any_of(zones_, [&](const auto& item) {
            return item.second.runtime_id == zone.runtime_id;
        });
        if (!runtime_lineage && zones_.contains(zone.id)) return {Status::duplicate_id};
        if (runtime_lineage && duplicate_runtime) return {Status::duplicate_runtime};
        if (duplicate_endpoint) return {Status::duplicate_endpoint};
        if (duplicate_runtime) return {Status::duplicate_runtime};
        if (zones_.contains(zone.id)) return {Status::duplicate_id};
        zone.expiry = now_() + ttl;
        zone.revision = 1;
        zone.sequence = 0;
        zone.players = 0;
        zone.draining = false;
        std::erase_if(retained_, [&](const auto& item) {
            return item.first == zone.id || (item.second.ip == zone.ip && item.second.port == zone.port) ||
                (zone.runtime_id && item.second.runtime_id == zone.runtime_id);
        });
        zones_.emplace(zone.id, zone);
        if (runtime_lineage) lineages_[*zone.runtime_id] = {zone.id, zone.name, zone.generation};
        return {Status::committed, zone};
    }

    Result heartbeat(const std::string& id, Number generation, Number sequence, int players, Number ttl) override {
        std::lock_guard lock(mutex_);
        prune();
        auto found = zones_.find(id);
        if (found == zones_.end()) {
            const auto retained = retained_.find(id);
            if (retained == retained_.end()) return {Status::not_found};
            const auto& old = retained->second;
            if (old.generation != generation || (sequence > 0 && sequence <= old.sequence)) return {Status::stale};
            const bool taken = std::ranges::any_of(zones_, [&](const auto& item) {
                return (item.second.ip == old.ip && item.second.port == old.port) ||
                    (old.runtime_id && item.second.runtime_id == old.runtime_id);
            });
            if (taken) return {Status::not_found};
            found = zones_.emplace(id, old).first;
            retained_.erase(retained);
        }
        auto& zone = found->second;
        if (zone.generation != generation || (sequence > 0 && sequence <= zone.sequence)) return {Status::stale};
        ++zone.revision;
        zone.players = std::max(0, players);
        zone.expiry = now_() + ttl;
        if (sequence > 0) zone.sequence = sequence;
        return {Status::committed, zone};
    }

    Result drain(const std::string& id, Number generation, Number revision, bool enabled) override {
        std::lock_guard lock(mutex_);
        prune();
        const auto found = zones_.find(id);
        if (found == zones_.end()) return {Status::not_found};
        auto& zone = found->second;
        if (zone.generation != generation || zone.revision != revision) return {Status::stale};
        ++zone.revision;
        zone.draining = enabled;
        return {Status::committed, zone};
    }

    Result select(const Query& query) override {
        if (!valid_query(query)) return {Status::invalid};
        std::lock_guard lock(mutex_);
        prune();
        Fence fence = query.fence;
        if (fence.version == 0) {
            if (legacy_version_ == std::numeric_limits<Number>::max()) return {Status::invalid};
            fence.version = ++legacy_version_;
        }
        if (const auto water = watermarks_.find(query.session); water != watermarks_.end()) {
            const auto prior_fence = water->second.fence;
            if (query.fence.version == 0 && fence.owner == prior_fence.owner && fence.version <= prior_fence.version) {
                if (prior_fence.version == std::numeric_limits<Number>::max()) return {Status::invalid};
                fence.version = prior_fence.version + 1;
            }
            if (prior_fence > fence) return {Status::stale};
            if (prior_fence == fence) {
                const auto prior = reservations_.find(query.session);
                if (prior != reservations_.end() && prior->second.fence == fence)
                    return {Status::committed, zones_.at(prior->second.zone), prior->second};
                return {Status::stale};
            }
        }
        const auto expiry = now_() + query.ttl;
        watermarks_[query.session] = {fence, expiry};
        reservations_.erase(query.session);
        std::map<std::string, Number> counts;
        for (const auto& [session, reservation] : reservations_) ++counts[reservation.zone];
        const Zone* best = nullptr;
        Number best_count{};
        for (const auto& [id, zone] : zones_) {
            if (zone.draining || query.excluded_ids.contains(id)) continue;
            if (!blank(query.preferred) ? zone.name != query.preferred :
                (!blank(query.excluded) && zone.name == query.excluded)) continue;
            const auto count = zone.players + counts[id];
            if (!best || count < best_count) {
                best = &zone;
                best_count = count;
            }
        }
        if (!best) return {Status::no_candidate};
        Reservation seat{query.session, best->id, best->generation, fence, expiry};
        reservations_.emplace(query.session, seat);
        return {Status::committed, *best, seat};
    }

    bool release(const std::string& session, Fence fence) override {
        std::lock_guard lock(mutex_);
        const auto found = reservations_.find(session);
        if (found == reservations_.end() || found->second.fence != fence) return false;
        reservations_.erase(found);
        return true;
    }

    bool remove_expired(const std::string& id, Number generation, Number expiry) override {
        std::lock_guard lock(mutex_);
        const auto found = zones_.find(id);
        if (found == zones_.end() || found->second.generation != generation ||
            found->second.expiry != expiry || expiry > now_()) return false;
        remove_zone(id);
        zones_.erase(found);
        return true;
    }

    int sweep() override {
        std::lock_guard lock(mutex_);
        return prune();
    }

    std::optional<Zone> get(const std::string& id) override {
        std::lock_guard lock(mutex_);
        prune();
        const auto found = zones_.find(id);
        if (found == zones_.end()) return {};
        return found->second;
    }

    std::optional<Zone> get_retained(const std::string& id) override {
        std::lock_guard lock(mutex_);
        prune();
        if (const auto found = zones_.find(id); found != zones_.end()) return found->second;
        if (const auto found = retained_.find(id); found != retained_.end()) return found->second;
        return {};
    }

    std::optional<Reservation> reservation(const std::string& session) override {
        std::lock_guard lock(mutex_);
        prune();
        const auto found = reservations_.find(session);
        if (found == reservations_.end()) return {};
        return found->second;
    }

    Snapshot snapshot() override {
        std::lock_guard lock(mutex_);
        Snapshot data;
        const auto now = now_();
        for (const auto& [id, zone] : zones_) if (zone.expiry > now) data.zones.push_back(zone);
        for (const auto& [id, seat] : reservations_) {
            const auto zone = zones_.find(seat.zone);
            if (seat.expiry > now && zone != zones_.end() && zone->second.expiry > now &&
                zone->second.generation == seat.generation) data.reservations.push_back(seat);
        }
        return data;
    }

private:
    struct Lineage { std::string id, name; Number generation; };
    struct Watermark { Fence fence; Number expiry; };

    void remove_zone(const std::string& id) {
        std::erase_if(reservations_, [&](const auto& item) { return item.second.zone == id; });
    }

    int prune() {
        const auto now = now_();
        int removed = 0;
        for (auto it = zones_.begin(); it != zones_.end();) {
            if (it->second.expiry <= now) {
                remove_zone(it->first);
                retained_.insert_or_assign(it->first, it->second);
                it = zones_.erase(it);
            } else {
                ++it;
            }
        }
        for (auto it = retained_.begin(); it != retained_.end();) {
            if (it->second.expiry + retention_ <= now) {
                it = retained_.erase(it);
                ++removed;
            } else {
                ++it;
            }
        }
        std::erase_if(reservations_, [&](const auto& item) { return item.second.expiry <= now; });
        std::erase_if(watermarks_, [&](const auto& item) { return item.second.expiry <= now; });
        return removed;
    }

    std::mutex mutex_;
    Clock now_;
    Number limit_, retention_, legacy_version_{};
    std::map<std::string, Zone> zones_;
    // Expired zones kept for a revive until expiry + retention_; invisible to every other reader.
    std::map<std::string, Zone> retained_;
    std::map<int, Lineage> lineages_;
    std::map<std::string, Reservation> reservations_;
    std::map<std::string, Watermark> watermarks_;
};
}

std::unique_ptr<Registry> make_memory_registry(Clock clock, Number limit, Number retention) {
    if (limit < 1 || limit > maximum_generation) throw std::invalid_argument("Invalid generation limit");
    if (retention < 0) throw std::invalid_argument("Invalid expired retention");
    return std::make_unique<MemoryRegistry>(std::move(clock), limit, retention);
}
}
