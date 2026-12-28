#pragma once
#include "recovery.hpp"
#include <seamless/gameshared/zone_progress_event.hpp>
#include <functional>

namespace seamless::gateway {
struct CompletedZoneEvent;
class ValidatedEventCompletion;
using TransferVisitConsumer = std::function<bool(const ValidatedEventCompletion &)>;

// GatewayZoneEventRuntime.cs:83-125; GatewayTransferOrchestrationHostBinding.cs:483-493.
// Copies lose authority together as soon as the synchronous consumer returns or disposes the lease.
class ValidatedEventCompletion {
    using Current = std::function<bool()>;
    std::weak_ptr<Current> lease_;
    ValidatedEventCompletion(const std::shared_ptr<Current> &lease,ActiveAdmissionSnapshot value,
                             gameshared::ZoneProgressEvent event,std::string hash)
        : lease_(lease), destination(std::move(value)), envelope(std::move(event)), saved_bytes_sha256(std::move(hash)) {}
    friend bool try_validate_completed_transfer_event(Ports &,const CompletedZoneEvent &,const TransferVisitConsumer &);
 public:
    const ActiveAdmissionSnapshot destination;
    const gameshared::ZoneProgressEvent envelope;
    const std::string saved_bytes_sha256;
    bool current() const {
        auto state=lease_.lock();
        return state && *state && (*state)();
    }
    void dispose() const {
        if(auto state=lease_.lock()) *state={};
    }
};
bool try_validate_completed_transfer_event(Ports &,const CompletedZoneEvent &,const TransferVisitConsumer &);
}
