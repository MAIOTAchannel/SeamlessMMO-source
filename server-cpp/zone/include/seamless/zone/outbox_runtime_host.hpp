#pragma once
#include <seamless/zone/durable_admission.hpp>
#include <seamless/zone/outbox_coordinators.hpp>

namespace seamless::zone {
// ZoneOutboxRuntimeHost.cs:10-147. All components outlive the host; only the owner thread drains completions.
class OutboxRuntimeHost {
  public:
    struct Coordinators {
        DurableAdmissionCoordinator *admission{};
        GatherPermitRegistry *permits{};
        DurableNormalCloseCoordinator *close{};
        SourceRetirementCoordinator *retirement{};
        TransferDrainCoordinator *transfer{};
        LifecycleRecoveryTransportCoordinator *recovery{};
        OutboxEventSender *sender{};
    };
    OutboxRuntimeHost(PlacementOutboxRuntime &, OutboxLifecycleRegistry &, Coordinators);
    ~OutboxRuntimeHost();
    OutboxRuntimeHost(const OutboxRuntimeHost &) = delete;
    OutboxRuntimeHost &operator=(const OutboxRuntimeHost &) = delete;
    void drain_completions();
    void request_shutdown();
    bool shutdown_completed() const { return stopped_; }
    bool ordinary_admission_open() const;
    // ZoneOutboxRuntimeHost.cs:48. Return a defensive snapshot for a single active session.
    std::optional<PlacementTuple> active_lifecycle_by_session(std::string_view session) const;
    std::optional<PlacementTuple> retained_during_shutdown(std::string_view session) const;
    void notify_event_submitted(std::string_view placement);

  private:
    PlacementOutboxRuntime &runtime_;
    OutboxLifecycleRegistry &registry_;
    Coordinators coordinators_;
    std::map<std::string, PlacementTuple, std::less<>> retained_;
    bool stopping_{}, stopped_{};
};
} // namespace seamless::zone
