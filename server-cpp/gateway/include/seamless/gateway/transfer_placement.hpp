#pragma once
#include "placement_progress.hpp"
#include "transfer_wire.hpp"
#include <seamless/gameshared/canonical.hpp>

namespace seamless::gateway {
enum class TransferPlacementPhase {
    prepare_in_flight,
    prepare_retry,
    prepared,
    drain_begun,
    drain_ready,
    switch_in_flight,
    switch_retry,
    switched,
    activated,
    ready_to_retire,
    cancel_in_flight,
    cancel_retry,
    recovery_required,
    aborted
};

struct TransferPlacementEntry {
    using Phase = TransferPlacementPhase;
    gameshared::ZoneTransferIdentity identity;
    RemoteProgressConsumer consumer;
    std::string payload_hash, switch_hash, activation_receipt;
    Phase phase{Phase::prepare_in_flight};
    bool bound{}, ready{}, acknowledged{}, visit_durable{}, destination_activated{};
    std::int64_t sequence{-1};
    std::optional<PlacementRequest> switch_request;

    bool bind(const gameshared::ZoneTransferHandoff &);
    bool accept_ready(const gameshared::ZoneTransferAdmissionTuple &);
    bool accept_ack(std::string_view handoff, std::string_view hash);
    std::optional<netpacket::packets::Seamless::ZoneTransfer::ZoneTransferDrainBegin2Packet>
    drain_begin(const std::string &retirement, const std::string &payload, const std::string &mac,
                std::string_view key);
    bool drain_ready(const netpacket::packets::Seamless::ZoneTransfer::ZoneTransferDrainReady2Packet &,
                     std::string_view key);
    bool begin_switch(const RemoteProgressConsumer &);
    std::optional<netpacket::packets::Seamless::ZoneTransfer::ZoneTransferCommit2Packet>
    commit(std::string_view key) const;
    bool activate(const netpacket::packets::Seamless::ZoneTransfer::ZoneTransferActivated2Packet &,
                  std::string_view key);
    bool visit(const class ValidatedEventCompletion &);
};
} // namespace seamless::gateway
