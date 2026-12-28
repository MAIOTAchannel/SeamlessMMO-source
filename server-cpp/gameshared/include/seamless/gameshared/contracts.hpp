#pragma once

#include <seamless/gameshared/canonical.hpp>
#include <vector>

namespace seamless::gameshared {
enum class AdminOperation : std::int32_t {
    list_zones,
    get_capabilities,
    get_catalog,
    get_snapshot,
    observe,
    transfer_player,
    spawn_npc,
    update_world_object,
    delete_world_object,
    update_enemy_tuning,
    save_world,
    load_world,
    build_world,
    build_status,
    list_worlds,
    get_world_metadata,
};

enum class AdminWorldPlacementKind : std::int32_t {
    object,
    npc,
    spawner,
};

enum class AdminBuildTarget : std::int32_t {
    windows,
    linux,
};

enum class CombatFaction : std::int32_t {
    neutral = 0,
    player = 1,
    enemy = 2,
};

// Shared value models. Protocol serialization stays with the corresponding codec.
struct ProgressInvalidationRequest {
    std::int32_t protocol_version{1};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::int64_t ack_through_revision{};
    std::string auth_session_id{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
};

struct ProgressInvalidation {
    std::string outbox_id{};
    std::int64_t progress_revision{};
    std::string event_kind{};
    std::string event_id{};
};

struct ProgressInvalidationResponse {
    std::string outcome{};
    std::vector<ProgressInvalidation> events{};
    bool remaining{};
};

struct NormalSessionRequest {
    std::int32_t protocol_version{1};
    std::string user_id{};
    std::string session_id{};
    std::string auth_session_id{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
};

struct RecoveryPlacementHint {
    std::string state{};
    std::string placement_id{};
    std::string zone_id{};
    std::string zone_name{};
    std::int64_t session_epoch{};
};

struct ProgressInventoryStack {
    std::string stack_id{};
    std::int32_t slot{};
    std::string item_id{};
    std::int32_t definition_version{};
    std::int64_t quantity{};
};

struct ProgressEquipmentStack {
    std::int32_t equipment_slot{};
    std::string stack_id{};
    std::string item_id{};
    std::int32_t definition_version{};
};

struct ProgressDiscoveredItem {
    std::string item_id{};
    std::int32_t definition_version{};
};

struct ProgressStatusSnapshot {
    std::int32_t level{};
    std::int64_t experience{};
    std::int32_t unspent_skill_points{};
    std::int32_t character_class{};
};

struct ProgressQuestSnapshot {
    std::string quest_id{};
    std::int32_t status{};
    std::vector<std::int64_t> objective_counts{};
};

struct ProgressEnemyKillCount {
    std::string enemy_id{};
    std::int64_t count{};
};

struct PlayerSnapshot {
    std::int32_t catalog_version{};
    std::string user_id{};
    std::int64_t progress_revision{};
    std::int64_t gold{};
    std::vector<ProgressInventoryStack> inventory{};
    std::vector<ProgressEquipmentStack> equipment{};
    std::vector<ProgressDiscoveredItem> discovered_items{};
    std::optional<ProgressStatusSnapshot> status{};
    std::int64_t claimed_experience{};
    std::vector<ProgressQuestSnapshot> quests{};
    std::vector<std::string> learned_skill_ids{};
    std::vector<std::string> skill_loadout{};
    std::vector<ProgressEnemyKillCount> enemy_kills{};
    std::string catalog_fingerprint{};
};

struct NormalSessionResponse {
    std::int32_t catalog_version{};
    std::string outcome{};
    std::int64_t session_epoch{};
    std::int64_t command_epoch{};
    std::int64_t next_sequence{};
    std::int64_t consumer_epoch{};
    std::string catalog_fingerprint{};
    std::optional<PlayerSnapshot> player{};
    std::optional<RecoveryPlacementHint> recovery_placement_hint{};
    std::string message{};
};

struct PlayerQueryRequest {
    std::int32_t protocol_version{1};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::string auth_session_id{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
    std::string query_kind{"Player"};
};

struct PlayerQueryResponse {
    std::int32_t catalog_version{};
    std::string catalog_fingerprint{};
    std::string outcome{};
    std::optional<PlayerSnapshot> player{};
    std::string message{};
};

struct NormalProgressCommandEnvelope {
    std::int32_t protocol_version{1};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::string auth_session_id{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
    NormalProgressCommand command{};
};

struct NormalProgressRecordedQueryRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::int64_t current_session_epoch{};
    std::string current_auth_session_id{};
    std::int64_t current_consumer_epoch{};
    std::string current_consumer_claim_id{};
    std::string current_gateway_instance_id{};
    std::int64_t current_routing_owner_fencing_token{};
    std::int64_t original_session_epoch{};
    std::string original_auth_session_id{};
    std::int64_t original_consumer_epoch{};
    std::string original_consumer_claim_id{};
    std::string original_gateway_instance_id{};
    std::int64_t original_routing_owner_fencing_token{};
    NormalProgressCommand command{};
};

struct NormalProgressResponse {
    std::string outcome{};
    bool recorded{};
    std::int64_t command_epoch{};
    std::int64_t next_sequence{};
    std::int64_t progress_revision{};
    std::vector<std::string> changed_domains{};
    std::optional<PlayerSnapshot> player{};
    std::string message{};
};

struct NormalProgressRecordedQueryResponse {
    std::string outcome{};
    std::optional<NormalProgressResponse> recorded_response{};
    std::string message{};
};

struct NormalProgressRecoveredGatherQueryRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::int64_t current_session_epoch{};
    std::string current_auth_session_id{};
    std::int64_t current_consumer_epoch{};
    std::string current_consumer_claim_id{};
    std::string current_gateway_instance_id{};
    std::int64_t current_routing_owner_fencing_token{};
    std::int64_t original_session_epoch{};
    std::string original_auth_session_id{};
    std::int64_t original_consumer_epoch{};
    std::string original_consumer_claim_id{};
    std::string original_gateway_instance_id{};
    std::int64_t original_routing_owner_fencing_token{};
    std::string placement_id{};
    std::string zone_id{};
    std::string zone_name{};
    std::int64_t placement_session_epoch{};
    std::int64_t command_epoch{};
    std::int64_t sequence{};
    std::string operation{};
    std::string command_input_hash{};
};

struct KillRewardRequest {
    std::int32_t protocol_version{1};
    std::string event_id{};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::string enemy_id{};
};

struct KillRewardResponse {
    std::string outcome{};
    bool recorded{};
    std::string event_id{};
    std::int64_t progress_revision{};
    std::int64_t experience_granted{};
    std::int64_t enemy_kill_count{};
    std::string drop_item_id{};
    bool drop_granted{};
    std::optional<ProgressStatusSnapshot> status{};
    std::vector<ProgressInventoryStack> inventory{};
    std::string message{};
};

struct ProgressServerEventEnvelope {
    std::int32_t protocol_version{2};
    std::string event_id{};
    std::string event_kind{};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::string placement_id{};
    std::int64_t event_sequence{};
    std::string zone_id{};
    std::string transfer_id{};
    std::string enemy_id{};
};

struct ProgressServerEventResponse {
    std::string outcome{};
    bool recorded{};
    std::string event_id{};
    std::int64_t progress_revision{};
    std::vector<std::string> changed_domains{};
    std::optional<PlayerSnapshot> player{};
    std::string message{};
};

struct ZonePlacementCloseRequest {
    ZonePlacementRequest placement{};
    std::int64_t final_sequence{};
};

struct ZonePlacementResponse {
    std::string outcome{};
    std::string placement_id{};
    std::string message{};
};

struct PreparedPlacementCancelRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::string auth_session_id{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
    std::string placement_id{};
    std::string zone_id{};
};

struct OrphanPlacementCloseRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::string auth_session_id{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
    std::string placement_id{};
    std::string zone_id{};
    std::string zone_name{};
    std::int64_t zone_heartbeat_expired_for_sec{};
};

struct GuildCommandRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::string auth_session_id{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
    std::string operation_id{};
    std::string operation{};
    std::string name{};
    std::string guild_id{};
    std::string from_user_id{};
    std::int64_t invite_revision{};
    std::string target_user_id{};
};

struct GuildReadRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::string auth_session_id{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
    std::string read_kind{};
    std::string target_user_id{};
};

struct GuildMemberSnapshot {
    std::string user_id{};
    std::int64_t join_order{};
};

struct GuildResponse {
    std::string outcome{};
    bool recorded{};
    std::string operation_id{};
    std::string guild_id{};
    std::string guild_name{};
    std::string master_user_id{};
    std::int64_t revision{};
    std::vector<GuildMemberSnapshot> members{};
    std::string message{};
};

struct FriendCommandRequest {
    std::int32_t protocol_version{1};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::string auth_session_id{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
    std::string operation_id{};
    std::string operation{};
    std::string target_user_id{};
    std::int64_t expected_pair_revision{};
};

struct FriendReadRequest {
    std::int32_t protocol_version{1};
    std::string user_id{};
    std::int64_t session_epoch{};
    std::string auth_session_id{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
};

struct FriendPairSnapshot {
    std::string user_id{};
    std::string other_user_id{};
    std::string state{};
    std::string requester_user_id{};
    std::int64_t revision{};
};

struct FriendSnapshot {
    std::int64_t revision{};
    std::vector<FriendPairSnapshot> friends{};
    std::vector<FriendPairSnapshot> incoming{};
    std::vector<FriendPairSnapshot> outgoing{};
};

struct FriendResponse {
    std::string outcome{};
    bool recorded{};
    std::string operation_id{};
    std::optional<FriendPairSnapshot> pair{};
    std::optional<FriendSnapshot> snapshot{};
    std::string message{};
};

struct TradeLine {
    std::string stack_id{};
    std::int64_t quantity{};
};

struct TradeRequest {
    std::int32_t protocol_version{1};
    std::string operation{};
    std::int64_t command_epoch{};
    std::int64_t sequence{};
    std::string trade_id{};
    std::string peer_user_id{};
    std::int64_t offer_version{};
    std::string offer_hash{};
    std::int64_t gold{};
    std::vector<TradeLine> lines{};
    std::string event_id{};
};

struct TradeView {
    std::string trade_id{};
    std::string state{};
    std::int64_t revision{};
    std::int64_t offer_version{};
    std::string offer_hash{};
    std::string user_a{};
    std::string user_b{};
    std::int64_t gold_a{};
    std::int64_t gold_b{};
    std::vector<TradeLine> lines_a{};
    std::vector<TradeLine> lines_b{};
    bool accepted_a{};
    bool accepted_b{};
    std::int64_t expires_at_unix_ms{};
};

struct TradeStack {
    std::string stack_id{};
    std::int32_t slot{};
    std::string item_id{};
    std::int32_t definition_version{};
    std::int64_t quantity{};
    std::int64_t max_stack{};
    bool tradable{};
};

struct TradePlayer {
    std::string user_id{};
    std::int64_t revision{};
    std::int64_t gold{};
    std::vector<TradeStack> stacks{};
};

struct TradeResponse {
    std::string outcome{};
    bool recorded{};
    std::int64_t command_epoch{};
    std::int64_t next_sequence{};
    std::optional<TradeView> trade{};
    std::optional<TradePlayer> player{};
    std::string message{};
    std::string notification_event_id{};
};

struct SessionRegistrationRequest {
    std::string user_id{};
    std::string session_id{};
};

struct SessionRegistrationResponse {
    std::int64_t session_epoch{};
    TradeResponse response{};
};

struct ProgressCommandRequest {
    std::string user_id{};
    std::int64_t session_epoch{};
    TradeRequest command{};
};

struct LifecycleRecoveryConsumerTuple {
    std::int64_t session_epoch{};
    std::string auth_session_id{};
    std::int64_t consumer_epoch{};
    std::string consumer_claim_id{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
};

struct LifecycleRecoveryCurrentAuthority {
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
    bool zone_registration_validated{};
    bool recovery_lease_validated{};
    bool redis_ownership_validated{};
};

struct LifecycleRecoveryCurrentConsumerLookupRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::string recovery_id{};
    std::string original_authority_key{};
    std::vector<std::uint8_t> authority_record{};
    LifecycleRecoveryCurrentAuthority current_recovery_authority{};
};

struct LifecycleRecoveryCurrentConsumerLookupResponse {
    std::string outcome{};
    std::string user_id{};
    std::string recovery_id{};
    std::string original_authority_key{};
    std::int64_t sidecar_generation{};
    std::string sidecar_sha256{};
    std::optional<LifecycleRecoveryConsumerTuple> current_ordinary_consumer{};
};

struct LifecycleRecoveryClaimLease {
    std::string user_id{};
    std::string recovery_id{};
    std::string original_authority_key{};
    std::string original_authority_sha256{};
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
    std::int64_t recovery_epoch{};
    std::int64_t claim_version{};
    std::int64_t sidecar_generation{};
    std::string sidecar_sha256{};
    std::string main_phase{};
    std::string permit_phase{};
    std::string recovery_role{};
    std::string operation_intent{};
    std::string recovery_action{};
    std::string correlation_id{};
    std::string authority{};
};

struct LifecycleRecoveryCreateClaimRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::string original_authority_key{};
    std::vector<std::uint8_t> authority_record{};
    LifecycleRecoveryConsumerTuple current_ordinary_consumer_expected{};
    LifecycleRecoveryCurrentAuthority current_recovery_authority{};
};

struct LifecycleRecoveryCheckpointRequest {
    std::int32_t protocol_version{2};
    LifecycleRecoveryClaimLease expected_claim{};
    std::vector<std::uint8_t> old_authority_record{};
    std::vector<std::uint8_t> new_authority_record{};
    LifecycleRecoveryCurrentAuthority current_recovery_authority{};
};

struct LifecycleRecoveryTakeoverRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::string recovery_id{};
    std::string original_authority_key{};
    std::vector<std::uint8_t> old_authority_record{};
    std::vector<std::uint8_t> new_authority_record{};
    LifecycleRecoveryCurrentAuthority new_recovery_authority{};
};

struct LifecycleRecoveryTerminalTakeoverRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::string recovery_id{};
    std::string original_authority_key{};
    std::vector<std::uint8_t> confirmed_authority_record{};
    LifecycleRecoveryCurrentAuthority new_recovery_authority{};
};

struct LifecycleRecoveryCompleteRequest {
    std::int32_t protocol_version{2};
    LifecycleRecoveryClaimLease expected_claim{};
    std::vector<std::uint8_t> confirmed_authority_record{};
    LifecycleRecoveryCurrentAuthority current_recovery_authority{};
    bool no_unresolved_zone_obligation_validated{};
};

struct LifecycleRecoveryCompletionQueryRequest {
    std::int32_t protocol_version{2};
    std::string user_id{};
    std::string recovery_id{};
    std::string original_authority_key{};
    std::string original_authority_sha256{};
    std::int64_t confirmed_generation{};
    std::string confirmed_sha256{};
};

struct LifecycleRecoveryCompletionReceipt {
    std::string user_id{};
    std::string recovery_id{};
    std::string original_authority_key{};
    std::string original_authority_sha256{};
    std::int64_t confirmed_generation{};
    std::string confirmed_sha256{};
    std::string outcome{};
};

struct LifecycleRecoveryLifecycleRequest {
    std::int32_t protocol_version{2};
    LifecycleRecoveryClaimLease expected_claim{};
    std::vector<std::uint8_t> current_authority_record{};
    LifecycleRecoveryCurrentAuthority current_recovery_authority{};
};

struct LifecycleRecoveryInspectRequest : LifecycleRecoveryLifecycleRequest {

};

struct LifecycleRecoveryAdvanceCloseRequest : LifecycleRecoveryLifecycleRequest {

};

struct LifecycleRecoveryAdvanceSwitchRequest : LifecycleRecoveryLifecycleRequest {

};

struct LifecycleRecoveryPreparedCancelRequest : LifecycleRecoveryLifecycleRequest {

};

struct LifecycleRecoveryTransportEvidence {
    std::string gateway_instance_id{};
    std::int64_t routing_owner_fencing_token{};
    std::string zone_registration_reference{};
    std::int64_t zone_connection_attempt{};
    std::string zone_id{};
    std::string zone_name{};
    std::int64_t zone_generation{};
    std::int64_t gateway_host_generation{};
    std::string recovery_lease_holder_id{};
    std::string recovery_lease_request_id{};
    std::string recovery_lease_zone_id{};
    std::int64_t recovery_lease_runtime_generation{};
    std::string recovery_lease_user_id{};
    std::int64_t recovery_lease_session_epoch{};
    std::string recovery_lease_placement_id{};
    std::string recovery_lease_mode{};
    std::int64_t recovery_lease_fencing_token{};
    std::int64_t recovery_lease_expires_unix_milliseconds{};
    bool current_peer_validated{};
    bool current_zone_registration_validated{};
    bool current_recovery_lease_validated{};
};

struct RecoveredZoneEventIngressLease {
    std::string user_id{};
    std::string recovery_id{};
    std::string original_authority_sha256{};
    std::int64_t claim_version{};
    std::int64_t sidecar_generation{};
    std::string sidecar_sha256{};
    std::string original_placement_id{};
    std::string original_zone_id{};
    std::string original_zone_name{};
    std::int64_t original_zone_generation{};
    std::int64_t original_session_epoch{};
    std::int64_t minimum_event_sequence{};
    std::int64_t maximum_event_sequence{};
    std::string event_id{};
    std::int64_t event_sequence{};
    std::string event_kind{};
    std::string transfer_id{};
    std::string saved_bytes_sha256{};
    LifecycleRecoveryTransportEvidence current_transport{};
    std::string authority{};
};

struct RecoveredGatherLifecycleLease {
    std::string user_id{};
    std::string recovery_id{};
    std::string original_authority_sha256{};
    std::int64_t claim_version{};
    std::int64_t sidecar_generation{};
    std::string sidecar_sha256{};
    std::string permit_id{};
    std::int64_t command_epoch{};
    std::int64_t sequence{};
    std::string command_input_hash{};
    std::int32_t frozen_request_byte_count{};
    LifecycleRecoveryTransportEvidence current_transport{};
    std::string authority{};
};

struct LifecycleRecoveryEventLeaseIssueRequest : LifecycleRecoveryLifecycleRequest {
    LifecycleRecoveryTransportEvidence current_transport{};
    std::vector<std::uint8_t> saved_event_bytes{};
};

struct LifecycleRecoveryEventSubmitRequest : LifecycleRecoveryLifecycleRequest {
    LifecycleRecoveryTransportEvidence current_transport{};
    RecoveredZoneEventIngressLease lease{};
    std::vector<std::uint8_t> saved_event_bytes{};
};

struct LifecycleRecoveryGatherLeaseIssueRequest : LifecycleRecoveryLifecycleRequest {
    LifecycleRecoveryTransportEvidence current_transport{};
};

struct NormalProgressLifecycleRecoveredGatherQuery : LifecycleRecoveryLifecycleRequest {
    LifecycleRecoveryTransportEvidence current_transport{};
    RecoveredGatherLifecycleLease lease{};
};

struct LifecycleRecoveryEventResponse {
    std::string outcome{};
    bool recorded{};
    std::string event_id{};
    std::string saved_bytes_sha256{};
    std::optional<RecoveredZoneEventIngressLease> lease{};
};

struct LifecycleRecoveryGatherResponse {
    std::string outcome{};
    std::string permit_id{};
    std::int64_t command_epoch{};
    std::int64_t sequence{};
    std::string command_input_hash{};
    std::string recorded_outcome{};
    std::optional<RecoveredGatherLifecycleLease> lease{};
};

struct LifecycleRecoveryLifecycleResponse {
    std::string outcome{};
    std::string classification{};
    std::string source_placement_id{};
    std::string source_state{};
    std::optional<std::int64_t> source_final_sequence{};
    std::string source_close_reason{};
    std::string destination_placement_id{};
    std::string destination_state{};
    std::string switch_input_sha256{};
};

struct LifecycleRecoveryResponse {
    std::string outcome{};
    std::optional<LifecycleRecoveryClaimLease> claim{};
    std::optional<LifecycleRecoveryCompletionReceipt> completion{};
    std::string message{};
};

struct AdminWorldZoneSpecificationDto {
    std::string zone_name{};
    std::string client_scene{};
    std::string server_scene{};
};

struct AdminWorldPlacementDto {
    std::string object_id{};
    std::string zone_name{};
    AdminWorldPlacementKind kind{};
    bool persistent{true};
    std::string prefab_id{};
    std::string enemy_definition_id{};
    std::int32_t spawn_max_alive{};
    float spawn_radius{};
    float position_x{};
    float position_y{};
    float position_z{};
    float rotation_x{};
    float rotation_y{};
    float rotation_z{};
    float rotation_w{1.0F};
    float scale_x{1.0F};
    float scale_y{1.0F};
    float scale_z{1.0F};
    std::string metadata_json{};
};

struct AdminEnemyTuningOverrideDto {
    std::string zone_name{};
    std::string scope{};
    std::string target_id{};
    std::string enemy_definition_id{};
    float max_health{};
    float attack_damage{};
    float move_speed{};
    float detection_radius{};
    float attack_cooldown_sec{};
    std::int32_t experience_reward{};
    float respawn_delay_sec{};
};

struct AdminWorldDocumentDto {
    std::int32_t schema_version{1};
    std::string world_id{};
    std::string save_id{};
    std::int64_t revision{};
    std::int64_t source_revision{};
    std::int64_t saved_at_unix_milliseconds{};
    std::vector<AdminWorldZoneSpecificationDto> zone_specifications{};
    std::vector<AdminWorldPlacementDto> placements{};
    std::vector<AdminEnemyTuningOverrideDto> enemy_tuning_overrides{};
};

struct AdminTransferPlayerRequest {
    std::string player_user_id{};
    float spawn_x{};
    float spawn_y{};
    float spawn_z{};
    float velocity_x{};
    float velocity_y{};
    float velocity_z{};
};

struct AdminWorldSaveRequest {
    std::string world_id{};
};

struct AdminWorldLoadRequest {
    std::string world_id{};
    std::string save_id{};
};

struct AdminBuildWorldRequest {
    std::string world_id{};
    std::string save_id{};
    AdminBuildTarget target{};
};

struct AdminBuildStatusRequest {
    std::string job_id{};
};

struct AdminWorldMetadataRequest {
    std::string world_id{};
};

struct AdminZoneDto {
    std::string zone_name{};
    std::string zone_instance_id{};
    std::string boot_lifecycle_id{};
    std::int64_t zone_generation{};
    std::int32_t zone_id{};
};

struct AdminZoneListDto {
    std::vector<AdminZoneDto> zones{};
};

struct AdminCapabilitiesDto {
    std::vector<std::string> operations{};
    std::vector<std::string> requires_expected_revision{};
};

struct AdminObserveRequest {
    std::string observation_id{};
    float center_x{};
    float center_y{};
    float center_z{};
    float radius{};
};

struct AdminWorldMetadataDto {
    std::string world_id{};
    std::string save_id{};
    std::int64_t revision{};
    std::int64_t source_revision{};
    std::int64_t saved_at_unix_milliseconds{};
};

struct AdminBuildJobDescriptorDto {
    std::string job_id{};
    std::string world_id{};
    std::int64_t revision{};
    std::string world_json{};
    std::string target{};
    std::int64_t created_at_unix_milliseconds{};
};

struct AdminBuildJobStatusDto {
    std::string job_id{};
    std::string state{};
    std::string message{};
    std::string artifact_path{};
    std::string world_id{};
    std::int64_t revision{};
};

struct AdminBuildJobSummaryDto {
    std::string job_id{};
    std::string world_id{};
    std::int64_t revision{};
    std::string target{};
    std::int64_t created_at_unix_milliseconds{};
};

inline constexpr std::size_t maximum_admin_request_id_length = 96;
inline constexpr std::size_t maximum_admin_identifier_length = 128;
inline constexpr std::size_t maximum_admin_payload_json_length = 56000;
inline constexpr std::size_t maximum_admin_world_json_length = maximum_admin_payload_json_length;
bool is_admin_identifier(std::string_view value);
bool is_admin_catalog_key(std::string_view value);
bool is_admin_request_id(std::string_view value);
bool is_admin_payload_json(std::optional<std::string_view> value);
std::string_view validate_admin_world_document(const AdminWorldDocumentDto* document);
}
