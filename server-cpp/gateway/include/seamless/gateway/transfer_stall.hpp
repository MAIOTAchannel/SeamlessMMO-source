#pragma once
#include "state.hpp"
#include <format>

namespace seamless::gateway {
// GatewayTransferOrchestrationHostBinding.cs:238-260.
struct TransferStallDiagnostic {
    std::string observed_phase;
    common::AuthTime since{minimum_utc};
    bool emitted{};
    std::optional<std::string> observe(int source, int destination, std::string_view phase, bool ready,
                                       std::string_view reason, common::AuthTime now) {
        if (observed_phase != phase || since == minimum_utc || now < since) {
            observed_phase = phase;
            since = now;
            emitted = false;
            return {};
        }
        if (emitted || now - since < std::chrono::seconds(10))
            return {};
        emitted = true;
        auto suffix = phase == "RecoveryRequired" ? std::format(", reason={}", reason) : std::string{};
        return std::format("[WARN] Remote transfer stalled: sourceZone={}, destinationZone={}, phase={}, "
                           "destinationReady={}{}.",
                           source, destination, phase, ready ? "True" : "False", suffix);
    }
};
} // namespace seamless::gateway
