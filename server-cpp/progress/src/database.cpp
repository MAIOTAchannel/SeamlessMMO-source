#include <seamless/progress/database.hpp>
#include <algorithm>
#include <cctype>
#include <map>
#include <seamless/progress/progress_metrics.hpp>
#include "socket_bytes.hpp"
#include <chrono>
#include <charconv>
#include <climits>
#include <system_error>
#include <cerrno>
#include <cstdlib>
#include <poll.h>
#include <sys/socket.h>
#include <seamless/common/http.hpp>

namespace seamless::progress {
namespace {
thread_local Pool* current_pool=nullptr;
enum class TrafficKind { command, transaction };

using Clock = std::chrono::steady_clock;
Clock::time_point deadline(int seconds) {
    return seconds ? Clock::now() + std::chrono::seconds(seconds) : Clock::time_point::max();
}
std::stop_token request_token() {
    const auto* info = common::current_http_connection();
    return info ? info->cancellation : std::stop_token{};
}
void check_wait(Clock::time_point end, std::stop_token token) {
    if (token.stop_requested()) throw std::system_error(std::make_error_code(std::errc::operation_canceled));
    if (Clock::now() >= end) throw DbError("57014");
}
void wait_socket(PGconn* connection, short events, Clock::time_point end, std::stop_token token) {
    pollfd fd{PQsocket(connection), events, 0};
    if (fd.fd < 0) throw DbError("");
    for (;;) {
        check_wait(end, token);
        int ms = token.stop_possible() ? 50 : -1;
        if (end != Clock::time_point::max()) {
            auto remaining = std::chrono::ceil<std::chrono::milliseconds>(end - Clock::now()).count();
            ms = static_cast<int>(std::clamp<decltype(remaining)>(remaining, 0, ms < 0 ? INT_MAX : ms));
        }
        const int ready = ::poll(&fd, 1, ms);
        if (ready > 0) return;
        if (ready < 0 && errno != EINTR) throw DbError("");
    }
}
struct Traffic {
    PGconn* connection;
    ProgressMetrics* metrics;
    TrafficKind kind;
    const char* sql;
    std::chrono::steady_clock::time_point started=std::chrono::steady_clock::now();
    SocketBytes initial{};
    bool sampled=metrics && socket_bytes(PQsocket(connection),initial);
    ~Traffic() {
        if(!metrics)return;
        try {
            if (kind == TrafficKind::command) {
                const auto seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
                metrics->commands.add(1, {"observed"});
                metrics->duration.observe(seconds);
            }
            if (kind == TrafficKind::transaction) {
                const auto seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
                const char* statement = sql[0] == 'B' ? "begin" : sql[0] == 'C' ? "commit" : "rollback";
                metrics->transaction_duration.observe(seconds, {statement});
            }
            SocketBytes last{};
            if(sampled && socket_bytes(PQsocket(connection),last)){
                if (last.received >= initial.received)
                    metrics->bytes.add(static_cast<double>(last.received - initial.received), {"read"});
                if (last.sent >= initial.sent)
                    metrics->bytes.add(static_cast<double>(last.sent - initial.sent), {"write"});
            }
        } catch(...) {}
    }
};
}
Param bytea(std::span<const unsigned char> data) {
    std::string s="\\x"; constexpr char hex[]="0123456789abcdef";
    for(unsigned char c:data){s+=hex[c>>4];s+=hex[c&15];}
    return {17,std::move(s)};
}
std::optional<std::string> binary_field(const Result& r,int row,int col) {
    auto value=typed_field(r,row,col,{17});if(!value)return {};
    std::size_t size{};
    auto bytes=PQunescapeBytea(reinterpret_cast<const unsigned char*>(value->c_str()),&size);
    if(!bytes)throw std::bad_alloc();
    std::unique_ptr<unsigned char,decltype(&PQfreemem)> holder(bytes,PQfreemem);
    return std::string(reinterpret_cast<char*>(bytes),size);
}
boost::json::value stored_result(std::string_view json,std::atomic_bool& schema_failure,
                                 const std::function<bool(const boost::json::value&)>& valid) {
    boost::system::error_code ec;
    auto v=boost::json::parse(json,ec);
    if(ec || v.is_null() || !valid(v)){schema_failure=true;throw DbError("42804");}
    return v;
}
void Pool::ensure_current_generation(PGconn* connection, std::string_view expected, bool for_share) {
    auto row = query(connection, for_share ? "SELECT generation FROM trade_proof.service_state WHERE id=1 FOR SHARE;" : "SELECT generation FROM trade_proof.service_state WHERE id=1;");
    auto generation = field(row, 0, 0);
    if (!generation || PQftype(row.get(), 0) != 20) {
        schema_failure_ = true;
        throw DbError("42804");
    }
    if (*generation != expected) throw DbError("");
}
bool enter_runtime_gate(PGconn* c) {
    return field(query(c,"SELECT pg_catalog.pg_try_advisory_xact_lock_shared(pg_catalog.hashtextextended($1,0));",
                       {{25,"legacy-progress-import-cutover"}}),0,0)=="t";
}
void Pool::set_canonical_schema(std::string version, std::string fingerprint) {
    canonical_schema_.emplace(std::move(version), std::move(fingerprint));
}

bool runtime_allowed(PGconn* c, bool proof) {
    if (current_pool && (current_pool->schema_failure() || current_pool->has_catalog_failure())) return false;
    if(proof) {
        if(field(query(c,"SELECT pg_catalog.to_regclass('trade_proof.progress_cutover_operation') IS NOT NULL;"),0,0)=="f") return true;
        return field(query(c,"SELECT NOT EXISTS(SELECT 1 FROM trade_proof.progress_cutover_operation);"),0,0)=="t";
    }
    try {
        // ProgressRuntimeGate.HasRecordedVersionAsync compares the live row to the startup descriptor.
        bool recorded = true;
        bool ready = false;
        if (current_pool && current_pool->canonical_schema_) {
            const auto& [version, fingerprint] = *current_pool->canonical_schema_;
            recorded = field(query(c,"SELECT pg_catalog.to_regclass('trade_proof.progress_schema_state') IS NOT NULL;"),0,0) == "t";
            if (recorded) {
                auto schema = query(c,"SELECT schema_version,schema_fingerprint,postgres_major, EXISTS (SELECT 1 FROM trade_proof.progress_cutover_state s JOIN trade_proof.progress_cutover_operation o ON o.id=s.id WHERE s.id=1 AND s.state='Ready' AND o.phase='Completed' AND s.source_manifest_sha256 ~ '^[0-9a-f]{64}$' AND o.batch_manifest_sha256=s.source_manifest_sha256) FROM trade_proof.progress_schema_state WHERE id=1;");
                recorded = field(schema,0,0) == version && field(schema,0,1) == fingerprint &&
                    field(schema,0,2) == "16" && PQftype(schema.get(),0) == 23 &&
                    PQftype(schema.get(),1) == 25 && PQftype(schema.get(),2) == 23;
                ready = recorded && field(schema,0,3) == "t";
            }
        } else {
            ready = field(query(c,"SELECT EXISTS (SELECT 1 FROM trade_proof.progress_cutover_state s "
                "JOIN trade_proof.progress_cutover_operation o ON o.id=s.id WHERE s.id=1 AND s.state='Ready' AND o.phase='Completed' "
                "AND s.source_manifest_sha256 ~ '^[0-9a-f]{64}$' AND o.batch_manifest_sha256=s.source_manifest_sha256);"),0,0)=="t";
        }
        if(!ready && current_pool) current_pool->schema_failure_flag()=true;
        return ready;
    } catch (const DbError&) {
        // query() records the same schema SQLSTATEs as ObserveDatabaseFailure.
        return false;
    }
}
DbError::DbError(std::string sqlstate) : std::runtime_error("PostgreSQL operation failed"), state(std::move(sqlstate)) {}
bool DbError::retryable() const { return state == "40001" || state == "40P01"; }
namespace {
Result query_with_traffic(PGconn* c, const char* sql, const std::vector<Param>& params, TrafficKind kind) {
    std::vector<Oid> types;
    std::vector<const char*> values;
    for (const auto& p : params) {
        // PostgreSQL text cannot represent NUL. libpq would silently truncate the identity.
        if (p.value && p.value->find('\0') != std::string::npos) throw DbError("22021");
        types.push_back(p.type);
        values.push_back(p.value ? p.value->c_str() : nullptr);
    }
    Traffic traffic{c, current_pool ? current_pool->metrics() : nullptr, kind, sql};
    auto token = request_token();
    const int timeout = current_pool ? current_pool->command_timeout_seconds() : 30;
    auto end = deadline(timeout);
    check_wait(end, token);
    if (PQsetnonblocking(c, 1) != 0) throw DbError("");
    int sent = params.empty() ? PQsendQuery(c, sql) :
        PQsendQueryParams(c, sql, static_cast<int>(params.size()), types.data(), values.data(), nullptr, nullptr, 0);
    if (!sent) throw DbError("");
    Result r(nullptr, PQclear);
    try {
        for (;;) {
            const int pending = PQflush(c);
            if (pending == 0) break;
            if (pending < 0) throw DbError("");
            wait_socket(c, POLLOUT, end, token);
            end = deadline(timeout);
        }
        for (;;) {
            while (PQisBusy(c)) {
                wait_socket(c, POLLIN, end, token);
                if (!PQconsumeInput(c)) throw DbError("");
                // Npgsql renews the read budget as result data arrives.
                end = deadline(timeout);
            }
            auto* next = PQgetResult(c);
            if (!next) break;
            r.reset(next);
        }
    } catch (...) {
        // Closing this transport cancels the backend even during a lock wait via
        // client_connection_check_interval. A second blocking libpq connection to
        // send CancelRequest would itself have no deadline on libpq 16.
        ::shutdown(PQsocket(c), SHUT_RDWR);
        throw;
    }
    if (!r || (PQresultStatus(r.get()) != PGRES_COMMAND_OK && PQresultStatus(r.get()) != PGRES_TUPLES_OK)) {
        auto code = r ? PQresultErrorField(r.get(), PG_DIAG_SQLSTATE) : nullptr;
        std::string state=code?code:"";
        if(current_pool && (state=="42P01" || state=="42703" || state=="42804" || state=="23502" || state=="23503" || state=="23514"))
            current_pool->schema_failure_flag()=true;
        throw DbError(state);
    }
    return r;
}
}
Result query(PGconn* c, const char* sql, const std::vector<Param>& params) {
    return query_with_traffic(c, sql, params, TrafficKind::command);
}
std::optional<std::string> field(const Result& r, int row, int col) {
    if (row < 0 || row >= PQntuples(r.get()) || col < 0 || col >= PQnfields(r.get()) || PQgetisnull(r.get(), row, col))
        return std::nullopt;
    return std::string(PQgetvalue(r.get(), row, col), static_cast<std::size_t>(PQgetlength(r.get(), row, col)));
}
std::optional<std::string> typed_field(const Result& result,int row,int column,std::initializer_list<Oid> permitted) {
    auto data=field(result,row,column);
    if(data) {
        const auto actual=PQftype(result.get(),column);
        for(auto oid:permitted) if(oid==actual) return data;
        if(current_pool) current_pool->schema_failure_flag()=true;
        throw DbError("42804");
    }
    return data;
}
Transaction::Transaction(PGconn* c, bool repeatable) : Transaction(c, repeatable ? TransactionMode::repeatable_read : TransactionMode::read_write) {}
Transaction::Transaction(PGconn* c, TransactionMode mode) : connection_(c) {
    query_with_traffic(c, mode == TransactionMode::read_only ? "BEGIN READ ONLY" : mode == TransactionMode::repeatable_read ? "BEGIN ISOLATION LEVEL REPEATABLE READ" : "BEGIN", {}, TrafficKind::transaction);
}
Transaction::~Transaction() {
    if (!active_) return;
    try { query_with_traffic(connection_, "ROLLBACK", {}, TrafficKind::transaction); }
    catch (...) { /* Lease discards a connection that is still in a transaction. */ }
}
void Transaction::commit() {
    query_with_traffic(connection_, "COMMIT", {}, TrafficKind::transaction);
    active_ = false;
}

namespace {
std::string trim(std::string s) {
    auto first = s.find_first_not_of(" \t\r\n");
    return first == s.npos ? "" : s.substr(first, s.find_last_not_of(" \t\r\n") - first + 1);
}
int nonnegative_integer(std::string_view text) {
    auto first = text.find_first_not_of(" \t\r\n");
    if (first == text.npos) throw std::invalid_argument("Invalid numeric connection setting");
    text = text.substr(first, text.find_last_not_of(" \t\r\n") - first + 1);
    if (text.starts_with('+')) {
        text.remove_prefix(1);
        if (text.starts_with('-')) throw std::invalid_argument("Invalid numeric connection setting");
    }
    int value{};
    auto [last, error] = std::from_chars(text.data(), text.data() + text.size(), value);
    if (error != std::errc{} || last != text.data() + text.size() || value < 0)
        throw std::invalid_argument("Invalid numeric connection setting");
    return value;
}
std::string lower(std::string s) {
    for (auto& ch : s) ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
    return s;
}
}
Pool::Pool(std::string raw, unsigned limit, ProgressMetrics* metrics) : metrics_(metrics), limit_(limit) {
    const std::map<std::string,std::string> keys{{"host","host"},{"server","host"},{"port","port"},
        {"database","dbname"},{"initial catalog","dbname"},{"username","user"},{"user name","user"},{"user id","user"},{"userid","user"},{"password","password"},{"pwd","password"},
        {"timeout","connect_timeout"},{"connection timeout","connect_timeout"},{"application name","application_name"},{"sslmode","sslmode"},{"ssl mode","sslmode"},{"search path","options"}};
    auto add_setting = [this](const std::string& key, std::string_view value) {
        settings_ += key + "='";
        for (char ch : value) {
            if (ch == '\'' || ch == '\\') settings_ += '\\';
            settings_ += ch;
        }
        settings_ += "' ";
    };
    std::string search_path_option;
    for (std::size_t pos=0; pos<raw.size();) {
        if (raw[pos]==';' || std::isspace(static_cast<unsigned char>(raw[pos]))) { ++pos; continue; }
        auto eq=raw.find('=',pos);
        if (eq==raw.npos) throw std::invalid_argument("Invalid connection string");
        auto key=lower(trim(raw.substr(pos,eq-pos)));
        pos=eq+1;
        while(pos<raw.size() && std::isspace(static_cast<unsigned char>(raw[pos]))) ++pos;
        std::string value;
        if (pos<raw.size() && (raw[pos]=='\'' || raw[pos]=='"')) {
            auto quote=raw[pos++];
            bool closed=false;
            while(pos<raw.size()) {
                auto ch=raw[pos++];
                if(ch!=quote) { value+=ch; continue; }
                if(pos<raw.size() && raw[pos]==quote) { ++pos;value+=quote;continue; }
                closed=true; break;
            }
            while(pos<raw.size() && std::isspace(static_cast<unsigned char>(raw[pos]))) ++pos;
            if(!closed || (pos<raw.size() && raw[pos]!=';')) throw std::invalid_argument("Invalid connection value");
        } else {
            auto end=raw.find(';',pos);
            value=trim(raw.substr(pos,end-pos));
            pos=end==raw.npos ? raw.size() : end;
        }
        if(key=="maximum pool size" || key=="maxpoolsize") {
            int n=nonnegative_integer(value);
            limit_=static_cast<unsigned>(n); continue;
        }
        if(key=="command timeout" || key=="commandtimeout") {
            command_seconds_=nonnegative_integer(value);
            continue;
        }
        if(key=="connection timeout" || key=="timeout") {
            connection_seconds_=nonnegative_integer(value);
            if(connection_seconds_>1024) throw std::invalid_argument("Invalid connection timeout");
            continue;
        }
        if(key=="pooling") {
            auto setting=lower(value);if(setting!="true" && setting!="false") throw std::invalid_argument("Invalid pooling setting");
            pooling_=setting=="true";continue;
        }
        auto it=keys.find(key);
        if(it==keys.end()) throw std::invalid_argument("Unsupported connection setting");
        if(key=="search path") {
            std::string escaped;
            for(char ch:value){if(std::isspace(static_cast<unsigned char>(ch)) || ch==92)escaped+=static_cast<char>(92);escaped+=ch;}
            search_path_option=" -c search_path="+escaped;
            continue;
        }
        if(it->second=="sslmode") {
            value=lower(value);
            if(value=="verifyfull") value="verify-full";
            if(value=="verifyca") value="verify-ca";
        }
        add_setting(it->second, value);
    }
    if (search_path_option.empty()) {
        if (const char* inherited = std::getenv("PGOPTIONS")) search_path_option = inherited;
    }
    add_setting("options", search_path_option + " -c client_connection_check_interval=250");
}
Pool::Lease::Lease(Pool& pool, Connection connection) : pool_(pool), connection_(std::move(connection)), previous_(current_pool) {current_pool=&pool;}
Pool::Lease::~Lease() {
    current_pool=previous_;
    std::lock_guard lock(pool_.mutex_);
    if (pool_.pooling_ && PQstatus(get()) == CONNECTION_OK && PQtransactionStatus(get()) == PQTRANS_IDLE)
        pool_.idle_.push_back(std::move(connection_));
    else --pool_.count_;
    pool_.available_.notify_one();
}
Pool::Lease Pool::acquire() {
    std::unique_lock lock(mutex_);
    const auto end = deadline(connection_seconds_);
    auto token = request_token();
    const bool available = available_.wait_until(lock, token, end, [&] {
        return !pooling_ || !idle_.empty() || count_<limit_;
    });
    check_wait(end, token);
    if (!available) throw DbError("");
    if (!idle_.empty()) {
        auto c=std::move(idle_.back()); idle_.pop_back(); return Lease(*this,std::move(c));
    }
    ++count_; lock.unlock();
    Connection c(PQconnectStart(settings_.c_str()),PQfinish);
    try {
        if (!c) throw DbError("");
        for (;;) {
            check_wait(end, token);
            auto status = PQconnectPoll(c.get());
            if (status == PGRES_POLLING_OK) break;
            if (status == PGRES_POLLING_FAILED) throw DbError("");
            wait_socket(c.get(), status == PGRES_POLLING_READING ? POLLIN : POLLOUT, end, token);
        }
    } catch (...) {
        lock.lock(); --count_; available_.notify_one(); throw;
    }
    return Lease(*this,std::move(c));
}
}




