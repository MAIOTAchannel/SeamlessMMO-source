#include <seamless/gateway/social_candidates.hpp>
#include <gtest/gtest.h>
namespace seamless::gateway {
namespace {
struct CandidateStore : IPlayerPresenceStore {
    int count{};
    std::vector<PlayerPresence> players;
    bool try_upsert(const PlayerPresence &,StoreTime,StoreDuration) override {throw std::logic_error("unexpected");}
    bool try_remove(std::string_view,std::string_view,std::string_view,std::int64_t) override {throw std::logic_error("unexpected");}
    bool try_get(std::string_view,StoreTime,PlayerPresence &) override {throw std::logic_error("unexpected");}
    std::vector<PlayerPresence> list_live(StoreTime) override {++count; return players;}
};
}
TEST(GuildCandidateCacheTest, ReloadsOnExpiryClockRewindOrStoreReplacement) {
    GuildCandidatePresenceCache cache;
    auto store=std::make_shared<CandidateStore>();
    StoreTime t{std::chrono::sys_days{std::chrono::year{2030}/1/1}};
    for (const char *id : {"m","b","Z","a","k","d","h","c","x","f","B"}) {
        PlayerPresence player;
        player.user_id=id;
        player.expires_utc=t+std::chrono::minutes(1);
        store->players.push_back(player);
    }
    auto old=cache.get_snapshot(store,t);
    std::vector<std::string> ids;
    for (auto &item : old.select_for("m")) ids.push_back(item.user_id);
    EXPECT_EQ((std::vector<std::string>{"B","Z","a","b","c","d","f","h"}),ids);
    cache.get_snapshot(store,t+std::chrono::milliseconds(1999));
    EXPECT_EQ(1,store->count);
    cache.get_snapshot(store,t+std::chrono::seconds(2));
    EXPECT_EQ(2,store->count);
    cache.get_snapshot(store,t-std::chrono::seconds(5));
    EXPECT_EQ(3,store->count);
    auto replacement=std::make_shared<CandidateStore>();
    EXPECT_TRUE(cache.get_snapshot(replacement,t).select_for("m").empty());
    EXPECT_EQ(1,replacement->count);
    EXPECT_EQ(8u,old.select_for("m").size());
}
} // namespace seamless::gateway
