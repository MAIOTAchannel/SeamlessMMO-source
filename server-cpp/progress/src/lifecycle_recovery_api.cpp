#include <seamless/progress/routes.hpp>
#include <seamless/progress/input_rules.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/aspnet_json.hpp>
#include "normal_dto.hpp"
#include "lifecycle_recovery_rules.hpp"
#include <algorithm>
#include <array>
#include <seamless/progress/normal_events.hpp>
#include <seamless/progress/normal_recovery.hpp>
#include <seamless/gameshared/zone_progress_event.hpp>
#include <seamless/gameshared/canonical.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/lifecycle_authority.hpp>
#include <seamless/gameshared/lifecycle_recovery.hpp>



namespace seamless::progress {
namespace {
using boost::json::object;
using normal_dto::text;
using lifecycle_recovery::valid_authority_key;
using lifecycle_recovery::claim_signature;
using lifecycle_recovery::OpenPlacement;
using lifecycle_recovery::releasable_on_completion;

bool lower_hash(std::string_view value) {
    return value.size() == 64 && value.find_first_not_of("0123456789abcdef") == value.npos;
}

object completion_result(std::string_view outcome, boost::json::value receipt = nullptr) {
    return {{"Outcome",outcome},{"Claim",nullptr},{"Completion",std::move(receipt)},{"Message",""}};
}

bool enter(Services& services, PGconn* c, const std::string& user) {
    if (services.proof || !enter_runtime_gate(c)) return false;
    if (services.pool.has_catalog_failure()) throw DbError("");
    query(c,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1,0));",{{25,"trade-user:"+user}});
    services.pool.ensure_current_generation(c,services.generation);
    return runtime_allowed(c,false);
}

struct VerifiedRecord {
    gameshared::ZoneLifecycleAuthorityRecord data;
    std::string hash;
};

std::optional<VerifiedRecord> verify_record(std::string_view bytes) {
    using Codec = gameshared::ZoneLifecycleAuthorityCodec;
    auto record = Codec::decode(bytes);
    if (!record) return {};
    auto canonical = Codec::encode(*record);
    if (!canonical || !common::fixed_time_equal(*canonical,bytes)) return {};
    const auto digest = common::sha256(bytes);
    if (!digest) return {};
    constexpr char hex[] = "0123456789abcdef";
    std::string hash;
    for (unsigned char b : *digest) {
        hash += hex[b >> 4];
        hash += hex[b & 15];
    }
    return VerifiedRecord{std::move(*record),std::move(hash)};
}

object lookup_result(std::string_view outcome) {
    return {{"Outcome",outcome},{"UserId",""},{"RecoveryId",""},{"OriginalAuthorityKey",""},
        {"SidecarGeneration",0},{"SidecarSha256",""},{"CurrentOrdinaryConsumer",nullptr}};
}

void check_row(const Result& rows,std::initializer_list<Oid> types,std::initializer_list<int> nullable={}) {
    if (!PQntuples(rows.get())) return;
    int col=0;
    for (Oid type:types) {
        if (!typed_field(rows,0,col,{type}) && std::ranges::find(nullable,col)==nullable.end())
            throw std::bad_optional_access{};
        ++col;
    }
}

Result load_claim(PGconn* c,const std::string& user) {
    auto rows=query(c,R"(SELECT recovery_id,original_authority_key,original_authority_sha256,original_auth_session_id,
        original_session_epoch,original_consumer_epoch,original_placement_id,original_zone_id,original_zone_name,
        recovery_epoch,gateway_instance_id,routing_owner_fencing_token,sidecar_generation,sidecar_sha256,
        main_phase,permit_phase,recovery_role,operation_intent,recovery_action,correlation_id,claim_version
        FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=$1 FOR UPDATE;)",{{25,user}});
    check_row(rows,{2950,25,25,2950,20,20,2950,25,25,20,25,20,20,25,25,25,25,25,25,2950,20},{19});
    return rows;
}

Result load_lineage(PGconn* c,const gameshared::ZoneLifecycleFullC2& c2,const std::string& user) {
    auto rows=query(c,R"(SELECT r.session_epoch,p.session_epoch,p.zone_id,p.zone_name
        FROM trade_proof.player_root root
        JOIN trade_proof.session_registration r ON r.user_id=root.user_id AND r.auth_session_id=$1 AND r.session_epoch=$2
        JOIN trade_proof.player_zone_placement p ON p.user_id=root.user_id AND p.placement_id=$3
        WHERE root.user_id=$4 AND root.session_epoch=$2 AND p.session_epoch=$2 AND p.zone_id=$5 AND p.zone_name=$6
        FOR UPDATE OF root,r,p;)",{{2950,c2.auth_session_id},{20,std::to_string(c2.session_epoch)},
        {2950,c2.placement_id},{25,user},{25,c2.zone_id},{25,c2.zone_name}});
    check_row(rows,{20,20,25,25});
    return rows;
}
Result load_consumer(PGconn* c,const std::string& user) {
    auto rows=query(c,"SELECT auth_session_id,session_epoch,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token "
        "FROM trade_proof.player_progress_consumer WHERE user_id=$1 FOR UPDATE;",{{25,user}});
    check_row(rows,{2950,20,20,2950,25,20});
    return rows;
}

#include "lifecycle_recovery_claim.inc"
#include "lifecycle_recovery_advance.inc"
#include "lifecycle_recovery_ingress.inc"

object lookup_consumer(Services& svc, const object& request, const VerifiedRecord& verified) {
    const auto& rec = verified.data;
    const auto& c2 = rec.original_c2;
    const auto& user = c2.user_id;
    const auto& owner = request.at("CurrentRecoveryAuthority").as_object();
    const auto gateway = text(owner,"GatewayInstanceId");
    const auto fence = owner.at("RoutingOwnerFencingToken").as_int64();
    const auto id = text(request,"RecoveryId");
    const auto key = text(request,"OriginalAuthorityKey");
    const auto original = gameshared::lifecycle_original_authority_hash(c2);
    if (!original || rec.correlations.recovery_id != id || text(request,"UserId") != user ||
        gameshared::lifecycle_original_authority_key(c2) != key)
        return lookup_result("InvalidInput");

    auto lease = svc.pool.acquire();
    PGconn* c = lease.get();
    Transaction transaction(c);
    if (!enter(svc,c,user)) return lookup_result("Unavailable");
    auto completion = query(c,"SELECT original_authority_key,original_authority_sha256,confirmed_generation,confirmed_sha256,outcome "
        "FROM trade_proof.player_lifecycle_recovery_completion WHERE user_id=$1 AND recovery_id=$2 FOR UPDATE;",{{25,user},{2950,id}});
    check_row(completion,{25,25,20,25,25});
    if (PQntuples(completion.get())) {
        bool matches = field(completion,0,0)==key && field(completion,0,1)==original &&
            field(completion,0,2)==std::to_string(rec.generation) && field(completion,0,3)==verified.hash && field(completion,0,4)=="Completed";
        return lookup_result(matches ? "RecoveryAlreadyCompleted" : "RecoveryConflict");
    }
    auto claim = load_claim(c,user);
    const auto may_acquire = [&](const Result& row,int name,int token) {
        auto prior = std::stoll(field(row,0,token).value());
        return fence > prior || (fence == prior && field(row,0,name) == gateway);
    };
    if (PQntuples(claim.get())) {
        auto generation = std::stoll(field(claim,0,12).value());
        bool checkpoint = (rec.generation == generation && field(claim,0,13) == verified.hash) ||
            (generation < INT64_MAX && rec.generation == generation + 1);
        bool matches = checkpoint && field(claim,0,0)==id && field(claim,0,1)==key && field(claim,0,2)==original &&
            field(claim,0,3)==c2.auth_session_id && field(claim,0,4)==std::to_string(c2.session_epoch) &&
            field(claim,0,5)==std::to_string(c2.consumer_epoch) && field(claim,0,6)==c2.placement_id &&
            field(claim,0,7)==c2.zone_id && field(claim,0,8)==c2.zone_name;
        // The confirmed source still owns the per-user claim. Keep the exact
        // activated transfer destination retrying until its claim is installed.
        if (rec.phase==Phase::active && rec.role==Role::main && !c2.transfer_id.empty() &&
            field(claim,0,0)!=id && field(claim,0,19)==c2.transfer_id &&
            field(claim,0,3)==c2.auth_session_id && number(claim,4)==c2.session_epoch &&
            may_acquire(claim,10,11) && PQntuples(query(c,R"(SELECT 1 FROM trade_proof.player_zone_switch_result
                WHERE user_id=$1 AND transfer_id=$2 AND source_placement_id=$3 AND destination_placement_id=$4
                AND destination_session_epoch=$5 AND destination_zone_id=$6 AND destination_zone_name=$7 AND outcome='Ok';)",
                {{25,user},{2950,c2.transfer_id},{2950,field(claim,0,6)},{2950,c2.placement_id},
                 {20,std::to_string(c2.session_epoch)},{25,c2.zone_id},{25,c2.zone_name}}).get()))
            return lookup_result("Busy");
        return lookup_result(matches && may_acquire(claim,10,11) ? "ClaimExists" : "RecoveryConflict");
    }
    auto lineage = load_lineage(c,c2,user);
    if (!PQntuples(lineage.get())) return lookup_result("LineageMismatch");
    auto row = load_consumer(c,user);
    if (!PQntuples(row.get())) return lookup_result("ConsumerSuperseded");
    auto epoch = std::stoll(field(row,0,2).value());
    bool descends = field(row,0,0)==c2.auth_session_id && field(row,0,1)==std::to_string(c2.session_epoch) &&
        (epoch>c2.consumer_epoch || (epoch==c2.consumer_epoch && field(row,0,3)==c2.consumer_claim_id &&
         field(row,0,4)==c2.gateway_instance_id && field(row,0,5)==std::to_string(c2.routing_owner_fencing_token)));
    if (!descends || !may_acquire(row,4,5)) return lookup_result("ConsumerSuperseded");
    if (!runtime_allowed(c,false)) return lookup_result("Unavailable");
    object consumer{{"SessionEpoch",c2.session_epoch},{"AuthSessionId",c2.auth_session_id},{"ConsumerEpoch",epoch},
        {"ConsumerClaimId",field(row,0,3).value()},{"GatewayInstanceId",field(row,0,4).value()},
        {"RoutingOwnerFencingToken",std::stoll(field(row,0,5).value())}};
    return {{"Outcome","Ok"},{"UserId",user},{"RecoveryId",id},{"OriginalAuthorityKey",key},
        {"SidecarGeneration",rec.generation},{"SidecarSha256",verified.hash},{"CurrentOrdinaryConsumer",consumer}};
}

object read_completion(Services& services, const object& dto) {
    const auto user = text(dto,"UserId");
    const auto id = text(dto,"RecoveryId");
    const auto key = text(dto,"OriginalAuthorityKey");
    const auto original_hash = text(dto,"OriginalAuthoritySha256");
    const auto hash = text(dto,"ConfirmedSha256");
    const auto generation = dto.at("ConfirmedGeneration").as_int64();
    if (dto.at("ProtocolVersion").as_int64() != 2 || !valid_user(user) || parse_guid(id) != id ||
        id == "00000000-0000-0000-0000-000000000000" || !valid_authority_key(key) ||
        !lower_hash(original_hash) || generation <= 0 || !lower_hash(hash))
        return completion_result("InvalidInput");

    object result = completion_result("Unavailable");
    if (!services.dispatcher.run(user,[&] {
        try {
            auto connection = services.pool.acquire();
            auto* c = connection.get();
            Transaction transaction(c);
            if (!enter(services,c,user)) return;
            auto rows = query(c,"SELECT original_authority_key,original_authority_sha256,confirmed_generation,confirmed_sha256,outcome "
                "FROM trade_proof.player_lifecycle_recovery_completion WHERE user_id=$1 AND recovery_id=$2;",{{25,user},{2950,id}});
            check_row(rows,{25,25,20,25,25});
            if (!PQntuples(rows.get())) {
                result = completion_result("NotFound");
                return;
            }
            for (int i=0; i<5; ++i) {
                if (!field(rows,0,i)) {
                    services.pool.schema_failure_flag().store(true);
                    return;
                }
            }
            if (field(rows,0,0)!=key || field(rows,0,1)!=original_hash || field(rows,0,2)!=std::to_string(generation) ||
                field(rows,0,3)!=hash || field(rows,0,4)!="Completed") {
                result = completion_result("CompletionConflict");
                return;
            }
            object receipt{{"UserId",user},{"RecoveryId",id},{"OriginalAuthorityKey",key},
                {"OriginalAuthoritySha256",original_hash},{"ConfirmedGeneration",generation},{"ConfirmedSha256",hash},{"Outcome","Completed"}};
            result = completion_result("Completed",std::move(receipt));
        } catch (const std::bad_optional_access&) {
            services.pool.schema_failure_flag().store(true);
        } catch (const DbError&) {
            result = completion_result("Unavailable");
        }
    })) return completion_result("Busy");
    return result;
}
}

void register_lifecycle_recovery_api(common::HttpServer& server, Services& services) {
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/create",
        [&services](const common::HttpRequest& req,const auto&) { return create_request(services,req); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/current-consumer",
        [&services](const common::HttpRequest& req,const auto&) {
            auto invalid = [](common::http::status status) { return aspnet_json_reply(status,lookup_result("InvalidInput")); };
            using enum common::http::status;
            std::string_view body = req.body();
            if (body.starts_with("\xef\xbb\xbf")) body.remove_prefix(3);
            auto root = parse_dto_json(body);
            if (!root) return invalid(bad_request);
            auto keys = dto_exact_properties(*root,{"ProtocolVersion","UserId","RecoveryId","OriginalAuthorityKey","AuthorityRecord","CurrentRecoveryAuthority"});
            if (keys == DtoExactProperties::invalid_name) return common::response(internal_server_error);
            if (keys != DtoExactProperties::match) return invalid(bad_request);
            bind_dto_object(*root,[&](std::string_view key,const DtoValue& value) {
                if (key=="CurrentRecoveryAuthority")
                    keys = dto_exact_properties(value,{"GatewayInstanceId","RoutingOwnerFencingToken","ZoneRegistrationValidated","RecoveryLeaseValidated","RedisOwnershipValidated"});
                return true;
            });
            if (keys == DtoExactProperties::invalid_name) return common::response(internal_server_error);
            if (keys != DtoExactProperties::match) return invalid(bad_request);
            if (!dto_valid_raw_utf8(*root)) return common::response(internal_server_error);
            boost::system::error_code error;
            auto parsed = boost::json::parse(body,error);
            if (error) return invalid(bad_request);
            auto* dto = &parsed.as_object();
            auto& owner = dto->at("CurrentRecoveryAuthority").as_object();
            if (!owner.at("RoutingOwnerFencingToken").is_int64()) return invalid(bad_request);
            for (auto name : {"ZoneRegistrationValidated","RecoveryLeaseValidated","RedisOwnershipValidated"})
                if (!owner.contains(name) || !owner.at(name).is_bool()) return invalid(bad_request);
            for (auto name : {"UserId","RecoveryId","OriginalAuthorityKey","AuthorityRecord"})
                if (!dto->at(name).is_string() && !dto->at(name).is_null()) return invalid(bad_request);
            if ((!owner.at("GatewayInstanceId").is_string() && !owner.at("GatewayInstanceId").is_null()) ||
                !integer(dto->at("ProtocolVersion"),INT32_MIN,INT32_MAX)) return invalid(bad_request);
            auto encoded = text(*dto,"AuthorityRecord");
            std::erase_if(encoded,[](char ch){ return ch==' ' || ch=='\t' || ch=='\r' || ch=='\n'; });
            auto bytes = common::base64_decode(encoded);
            if (!bytes && !encoded.empty()) return invalid(bad_request);
            const auto user = text(*dto,"UserId");
            const auto id = text(*dto,"RecoveryId");
            if (dto->at("ProtocolVersion").as_int64()!=2 || !valid_user(user) || parse_guid(id)!=id ||
                id=="00000000-0000-0000-0000-000000000000" || !valid_authority_key(text(*dto,"OriginalAuthorityKey")) ||
                !valid_user(text(owner,"GatewayInstanceId")) || owner.at("RoutingOwnerFencingToken").as_int64()<=0 ||
                !owner.at("ZoneRegistrationValidated").as_bool() || !owner.at("RecoveryLeaseValidated").as_bool() ||
                !owner.at("RedisOwnershipValidated").as_bool() || !bytes) return invalid(ok);
            auto rec = verify_record(*bytes);
            if (!rec || rec->data.original_c2.user_id!=user || rec->data.correlations.recovery_id!=id ||
                gameshared::lifecycle_original_authority_key(rec->data.original_c2)!=text(*dto,"OriginalAuthorityKey")) return invalid(ok);
            object result = lookup_result("Unavailable");
            if (!services.dispatcher.run(user,[&] {
                try { result = lookup_consumer(services,*dto,*rec); }
                catch (const DbError&) {}
                catch (const std::bad_optional_access&) { services.pool.schema_failure_flag().store(true); }
            })) result = lookup_result("Busy");
            return aspnet_json_reply(ok,result);
        });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/checkpoint",
        [&services](const common::HttpRequest& req,const auto&) { return change_request(services,req,false); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/takeover",
        [&services](const common::HttpRequest& req,const auto&) { return change_request(services,req,true); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/terminal-cleanup-takeover",
        [&services](const common::HttpRequest& req,const auto&) { return terminal_request(services,req); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/claims/complete",
        [&services](const common::HttpRequest& req,const auto&) { return complete_request(services,req); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/completions/query",
        [&services](const common::HttpRequest& req,const auto&) {
            object dto{{"ProtocolVersion",2},{"UserId",""},{"RecoveryId",""},{"OriginalAuthorityKey",""},
                {"OriginalAuthoritySha256",""},{"ConfirmedGeneration",0},{"ConfirmedSha256",""}};
            if (auto error = read_lifecycle_dto(req,dto)) return common::response(*error);
            return aspnet_json_reply(common::http::status::ok,read_completion(services,dto));
        });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/lifecycle/inspect",
        [&services](const common::HttpRequest& req,const auto&) { return advance_request(services,req,Advance::inspect); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/lifecycle/advance-close",
        [&services](const common::HttpRequest& req,const auto&) { return advance_request(services,req,Advance::close); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/lifecycle/advance-switch",
        [&services](const common::HttpRequest& req,const auto&) { return advance_request(services,req,Advance::switch_zone); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/lifecycle/prepared-cancel",
        [&services](const common::HttpRequest& req,const auto&) { return advance_request(services,req,Advance::cancel); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/recovered-events/lease",
        [&services](const common::HttpRequest& req,const auto&) { return ingress_request(services,req,true,false); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/recovered-events/submit",
        [&services](const common::HttpRequest& req,const auto&) { return ingress_request(services,req,true,true); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/recovered-gather/lease",
        [&services](const common::HttpRequest& req,const auto&) { return ingress_request(services,req,false,false); });
    server.route(common::http::verb::post,"/api/progress/lifecycle-recovery/recovered-gather/query",
        [&services](const common::HttpRequest& req,const auto&) { return ingress_request(services,req,false,true); });
}
}

