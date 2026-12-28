#pragma once
#include "ports.hpp"
#include "progress_projection.hpp"
#include <seamless/common/log.hpp>

namespace seamless::gateway {
// Operations on the frozen admission reservation, in GatewayServer.cs:5573-5608 order.
struct ReadyAdmissionActions {
    std::function<bool(const PreparedAdmissionProjection &)> upsert_presence;
    std::function<bool()> still_current, renew_ownership, mark_ready, reservation_current, send_accepted,
        activate_reserved;
    std::function<void()> remove_pending_and_publish_successor;
};
enum class ReadyAdmissionResult { rejected, activation_failed, joined };
ReadyAdmissionResult publish_ready_admission(Ports &, GatewaySession &, const ZoneConnection &,
    const PreparedAdmissionProjection &, const ReadyAdmissionActions &, const common::LogSink & = {});
}
