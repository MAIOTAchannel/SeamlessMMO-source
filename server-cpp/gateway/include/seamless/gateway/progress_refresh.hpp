#pragma once
#include "progress_projection.hpp"
#include <set>

namespace seamless::gateway {
// RemoteGatewayAdmissionBridge.cs:487-517,1149-1177. Main-thread callbacks.
// stage returns a publisher. Publishing occurs only after any required HTTP Ack succeeds.
struct ProgressRefreshContext {
    std::shared_ptr<void> gather_fence;
    std::function<bool()> source_current;
    std::function<bool(const GatewaySession &,const RemoteProgressConsumer &)> matches_unindexed_target;
    using Publish=std::function<bool(Ports &,GatewaySession &)>;
    std::function<Publish(Ports &,GatewaySession &,const PlayerSnapshot &)> stage;
    std::function<bool(GatewaySession &)> after_projection;
    std::function<void()> target_lost;
    bool fail_target{true};
    // RemoteProgressCoordinator.cs:897-914. The retired candidate borrows the live replacement lease.
    std::optional<std::weak_ptr<void>> replacement_drain;
};
// RemoteProgressCoordinator.cs:604-610, 865-944. This state lives on the main loop.
// The publish callback may re-enter through another session for the same user.
class ProgressRefreshCommits {
    std::set<std::string,std::less<>> pending_;
public:
    bool pending(std::string_view user) const { return pending_.contains(user); }
    bool permits_refresh(std::string_view user, bool replacement_held, const ProgressRefreshContext *context) const {
        if (pending(user)) return false;
        const bool recovered=context && context->matches_unindexed_target && !context->gather_fence;
        return !replacement_held || (context && !recovered);
    }
    class Lease {
        ProgressRefreshCommits &owner_;
        std::string user_;
        bool acquired_;
    public:
        Lease(ProgressRefreshCommits &owner, std::string user)
            : owner_(owner),user_(std::move(user)),acquired_(owner_.pending_.insert(user_).second) {}
        Lease(const Lease &)=delete;
        Lease &operator=(const Lease &)=delete;
        explicit operator bool() const {return acquired_;}
        ~Lease() {if(acquired_) owner_.pending_.erase(user_);}
    };
};
bool begin_progress_projection_refresh(Ports &,std::shared_ptr<GatewaySession>,std::int64_t required_revision,
                                       ProgressRefreshContext);
}
