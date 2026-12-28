#include <seamless/gateway/social_guild_json.hpp>
#include <seamless/gateway/social_guild_wire.hpp>
#include <seamless/gateway/social_guild.hpp>
#include <gtest/gtest.h>
namespace seamless::gateway {
class GuildCoordinationTest : public testing::Test {
  protected:
    StoreTime now{std::chrono::sys_days{std::chrono::year{2026}/9/9}};
    std::shared_ptr<Stores> st = make_in_memory_stores();
    GatewayEntityIdGenerator ids{"gateway",now};
    GuildService guilds{*st->guild_store,ids,*st->guild_invite_store};
    void refresh(std::int64_t revision,std::vector<std::string> members) {
        GuildData data{"guild-a","guild-a",members.front(),members};
        ASSERT_TRUE(st->guild_store->replace_guild("guild-a",data,revision));
    }
};
TEST_F(GuildCoordinationTest, GuildChatAudienceUsesRefreshedMembership) {
    GuildRealtimeEnvelope e;
    e.kind = GuildRealtimeKind::guild_chat;
    e.guild_id = "guild-a";
    e.user_id = "sender";
    refresh(1,{"master","sender","recipient"});
    EXPECT_EQ(std::vector<std::string>{"recipient"},guild_chat_audience(e,guilds,{"recipient","outsider"}));
    refresh(2,{"master","sender"});
    EXPECT_TRUE(guild_chat_audience(e,guilds,{"recipient","outsider"}).empty());
    refresh(3,{"master"});
    EXPECT_TRUE(guild_chat_audience(e,guilds,{"master"}).empty());
}
TEST_F(GuildCoordinationTest, SharedInviteConsumedOnlyOnceWithoutPubSub) {
    GuildService receiver{*st->guild_store,ids,*st->guild_invite_store};
    std::string guild, name, from;
    std::int64_t revision{};
    ASSERT_EQ(GuildCommandResult::changed,guilds.create("master","guild",guild));
    ASSERT_EQ(GuildCommandResult::changed,guilds.invite("master","target",now,guild,name,revision));
    GuildInviteRecord current;
    ASSERT_TRUE(st->guild_invite_store->try_get("target",now,current));
    EXPECT_EQ(revision,current.revision);
    EXPECT_EQ(GuildCommandResult::changed,receiver.respond("target",guild,true,now,from));
    EXPECT_EQ(GuildCommandResult::invite_expired,guilds.respond("target",guild,true,now,from));
    EXPECT_EQ(guild,guilds.guild_id("target"));
}
TEST_F(GuildCoordinationTest, DeliveryRevalidatesExactSharedRevision) {
    GuildInviteRecord issued, replacement, out;
    std::optional<GuildInviteRecord> previous;
    auto &invites = *st->guild_invite_store;
    ASSERT_TRUE(invites.try_issue("target","guild-a","remote-master",now+std::chrono::minutes(1),now,issued,previous));
    auto evaluate = [&] { return guild_invite_delivery(invites,guilds,"target","guild-a","remote-master",issued.revision,now,out); };
    EXPECT_EQ(GuildInviteDecision::needs_guild_refresh,evaluate());
    refresh(3,{"remote-master"});
    EXPECT_EQ(GuildInviteDecision::ready,evaluate());
    ASSERT_TRUE(invites.try_issue("target","guild-a","remote-master",now+std::chrono::minutes(1),now,replacement,previous));
    EXPECT_GT(replacement.revision,issued.revision);
    EXPECT_EQ(GuildInviteDecision::reject,evaluate());
}
TEST_F(GuildCoordinationTest, FounderNameAndMembership) {
    std::string id, ignored;
    for (const auto &name : {std::string{},std::string("  "),std::string(25,'x')})
        EXPECT_EQ(GuildCommandResult::name_invalid,guilds.create("master",name,id));
    ASSERT_EQ(GuildCommandResult::changed,guilds.create("master","  guild  ",id));
    EXPECT_EQ(GuildCommandResult::invalid_state,guilds.create("master","again",ignored));
    std::optional<GuildData> found;
    ASSERT_TRUE(st->guild_store->try_get_guild(id,found));
    EXPECT_EQ("guild",found->name);
    EXPECT_EQ("master",found->master_user_id);
    EXPECT_EQ(std::vector<std::string>{"master"},found->members);
}
TEST_F(GuildCoordinationTest, InvitationsRequireMasterAndUnaffiliatedTarget) {
    std::string id, name, from;
    std::int64_t rev{};
    EXPECT_EQ(GuildCommandResult::invalid_state,guilds.invite("master","member",now,id,name,rev));
    ASSERT_EQ(GuildCommandResult::changed,guilds.create("master","guild",id));
    EXPECT_EQ(GuildCommandResult::invalid_target,guilds.invite("master","master",now,id,name,rev));
    ASSERT_EQ(GuildCommandResult::changed,guilds.invite("master","member",now,id,name,rev));
    ASSERT_EQ(GuildCommandResult::changed,guilds.respond("member",id,false,now,from));
    EXPECT_EQ("master",from);
    EXPECT_FALSE(guilds.guild_id("member"));
    ASSERT_EQ(GuildCommandResult::changed,guilds.invite("master","member",now,id,name,rev));
    EXPECT_EQ(GuildCommandResult::invite_expired,guilds.respond("member",id,true,now+std::chrono::seconds(61),from));
    ASSERT_EQ(GuildCommandResult::changed,guilds.invite("master","member",now,id,name,rev));
    ASSERT_EQ(GuildCommandResult::changed,guilds.respond("member",id,true,now,from));
    EXPECT_EQ(GuildCommandResult::not_master,guilds.invite("member","other",now,id,name,rev));
    EXPECT_EQ(GuildCommandResult::invalid_state,guilds.invite("master","member",now,id,name,rev));
}
TEST_F(GuildCoordinationTest, DisconnectAndLeavePreserveSingleMemberUntilFinalLeave) {
    std::string id,name,from;
    std::int64_t rev{};
    bool disbanded{};
    std::vector<std::string> affected;
    ASSERT_EQ(GuildCommandResult::changed,guilds.create("master","guild",id));
    ASSERT_EQ(GuildCommandResult::changed,guilds.invite("master","member",now,id,name,rev));
    ASSERT_EQ(GuildCommandResult::changed,guilds.respond("member",id,true,now,from));
    auto guild=id;
    ASSERT_TRUE(guilds.disconnect("master",now,id));
    std::optional<GuildData> data;
    ASSERT_TRUE(st->guild_store->try_get_guild(guild,data));
    EXPECT_EQ("master",data->master_user_id);
    EXPECT_EQ(GuildCommandResult::not_master,guilds.remove("member","master",now,id,disbanded,affected));
    EXPECT_EQ(GuildCommandResult::invalid_target,guilds.remove("master","master",now,id,disbanded,affected));
    EXPECT_EQ(GuildCommandResult::invalid_target,guilds.remove("master","other",now,id,disbanded,affected));
    EXPECT_EQ(GuildCommandResult::changed,guilds.remove("master",{},now,id,disbanded,affected));
    EXPECT_FALSE(disbanded);
    ASSERT_TRUE(st->guild_store->try_get_guild(guild,data));
    EXPECT_EQ("member",data->master_user_id);
    EXPECT_EQ(GuildCommandResult::changed,guilds.remove("member",{},now,id,disbanded,affected));
    EXPECT_TRUE(disbanded);
    EXPECT_EQ(std::vector<std::string>{"member"},affected);
    EXPECT_FALSE(st->guild_store->try_get_guild(guild,data));
    EXPECT_EQ(GuildCommandResult::invalid_state,guilds.remove("member",{},now,id,disbanded,affected));
}
TEST(GuildReadWireTest, EqualRevisionIsAnExactNoopAndOlderRepliesCannotReplaceState) {
    auto doc=parse_guild_reply(R"({"Outcome":"Ok","Recorded":false,"OperationId":"","GuildId":"g","GuildName":"guild","MasterUserId":"u","Revision":9007199254740993,"Members":[{"UserId":"u","JoinOrder":1}],"Message":""})");
    std::shared_ptr<const RemoteGuildSnapshot> snapshot;
    ASSERT_TRUE(decode_guild_read(doc,"u",snapshot));
    auto original=snapshot;
    EXPECT_EQ(9007199254740993LL,snapshot->revision);
    EXPECT_TRUE(decode_guild_read(doc,"u",snapshot));
    EXPECT_EQ(original,snapshot);
    doc["GuildName"]="renamed";
    EXPECT_FALSE(decode_guild_read(doc,"u",snapshot));
    doc["Revision"]=4;
    EXPECT_FALSE(decode_guild_read(doc,"u",snapshot));
    EXPECT_EQ(original,snapshot);
    auto empty=parse_guild_reply(R"({"Outcome":"Busy","Recorded":false,"OperationId":"","GuildId":"","GuildName":"","MasterUserId":"","Revision":0,"Members":[],"Message":""})");
    EXPECT_FALSE(decode_guild_read(empty,"u",snapshot));
    EXPECT_EQ(original,snapshot);
    empty["Outcome"]="InvalidState";
    EXPECT_TRUE(decode_guild_read(empty,"u",snapshot));
    EXPECT_FALSE(snapshot);
}
TEST(GuildReadWireTest, DuplicateFieldsInEnvelopeAndMemberAreRejected) {
    EXPECT_THROW(parse_guild_reply(R"({"Outcome":"Busy","Outcome":"Ok"})"),std::invalid_argument);
    EXPECT_THROW(parse_guild_reply(R"({"Members":[{"UserId":"a","UserId":"b"}]})"),std::invalid_argument);
}
TEST_F(GuildCoordinationTest, ImportsOnlyChangeTheirOwnGuildAndLeaveInvitesAlive) {
    std::string id,name;
    std::int64_t invite_revision{};
    refresh(3,{"master","old"});
    ASSERT_EQ(GuildCommandResult::changed,guilds.invite("master","target",now,id,name,invite_revision));
    auto &store=*st->guild_store;
    ASSERT_TRUE(store.replace_guild("guild-b",GuildData{"guild-b","second","new",{"new","old"}},2));
    ASSERT_TRUE(store.replace_guild("guild-a",GuildData{"guild-a","first","master",{"master"}},4));
    EXPECT_EQ("guild-b",guilds.guild_id("old"));
    EXPECT_FALSE(store.replace_guild("guild-a",GuildData{"guild-a","stale","old",{"old"}},3));
    GuildInviteRecord invite;
    EXPECT_TRUE(st->guild_invite_store->try_get("target",now,invite));
    EXPECT_EQ(invite_revision,invite.revision);
    EXPECT_TRUE(store.replace_guild("guild-a",std::nullopt,5));
    EXPECT_FALSE(store.replace_guild("guild-a",GuildData{"guild-a","stale","old",{"old"}},4));
    EXPECT_FALSE(guilds.guild_id("master"));
    EXPECT_EQ("guild-b",guilds.guild_id("new"));
}
TEST_F(GuildCoordinationTest, DisconnectAndSweepDropInvitesWithoutChangingGuild) {
    std::string id,name,from;
    std::int64_t rev{};
    ASSERT_EQ(GuildCommandResult::changed,guilds.create("master","guild",id));
    auto guild=id;
    ASSERT_EQ(GuildCommandResult::changed,guilds.invite("master","a",now,id,name,rev));
    EXPECT_FALSE(guilds.disconnect("a",now,id));
    EXPECT_EQ(GuildCommandResult::invite_expired,guilds.respond("a",guild,true,now,from));
    ASSERT_EQ(GuildCommandResult::changed,guilds.invite("master","b",now,id,name,rev));
    EXPECT_TRUE(st->guild_invite_store->sweep_expired(now).empty());
    EXPECT_EQ(std::vector<std::string>{"b"},st->guild_invite_store->sweep_expired(now+std::chrono::seconds(61)));
    EXPECT_EQ(guild,guilds.guild_id("master"));
}
TEST_F(GuildCoordinationTest, MasterCanKickMemberAndFullGuildRejectsNewOffer) {
    std::string id,name,from;
    std::int64_t revision{};
    bool disbanded{};
    std::vector<std::string> affected;
    ASSERT_EQ(GuildCommandResult::changed,guilds.create("master","guild",id));
    for (int i=1;i<50;++i) {
        auto user=std::to_string(i);
        ASSERT_EQ(GuildCommandResult::changed,guilds.invite("master",user,now,id,name,revision));
        ASSERT_EQ(GuildCommandResult::changed,guilds.respond(user,id,true,now,from));
    }
    EXPECT_EQ(GuildCommandResult::guild_full,guilds.invite("master","extra",now,id,name,revision));
    ASSERT_EQ(GuildCommandResult::changed,guilds.remove("master","1",now,id,disbanded,affected));
    EXPECT_FALSE(disbanded);
    EXPECT_FALSE(guilds.guild_id("1"));
    EXPECT_EQ(50u,affected.size());
    EXPECT_EQ("master",affected.front());
    EXPECT_EQ(GuildCommandResult::changed,guilds.remove("2",{},now,id,disbanded,affected));
    EXPECT_FALSE(disbanded);
    EXPECT_EQ(id,guilds.guild_id("master"));
}
} // namespace seamless::gateway
