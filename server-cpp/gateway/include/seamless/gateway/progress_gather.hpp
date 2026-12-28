#pragma once
#include "progress_snapshot.hpp"
#include "progress_text.hpp"
#include <map>

namespace seamless::gateway {
struct GatherFenceConditions {
    bool matching_consumer{}, stopped{}, unknown_admission{}, unknown_command{}, normal_active{},
         refresh_reserved{}, pending_refresh_commit{}, waiting{}, serial_busy{};
};
// The runtime indexes weak references on the main thread. The final shared owner releases
// only its own fence, including when that owner outlives the runtime.
class ProgressGatherFences {
    struct Fence {
        RemoteProgressConsumer consumer;
        std::int64_t epoch, sequence;
        std::string hash;
    };
    std::map<std::string,std::weak_ptr<Fence>,std::less<>> active_;
public:
    bool matches(std::string_view user,const std::shared_ptr<void> &lease) const {
        auto it=active_.find(user);
        return lease && it!=active_.end() && it->second.lock()==lease;
    }
    bool held(std::string_view user) {
        auto it=active_.find(user);
        if(it==active_.end()) return false;
        if(!it->second.expired()) return true;
        active_.erase(it);
        return false;
    }
    std::shared_ptr<void> acquire(const RemoteProgressConsumer &c, std::int64_t epoch,
        std::int64_t sequence, std::string_view hash, const GatherFenceConditions &state, bool &refresh_busy) {
        refresh_busy=false;
        if(c.session_epoch<=0 || c.consumer_epoch<=0 || epoch<=0 || sequence<=0 ||
           sequence==INT64_MAX || !progress_nonblank(hash) || !state.matching_consumer || state.stopped ||
           state.unknown_admission || state.unknown_command || held(c.user_id) || state.normal_active) return {};
        refresh_busy=state.refresh_reserved;
        if(refresh_busy || state.pending_refresh_commit || state.waiting || state.serial_busy) return {};
        auto fence=std::make_shared<Fence>(Fence{c,epoch,sequence,std::string(hash)});
        active_.insert_or_assign(c.user_id,fence);
        return fence;
    }
};
}
