#pragma once
#include <seamless/gateway/stores.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
namespace seamless::gateway {
class GuildCandidatePresenceCache {
    std::shared_ptr<IPlayerPresenceStore> loaded_from_;
    StoreTime loaded_{};
    std::shared_ptr<const std::vector<PlayerPresence>> ordered_;
  public:
    struct Snapshot {
        std::shared_ptr<const std::vector<PlayerPresence>> ordered;
        StoreTime now;
        std::vector<PlayerPresence> select_for(std::string_view user) const {
            std::vector<PlayerPresence> selected;
            if (!ordered) return selected;
            for (const auto &entry : *ordered) {
                if (entry.user_id==user || entry.expires_utc<now) continue;
                selected.push_back(entry);
                if (selected.size()==8) break;
            }
            return selected;
        }
    };
    Snapshot get_snapshot(const std::shared_ptr<IPlayerPresenceStore> &store,StoreTime now) {
        if (!ordered_ || loaded_from_!=store || now<loaded_ || now-loaded_>=std::chrono::seconds(2)) {
            auto values=store->list_live(now);
            std::stable_sort(values.begin(),values.end(),[](const auto &left,const auto &right) {
                return gameshared::compare_ordinal(left.user_id,right.user_id)<0;
            });
            ordered_=std::make_shared<const std::vector<PlayerPresence>>(std::move(values));
            loaded_from_=store;
            loaded_=now;
        }
        return {ordered_,now};
    }
};
} // namespace seamless::gateway
