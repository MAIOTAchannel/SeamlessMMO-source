#pragma once
#include "progress_snapshot.hpp"
#include "state.hpp"
#include <functional>
#include <span>
namespace seamless::netpacket::packets { struct ProgressTerminalPacket; }
namespace seamless::gateway {
class Ports;
// GatewayServer.cs:4427-4447. Prepare on the main thread and publish once after the Ack.
std::function<bool(Ports &, GatewaySession &)> prepare_gather_projection(
    Ports &, GatewaySession &, const PlayerSnapshot &, const netpacket::packets::ProgressTerminalPacket &);
enum class ProgressBatchKind { admission = 1, command = 2, invalidation = 3 };
bool project_remote_snapshot(Ports &, GatewaySession &, const PlayerSnapshot &,
                             std::span<const std::string> domains = {},
                             ProgressBatchKind kind = ProgressBatchKind::admission, std::string operation = {},
                             std::int64_t epoch = 0, std::int64_t sequence = 0,
                             std::function<bool(Ports &, GatewaySession &)> *prepared = nullptr);
} // namespace seamless::gateway
namespace seamless::gateway {
// GatewayServer.cs:5565-5594. Prepare validates and captures packets without publishing them.
// The admission host installs these three values before its second ownership renewal,
// then publishes the staged packets before marking the placement ready.
struct PreparedAdmissionProjection {
    std::int64_t batch_sequence{};
    std::int32_t current_health{}, maximum_health{};
    std::function<bool(Ports &, GatewaySession &)> send_packets;
};
bool prepare_admission_projection(Ports &, GatewaySession &, const PlayerSnapshot &, PreparedAdmissionProjection &);
}
