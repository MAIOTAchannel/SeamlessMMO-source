#pragma once
#include "stores_topology.hpp"
#include <queue>
#include <set>
#include <tuple>
#include <unordered_map>

namespace seamless::gateway {
enum class GhostRouteResult { rejected, buffered, applied, retry, control, desynchronized };
struct GhostStream {
    int source{}, target{};
    std::string source_manager, target_manager;
    std::int64_t source_generation{}, relay{}, target_generation{}, delivery{};
    std::uint64_t generation{};
    auto operator<=>(const GhostStream &) const = default;
};
class GhostRelayRouter {
    using Pair = std::pair<int, int>;
    struct Pending {
        GhostStream identity;
        std::uint64_t begin, last;
        common::AuthTime expiry;
        std::vector<GhostBusEnvelope> items;
    };
    struct Mark {
        std::uint64_t sequence;
        bool removed;
    };
    std::string gateway_;
    std::unordered_map<std::string, common::AuthTime> seen_;
    // Earliest expiry first. sweep() runs for every routed row, so it must not walk seen_:
    // with a few hundred players the walk took most of the gateway loop and delayed logins.
    using SeenExpiry = std::pair<common::AuthTime, std::string>;
    std::priority_queue<SeenExpiry, std::vector<SeenExpiry>, std::greater<>> seen_expiry_;
    std::map<Pair, Pending> pending_;
    struct PairHash {
        std::size_t operator()(Pair key) const {
            return std::hash<std::uint64_t>{}((std::uint64_t(static_cast<std::uint32_t>(key.first)) << 32) |
                                              static_cast<std::uint32_t>(key.second));
        }
    };
    common::DotnetHashSet<Pair, common::DotnetRuntime::net10, PairHash> unsynchronized_, pending_order_;
    std::map<Pair, std::uint64_t> latest_;
    std::map<Pair, GhostStream> active_;
    std::map<GhostStream, Mark> marks_;
    void sweep(common::AuthTime now);

  public:
    explicit GhostRelayRouter(std::string gateway) : gateway_(std::move(gateway)) {}
    static bool newer(std::uint64_t candidate, std::uint64_t current) {
        return candidate != current && candidate - current < (std::uint64_t{1} << 63);
    }
    using Apply = std::function<bool(const std::vector<GhostBusEnvelope> &)>;
    GhostRouteResult route(const GhostBusEnvelope &, const GhostTopologyLease &source,
                           const GhostTopologyLease &delivery, common::AuthTime now, const Apply &apply,
                           const std::function<bool(const GhostBusEnvelope &)> &control = {});
    std::size_t mark_count() const { return marks_.size(); }
    bool pending(int source, int target) const { return pending_.contains({source, target}); }
    std::vector<GhostStream> recovery(common::AuthTime now);
    void forget(int zone);
};
} // namespace seamless::gateway
