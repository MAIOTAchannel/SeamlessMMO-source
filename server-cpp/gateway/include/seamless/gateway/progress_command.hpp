#pragma once
#include "progress_snapshot.hpp"
#include "state.hpp"
#include <seamless/gameshared/canonical.hpp>
#include <span>
namespace seamless::gateway {
struct NormalCommandReply {
    std::string outcome{"Unavailable"}, message;
    bool recorded{};
    std::int64_t command_epoch{}, next_sequence{}, progress_revision{};
    std::shared_ptr<const PlayerSnapshot> player;
    std::vector<std::string> domains;
    bool coordinator_invalid{};
};
bool valid_progress_command(const gameshared::NormalProgressCommand &);
std::string frozen_command_json(const gameshared::NormalProgressCommand &);
std::string normal_command_body(const RemoteProgressConsumer &, std::string_view command_json);
NormalCommandReply decode_normal_command(std::string_view body, const gameshared::NormalProgressCommand &,
                                         const RemoteProgressConsumer &, int version,
                                         std::string_view fingerprint, bool check_coordinator_snapshot = true, bool *valid_response = nullptr);
class Ports;
bool try_queue_remote_command(Ports &, PeerKey, std::int32_t protocol_version, std::int64_t epoch,
                              std::int64_t sequence, std::int64_t expected_revision,
                              gameshared::NormalProgressCommand);
// GatewayAdventureRemoteOperations.cs:132-150: call RemoteProgressCommandBridge.TryBegin
// directly for an adventure command with verified metadata, retaining its actual acceptance result.
bool try_begin_verified_adventure_command(Ports &, GatewaySession &, gameshared::NormalProgressCommand);
} // namespace seamless::gateway
