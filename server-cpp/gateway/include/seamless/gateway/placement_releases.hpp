#pragma once
#include <seamless/gateway/ports.hpp>
#include <list>

namespace seamless::gateway {
// ReleaseZone has its own bounded executor, independent of GetZone.
class PlacementReleases {
    enum class Outcome { pending, released, no_reservation, failed };
    struct Job {
        std::weak_ptr<GatewaySession> session_reference;
        std::string session_id;
        std::int64_t owner, version;
        std::atomic<Outcome> outcome{Outcome::pending};
        Job(const GatewaySession &session)
            : session_id(session.session_id), owner(session.zone_reservation_owner_fencing_token),
              version(session.zone_reservation_query_version) {}
    };
    std::list<Job> jobs_;
    std::unique_ptr<WorkerExecutor> workers_;
    std::uint64_t generation_{};
    bool accepting_{};
public:
    static constexpr unsigned concurrency=4, outstanding_limit=128;
    enum class Submission { accepted, unnecessary, full, closed };
    ~PlacementReleases() { stop(); }
    void start(std::uint64_t generation);
    Submission submit(Ports &, const GatewaySession &);
    void drain(Ports &);
    void close_intake() { accepting_=false; }
    void cancel();
    bool join_until(JoinDeadline);
    void stop();
};
std::shared_ptr<PlacementReleases> register_placement_releases(Ports &);
}
