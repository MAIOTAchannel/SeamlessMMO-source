#pragma once
#include "recovery_lease.hpp"
#include "recovery_lifecycle_http.hpp"

namespace seamless::gateway {
// A frozen operation is owned by one bootstrap entry. Replacing the entry's verified
// request discards its operation and futures. Only the main loop advances this state.
class LifecycleOperation {
public:
    LifecycleOperation(LifecycleRoute,boost::json::object,OutboxLeaseProof,std::optional<OutboxLeaseProof> destination = {});
    using Validate=std::function<std::future<bool>(const OutboxLeaseProof &)>;
    using Submit=std::function<std::future<LifecycleHttpReply>(LifecycleRoute,const boost::json::object &)>;
    std::optional<LifecycleHttpReply> advance(common::AuthTime,const std::function<bool()> &,const Validate &,const Submit &);
private:
    LifecycleRoute route_;
    boost::json::object request_;
    OutboxLeaseProof proof_;
    std::optional<OutboxLeaseProof> destination_;
    std::future<bool> validation_,destination_validation_;
    std::future<LifecycleHttpReply> progress_;
    std::optional<LifecycleHttpReply> completed_;
    common::AuthTime next_{minimum_utc};
    unsigned retry_{};
    bool finished_{};
};
}
