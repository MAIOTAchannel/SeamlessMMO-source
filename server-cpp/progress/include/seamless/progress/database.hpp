#pragma once
#include <libpq-fe.h>
#include <atomic>
#include <boost/json.hpp>
#include <functional>
#include <initializer_list>
#include <span>
#include <condition_variable>
#include <memory>
#include <mutex>
#include <optional>
#include <stdexcept>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace seamless::progress {
struct ProgressMetrics;
struct DbError : std::runtime_error {
    std::string state;
    explicit DbError(std::string sqlstate);
    bool retryable() const;
};
struct Param {
    Oid type;
    std::optional<std::string> value;
};
using Result = std::unique_ptr<PGresult, decltype(&PQclear)>;
Result query(PGconn* connection, const char* sql, const std::vector<Param>& params = {});
std::optional<std::string> field(const Result& result, int row, int column);
std::optional<std::string> typed_field(const Result&,int row,int column,std::initializer_list<Oid> permitted);
Param bytea(std::span<const unsigned char> data);
std::optional<std::string> binary_field(const Result&,int row,int col);
boost::json::value stored_result(std::string_view json,std::atomic_bool& schema_failure,
                                 const std::function<bool(const boost::json::value&)>& valid);
bool enter_runtime_gate(PGconn*);
bool runtime_allowed(PGconn*,bool proof);
enum class TransactionMode { read_write, repeatable_read, read_only };
class Transaction {
    PGconn* connection_;
    bool active_{true};
public:
    explicit Transaction(PGconn* connection, bool repeatable_read = false);
    explicit Transaction(PGconn* connection, TransactionMode mode);
    Transaction(const Transaction&) = delete;
    ~Transaction();
    void commit();
};
class Pool {
    friend bool runtime_allowed(PGconn*, bool);
    using Connection = std::unique_ptr<PGconn, decltype(&PQfinish)>;
    std::string settings_;
    ProgressMetrics* metrics_;
    std::atomic_bool catalog_failure_{false};
    std::atomic_bool schema_failure_{false};
    std::optional<std::pair<std::string, std::string>> canonical_schema_;
    std::mutex mutex_;
    std::condition_variable_any available_;
    int connection_seconds_{15};
    int command_seconds_{30};
    std::vector<Connection> idle_;
    unsigned count_{}, limit_;
    bool pooling_{true};
public:
    class Lease {
        Pool& pool_;
        Connection connection_;
        friend class Pool;
        Pool* previous_;
        Lease(Pool& pool, Connection connection);
    public:
        PGconn* get() const { return connection_.get(); }
        ~Lease();
    };
    explicit Pool(std::string npgsql, unsigned limit = 100, ProgressMetrics* metrics = nullptr);
    bool has_catalog_failure() const { return catalog_failure_.load(); }
    void mark_catalog_invalid() { catalog_failure_.store(true); }
    bool schema_failure() const { return schema_failure_.load(); }
    std::atomic_bool& schema_failure_flag() { return schema_failure_; }
    int command_timeout_seconds() const { return command_seconds_; }
    ProgressMetrics* metrics() const { return metrics_; }
    // Set at Canonical startup before serving any requests.
    void set_canonical_schema(std::string version, std::string fingerprint);
    Lease acquire();
    void ensure_current_generation(PGconn* connection, std::string_view expected, bool for_share = true);
};
}



