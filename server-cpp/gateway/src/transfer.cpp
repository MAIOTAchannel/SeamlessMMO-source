#include <seamless/gateway/transfer.hpp>
#include <seamless/gameshared/catalogs.hpp>
#include <seamless/gateway/transfer_runtime.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/recovery_validated_event.hpp>
#include <seamless/gateway/recovery.hpp>
#include <seamless/gameshared/zone_geometry.hpp>
#include <seamless/common/crypto.hpp>
#include <cmath>
#include <stdexcept>

namespace seamless::gateway {
using H = HostTransferPhase;
using P = TransferPlacementPhase;
using namespace transfer_wire;
void create_progress_transfer_placements(Ports &p, const std::shared_ptr<NormalPlacementTransport> &transport) {
    auto key = gameshared::decode_handoff_secret(p.config.handoff_secret);
    if (!key)
        throw std::runtime_error("Remote progress requires the transfer handoff credential.");
    create_progress_transfer_placements(p, transport, std::move(*key));
}
void create_progress_transfer_placements(Ports &p, const std::shared_ptr<NormalPlacementTransport> &transport,
                                        std::string key) {
    if (key.size() != 32)
        throw std::invalid_argument("A 32-byte handoff key is required.");
    auto r = std::make_shared<TransferRuntime>();
    r->key = std::move(key);
    r->submit = [transport](const PlacementRequest &request, std::stop_token token, auto now, auto complete) {
        transport->submit(request, token, now, std::move(complete));
    };
    p.transfer = std::move(r);
}
void dispose_progress_transfer_placements(Ports &p) noexcept {
    if (p.transfer) {
        p.transfer->cancellation.request_stop();
        p.transfer->submit = {};
    }
}
void register_transfer(Ports &p) {
    p.on(Start::transfer, [&p] {
        if (!p.transfer)
            throw std::logic_error("Missing remote transfer runtime");
        auto &r = *p.transfer;
        std::vector<gameshared::TransferSkillCatalogEntry> entries;
        for (const auto &s : progress_catalogs(p).skills.skills) {
            const auto maximum = std::clamp(std::ceil(s.cooldown_seconds * 1000.0), 0.0,
                                            static_cast<double>(gameshared::maximum_cooldown_milliseconds));
            entries.push_back({s.id, static_cast<std::int64_t>(maximum)});
        }
        r.skills = std::make_unique<TransferSkillCoordinator>(
            p, gameshared::TransferSkillCatalogSnapshot::create(entries).value(), r.key,
            p.config.max_placements * p.config.max_zones);
        p.has_pending_destination_transfer = [&p](std::string_view session, std::string_view transfer) {
            auto t = p.transfer->sessions.get(session);
            return t && t->placement.identity.destination.transfer_id == transfer;
        };
    });
    p.on(Start::packets, [&p] { register_transfer_receivers(p); });
    p.on(Stage::remote_transfer, [&p] {
        if (p.transfer)
            pump_transfers(p);
    });
    p.on(Stop::transient_state, [&p] {
        p.has_pending_destination_transfer = {};
        p.transfer.reset();
    });
}
bool transfer_zone_current(Ports &p, const ZoneConnection &zone) {
    return is_current_zone_registration(p, zone);
}
bool has_dedicated_remote_transfer_obligation(Ports &p, const GatewaySession &s) {
    auto t = p.transfer ? p.transfer->sessions.get(s.session_id) : nullptr;
    return t && t->session.get() == &s;
}
bool try_begin_remote_transfer(Ports &p, GatewaySession &s, const PendingJoin &j, const ZoneConnection &zone) {
    if (j.prewarm || j.recovery || !p.transfer || !p.transfer->skills || !p.transfer->submit || !s.zone_peer ||
        !s.remote_progress_consumer || !p.current_active_admission)
        return false;
    auto source = p.state.zones.retain_by_peer(*s.zone_peer);
    auto destination = p.state.zones.retain_by_peer(zone.peer);
    if (!source || destination.get() != &zone || source == destination || !transfer_zone_current(p, *source) ||
        !transfer_zone_current(p, zone))
        return false;
    auto active = p.current_active_admission(s, *source);
    if (!active) return false;
    auto &r = *p.transfer;
    if (auto existing = r.sessions.get(s.session_id))
        return existing->destination == destination;
    auto t = std::make_shared<RemoteTransfer>();
    t->session = j.session_reference.lock();
    if (!t->session)
        t->session = p.state.sessions.retain_by_id(s.session_id);
    if (t->session.get() != &s)
        return false;
    if (!transfer_combat(p, s, t->join))
        return false;
    auto frame = [](const ZoneCoordinateFrame &f) {
        return gameshared::ZoneCoordinateFrame{{f.origin_x, f.origin_y, f.origin_z}};
    };
    auto spawn = frame(j.source_frame.value_or(zone.coordinate_frame))
                     .translate_to(frame(zone.coordinate_frame), j.spawn);
    if (!spawn || !std::ranges::all_of(j.velocity, [](float v) { return std::isfinite(v); }))
        return false;
    auto &e = t->placement;
    auto &id = e.identity;
    auto &c = e.consumer = *s.remote_progress_consumer;
    id.transfer_id = common::make_guid().value();
    id.source.protocol_version = 2;
    fields(id.source) = fields(*active);
    id.destination = {2,
                      s.session_id,
                      c.user_id,
                      c.auth_session_id,
                      c.session_epoch,
                      c.consumer_epoch,
                      c.consumer_claim_id,
                      c.gateway_instance_id,
                      c.routing_owner_fencing_token,
                      common::make_guid().value(),
                      zone.zone_manager_id,
                      zone.zone_name,
                      zone.zone_generation,
                      common::make_guid().value(),
                      "Transfer",
                      id.transfer_id};
    const auto &a = id.source;
    if (a.user_id != c.user_id || a.auth_session_id != c.auth_session_id ||
        a.session_epoch != c.session_epoch || a.consumer_epoch != c.consumer_epoch ||
        a.consumer_claim_id != c.consumer_claim_id || a.gateway_instance_id != c.gateway_instance_id ||
        a.routing_owner_fencing_token != c.routing_owner_fencing_token)
        return false;
    std::string reason;
    if (!r.skills->reserve(id.source, id.destination, id.transfer_id, id.handoff_id, reason))
        return false;
    auto per_zone = std::ranges::count_if(r.retries, [&](const auto &other) {
        return other->placement.identity.destination.zone_id == id.destination.zone_id;
    });
    if (per_zone >= p.config.max_placements ||
        r.ids.size() >= static_cast<std::size_t>(p.config.max_placements * p.config.max_zones)) {
        r.skills->release(id.source, id.transfer_id, false);
        return false;
    }
    e.payload_hash = std::string(64, '0');
    t->source = source;
    t->destination = destination;
    t->retirement = common::make_guid().value();
    fields(t->join) = fields(id.destination);
    t->join.protocol_version = 2;
    std::tie(t->join.spawn_x, t->join.spawn_y, t->join.spawn_z) =
        std::tie((*spawn)[0], (*spawn)[1], (*spawn)[2]);
    std::tie(t->join.velocity_x, t->join.velocity_y, t->join.velocity_z) =
        std::tie(j.velocity[0], j.velocity[1], j.velocity[2]);
    r.ids.set(id.transfer_id, t);
    r.sessions.set(s.session_id, t);
    r.retirements.set(t->retirement, t);
    r.retries.push_back(t);
    submit_transfer_placement(p, t, PlacementOperation::prepare);
    s.is_transfer_pending = true;
    s.pending_transfer_zone_peer = zone.peer;
    s.pending_transfer_zone_id = zone.zone_id;
    s.pending_transfer_zone_name = zone.zone_name;
    s.pending_transfer_started_utc = p.clock.utc();
    return true;
}
bool try_defer_remote_transfer(Ports &p, GatewaySession &s, PeerKey peer,
                               const ZoneTransferRequestPacket &packet) {
    auto t = p.transfer ? p.transfer->sessions.get(s.session_id) : nullptr;
    if (!t || packet.is_prewarm || t->session.get() != &s || !t->activated || is_normal_disconnect_pending(p, s) ||
        (t->phase != H::Activated && t->phase != H::RetireSent && t->phase != H::ConfirmingRetirement) ||
        p.state.sessions.find_by_id(s.session_id) != &s || !s.remote_progress_consumer ||
        *s.remote_progress_consumer != t->placement.consumer ||
        s.ownership_fencing_token != t->placement.consumer.routing_owner_fencing_token || s.zone_peer != peer ||
        peer != t->destination->peer || !transfer_zone_current(p, *t->destination) ||
        !p.current_active_admission)
        return false;
    auto active = p.current_active_admission(s, *t->destination);
    if (!active || fields(*active) != fields(t->placement.identity.destination)) return false;
    if (!t->deferred)
        t->deferred = packet;
    return true;
}
void remove_transfer(Ports &p, const std::shared_ptr<RemoteTransfer> &t) {
    auto &r = *p.transfer;
    r.sessions.erase(t->session->session_id);
    r.ids.erase(t->placement.identity.transfer_id);
    r.retirements.erase(t->retirement);
    r.retries.remove(t);
    t->session->is_transfer_pending = false;
    clear_pending_transfer(*t->session);
}
bool try_accept_transfer_visit_durable(Ports &p, const ValidatedEventCompletion &c) {
    if (!p.transfer || !c.current())
        return false;
    auto t = p.transfer->ids.get(c.envelope.transfer_id);
    return t && require_transfer_owner(p, t) && t->placement.visit(c);
}
void notify_remote_transfer_authority(Ports &p, const ZoneConnection &zone) {
    if (!p.transfer || !transfer_zone_current(p, zone))
        return;
    for (const auto &[key, t] : p.transfer->ids) {
        const auto &src = t->placement.identity.source;
        if (t->phase == H::ConfirmingRetirement && src.zone_id == zone.zone_manager_id &&
            src.zone_name == zone.zone_name && src.zone_generation == zone.zone_generation) {
            t->source = p.state.zones.retain_by_peer(zone.peer);
            t->next = minimum_utc;
            t->exponent = 0;
        }
    }
}
} // namespace seamless::gateway

namespace seamless::gateway {
void disconnect_remote_transfer_client(Ports &p, const GatewaySession &s) {
    auto t = p.transfer ? p.transfer->sessions.get(s.session_id) : nullptr;
    if (!t || t->session.get() != &s)
        return;
    if (!t->disconnected_at)
        t->disconnected_at = p.clock.monotonic();
    t->deferred.reset();
    // Once DrainBegin is sent, the original placement may already be draining.
    // Finish the transfer using the retained owner, then retire its active placement.
    switch (t->phase) {
    case H::PrepareRetry:
    case H::PrepareInFlight:
        // A retryable result does not prove that a Prepared row exists. Resolve the
        // idempotent Prepare before asking Progress to cancel it.
        t->abort_requested = true;
        break;
    case H::Prepared:
    case H::HandoffSent:
        abort_transfer(p, t);
        break;
    default:
        break;
    }
}
DisconnectTransferDisposition consume_transfer_obligation_for_disconnect(Ports &p, const GatewaySession &s) {
    auto t = p.transfer ? p.transfer->sessions.get(s.session_id) : nullptr;
    if (!t || t->session.get() != &s)
        return DisconnectTransferDisposition::absent;
    t->deferred.reset();
    return t->phase == HostTransferPhase::RecoveryRequired ? DisconnectTransferDisposition::recovery_required
                                                           : DisconnectTransferDisposition::pending;
}
} // namespace seamless::gateway
