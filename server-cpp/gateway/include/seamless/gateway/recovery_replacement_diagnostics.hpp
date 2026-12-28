#pragma once
#include "state.hpp"

namespace seamless::gateway {
enum class NormalRetirementPhase { draining, ready, closing, receipt, confirm, applied, successor, successor_in_flight, recovery };

// GatewayServer.cs:4837-4854. The first observation starts the interval.
struct ReplacementStallDiagnostic {
    std::optional<NormalRetirementPhase> observed;
    common::AuthTime since{};
    bool emitted{};
    bool should_emit(NormalRetirementPhase phase,common::AuthTime now) {
        if(observed!=phase) {observed=phase;since=now;emitted=false;return false;}
        if(emitted || now-since<std::chrono::seconds(10)) return false;
        emitted=true;
        return true;
    }
};
}
