#include <seamless/gateway/recovery_http_slots.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/recovery_lease.hpp>
#include <seamless/gateway/progress_json.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <seamless/common/json.hpp>
#include <seamless/common/crypto.hpp>
#include <boost/locale/utf.hpp>
namespace seamless::gateway {
namespace {
bool text(std::string_view value) {
    if(value.size()>128 || gameshared::is_null_or_whitespace(value)) return false;
    for(auto pos=value.begin();pos!=value.end();) {
        auto c=boost::locale::utf::utf_traits<char>::decode(pos,value.end());
        if(c==boost::locale::utf::illegal || c==boost::locale::utf::incomplete) return false;
    }
    return true;
}
bool guid_n(std::string_view value) {
    value=gameshared::trim(value);
    return value.size()==32 && value.find_first_not_of("0123456789abcdefABCDEF")==value.npos;
}
}
static bool guid_d(std::string_view value) {
    value=gameshared::trim(value);
    if(value.size()!=36) return false;
    for(std::size_t i=0;i<value.size();++i) {
        if(i==8 || i==13 || i==18 || i==23) {if(value[i]!='-') return false;}
        else if(std::string_view("0123456789abcdefABCDEF").find(value[i])==value.npos) return false;
    }
    return true;
}
std::optional<std::string> lease_validation_body(const OutboxLeaseProof &p,std::int64_t now_ms) {
    try {
        if(!guid_n(p.holder_id) || !guid_n(p.request_id) || !text(p.zone_id) || !text(p.user_id) ||
           p.runtime_generation<=0 || p.runtime_generation>9000000000000LL || p.session_epoch<=0 ||
           !guid_d(p.placement_id) || (p.mode!="Active" && p.mode!="Recovery") ||
           p.fencing_token<=0 || p.expires_ms<=now_ms) return {};
        auto body=std::string("{\"HolderId\":")+progress_json_string(p.holder_id)+",\"RequestId\":"+progress_json_string(p.request_id)+
            ",\"ZoneId\":"+progress_json_string(p.zone_id)+",\"RuntimeGeneration\":"+std::to_string(p.runtime_generation)+
            ",\"UserId\":"+progress_json_string(p.user_id)+",\"SessionEpoch\":"+std::to_string(p.session_epoch)+
            ",\"PlacementId\":"+progress_json_string(p.placement_id)+",\"Mode\":"+progress_json_string(p.mode)+
            ",\"FencingToken\":\""+std::to_string(p.fencing_token)+"\",\"ExpiresUnixMilliseconds\":"+std::to_string(p.expires_ms)+"}";
        if(body.size()<=4096) return body;
    } catch(const std::exception &) {}
    return {};
}
bool matches_lease_response(const common::HttpResult &r,const OutboxLeaseProof &p) {
    if(r.error || !r.response || r.response->result()!=common::http::status::ok || r.response->body().size()>1024*1024) return false;
    std::string_view type=r.response->base()[common::http::field::content_type];
    if(!gameshared::equals_ordinal_ignore_case(gameshared::trim(type.substr(0,type.find(';'))),"application/json")) return false;
    try {
        const auto &s=r.response->body();
        auto root=boost::json::parse(s).as_object();
        if(!common::exact_keys(root,{"Outcome","FencingToken","ExpiresUnixMilliseconds"})) return false;
        bool in_string=false,escaped=false;
        unsigned fields=0;
        for(char c:s) {
            if(escaped) escaped=false;
            else if(in_string && c=='\\') escaped=true;
            else if(c=='"') in_string=!in_string;
            else if(!in_string && c==':') ++fields;
        }
        return fields==3 && root.at("Outcome").as_string()=="Valid" &&
               root.at("FencingToken").as_string()==std::to_string(p.fencing_token) &&
               root.at("ExpiresUnixMilliseconds").as_int64()==p.expires_ms;
    } catch(const std::exception &) {return false;}
}
}
namespace seamless::gateway {
using namespace std::chrono_literals;
OutboxLeaseClient::OutboxLeaseClient(Ports &p):workers_(std::make_shared<RecoveryHttpSlots>(p,"zone-outbox-lease-validator",16)),
    retained_(std::make_shared<std::atomic_uint>(0)),endpoint_(p.config.zone_manager_address),credential_(p.config.lease_validator_secret) {
    if(endpoint_.ends_with('/')) endpoint_.pop_back();
    endpoint_+="/internal/zone-outbox-leases/validate";
}
std::future<bool> OutboxLeaseClient::validate(OutboxLeaseProof proof,
        std::chrono::steady_clock::time_point deadline, std::stop_token cancellation) const {
    auto result=std::make_shared<std::promise<bool>>();auto future=result->get_future();
    auto utc=[] {return std::chrono::floor<std::chrono::milliseconds>(std::chrono::system_clock::now()).time_since_epoch().count();};
    if(!lease_validation_body(proof,utc())) {result->set_value(false);return future;}
    if(retained_->fetch_add(1)>=48) {--*retained_;result->set_value(false);return future;}
    auto expires=std::min(deadline,std::chrono::steady_clock::now()+1s);
    try {
        workers_->submit({[retained=retained_,result,utc,proof=std::move(proof),url=endpoint_,credential=credential_,deadline,cancellation](std::stop_token stop) {
            bool ok=false;
            try {
                std::stop_source linked;
                auto cancel=[&linked] {linked.request_stop();};
                std::stop_callback on_stop(stop,cancel), on_cancel(cancellation,cancel);
                if(!linked.stop_requested()) if(auto body=lease_validation_body(proof,utc())) {
                    common::HttpCall call;call.method=common::http::verb::post;call.url=url;call.body=std::move(*body);
                    call.headers.set(common::http::field::content_type,"application/json");
                    call.headers.set("X-Zone-Outbox-Lease-Validator-Credential",credential);
                    auto now=std::chrono::steady_clock::now();
                    auto end=std::min(deadline,now+3s);
                    call.cancellation=linked.get_token();
                    call.timeout=std::max(0ms,std::chrono::ceil<std::chrono::milliseconds>(end-now));call.body_limit=1024*1024;
                    ok=matches_lease_response(common::http_request(call),proof);
                }
            } catch(const std::exception &) {}
            --*retained;result->set_value(ok);
        },[retained=retained_,result](auto){--*retained;result->set_value(false);},expires});
    } catch(const std::exception &) {--*retained_;result->set_value(false);}
    return future;
}
void register_outbox_validation(Ports &p) {
    p.on(Start::lease_validation,[&p]{if(auto l=admission_ledger(p)) l->outbox_leases=std::make_shared<OutboxLeaseClient>(p);});
    p.on(Stop::lease_client,[&p]{if(auto l=admission_ledger(p)) l->outbox_leases.reset();});
}
}
