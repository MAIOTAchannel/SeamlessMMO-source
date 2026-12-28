#pragma once
#include <seamless/progress/routes.hpp>

namespace seamless::progress {
// Lifecycle recovery owns the transaction and verifies the current generation,
// user and permit under its locks. This read neither takes a result-row lock
// nor commits the transaction. A malformed retained result throws DbError.
boost::json::object normal_read_lifecycle_gather(PGconn* connection, Services& services,
    const std::string& user, const std::string& permit, std::int64_t epoch,
    std::int64_t sequence, const std::string& hash);
}
