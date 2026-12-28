#pragma once
#include <seamless/zone/event_channel.hpp>
#include <seamless/zone/transfer_control.hpp>
#include <seamless/zone/outbox_coordinators.hpp>
#include <seamless/zone/outbox_event_sender.hpp>
#include <seamless/lnl/net_manager.hpp>
#include <seamless/zone/types.hpp>
#include <seamless/gameshared/starter_town.hpp>
#include <seamless/common/dotnet_dictionary.hpp>
#include <seamless/netpacket/net_data.hpp>
#include <unordered_set>

namespace seamless::netpacket { class NetPacketProcessor; }
namespace seamless::zone {
class GuardianOutbox;
class OutboxRuntimeHost;
namespace wire = netpacket::packets;
namespace transfer_wire = wire::Seamless::ZoneTransfer;
using ZoneControlRequest = std::variant<wire::GuardianKillAckPacket,
    transfer_wire::ZoneTransferDrainBegin2Packet, transfer_wire::ZoneTransferDrainAbort2Packet,
    transfer_wire::ZoneTransferRetirementAppliedReceipt2Packet,
    wire::ZoneGatherPermitRequest2Packet, wire::ZoneGatherPermitRelease2Packet,
    wire::ZoneGatherPermitRecoveryClaim2, wire::ZoneNormalCloseBegin2Packet,
    wire::ZoneSourceRetire2Packet, wire::ZoneSourceRetireConfirm2Packet,
    wire::ZoneNormalRetirementAppliedReceipt2Packet, wire::NetworkPackets::StarterTown::StarterTownServiceValidateRequestPacket,
    wire::NpcTransferPacket, wire::NetworkPackets::Entity::PlayerInterestSettingsPacket, wire::PlayerCombatStatsUpdatePacket,
    wire::ExecuteSkillPacket, wire::AdventureZoneInteractionRequestPacket,
    wire::EntityGhostUpdatePacket, wire::EntityGhostRemovePacket>;
struct SpawnRequest {
    lnl::NetPeer peer;
    wire::ClientJoinPacket packet;
    Vec3 position;
    std::int32_t generation;
    OutboxConnection connection;
};
struct LeaveRequest {
    std::string session_id;
    bool is_zone_transfer{};
    std::optional<EntityId> entity;
};
struct AdventureNode {
    std::int32_t kind{}, zone_id{};
    Vec3 world_position;
    float radius{};
};
// GatewayConnector.ValidateAdventureZoneInteraction, including the optional transfer record.
std::string_view validate_adventure_interaction(const wire::AdventureZoneInteractionRequestPacket&,
    bool owns_active_session, std::string_view user, std::optional<int> transfer_sequence, int zone_id,
    std::string_view zone_instance, const std::optional<AdventureNode>&, std::optional<Vec3> player, Vec3 origin);

struct GatewayHooks {
    // Empty when bounded events are disabled. Activate includes publish-prepared.
    std::shared_ptr<ZoneEventChannel> event_channel;
    std::function<void(SpawnRequest)> spawn;
    std::function<void(std::string, bool)> leave;
    std::function<void(LeaveRequest)> destroy_player;
    std::function<void(const std::string&)> before_normal_leave;
    TerminalHandler terminal;
    // ServerMovementSystem.cs:274-277 registers on the same ordinary-channel processor.
    std::function<void(netpacket::NetPacketProcessor&, lnl::NetPeer)> register_gameplay;
    AdmissionCoordinator* admission{};
    RecoveryCoordinator* recovery{};
    NormalCloseCoordinator* normal_close{};
    GatherPermitRegistry* gather{};
    SourceRetirementCoordinator* retirement{};
    TransferDrainCoordinator* drain{};
    std::function<void(transfer_wire::ZoneTransferDrainReady2Packet&, EntityId)> fill_source_motion;
    std::size_t maximum_active_placements{};
    GuardianOutbox* guardian_outbox{};
    std::string guardian_instance_key;
    std::function<std::optional<std::string>()> ghost_source_instance;
    // GatewayConnector.cs:1545-1549. Empty when the entity or live EntityHealth is absent.
    std::function<std::optional<Vec3>(EntityId)> live_local_position;
    std::function<std::optional<AdventureNode>(const std::string&)> adventure_node;
    std::function<std::string()> admin_client_scene;
    OutboxLifecycleRegistry* lifecycle{};
    std::function<std::optional<bool>(lnl::NetPeer)> live_connection;
    std::shared_ptr<TransferControl> transfers;
    std::function<void(lnl::NetPeer, wire::ClientJoin2Packet)> remote_join;
    std::function<void(lnl::NetPeer, wire::ClientJoin2Packet, Vec3)> spawn_remote;
    std::function<void(TransferControl::TransferSpawn)> spawn_transfer;
    // Remaining GatewayConnector.cs:941-979 subscriptions. Receiver validates the
    // placement, durable authority or gameplay state appropriate to the packet.
    std::function<void(lnl::NetPeer, ZoneControlRequest)> control;
    std::function<std::string_view(EntityId, const wire::ExecuteSkillPacket&)> execute_skill;
};
template<class K, class V>
using ZoneDictionary = common::DotnetDictionary<K, V, common::DotnetRuntime::unity_mono>;

struct GatewayEntities {
    ZoneDictionary<std::string, std::int32_t> sessions;
    ZoneDictionary<std::int32_t, std::string> npcs, ghosts;
    common::DotnetHashSet<std::string, common::DotnetRuntime::unity_mono> prewarmed;
    void active_players(std::vector<EntityId>& output) const;
    void attackable_players(std::vector<EntityId>& output) const;
    void npc_ids(std::vector<EntityId>& output) const;
};
class GatewaySession {
public:
    GatewaySession(lnl::NetManager& manager, std::string connection_key,
                   wire::ZoneRegister4Packet registration, Vec3 respawn, GatewayHooks hooks);
    GatewaySession(const GatewaySession&) = delete;
    GatewaySession& operator=(const GatewaySession&) = delete;
    friend void handle_control(GatewaySession&, const lnl::Event&);
    void update(float unscaled_time);
    // Called by FixedUpdate at the remote admission pump; time is DateTime.UtcNow.Ticks.
    // GatewayConnector.cs:546-558. The host owns asynchronous shutdown completion.
    void begin_outbox_shutdown();
    // GatewayConnector.OnDestroy. Call while the attached host and coordinators are alive.
    void on_destroy();
    ~GatewaySession();
    bool pump_outbox_shutdown() const;
    void pump_admission(std::int64_t utc_ticks);
    struct MetricsSnapshot {
        std::uint64_t packets{}, bytes{};
        std::size_t local_leaves{}, receipt_retries{};
    };
    MetricsSnapshot metrics_snapshot() const;
    void retry_guardian_kills(std::int64_t utc_milliseconds);
    void cleanup_ack(lnl::NetPeer, const wire::ZoneInitialAdmissionCleanupAck2Packet&);
    bool current_outbox_peer(lnl::NetPeer) const;
    bool can_queue_cleanup(lnl::NetPeer) const;
    static bool cleanup_queue_available(bool connected, std::int64_t queue_count) {
        return connected && queue_count >= 0 && queue_count < 64;
    }
    void on_peer_event(const lnl::Event& event);
    void hello(lnl::NetPeer peer, const wire::GatewayHelloPacket& packet);
    void ack(lnl::NetPeer peer, const wire::ZoneRegisterAckPacket& packet);
    void join(lnl::NetPeer peer, const wire::ClientJoinPacket& packet);
    void join(lnl::NetPeer peer, const wire::ClientJoin2Packet& packet);
    void leave(lnl::NetPeer peer, const wire::ClientLeavePacket& packet);
    void handoff(lnl::NetPeer, const TransferControl::Handoff&);
    void cancel(lnl::NetPeer, const TransferControl::Cancel&);
    void commit(lnl::NetPeer, const TransferControl::Committed&);
    void commit(lnl::NetPeer, const TransferControl::Switch&);
    bool complete_spawn(lnl::NetPeer, const TransferControl::Join&, bool success,
                        std::optional<EntityId> entity = {});
    void recovery(lnl::NetPeer, RecoveryInbound);
    void control(lnl::NetPeer, ZoneControlRequest);
    void retire_normal_close(const std::string& placement) { normal_close_.retire(placement); }
    bool registered(lnl::NetPeer peer) const;
    std::optional<int> previous_entity(int old_id) const;
    std::optional<std::string> exact_player_session(int entity) const;
    std::optional<std::string> player_user(const std::string& session) const;
    struct PlayerRoute { int entity; std::string session; lnl::NetPeer peer; int transfer_sequence; };
    std::vector<PlayerRoute> vitals_routes() const;
    bool current(const SpawnRequest& request) const;
    // GatewayConnector.cs:3575-3584. Call after the asynchronous entity allocation succeeds.
    void finish_legacy_spawn(const SpawnRequest& request);
    bool bind_spawn(const SpawnRequest&, EntityId);
    GatewayEntities& entities() { return entities_; }
    const GatewayEntities& entities() const { return entities_; }
    OutboxConnection trusted_connection(lnl::NetPeer) const;
    bool request_transfer(const std::string& session, const std::string& destination, bool prewarm,
                          Vec3 position, Vec3 velocity, std::optional<std::pair<int,int>> health);
    bool transfer_ready(const std::string& session, std::int32_t sequence, std::uint32_t movement_fence);
    bool cancel_prewarm(const std::string& session);
    bool send_targeted(const std::string& session, const std::vector<std::uint8_t>& payload);
    bool send_admin_scene(const std::string& session);
    bool send_snapshot(const std::string& session, const std::vector<std::uint8_t>& payload);
    // GatewayHello-authenticated peers in Unity HashSet enumeration order (includes pre-ack peers).
    std::vector<lnl::NetPeer> visibility_gateway_peers() const;
    bool send_visibility_payload(lnl::NetPeer, const std::vector<std::uint8_t>&, unsigned channel, lnl::DeliveryMethod);
    bool send_event(lnl::NetPeer peer, const wire::ZoneProgressEventRequest2Packet&);
    OutboxEventSender::Transport event_transport();
    void attach_runtime_host(OutboxRuntimeHost& host) { runtime_host_ = &host; }
    void attach_event_sender(OutboxEventSender& sender);
    void sync_registration(wire::ZoneRegister4Packet registration, bool coordinate_ready);
private:
    struct GatherPeer { GatherPermitRegistry::Claim claim; std::optional<lnl::NetPeer> peer; };
    struct GatherRetry { GatherPermitRegistry::Outbound packet; std::optional<lnl::NetPeer> peer; std::int64_t next{}; unsigned exponent{}; };
    std::unordered_map<std::string, GatherPeer> gather_claims_;
    std::unordered_map<std::string, GatherRetry> gather_retries_;
    std::deque<std::string> gather_order_;
    void retire_gather(const std::string&);
    bool schedule_gather(const GatherPermitRegistry::Outbound&, std::int64_t, bool immediate);
    std::optional<lnl::NetPeer> gather_owner(const GatherPermitRegistry::Outbound&) const;
    void flush_gather(std::int64_t);
    void pump_gather(std::int64_t);
    bool gather_control(lnl::NetPeer, const ZoneControlRequest&);
    struct RetireRetry {
        PlacementTuple tuple; std::string retirement_id, reason; std::int64_t final_sequence;
        std::optional<SourceRetirementCoordinator::Receipt> receipt;
        std::optional<lnl::NetPeer> peer; std::int64_t next{}; unsigned exponent{};
    };
    template<class T> struct AppliedRetry { T packet; std::optional<lnl::NetPeer> peer; std::int64_t next{}; unsigned exponent{}; };
    std::unordered_map<std::string, RetireRetry> retire_retries_;
    std::unordered_map<std::string, AppliedRetry<SourceRetirementCoordinator::Applied>> close_retries_;
    std::unordered_map<std::string, AppliedRetry<TransferDrainCoordinator::Outbound>> drain_retries_;
    std::deque<std::string> retire_order_, close_order_, drain_order_;
    struct FrozenLeave {
        std::optional<std::pair<lnl::NetPeer, std::int32_t>> owner;
        OutboxConnection connection;
        std::optional<std::int32_t> entity;
    };
    std::unordered_map<std::string, FrozenLeave> frozen_leaves_;
    void send_source_receipt(lnl::NetPeer, const SourceRetirementCoordinator::Receipt&);
    bool retirement_control(lnl::NetPeer, const ZoneControlRequest&);
    void execute_retirement(std::int64_t);
    void pump_retirement(std::int64_t);
    void rebind_retirement(lnl::NetPeer);
    bool schedule_drain(TransferDrainCoordinator::Outbound, std::optional<lnl::NetPeer>);
    bool schedule_close(const SourceRetirementCoordinator::Applied&, lnl::NetPeer);
    bool bind_retire(RetireRetry, std::optional<lnl::NetPeer>, std::int64_t);
    void remove_player(const wire::ClientLeavePacket&, std::optional<std::int32_t> frozen_entity = {});
    bool connected(lnl::NetPeer) const;
    void register_user(const std::string& session, const std::string& user);
    bool at_starter_point(const std::string&, std::int32_t generation, const std::string& zone_name,
                          const gameshared::StarterTownPoint*) const;
    bool send_admission(lnl::NetPeer, const TransferControl::Outbound&);
    void send_remote_binding(lnl::NetPeer, const PlacementTuple&);
    void promote_event_peers();
    struct ProofRetry { std::int64_t last{}, next{}; int exponent{}; };
    std::unordered_map<std::string, ProofRetry> proof_retries_;
    struct Owner { lnl::NetPeer peer; std::int32_t generation; std::int32_t transfer_sequence{}; };
    lnl::NetManager& manager_;
    std::string key_;
    wire::ZoneRegister4Packet registration_;
    Vec3 respawn_;
    GatewayHooks hooks_;
    NormalCloseControl normal_close_;
    common::DotnetHashSet<lnl::NetPeer, common::DotnetRuntime::unity_mono> authenticated_, registered_, recovery_bound_;
    ZoneDictionary<std::string, Owner> sessions_;
    struct Incarnation { std::shared_ptr<int> lifetime; OutboxConnection connection, transport; };
    std::unordered_map<lnl::NetPeer, Incarnation> incarnations_;
    std::unordered_map<OutboxConnection, lnl::NetPeer> transport_peers_;
    OutboxRuntimeHost* runtime_host_{};
    bool outbox_shutdown_started_{};
    std::uint64_t egress_packets_{}, egress_bytes_{};
    OutboxEventSender* sender_{};
    std::unordered_map<std::string, std::uint32_t> snapshot_sequences_;
    netpacket::NetDataWriter snapshot_writer_;
    GatewayEntities entities_;
    std::unordered_map<std::string, std::string> session_users_, sessions_by_user_;
    ZoneDictionary<std::int32_t, std::string> entity_sessions_;
    std::unordered_map<int,int> previous_entities_;
    std::int32_t next_join_version(const std::string&) const;
    float unscaled_time_{};
    // Seconds the control packet being handled waited in the receive queue before this frame's poll.
    float event_wait_seconds_{};
    bool coordinate_ready_{true};
};
}
