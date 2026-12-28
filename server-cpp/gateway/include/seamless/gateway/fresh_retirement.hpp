#pragma once

namespace seamless::gateway {
enum class FreshDrainPhase { awaiting_ready, closing, awaiting_receipt, retired, registering, registered, recovery };

// A verified source receipt can be retransmitted while the successor registers.
// Only the first receipt advances the source. A replay may rearm its confirmation.
inline bool accept_fresh_retirement_receipt(FreshDrainPhase &phase, bool applied, bool &confirm_pending) {
    using enum FreshDrainPhase;
    switch (phase) {
    case awaiting_receipt:
        phase = retired;
        break;
    case retired:
    case registering:
    case registered:
        break;
    default:
        return false;
    }
    confirm_pending = !applied;
    return true;
}
}
