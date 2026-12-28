#include <gtest/gtest.h>
#include <seamless/gateway/progress_read.hpp>
#include <seamless/gateway/progress_command.hpp>
namespace seamless::gateway {
namespace {
RemoteProgressConsumer consumer{"alice","00000000-0000-0000-0000-000000000011",3,4,
    "00000000-0000-0000-0000-000000000012","gateway-a",7};
boost::json::object event(int n) {
    auto id=std::string("00000000-0000-0000-0000-0000000000")+std::to_string(10+n);
    return {{"OutboxId",id},{"ProgressRevision",n},{"EventKind","changed"},{"EventId",""}};
}
}
TEST(ProgressRead, BoundedNotificationContract) {
    for(auto scenario:{"valid","overflow","unsorted","same-revision","same-id","invalid-id","invalid-event-id",
                       "invalid-kind","remaining-with-short-page","null-events","unknown-outcome"}) {
        std::string_view mode=scenario;
        boost::json::array events{event(1),event(2)};
        if(mode=="overflow") {events.clear();for(int n=1;n<=65;++n) events.push_back(event(n));}
        if(mode=="unsorted") std::swap(events[0],events[1]);
        if(mode=="same-revision") events[1].as_object()["ProgressRevision"]=1;
        if(mode=="same-id") events[1].as_object()["OutboxId"]=events[0].as_object().at("OutboxId");
        if(mode=="invalid-id") events[0].as_object()["OutboxId"]="bad";
        if(mode=="invalid-event-id") events[0].as_object()["EventId"]="bad";
        if(mode=="invalid-kind") events[0].as_object()["EventKind"]=" ";
        boost::json::object r{{"Outcome",mode=="unknown-outcome"?"Other":"Ok"},{"Events",events},
                             {"Remaining",mode=="remaining-with-short-page"}};
        if(mode=="null-events") r["Events"]=nullptr;
        SCOPED_TRACE(scenario);
        EXPECT_EQ(decode_read(ProgressRead::invalidations,boost::json::serialize(r),consumer,1,"catalog").outcome,
                  mode=="valid"?"Ok":"Unavailable");
    }
}
TEST(ProgressNormalCommand, RecordedGatherAndCraftRequireOrderedDomainList) {
    for(auto op:{"Craft","Gather"}) {
        gameshared::NormalProgressCommand command;command.command_epoch=2;command.sequence=4;command.operation=op;
        boost::json::object player{{"UserId","alice"},{"CatalogVersion",1},{"CatalogFingerprint","catalog"},
            {"ProgressRevision",7},{"Status",{{"Level",1}}}};
        boost::json::object r{{"Outcome","Ok"},{"Recorded",true},{"CommandEpoch",2},{"NextSequence",5},
            {"ProgressRevision",7},{"Player",player}};
        for(bool compendium:{false,true}) {
            boost::json::array domains;
            if(compendium) domains.emplace_back("Compendium");
            domains.emplace_back("Inventory");domains.emplace_back("Quest");
            r["ChangedDomains"]=domains;
            EXPECT_EQ(decode_normal_command(boost::json::serialize(r),command,consumer,1,"catalog").outcome,"Ok");
            std::reverse(domains.begin(),domains.end());r["ChangedDomains"]=domains;
            EXPECT_EQ(decode_normal_command(boost::json::serialize(r),command,consumer,1,"catalog").outcome,"Unavailable");
        }
    }
}
}

#include <seamless/gateway/progress_recorded.hpp>
namespace seamless::gateway {
TEST(ProgressRecordedQuery, RecoveredGatherRejectsInvalidAuthorityOrIdentityBeforeTransport) {
    RecoveredGatherQuery g{consumer.auth_session_id, "zone", "town", consumer.session_epoch, 3, 2, "Gather", std::string(64,'A')};
    for (auto mode : {"valid","sameConsumer","differentAuth","lowerHash","overflowSequence"}) {
        SCOPED_TRACE(mode);
        RecordedProgressQuery query{consumer,consumer,g};
        ++query.current.consumer_epoch;
        auto &proof=std::get<RecoveredGatherQuery>(query.proof);
        std::string_view scenario=mode;
        if(scenario=="sameConsumer") --query.current.consumer_epoch;
        if(scenario=="differentAuth") query.current.auth_session_id=consumer.consumer_claim_id;
        if(scenario=="lowerHash") proof.command_input_hash=std::string(64,'a');
        if(scenario=="overflowSequence") proof.sequence=INT64_MAX;
        auto body=recorded_query_body(query);
        EXPECT_EQ(body.has_value(),scenario=="valid");
        if(body) { EXPECT_EQ(body->find("GatherNodeId"),std::string::npos); }
    }
}
TEST(ProgressRecordedQuery, RejectsUnexpectedDuplicateOrMissingEnvelopeMembers) {
    RecordedProgressQuery query{consumer,consumer,RecoveredGatherQuery{}};
    for(auto invalid : {R"({"Outcome":"NotRecorded","RecordedResponse":null})",
                        R"({"Outcome":"Busy","Outcome":"NotRecorded","RecordedResponse":null,"Message":""})",
                        R"({"Outcome":"Unknown","RecordedResponse":null,"Message":""})",
                        R"({"Outcome":"NotRecorded","RecordedResponse":{},"Message":""})"}) {
        EXPECT_EQ(decode_recorded_query(query,invalid).outcome,"InvalidResponse");
    }
    EXPECT_EQ(decode_recorded_query(query,R"({"Outcome":"NotRecorded","RecordedResponse":null,"Message":"a:b"})").outcome,"NotRecorded");
}
TEST(ProgressSnapshot, MatchesSerializedCSharpSnapshotWithOmittedAndUnknownProperties) {
    auto input=boost::json::parse(R"({"Quests":[{"QuestId":"quest"}],"UserId":"alice","CatalogVersion":1,"Status":{"Level":1},"CatalogFingerprint":"catalog","Ignored":1})");
    // Output of tests/compare/progress/ProgressReference.csproj, using PlayerSnapshot.
    EXPECT_EQ(boost::json::serialize(decode_player_snapshot(input.as_object()).fields),
        R"({"CatalogVersion":1,"UserId":"alice","ProgressRevision":0,"Gold":0,"Inventory":[],"Equipment":[],"DiscoveredItems":[],"Status":{"Level":1,"Experience":0,"UnspentSkillPoints":0,"CharacterClass":0},"ClaimedExperience":0,"Quests":[{"QuestId":"quest","Status":0,"ObjectiveCounts":[]}],"LearnedSkillIds":[],"SkillLoadout":[],"EnemyKills":[],"CatalogFingerprint":"catalog"})");
}
}

namespace seamless::gateway {
TEST(ProgressNormalCommand, UnrecordedResponseMustStillIdentifyRequestedCommand) {
    // NormalProgressClientTests.UnrecordedResponseMustStillIdentifyTheRequestedCommand.
    struct Row {const char *outcome; int epoch,next,revision; const char *expected;};
    const Row cases[]={
        {"OutboxBackpressure",4,9,0,"OutboxBackpressure"}, {"OutboxBackpressure",4,10,0,"Unavailable"},
        {"SessionExpired",5,9,0,"Unavailable"}, {"Busy",4,0,0,"Unavailable"}, {"Busy",4,10,0,"Unavailable"},
        {"Busy",4,9,-1,"Unavailable"}, {"SequenceOutOfOrder",4,8,0,"SequenceOutOfOrder"},
        {"SequenceOutOfOrder",4,12,0,"SequenceOutOfOrder"}, {"IdempotencyConflict",4,12,0,"IdempotencyConflict"}};
    gameshared::NormalProgressCommand cmd;
    cmd.command_epoch=4; cmd.sequence=9; cmd.operation="UseItem";
    for(const auto &r:cases) {
        const boost::json::object body{{"Outcome",r.outcome},{"CommandEpoch",r.epoch},{"NextSequence",r.next},{"ProgressRevision",r.revision}};
        EXPECT_EQ(decode_normal_command(boost::json::serialize(body),cmd,consumer,1,"catalog").outcome,r.expected);
    }
}
TEST(ProgressRecordedQuery, NonRecordedResultsNeverCarryAnInnerResponse) {
    RecordedProgressQuery q{consumer,consumer,gameshared::NormalProgressCommand{}};
    for(auto outcome:{"InvalidInput","Busy","SessionExpired","ConsumerSuperseded","Unavailable","NotRecorded","IdempotencyConflict","InvalidPlacement"}) {
        SCOPED_TRACE(outcome);
        boost::json::object body{{"Outcome",outcome},{"Message",""},{"RecordedResponse",nullptr}};
        EXPECT_EQ(decode_recorded_query(q,boost::json::serialize(body)).outcome,outcome);
        body["RecordedResponse"]=boost::json::object{{"Recorded",true}};
        EXPECT_EQ(decode_recorded_query(q,boost::json::serialize(body)).outcome,"Unavailable");
    }
}
}
namespace seamless::gateway {
TEST(ProgressNormalCommand, CoordinatorChecksDeepSnapshotAfterHttpAcceptsRecordedResponse) {
    gameshared::NormalProgressCommand cmd;
    cmd.operation="UseItem"; cmd.command_epoch=2; cmd.sequence=4;
    boost::json::object row{{"StackId","00000000-0000-0000-0000-0000000000AA"},{"Slot",0},{"Quantity",1}};
    boost::json::object player{{"CatalogVersion",1},{"CatalogFingerprint","catalog"},{"UserId","alice"},
        {"Status",boost::json::object{}},{"Inventory",boost::json::array{row}},{"ProgressRevision",7}};
    boost::json::object response{{"Outcome","Ok"},{"Recorded",true},{"CommandEpoch",2},{"NextSequence",5},
        {"ProgressRevision",7},{"ChangedDomains",boost::json::array{"Inventory"}},{"Player",player}};
    bool valid=false;
    EXPECT_EQ(decode_normal_command(boost::json::serialize(response),cmd,consumer,1,"catalog",true,&valid).outcome,"Ok");
    EXPECT_TRUE(valid);
    row["Slot"]=24;
    response.at("Player").as_object()["Inventory"]=boost::json::array{row};
    EXPECT_EQ(decode_normal_command(boost::json::serialize(response),cmd,consumer,1,"catalog",true,&valid).outcome,"Unavailable");
    EXPECT_TRUE(valid);
}
}
namespace seamless::gateway {
TEST(ProgressNormalClient, RecoveryHintRequiresCanonicalSessionAndActiveState) {
    boost::json::object hint{{"State","Active"},{"PlacementId","11111111-1111-1111-1111-111111111111"},
        {"ZoneId","22222222-2222-2222-2222-222222222222"},{"ZoneName","zone-a"},{"SessionEpoch",1}};
    boost::json::object player{{"UserId","alice"},{"Status",boost::json::object{{"Level",1}}},
        {"CatalogVersion",1},{"CatalogFingerprint","catalog"}};
    boost::json::object response{{"Outcome","Ok"},{"SessionEpoch",1},{"ConsumerEpoch",2},{"CommandEpoch",4},
        {"NextSequence",9},{"CatalogVersion",1},{"CatalogFingerprint","catalog"},{"Player",player},{"RecoveryPlacementHint",hint}};
    auto decode=[&](bool canonical){return decode_normal_admission(boost::json::serialize(response),"alice",1,"catalog",nullptr,canonical).outcome;};
    EXPECT_EQ(decode(true),"Ok");
    response.at("RecoveryPlacementHint").as_object()["State"]="Prepared";
    EXPECT_EQ(decode(true),"Unavailable");
    response["RecoveryPlacementHint"]=hint;
    response["ConsumerEpoch"]=0;
    EXPECT_EQ(decode(false),"Unavailable");
    response["RecoveryPlacementHint"]=nullptr;
    EXPECT_EQ(decode(false),"Ok");
}
}
