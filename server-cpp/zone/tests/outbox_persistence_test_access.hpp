#pragma once
#include <seamless/zone/outbox_gather_permit.hpp>
#include <seamless/zone/outbox_recovery_transport.hpp>

namespace seamless::zone {
// Mirrors reflection used by the linked EditMode fixtures for worker-boundary fault injection.
struct PlacementPersistenceTestAccess {
    // Observe the preceding job on its FIFO without consuming a production control permit.
    static bool observe_durable_phase(PlacementOutboxRuntime &runtime, const std::string &id,
                                      std::function<void(gameshared::ZoneLifecycleAuthorityPhase)> observed) {
        const auto placement = runtime.placements_.at(id);
        return runtime.worker_.submit({runtime.worker_owner_, id}, placement->generation,
            [placement, observed = std::move(observed)] {
                observed(placement->storage.sidecar->checkpoint().current.value().phase);
            });
    }
    static void recovery_revision(PlacementRecoveryTransportCoordinator &r, std::int64_t value) {
        r.entries_.at(0)->revision = value;
    }
    static auto recovery_capability(const PlacementRecoveryTransportCoordinator &r) { return r.capability_; }
    static auto recovery_handle(const PlacementRecoveryTransportCoordinator &r) {
        return r.entries_.at(0)->handle;
    }
    static void admission_probe(PlacementOutboxRuntime &r, std::function<bool()> probe) {
        r.admission_probe_ = std::move(probe);
    }
    static void invalidate_permit(PlacementOutboxRuntime &runtime, PlacementGatherPermitRegistry &gather,
                                  const std::string &placement) {
        runtime.worker_.invalidate(gather.active_.at(placement)->ticket->slot_);
    }
    static auto charged_jobs(const PlacementOutboxRuntime &runtime) { return runtime.held_data_jobs_; }
    static auto charged_bytes(const PlacementOutboxRuntime &runtime) { return runtime.held_data_bytes_; }
    static auto maintenance(PlacementOutboxRuntime &r, const std::string &id) {
        return r.placements_.at(id)->maintenance;
    }
    static std::size_t maintenance_count(const PlacementOutboxRuntime &r) {
        std::size_t count = 0;
        for (auto &[id, p] : r.placements_)
            count += bool(p->maintenance);
        for (auto &[generation, p] : r.retired_)
            count += bool(p->maintenance);
        return count;
    }
    static auto control_jobs(const PlacementOutboxRuntime &r) { return r.held_control_jobs_; }
    static auto &worker(PlacementOutboxRuntime &runtime) { return runtime.worker_; }
};
} // namespace seamless::zone
