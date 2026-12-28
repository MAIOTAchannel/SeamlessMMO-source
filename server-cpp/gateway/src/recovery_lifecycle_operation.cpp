#include <seamless/gateway/recovery_lifecycle_operation.hpp>

namespace seamless::gateway {
using namespace std::chrono_literals;
LifecycleOperation::LifecycleOperation(LifecycleRoute route,boost::json::object request,OutboxLeaseProof proof,std::optional<OutboxLeaseProof> destination)
    :route_(route),request_(std::move(request)),proof_(std::move(proof)),destination_(std::move(destination)) {}

// GatewayLifecycleRecoveryBootstrapCoordinator.cs:798-903. After Progress has completed,
// retry only validation and keep its exact response until the same authority is current.
std::optional<LifecycleHttpReply> LifecycleOperation::advance(common::AuthTime now,const std::function<bool()> &current,
                                                               const Validate &validate,const Submit &submit) {
    if (finished_ || now < next_) return {};
    auto retry_validation=[&] {
        next_=now+std::chrono::milliseconds(std::min(2000u,100u << std::min(retry_,5u)));
        retry_=std::min(retry_+1,5u);
    };
    if (progress_.valid()) {
        if (progress_.wait_for(0s)!=std::future_status::ready) return {};
        try { completed_=progress_.get(); }
        catch (const std::exception &) {completed_=LifecycleHttpReply{};}
    }
    if (!validation_.valid()) {
        if (!current()) {retry_validation();return {};}
        try {validation_=validate(proof_);}
        catch (const std::exception &) {retry_validation();return {};}
    }
    if (destination_ && !destination_validation_.valid()) {
        try {destination_validation_=validate(*destination_);}
        catch (const std::exception &) {validation_={};retry_validation();return {};}
    }
    if (!validation_.valid() || validation_.wait_for(0s)!=std::future_status::ready ||
        (destination_ && (!destination_validation_.valid() || destination_validation_.wait_for(0s)!=std::future_status::ready))) return {};
    bool valid=false;
    try {valid=validation_.get();} catch(const std::exception &) {}
    if (destination_) {
        try {valid=destination_validation_.get() && valid;} catch (const std::exception &) {valid=false;}
    }
    if (!valid || !current()) {retry_validation();return {};}
    retry_=0;
    next_=minimum_utc;
    if (completed_) {
        // CompleteProgress rechecks routing authority after the successful validation.
        if (!current()) {retry_validation();return {};}
        finished_=true;
        return std::move(completed_);
    }
    try {progress_=submit(route_,request_);}
    catch (const std::exception &) {retry_validation();}
    return {};
}
}
