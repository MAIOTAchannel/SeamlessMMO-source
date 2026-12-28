#include <algorithm>
#include <seamless/common/auth_token.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/zone/outbox_event_sender.hpp>

namespace seamless::zone {
namespace {
bool current(const OutboxConnection &peer, const PlacementTuple &join) {
    try {
        return peer && peer->current(&join);
    } catch (...) {
        return false;
    }
}
std::string hash_hex(std::string_view bytes) {
    constexpr char hex[] = "0123456789abcdef";
    std::string result;
    for (unsigned char b : journal_sha256(bytes)) {
        result += hex[b >> 4];
        result += hex[b & 15];
    }
    return result;
}
} // namespace
OutboxEventSender::Validation OutboxEventSender::packet_validation() {
    return {[](const Request &request) { return gameshared::valid_gateway_control_packet(request); },
            gameshared::acknowledgable_zone_progress_event};
}
OutboxEventSender::OutboxEventSender(PlacementOutboxRuntime &runtime, OutboxLifecycleRegistry &registry,
                                     Transport transport, Validation validation, std::size_t maximum,
                                     std::function<std::int64_t()> clock, std::function<std::string()> uuid)
    : runtime_(runtime), registry_(registry), transport_(std::move(transport)),
      validation_(std::move(validation)), maximum_(maximum), now_(std::move(clock)), uuid_(std::move(uuid)) {
    if (!maximum_ || !now_ || !uuid_ || !transport_.send || !transport_.capacity || !validation_.valid ||
        !validation_.acknowledgable)
        throw std::invalid_argument("incomplete outbox sender configuration");
}
bool OutboxEventSender::attach(OutboxConnection p) {
    if (!lifetime_ || !p || peers_.size() >= maximum_ || std::ranges::find(peers_, p) != peers_.end())
        return false;
    peers_.push_back(std::move(p));
    return true;
}
void OutboxEventSender::disconnect(const OutboxConnection &p) {
    std::erase(peers_, p);
    for (auto f : flights_.values())
        if (f->peer == p) {
            f->peer.reset();
            if (f->state == State::awaiting)
                f->next = now_();
        }
}
void OutboxEventSender::stop() { lifetime_.reset(); }
void OutboxEventSender::submitted(std::string_view placement) {
    for (auto f : flights_.values())
        if (f->state == State::idle && f->lifecycle.identity.placement_id == placement)
            f->next = now_();
}
bool OutboxEventSender::retire(const PlacementTuple &t) {
    Handle f;
    if (!flights_.try_get_value(t.admission_attempt_id, f))
        return true;
    if (f->lifecycle.join != t || !flights_.remove(t.admission_attempt_id))
        return false;
    // A still-active registry entry must be rediscovered on the next pump.
    reconciled_revision_.reset();
    flight_order_.clear();
    return true;
}
bool OutboxEventSender::valid(const Flight &f, const LeaseProof &p) const {
    auto &a = f.lifecycle.identity;
    auto &b = p.identity;
    return p.mode == LeaseMode::active && p.token > 0 && !p.holder.empty() && !p.request.empty() &&
           p.expiry_ms > now_() && a.zone_id == b.zone && a.zone_generation == b.generation &&
           a.user_id == b.user && a.session_epoch == b.epoch && a.placement_id == b.placement;
}
void OutboxEventSender::pump() {
    if (!lifetime_)
        return;
    if (auto snapshot = registry_.snapshot_if_changed(reconciled_revision_)) {
        for (auto &active : snapshot->entries) {
            const auto &id = active.join.admission_attempt_id;
            if (flights_.contains_key(id))
                continue;
            auto f = std::make_shared<Flight>();
            f->lifecycle = std::move(active);
            flights_.add(f->lifecycle.join.admission_attempt_id, f);
        }
        flight_order_.clear();
        flight_order_.reserve(flights_.count());
        for (const auto &f : flights_.values())
            flight_order_.push_back(f);
        reconciled_revision_ = snapshot->revision;
    }
    const auto count = flight_order_.size();
    constexpr std::size_t max_actions_per_frame = 16;
    std::size_t actions = 0;
    for (std::size_t scanned = 0; scanned < count && actions < max_actions_per_frame; ++scanned) {
        const auto f = flight_order_[cursor_ % count];
        cursor_ = (cursor_ + 1) % count;
        if ((f->state != State::idle && f->state != State::awaiting) ||
            f->next > now_() || !runtime_.can_pump_event_sender(f->lifecycle.identity.placement_id))
            continue;
        ++actions;
        bool accepted;
        if (f->state == State::idle)
            accepted = read(f);
        else if (f->terminal)
            accepted = acknowledge(f);
        else if (f->proof.expiry_ms - now_() < 5000)
            accepted = refresh(f);
        else
            accepted = send(f);
        if (!accepted)
            break;
    }
}
bool OutboxEventSender::read(const Handle &f) {
    auto value = std::make_shared<std::optional<std::pair<JournalEntry, LeaseProof>>>();
    f->state = State::reading;
    if (!runtime_.post(
            f->lifecycle.identity.placement_id, [value](auto &s) { *value = s.journal->transport_read(); },
            [this, f, value, life = std::weak_ptr(lifetime_)](const auto &c) {
                if (life.expired())
                    return;
                if (!c.success) {
                    f->state = State::faulted;
                    return;
                }
                if (!*value) {
                    f->state = State::idle;
                    f->next = now_() + 5000;
                    return;
                }
                auto &[entry, proof] = **value;
                if (!valid(*f, proof) || entry.bytes.empty()) {
                    f->state = State::faulted;
                    return;
                }
                try {
                    f->attempt = uuid_();
                } catch (...) {
                    f->state = State::faulted;
                    return;
                }
                if (!common::is_guid_d(f->attempt) || f->attempt == common::empty_guid) {
                    f->state = State::faulted;
                    return;
                }
                f->entry = std::move(entry);
                f->digest = hash_hex(f->entry.bytes);
                f->proof = std::move(proof);
                f->state = State::awaiting;
                f->next = now_();
                f->retries = 0;
            })) {
        f->state = State::idle;
        f->next = now_() + 5000;
        return false;
    }
    return true;
}
bool OutboxEventSender::refresh(const Handle &f) {
    auto retry = [this, f] {
        f->next = now_() + std::min(2000U, 100U << f->retries);
        f->retries = std::min(5U, f->retries + 1);
        f->state = State::awaiting;
    };
    auto proof = std::make_shared<std::optional<LeaseProof>>();
    f->state = State::refreshing;
    if (!runtime_.post(
            f->lifecycle.identity.placement_id,
            [proof](auto &s) { *proof = s.refresh_transport_proof(); },
            [this, f, proof, retry, life = std::weak_ptr(lifetime_)](const auto &c) {
                if (life.expired())
                    return;
                if (!c.success) {
                    f->state = State::faulted;
                    return;
                }
                if (!*proof) {
                    retry();
                    return;
                }
                auto &p = proof->value();
                if (!valid(*f, p) || p.expiry_ms <= f->proof.expiry_ms || p.token != f->proof.token ||
                    p.request != f->proof.request || p.holder != f->proof.holder) {
                    f->state = State::faulted;
                    return;
                }
                f->proof = p;
                f->state = State::awaiting;
                f->next = now_();
                f->retries = 0;
            })) {
        retry();
        return false;
    }
    return true;
}
bool OutboxEventSender::send(const Handle &f) {
    f->next = now_() + 5000;
    for (std::size_t i = 0; i < peers_.size(); i++) {
        auto index = (peer_cursor_ + i) % peers_.size();
        auto p = peers_[index];
        if (!current(p, f->lifecycle.join))
            continue;
        peer_cursor_ = (index + 1) % peers_.size();
        try {
            if (!transport_.capacity(p))
                return false;
        } catch (...) {
            return true; // Only this event waits for its retry. The rest of the batch continues.
        }
        Request r;
        auto &proof = f->proof;
        auto &id = proof.identity;
        r.protocol_version = 2;
        r.attempt_id = f->attempt;
        r.holder_id = proof.holder;
        r.request_id = proof.request;
        r.zone_id = id.zone;
        r.runtime_generation = id.generation;
        r.user_id = id.user;
        r.session_epoch = id.epoch;
        r.placement_id = id.placement;
        r.mode = "Active";
        r.fencing_token = proof.token;
        r.expires_unix_milliseconds = proof.expiry_ms;
        r.saved_bytes.assign(f->entry.bytes.begin(), f->entry.bytes.end());
        if (!validation_.valid(r)) {
            f->state = State::faulted;
            return true;
        }
        try {
            if (transport_.send(p, r)) {
                f->peer = p;
                return true;
            }
        } catch (...) {
            return true;
        }
        return false;
    }
    return true;
}
bool OutboxEventSender::receive(const OutboxConnection &p, const Terminal &t) {
    if (!lifetime_ || !p || t.attempt_id.empty() || !validation_.acknowledgable(t))
        return false;
    for (auto f : flights_.values()) {
        if (f->attempt != t.attempt_id)
            continue;
        auto &e = f->entry.event;
        auto &id = f->lifecycle.identity;
        if (f->state != State::awaiting || p != f->peer || !current(p, f->lifecycle.join) ||
            t.runtime_generation != id.zone_generation || t.fencing_token != f->proof.token ||
            t.placement_id != id.placement_id || t.event_id != e.event_id ||
            t.event_sequence != e.event_sequence || t.saved_bytes_sha256 != f->digest ||
            t.event_kind !=
                (e.kind == gameshared::ZoneProgressEventKind::enemy_killed ? "EnemyKilled" : "ZoneVisited"))
            return false;
        f->terminal = t;
        f->next = now_();
        return true;
    }
    return false;
}
bool OutboxEventSender::acknowledge(const Handle &f) {
    auto t = *f->terminal;
    try {
        auto ack = TerminalAck::validated(f->entry.event, true, t.outcome, t.event_id);
        f->state = State::acknowledging;
        if (runtime_.post(
                f->lifecycle.identity.placement_id, [ack](auto &s) { s.journal->acknowledge(ack); },
                [this, f, life = std::weak_ptr(lifetime_)](const auto &c) {
                    if (life.expired())
                        return;
                    f->state = c.success ? State::idle : State::faulted;
                    if (c.success) {
                        f->entry = {};
                        f->attempt.clear();
                        f->digest.clear();
                        f->proof = {};
                        f->terminal.reset();
                        f->peer.reset();
                        f->next = now_();
                    }
                }))
            return true;
        f->state = State::awaiting;
        f->next = now_() + 5000;
        return false;
    } catch (const std::invalid_argument &) {
        f->terminal.reset();
        return true;
    }
}
} // namespace seamless::zone
