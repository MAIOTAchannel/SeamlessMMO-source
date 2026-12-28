#include <cmath>
#include <iostream>
#include <map>
#include <packets.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <seamless/gameshared/zone_geometry.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/placement_rpc.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/stores_validation.hpp>
#include <seamless/gateway/topology.hpp>
#include <seamless/gateway/topology_codec.hpp>
#include <seamless/gateway/topology_targeted.hpp>
#include <set>
#include <utility>

namespace seamless::gateway {
using namespace std::chrono_literals;
using namespace netpacket::packets;
namespace {
class ZoneAdjacency {
    std::map<std::string, std::set<std::string>> neighbors;
    std::set<std::string> isolated;

  public:
    ZoneAdjacency() {
        pair("Zone_Default", "Zone_HauntedVillage");
        pair("Zone_Default", "Zone_Load2");
        pair("Zone_Load2", "Zone_Load3");
        pair("Zone_Load3", "Zone_Load4");
        pair("StarterTown", "StarterTownWest");
        pair("StarterTown", "StarterTownEast");
        pair("StarterTown", "StarterTownSouth");
        pair("StarterTownSouth", "StarterTownWest");
        pair("StarterTownSouth", "StarterTownEast");
    }
    void pair(std::string_view source, std::string_view target) {
        auto a = gameshared::fold_ordinal(source), b = gameshared::fold_ordinal(target);
        neighbors[a].insert(b);
        neighbors[b].insert(a);
    }
    void isolate(std::string_view name) {
        if (gameshared::is_null_or_whitespace(name))
            throw std::invalid_argument("Zone name is required.");
        isolated.insert(gameshared::fold_ordinal(name));
    }
    bool adjacent(std::string_view source, std::string_view target) const {
        auto a = gameshared::fold_ordinal(source), b = gameshared::fold_ordinal(target);
        auto it = neighbors.find(a);
        return a != b && !isolated.contains(a) && !isolated.contains(b) &&
               (it == neighbors.end() || it->second.contains(b));
    }
};
const ZoneAdjacency &graph(const Ports &p);

// True until a deadline set at most `interval` ahead. One further off means that the clock has stepped back.
bool waiting(common::AuthTime now, common::AuthTime due, common::AuthTime::duration interval) {
    return now < due && due - now <= interval;
}
bool finite(const EntityGhostUpdatePacket &p) {
    return std::isfinite(p.x) && std::isfinite(p.y) && std::isfinite(p.z) && std::isfinite(p.velocity_x) &&
           std::isfinite(p.velocity_y) && std::isfinite(p.velocity_z);
}

template <class Packet> void direct(Ports &p, const ZoneConnection &source, const Packet &packet) {
    p.state.zones.for_each_by_id([&](const ZoneConnection &target) {
        if (target.peer == source.peer || !graph(p).adjacent(source.zone_name, target.zone_name))
            return;
        if constexpr (std::is_same_v<Packet, EntityGhostUpdatePacket>) {
            auto &from = source.coordinate_frame;
            auto &to = target.coordinate_frame;
            gameshared::ZoneCoordinateFrame a{{from.origin_x, from.origin_y, from.origin_z}};
            gameshared::ZoneCoordinateFrame b{{to.origin_x, to.origin_y, to.origin_z}};
            auto position = a.translate_to(b, {packet.x, packet.y, packet.z});
            if (!position)
                return;
            auto copy = packet;
            copy.coordinate_protocol_version = 1;
            copy.origin_x = to.origin_x;
            copy.origin_y = to.origin_y;
            copy.origin_z = to.origin_z;
            std::tie(copy.x, copy.y, copy.z) = std::tuple{(*position)[0], (*position)[1], (*position)[2]};
            p.send_control(target.peer, copy);
        } else {
            p.send_control(target.peer, packet);
        }
    });
}
} // namespace

class TopologyRuntime {
  public:
    ZoneAdjacency adjacency;
    std::map<int, GhostRuntimeZoneTopologyEntry> local, global;
    std::map<std::pair<GhostLeaseRole, int>, GhostTopologyLease> leases;
    std::map<std::pair<GhostLeaseRole, int>, std::string> cursors;
    common::AuthTime next_refresh{minimum_utc};
    std::future<zone_rpc::RuntimeZoneTopologyReply> discovery;
    struct Pending {
        GhostZoneEpoch epoch;
        ZoneCoordinateFrame frame;
        EntityGhostUpdatePacket packet;
    };
    std::map<std::pair<int, int>, Pending> pending;
    std::uint64_t dropped{};

    using Key = std::pair<int, int>;
    using Kind = GhostEnvelopeKind;
    using Lease = GhostTopologyLease;
    using Time = common::AuthTime;
    struct Route {
        std::int64_t relay, delivery;
        std::uint64_t generation, sequence{};
        Time started{minimum_utc};
        std::set<int> removed; // A Zone rejects further updates of these entities on this generation.
        std::uint64_t advance() { return sequence = sequence == UINT64_MAX ? 1 : sequence + 1; }
    };
    std::map<Key, EntityGhostUpdatePacket> latest;
    std::map<Key, Route> routes;
    std::map<Key, std::uint64_t> generations;
    std::uint64_t last_generation{};
    // Redis TIME minus the local monotonic clock. The largest value seen is the reading with the shortest delay.
    std::optional<Time::duration> store_offset;
    // Removals received since the last flush, with the last update sent for the entity if there was one.
    struct Removal {
        GhostZoneEpoch epoch;
        EntityGhostRemovePacket packet;
        std::optional<EntityGhostUpdatePacket> last;
    };
    std::map<Key, Removal> removals;
    // A Zone that timed a ghost out, or dropped it for a local session, ignores it until the generation
    // changes. Restarting a route this often bounds how long such a ghost stays missing.
    static constexpr auto route_lifetime = 10s;

    // GATEWAY_GHOST_TRANSPORT=direct. Armed only while this process has been the only announced Gateway for
    // a whole announcement lifetime. Seeing another one while armed returns to Redis until a restart.
    static constexpr auto announcement_lifetime = 15s;
    struct DirectStream {
        std::uint64_t generation{}, sequence{};
        Time started{minimum_utc}, last{minimum_utc};
    };
    std::map<Key, DirectStream> direct_streams;
    bool direct_armed{}, direct_refused{}, direct_warned{};
    std::optional<Time> alone_since;
    Time next_announce{minimum_utc}, last_announce{minimum_utc};
    std::set<Key> required;
    GhostRelayRouter router;
    std::string instance; // Unique to this process, unlike a configured GATEWAY_ID.
    int last_zone{};
    Time next_tick{minimum_utc};
    explicit TopologyRuntime(const std::string &gateway)
        : router(gateway), instance(gateway + "/" + common::make_guid().value()) {}

    using RoleKey = std::pair<GhostLeaseRole, int>;
    struct Memo {
        std::optional<Lease> lease;
        std::int64_t last{INT64_MIN};
        int rereads{};
    };
    std::map<RoleKey, Memo> memo;
    bool read_lease(IGhostTopology &bus, GhostLeaseRole role, int id, Lease &out, std::int64_t fence = 0,
                    const std::function<bool(const Lease &)> &matches = {}) {
        RoleKey key{role, id};
        auto it = memo.find(key);
        auto fetch = [&]() -> std::optional<Lease> {
            Lease result;
            if (bus.try_get_lease(role, id, result))
                return result;
            return {};
        };
        if (it == memo.end())
            it = memo.emplace(key, Memo{fetch(), INT64_MIN, 0}).first;
        else if (matches && !(it->second.lease && matches(*it->second.lease)) &&
                 (!it->second.lease || fence >= it->second.lease->fencing_token) && fence > it->second.last &&
                 it->second.rereads < 4) {
            it->second.last = fence;
            ++it->second.rereads;
            it->second.lease = fetch();
        }
        if (!it->second.lease)
            return false;
        out = *it->second.lease;
        return true;
    }
    bool fresh(IGhostTopology &bus, GhostLeaseRole role, int id, Lease &out) {
        auto found = bus.try_get_lease(role, id, out);
        auto &entry = memo[{role, id}];
        entry.lease = found ? std::optional<Lease>{out} : std::nullopt;
        return found;
    }

    common::DotnetHashSet<int> local_ids, global_ids, relay_ids, delivery_ids;
    auto &ordered_ids(GhostLeaseRole role) { return role == GhostLeaseRole::relay ? relay_ids : delivery_ids; }
    void forget_lease(GhostLeaseRole role, int id) {
        leases.erase({role, id});
        ordered_ids(role).remove(id);
    }
    void publish_entry(const GhostRuntimeZoneTopologyEntry &entry) {
        auto id = entry.zone.zone_id;
        local_ids.add(id);
        global_ids.add(id);
        local[id] = entry;
        global[id] = entry;
    }
    bool allowed(int source, int target, Time now) const {
        auto a = global.find(source), b = global.find(target);
        return source != target && a != global.end() && b != global.end() && a->second.expires_utc > now &&
               b->second.expires_utc > now && adjacency.adjacent(a->second.zone_name, b->second.zone_name);
    }
    enum class EpochStatus { current, stale, unavailable };
    void suspend_epoch_authority() {
        // Retain established peers so their epochs can be revalidated after Redis recovers.
        leases.clear();
        relay_ids.clear();
        delivery_ids.clear();
        memo.clear();
    }
    EpochStatus refresh_local(Ports &p, int zone, Time now) {
        auto it = local.find(zone);
        if (it == local.end())
            return EpochStatus::stale;
        GhostRuntimeZoneTopologyEntry entry;
        bool resolved;
        try {
            resolved = p.stores->zone_epochs->try_resolve(zone, it->second.zone.zone_manager_id, it->second.zone_name,
                                                          now, entry);
        } catch (const std::exception &) {
            suspend_epoch_authority();
            return EpochStatus::unavailable;
        }
        if (!resolved || it->second.zone.generation != entry.zone.generation ||
            it->second.zone.zone_manager_id != entry.zone.zone_manager_id) {
            remove_zone(p, zone);
            return EpochStatus::stale;
        }
        publish_entry(entry);
        return EpochStatus::current;
    }
    // Zones keep the highest generation they have seen from a source zone, also across Gateway restarts and
    // relay takeovers. Starting from the clock of the shared Redis keeps a new relay above its predecessor,
    // whatever the clocks of the two hosts say. Nothing is sent before the first reading, and a generation
    // always exceeds the previous one of this process.
    std::uint64_t new_generation(Ports &p, std::uint64_t previous) {
        const auto next = [](std::uint64_t n) { return n == UINT64_MAX ? 1 : n + 1; };
        auto result = next(previous);
        const auto ticks = (std::chrono::duration_cast<Time::duration>(p.clock.monotonic().time_since_epoch()) +
                            store_offset.value_or(Time::duration::zero()))
                               .count();
        for (auto floor : {next(last_generation), ticks > 0 ? static_cast<std::uint64_t>(ticks) : 1})
            if (GhostRelayRouter::newer(floor, result))
                result = floor;
        return last_generation = result;
    }
    Route &new_route(Ports &p, const Lease &s, const Lease &d, Time now) {
        Key key{s.zone.zone_id, d.zone.zone_id};
        auto &g = generations[key];
        g = new_generation(p, g ? g : static_cast<std::uint64_t>(s.fencing_token));
        return routes[key] = {s.fencing_token, d.fencing_token, g, 0, now, {}};
    }
    static bool accepted(IGhostTopology &bus, const std::vector<GhostBusEnvelope> &batch) {
        for (std::size_t start = 0; start < batch.size(); start += 256) {
            auto end = std::min(start + 256, batch.size());
            auto flags = bus.publish_batch(
                {batch.begin() + static_cast<std::ptrdiff_t>(start), batch.begin() + static_cast<std::ptrdiff_t>(end)});
            if (flags.size() != end - start || std::ranges::find(flags, false) != flags.end())
                return false;
        }
        return true;
    }
    template <class F> void for_each_removal(int zone, F action) {
        for (auto it = removals.lower_bound({zone, INT32_MIN}); it != removals.end() && it->first.first == zone; ++it)
            action(it->first, it->second);
    }
    bool snapshot(IGhostTopology &bus, const Lease &s, const Lease &d, Route &r, Time now) {
        if (!allowed(s.zone.zone_id, d.zone.zone_id, now))
            return false;
        std::vector<GhostBusEnvelope> batch;
        auto append = [&](Kind k, auto encode) {
            auto n = r.advance();
            batch.push_back(ghost_codec::envelope(s, d, r.generation, n, k, encode(n), now));
        };
        auto empty = [](auto) { return std::vector<std::uint8_t>{}; };
        append(Kind::snapshot_begin, empty);
        for (auto &[key, packet] : latest)
            if (key.first == s.zone.zone_id)
                append(Kind::update, [&](auto n) { return ghost_codec::encode(packet, r.generation, n); });
        // A Zone accepts a removal only on the generation of the ghost's last update, so repeat that update first.
        for_each_removal(s.zone.zone_id, [&](const Key &key, const Removal &removal) {
            if (pending.contains(key) || latest.contains(key))
                return; // It came back. Its update on this generation replaces the old ghost.
            if (removal.last)
                append(Kind::update, [&](auto n) { return ghost_codec::encode(*removal.last, r.generation, n); });
            append(Kind::remove, [&](auto n) { return ghost_codec::encode(removal.packet, r.generation, n); });
            r.removed.insert(key.second);
        });
        append(Kind::snapshot_end, empty);
        return accepted(bus, batch);
    }
    // Sends the queued removals of the source zone when with_removals is set, then the updates.
    void publish(Ports &p, const Lease &s, Time now, const std::vector<EntityGhostUpdatePacket> &updates,
                 bool with_removals = false) {
        auto &bus = *p.stores->ghost_topology;
        for (auto &[id, z] : global) {
            Lease d;
            if (!allowed(s.zone.zone_id, id, now) || !read_lease(bus, GhostLeaseRole::delivery, id, d) ||
                d.zone.generation != z.zone.generation || d.zone.zone_manager_id != z.zone.zone_manager_id)
                continue;
            Key key{s.zone.zone_id, id};
            auto it = routes.find(key);
            if (it == routes.end() || it->second.relay != s.fencing_token ||
                it->second.delivery != d.fencing_token || now - it->second.started >= route_lifetime ||
                std::ranges::any_of(updates, [&](const auto &u) { return it->second.removed.contains(u.entity_id); })) {
                auto &r = new_route(p, s, d, now);
                try {
                    if (!snapshot(bus, s, d, r, now))
                        routes.erase(key);
                } catch (const std::exception &) {
                    routes.erase(key);
                }
                continue;
            }
            auto &r = it->second;
            std::vector<GhostBusEnvelope> batch;
            if (with_removals) {
                for_each_removal(s.zone.zone_id, [&](const Key &removed, const Removal &removal) {
                    auto n = r.advance();
                    batch.push_back(ghost_codec::envelope(s, d, r.generation, n, Kind::remove,
                                                          ghost_codec::encode(removal.packet, r.generation, n), now));
                    r.removed.insert(removed.second);
                });
                // After a removal the receiving router refuses updates until a snapshot ends. An empty one on
                // the same generation lets the other ghosts go on without being sent again.
                for (auto kind : {Kind::snapshot_begin, Kind::snapshot_end})
                    batch.push_back(ghost_codec::envelope(s, d, r.generation, r.advance(), kind, {}, now));
                try {
                    if (!accepted(bus, batch))
                        routes.erase(it);
                } catch (const std::exception &) {
                    routes.erase(it);
                }
                continue;
            }
            for (auto &packet : updates) {
                auto n = r.advance();
                batch.push_back(ghost_codec::envelope(s, d, r.generation, n, Kind::update,
                                                      ghost_codec::encode(packet, r.generation, n), now));
            }
            try {
                bus.publish_batch(batch);
            } catch (const std::exception &) {
            }
        }
    }
    void removal(Ports &p, const ZoneConnection &source, EntityGhostRemovePacket packet) {
        const int id = source.zone_id;
        const Key key{id, packet.entity_id};
        pending.erase(key);
        // Forget the entity now, whatever happens to the removal: a later snapshot must not bring it back.
        auto last = latest.extract(key);
        auto it = local.find(id);
        if (it == local.end() || it->second.zone.zone_manager_id != source.zone_manager_id)
            return;
        packet.source_zone_id = id;
        packet.source_zone_manager_id = it->second.zone.zone_manager_id;
        packet.source_zone_generation = it->second.zone.generation;
        if (direct_armed) {
            if (auto stream = direct_streams.extract(key); !stream.empty()) {
                packet.stream_generation = stream.mapped().generation;
                packet.stream_sequence = stream.mapped().sequence + 1;
                direct(p, source, packet);
            }
            return;
        }
        // The first removal of a turn revalidates the source zone, so that an expired registration is fenced
        // here even if a heartbeat revives it before the flush.
        if (auto queued = removals.lower_bound({id, INT32_MIN});
            (queued == removals.end() || queued->first.first != id) &&
            refresh_local(p, id, p.clock.utc()) == EpochStatus::stale)
            return;
        if (removals.size() >= 16384 && !removals.contains(key)) {
            ++dropped; // The Zones time the ghost out.
            return;
        }
        auto &removal = removals[key];
        removal.epoch = local.at(id).zone;
        removal.packet = std::move(packet);
        if (!last.empty())
            removal.last = std::move(last.mapped());
    }
    static void stamp(EntityGhostUpdatePacket &packet, const GhostZoneEpoch &epoch, const ZoneCoordinateFrame &frame) {
        packet.coordinate_protocol_version = 1;
        packet.origin_x = frame.origin_x;
        packet.origin_y = frame.origin_y;
        packet.origin_z = frame.origin_z;
        packet.source_zone_id = epoch.zone_id;
        packet.source_zone_manager_id = epoch.zone_manager_id;
        packet.source_zone_generation = epoch.generation;
    }
    void send_direct(Ports &p, const ZoneConnection &source, const GhostZoneEpoch &epoch,
                     EntityGhostUpdatePacket packet, Time now) {
        stamp(packet, epoch, source.coordinate_frame);
        const Key key{source.zone_id, packet.entity_id};
        auto &stream = direct_streams[key];
        if (!stream.generation || now - stream.last > 2s || now - stream.started >= route_lifetime)
            stream = {new_generation(p, stream.generation), 0, now, now};
        stream.last = now;
        packet.stream_generation = stream.generation;
        packet.stream_sequence = ++stream.sequence;
        latest[key] = packet; // A return to Redis starts from a complete snapshot.
        direct(p, source, packet);
    }
    void disarm_direct() {
        direct_armed = false;
        alone_since.reset();
        direct_streams.clear();
        routes.clear();
    }
    void refuse_direct(const std::string &reason) {
        disarm_direct();
        direct_refused = true;
        std::cerr << "[ERROR] GATEWAY_GHOST_TRANSPORT=direct is not allowed with several Gateways: " << reason
                  << ". Ghosts use Redis until this process restarts. Set GATEWAY_GHOST_TRANSPORT=redis." << std::endl;
    }
    void announce(Ports &p, IGhostTopology &bus, Time now) {
        if (waiting(now, next_announce, 5s))
            return;
        const bool wanted = p.config.ghost_transport_direct && !direct_refused;
        next_announce = now + (wanted || !store_offset ? 1s : 5s);
        std::vector<std::string> others;
        try {
            auto reply = bus.announce_gateway(instance, announcement_lifetime);
            others = std::move(reply.others);
            const auto offset = reply.store_time.time_since_epoch() -
                                std::chrono::duration_cast<Time::duration>(p.clock.monotonic().time_since_epoch());
            store_offset = std::max(store_offset.value_or(offset), offset);
        } catch (const std::exception &error) {
            if (direct_armed && now - last_announce >= announcement_lifetime) {
                std::cerr << "[ERROR] Direct ghost transport stopped: cannot check for other Gateways: " << error.what()
                          << std::endl;
                disarm_direct();
            }
            return;
        }
        last_announce = now;
        if (!wanted)
            return;
        if (!others.empty()) {
            alone_since.reset();
            if (direct_armed)
                refuse_direct("instance " + others.front() + " is running");
            else if (!std::exchange(direct_warned, true))
                std::cerr << "[ERROR] GATEWAY_GHOST_TRANSPORT=direct is set but Gateway instance " << others.front()
                          << " is running. Ghosts use Redis. Never use direct with more than one Gateway." << std::endl;
            return;
        }
        if (!alone_since)
            alone_since = now;
        if (direct_armed || now - *alone_since < announcement_lifetime || !pending.empty() || !removals.empty())
            return;
        for (int id : local_ids)
            if (!relay_ids.contains(id) || !delivery_ids.contains(id))
                return; // Another Gateway holds the lease, or Redis was unavailable.
        direct_armed = true;
        std::cout << "[WARN] Direct ghost transport is active. Run exactly one Gateway." << std::endl;
        const auto known = std::exchange(latest, {});
        for (const auto &[key, packet] : known) {
            auto *source = p.state.zones.find_by_id(key.first);
            auto entry = local.find(key.first);
            if (source && entry != local.end())
                send_direct(p, *source, entry->second.zone, packet, now);
        }
    }
    // The leases stay held, so that another Gateway cannot take a zone over unnoticed.
    void tick_direct(Ports &p, IGhostTopology &bus, Time now) {
        if (waiting(now, next_tick, 1s))
            return;
        next_tick = now + 1s;
        std::vector<int> ids;
        for (auto id : local_ids)
            ids.push_back(id);
        for (int id : ids) {
            const auto epoch = refresh_local(p, id, now);
            if (epoch == EpochStatus::unavailable)
                return;
            if (epoch == EpochStatus::stale)
                continue;
            for (auto role : {GhostLeaseRole::relay, GhostLeaseRole::delivery}) {
                Lease held;
                if (!ensure(bus, local.at(id).zone, role, p.config.gateway_id, now) && fresh(bus, role, id, held) &&
                    held.gateway_id != p.config.gateway_id)
                    return refuse_direct("Gateway " + held.gateway_id + " holds a ghost lease of zone " +
                                         std::to_string(id));
            }
        }
    }
    // Without the relay lease another Gateway sends this zone's ghosts. Poses kept meanwhile would be stale when
    // the lease returns. The Zone repeats every ghost within a second, which fills the snapshot set again.
    void forget_source(int zone) {
        const auto row = [zone](const auto &kv) { return kv.first.first == zone; };
        std::erase_if(pending, row);
        std::erase_if(removals, row);
        std::erase_if(latest, row);
    }
    bool flush(Ports &p, Time now) {
        if (pending.empty() && removals.empty())
            return true;
        auto start = p.clock.monotonic();
        std::set<int> ids;
        for (auto &[key, item] : pending)
            ids.insert(key.first);
        for (auto &[key, item] : removals)
            ids.insert(key.first);
        std::vector<int> zones(ids.begin(), ids.end());
        std::rotate(zones.begin(), std::upper_bound(zones.begin(), zones.end(), last_zone), zones.end());
        for (int id : zones) {
            if (id != zones.front() && p.clock.monotonic() - start >= 10ms)
                break;
            last_zone = id;
            const auto epoch = refresh_local(p, id, now);
            if (epoch == EpochStatus::unavailable)
                return false;
            if (epoch == EpochStatus::stale)
                continue;
            if (!ensure(*p.stores->ghost_topology, local.at(id).zone, GhostLeaseRole::relay, p.config.gateway_id, now)) {
                forget_source(id);
                continue;
            }
            auto &s = leases.at({GhostLeaseRole::relay, id});
            std::erase_if(removals, [&](auto &kv) {
                return kv.first.first == id && (kv.second.epoch.generation != s.zone.generation ||
                                                kv.second.epoch.zone_manager_id != s.zone.zone_manager_id);
            });
            if (auto removed = removals.lower_bound({id, INT32_MIN});
                removed != removals.end() && removed->first.first == id) {
                publish(p, s, now, {}, true);
                std::erase_if(removals, [id](auto &kv) { return kv.first.first == id; });
            }
            auto it = pending.lower_bound({id, INT32_MIN});
            while (it != pending.end() && it->first.first == id) {
                std::vector<EntityGhostUpdatePacket> updates;
                for (int n = 0; n < 32 && it != pending.end() && it->first.first == id; ++n) {
                    auto item = pending.extract(it++);
                    auto &v = item.mapped();
                    if (v.epoch.generation != s.zone.generation || v.epoch.zone_manager_id != s.zone.zone_manager_id)
                        continue;
                    auto &a = v.packet;
                    stamp(a, s.zone, v.frame);
                    latest[item.key()] = a;
                    updates.push_back(std::move(a));
                }
                if (!updates.empty())
                    publish(p, s, now, updates);
                if (p.clock.monotonic() - start >= 10ms)
                    return true;
            }
        }
        return true;
    }
    bool deliver(Ports &p, int id, const std::vector<GhostBusEnvelope> &items) {
        auto *target = p.state.zones.find_by_id(id);
        if (!target)
            return false;
        for (auto &e : items) {
            auto it = local.find(id);
            if (e.target_zone_id != id || it == local.end() || it->second.expires_utc <= p.clock.utc() ||
                it->second.zone.generation != e.target_zone_generation ||
                it->second.zone.zone_manager_id != e.target_zone_manager_id)
                return false;
            if (e.kind == Kind::remove) {
                auto a = ghost_codec::decode<EntityGhostRemovePacket>(e);
                if (!a || !p.send_control(target->peer, *a))
                    return false;
            } else if (e.kind == Kind::update) {
                auto a = ghost_codec::decode<EntityGhostUpdatePacket>(e);
                if (!a || !finite(*a))
                    return false;
                auto from = gameshared::ZoneCoordinateFrame::create(a->coordinate_protocol_version,
                                                                    {a->origin_x, a->origin_y, a->origin_z});
                auto &dest = target->coordinate_frame;
                gameshared::ZoneCoordinateFrame to{{dest.origin_x, dest.origin_y, dest.origin_z}};
                if (!from)
                    return false;
                auto xyz = from->translate_to(to, {a->x, a->y, a->z});
                if (!xyz)
                    return false;
                a->coordinate_protocol_version = 1;
                a->origin_x = dest.origin_x;
                a->origin_y = dest.origin_y;
                a->origin_z = dest.origin_z;
                a->x = (*xyz)[0];
                a->y = (*xyz)[1];
                a->z = (*xyz)[2];
                if (!p.send_control(target->peer, *a))
                    return false;
            } else
                return false;
        }
        return true;
    }
    void request(IGhostTopology &bus, const Lease &s, const Lease &d, std::uint64_t g, Time now) {
        if (!allowed(s.zone.zone_id, d.zone.zone_id, now))
            return;
        try {
            bus.try_publish_snapshot_request(ghost_codec::envelope(s, d, g, 1, Kind::snapshot_request, {}, now), d,
                                             500ms);
        } catch (const std::exception &) {
        }
    }
    void require(int target, Time now) {
        for (auto id : global_ids)
            if (allowed(id, target, now))
                required.emplace(id, target);
    }
    void request_history(IGhostTopology &bus, const Lease &d, Time now) {
        for (auto id : global_ids) {
            Lease s;
            Key key{id, d.zone.zone_id};
            if (id == d.zone.zone_id || !fresh(bus, GhostLeaseRole::relay, id, s) || !allowed(id, key.second, now))
                continue;
            auto g = generations.find(key);
            request(bus, s, d, g == generations.end() ? static_cast<std::uint64_t>(s.fencing_token) : g->second, now);
        }
    }
    void recover_source(Ports &p, IGhostTopology &bus, const Lease &s, Time now) {
        try {
            for (int id : bus.get_known_targets(s.zone.zone_id)) {
                Lease d;
                if (id == s.zone.zone_id || !fresh(bus, GhostLeaseRole::delivery, id, d) ||
                    !allowed(s.zone.zone_id, id, now))
                    continue;
                auto &r = new_route(p, s, d, now);
                if (!snapshot(bus, s, d, r, now))
                    routes.erase({s.zone.zone_id, id});
            }
        } catch (const std::exception &) {
        }
    }
    void read_control(Ports &p, IGhostTopology &bus, const Lease &s, Time now) {
        int id = s.zone.zone_id;
        auto &cursor = cursors.at({GhostLeaseRole::relay, id});
        for (auto &row : bus.read_control(id, cursor, 128)) {
            auto e = parse_ghost_stream_entry(row);
            Lease d;
            if (e && e->kind == Kind::snapshot_request && e->source_zone_id == id &&
                e->source_gateway_id == p.config.gateway_id && e->source_zone_manager_id == s.zone.zone_manager_id &&
                e->source_zone_generation == s.zone.generation && e->source_relay_fence == s.fencing_token &&
                allowed(id, e->target_zone_id, now) &&
                read_lease(bus, GhostLeaseRole::delivery, e->target_zone_id, d, e->target_delivery_fence,
                           [&](const Lease &l) {
                               return l.fencing_token == e->target_delivery_fence && l.expires_utc > now &&
                                      l.zone.zone_manager_id == e->target_zone_manager_id &&
                                      l.zone.generation == e->target_zone_generation;
                           }) &&
                d.expires_utc > now && d.fencing_token == e->target_delivery_fence &&
                d.zone.zone_manager_id == e->target_zone_manager_id && d.zone.generation == e->target_zone_generation &&
                d.zone.generation == global.at(e->target_zone_id).zone.generation &&
                d.zone.zone_manager_id == global.at(e->target_zone_id).zone.zone_manager_id) {
                Key key{id, e->target_zone_id};
                if (!generations.contains(key) || GhostRelayRouter::newer(e->stream_generation, generations.at(key)))
                    generations[key] = e->stream_generation;
                auto &r = new_route(p, s, d, now);
                if (!snapshot(bus, s, d, r, now)) {
                    routes.erase(key);
                    break;
                }
            }
            cursor = row.id;
        }
    }
    void read_data(Ports &p, IGhostTopology &bus, const Lease &d, Time now) {
        int id = d.zone.zone_id;
        auto &cursor = cursors.at({GhostLeaseRole::delivery, id});
        for (auto &row : bus.read(id, cursor, 128)) {
            auto e = parse_ghost_stream_entry(row);
            Lease s;
            if (e && e->target_zone_id == id && e->target_zone_manager_id == d.zone.zone_manager_id &&
                e->target_zone_generation == d.zone.generation && allowed(e->source_zone_id, id, now) &&
                global.at(e->source_zone_id).zone.zone_manager_id == e->source_zone_manager_id &&
                global.at(e->source_zone_id).zone.generation == e->source_zone_generation &&
                read_lease(
                    bus, GhostLeaseRole::relay, e->source_zone_id, s, e->source_relay_fence, [&](const Lease &l) {
                        return l.fencing_token == e->source_relay_fence && l.gateway_id == e->source_gateway_id &&
                               l.zone.zone_manager_id == e->source_zone_manager_id &&
                               l.zone.generation == e->source_zone_generation && l.expires_utc > now;
                    })) {
                Key key{e->source_zone_id, id};
                bool needs =
                    required.contains(key) && e->kind != Kind::snapshot_begin && !router.pending(key.first, id);
                if (!needs) {
                    auto result = router.route(*e, s, d, now, [&](const auto &items) { return deliver(p, id, items); });
                    if (result == GhostRouteResult::retry)
                        break;
                    needs = result == GhostRouteResult::desynchronized;
                    if (result == GhostRouteResult::applied && e->kind == Kind::snapshot_end)
                        required.erase(key);
                }
                if (needs && e->source_relay_fence == s.fencing_token && e->target_delivery_fence == d.fencing_token)
                    request(bus, s, d, e->stream_generation, now);
            }
            cursor = row.id;
        }
    }
    void tick(Ports &p, Time now) {
        auto &bus = *p.stores->ghost_topology;
        try {
            memo.clear();
            announce(p, bus, now);
            if (!store_offset)
                return; // Queued ghosts wait for the first reading of the Redis clock.
            if (direct_armed)
                return tick_direct(p, bus, now);
            if (!flush(p, now))
                return;
            memo.clear();
            if (waiting(now, next_tick, 250ms))
                return;
            next_tick = now + 250ms;
            std::vector<int> ids, acquired_targets;
            std::vector<Lease> acquired_sources;
            for (auto id : local_ids)
                ids.push_back(id);
            for (int id : ids) {
                const auto epoch = refresh_local(p, id, now);
                if (epoch == EpochStatus::unavailable)
                    return;
                if (epoch == EpochStatus::stale)
                    continue;
                for (auto role : {GhostLeaseRole::relay, GhostLeaseRole::delivery}) {
                    auto key = std::pair{role, id};
                    auto old = leases.find(key);
                    auto previous = old == leases.end() ? 0 : old->second.fencing_token;
                    if (!ensure(bus, local.at(id).zone, role, p.config.gateway_id, now)) {
                        if (role == GhostLeaseRole::relay)
                            forget_source(id);
                    } else if (previous != leases.at(key).fencing_token) {
                        if (role == GhostLeaseRole::relay)
                            acquired_sources.push_back(leases.at(key));
                        else {
                            require(id, now);
                            acquired_targets.push_back(id);
                        }
                    }
                }
            }
            for (auto &s : acquired_sources)
                recover_source(p, bus, s, now);
            for (auto id : relay_ids)
                read_control(p, bus, leases.at({GhostLeaseRole::relay, id}), now);
            for (int id : acquired_targets) {
                auto key = std::pair{GhostLeaseRole::delivery, id};
                try {
                    if (bus.has_gameplay_history(id))
                        request_history(bus, leases.at(key), now);
                } catch (const std::exception &) {
                    delivery_ids.remove(id);
                    auto lease = leases.extract(key);
                    if (!lease.empty())
                        try {
                            bus.try_release(lease.mapped());
                        } catch (const std::exception &) {
                        }
                }
            }
            for (auto id : delivery_ids)
                read_data(p, bus, leases.at({GhostLeaseRole::delivery, id}), now);
            for (auto &r : router.recovery(now)) {
                Lease s;
                auto it = leases.find({GhostLeaseRole::delivery, r.target});
                if (it != leases.end() && it->second.fencing_token == r.delivery &&
                    it->second.zone.generation == r.target_generation &&
                    it->second.zone.zone_manager_id == r.target_manager &&
                    read_lease(bus, GhostLeaseRole::relay, r.source, s, r.relay,
                               [&](const Lease &l) {
                                   return l.fencing_token == r.relay && l.zone.generation == r.source_generation &&
                                          l.zone.zone_manager_id == r.source_manager && l.expires_utc > now;
                               }) &&
                    s.fencing_token == r.relay && s.zone.generation == r.source_generation &&
                    s.zone.zone_manager_id == r.source_manager)
                    request(bus, s, it->second, r.generation, now);
            }
        } catch (const std::exception &) {
            leases.clear();
            relay_ids.clear();
            delivery_ids.clear();
        }
    }

    bool replace(Ports &p, const zone_rpc::RuntimeZoneTopologyReply &reply, common::AuthTime now) {
        std::map<int, GhostRuntimeZoneTopologyEntry> snapshot;
        std::set<std::string> managers;
        for (auto &z : reply.zones()) {
            auto ms = z.expires_unix_time_ms();
            if (ms < -62135596800000LL || ms > 253402300799999LL)
                return false;
            common::AuthTime expiry{std::chrono::milliseconds(ms)};
            if (z.runtime_zone_id() < 1 || z.runtime_zone_id() > 255 || z.generation() <= 0 || z.port() < 1 ||
                z.port() > 65535 || expiry <= now || !store_detail::canonical(z.manager_zone_id(), 128, true) ||
                !store_detail::canonical(z.zone_name(), 128, true) || !managers.insert(z.manager_zone_id()).second ||
                snapshot.contains(z.runtime_zone_id()))
                return false;
            snapshot.emplace(z.runtime_zone_id(),
                             GhostRuntimeZoneTopologyEntry{{z.runtime_zone_id(), z.manager_zone_id(), z.generation()},
                                                           z.zone_name(),
                                                           z.ip(),
                                                           z.port(),
                                                           expiry});
        }
        global.swap(snapshot);
        global_ids.clear();
        for (const auto &zone : reply.zones())
            global_ids.add(zone.runtime_zone_id());
        for (auto id : local_ids) {
            const auto &registered = local.at(id);
            auto current = global.find(id);
            if (current == global.end() || current->second.zone.generation != registered.zone.generation ||
                current->second.zone.zone_manager_id != registered.zone.zone_manager_id ||
                current->second.zone_name != registered.zone_name)
                remove_zone(p, id);
        }
        return true;
    }

    void refresh(Ports &p) {
        auto now = p.clock.utc();
        if (discovery.valid()) {
            if (discovery.wait_for(0s) != std::future_status::ready)
                return;
            try {
                next_refresh = now + (replace(p, discovery.get(), now) ? 2000ms : 500ms);
            } catch (const std::exception &) {
                next_refresh = now + 500ms;
            }
        }
        if (waiting(now, next_refresh, 2s))
            return;
        try {
            auto job = std::make_shared<std::packaged_task<zone_rpc::RuntimeZoneTopologyReply(std::stop_token)>>(
                [address = p.config.zone_manager_address](std::stop_token cancel) {
                    return placement_get_topology(address, 12s, cancel);
                });
            auto reply = job->get_future();
            submit_zone_query(p, [job](std::stop_token cancel) { (*job)(cancel); });
            discovery = std::move(reply);
        } catch (const std::exception &) {
            next_refresh = now + 500ms;
        }
    }

    bool ensure(IGhostTopology &bus, const GhostZoneEpoch &epoch, GhostLeaseRole role, std::string_view gateway,
                common::AuthTime now) {
        auto key = std::pair{role, epoch.zone_id};
        auto it = leases.find(key);
        try {
            if (it != leases.end() && it->second.zone.generation == epoch.generation &&
                it->second.zone.zone_manager_id == epoch.zone_manager_id) {
                if (it->second.expires_utc - now > 2500ms)
                    return true;
                memo.erase(key);
                if (auto renewed = bus.try_renew(it->second, 5s)) {
                    it->second = *renewed;
                    return true;
                }
                forget_lease(role, epoch.zone_id);
            }
            memo.erase(key);
            auto acquired = bus.try_acquire(role, epoch, gateway, 5s);
            if (!acquired)
                return false;
            ordered_ids(role).add(epoch.zone_id);
            leases[key] = *acquired;
            cursors[key] = "0-0";
            return true;
        } catch (const std::exception &) {
            memo.erase(key);
            forget_lease(role, epoch.zone_id);
            return false;
        }
    }
};

std::vector<GhostRuntimeZoneTopologyEntry> snapshot_global(const Ports &p, common::AuthTime now) {
    std::vector<GhostRuntimeZoneTopologyEntry> result;
    if (p.topology)
        for (auto &[id, entry] : p.topology->global)
            if (entry.expires_utc > now)
                result.push_back(entry);
    return result;
}
std::optional<GhostRuntimeZoneTopologyEntry> resolve_global(const Ports &p, std::string_view manager,
                                                            std::string_view name, common::AuthTime now) {
    if (!p.topology || !store_detail::canonical(manager, 128, true) || !store_detail::canonical(name, 128, true))
        return {};
    std::optional<GhostRuntimeZoneTopologyEntry> match;
    for (auto &[id, entry] : p.topology->global) {
        if (entry.expires_utc <= now || entry.zone.zone_manager_id != manager || entry.zone_name != name)
            continue;
        if (match)
            return {};
        match = entry;
    }
    return match;
}
std::size_t pending_ghost_updates(const Ports &p) { return p.topology ? p.topology->pending.size() : 0; }
std::uint64_t dropped_ghost_updates(const Ports &p) { return p.topology ? p.topology->dropped : 0; }
void register_topology(Ports &p) {
    register_targeted_forwarding(p);
    for (auto [side, channel] :
         {std::pair{SocketSide::client, 1U}, std::pair{SocketSide::zone, 1U}}) {
        p.subscribe<EntityGhostUpdatePacket>(
            side, channel, [&p](PacketSource from, const EntityGhostUpdatePacket &packet) {
                auto *source = p.state.zones.find_by_peer(from.peer);
                if (!source || !finite(packet))
                    return;
                if (!p.stores || !p.stores->ghost_topology)
                    return direct(p, *source, packet);
                if (!p.topology)
                    return;
                auto &rt = *p.topology;
                auto local = rt.local.find(source->zone_id);
                if (local == rt.local.end() || local->second.zone.zone_manager_id != source->zone_manager_id)
                    return;
                if (rt.direct_armed)
                    return rt.send_direct(p, *source, local->second.zone, packet, p.clock.utc());
                auto key = std::pair{source->zone_id, packet.entity_id};
                if (rt.pending.size() >= 16384 && !rt.pending.contains(key)) {
                    ++rt.dropped;
                    return;
                }
                rt.pending[key] = {local->second.zone, source->coordinate_frame, packet};
            });
        p.subscribe<EntityGhostRemovePacket>(side, channel,
                                             [&p](PacketSource from, const EntityGhostRemovePacket &packet) {
                                                 auto *source = p.state.zones.find_by_peer(from.peer);
                                                 if (!source)
                                                     return;
                                                 if (!p.stores || !p.stores->ghost_topology)
                                                     return direct(p, *source, packet);
                                                 if (p.topology)
                                                     p.topology->removal(p, *source, packet);
                                             });
    }
    p.on(Start::transient_state, [&p] { p.topology = std::make_shared<TopologyRuntime>(p.config.gateway_id); });
    p.on(Stage::ghost_refresh, [&p] {
        if (p.topology && p.stores && p.stores->ghost_topology)
            p.topology->refresh(p);
    });
    p.on(Stage::ghost_drain, [&p] {
        if (p.topology && p.stores && p.stores->ghost_topology)
            p.topology->tick(p, p.clock.utc());
    });
    p.on(Stop::zone_manager, [&p] {
        if (!p.topology || !p.stores || !p.stores->ghost_topology)
            return;
        // Each release may block for a whole Redis timeout. Leases not released in time expire by themselves.
        const auto deadline = p.clock.monotonic() + std::chrono::seconds(1);
        for (auto role : {GhostLeaseRole::relay, GhostLeaseRole::delivery}) {
            for (auto id : p.topology->ordered_ids(role)) {
                if (p.clock.monotonic() >= deadline || redis_lost_during_stop(p))
                    break;
                try {
                    p.stores->ghost_topology->try_release(p.topology->leases.at({role, id}));
                } catch (const std::exception &) {
                }
            }
        }
        p.topology->leases.clear();
        if (p.clock.monotonic() < deadline && !redis_lost_during_stop(p))
            try {
                p.stores->ghost_topology->retire_gateway(p.topology->instance);
            } catch (const std::exception &) {
            }
    });
    p.on(Stop::transient_state, [&p] { p.topology.reset(); });
}

void remove_zone(Ports &p, std::int32_t id) {
    if (!p.topology)
        return;
    auto &runtime = *p.topology;
    for (auto role : {GhostLeaseRole::relay, GhostLeaseRole::delivery}) {
        auto key = std::pair{role, id};
        if (auto lease = runtime.leases.extract(key); !lease.empty() && p.stores && p.stores->ghost_topology) {
            try {
                p.stores->ghost_topology->try_release(lease.mapped());
            } catch (const std::exception &) {
            }
        }
        runtime.ordered_ids(role).remove(id);
        runtime.memo.erase(key);
        runtime.cursors.erase(key);
    }
    runtime.local_ids.remove(id);
    runtime.local.erase(id);
    runtime.router.forget(id);
    std::erase_if(runtime.latest, [id](const auto &r) { return r.first.first == id; });
    std::erase_if(runtime.routes, [id](const auto &r) { return r.first.first == id || r.first.second == id; });
    std::erase_if(runtime.required, [id](const auto &r) { return r.first == id || r.second == id; });
    std::erase_if(runtime.pending, [id](const auto &row) { return row.first.first == id; });
    std::erase_if(runtime.removals, [id](const auto &row) { return row.first.first == id; });
    std::erase_if(runtime.direct_streams, [id](const auto &row) { return row.first.first == id; });
}

bool verify_zone_registration(Ports &p, std::int32_t id, std::string_view manager, std::string_view name,
                              std::int64_t generation) {
    if (!p.stores)
        return false;
    if (!p.stores->ghost_topology)
        return p.config.redis_connection.empty();
    if (!p.topology || !p.stores->zone_epochs)
        return false;
    GhostRuntimeZoneTopologyEntry entry;
    auto now = p.clock.utc();
    auto &rt = *p.topology;
    try {
        if (!p.stores->zone_epochs->try_resolve(id, manager, name, now, entry) || entry.zone.generation != generation)
            return false;
    } catch (const std::exception &) {
        rt.suspend_epoch_authority();
        return false;
    }
    if (!rt.store_offset) {
        rt.next_announce = {}; // Redis has just answered.
        rt.announce(p, *p.stores->ghost_topology, now);
    }
    if (!rt.store_offset)
        return false; // Redis does not answer. The Zone registers again.
    rt.memo.clear();
    if (auto prev = rt.local.find(id); prev != rt.local.end() && (prev->second.zone.generation != generation ||
                                                                  prev->second.zone.zone_manager_id != manager))
        remove_zone(p, id);
    rt.publish_entry(entry);
    auto &bus = *p.stores->ghost_topology;
    bool had_relay = rt.leases.contains({GhostLeaseRole::relay, id});
    if (rt.ensure(bus, entry.zone, GhostLeaseRole::relay, p.config.gateway_id, now) && !had_relay &&
        !rt.direct_armed)
        rt.recover_source(p, bus, rt.leases.at({GhostLeaseRole::relay, id}), now);
    bool had_delivery = rt.leases.contains({GhostLeaseRole::delivery, id});
    if (rt.ensure(bus, entry.zone, GhostLeaseRole::delivery, p.config.gateway_id, now) && !had_delivery) {
        try {
            rt.require(id, now);
            if (!rt.direct_armed && bus.has_gameplay_history(id))
                rt.request_history(bus, rt.leases.at({GhostLeaseRole::delivery, id}), now);
        } catch (const std::exception &) {
            remove_zone(p, id);
            return false;
        }
    }
    for (auto target : rt.delivery_ids)
        if (rt.allowed(id, target, now))
            rt.required.emplace(id, target);
    return true;
}
} // namespace seamless::gateway
#include <algorithm>
#include <array>
namespace seamless::gateway {
namespace {
const ZoneAdjacency &graph(const Ports &p) {
    static const ZoneAdjacency defaults;
    return p.topology ? p.topology->adjacency : defaults;
}
bool starter(std::string_view name) {
    for (auto candidate : {"StarterTown", "StarterTownWest", "StarterTownEast", "StarterTownSouth"})
        if (gameshared::equals_ordinal_ignore_case(name, candidate))
            return true;
    return false;
}
} // namespace
void register_zone_pair(Ports &p, std::string_view source, std::string_view target) {
    p.topology->adjacency.pair(source, target);
}
void register_isolated_zone(Ports &p, std::string_view zone) { p.topology->adjacency.isolate(zone); }
bool named_starter_town_transfer_allowed(Ports &p, std::string_view source, std::string_view target) {
    return !starter(source) || !starter(target) || graph(p).adjacent(source, target);
}
} // namespace seamless::gateway
