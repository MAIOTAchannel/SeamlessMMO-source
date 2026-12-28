#pragma once
#include <seamless/progress/routes.hpp>

namespace seamless::progress {
// Called by lifecycle recovery with a validated, frozen event and the caller's
// user dispatcher lease. Opens its own transaction, locks generation, event
// and user, then invokes authorize on that connection. On replay it rechecks
// authorize. For a new record it invokes authorize_commit before commit.
struct NormalEventAuthority {
    std::function<bool(PGconn*)> authorize,authorize_commit;
};
boost::json::object normal_execute_recovered_event(Services&,const boost::json::object&,const NormalEventAuthority&);
}
