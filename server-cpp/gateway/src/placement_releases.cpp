#include <seamless/gateway/placement_releases.hpp>
#include <seamless/gateway/placement_rpc.hpp>
#include <seamless/gateway/placement_fence.hpp>
#include <algorithm>

namespace seamless::gateway {
namespace {
void report_expiring(std::size_t count) {
    if (count)
        std::fprintf(stderr, "[WARN] ZoneManager ReleaseZone incomplete for %zu reservation(s); relying on TTL.\n", count);
}
}
void PlacementReleases::start(std::uint64_t generation) {
    stop();
    workers_=std::make_unique<WorkerExecutor>(concurrency);
    generation_=generation;
    accepting_=true;
}
void PlacementReleases::cancel() {
    close_intake();
    if (workers_) workers_->request_stop();
}
void PlacementReleases::stop() {
    cancel();
    if (!join_until(std::chrono::steady_clock::now()+std::chrono::seconds(5)))
        std::_Exit(EXIT_FAILURE);
}
PlacementReleases::Submission PlacementReleases::submit(Ports &ports, const GatewaySession &session) {
    if (!accepting_ || generation_!=ports.state.generation) return Submission::closed;
    drain(ports);
    const auto owner=session.zone_reservation_owner_fencing_token;
    const auto version=session.zone_reservation_query_version;
    if (!valid_zone_query(owner,version)) return Submission::unnecessary;
    for (const auto &job:jobs_)
        if (job.session_id==session.session_id && job.owner==owner && job.version==version)
            return Submission::accepted;
    if (jobs_.size()>=outstanding_limit) return Submission::full;

    auto &job=jobs_.emplace_back(session);
    auto indexed=ports.state.sessions.retain_by_id(session.session_id);
    if (indexed.get()==&session) job.session_reference=indexed;
    try {
        workers_->submit([&job,address=ports.config.zone_manager_address](std::stop_token stop) {
            auto outcome=Outcome::failed;
            try {
                outcome=placement_release_zone(address,job.session_id,job.owner,job.version,stop)>0
                    ? Outcome::released : Outcome::no_reservation;
            } catch (...) {
                // The fenced reservation expires by TTL if the ReleaseZone reply is unavailable.
            }
            job.outcome=outcome;
        });
    } catch (...) {
        jobs_.pop_back();
        return Submission::closed;
    }
    return Submission::accepted;
}
void PlacementReleases::drain(Ports &ports) {
    if (ports.state.generation!=generation_) {
        stop();
        return;
    }
    std::size_t failed=0;
    jobs_.remove_if([&](const Job &job) {
        const auto outcome=job.outcome.load();
        if (outcome==Outcome::pending) return false;
        if (outcome==Outcome::failed) ++failed;
        if (outcome==Outcome::released) {
            auto s=job.session_reference.lock();
            if (s && s->zone_reservation_owner_fencing_token==job.owner &&
                s->zone_reservation_query_version==job.version) {
                s->zone_reservation_owner_fencing_token=0;
                s->zone_reservation_query_version=0;
            }
        }
        return true;
    });
    report_expiring(failed);
}
bool PlacementReleases::join_until(JoinDeadline deadline) {
    if (workers_ && !workers_->join_until(deadline)) return false;
    report_expiring(static_cast<std::size_t>(std::count_if(jobs_.begin(),jobs_.end(),[](const Job &job) {
        const auto outcome=job.outcome.load();
        return outcome==Outcome::pending || outcome==Outcome::failed;
    })));
    jobs_.clear();
    workers_.reset();
    generation_=0;
    return true;
}
std::shared_ptr<PlacementReleases> register_placement_releases(Ports &ports) {
    auto releases = std::make_shared<PlacementReleases>();
    ports.on(Start::zone_manager, [&ports, releases] { releases->start(ports.state.generation); });
    ports.on(Stage::player_query, [&ports, releases] { releases->drain(ports); });
    ports.on(Stop::zone_manager, [releases] { releases->cancel(); });
    ports.register_executor("ZoneManager ReleaseZone", {
        [releases] { releases->close_intake(); }, [releases] { releases->cancel(); },
        [releases](JoinDeadline deadline) { return releases->join_until(deadline); }
    });
    return releases;
}
}
