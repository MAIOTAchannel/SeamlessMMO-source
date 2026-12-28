#include <seamless/gateway/stores_validation.hpp>
#include <seamless/gateway/topology_router.hpp>

namespace seamless::gateway {
using namespace std::chrono_literals;
using R = GhostRouteResult;
using K = GhostEnvelopeKind;
namespace {
std::uint64_t next(std::uint64_t n) { return n == UINT64_MAX ? 1 : n + 1; }
bool valid(const GhostBusEnvelope &e, common::AuthTime now) {
    using store_detail::canonical;
    return canonical(e.message_id, 128, true) && canonical(e.source_gateway_id, 128, true) &&
           canonical(e.source_zone_manager_id, 128, true) && canonical(e.target_zone_manager_id, 128, true) &&
           e.source_zone_id >= 0 && e.target_zone_id >= 0 && e.source_zone_generation > 0 &&
           e.target_zone_generation > 0 && e.source_relay_fence > 0 && e.target_delivery_fence > 0 &&
           e.stream_generation && e.stream_sequence && e.kind >= K::update && e.kind <= K::snapshot_request &&
           e.payload.size() <= 65536 && e.created_utc < e.expires_utc && e.created_utc <= now + 30s &&
           e.expires_utc > now && e.expires_utc <= now + 5min &&
           !(e.source_zone_id == e.target_zone_id && e.source_zone_manager_id == e.target_zone_manager_id &&
             e.source_zone_generation == e.target_zone_generation) &&
           (e.kind >= K::snapshot_begin ? e.payload.empty() : !e.payload.empty());
}
} // namespace
void GhostRelayRouter::sweep(common::AuthTime now) {
    // Same result as GhostRelayRouter.cs Sweep: every id whose expiry is not after now is forgotten.
    while (!seen_expiry_.empty() && seen_expiry_.top().first <= now) {
        auto row = seen_.find(seen_expiry_.top().second);
        if (row != seen_.end() && row->second <= now)
            seen_.erase(row);
        seen_expiry_.pop();
    }
    for (auto pair : pending_order_) {
        if (pending_.at(pair).expiry <= now) {
            unsynchronized_.add(pair);
            pending_.erase(pair);
            pending_order_.remove(pair);
        }
    }
}
R GhostRelayRouter::route(const GhostBusEnvelope &e, const GhostTopologyLease &s, const GhostTopologyLease &d,
                          common::AuthTime now, const Apply &apply,
                          const std::function<bool(const GhostBusEnvelope &)> &control) {
    sweep(now);
    if (!valid(e, now) || seen_.contains(e.message_id) || s.role != GhostLeaseRole::relay ||
        s.gateway_id != e.source_gateway_id || s.fencing_token != e.source_relay_fence ||
        s.zone.zone_id != e.source_zone_id || s.zone.zone_manager_id != e.source_zone_manager_id ||
        s.zone.generation != e.source_zone_generation || s.expires_utc <= now || d.role != GhostLeaseRole::delivery ||
        d.gateway_id != gateway_ || d.fencing_token != e.target_delivery_fence || d.zone.zone_id != e.target_zone_id ||
        d.zone.zone_manager_id != e.target_zone_manager_id || d.zone.generation != e.target_zone_generation ||
        d.expires_utc <= now)
        return R::rejected;
    Pair pair{e.source_zone_id, e.target_zone_id};
    GhostStream stream{pair.first,
                       pair.second,
                       e.source_zone_manager_id,
                       e.target_zone_manager_id,
                       e.source_zone_generation,
                       e.source_relay_fence,
                       e.target_zone_generation,
                       e.target_delivery_fence,
                       e.stream_generation};
    auto seen = [&](R r) {
        seen_[e.message_id] = e.expires_utc;
        seen_expiry_.emplace(e.expires_utc, e.message_id);
        return r;
    };
    auto desync = [&] {
        pending_.erase(pair);
        pending_order_.remove(pair);
        unsynchronized_.add(pair);
        return R::desynchronized;
    };
    if (e.kind == K::snapshot_request)
        return control && control(e) ? seen(R::control) : R::retry;
    auto active = active_.find(pair);
    if (e.kind == K::snapshot_begin) {
        if (active != active_.end()) {
            auto previous = active->second;
            previous.generation = stream.generation;
            if (previous != stream) {
                pending_.erase(pair);
                pending_order_.remove(pair);
                latest_.erase(pair);
                unsynchronized_.add(pair);
            }
        }
        if (auto it = pending_.find(pair); it != pending_.end()) {
            auto g = it->second.identity.generation;
            if (!(g == stream.generation ? newer(e.stream_sequence, it->second.begin) : newer(stream.generation, g)))
                return R::rejected;
        }
        if (auto it = latest_.find(pair); it != latest_.end()) {
            if (it->second != stream.generation && !newer(stream.generation, it->second))
                return R::rejected;
            auto mark = marks_.find(stream);
            if (it->second == stream.generation && mark != marks_.end() &&
                !newer(e.stream_sequence, mark->second.sequence))
                return R::rejected;
        }
        pending_order_.add(pair);
        pending_[pair] = {stream, e.stream_sequence, e.stream_sequence, e.expires_utc, {}};
        unsynchronized_.remove(pair);
        latest_[pair] = stream.generation;
        active_[pair] = stream;
        return seen(R::buffered);
    }
    if (auto it = pending_.find(pair); it != pending_.end()) {
        auto &p = it->second;
        if (p.identity != stream) {
            active_[pair] = stream;
            return desync();
        }
        if (e.stream_sequence != next(p.last))
            return desync();
        if (e.kind == K::snapshot_end) {
            if (!apply(p.items))
                return R::retry;
            pending_.erase(it);
            pending_order_.remove(pair);
            // Only this stream's mark is still needed. latest_ refuses a snapshot of an older generation, and any
            // other late row of one finds active_ changed, which blocks the pair until the next newer snapshot.
            for (auto mark = marks_.lower_bound({pair.first, pair.second, "", "", INT64_MIN, INT64_MIN, INT64_MIN,
                                                 INT64_MIN, 0});
                 mark != marks_.end() && mark->first.source == pair.first && mark->first.target == pair.second;)
                mark = mark->first == stream ? std::next(mark) : marks_.erase(mark);
            marks_[stream] = {e.stream_sequence, false};
            return seen(R::applied);
        }
        p.last = e.stream_sequence;
        p.expiry = e.expires_utc;
        p.items.push_back(e);
        return seen(R::buffered);
    }
    if (active != active_.end() && active->second != stream) {
        active->second = stream;
        return desync();
    }
    if (unsynchronized_.contains(pair) || e.kind == K::snapshot_end)
        return R::desynchronized;
    if (auto it = latest_.find(pair);
        it != latest_.end() && it->second != stream.generation && !newer(stream.generation, it->second))
        return R::rejected;
    latest_[pair] = stream.generation;
    active_.try_emplace(pair, stream);
    if (auto mark = marks_.find(stream); mark != marks_.end()) {
        if ((mark->second.removed && e.kind == K::update) || !newer(e.stream_sequence, mark->second.sequence))
            return R::rejected;
        if (e.stream_sequence != next(mark->second.sequence))
            return desync();
    }
    if (!apply({e}))
        return R::retry;
    marks_[stream] = {e.stream_sequence, e.kind == K::remove};
    return seen(R::applied);
}
std::vector<GhostStream> GhostRelayRouter::recovery(common::AuthTime now) {
    sweep(now);
    std::vector<GhostStream> result;
    for (auto pair : unsynchronized_)
        if (auto it = active_.find(pair); it != active_.end())
            result.push_back(it->second);
    return result;
}
void GhostRelayRouter::forget(int id) {
    auto affected = [id](auto pair) { return pair.first == id || pair.second == id; };
    auto row = [&](const auto &r) { return affected(r.first); };
    std::erase_if(active_, row);
    std::erase_if(pending_, row);
    std::erase_if(latest_, row);
    for (auto pair : unsynchronized_)
        if (affected(pair))
            unsynchronized_.remove(pair);
    for (auto pair : pending_order_)
        if (affected(pair))
            pending_order_.remove(pair);
    std::erase_if(marks_, [id](const auto &r) { return r.first.source == id || r.first.target == id; });
}
} // namespace seamless::gateway
