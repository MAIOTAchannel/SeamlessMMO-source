#include <seamless/progress/database.hpp>
#include <seamless/progress/progress_metrics.hpp>
#include <seamless/progress/routes.hpp>
#include <seamless/progress/json.hpp>
#include <seamless/progress/request_policy.hpp>
#include <seamless/progress/runtime_settings.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/common/shutdown.hpp>
#include <boost/json.hpp>
#include <charconv>
#include <filesystem>
#include <fstream>
#include <iostream>

namespace seamless::progress {
namespace {
constexpr char base_sql[] =
#include "BaseSql.inc"
;
constexpr char catalog_sql[] =
#include "CatalogSql.inc"
;
std::optional<std::string_view> env(const char* name) {
    if(auto value=std::getenv(name)) return value;
    return {};
}
// Declare after the state borrowed by callbacks. This covers normal return and
// startup failure after the listener has already admitted a request.
struct DrainHttpHandlers {
    common::HttpServer& server;
    ~DrainHttpHandlers() {
        server.stop();
        server.wait_for_handlers();
    }
};
[[noreturn]] void fatal(const std::string& message) { std::cerr << message << std::endl; std::abort(); }
std::string required(const char* name) {
    auto value=env(name);
    if(!value || value->find_first_not_of(" \t\r\n")==value->npos) fatal(std::string(name)+" is required.");
    return std::string(*value);
}
unsigned short port(std::string_view s) {
    unsigned short result{};
    auto [end,ec]=std::from_chars(s.data(),s.data()+s.size(),result);
    if(ec!=std::errc{} || end!=s.data()+s.size() || !result) fatal("Invalid listening port");
    return result;
}
bool schema_ok(PGconn* c) {
    if(PQserverVersion(c)/10000!=16) return false;
    query(c,"SET LOCAL search_path = pg_catalog;");
    constexpr char unexpected_sql[] =
#include "unexpected_objects.inc"
    ;
    if(field(query(c,unexpected_sql),0,0)!="f") return false;
    auto state=query(c,"SELECT schema_version,schema_fingerprint,postgres_major FROM trade_proof.progress_schema_state WHERE id=1;");
    auto version=typed_field(state,0,0,{23});
    if((version!="6" && version!="7") || typed_field(state,0,2,{23})!="16") return false;
    const auto expected=version=="6"?"4131dc20fe0dcf301f8c1177c4edf9456c4a6ced0c40f7e7ec0dadc01cb38a35":"fb452313ef01a65941208ca36846a39d0c2e7329decd69fad2f31d0cebc23a99";
    if(typed_field(state,0,1,{25})!=expected) return false;
    static constexpr char inventory_sql[] =
#include "inventory_sql.inc"
    ;
    static constexpr std::string_view v6 =
#include "v6_manifest.inc"
    ;
    static constexpr std::string_view v7 =
#include "v7_manifest.inc"
    ;
    auto objects=query(c,inventory_sql);
    std::string manifest;
    for(int i=0;i<PQntuples(objects.get());++i) {if(i)manifest+="\n";manifest+=field(objects,i,0).value();}
    if(manifest!=(version=="6"?v6:v7)) return false;
    std::string bytes;
    auto append=[&](std::string_view value){
        auto n=static_cast<std::uint64_t>(value.size());
        for(int shift=56;shift>=0;shift-=8) bytes.push_back(static_cast<char>((n>>shift)&255));
        bytes+=value;
    };
    append("progress-postgresql16-schema-v"+*version);
    auto rows=query(c,catalog_sql);
    for(int i=0;i<PQntuples(rows.get());++i) for(int j=0;j<3;++j) append(field(rows,i,j).value());
    auto digest=common::sha256(bytes);
    std::string hex;
    if(!digest) return false;
    for(unsigned char b:*digest){constexpr char h[]="0123456789abcdef";hex+=h[b>>4];hex+=h[b&15];}
    return hex==expected;
}
}
int run() {
    auto settings=parse_runtime_settings(env("PROGRESS_RUNTIME_MODE"),env("PROGRESS_ISOLATED_REWARD_PROOF_MODE"));
    if(!settings){std::cerr<<"ProgressRuntimeModeInvalid\n";return 78;}
    auto connection=required("PROGRESS_POSTGRES_CONNECTION_STRING");
    const auto configured_secret = env("PROGRESS_SERVICE_SECRET").value_or("");
    if (!valid_service_secret(configured_secret)) fatal("PROGRESS_SERVICE_SECRET is required.");
    std::string secret(configured_secret);
    auto dir=std::filesystem::read_symlink("/proc/self/exe").parent_path();
    struct Catalog {const char* key;const char* file;const char* label;};
    Catalogs catalogs; std::string fingerprint;
    for(auto item:{Catalog{"PROGRESS_REWARD_CATALOG_PATH","reward-catalog.json","Reward"},
                  Catalog{"PROGRESS_ITEM_CATALOG_PATH","items.json","Item"},
                  Catalog{"PROGRESS_QUEST_CATALOG_PATH","quests.json","Quest"},
                  Catalog{"PROGRESS_SKILL_CATALOG_PATH","skills.json","Skill"}}) {
        auto configured=env(item.key);
        std::ifstream stream(configured ? std::filesystem::path(*configured) : dir/item.file);
        std::string data{std::istreambuf_iterator<char>(stream),{}};
        boost::system::error_code error;
        boost::json::parse_options parse_options;
        parse_options.max_depth=64;
        bool relaxed=std::string_view(item.label)=="Quest" || std::string_view(item.label)=="Skill";
        parse_options.allow_comments=relaxed;parse_options.allow_trailing_commas=relaxed;
        auto root=boost::json::parse(data,error,{},parse_options);
        if(!root.is_object() || error) fatal(std::string(item.label)+" catalog cannot be loaded");
        if(std::string_view(item.label)=="Item" && !unique_object_keys(data,true)) fatal("Item catalog cannot be loaded: duplicate property");
        if(std::string_view(item.label)=="Item") {
            auto parsed=gameshared::parse_items(data,true);
            if(!parsed) fatal("Item catalog cannot be loaded: "+parsed.message);
            catalogs.item_catalog=std::move(parsed.value);
        }
        auto& dest=std::string_view(item.label)=="Item"?catalogs.items:std::string_view(item.label)=="Quest"?catalogs.quests:std::string_view(item.label)=="Skill"?catalogs.skills:catalogs.rewards;
        if(std::string_view(item.label)!="Item") normalize_catalog_keys(root);
        if(std::string_view(item.label)=="Quest") {
            try { normalize_quest_objectives(root.as_object(),data); }
            catch(const std::exception& e) { fatal(std::string("Quest catalog cannot be loaded: ")+e.what()); }
        }
        dest=std::move(root.as_object());
    }
    try {catalogs.validate();fingerprint=catalogs.fingerprint();} catch(const std::exception& e){fatal(std::string("Catalog cannot be loaded: ")+e.what());}
    common::ShutdownSignal shutdown;
    common::Metrics metrics;
    ProgressMetrics instruments(metrics);
    common::HttpServerOptions metrics_options;
    metrics_options.address=env("PROGRESS_METRICS_HOST").value_or("127.0.0.1");
    auto metrics_port=env("PROGRESS_METRICS_PORT").value_or("");
    metrics_options.port=metrics_port.find_first_not_of(" \t\r\n")==metrics_port.npos ? 9185 : port(metrics_port);
    common::HttpServer metrics_server(metrics_options);
    common::register_metrics(metrics_server,metrics);
    DrainHttpHandlers drain_metrics{metrics_server};
    metrics_server.start();
    std::cout<<"Progress metrics on TCP "<<metrics_options.address<<":"<<metrics_options.port<<" (/metrics)"<<std::endl;
    const auto db_pool_size = parse_bounded_positive_int(env("PROGRESS_DB_MAX_POOL_SIZE"), 100, 500);
    if (!db_pool_size) fatal("Invalid PROGRESS_DB_MAX_POOL_SIZE");
    const auto max_requests = parse_bounded_positive_int(env("PROGRESS_MAX_CONCURRENT_REQUESTS"), 128, 512);
    if (!max_requests) fatal("Invalid PROGRESS_MAX_CONCURRENT_REQUESTS");
    Pool pool(connection, *db_pool_size, &instruments);
    const bool proof=settings->mode==RuntimeMode::isolated_proof;
    std::string generation;
    try {
        auto lease=pool.acquire();
        auto c=lease.get();
        Transaction tx(c);
        if(!enter_runtime_gate(c) || !runtime_allowed(c,proof) || (!proof && (!schema_ok(c) || !catalogs.validate_rows(c)))) throw DbError("");
        if(proof) {
            query(c,base_sql);
            query(c,"INSERT INTO trade_proof.service_state (id, generation) VALUES (1, 0) ON CONFLICT (id) DO NOTHING;");
        }
        if(!proof) {
            auto descriptor=query(c,"SELECT schema_version,schema_fingerprint FROM trade_proof.progress_schema_state WHERE id=1;");
            pool.set_canonical_schema(field(descriptor,0,0).value(),field(descriptor,0,1).value());
        }
        auto issued=query(c,"UPDATE trade_proof.service_state SET generation=generation+1 WHERE id=1 RETURNING generation;");
        generation=proof?field(issued,0,0).value_or("0"):typed_field(issued,0,0,{20}).value();
        if(!proof && (!schema_ok(c) || !runtime_allowed(c,false))) throw DbError("");
        tx.commit();
        if(proof){Transaction snapshot(c,true);if(!catalogs.validate_rows(c)) throw DbError("");snapshot.commit();}
    } catch(const std::exception&) { std::cerr<<"ProgressStartupUnavailable\n"; return 78; }
    common::HttpServerOptions options;
    auto url=env("ASPNETCORE_Kestrel__Endpoints__Https__Url").value_or(env("ASPNETCORE_URLS").value_or("http://127.0.0.1:5000"));
    auto separator=url.find("://");
    auto colon=url.rfind(':');
    if(separator==url.npos || colon<=separator+2) fatal("Invalid endpoint");
    options.address=url.substr(separator+3,colon-separator-3);
    if(options.address=="+" || options.address=="*") options.address="0.0.0.0";
    if(options.address=="localhost") options.address="127.0.0.1";
    options.port=port(url.substr(colon+1));
    if(url.starts_with("https://")) {
        options.certificate_pem=required("ASPNETCORE_Kestrel__Endpoints__Https__Certificate__Path");
        options.private_key_pem=required("ASPNETCORE_Kestrel__Endpoints__Https__Certificate__KeyPath");
    }
    UserCommandDispatcher::Limits limits;
    limits.running = *max_requests;
    limits.pending = std::max(limits.pending, limits.running);
    options.handler_workers=limits.running;
    // A queued callback must enter the dispatcher to start its deadline. One additional
    // slot lets it reject a request when all pending command slots have been taken.
    options.max_handler_workers=limits.pending+1;
    options.track_request_cancellation=true;
    options.body_limit=81316;
    common::HttpServer server(options);
    register_request_policy(server,secret);
    auto health=[&](bool guild) {
        bool ready=false;
        try {
            auto lease=pool.acquire();
            auto c=lease.get();
            Transaction tx(c);
            ready=!pool.schema_failure() && !pool.has_catalog_failure() && enter_runtime_gate(c);
            auto check_mode=[&]{ return runtime_allowed(c,proof); };
            auto check_generation=[&]{
                auto rows=query(c,guild ? "SELECT generation FROM trade_proof.service_state WHERE id=1 FOR SHARE;" :
                    "SELECT generation FROM trade_proof.service_state WHERE id=1;");
                auto value=field(rows,0,0);
                if(!value || PQftype(rows.get(),0)!=20){pool.schema_failure_flag()=true;return false;}
                return *value==generation;
            };
            if(ready) ready=guild ? check_generation() && check_mode() : check_mode() && check_generation();
            if(ready && guild) ready=field(query(c,"SELECT state='Ready' FROM trade_proof.guild_cutover_state WHERE id=1;"),0,0)=="t";
        } catch(const DbError&) {ready=false;}
        auto status=ready?common::http::status::ok:common::http::status::service_unavailable;
        if(guild && !ready) return common::response(status);
        auto reply=common::response(status,guild?"{\"Outcome\":\"Ready\"}":ready?"{\"Status\":\"ready\",\"Generation\":"+generation+"}":"{\"Status\":\"unavailable\"}","application/json; charset=utf-8");
        reply.erase(common::http::field::content_length);
        reply.chunked(true);
        return reply;
    };
    server.route(common::http::verb::get,"/health",[&](auto&,auto&){return health(false);});
    if(!proof) server.route(common::http::verb::get,"/health/guild",[&](auto&,auto&){return health(true);});
    int timeout=3;
    if(auto setting=env("PROGRESS_QUEUE_TIMEOUT_SECONDS"); setting && setting->find_first_not_of(" \t\r\n")!=setting->npos) {
        try {
            std::size_t consumed=0; std::string raw(*setting);
            timeout=std::stoi(raw,&consumed);
            if(raw.find_first_not_of(" \t\r\n",consumed)!=raw.npos || timeout<1 || timeout>60) fatal("Invalid PROGRESS_QUEUE_TIMEOUT_SECONDS");
        } catch(...) {fatal("Invalid PROGRESS_QUEUE_TIMEOUT_SECONDS");}
    }
    UserCommandDispatcher dispatcher(limits,std::chrono::seconds(timeout));
    Services services{pool,catalogs,fingerprint,dispatcher,instruments,proof,generation,settings->isolated_reward_proof,secret};
    register_normal_api(server,services);register_trade_api(server,services);
    if(!proof) {register_lifecycle_recovery_api(server,services);
    register_placements_api(server,services);register_guild_friends_api(server,services);}
    DrainHttpHandlers drain_requests{server};
    server.start();
    std::cout<<"Now listening on: "<<url<<std::endl;
    shutdown.wait();
    return 0;
}
}
int main() {return seamless::progress::run();}














