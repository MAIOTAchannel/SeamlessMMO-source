#include <seamless/zone/outbox_retirement_diagnostics.hpp>
#include <seamless/zone/control_dispatch.hpp>
#include <seamless/netpacket/packet_processor.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/zone/guardian_outbox.hpp>
#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/zone/outbox_runtime_host.hpp>
#include <array>
#include <cstdlib>
#include <bit>

namespace seamless::zone {
namespace {
std::int64_t utc_milliseconds() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::system_clock::now().time_since_epoch()).count();
}
template<class P> bool send_control(lnl::NetManager& manager, lnl::NetPeer peer, const P& packet) {
    netpacket::NetDataWriter writer;
    return netpacket::NetPacketProcessor::write(writer, packet) &&
        manager.send(peer, writer.bytes(), 1, lnl::DeliveryMethod::reliable_ordered);
}
}
void GatewaySession::sync_registration(wire::ZoneRegister4Packet registration, bool ready) {
    registration.protocol_version = 4;
    const auto& old = registration_;
    const bool stale = !ready || std::tie(old.zone_manager_id, old.zone_name, old.zone_generation, old.zone_id,
        old.boot_lifecycle_id, old.is_adventure_mode, old.coordinate_protocol_version, old.origin_x, old.origin_y, old.origin_z) !=
        std::tie(registration.zone_manager_id, registration.zone_name, registration.zone_generation, registration.zone_id,
        registration.boot_lifecycle_id, registration.is_adventure_mode, registration.coordinate_protocol_version,
        registration.origin_x, registration.origin_y, registration.origin_z);
    coordinate_ready_ = ready;
    registration_ = std::move(registration);
    if (!hooks_.recovery) return;
    hooks_.recovery->update_registration(registration_.zone_manager_id, registration_.zone_name, registration_.zone_generation);
    if (!stale) return;
    for (auto peer : authenticated_) {
        hooks_.recovery->unbind(peer);
        recovery_bound_.remove(peer);
        registered_.remove(peer);
        manager_.disconnect(peer);
    }
}
void GatewayEntities::active_players(std::vector<EntityId>& output) const {
    output.clear();
    for (const auto& [id, entity] : sessions)
        if (!prewarmed.contains(id)) output.push_back({entity});
}
void GatewayEntities::attackable_players(std::vector<EntityId>& output) const {
    active_players(output);
    for (const auto& [entity, prefab] : ghosts)
        if (prefab == "Entity/Player") output.push_back({entity});
}
void GatewayEntities::npc_ids(std::vector<EntityId>& output) const {
    output.clear();
    for (const auto entity : npcs.keys()) output.push_back({entity});
}
GatewaySession::GatewaySession(lnl::NetManager& manager, std::string key,
        wire::ZoneRegister4Packet registration, Vec3 respawn, GatewayHooks hooks)
    : manager_(manager), key_(std::move(key)), registration_(std::move(registration)),
      respawn_(respawn), hooks_(std::move(hooks)), normal_close_(hooks_.maximum_active_placements) {
    registration_.protocol_version = 4;
}
GatewaySession::~GatewaySession() {
    // The transport and event policy outlive this session. Borrowed host services may already be gone.
    if (hooks_.event_channel)
        for (auto peer : authenticated_) hooks_.event_channel->invalidate(manager_, peer);
}
void GatewaySession::on_destroy() {
    if (hooks_.event_channel) {
        for (auto peer : authenticated_) hooks_.event_channel->invalidate(manager_, peer);
        hooks_.event_channel.reset();
    }
    if (hooks_.transfers) hooks_.transfers->revoke_for_destroy();
    proof_retries_.clear();
    gather_order_.clear();
    gather_retries_.clear();
    gather_claims_.clear();
    normal_close_ = NormalCloseControl(hooks_.maximum_active_placements);
    retire_order_.clear();
    retire_retries_.clear();
    frozen_leaves_.clear();
    close_order_.clear();
    close_retries_.clear();
    drain_order_.clear();
    drain_retries_.clear();
    begin_outbox_shutdown();
    incarnations_.clear();
    transport_peers_.clear();
}
bool GatewaySession::connected(lnl::NetPeer peer) const {
    if (hooks_.live_connection) return hooks_.live_connection(peer).value_or(false);
    return manager_.is_connected(peer);
}
bool GatewaySession::current_outbox_peer(lnl::NetPeer peer) const {
    return authenticated_.contains(peer) && connected(peer);
}
bool GatewaySession::can_queue_cleanup(lnl::NetPeer peer) const {
    if (!connected(peer)) return false;
    const auto count = manager_.packets_count_in_reliable_queue(peer, 1, true);
    return std::in_range<std::int64_t>(count) && cleanup_queue_available(true, static_cast<std::int64_t>(count));
}
void GatewaySession::cleanup_ack(lnl::NetPeer peer, const wire::ZoneInitialAdmissionCleanupAck2Packet& ack_packet) {
    if (!current_outbox_peer(peer) || !hooks_.admission) return;
    auto receipt = hooks_.admission->acknowledge(ack_packet);
    if (!receipt) return;
    proof_retries_.erase(ack_packet.admission_attempt_id);
    netpacket::NetDataWriter writer;
    if (can_queue_cleanup(peer) && netpacket::NetPacketProcessor::write(writer, *receipt))
        manager_.send(peer, writer.bytes(), 1, lnl::DeliveryMethod::reliable_ordered);
}
void GatewaySession::begin_outbox_shutdown() {
    if (outbox_shutdown_started_) return;
    outbox_shutdown_started_ = true;
    if (hooks_.admission) hooks_.admission->dispose();
    hooks_.admission = nullptr;
    if (hooks_.transfers) {
        hooks_.transfers->abort_pending_for_shutdown();
        hooks_.transfers.reset();
    }
    if (runtime_host_) runtime_host_->request_shutdown();
}
bool GatewaySession::pump_outbox_shutdown() const {
    return !runtime_host_ || runtime_host_->shutdown_completed();
}
void GatewaySession::pump_admission(std::int64_t utc_ticks) {
    if (outbox_shutdown_started_) {
        if (runtime_host_ && !runtime_host_->shutdown_completed()) runtime_host_->drain_completions();
        return;
    }
    if (hooks_.recovery)
        hooks_.recovery->update_registration(registration_.zone_manager_id, registration_.zone_name, registration_.zone_generation);
    if (runtime_host_) {
        runtime_host_->drain_completions();
    } else {
        if (auto* recovery = dynamic_cast<LifecycleRecoveryTransportCoordinator*>(hooks_.recovery)) recovery->drain_main_loop();
        if (hooks_.gather) hooks_.gather->drain_main_loop();
        if (auto* close = dynamic_cast<DurableNormalCloseCoordinator*>(hooks_.normal_close)) close->drain_main_loop();
        if (hooks_.retirement) hooks_.retirement->drain_main_loop();
        if (hooks_.drain) hooks_.drain->drain_main_loop();
        if (sender_) sender_->pump();
    }
    if (hooks_.recovery) {
        while (auto outbound = hooks_.recovery->dequeue_outbound()) {
            const auto peer = outbound->first;
            if (!current_outbox_peer(peer) || !can_queue_cleanup(peer)) continue;
            netpacket::NetDataWriter writer;
            if (std::visit([&](const auto& p) { return netpacket::NetPacketProcessor::write(writer, p); }, outbound->second))
                manager_.send(peer, writer.bytes(), 1, lnl::DeliveryMethod::reliable_ordered);
        }
    }
    if (hooks_.normal_close) {
        while (auto ready = hooks_.normal_close->dequeue_ready())
            normal_close_.schedule(*ready, {}, utc_ticks, true);
    }
    if (hooks_.gather) pump_gather(utc_ticks);
    if (hooks_.drain) {
        while (auto packet = hooks_.drain->dequeue())
            if (!std::holds_alternative<TransferDrainCoordinator::Applied>(*packet)) schedule_drain(*packet, {});
    }
    if (hooks_.retirement) execute_retirement(utc_ticks);
    if (hooks_.gather) flush_gather(utc_ticks);
    if (hooks_.normal_close) {
        normal_close_.pump(utc_ticks, [&](auto peer, const auto& id) {
            Owner owner{};
            return current_outbox_peer(peer) && sessions_.try_get_value(id, owner) && owner.peer == peer;
        }, [&](auto peer, const auto& ready) {
            return can_queue_cleanup(peer) && send_control(manager_, peer, ready);
        });
    }
    if (hooks_.retirement || hooks_.drain) pump_retirement(utc_ticks);
    if (hooks_.transfers) hooks_.transfers->pump(utc_ticks,
        [&](auto peer) { return current_outbox_peer(peer); },
        [&](auto peer, const auto& value) { return send_admission(peer, value); },
        [&](auto peer, const auto& join) {
            if (sessions_.contains_key(join.session_id) || entities_.sessions.contains_key(join.session_id)) complete_spawn(peer, join, false);
            else if (hooks_.spawn_remote) hooks_.spawn_remote(peer, join, respawn_);
            else complete_spawn(peer, join, false);
        }, [&](TransferControl::TransferSpawn spawn) {
            if (!hooks_.spawn_transfer || sessions_.contains_key(spawn.join.session_id) ||
                entities_.sessions.contains_key(spawn.join.session_id)) complete_spawn(spawn.peer, spawn.join, false);
            else hooks_.spawn_transfer(std::move(spawn));
        });
    if (hooks_.transfers)
        for (const auto& [peer, packet] : hooks_.transfers->unfinished_activations()) commit(peer, packet);
    if (!hooks_.admission) return;
    auto proof = hooks_.admission->cleanup_proof();
    if (!proof) return;
    auto& retry = proof_retries_[proof->admission_attempt_id];
    retry.last = std::max(retry.last, utc_ticks);
    if (retry.last < retry.next) return;
    for (auto peer : authenticated_) {
        netpacket::NetDataWriter writer;
        if (can_queue_cleanup(peer) && netpacket::NetPacketProcessor::write(writer, *proof))
            manager_.send(peer, writer.bytes(), 1, lnl::DeliveryMethod::reliable_ordered);
    }
    constexpr std::int64_t max_ticks = 3155378975999999999LL;
    const auto delay = std::min<std::int64_t>(1000000LL << retry.exponent, 20000000LL);
    retry.next = std::min(retry.last, max_ticks - delay) + delay;
    retry.exponent = std::min(retry.exponent + 1, 5);
}
void GatewaySession::update(float unscaled_time) {
    unscaled_time_ = unscaled_time;
    manager_.poll_events([this](const auto& event) { on_peer_event(event); });
}
void GatewaySession::on_peer_event(const lnl::Event& event) {
    const auto peer = event.peer;
    switch (event.type) {
    case lnl::EventType::request: manager_.accept_if_key(event, key_); break;
    case lnl::EventType::received:
        if (event.channel == 3) {
            bool current = current_outbox_peer(peer) && hooks_.event_channel && hooks_.event_channel->can_receive(peer.policy_key());
            if (!receive_zone_event(event, current, [&](auto p, auto packet) {
                if (sender_) {
                    auto i = incarnations_.find(p);
                    if (i != incarnations_.end() && sender_->is_attached_peer(i->second.transport)) sender_->receive(i->second.transport, packet);
                } else if (hooks_.terminal) hooks_.terminal(p, std::move(packet));
            })) manager_.disconnect(peer);
        } else {
            event_wait_seconds_ = 0.f;
            if (event.queued_at.time_since_epoch().count() > 0)
                event_wait_seconds_ = std::clamp(std::chrono::duration<float>(
                    std::chrono::steady_clock::now() - event.queued_at).count(), 0.f, 0.25f);
            handle_control(*this, event);
            event_wait_seconds_ = 0.f;
        }
        break;
    case lnl::EventType::disconnected: {
        if (hooks_.recovery) hooks_.recovery->unbind(peer);
        recovery_bound_.remove(peer);
        if (hooks_.event_channel) hooks_.event_channel->invalidate(manager_, peer);
        normal_close_.disconnected(peer);
        for (auto& item : retire_retries_) if (item.second.peer == peer) item.second.peer.reset();
        for (auto& item : close_retries_) if (item.second.peer == peer) item.second.peer.reset();
        for (auto& item : drain_retries_) if (item.second.peer == peer) item.second.peer.reset();
        for (auto& item : gather_retries_) if (item.second.peer == peer) item.second.peer.reset();
        for (auto& [id, claim] : gather_claims_) {
            if (claim.peer != peer) continue;
            if (hooks_.gather) hooks_.gather->unbind_recovery_claim(claim.claim);
            claim.peer.reset();
        }
        if (auto i = incarnations_.find(peer); i != incarnations_.end()) {
            if (sender_) sender_->disconnect(i->second.transport);
            transport_peers_.erase(i->second.transport);
            incarnations_.erase(i);
        }
        if (hooks_.transfers) hooks_.transfers->disconnected(peer);
        registered_.remove(peer);
        authenticated_.remove(peer);
        if (sender_) promote_event_peers();
        std::vector<std::string> dead;
        for (const auto& [id, owner] : sessions_) if (owner.peer == peer) dead.push_back(id);
        for (const auto& id : dead) leave(peer, {id, false});
        break;
    }
    default: break;
    }
}
void GatewaySession::hello(lnl::NetPeer peer, const wire::GatewayHelloPacket& packet) {
    if (!common::fixed_time_equal(registration_.server_secret, packet.server_secret)) return;
    if (hooks_.event_channel && !hooks_.event_channel->authenticate(manager_, peer)) {
        manager_.disconnect(peer);
        return;
    }
    for (auto& entry : proof_retries_) { entry.second.next = 0; entry.second.exponent = 0; }
    if (!authenticated_.add(peer)) return;
    auto lifetime = std::make_shared<int>(0);
    auto current = [this, peer, weak = std::weak_ptr(lifetime)](const PlacementTuple*) {
            return !weak.expired() && current_outbox_peer(peer);
        };
    auto capability = std::make_shared<TrustedOutboxConnection>(current);
    auto transport = std::make_shared<TrustedOutboxConnection>(current);
    transport_peers_.emplace(transport, peer);
    incarnations_.emplace(peer, Incarnation{std::move(lifetime), capability, transport});
    if (sender_) promote_event_peers();
    if (hooks_.transfers) hooks_.transfers->authenticated(peer, std::move(capability));
    if (!coordinate_ready_ || !send_control(manager_, peer, registration_))
        manager_.disconnect(peer);
}
void GatewaySession::promote_event_peers() {
    std::vector<lnl::NetPeer> peers;
    for (auto peer : authenticated_) peers.push_back(peer);
    std::sort(peers.begin(), peers.end());
    for (auto peer : peers) {
        auto& i = incarnations_.at(peer);
        if (sender_->is_attached_peer(i.transport)) continue;
        if (!sender_->attach(i.transport)) break;
    }
}
void GatewaySession::attach_event_sender(OutboxEventSender& sender) {
    sender_ = &sender;
    promote_event_peers();
}
OutboxEventSender::Transport GatewaySession::event_transport() {
    auto capacity = [this](const OutboxConnection& c) {
        auto i = transport_peers_.find(c);
        return i != transport_peers_.end() && current_outbox_peer(i->second) &&
               manager_.packets_count_in_reliable_queue(i->second, 3, true) < 64;
    };
    return {capacity, [this, capacity](const OutboxConnection& c, const auto& packet) {
        return capacity(c) && send_event(transport_peers_.at(c), packet);
    }};
}
OutboxConnection GatewaySession::trusted_connection(lnl::NetPeer peer) const {
    auto entry = incarnations_.find(peer);
    return entry == incarnations_.end() ? nullptr : entry->second.connection;
}
void GatewaySession::ack(lnl::NetPeer peer, const wire::ZoneRegisterAckPacket& packet) {
    if (!current_outbox_peer(peer)) return;
    if (packet.accepted) {
        registered_.add(peer);
        if (hooks_.recovery && registration_.zone_id == packet.zone_id &&
            !registration_.zone_manager_id.empty() && registration_.zone_generation > 0 &&
            recovery_bound_.add(peer)) hooks_.recovery->bind(peer);
        if (hooks_.retirement || hooks_.drain) rebind_retirement(peer);
        if (hooks_.gather) hooks_.gather->request_recovery_offers();
        retry_guardian_kills(utc_milliseconds());
    } else registered_.remove(peer);
}
std::optional<std::string> GatewaySession::exact_player_session(int entity) const {
    std::string session;
    int current{};
    if (!entity_sessions_.try_get_value(entity,session) || session.empty() ||
        !entities_.sessions.try_get_value(session,current) || current!=entity) return {};
    return session;
}
std::optional<std::string> GatewaySession::player_user(const std::string& session) const {
    auto it=session_users_.find(session);
    return it==session_users_.end()?std::optional<std::string>{}:it->second;
}
std::optional<int> GatewaySession::previous_entity(int old_id) const {
    auto it = previous_entities_.find(old_id);
    return it==previous_entities_.end() ? std::optional<int>{} : it->second;
}
std::vector<GatewaySession::PlayerRoute> GatewaySession::vitals_routes() const {
    std::vector<PlayerRoute> result;
    for (const auto& [entity,session] : entity_sessions_) {
        Owner owner{};
        if (!entities_.prewarmed.contains(session) && sessions_.try_get_value(session,owner))
            result.push_back({entity,session,owner.peer,owner.transfer_sequence});
    }
    return result;
}
bool GatewaySession::registered(lnl::NetPeer peer) const { return registered_.contains(peer) && current_outbox_peer(peer); }
std::int32_t GatewaySession::next_join_version(const std::string& session) const {
    Owner owner{};
    if (!sessions_.try_get_value(session, owner)) return 1;
    return std::bit_cast<std::int32_t>(static_cast<std::uint32_t>(owner.generation) + 1u);
}
void GatewaySession::join(lnl::NetPeer peer, const wire::ClientJoinPacket& packet) {
    if (!current_outbox_peer(peer)) return;
    const auto generation = next_join_version(packet.session_id);
    sessions_.insert_or_assign(packet.session_id, {peer, generation, packet.transfer_sequence});
    register_user(packet.session_id, packet.user_id);
    const Vec3 position = packet.is_zone_transfer ? Vec3{packet.spawn_x, packet.spawn_y, packet.spawn_z} : respawn_;
    hooks_.spawn({peer, packet, position, generation, trusted_connection(peer)});
}
void GatewaySession::join(lnl::NetPeer peer, const wire::ClientJoin2Packet& packet) {
    if (outbox_shutdown_started_ || !current_outbox_peer(peer) || registration_.zone_manager_id.empty() || registration_.zone_generation <= 0 ||
        packet.zone_id != registration_.zone_manager_id ||
        packet.zone_generation != registration_.zone_generation) return;
    if (hooks_.retirement && hooks_.retirement->pending_local_retirement_for_session(packet.session_id)) return;
    if (hooks_.remote_join) hooks_.remote_join(peer, packet);
    if (hooks_.transfers && !sessions_.contains_key(packet.session_id) && !entities_.sessions.contains_key(packet.session_id)) hooks_.transfers->join(peer, packet);
}
void GatewaySession::handoff(lnl::NetPeer peer, const TransferControl::Handoff& packet) {
    if (current_outbox_peer(peer) && hooks_.transfers)
        hooks_.transfers->handoff(peer, packet, registration_.zone_manager_id, registration_.zone_generation,
            [&](auto target, const auto& value) { return send_admission(target, value); },
            [&](const auto& id) { return sessions_.contains_key(id) || entities_.sessions.contains_key(id); });
}
void GatewaySession::recovery(lnl::NetPeer peer, RecoveryInbound packet) {
    if (hooks_.recovery && current_outbox_peer(peer)) hooks_.recovery->receive(peer, std::move(packet));
}
std::string_view validate_adventure_interaction(const wire::AdventureZoneInteractionRequestPacket& request,
        bool owns_active_session, std::string_view user, std::optional<int> transfer_sequence, int zone_id,
        std::string_view zone_instance, const std::optional<AdventureNode>& node, std::optional<Vec3> player,
        Vec3 origin) {
    if (!owns_active_session || user != request.user_id) return "SessionMismatch";
    if (transfer_sequence != request.transfer_generation) return "StaleTransfer";
    if (zone_id <= 0 || request.zone_instance_id != zone_instance) return "ZoneMismatch";
    if (!node || node->kind != request.interaction_kind || node->zone_id != zone_id) return "InvalidNode";
    if (!player) return "PlayerUnavailable";
    const Vec3 delta = *player - (node->world_position - origin);
    return delta.x * delta.x + delta.z * delta.z <= node->radius * node->radius ? "Verified" : "OutOfRange";
}
void GatewaySession::control(lnl::NetPeer peer, ZoneControlRequest packet) {
    if (std::holds_alternative<SourceRetirementCoordinator::Request>(packet)) {
        retirement_control(peer, packet);
        return;
    }
    if (!current_outbox_peer(peer)) return;
    const auto owned = [&](const std::string& id) {
        Owner owner{};
        return !id.empty() && sessions_.try_get_value(id, owner) && owner.peer == peer;
    };
    bool permitted = std::visit([&](const auto& p) {
        using P = std::decay_t<decltype(p)>;
        if constexpr (std::is_same_v<P, transfer_wire::ZoneTransferDrainBegin2Packet> ||
                      std::is_same_v<P, transfer_wire::ZoneTransferDrainAbort2Packet>) return owned(p.source_session_id);
        if constexpr (std::is_same_v<P, wire::ZoneGatherPermitRequest2Packet> ||
                      std::is_same_v<P, wire::ZoneNormalCloseBegin2Packet> ||
                      std::is_same_v<P, wire::NetworkPackets::StarterTown::StarterTownServiceValidateRequestPacket> ||
                      std::is_same_v<P, wire::PlayerCombatStatsUpdatePacket>) return owned(p.session_id);
        if constexpr (std::is_same_v<P, wire::ExecuteSkillPacket>)
            return owned(p.session_id);
        return true;
    }, packet);
    if (!permitted) return;
    if (auto skill = std::get_if<wire::ExecuteSkillPacket>(&packet)) {
        std::int32_t entity{};
        std::string_view reason;
        if (entities_.prewarmed.contains(skill->session_id)) reason = "Prewarmed";
        else if (!entities_.sessions.try_get_value(skill->session_id, entity)) reason = "EntityNotFound";
        else if (hooks_.transfers && !hooks_.transfers->cooldown_elapsed(skill->session_id, skill->skill_id))
            reason = "TransferredCooldown";
        else if (hooks_.execute_skill) reason = hooks_.execute_skill({entity}, *skill);
        else reason = "SystemNotFound";
        send_control(manager_, peer, wire::ExecuteSkillResultPacket{skill->session_id, skill->skill_id,
            skill->execution_id, reason.empty(), std::string(reason)});
        return;
    }
    if (auto request = std::get_if<wire::AdventureZoneInteractionRequestPacket>(&packet)) {
        const auto& r = *request;
        auto user = session_users_.find(r.session_id);
        const auto user_id = user == session_users_.end() ? std::string{} : user->second;
        Owner owner{};
        std::int32_t entity{};
        const bool has_owner = sessions_.try_get_value(r.session_id, owner);
        const bool owns = has_owner && owner.peer == peer && user != session_users_.end()
            && entities_.sessions.try_get_value(r.session_id, entity) && !entities_.prewarmed.contains(r.session_id);
        const auto node = hooks_.adventure_node ? hooks_.adventure_node(r.node_id) : std::nullopt;
        const auto player = owns && hooks_.live_local_position ? hooks_.live_local_position({entity}) : std::nullopt;
        const std::string result(validate_adventure_interaction(r, owns, user_id,
            has_owner ? std::optional<int>{owner.transfer_sequence} : std::nullopt,
            registration_.zone_id, registration_.zone_manager_id, node, player,
            {float(registration_.origin_x), float(registration_.origin_y), float(registration_.origin_z)}));
        send_control(manager_, peer, wire::AdventureZoneInteractionResultPacket{r.node_id, r.interaction_kind,
            r.interaction_execution_id, r.adventure_operation_permit, r.operation_sequence, r.session_id,
            r.zone_instance_id, r.transfer_generation, user_id, result == "Verified", result});
        return;
    }
    const auto enabled = [] {
        auto setting = std::getenv("STARTERTOWN_GAMEPLAY_ENABLED");
        return setting && gameshared::starter_town_enabled(setting);
    };
    if (auto service = std::get_if<wire::NetworkPackets::StarterTown::StarterTownServiceValidateRequestPacket>(&packet)) {
        const auto& p = *service;
        auto lifecycle = hooks_.lifecycle ? hooks_.lifecycle->session(p.session_id) : std::nullopt;
        const bool accepted = enabled() && lifecycle && lifecycle->zone_generation == p.zone_generation &&
            registration_.zone_name == p.zone_name && registration_.zone_id == p.zone_id &&
            registration_.zone_generation == p.zone_generation && registration_.boot_lifecycle_id == p.boot_lifecycle_id &&
            registration_.zone_manager_id == p.zone_manager_id &&
            at_starter_point(p.session_id, p.transfer_generation, p.zone_name, gameshared::find_starter_town_service(p.point_id));
        send_control(manager_, peer, wire::NetworkPackets::StarterTown::StarterTownServiceValidateResultPacket{
            p.session_id, p.request_id, p.point_id, p.transfer_generation, p.zone_id, p.zone_name, p.zone_manager_id,
            p.zone_generation, p.boot_lifecycle_id, p.binding_nonce, accepted, accepted ? "Verified" : "Unavailable"});
        return;
    }
    if (auto gather = std::get_if<wire::ZoneGatherPermitRequest2Packet>(&packet);
        gather && enabled() && gameshared::is_starter_town_zone(registration_.zone_name) &&
        !at_starter_point(gather->session_id, gather->transfer_generation, gather->zone_name,
                          gameshared::find_starter_town_gather(gather->node_id))) return;
    if (hooks_.gather && gather_control(peer, packet)) return;
    if ((hooks_.retirement || hooks_.drain) && retirement_control(peer, packet)) return;
    if (auto begin = std::get_if<wire::ZoneNormalCloseBegin2Packet>(&packet); begin && hooks_.normal_close) {
        std::optional<NormalCloseControl::Ready> ready;
        if (hooks_.normal_close->begin(*begin, trusted_connection(peer), ready)) {
            auto changed = normal_close_.bind(*begin, peer);
            if (changed && ready) normal_close_.schedule(*ready, peer, 0, *changed);
        }
        return;
    }
    if (auto ack = std::get_if<wire::GuardianKillAckPacket>(&packet)) {
        if (!registered(peer) || ack->guardian_kill_sequence <= 0 ||
            ack->guardian_producer_id.find_first_not_of(" \n\r\t") == std::string::npos) return;
        if (hooks_.guardian_outbox && hooks_.guardian_outbox->operational()) {
            try { hooks_.guardian_outbox->ack(ack->guardian_producer_id, ack->guardian_kill_sequence, utc_milliseconds()); }
            catch (const std::exception&) { /* Retain the durable obligation on persistence failure. */ }
            return;
        }
    }
    if (auto npc = std::get_if<wire::NpcTransferPacket>(&packet);
        npc && npc->entity_type.find_first_not_of(" \n\r\t") == std::string::npos) return;
    if (hooks_.control) hooks_.control(peer, std::move(packet));
}
void GatewaySession::retire_gather(const std::string& permit) {
    gather_retries_.erase(permit);
    std::erase(gather_order_, permit);
}
bool GatewaySession::bind_retire(RetireRetry value, std::optional<lnl::NetPeer> peer, std::int64_t now) {
    const bool queued = value.receipt.has_value();
    const auto id = value.tuple.placement_id;
    auto i = retire_retries_.find(id);
    if (i == retire_retries_.end()) {
        if (retire_retries_.size() >= std::max<std::size_t>(1, hooks_.maximum_active_placements)) return SourceRetirementDiagnostics::reject(SourceRetirementEvent::ReceiptQueueBlocked);
        value.peer = peer; value.next = now;
        retire_retries_.emplace(id, std::move(value));
        retire_order_.push_back(id);
        if (queued) SourceRetirementDiagnostics::record(SourceRetirementEvent::ReceiptQueued);
        return true;
    }
    auto& existing = i->second;
    if (existing.tuple != value.tuple || existing.retirement_id != value.retirement_id ||
        existing.reason != value.reason || existing.final_sequence != value.final_sequence) return SourceRetirementDiagnostics::reject(SourceRetirementEvent::ReceiptQueueBlocked);
    if (!peer || existing.peer != peer) { existing.next = now; existing.exponent = 0; }
    if (peer) existing.peer = peer;
    if (queued) {
        existing.receipt = std::move(value.receipt);
        SourceRetirementDiagnostics::record(SourceRetirementEvent::ReceiptQueued);
    }
    return true;
}
bool GatewaySession::schedule_close(const SourceRetirementCoordinator::Applied& packet, lnl::NetPeer peer) {
    if (!hooks_.retirement || !hooks_.retirement->authorize_normal_applied(packet, trusted_connection(peer))) return false;
    auto i = close_retries_.find(packet.placement_id);
    if (i == close_retries_.end()) {
        if (close_retries_.size() >= std::max<std::size_t>(1, hooks_.maximum_active_placements)) return false;
        close_retries_[packet.placement_id] = {packet, peer};
        close_order_.push_back(packet.placement_id);
        return true;
    }
    const auto& prev = i->second.packet;
    if (outbox_tuple(prev) != outbox_tuple(packet) || prev.retirement_id != packet.retirement_id ||
        prev.retirement_reason != packet.retirement_reason || prev.final_event_sequence != packet.final_event_sequence ||
        prev.source_retire_receipt_id != packet.source_retire_receipt_id || prev.applied_id != packet.applied_id) return false;
    if (i->second.peer != peer) { i->second.peer = peer; i->second.next = 0; i->second.exponent = 0; }
    return true;
}
bool GatewaySession::schedule_drain(TransferDrainCoordinator::Outbound packet, std::optional<lnl::NetPeer> preferred) {
    auto get = [&](auto member) { return std::visit(member, packet); };
    const auto id = get([](const auto& p){return p.transfer_id;});
    const auto session = get([](const auto& p){return p.source_session_id;});
    auto peer = preferred;
    if (std::holds_alternative<transfer_wire::ZoneTransferRetirementApplied2Packet>(packet)) {
        if (!peer || !current_outbox_peer(*peer)) {
            peer.reset();
            for (auto candidate : authenticated_) if (current_outbox_peer(candidate)) { peer = candidate; break; }
        }
    } else {
        Owner owner{};
        peer = sessions_.try_get_value(session, owner) ? std::optional(owner.peer) : std::nullopt;
    }
    if (!peer || !current_outbox_peer(*peer) || !hooks_.drain ||
        !hooks_.drain->authorize_control(packet, trusted_connection(*peer))) return false;
    auto i = drain_retries_.find(id);
    if (i != drain_retries_.end()) {
        const bool same = std::visit([&](const auto& next) {
            using P = std::decay_t<decltype(next)>;
            const auto* old = std::get_if<P>(&i->second.packet);
            if (!old || !common::fixed_time_equal(old->mac, next.mac) ||
                old->handoff_payload_hash != next.handoff_payload_hash) return false;
            const auto a = transfer_identity(*old);
            const auto b = transfer_identity(next);
            if (a.handoff_id != b.handoff_id || a.transfer_id != b.transfer_id ||
                a.source != b.source || a.destination != b.destination) return false;
            if constexpr (std::is_same_v<P, TransferDrainCoordinator::AbortAck>)
                return old->outcome == next.outcome && old->abort_receipt_id == next.abort_receipt_id;
            else if constexpr (std::is_same_v<P, TransferDrainCoordinator::Ready>)
                return old->final_event_sequence == next.final_event_sequence;
            else return old->final_event_sequence == next.final_event_sequence &&
                old->retirement_id == next.retirement_id && old->source_retire_receipt_id == next.source_retire_receipt_id &&
                old->applied_id == next.applied_id;
        }, packet);
        if (!same) return false;
        i->second.peer = peer;
        return true;
    }
    if (drain_retries_.size() >= std::max<std::size_t>(1, hooks_.maximum_active_placements)) return false;
    if (auto ready = std::get_if<transfer_wire::ZoneTransferDrainReady2Packet>(&packet); ready && !ready->has_motion_state) {
        std::int32_t entity{};
        if (entities_.sessions.try_get_value(session, entity) && entity >= 0) {
            ready->source_entity_id = entity;
            if (hooks_.fill_source_motion) hooks_.fill_source_motion(*ready, {entity});
        }
    }
    drain_retries_[id] = {std::move(packet), peer};
    drain_order_.push_back(id);
    return true;
}
void GatewaySession::execute_retirement(std::int64_t now) {
    constexpr std::size_t max_retirements_per_frame = 32;
    // Aborting returns a claim to the queue. Wait for the end of the batch so that a failing
    // retirement is tried once per frame and cannot use up the others' share.
    std::array<SourceRetirementCoordinator::Claim, max_retirements_per_frame> failed;
    std::size_t failures = 0;
    for (std::size_t i = 0; i < max_retirements_per_frame; ++i) {
        auto claim = hooks_.retirement->claim_local_retirement();
        if (!claim) break;
        const auto& r = claim->request;
        try {
            if (claim->requires_local_leave) {
                FrozenLeave current;
                Owner owner{};
                std::int32_t entity{};
                if (sessions_.try_get_value(r.session_id, owner)) {
                    current.owner.emplace(owner.peer, owner.generation);
                    current.connection = trusted_connection(owner.peer);
                }
                if (entities_.sessions.try_get_value(r.session_id, entity)) current.entity = entity;
                auto frozen = frozen_leaves_.find(r.placement_id);
                if (frozen == frozen_leaves_.end()) {
                    if (frozen_leaves_.size() >= std::max<std::size_t>(1, hooks_.maximum_active_placements))
                        throw std::runtime_error("source retirement capacity");
                    frozen = frozen_leaves_.emplace(r.placement_id, current).first;
                }
                if ((current.owner && (current.owner != frozen->second.owner || current.connection != frozen->second.connection)) ||
                    (current.entity && current.entity != frozen->second.entity))
                    throw std::runtime_error("source retirement owner changed");
                remove_player({r.session_id, r.retirement_reason == "Switch"}, frozen->second.entity);
                if (hooks_.transfers) hooks_.transfers->release_retired_destination(outbox_tuple(r));
            }
            std::optional<SourceRetirementCoordinator::Receipt> receipt;
            if (hooks_.retirement->complete_local_retirement(claim, receipt)) {
                frozen_leaves_.erase(r.placement_id);
                if (receipt)
                    bind_retire({outbox_tuple(*receipt), receipt->retirement_id, receipt->retirement_reason,
                                 receipt->final_event_sequence, receipt, {}}, {}, now);
            }
        } catch (...) {
            SourceRetirementDiagnostics::record(SourceRetirementEvent::LocalLeaveException);
            failed[failures++] = std::move(claim);
        }
    }
    for (std::size_t i = 0; i < failures; ++i) hooks_.retirement->abort_local_retirement(failed[i]);
}
void GatewaySession::rebind_retirement(lnl::NetPeer peer) {
    const auto capability = trusted_connection(peer);
    for (const auto& id : drain_order_) {
        auto& retry = drain_retries_.at(id);
        if (std::holds_alternative<TransferDrainCoordinator::Applied>(retry.packet) &&
            hooks_.drain && hooks_.drain->rebind_applied(id, capability)) {
            retry.peer = peer; retry.next = 0; retry.exponent = 0;
        }
    }
    for (const auto& id : close_order_) {
        bool changed{};
        if (!hooks_.retirement || !hooks_.retirement->rebind_normal_applied(id, capability, changed)) continue;
        auto& retry = close_retries_.at(id);
        retry.peer = peer;
        if (changed) { retry.next = 0; retry.exponent = 0; }
    }
}
void GatewaySession::pump_retirement(std::int64_t now) {
    const auto advance = [now](auto& retry) {
        retry.next = now + std::min<std::int64_t>(1000000LL << retry.exponent, 20000000LL);
        retry.exponent = std::min(5u, retry.exponent + 1);
    };
    for (auto it = retire_order_.begin(); it != retire_order_.end();) {
        const auto& id = *it;
        auto& retry = retire_retries_.at(id);
        // Check completed Confirm2 writes before the Receipt2 retry timer.
        std::optional<SourceRetirementCoordinator::Applied> applied;
        if (retry.reason == "Close" && retry.receipt && retry.peer && hooks_.retirement &&
            hooks_.retirement->poll_normal_retirement(*retry.receipt, trusted_connection(*retry.peer), applied)) {
            if (applied && schedule_close(*applied, *retry.peer)) {
                retire_retries_.erase(id);
                it = retire_order_.erase(it);
            } else {
                ++it;
            }
            continue;
        }
        ++it;
        if (retry.next > now) continue;
        if (!retry.receipt || !retry.peer || !current_outbox_peer(*retry.peer)) {
            SourceRetirementDiagnostics::record(SourceRetirementEvent::ReceiptPeerUnavailable);
            retry.next = now + 1000000;
            continue;
        }
        send_source_receipt(*retry.peer, *retry.receipt);
        advance(retry);
    }
    const auto snapshot = drain_order_;
    bool attempted = false;
    for (const auto& id : snapshot) {
        auto& retry = drain_retries_.at(id);
        if (retry.next > now) continue;
        attempted = true;
        auto peer = retry.peer;
        if (peer && current_outbox_peer(*peer) && hooks_.drain &&
            hooks_.drain->authorize_control(retry.packet, trusted_connection(*peer))) {
            Owner owner{};
            bool accepted = std::visit([&](const auto& p) {
                if constexpr (!std::is_same_v<std::decay_t<decltype(p)>, TransferDrainCoordinator::Applied>)
                    if (!sessions_.try_get_value(p.source_session_id, owner) || owner.peer != *peer) return false;
                return can_queue_cleanup(*peer) && send_control(manager_, *peer, p);
            }, retry.packet);
            if (auto ack = std::get_if<TransferDrainCoordinator::AbortAck>(&retry.packet); accepted && ack) {
                hooks_.drain->complete_abort_ack(*ack);
                drain_retries_.erase(id);
                std::erase(drain_order_, id);
                continue;
            }
        }
        advance(retry);
    }
    if (attempted && drain_order_.size() > 1) std::rotate(drain_order_.begin(), drain_order_.begin()+1, drain_order_.end());
    attempted = false;
    for (const auto& id : close_order_) {
        auto& retry = close_retries_.at(id);
        if (retry.next > now) continue;
        attempted = true;
        if (retry.peer && current_outbox_peer(*retry.peer) && hooks_.retirement &&
            hooks_.retirement->authorize_normal_applied(retry.packet, trusted_connection(*retry.peer)) &&
            can_queue_cleanup(*retry.peer)) send_control(manager_, *retry.peer, retry.packet);
        advance(retry);
    }
    if (attempted && close_order_.size() > 1) std::rotate(close_order_.begin(), close_order_.begin()+1, close_order_.end());
}
void GatewaySession::send_source_receipt(lnl::NetPeer peer, const SourceRetirementCoordinator::Receipt& receipt) {
    const bool sent = can_queue_cleanup(peer) && send_control(manager_, peer, receipt);
    SourceRetirementDiagnostics::record(sent ? SourceRetirementEvent::ReceiptSendAccepted
                                              : SourceRetirementEvent::ReceiptSendRejected);
}
bool GatewaySession::retirement_control(lnl::NetPeer peer, const ZoneControlRequest& packet) {
    auto capability = trusted_connection(peer);
    if (auto begin = std::get_if<transfer_wire::ZoneTransferDrainBegin2Packet>(&packet)) {
        if (hooks_.drain) hooks_.drain->begin(*begin, capability);
        return true;
    }
    if (auto abort = std::get_if<transfer_wire::ZoneTransferDrainAbort2Packet>(&packet)) {
        std::optional<TransferDrainCoordinator::AbortAck> ack;
        if (hooks_.drain) hooks_.drain->abort(*abort, capability, ack);
        return true;
    }
    auto* close = dynamic_cast<DurableNormalCloseCoordinator*>(hooks_.normal_close);
    if (auto r = std::get_if<SourceRetirementCoordinator::Request>(&packet)) {
        using Event = SourceRetirementEvent;
        SourceRetirementDiagnostics::record(Event::RequestObserved);
        const auto reject = [](Event event) {
            SourceRetirementDiagnostics::record(event);
            return true; // This packet has been handled.
        };
        const bool known = hooks_.retirement && hooks_.retirement->known_exact_request(*r);
        std::optional<std::string> transfer;
        if (r->retirement_reason == "Close") {
            if (close && close->allows_source_retirement(*r)) {
                Owner owner{};
                if (!sessions_.try_get_value(r->session_id, owner) || owner.peer != peer || !current_outbox_peer(peer)) return reject(Event::ActiveSessionPeerMismatch);
            } else if (!known) return reject(Event::NormalCloseProofAbsent);
        } else {
            if (r->retirement_reason != "Switch" ||
                (close && close->has_placement(r->placement_id))) return reject(Event::SwitchGateRejected);
            if (!known) {
                std::string id;
                if (!hooks_.drain || !hooks_.drain->resolve_switch_retirement(*r, id)) return reject(Event::SwitchGateRejected);
                transfer = std::move(id);
            }
        }
        std::optional<SourceRetirementCoordinator::Receipt> receipt;
        bool replay{};
        if (!runtime_host_ && !hooks_.retirement) return reject(Event::ConnectorUnavailable);
        if (!current_outbox_peer(peer)) return reject(Event::OutboxPeerNotCurrent);
        if (!capability) return reject(Event::TrustedContextAbsent);
        if (!hooks_.retirement) return reject(Event::ConnectorUnavailable);
        if (!hooks_.retirement->request(*r, capability, receipt, replay)) return true;
        if (transfer) { drain_retries_.erase(*transfer); std::erase(drain_order_, *transfer); }
        std::erase_if(gather_claims_, [&](const auto& e) { return e.second.claim.placement_id == r->placement_id; });
        if (close && close->notify_source_retirement_accepted(*r)) normal_close_.retire(r->placement_id);
        if (replay) { if (receipt) send_source_receipt(peer, *receipt); }
        else bind_retire({outbox_tuple(*r),r->retirement_id,r->retirement_reason,r->final_event_sequence,receipt,peer},peer,0);
        return true;
    }
    if (auto c = std::get_if<SourceRetirementCoordinator::Confirm>(&packet)) {
        auto i = retire_retries_.find(c->placement_id);
        const bool bound = i != retire_retries_.end() && i->second.peer == peer;
        if (c->retirement_reason == "Close") {
            if (!bound && (!hooks_.retirement || !hooks_.retirement->current_normal_applied_confirm(*c,capability))) return true;
            std::optional<SourceRetirementCoordinator::Applied> applied;
            if (!hooks_.retirement || !hooks_.retirement->apply_normal_retirement(*c, capability, applied) || !applied || !schedule_close(*applied,peer)) return true;
        } else {
            if ((!bound && (!hooks_.retirement || !hooks_.retirement->confirmed_receipt(*c))) || !hooks_.retirement || !hooks_.retirement->confirm(*c,capability)) return true;
            if (c->retirement_reason == "Switch" && hooks_.drain) {
                std::optional<TransferDrainCoordinator::Applied> applied;
                if (hooks_.drain->apply_retirement(*c, capability, applied) && applied) schedule_drain(*applied, peer);
            }
        }
        retire_retries_.erase(c->placement_id); std::erase(retire_order_,c->placement_id);
        return true;
    }
    if (auto receipt = std::get_if<wire::ZoneNormalRetirementAppliedReceipt2Packet>(&packet)) {
        if (hooks_.retirement && hooks_.retirement->complete_normal_applied_receipt(*receipt,capability)) {
            close_retries_.erase(receipt->placement_id); std::erase(close_order_,receipt->placement_id);
        }
        return true;
    }
    if (auto receipt = std::get_if<transfer_wire::ZoneTransferRetirementAppliedReceipt2Packet>(&packet)) {
        if (hooks_.drain && hooks_.drain->complete_applied_receipt(*receipt,capability)) {
            drain_retries_.erase(receipt->transfer_id); std::erase(drain_order_,receipt->transfer_id);
        }
        return true;
    }
    return false;
}
std::optional<lnl::NetPeer> GatewaySession::gather_owner(const GatherPermitRegistry::Outbound& packet) const {
    return std::visit([&](const auto& p) -> std::optional<lnl::NetPeer> {
        if (p.session_id.empty() || p.permit_id.empty()) return {};
        auto recovery = gather_claims_.find(p.permit_id);
        if (recovery != gather_claims_.end()) return recovery->second.peer;
        Owner owner{};
        if (sessions_.try_get_value(p.session_id, owner)) return owner.peer;
        return {};
    }, packet);
}
bool GatewaySession::schedule_gather(const GatherPermitRegistry::Outbound& packet, std::int64_t now, bool immediate) {
    auto peer = gather_owner(packet);
    auto& ports = *hooks_.gather;
    if (!peer || !current_outbox_peer(*peer) ||
        !ports.current_outbound_control(packet, trusted_connection(*peer), true)) return false;
    const auto& id = std::visit([](const auto& p) -> const std::string& { return p.permit_id; }, packet);
    auto it = gather_retries_.find(id);
    if (immediate && it != gather_retries_.end() && it->second.packet.index() == packet.index() &&
        it->second.peer == peer) return true;
    if (immediate && can_queue_cleanup(*peer) && std::visit([&](const auto& p) { return send_control(manager_, *peer, p); }, packet)) {
        retire_gather(id);
        return true;
    }
    if (it == gather_retries_.end()) {
        if (gather_retries_.size() >= std::max<std::size_t>(1, hooks_.maximum_active_placements)) return false;
        gather_order_.push_back(id);
    }
    gather_retries_.insert_or_assign(id, GatherRetry{packet, peer, now, 0});
    return true;
}
bool GatewaySession::gather_control(lnl::NetPeer peer, const ZoneControlRequest& packet) {
    auto& ports = *hooks_.gather;
    auto capability = trusted_connection(peer);
    const auto now = utc_milliseconds() * 10000 + 621355968000000000LL;
    if (auto request = std::get_if<wire::ZoneGatherPermitRequest2Packet>(&packet)) {
        std::optional<GatherPermitRegistry::Grant> grant;
        std::string superseded;
        if (ports.request(*request, capability, true, grant, superseded)) {
            if (!superseded.empty()) { retire_gather(superseded); gather_claims_.erase(superseded); }
            if (grant) schedule_gather(*grant, now, true);
        }
        return true;
    }
    if (auto claim = std::get_if<GatherPermitRegistry::Claim>(&packet)) {
        auto existing = gather_claims_.find(claim->permit_id);
        if (claim->permit_id.empty() || (existing != gather_claims_.end() && existing->second.peer &&
            *existing->second.peer != peer && current_outbox_peer(*existing->second.peer))) return true;
        std::optional<GatherPermitRegistry::Receipt> receipt;
        if (ports.claim_recovery(*claim, capability, receipt)) {
            gather_claims_.insert_or_assign(claim->permit_id, GatherPeer{*claim, peer});
            if (receipt) schedule_gather(*receipt, now, true);
            else retire_gather(claim->permit_id);
        }
        return true;
    }
    if (auto release = std::get_if<wire::ZoneGatherPermitRelease2Packet>(&packet)) {
        auto existing = gather_claims_.find(release->permit_id);
        const bool recovery = existing != gather_claims_.end();
        Owner owner{};
        if (recovery ? existing->second.peer != peer :
            !sessions_.try_get_value(release->session_id, owner) || owner.peer != peer) return true;
        std::optional<GatherPermitRegistry::Receipt> receipt;
        if (recovery ? ports.release_recovery(*release, capability, receipt) : ports.release_from_current_transport_owner(*release, capability, receipt)) {
            if (receipt) schedule_gather(*receipt, now, true);
            else retire_gather(release->permit_id);
        }
        return true;
    }
    return false;
}
void GatewaySession::pump_gather(std::int64_t now) {
    auto& ports = *hooks_.gather;
    auto budget = ports.pending_outbound_count_for_drain();
    while (budget-- > 0) {
        std::function<void(bool)> complete;
        auto item = ports.dequeue_outbound(complete);
        if (!item) break;
        bool retained = std::visit([&](const auto& p) {
            if constexpr (std::is_same_v<std::decay_t<decltype(p)>, wire::ZoneGatherPermitRecoveryOffer2>) {
                for (auto peer : authenticated_) if (current_outbox_peer(peer) && can_queue_cleanup(peer)) send_control(manager_, peer, p);
                return true;
            } else return schedule_gather(p, now, false);
        }, *item);
        if (complete) complete(retained);
        if (!retained) break;
    }
}
void GatewaySession::flush_gather(std::int64_t now) {
    auto& ports = *hooks_.gather;
    auto order = gather_order_;
    for (const auto& id : order) {
        auto it = gather_retries_.find(id);
        if (it == gather_retries_.end() || it->second.next > now) continue;
        auto& retry = it->second;
        auto peer = retry.peer;
        auto claim = gather_claims_.find(id);
        if (claim == gather_claims_.end() || claim->second.peer != peer) {
            Owner owner{};
            const auto session = std::visit([](const auto& p) { return p.session_id; }, retry.packet);
            peer = sessions_.try_get_value(session, owner) ? std::optional(owner.peer) : std::nullopt;
        }
        retry.peer = peer;
        if (!peer || !current_outbox_peer(*peer)) { retry.next = now + 1000000; continue; }
        if (!ports.current_outbound_control(retry.packet, trusted_connection(*peer), true)) {
            if (ports.obsolete_outbound_control(retry.packet)) retire_gather(id);
            else retry.next = now + 1000000;
            continue;
        }
        if (can_queue_cleanup(*peer) && std::visit([&](const auto& p) { return send_control(manager_, *peer, p); }, retry.packet)) {
            retire_gather(id);
            continue;
        }
        retry.next = now + std::min<std::int64_t>(1000000LL << retry.exponent, 20000000LL);
        retry.exponent = std::min(5u, retry.exponent + 1);
    }
}
bool GatewaySession::at_starter_point(const std::string& id, std::int32_t generation,
        const std::string& zone_name, const gameshared::StarterTownPoint* point) const {
    Owner owner{};
    std::int32_t entity{};
    if (!point || !hooks_.lifecycle || !hooks_.live_local_position || entities_.prewarmed.contains(id) ||
        !sessions_.try_get_value(id, owner) || owner.transfer_sequence != generation ||
        !entities_.sessions.try_get_value(id, entity) || point->owner_zone_id != registration_.zone_id ||
        point->owner_zone_name != zone_name) return false;
    std::string reverse;
    const bool found_session = entity_sessions_.try_get_value(entity,reverse);
    auto user = session_users_.find(id);
    auto lifecycle = hooks_.lifecycle->session(id);
    if (!found_session || reverse != id || !lifecycle || user == session_users_.end() ||
        lifecycle->zone_id != registration_.zone_manager_id || lifecycle->zone_name != registration_.zone_name ||
        lifecycle->user_id != user->second) return false;
    auto local = hooks_.live_local_position({entity});
    if (!local) return false;
    float x = local->x + static_cast<float>(registration_.origin_x);
    float z = local->z + static_cast<float>(registration_.origin_z);
    auto zone = gameshared::resolve_starter_town_zone(x, z);
    double dx = x - point->x, dz = z - point->z;
    return zone && zone->id == registration_.zone_id && zone->name == registration_.zone_name &&
           dx * dx + dz * dz <= point->radius * point->radius;
}
void GatewaySession::register_user(const std::string& session, const std::string& user) {
    auto old = session_users_.find(session);
    if (old != session_users_.end() && old->second != user) {
        auto mapped = sessions_by_user_.find(old->second);
        if (mapped != sessions_by_user_.end() && mapped->second == session) sessions_by_user_.erase(mapped);
    }
    session_users_[session] = user;
    if (user.find_first_not_of(" \t\r\n") == std::string::npos) return;
    auto previous = sessions_by_user_.find(user);
    if (previous != sessions_by_user_.end() && previous->second != session) session_users_.erase(previous->second);
    sessions_by_user_[user] = session;
}
void GatewaySession::retry_guardian_kills(std::int64_t now) {
    auto* outbox = hooks_.guardian_outbox;
    if (!outbox || !outbox->operational() || registered_.count() == 0 || !hooks_.ghost_source_instance) return;
    for (const auto& row : outbox->due(now)) {
        const auto field = [&](const char* name) { return std::string(row.at(name).as_string()); };
        auto session = sessions_by_user_.find(field("PlayerUserId"));
        Owner owner{};
        std::int32_t killer{};
        if (session == sessions_by_user_.end() || !entities_.sessions.try_get_value(session->second, killer) ||
            !sessions_.try_get_value(session->second, owner) || !registered(owner.peer)) continue;
        auto instance = hooks_.ghost_source_instance();
        const auto producer = field("ProducerInstanceId");
        if (!instance || field("ZoneName") != registration_.zone_name ||
            field("ServerInstanceKey") != hooks_.guardian_instance_key ||
            producer != registration_.zone_name + ":" + hooks_.guardian_instance_key) continue;
        const auto sequence = row.at("Sequence").to_number<std::int64_t>();
        try {
            outbox->mark_attempt(sequence, now);
            send_control(manager_, owner.peer, wire::QuestKillEventPacket{session->second, "enemy_trail_guardian", 30,
                *instance, producer, field("PlayerStreamId"), row.at("EnemyEntityId").to_number<std::int32_t>(),
                row.at("SpawnGeneration").to_number<std::int32_t>(), killer, sequence,
                row.at("PlayerSequence").to_number<std::int64_t>()});
        } catch (const std::exception&) { /* Retry according to the saved attempt deadline. */ }
    }
}
bool GatewaySession::send_admission(lnl::NetPeer peer, const TransferControl::Outbound& value) {
    if (!current_outbox_peer(peer) || !can_queue_cleanup(peer)) return false;
    netpacket::NetDataWriter writer;
    return std::visit([&](const auto& p) { return netpacket::NetPacketProcessor::write(writer, p); }, value) &&
        manager_.send(peer, writer.bytes(), 1, lnl::DeliveryMethod::reliable_ordered);
}
void GatewaySession::commit(lnl::NetPeer peer, const TransferControl::Committed& packet) {
    auto current = incarnations_.find(peer);
    if (!sender_ || current == incarnations_.end() || !sender_->is_attached_peer(current->second.transport)) return;
    if (current_outbox_peer(peer) && hooks_.transfers && packet.zone_id == registration_.zone_manager_id &&
        packet.zone_generation == registration_.zone_generation)
        hooks_.transfers->commit(peer, packet, [&](auto target, const auto& p) {
            Owner owner{};
            if (std::holds_alternative<TransferControl::Receipt>(p) &&
                entities_.sessions.contains_key(packet.session_id) && sessions_.try_get_value(packet.session_id, owner)) {
                owner.peer = target;
                sessions_.insert_or_assign(packet.session_id, owner);
            }
            if (!send_admission(target, p)) return false;
            send_remote_binding(target, outbox_tuple(packet));
            return true;
        });
}
void GatewaySession::commit(lnl::NetPeer peer, const TransferControl::Switch& packet) {
    if (current_outbox_peer(peer) && hooks_.transfers && packet.destination_zone_id == registration_.zone_manager_id &&
        packet.destination_zone_generation == registration_.zone_generation)
        // Beyond GatewayConnector.cs: date the commit from its arrival, not from this frame's poll,
        // so the transfer catch-up also covers the wait for the 30 Hz frame.
        hooks_.transfers->commit_transfer(peer, packet, unscaled_time_ - event_wait_seconds_,
            [&](auto target, const auto& p) {
                if (!send_admission(target, p)) return false;
                if (hooks_.lifecycle && std::holds_alternative<TransferControl::Activated>(p)) {
                    auto current = hooks_.lifecycle->session(packet.destination_session_id);
                    if (current && current->placement_id == packet.destination_placement_id &&
                        current->admission_attempt_id == packet.destination_admission_attempt_id)
                        send_remote_binding(target, *current);
                }
                return true;
            }, [&](auto target, const auto& join, bool completed) {
                if (completed) {
                    if (sender_) sender_->submitted(join.placement_id);
                    register_user(join.session_id, join.user_id);
                } else leave(target, {join.session_id, false});
            });
}
bool GatewaySession::complete_spawn(lnl::NetPeer peer, const TransferControl::Join& join, bool success,
        std::optional<EntityId> entity) {
    bool published = false;
    if (!hooks_.transfers || !hooks_.transfers->complete_spawn(peer, join, success && current_outbox_peer(peer) &&
        !sessions_.contains_key(join.session_id) && !entities_.sessions.contains_key(join.session_id),
        [&](auto target, const auto& p) { published = send_admission(target, p); return published; },
        [&](auto target, const auto& id, const auto& payload) {
            if (send_control(manager_, target, wire::TargetedPacket{id, 0, payload})) return true;
            manager_.disconnect(target);
            return false;
        }, [&](auto, const auto& completed_join, bool completed) {
            if (completed) {
                if (sender_) sender_->submitted(completed_join.placement_id);
                register_user(completed_join.session_id, completed_join.user_id);
            }
        })) return false;
    sessions_.insert_or_assign(join.session_id, {peer, next_join_version(join.session_id)});
    if (join.admission_purpose != "Transfer") register_user(join.session_id, join.user_id);
    if (entity) {
        entities_.sessions.insert_or_assign(join.session_id, entity->value);
        entity_sessions_.insert_or_assign(entity->value,join.session_id);
    }
    if (published) send_remote_binding(peer, outbox_tuple(join));
    return true;
}
void GatewaySession::send_remote_binding(lnl::NetPeer peer, const PlacementTuple& t) {
    Owner owner{};
    std::int32_t entity{};
    if (!hooks_.lifecycle || !current_outbox_peer(peer) || !sessions_.try_get_value(t.session_id, owner) ||
        owner.peer != peer || !entities_.sessions.try_get_value(t.session_id, entity) || entity < 0 ||
        !hooks_.lifecycle->active(t)) return;
    std::string reverse;
    const bool found_session = entity_sessions_.try_get_value(entity,reverse);
    const auto user = session_users_.find(t.session_id);
    if (!found_session || reverse != t.session_id ||
        user == session_users_.end() || user->second != t.user_id) return;
    send_control(manager_, peer, wire::PlayerEntityBinding2Packet{t.protocol_version, t.session_id, t.user_id,
        t.auth_session_id, t.session_epoch, t.consumer_epoch, t.consumer_claim_id, t.gateway_instance_id,
        t.routing_owner_fencing_token, t.placement_id, t.zone_id, t.zone_name, t.zone_generation,
        t.admission_attempt_id, t.admission_purpose, t.transfer_id, entity});
}
GatewaySession::MetricsSnapshot GatewaySession::metrics_snapshot() const {
    const auto receipts = std::count_if(retire_retries_.begin(), retire_retries_.end(),
        [](const auto& entry) { return entry.second.receipt.has_value(); });
    return {egress_packets_, egress_bytes_, frozen_leaves_.size(), static_cast<std::size_t>(receipts)};
}
bool GatewaySession::send_targeted(const std::string& id, const std::vector<std::uint8_t>& payload) {
    if (entities_.prewarmed.contains(id)) return false;
    if (hooks_.transfers) {
        if (auto buffered = hooks_.transfers->buffer_payload(id, payload)) return *buffered;
    }
    Owner owner{};
    if (!sessions_.try_get_value(id, owner)) return false;
    ++egress_packets_;
    egress_bytes_ += payload.size();
    return current_outbox_peer(owner.peer) &&
        send_control(manager_, owner.peer, wire::TargetedPacket{id, owner.transfer_sequence, payload});
}
bool GatewaySession::send_admin_scene(const std::string& id) {
    if (!hooks_.admin_client_scene) return false;
    auto scene = hooks_.admin_client_scene();
    if (scene.find_first_not_of(" \t\n\r") == std::string::npos) return false;
    netpacket::NetDataWriter writer;
    if (!netpacket::NetPacketProcessor::write(writer, wire::NetworkPackets::Zone::AdminWorldSceneBindingPacket{
        registration_.zone_id, registration_.zone_name, scene, registration_.boot_lifecycle_id})) return false;
    return send_targeted(id, {writer.bytes().begin(), writer.bytes().end()});
}
void GatewaySession::cancel(lnl::NetPeer peer, const TransferControl::Cancel& packet) {
    if (!current_outbox_peer(peer) || !hooks_.transfers || packet.admission_attempt_id.empty()) return;
    Owner owner{};
    const bool owned = sessions_.try_get_value(packet.session_id, owner) && owner.peer == peer;
    hooks_.transfers->cancel(peer, packet, owned);
}
bool GatewaySession::send_snapshot(const std::string& id, const std::vector<std::uint8_t>& payload) {
    Owner owner{};
    if (entities_.prewarmed.contains(id) || !sessions_.try_get_value(id, owner)) return false;
    ++egress_packets_;
    egress_bytes_ += payload.size();
    if (!current_outbox_peer(owner.peer)) return false;
    // Like GatewayConnector's reused snapshot packet, borrow the payload for this synchronous send.
    const struct {
        const std::string &session_id;
        std::int32_t transfer_sequence;
        std::uint32_t snapshot_sequence;
        const std::vector<std::uint8_t> &payload;
    } packet{id, owner.transfer_sequence, ++snapshot_sequences_[id], payload};
    snapshot_writer_.clear();
    snapshot_writer_.put(wire::TargetedMovementSnapshotPacket::type_hash);
    return wire::TargetedMovementSnapshotPacket::visit_fields(
               packet, [&](auto, const auto &value) {
                   if constexpr (std::is_same_v<std::decay_t<decltype(value)>, std::vector<std::uint8_t>>)
                       return snapshot_writer_.put_bytes_with_length(value);
                   else
                       return snapshot_writer_.put(value);
               }) &&
           manager_.send(owner.peer, snapshot_writer_.bytes(), 2, lnl::DeliveryMethod::sequenced);
}
bool GatewaySession::send_event(lnl::NetPeer peer, const wire::ZoneProgressEventRequest2Packet& packet) {
    if (!current_outbox_peer(peer) || !hooks_.event_channel || !hooks_.event_channel->can_receive(peer.policy_key()) ||
        !gameshared::valid_gateway_control_packet(packet)) return false;
    netpacket::NetDataWriter writer;
    return netpacket::NetPacketProcessor::write(writer, packet) &&
        writer.bytes().size() <= gameshared::BoundedEventChannelCapacity::maximum_serialized_bytes &&
        manager_.packets_count_in_reliable_queue(peer, 3, true) < 64 &&
        manager_.send(peer, writer.bytes(), 3, lnl::DeliveryMethod::reliable_ordered);
}
bool GatewaySession::current(const SpawnRequest& request) const {
    Owner owner{};
    return request.connection && request.connection == trusted_connection(request.peer) && current_outbox_peer(request.peer) && sessions_.try_get_value(request.packet.session_id, owner) && owner.peer == request.peer && owner.generation == request.generation;
}
bool GatewaySession::bind_spawn(const SpawnRequest& request, EntityId entity) {
    if (entity.value < 0 || !current(request)) return false;
    const auto& packet = request.packet;
    int old{};
    if (entities_.sessions.try_get_value(packet.session_id,old) && old != entity.value)
        previous_entities_[old] = entity.value;
    entities_.sessions.insert_or_assign(packet.session_id, entity.value);
    entity_sessions_.insert_or_assign(entity.value,packet.session_id);
    if (packet.is_prewarm) entities_.prewarmed.add(packet.session_id);
    else entities_.prewarmed.remove(packet.session_id);
    auto user = session_users_.find(packet.session_id);
    if (user != session_users_.end() && user->second.find_first_not_of(" \t\r\n") != std::string::npos)
        send_control(manager_, request.peer, wire::PlayerEntityBindingPacket{packet.session_id, user->second, entity.value});
    return true;
}
bool GatewaySession::request_transfer(const std::string& id, const std::string& destination, bool prewarm,
        Vec3 pos, Vec3 velocity, std::optional<std::pair<int,int>> health) {
    Owner owner{};
    if (!sessions_.try_get_value(id, owner) || !current_outbox_peer(owner.peer)) return false;
    if (health) send_control(manager_, owner.peer, wire::PlayerVitalsReportPacket{id, health->first, health->second, owner.transfer_sequence});
    return send_control(manager_, owner.peer, wire::ZoneTransferRequestPacket{id, destination, prewarm,
        pos.x, pos.y, pos.z, velocity.x, velocity.y, velocity.z});
}
void GatewaySession::finish_legacy_spawn(const SpawnRequest& request) {
    if (!current(request)) return;
    const auto& id = request.packet.session_id;
    const auto it = snapshot_sequences_.find(id);
    transfer_ready(id, request.packet.transfer_sequence, it == snapshot_sequences_.end() ? 0u : it->second);
}
bool GatewaySession::transfer_ready(const std::string& id, std::int32_t sequence, std::uint32_t fence) {
    Owner owner{};
    return sessions_.try_get_value(id, owner) && current_outbox_peer(owner.peer) &&
        send_control(manager_, owner.peer, wire::TransferReadyPacket{id, sequence, fence});
}
bool GatewaySession::cancel_prewarm(const std::string& id) {
    Owner owner{};
    return sessions_.try_get_value(id, owner) && current_outbox_peer(owner.peer) &&
        send_control(manager_, owner.peer, wire::ZonePrewarmCancelPacket{id});
}
void GatewaySession::leave(lnl::NetPeer peer, const wire::ClientLeavePacket& packet) {
    if (hooks_.transfers && hooks_.transfers->leave(peer, packet.session_id)) return;
    Owner owner{};
    if (!sessions_.try_get_value(packet.session_id, owner) || owner.peer != peer) return;
    remove_player(packet);
}
void GatewaySession::remove_player(const wire::ClientLeavePacket& packet, std::optional<std::int32_t> frozen_entity) {
    if (hooks_.transfers) hooks_.transfers->clear_cooldowns(packet.session_id);
    if (!packet.is_zone_transfer && sessions_.contains_key(packet.session_id) && hooks_.before_normal_leave)
        hooks_.before_normal_leave(packet.session_id);
    sessions_.remove(packet.session_id);
    if (auto user = session_users_.find(packet.session_id); user != session_users_.end()) {
        auto mapping = sessions_by_user_.find(user->second);
        if (mapping != sessions_by_user_.end() && mapping->second == packet.session_id) sessions_by_user_.erase(mapping);
        session_users_.erase(user);
    }
    snapshot_sequences_.erase(packet.session_id);
    std::int32_t entity{};
    auto removed = frozen_entity;
    if (entities_.sessions.try_get_value(packet.session_id, entity)) removed = entity;
    if (removed) {
        entity_sessions_.remove(*removed);
        std::erase_if(previous_entities_,[id=*removed](const auto& entry){return entry.first==id || entry.second==id;});
    }
    entities_.sessions.remove(packet.session_id);
    entities_.prewarmed.remove(packet.session_id);
    if (hooks_.destroy_player) {
        std::optional<EntityId> id;
        if (removed) id = EntityId{*removed};
        hooks_.destroy_player({packet.session_id, packet.is_zone_transfer, id});
    } else if (hooks_.leave) hooks_.leave(packet.session_id, packet.is_zone_transfer);
}
}
