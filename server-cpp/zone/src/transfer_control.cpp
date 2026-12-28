#include <limits>
#include <seamless/zone/transfer_control.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <tuple>
namespace seamless::zone {
namespace {
gameshared::OrchestrationRequest commit_request(const TransferControl::Switch& p) {
    gameshared::OrchestrationRequest request;
    request.protocol_version = p.protocol_version;
    request.identity = transfer_identity(p);
    request.handoff_payload_hash = p.handoff_payload_hash;
    request.final_event_sequence = p.final_event_sequence;
    request.switch_input_hash = p.switch_input_hash;
    request.kind = gameshared::OrchestrationKind::commit;
    return request;
}
TransferControl::Activated activation_packet(const TransferControl::Switch& p) {
    TransferControl::Activated a;
    a.protocol_version = p.protocol_version;
    a.handoff_id = p.handoff_id;
    a.transfer_id = p.transfer_id;
    a.handoff_payload_hash = p.handoff_payload_hash;
    a.final_event_sequence = p.final_event_sequence;
    a.switch_input_hash = p.switch_input_hash;
    a.source_protocol_version = p.source_protocol_version;
    a.source_session_id = p.source_session_id;
    a.source_user_id = p.source_user_id;
    a.source_auth_session_id = p.source_auth_session_id;
    a.source_session_epoch = p.source_session_epoch;
    a.source_consumer_epoch = p.source_consumer_epoch;
    a.source_consumer_claim_id = p.source_consumer_claim_id;
    a.source_gateway_instance_id = p.source_gateway_instance_id;
    a.source_routing_owner_fencing_token = p.source_routing_owner_fencing_token;
    a.source_placement_id = p.source_placement_id;
    a.source_zone_id = p.source_zone_id;
    a.source_zone_name = p.source_zone_name;
    a.source_zone_generation = p.source_zone_generation;
    a.source_admission_attempt_id = p.source_admission_attempt_id;
    a.source_admission_purpose = p.source_admission_purpose;
    a.source_transfer_id = p.source_transfer_id;
    a.destination_protocol_version = p.destination_protocol_version;
    a.destination_session_id = p.destination_session_id;
    a.destination_user_id = p.destination_user_id;
    a.destination_auth_session_id = p.destination_auth_session_id;
    a.destination_session_epoch = p.destination_session_epoch;
    a.destination_consumer_epoch = p.destination_consumer_epoch;
    a.destination_consumer_claim_id = p.destination_consumer_claim_id;
    a.destination_gateway_instance_id = p.destination_gateway_instance_id;
    a.destination_routing_owner_fencing_token = p.destination_routing_owner_fencing_token;
    a.destination_placement_id = p.destination_placement_id;
    a.destination_zone_id = p.destination_zone_id;
    a.destination_zone_name = p.destination_zone_name;
    a.destination_zone_generation = p.destination_zone_generation;
    a.destination_admission_attempt_id = p.destination_admission_attempt_id;
    a.destination_admission_purpose = p.destination_admission_purpose;
    a.destination_transfer_id = p.destination_transfer_id;
    return a;
}
bool finite(Vec3 v) { return std::isfinite(v.x) && std::isfinite(v.y) && std::isfinite(v.z); }
auto motion(const TransferControl::Join& p) {
    return std::tie(p.spawn_x, p.spawn_y, p.spawn_z, p.velocity_x, p.velocity_y, p.velocity_z,
                    p.current_health, p.max_health, p.attack);
}
}
std::optional<bool> NormalCloseControl::bind(const Begin& begin, Peer peer) {
    auto it = entries_.find(begin.placement_id);
    if (it == entries_.end()) {
        if (entries_.size() >= maximum_) return {};
        entries_.emplace(begin.placement_id, Entry{begin, peer, {}});
        order_.push_back(begin.placement_id);
        return true;
    }
    auto& e = it->second;
    if (outbox_tuple(e.begin) != outbox_tuple(begin) || e.begin.retirement_id != begin.retirement_id) return {};
    const bool changed = e.peer != peer;
    e.peer = peer;
    return changed;
}
void NormalCloseControl::schedule(const Ready& ready, std::optional<Peer> peer, std::int64_t now, bool reset) {
    auto it = entries_.find(ready.placement_id);
    if (it == entries_.end()) return;
    auto& e = it->second;
    if (outbox_tuple(e.begin) != outbox_tuple(ready) || e.begin.retirement_id != ready.retirement_id) return;
    e.ready = ready;
    if (peer) e.peer = peer;
    if (reset) { e.next = now; e.exponent = 0; }
}
void NormalCloseControl::disconnected(Peer peer) {
    for (auto& item : entries_) if (item.second.peer == peer) item.second.peer.reset();
}
void NormalCloseControl::retire(const std::string& placement) {
    entries_.erase(placement);
    std::erase(order_, placement);
}
void NormalCloseControl::pump(std::int64_t now, const std::function<bool(Peer, const std::string&)>& owns,
                             const std::function<bool(Peer, const Ready&)>& send) {
    constexpr std::size_t max_ready_per_frame = 32;
    std::size_t sent = 0;
    for (auto n = order_.size(); n > 0 && sent < max_ready_per_frame; --n) {
        auto id = std::move(order_.front());
        order_.pop_front();
        order_.push_back(id);
        auto& e = entries_.at(id);
        if (e.next > now || !e.ready) continue;
        if (!e.peer || !owns(*e.peer, e.begin.session_id)) {
            e.peer.reset();
            e.next = now + 1000000;
            continue;
        }
        if (!send(*e.peer, *e.ready)) continue;
        ++sent;
        e.next = now + std::min<std::int64_t>(1000000LL << e.exponent, 20000000LL);
        e.exponent = std::min(5u, e.exponent + 1);
    }
}
TransferControl::TransferControl(AdmissionCoordinator& coordinator, std::size_t maximum,
        std::string key, gameshared::TransferSkillCatalogSnapshot catalog, std::function<std::int64_t()> monotonic_ms)
    : coordinator_(coordinator), maximum_(std::max(std::size_t{1}, maximum)),
      key_(std::move(key)), catalog_(std::move(catalog)),
      ledger_(static_cast<std::int32_t>(maximum_), catalog_), monotonic_ms_(std::move(monotonic_ms)) {
    if (!monotonic_ms_) monotonic_ms_ = [] {
        return std::chrono::duration_cast<std::chrono::milliseconds>(
            std::chrono::steady_clock::now().time_since_epoch()).count();
    };
}
void TransferControl::remove_ready(const std::string& id) {
    std::erase(ready_order_, id);
    std::erase(prepared_order_, id);
}
bool TransferControl::room() const {
    return early_.count() < maximum_ && coordinator_.reserved_count() < maximum_ - early_.count();
}
bool TransferControl::join(Peer peer, const Join& p) {
    Pending pending{};
    const auto identity = outbox_tuple(p);
    if (pending_.try_get_value(p.session_id, pending)) {
        if (p.admission_purpose != "Transfer" || pending.peer || pending.handoff || pending.ready ||
            outbox_tuple(pending.packet) != identity || motion(pending.packet) != motion(p)) return false;
        pending.peer = peer;
        pending_.insert_or_assign(p.session_id, std::move(pending));
        return true;
    }
    if (!coordinator_.ordinary_admission_open() || !gameshared::valid_admission_tuple(identity)) return false;
    for (const auto& entry : negative_) if (entry.second.packet.session_id == p.session_id) return false;
    std::optional<Early> matching;
    for (const auto& [id, early] : early_) {
        if (id != p.admission_attempt_id && early.tuple.session_id != p.session_id) continue;
        if (matching || p.admission_purpose != "Transfer" || early.peer != peer || early.tuple != identity) return false;
        matching = early;
    }
    if ((!matching && !room()) || !coordinator_.try_begin(p)) return false;
    pending = {peer, p, {}};
    if (matching) {
        if (!coordinator_.authorize(identity, matching->packet, connection(peer))) {
            coordinator_.cancel(p, "TransferHandoffAuthorizationRejected");
            return false;
        }
        early_.remove(p.admission_attempt_id);
        pending.handoff = matching->packet;
    }
    pending_.add(p.session_id, std::move(pending));
    return true;
}
bool TransferControl::send_import_ack(Peer peer, const Handoff& packet,
        const gameshared::ZoneTransferAdmissionTuple& destination, const Send& send) {
    if (!coordinator_.current_prepared(destination)) return false;
    auto payload = gameshared::decode_handoff_base64(packet.payload_base64);
    if (!payload) return false;
    auto ack = ledger_.try_import(*payload, packet.payload_hash, destination.gateway_instance_id, destination, monotonic_ms_());
    if (!ack) return false;
    netpacket::packets::ZoneTransferSkillHandoffAck2Packet reply;
    reply.protocol_version = 2;
    reply.handoff_id = payload->handoff_id;
    reply.transfer_id = payload->transfer_id;
    reply.payload_base64 = packet.payload_base64;
    reply.payload_hash = packet.payload_hash;
    reply.acknowledgement = *ack;
    return send(peer, reply);
}
bool TransferControl::abort_import(std::string_view handoff_id, std::string_view hash,
        const gameshared::ZoneTransferAdmissionTuple& destination) {
    return ledger_.try_abort(handoff_id, hash, destination);
}
bool TransferControl::release_retired_destination(const gameshared::ZoneTransferAdmissionTuple& destination) {
    Pending prepared{};
    if (pending_.try_get_value(destination.session_id, prepared) && prepared.prepared && outbox_tuple(prepared.packet) == destination) {
        if (!prepared.spawning) coordinator_.cancel(prepared.packet, "SourceRetired");
        else if (!prepared.activated) coordinator_.abandon(prepared.packet);
        remove_ready(destination.session_id);
        pending_.remove(destination.session_id);
    }
    return ledger_.try_release_retired_destination(destination);
}
bool TransferControl::handoff(Peer peer, const Handoff& p, std::string_view zone, std::int64_t generation, const Send& send,
        const std::function<bool(const std::string&)>& session_active) {
    if (!gameshared::valid_gateway_control_packet(p)) return false;
    auto payload = gameshared::decode_handoff_base64(p.payload_base64);
    if (!payload || !gameshared::validate_handoff(*payload, &catalog_).empty() ||
        gameshared::handoff_hash(*payload) != p.payload_hash || !gameshared::verify_handoff(*payload,p.mac,key_))
        return false;
    const auto& destination = payload->destination;
    if (destination.zone_id != zone || destination.zone_generation != generation || destination.admission_purpose != "Transfer") return false;
    Pending pending{};
    if (pending_.try_get_value(destination.session_id, pending)) {
        if (pending.peer != peer || outbox_tuple(pending.packet) != destination) return false;
        if (pending.queued && pending.prepared && pending.handoff &&
            pending.handoff->payload_hash == p.payload_hash)
            return send_import_ack(peer, p, destination, send);
        if (pending.handoff ||
            !coordinator_.authorize(destination, p, connection(peer))) return false;
        pending.handoff = p;
        pending_.insert_or_assign(destination.session_id, std::move(pending));
        return true;
    }
    if ((session_active && session_active(destination.session_id)) || !coordinator_.ordinary_admission_open()) return false;
    Early early{};
    if (early_.try_get_value(destination.admission_attempt_id, early)) {
        if (early.tuple != destination || early.packet.payload_base64 != p.payload_base64 ||
            early.packet.payload_hash != p.payload_hash || !common::fixed_time_equal(early.packet.mac, p.mac) ||
            (early.peer && early.peer != peer)) return false;
        early.peer = peer;
        early_.insert_or_assign(destination.admission_attempt_id, std::move(early));
        return true;
    }
    if (!room()) return false;
    early_.add(destination.admission_attempt_id, {peer, destination, p});
    return true;
}
void TransferControl::cancel(Peer peer, const Cancel& p, bool current_session_owner) {
    Negative negative{};
    if (negative_.try_get_value(p.admission_attempt_id, negative) && outbox_tuple(negative.packet) == outbox_tuple(p)) {
        negative_.remove(p.admission_attempt_id);
        return;
    }
    Early early{};
    if (early_.try_get_value(p.admission_attempt_id, early)) {
        if (early.peer == peer && early.tuple == outbox_tuple(p)) early_.remove(p.admission_attempt_id);
        return;
    }
    Pending pending{};
    if (pending_.try_get_value(p.session_id, pending) && pending.peer == peer && outbox_tuple(pending.packet) == outbox_tuple(p)) {

        if (!pending.spawning) coordinator_.cancel(pending.packet, "GatewayCancelled");
        else if (!pending.activated) coordinator_.abandon(pending.packet);
        remove_ready(p.session_id);
        pending_.remove(p.session_id);
        return;
    }
    if (current_session_owner) coordinator_.cancel(outbox_packet<Join>(outbox_tuple(p)), "GatewayCancelled");
}
void TransferControl::disconnected(Peer peer) {
    const auto disconnected_connection = connection(peer);
    peers_.remove(peer);
    connections_.erase(peer);
    const auto early_keys = early_.keys();
    std::vector<std::string> ids;
    for (const auto& id : early_keys) if (early_.at(id).peer == peer) ids.push_back(id);
    for (const auto& id : ids) {
        const auto& previous = early_.at(id);
        early_.insert_or_assign(id, Early{std::nullopt, previous.tuple, previous.packet});
    }
    ids.clear();
    for (const auto& [id, pending] : pending_) if (pending.peer == peer) ids.push_back(id);
    for (const auto& id : ids) {
        auto pending = pending_.at(id);
        if (pending.packet.admission_purpose == "Transfer" && !pending.handoff && !pending.ready) {
            pending.peer.reset();
            pending_.insert_or_assign(id, std::move(pending));
        } else {
            if (!pending.prepared && pending.committed && !pending.spawning &&
                coordinator_.detach_committed(pending.packet, disconnected_connection)) {
                pending.peer.reset();
                pending_.insert_or_assign(id, std::move(pending));
                continue;
            }
    
            if (!pending.activated) {
                if (pending.spawning) coordinator_.abandon(pending.packet);
                else coordinator_.cancel(pending.packet, "GatewayDisconnected");
            }
            remove_ready(id);
            pending_.remove(id);
        }
    }
}
OutboxConnection TransferControl::connection(Peer peer) const {
    auto entry = connections_.find(peer);
    return entry == connections_.end() ? nullptr : entry->second;
}
void TransferControl::authenticated(Peer peer, OutboxConnection capability) {
    if (!capability || !capability->current()) return;
    connections_.insert_or_assign(peer, std::move(capability));
    peers_.add(peer);
    std::vector<std::string> attempts;
    for (auto& [attempt, retry] : negative_) attempts.push_back(attempt);
    for (const auto& attempt : attempts) {
        auto retry = negative_.at(attempt);
        retry.next = 0;
        retry.exponent = 0;
        negative_.insert_or_assign(attempt, std::move(retry));
    }
}
}
namespace seamless::zone {
bool TransferControl::leave(Peer peer, const std::string& id) {
    Pending p{};
    if (!pending_.try_get_value(id, p) || p.peer != peer) return false;
    if (p.gameplay_active) {
        if (!p.activated) coordinator_.abandon(p.packet);
        remove_ready(id);
        pending_.remove(id);
        return false;
    }
    if (p.packet.admission_purpose == "Transfer" && !p.handoff && !p.ready) return true;

    if (p.spawning) coordinator_.abandon(p.packet);
    else coordinator_.cancel(p.packet, "ClientLeave");
    pending_.remove(id);
    remove_ready(id);
    return true;
}
void TransferControl::commit(Peer peer, const Committed& packet, const Send& send) {
    if (packet.admission_purpose == "Transfer") return;
    Pending p{};
    const bool matches = pending_.try_get_value(packet.session_id, p) && outbox_tuple(p.packet) == outbox_tuple(packet);
    if (matches && !p.peer && p.committed) {
        if (coordinator_.rebind_committed(packet, connection(peer))) {
            p.peer = peer;
            pending_.insert_or_assign(packet.session_id, std::move(p));
        }
        return;
    }
    if (matches && p.peer != peer) return;
    std::optional<Receipt> receipt;
    if (!coordinator_.commit(packet, connection(peer), receipt)) return;
    if (receipt) send(peer, *receipt);
    else if (matches) {
        p.committed = true;
        pending_.insert_or_assign(packet.session_id, std::move(p));
    }
}
void TransferControl::commit_transfer(Peer peer, const Switch& packet, float unscaled, const Send& send, const TransferCompletion& completed) {
    auto request = commit_request(packet);
    if (!gameshared::verify_orchestration(request, packet.mac, key_)) return;
    const auto& destination = request.identity.destination;
    Pending p{};
    if (!pending_.try_get_value(destination.session_id, p) || p.peer != peer || !p.prepared ||
        !p.handoff || outbox_tuple(p.packet) != destination || p.handoff->payload_hash != request.handoff_payload_hash) return;
    if (p.transfer_commit) {
        if (!common::fixed_time_equal(packet.mac, p.transfer_commit->mac)) return;
        if (p.activated) send(peer, *p.activated);
        else if (p.gameplay_active) finish_transfer(peer, p, send, completed);
        return;
    }
    auto imported = ledger_.try_get_for_activation(packet.handoff_id, packet.handoff_payload_hash, destination, monotonic_ms_());
    if (!imported || !coordinator_.current_prepared(destination) || !coordinator_.commit_prepared(request, connection(peer))) return;
    p.cooldowns = std::move(imported->cooldowns);
    p.imported_ms = imported->imported_monotonic_milliseconds;
    p.transfer_commit = packet;
    p.received_unscaled = unscaled;
    p.committed = true;
    pending_.insert_or_assign(destination.session_id, std::move(p));
}
// GatewayConnector.cs:3031-3047. Both ends of the comparison use the import ledger clock.
std::optional<TransferControl::Deadlines> TransferControl::build_deadlines(
        std::span<const gameshared::ZoneTransferSkillCooldown> cooldowns, std::int64_t imported_ms) {
    if (imported_ms < 0) return std::nullopt;
    Deadlines result;
    constexpr auto maximum = std::numeric_limits<std::int64_t>::max();
    for (const auto& [skill, remaining] : cooldowns) {
        if (skill.empty() || remaining < 0) return std::nullopt;
        const auto deadline = remaining > maximum - imported_ms ? maximum : imported_ms + remaining;
        if (!result.emplace(skill, deadline).second) return std::nullopt;
    }
    return result;
}
bool TransferControl::cooldown_elapsed(SessionDeadlines& by_session, const std::string& session,
                                       const std::string& skill, std::int64_t now_ms) {
    auto found = by_session.find(session);
    if (found == by_session.end()) return true;
    auto& skills = found->second;
    auto deadline = skills.find(skill);
    if (deadline == skills.end()) return true;
    if (now_ms < deadline->second) return false;
    skills.erase(deadline);
    if (skills.empty()) by_session.erase(found);
    return true;
}
void TransferControl::TransferSpawn::catch_up(float now, const std::function<void(float,float,bool,float)>& move) const {
    const float elapsed = received_unscaled > 0.f ? std::max(0.f, now - received_unscaled) : 0.f;
    const float catch_up = std::isfinite(packet.catch_up_seconds) ? std::max(0.f, packet.catch_up_seconds) : 0.f;
    float remaining = std::clamp(catch_up + elapsed, 0.f, 0.5f);
    const bool input = packet.has_input_state && std::isfinite(packet.input_x) && std::isfinite(packet.input_y);
    if (remaining <= 0.001f || (!input && dot(velocity, velocity) <= 0.0001f)) return;
    while (remaining > 0.0001f) {
        const float dt = std::min(1.f / 60.f, remaining);
        move(input ? packet.input_x : 0.f, input ? packet.input_y : 0.f, input && packet.is_sprinting, dt);
        remaining -= dt;
    }
}
void TransferControl::pump(std::int64_t now, const Current& current, const Send& send,
        const std::function<void(Peer, const Join&)>& spawn,
        const std::function<void(TransferSpawn)>& spawn_transfer) {
    while (auto result = coordinator_.dequeue_result()) {
        Pending p{};
        if (!pending_.try_get_value(result->session_id, p) || p.spawning || outbox_tuple(p.packet) != outbox_tuple(*result)) continue;
        if (result->outcome != "Ready") {
            if (result->admission_purpose == "Transfer") {
                if (p.committed || coordinator_.reserved_count() + early_.count() > maximum_) continue;
                negative_.try_add(result->admission_attempt_id, {p.peer, *result, now, 0});
            }
            coordinator_.cancel(p.packet, result->outcome);
            pending_.remove(result->session_id);
            remove_ready(result->session_id);
            continue;
        }
        if (!p.ready) (p.packet.admission_purpose == "Transfer" ? prepared_order_ : ready_order_).push_back(result->session_id);
        p.ready = *result;
        p.next = now;
        pending_.insert_or_assign(result->session_id, std::move(p));
    }
    auto flush_ready = [&](std::vector<std::string>& order, bool rotate) {
    const auto turn = order;
    bool attempted = false;
    for (const auto& id : turn) {
        Pending p{};
        if (!pending_.try_get_value(id, p) || !p.ready || !p.peer || !current(*p.peer) || p.next > now) continue;
        const bool transfer = p.packet.admission_purpose == "Transfer";
        bool ready = p.ready->outcome == "Ready";
        if (ready && !p.queued && !p.prepared && !coordinator_.can_publish(*p.ready)) continue;
        if (ready && transfer && !p.prepared) {
            if (!p.handoff) continue;
            if (!coordinator_.retain_prepared_ready(*p.ready)) {
                coordinator_.cancel(p.packet, "TransferReadyRejected");
                pending_.remove(id);
                remove_ready(id);
                continue;
            }
            p.prepared = true;
        }
        attempted = true;
        if (send(*p.peer, *p.ready) && ready && !p.queued) {
            p.queued = coordinator_.mark_ready(*p.ready);
            if (transfer && !p.queued) {
                coordinator_.cancel(p.packet, "ReadyStateInvalid");
                pending_.remove(id);
                remove_ready(id);
                continue;
            }
            if (p.queued && !transfer) remove_ready(id);
            if (p.queued && transfer) {
                send_import_ack(*p.peer, *p.handoff, outbox_tuple(p.packet), send);
            }
        }
        p.next = now + std::min<std::int64_t>(1000000LL << p.exponent, 20000000LL);
        p.exponent = std::min(5, p.exponent + 1);
        pending_.insert_or_assign(id, std::move(p));
    }
    if (rotate && attempted && order.size() > 1) std::rotate(order.begin(), order.begin() + 1, order.end());
    };
    flush_ready(ready_order_, false);
    flush_ready(prepared_order_, true);
    std::vector<std::string> due;
    for (const auto& [attempt, retry] : negative_) if (retry.next <= now) due.push_back(attempt);
    for (const auto& attempt : due) {
        auto retry = negative_.at(attempt);
        if (!retry.peer || !current(*retry.peer)) {
            retry.peer.reset();
            for (const auto& peer : peers_) if (current(peer)) { retry.peer = peer; break; }
        }
        if (retry.peer) send(*retry.peer, retry.packet);
        retry.next = now + std::min<std::int64_t>(1000000LL << retry.exponent, 20000000LL);
        retry.exponent = std::min(5, retry.exponent + 1);
        negative_.insert_or_assign(attempt, std::move(retry));
    }
    while (auto activation = coordinator_.dequeue_activation()) {
        const auto& join = activation->join;
        Pending p{};
        if (!pending_.try_get_value(join.session_id, p) ||
            p.spawning || !p.queued || !p.committed || !p.peer || !current(*p.peer) ||
            outbox_tuple(join) != outbox_tuple(p.packet) || motion(join) != motion(p.packet)) continue;
        p.spawning = true;
        pending_.insert_or_assign(join.session_id, p);
        if (join.admission_purpose == "Initial") spawn(*p.peer, p.packet);
        else if (spawn_transfer && p.transfer_commit) {
            const auto& commit = *p.transfer_commit;
            Vec3 position{commit.spawn_x, commit.spawn_y, commit.spawn_z};
            Vec3 velocity{commit.velocity_x, commit.velocity_y, commit.velocity_z};
            if (!commit.has_motion_state || !finite(position) || !finite(velocity)) {
                position = {join.spawn_x, join.spawn_y, join.spawn_z};
                velocity = {join.velocity_x, join.velocity_y, join.velocity_z};
            }
            spawn_transfer({*p.peer, p.packet, commit, position, velocity, p.received_unscaled,
                p.imported_ms, p.cooldowns});
        } else complete_spawn(*p.peer, join, false, send);
    }
}
std::optional<bool> TransferControl::buffer_payload(const std::string& id, const std::vector<std::uint8_t>& bytes) {
    Pending p{};
    if (!pending_.try_get_value(id, p) || !p.spawning || p.packet.admission_purpose != "Initial") return {};
    std::size_t held{};
    for (const auto& payload : p.buffered) held += payload.size();
    if (p.buffered.size() >= 32 || bytes.size() > 1024 * 1024 - held) {
        coordinator_.cancel(p.packet, "AdmissionBufferOverflow");
        return false;
    }
    p.buffered.push_back(bytes);
    pending_.insert_or_assign(id, std::move(p));
    return true;
}
void TransferControl::revoke_for_destroy() {
    // GatewayConnector.cs:906-915,3070-3078. Abort pending attempts before prepared transfers.
    for (bool prepared : {false, true}) {
        std::vector<std::string> ids;
        for (const auto& [id, state] : pending_)
            if (state.prepared == prepared) ids.push_back(id);
        for (const auto& id : ids) {
            const auto state = pending_.at(id);
            pending_.remove(id);
            remove_ready(id);
            if (!state.spawning) coordinator_.cancel(state.packet, "ConnectorDestroyed");
            else if (!state.activated) coordinator_.abandon(state.packet);
        }
    }
    deadlines_.clear();
    early_.clear();
    negative_.clear();
}
void TransferControl::abort_pending_for_shutdown() {
    // Prepared destinations have already left the C# pending-initial dictionary.
    std::vector<std::string> pending;
    for (const auto& [id, join] : pending_)
        if (!join.prepared) pending.push_back(id);
    for (const auto& id : pending) {
        remove_ready(id);
        pending_.remove(id);
    }
}
bool TransferControl::complete_spawn(Peer peer, const Join& join, bool success, const Send& send, const FlushPayload& flush, const TransferCompletion& completed) {
    Pending p{};
    if (!pending_.try_get_value(join.session_id, p) || !p.spawning || p.gameplay_active || p.peer != peer ||
        outbox_tuple(p.packet) != outbox_tuple(join) || motion(p.packet) != motion(join)) return false;
    std::optional<Deadlines> deadlines;
    if (success && p.transfer_commit) {
        deadlines = build_deadlines(p.cooldowns, p.imported_ms);
        success = deadlines.has_value();
    }
    Receipt receipt;
    if (success) {
        for (const auto& payload : p.buffered) {
            if (!flush || !flush(peer, join.session_id, payload)) {
                success = false;
                break;
            }
        }
    }
    if (success && p.transfer_commit) {
        deadlines_.insert_or_assign(join.session_id, std::move(*deadlines));
        p.gameplay_active = true;
        pending_.insert_or_assign(join.session_id, p);
        return finish_transfer(peer, p, send, completed);
    }
    if (!success || !coordinator_.complete(join, receipt)) {
        coordinator_.abandon(join);
        pending_.remove(join.session_id);
        return false;
    }
    pending_.remove(join.session_id);
    send(peer, receipt);
    return true;
}
std::vector<std::pair<TransferControl::Peer, TransferControl::Switch>> TransferControl::unfinished_activations() const {
    std::vector<std::pair<Peer, Switch>> result;
    for (const auto& [id, state] : pending_)
        if (state.gameplay_active && state.transfer_commit && !state.activated && state.peer)
            result.emplace_back(*state.peer, *state.transfer_commit);
    return result;
}
bool TransferControl::finish_transfer(Peer peer, Pending& p, const Send& send, const TransferCompletion& completed) {
    // GatewayConnector.cs:2740-2757. A busy journal keeps the actor and waits for the exact commit replay.
    const Join join = p.packet;
    if (!coordinator_.submit_visit(join)) return true;
    auto request = commit_request(*p.transfer_commit);
    request.kind = gameshared::OrchestrationKind::activated;
    request.receipt_id = common::make_guid();
    auto mac = gameshared::sign_orchestration(request, key_);
    Receipt ignored{};
    if (!mac || !request.receipt_id || !coordinator_.complete(join, ignored)) {
        coordinator_.abandon(join);
        remove_ready(join.session_id);
        pending_.remove(join.session_id);
        clear_cooldowns(join.session_id);
        if (completed) completed(peer, join, false);
        return false;
    }
    auto activated = activation_packet(*p.transfer_commit);
    activated.activation_receipt_id = *request.receipt_id;
    activated.mac = *mac;
    p.activated = activated;
    pending_.insert_or_assign(join.session_id, p);
    remove_ready(join.session_id);
    if (completed) completed(peer, join, true);
    send(peer, activated);
    return true;
}

}
