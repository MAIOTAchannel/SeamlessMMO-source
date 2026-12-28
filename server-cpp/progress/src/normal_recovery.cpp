#include <seamless/progress/normal_recovery.hpp>
#include "normal_payload.hpp"
#include <limits>
#include <set>

namespace seamless::progress {
boost::json::object normal_decode_gather(const Result& row,Services& services,const std::string& user,
                                         std::int64_t epoch,std::int64_t sequence);
boost::json::object normal_read_lifecycle_gather(PGconn* connection,Services& services,
    const std::string& user,const std::string& permit,std::int64_t epoch,
    std::int64_t sequence,const std::string& hash) {
    using namespace boost::json;
    object response{{"Outcome","NotRecorded"},{"PermitId",permit},{"CommandEpoch",epoch},
        {"Sequence",sequence},{"CommandInputHash",hash},{"RecordedOutcome",""},{"Lease",nullptr}};
    auto row=query(connection,"SELECT input_hash,operation,outcome,payload::text FROM trade_proof.normal_command_result WHERE user_id=$1 AND epoch=$2 AND sequence=$3;",
        {{25,user},{20,std::to_string(epoch)},{20,std::to_string(sequence)}});
    if(!PQntuples(row.get())) return response;
    if(typed_field(row,0,0,{25,1042,1043})!=hash || typed_field(row,0,1,{25,1042,1043})!="Gather") {
        response["Outcome"]="IdempotencyConflict";
        return response;
    }
    auto decoded=normal_decode_gather(row,services,user,epoch,sequence);
    response["Outcome"]="Recorded";
    response["RecordedOutcome"]=decoded.at("Outcome");
    return response;
}
boost::json::object normal_decode_gather(const Result& row,Services& services,const std::string& user,
                                         std::int64_t epoch,std::int64_t sequence) {
    using namespace boost::json;
    auto outcome=typed_field(row,0,2,{25,1042,1043}).value_or("");
    object response;
    stored_result(typed_field(row,0,3,{25,1042,1043}).value_or(""),services.pool.schema_failure_flag(),[&](const value& raw){
        try {response=normal_payload::project_NormalProgressResponse(raw.as_object());}
        catch(const std::exception&) {return false;}
        const value body(response);
        auto obj=body.if_object();
        if(!obj) return false;
        auto equals=[&](auto key,const value& expected){auto p=obj->if_contains(key);return p && *p==expected;};
        if(!equals("Outcome",value(outcome)) || !equals("Recorded",true) || !equals("CommandEpoch",epoch) ||
            sequence==std::numeric_limits<std::int64_t>::max() || !equals("NextSequence",sequence+1)) return false;
        auto rev=obj->if_contains("ProgressRevision"), domains=obj->if_contains("ChangedDomains"), player=obj->if_contains("Player");
        if(!rev || !rev->is_int64() || rev->as_int64()<0 || !domains || !domains->is_array()) return false;
        if(outcome!="Ok") {
            static const std::set<std::string> failures{"StaleRevision","LimitExceeded","Cooldown","InvalidState","UnknownItem","SlotFull"};
            return failures.contains(outcome) && (!player || player->is_null()) && domains->as_array().empty();
        }
        if(!player || !player->is_object()) return false;
        const auto& d=domains->as_array();
        if(d!=array{"Inventory"} && d!=array{"Compendium","Inventory"} && d!=array{"Inventory","Quest"} &&
           d!=array{"Compendium","Inventory","Quest"}) return false;
        const auto& snapshot=player->as_object();
        auto matches=[&](auto key,const value& expected){auto p=snapshot.if_contains(key);return p && *p==expected;};
        return matches("UserId",value(user)) && matches("ProgressRevision",*rev) &&
            matches("CatalogVersion",services.catalogs.item_catalog.catalog_version) && matches("CatalogFingerprint",value(services.fingerprint));
    });
    return response;
}
}
