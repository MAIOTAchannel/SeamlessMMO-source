#include <seamless/gateway/social_party.hpp>
#include <seamless/gateway/social_guild.hpp>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/ports.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
class SocialPartyTest : public testing::Test {
  protected:
    StoreTime now{std::chrono::sys_days{std::chrono::year{2026}/8/2} + std::chrono::hours(12)};
    std::shared_ptr<Stores> stores = make_in_memory_stores();
    GatewayEntityIdGenerator ids{"test", now};
    PartyService party{*stores->party_store, ids};
    std::string id, inviter;
    bool created{}, disbanded{};
    void invite() {
        ASSERT_EQ(PartyCommandResult::changed, party.invite("a", "b", now, id, created));
        ASSERT_TRUE(created);
    }
};
TEST_F(SocialPartyTest, CreateAndJoin) {
    invite();
    std::optional<PartyData> snapshot;
    ASSERT_TRUE(stores->party_store->try_get_party(id, snapshot));
    EXPECT_EQ("a", snapshot->leader_user_id);
    EXPECT_EQ(1u, snapshot->members.size());
    ASSERT_EQ(PartyCommandResult::changed, party.respond("b", id, true, now, inviter, disbanded));
    EXPECT_EQ(PartyCommandResult::invalid_target, party.invite("a", "a", now, id, created));
    EXPECT_EQ(PartyCommandResult::invalid_state, party.invite("a", "b", now, id, created));
    EXPECT_EQ(PartyCommandResult::not_leader, party.invite("b", "c", now, id, created));
}
TEST_F(SocialPartyTest, Expired) {
    invite();
    EXPECT_EQ(PartyCommandResult::invite_expired, party.respond("b", id, true, now+std::chrono::seconds(61), inviter, disbanded));
}
TEST_F(SocialPartyTest, MismatchedThenDeclined) {
    invite();
    EXPECT_EQ(PartyCommandResult::invite_expired, party.respond("b", "party-999", true, now, inviter, disbanded));
    EXPECT_EQ(PartyCommandResult::changed, party.respond("b", id, false, now, inviter, disbanded));
    EXPECT_FALSE(party.party_id("a"));
}
TEST_F(SocialPartyTest, SweepReleasesLoneInviter) {
    invite();
    EXPECT_TRUE(party.sweep_expired(now + std::chrono::seconds(60)).empty());
    EXPECT_EQ(std::vector<std::string>{"b"}, party.sweep_expired(now + std::chrono::seconds(61)));
    EXPECT_FALSE(party.party_id("a"));
}
TEST_F(SocialPartyTest, LeadershipCapacityAndRemovalReportPreChangeMembers) {
    std::string party_id;
    for (auto user : {"b","c","d"}) {
        ASSERT_EQ(PartyCommandResult::changed,party.invite("a",user,now,party_id,created));
        ASSERT_EQ(PartyCommandResult::changed,party.respond(user,party_id,true,now,inviter,disbanded));
    }
    EXPECT_EQ(PartyCommandResult::party_full,party.invite("a","e",now,id,created));
    auto online=[](std::string_view){return true;};
    std::vector<std::string> affected;
    EXPECT_EQ(PartyCommandResult::not_leader,party.remove("b","c",online,id,disbanded,affected));
    EXPECT_EQ(PartyCommandResult::invalid_target,party.remove("a","a",online,id,disbanded,affected));
    EXPECT_EQ(PartyCommandResult::invalid_target,party.remove("a","e",online,id,disbanded,affected));
    EXPECT_EQ(PartyCommandResult::changed,party.remove("a","d",online,id,disbanded,affected));
    EXPECT_EQ((std::vector<std::string>{"a","b","c","d"}),affected);
    ASSERT_EQ(PartyCommandResult::changed,party.remove("a",{},online,id,disbanded,affected));
    EXPECT_EQ((std::vector<std::string>{"a","b","c"}),affected);
    EXPECT_FALSE(disbanded);
    std::optional<PartyData> data;
    ASSERT_TRUE(stores->party_store->try_get_party(id,data));
    EXPECT_EQ("b",data->leader_user_id);
    EXPECT_EQ(PartyCommandResult::changed,party.remove("c",{},online,id,disbanded,affected));
    EXPECT_TRUE(disbanded);
    EXPECT_FALSE(party.party_id("b"));
    EXPECT_FALSE(party.party_id("c"));
    EXPECT_EQ(PartyCommandResult::invalid_state,party.remove("c",{},online,id,disbanded,affected));
}
TEST_F(SocialPartyTest, DisconnectPreservesMembershipAndPromotesOnlineMember) {
    invite();
    ASSERT_EQ(PartyCommandResult::changed,party.respond("b",id,true,now,inviter,disbanded));
    std::string reported;
    ASSERT_TRUE(party.disconnect("a",[](auto){return false;},reported));
    std::optional<PartyData> data;
    ASSERT_TRUE(stores->party_store->try_get_party(id,data));
    EXPECT_EQ("a",data->leader_user_id);
    ASSERT_TRUE(party.disconnect("a",[](auto user){return user=="b";},reported));
    EXPECT_EQ(id,reported);
    ASSERT_TRUE(stores->party_store->try_get_party(id,data));
    EXPECT_EQ("b",data->leader_user_id);
    EXPECT_EQ((std::vector<std::string>{"a","b"}),data->members);
}
TEST_F(SocialPartyTest, CandidatesExcludeSelfAndMembersAndStopAfterEight) {
    invite();
    ASSERT_EQ(PartyCommandResult::changed,party.respond("b",id,true,now,inviter,disbanded));
    EXPECT_EQ((std::vector<std::string>{"d","e","f","g","h","i","j","k"}),
              party.candidates("c",{"a","b","c","d","e","f","g","h","i","j","k","l"}));
}
TEST_F(SocialPartyTest, CleanupUsesSuppliedTimeAndProtectsUnexpiredOffers) {
    invite();
    EXPECT_FALSE(party.cleanup_abandoned(id,now));
    EXPECT_TRUE(party.cleanup_abandoned(id,now+std::chrono::seconds(61)));
    EXPECT_FALSE(party.party_id("a"));
}
TEST_F(SocialPartyTest, AcceptanceChecksCapacityAfterMultipleOutstandingInvites) {
    std::string group;
    for (auto user : {"b","c","d","e"})
        ASSERT_EQ(PartyCommandResult::changed,party.invite("a",user,now,group,created));
    for (auto user : {"b","c","d"})
        ASSERT_EQ(PartyCommandResult::changed,party.respond(user,group,true,now,inviter,disbanded));
    EXPECT_EQ(PartyCommandResult::party_full,party.respond("e",group,true,now,inviter,disbanded));
}
TEST_F(SocialPartyTest, DeclinedOfferReportsInviterAndKeepsRealMembers) {
    invite();
    ASSERT_EQ(PartyCommandResult::changed,party.respond("b",id,true,now,inviter,disbanded));
    ASSERT_EQ(PartyCommandResult::changed,party.invite("a","c",now,id,created));
    EXPECT_EQ(PartyCommandResult::changed,party.respond("c",id,false,now,inviter,disbanded));
    EXPECT_EQ("a",inviter);
    EXPECT_FALSE(disbanded);
    EXPECT_EQ(id,party.party_id("b"));
}
namespace {
struct SnapshotHookPartyStore final : IPartyStore {
    IPartyStore &inner;
    std::function<void()> after_snapshot;
    explicit SnapshotHookPartyStore(IPartyStore &store) : inner(store) {}
    bool try_get_party(std::string_view party_id, std::optional<PartyData> &party) override {
        return inner.try_get_party(party_id, party);
    }
    bool try_get_party_id_by_user(std::string_view user_id, std::optional<std::string> &party_id) override {
        return inner.try_get_party_id_by_user(user_id, party_id);
    }
    PartyWriteResult try_create_party(std::string_view party_id, std::string_view leader_user_id) override {
        return inner.try_create_party(party_id, leader_user_id);
    }
    PartyWriteResult try_add_member(std::string_view party_id, std::int64_t expected_revision, std::string_view user_id, int max_members) override {
        return inner.try_add_member(party_id, expected_revision, user_id, max_members);
    }
    PartyWriteResult try_remove_member(std::string_view party_id, std::int64_t expected_revision, std::string_view user_id, std::optional<std::string> preferred_successor_user_id, int disband_when_at_most) override {
        return inner.try_remove_member(party_id, expected_revision, user_id, preferred_successor_user_id, disband_when_at_most);
    }
    PartyWriteResult try_set_leader(std::string_view party_id, std::int64_t expected_revision, std::string_view new_leader_user_id) override {
        return inner.try_set_leader(party_id, expected_revision, new_leader_user_id);
    }
    PartyWriteResult try_disband(std::string_view party_id, std::int64_t expected_revision) override {
        return inner.try_disband(party_id, expected_revision);
    }
    bool try_get_invite(std::string_view user_id, PartyInviteData &invite) override {
        return inner.try_get_invite(user_id, invite);
    }
    bool try_save_invite(std::string_view user_id, PartyInviteData invite, std::int64_t expected_party_revision, StoreTime now_utc, std::optional<PartyInviteData> &replaced_invite) override {
        return inner.try_save_invite(user_id, invite, expected_party_revision, now_utc, replaced_invite);
    }
    bool remove_invite(std::string_view user_id) override {
        return inner.remove_invite(user_id);
    }
    bool try_consume_invite(std::string_view user_id, std::string_view expected_party_id, std::int64_t expected_revision, StoreTime now_utc, PartyInviteData &invite) override {
        return inner.try_consume_invite(user_id, expected_party_id, expected_revision, now_utc, invite);
    }
    std::vector<std::pair<std::string, PartyInviteData>> get_all_invites() override {
        auto snapshot=inner.get_all_invites();
        if (after_snapshot) after_snapshot();
        return snapshot;
    }
    bool try_disband_abandoned_party(std::string_view party_id, std::int64_t expected_revision, StoreTime now_utc) override {
        return inner.try_disband_abandoned_party(party_id, expected_revision, now_utc);
    }
};
}
TEST_F(SocialPartyTest, SweepIgnoresInviteReplacedAfterItsSnapshot) {
    SnapshotHookPartyStore hooked(*stores->party_store);
    GatewayEntityIdGenerator other_ids("second",now);
    PartyService first(hooked,ids),second(hooked,other_ids);
    std::string old_id,replacement;
    ASSERT_EQ(PartyCommandResult::changed,first.invite("leader-a","target",now,old_id,created));
    ASSERT_EQ(PartyCommandResult::changed,second.invite("leader-b","other",now,replacement,created));
    auto sweep_at=now+std::chrono::seconds(61);
    hooked.after_snapshot=[&] {
        std::string current;
        ASSERT_EQ(PartyCommandResult::changed,second.invite("leader-b","target",sweep_at,current,created));
        EXPECT_EQ(current,replacement);
    };
    EXPECT_EQ(std::vector<std::string>{"other"},first.sweep_expired(sweep_at));
    PartyInviteData current;
    ASSERT_TRUE(hooked.try_get_invite("target",current));
    EXPECT_EQ(replacement,current.party_id);
    EXPECT_FALSE(first.party_id("leader-a"));
    EXPECT_EQ(replacement,first.party_id("leader-b"));
    EXPECT_NE(old_id,replacement);
}
void register_social_party(Ports &);
namespace {
struct CountingGuildInvites final : IGuildInviteStore {
    std::shared_ptr<IGuildInviteStore> inner;
    bool local;
    int reads{};
    CountingGuildInvites(std::shared_ptr<IGuildInviteStore> store,bool local_store) : inner(std::move(store)), local(local_store) {}
    bool locally_has_no_invite(std::string_view u) override { return local && inner->locally_has_no_invite(u); }
    bool try_get(std::string_view u,StoreTime t,GuildInviteRecord &out) override { ++reads; return inner->try_get(u,t,out); }
    bool try_issue(std::string_view u,std::string_view g,std::string_view f,StoreTime e,StoreTime t,GuildInviteRecord &out,
                   std::optional<GuildInviteRecord> &old) override { return inner->try_issue(u,g,f,e,t,out,old); }
    bool try_consume(std::string_view u,std::string_view g,std::int64_t r,StoreTime t,GuildInviteRecord &out) override {
        return inner->try_consume(u,g,r,t,out);
    }
    bool try_remove(std::string_view u,std::int64_t r) override { return inner->try_remove(u,r); }
    bool try_remove_exact(std::string_view u,std::string_view g,std::string_view f,std::int64_t r) override {
        return inner->try_remove_exact(u,g,f,r);
    }
    bool try_claim_acceptance(std::string_view u,std::string_view g,std::string_view f,std::int64_t r,std::string_view a,
                              std::string_view o,StoreTime t,GuildInviteAcceptanceClaim &c) override {
        return inner->try_claim_acceptance(u,g,f,r,a,o,t,c);
    }
    bool try_complete_acceptance(GuildInviteAcceptanceClaim c) override { return inner->try_complete_acceptance(std::move(c)); }
    bool try_get_pending_acceptance(std::string_view u,std::string_view a,std::string_view o,
                                    GuildInviteAcceptanceClaim &c) override {
        return inner->try_get_pending_acceptance(u,a,o,c);
    }
    std::vector<std::string> sweep_expired(StoreTime t) override { return inner->sweep_expired(t); }
};
struct DiscardSends final : SendPort {
    bool enqueue(PeerKey,lnl::View,unsigned,lnl::DeliveryMethod) override { return true; }
    void flush() override {}
};
class SocialDisconnectFastPath : public testing::TestWithParam<bool> {
  protected:
    std::shared_ptr<Stores> stores=make_in_memory_stores();
    std::shared_ptr<CountingGuildInvites> invites;
    DiscardSends sink;
    std::unique_ptr<Ports> ports;
    std::string id;
    void SetUp() override {
        // false models stores shared with another Gateway: nothing local proves an absence.
        invites=std::make_shared<CountingGuildInvites>(stores->guild_invite_store,GetParam());
        stores->guild_invite_store=invites;
        stores->local_guild_authority=GetParam();
        Options options;
        options.gateway_id="gateway-a";
        options.progress_address="http://127.0.0.1:1";
        options.progress_secret="unit-test-progress";
        ports=std::make_unique<Ports>(sink,options);
        ports->on(Start::stores,[this]{ports->stores=stores;});
        register_social_party(*ports);
        ports->start();
    }
    void TearDown() override { ports->stop(); }
};
}
TEST_P(SocialDisconnectFastPath, SkipsTheInviteStoreOnlyWhenAbsenceIsProven) {
    id="stale";
    EXPECT_FALSE(handle_guild_disconnect(*ports,"loner",id));
    EXPECT_TRUE(id.empty());
    EXPECT_EQ(invites->reads,GetParam() ? 0 : 1);
}
TEST_P(SocialDisconnectFastPath, MembersAndInviteesAreFullyCleanedUp) {
    const auto now=ports->clock.utc();
    ASSERT_EQ(stores->guild_store->try_create_guild("guild","Name","master").outcome,StoreWriteOutcome::committed);
    GuildInviteRecord issued;
    std::optional<GuildInviteRecord> replaced;
    for (auto user : {"master","guest"}) // Written to the store directly, as another Gateway would.
        ASSERT_TRUE(stores->guild_invite_store->try_issue(user,"guild","someone",now+std::chrono::minutes(1),now,issued,replaced));
    EXPECT_TRUE(handle_guild_disconnect(*ports,"master",id));
    EXPECT_EQ(id,"guild");
    EXPECT_FALSE(handle_guild_disconnect(*ports,"guest",id));
    for (auto user : {"master","guest"})
        EXPECT_FALSE(invites->inner->try_get(user,now,issued)) << user;
}
INSTANTIATE_TEST_SUITE_P(LocalAndShared,SocialDisconnectFastPath,testing::Bool());
} // namespace seamless::gateway
