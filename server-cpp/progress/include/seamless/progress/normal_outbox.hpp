#pragma once
#include <seamless/progress/database.hpp>
#include <cstdint>

namespace seamless::progress {
// The caller owns the mutation transaction and holds the generation and user
// locks. Check capacity before changing assets, then enqueue in that same
// transaction. Neither operation commits or takes the user's advisory lock.
bool normal_has_outbox_capacity(PGconn* connection, const std::string& user);
void normal_enqueue_invalidation(PGconn* connection, const std::string& user,
                                 std::int64_t revision, const std::string& kind,
                                 const std::optional<std::string>& event_id);
}
