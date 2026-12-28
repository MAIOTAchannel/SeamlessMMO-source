#pragma once
#include <deque>
#include <span>
#include <unordered_map>
#include <seamless/zone/admission.hpp>
#include <seamless/zone/outbox_lifecycle_registry.hpp>
#include <variant>
#include <seamless/zone/types.hpp>
#include <seamless/common/dotnet_dictionary.hpp>
#include <seamless/lnl/net_manager.hpp>
namespace seamless::zone {
// ZoneTransferOrchestrationCanonical.TryReadIdentity uses the two complete placement tuples.
template<class Packet>
gameshared::ZoneTransferIdentity transfer_identity(const Packet& p) {
    return {p.handoff_id, p.transfer_id,
        {p.source_protocol_version, p.source_session_id, p.source_user_id,
         p.source_auth_session_id, p.source_session_epoch, p.source_consumer_epoch,
         p.source_consumer_claim_id, p.source_gateway_instance_id, p.source_routing_owner_fencing_token,
         p.source_placement_id, p.source_zone_id, p.source_zone_name,
         p.source_zone_generation, p.source_admission_attempt_id, p.source_admission_purpose,
         p.source_transfer_id},
        {p.destination_protocol_version, p.destination_session_id, p.destination_user_id,
         p.destination_auth_session_id, p.destination_session_epoch, p.destination_consumer_epoch,
         p.destination_consumer_claim_id, p.destination_gateway_instance_id, p.destination_routing_owner_fencing_token,
         p.destination_placement_id, p.destination_zone_id, p.destination_zone_name,
         p.destination_zone_generation, p.destination_admission_attempt_id, p.destination_admission_purpose,
         p.destination_transfer_id}};
}
// GatewayConnector.cs:1942-1994. A placement remains queued until source retirement accepts it.
class NormalCloseControl {
public:
    using Peer = lnl::NetPeer;
    using Begin = netpacket::packets::ZoneNormalCloseBegin2Packet;
    using Ready = netpacket::packets::ZoneNormalCloseReady2Packet;
    explicit NormalCloseControl(std::size_t maximum) : maximum_(std::max<std::size_t>(1, maximum)) {}
    std::optional<bool> bind(const Begin&, Peer);
    void schedule(const Ready&, std::optional<Peer>, std::int64_t utc_ticks, bool reset_retry);
    void disconnected(Peer);
    void retire(const std::string& placement);
    void pump(std::int64_t utc_ticks, const std::function<bool(Peer, const std::string&)>& owns,
              const std::function<bool(Peer, const Ready&)>& send);
private:
    struct Entry {
        Begin begin;
        std::optional<Peer> peer;
        std::optional<Ready> ready;
        std::int64_t next{};
        unsigned exponent{};
    };
    std::size_t maximum_;
    std::deque<std::string> order_;
    std::unordered_map<std::string, Entry> entries_;
};
class TransferControl {
public:
    using Peer = lnl::NetPeer;
    using Join = netpacket::packets::ClientJoin2Packet;
    using Handoff = netpacket::packets::ZoneTransferSkillHandoff2Packet;
    using Cancel = netpacket::packets::ZoneInitialAdmissionCancel2Packet;
    TransferControl(AdmissionCoordinator& coordinator, std::size_t maximum,
                    std::string key, gameshared::TransferSkillCatalogSnapshot catalog,
                    std::function<std::int64_t()> monotonic_ms = {});
    // Caller verifies current authenticated transport and registrar lineage.
    bool join(Peer, const Join&);
    void cancel(Peer, const Cancel&, bool current_session_owner = false);
    using Result = AdmissionCoordinator::Result;
    using Receipt = AdmissionCoordinator::Receipt;
    using Committed = AdmissionCoordinator::Committed;
    using Switch = netpacket::packets::Seamless::ZoneTransfer::ZoneTransferCommit2Packet;
    using Activated = netpacket::packets::Seamless::ZoneTransfer::ZoneTransferActivated2Packet;
    using Outbound = std::variant<Result, Receipt, netpacket::packets::ZoneTransferSkillHandoffAck2Packet, Activated>;
    using Deadlines = std::unordered_map<std::string, std::int64_t>;
    using SessionDeadlines = std::unordered_map<std::string, Deadlines>;
    static std::optional<Deadlines> build_deadlines(std::span<const gameshared::ZoneTransferSkillCooldown>,
                                                     std::int64_t imported_ms);
    static bool cooldown_elapsed(SessionDeadlines&, const std::string& session,
                                 const std::string& skill, std::int64_t now_ms);
    bool cooldown_elapsed(const std::string& session, const std::string& skill) {
        return cooldown_elapsed(deadlines_, session, skill, monotonic_ms_());
    }
    void clear_cooldowns(const std::string& session) { deadlines_.erase(session); }
    struct TransferSpawn {
        Peer peer;
        Join join;
        Switch packet;
        Vec3 position, velocity;
        float received_unscaled;
        std::int64_t imported_ms;
        std::vector<gameshared::ZoneTransferSkillCooldown> cooldowns;
        void catch_up(float now_unscaled, const std::function<void(float,float,bool,float)>& move) const;
    };
    using Send = std::function<bool(Peer, const Outbound&)>;
    bool handoff(Peer, const Handoff&, std::string_view zone, std::int64_t generation, const Send&,
                 const std::function<bool(const std::string&)>& session_active = {});
    using TransferCompletion = std::function<void(Peer, const Join&, bool)>;
    using Current = std::function<bool(Peer)>;
    void disconnected(Peer);
    void authenticated(Peer, OutboxConnection);
    void abort_pending_for_shutdown();
    void revoke_for_destroy();
    bool leave(Peer, const std::string& session);
    void commit(Peer, const Committed&, const Send&);
    void commit_transfer(Peer, const Switch&, float unscaled_time, const Send&, const TransferCompletion& completed = {});
    // Transfers whose player is live but whose activation could not be issued yet (busy journal).
    // Beyond GatewayConnector.cs, which waits for the Gateway to replay the commit: the caller replays
    // the stored commit every frame, so the Gateway switches the client's input route without that wait.
    std::vector<std::pair<Peer, Switch>> unfinished_activations() const;
    void pump(std::int64_t utc_ticks, const Current&, const Send&,
              const std::function<void(Peer, const Join&)>& spawn,
              const std::function<void(TransferSpawn)>& spawn_transfer = {});
    using FlushPayload = std::function<bool(Peer, const std::string&, const std::vector<std::uint8_t>&)>;
    bool complete_spawn(Peer, const Join&, bool success, const Send&, const FlushPayload& flush = {},
                        const TransferCompletion& completed = {});
    // nullopt when this session has no initial owner-spawn buffer.
    std::optional<bool> buffer_payload(const std::string&, const std::vector<std::uint8_t>&);
    bool abort_import(std::string_view handoff_id, std::string_view hash, const gameshared::ZoneTransferAdmissionTuple&);
    bool release_retired_destination(const gameshared::ZoneTransferAdmissionTuple&);
private:
    struct Pending { std::optional<Peer> peer; Join packet; std::optional<Handoff> handoff; std::optional<Result> ready{};
        bool queued{}, committed{}, spawning{}, prepared{}, gameplay_active{}; int exponent{}; std::int64_t next{};
        std::optional<Switch> transfer_commit{};
        std::optional<Activated> activated{};
        float received_unscaled{};
        std::int64_t imported_ms{};
        std::vector<gameshared::ZoneTransferSkillCooldown> cooldowns{};
        std::vector<std::vector<std::uint8_t>> buffered{};
    };
    struct Early { std::optional<Peer> peer; gameshared::ZoneTransferAdmissionTuple tuple; Handoff packet; };
    AdmissionCoordinator& coordinator_;
    std::size_t maximum_;
    std::string key_;
    gameshared::TransferSkillCatalogSnapshot catalog_;
    gameshared::ZoneTransferSkillHandoffImportLedger ledger_;
    std::function<std::int64_t()> monotonic_ms_;
    SessionDeadlines deadlines_;
    common::DotnetDictionary<std::string, Pending, common::DotnetRuntime::unity_mono> pending_;
    common::DotnetDictionary<std::string, Early, common::DotnetRuntime::unity_mono> early_;
    std::vector<std::string> ready_order_, prepared_order_;
    void remove_ready(const std::string& id);
    struct Negative { std::optional<Peer> peer; Result packet; std::int64_t next{}; int exponent{}; };
    common::DotnetDictionary<std::string, Negative, common::DotnetRuntime::unity_mono> negative_;
    common::DotnetHashSet<Peer, common::DotnetRuntime::unity_mono> peers_;
    std::unordered_map<Peer, OutboxConnection> connections_;
    OutboxConnection connection(Peer) const;
    bool finish_transfer(Peer, Pending&, const Send&, const TransferCompletion&);
    bool room() const;

    bool send_import_ack(Peer, const Handoff&, const gameshared::ZoneTransferAdmissionTuple&, const Send&);
};
}
