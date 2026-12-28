#include <algorithm>
#include <array>
#include <iostream>
#include <packets.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/topology_targeted.hpp>
#include <set>

namespace seamless::gateway {

namespace {
using namespace netpacket::packets;
using Kind = TargetedForwardKind;
using Disposition = TargetedForwardDisposition;

void count(Ports &p, const char *stage, const char *outcome) {
    if (p.metrics)
        p.metrics->at("gateway_targeted_forward_packets_total").add(1, {stage, outcome});
}
bool bound(const GatewaySession &s) {
    return !s.is_awaiting_zone_binding_acknowledgement &&
           !gameshared::is_null_or_whitespace(s.current_zone_binding_nonce);
}
bool frame(Ports &p, const GatewaySession &s, Kind kind, const std::vector<std::uint8_t> &payload) {
    bool movement = kind == Kind::movement_latest;
    return p.send.enqueue(s.client_peer, encode_zone_frame(s.current_zone_binding_nonce, payload), movement ? 2U : 0U,
                          movement ? lnl::DeliveryMethod::sequenced : lnl::DeliveryMethod::reliable_ordered);
}
Disposition preflight(Ports &p, const TargetedForwardEnvelope &e) {
    auto lookup = p.stores->session_owners->lookup(e.session_id, p.config.gateway_id, p.clock.utc());
    auto *s = p.state.sessions.find_by_id(e.session_id);
    if (lookup.status != SessionOwnershipStatus::owned_by_self ||
        lookup.ownership.fencing_token != e.target_ownership_fencing_token ||
        lookup.ownership.zone_id != e.source_zone_id)
        return Disposition::reject;
    if (!s)
        return Disposition::retry;
    if (s->ownership_fencing_token != e.target_ownership_fencing_token || s->current_zone_id != e.source_zone_id ||
        s->current_transfer_sequence != e.transfer_sequence)
        return Disposition::reject;
    return p.peer_is_connected && p.peer_is_connected(s->client_peer) ? Disposition::accept : Disposition::retry;
}
std::string message_id(Entropy &entropy) {
    std::array<std::byte, 16> bytes{};
    entropy.fill(bytes);
    bytes[6] = (bytes[6] & std::byte{15}) | std::byte{64};
    bytes[8] = (bytes[8] & std::byte{63}) | std::byte{128};
    constexpr char digits[] = "0123456789abcdef";
    std::string id;
    for (auto b : bytes) {
        auto n = std::to_integer<unsigned>(b);
        id += digits[n >> 4];
        id += digits[n & 15];
    }
    return id;
}
SessionOwnershipLookup lookup_safe(Ports &p, const std::string &id) {
    try {
        if (p.stores && p.stores->session_owners)
            return p.stores->session_owners->lookup(id, p.config.gateway_id, p.clock.utc());
    } catch (const std::exception &) {
    }
    return {};
}
template <class Packet>
void forward_remote(Ports &p, const Packet &packet, int zone, Kind kind, std::set<std::string> &logged) {
    if (p.stores && p.stores->targeted_forward_publisher) {
        auto lookup = lookup_safe(p, packet.session_id);
        auto &owner = lookup.ownership;
        if (lookup.status == SessionOwnershipStatus::owned_by_other && owner.zone_id == zone &&
            owner.fencing_token > 0) {
            try {
                TargetedForwardEnvelope e{message_id(p.entropy),    p.config.gateway_id,
                                          owner.gateway_id,         packet.session_id,
                                          owner.fencing_token,      zone,
                                          packet.transfer_sequence, kind,
                                          packet.payload,           p.clock.utc()};
                p.stores->targeted_forward_publisher->publish(e, p.clock.utc());
                count(p, "publish", "accepted");
            } catch (const std::exception &error) {
                count(p, "publish", "failed");
                std::cerr << "[ERROR] Targeted forward publish failed: " << error.what() << '\n';
            }
            return;
        }
    }
    auto lookup = lookup_safe(p, packet.session_id);
    if (lookup.status == SessionOwnershipStatus::owned_by_other) {
        if (logged.size() >= 1024)
            logged.clear();
        if (logged.insert(packet.session_id).second)
            std::cout << "[WARN] Dropped a targeted packet for a session owned by another Gateway: session="
                      << packet.session_id << ", owner=" << lookup.ownership.gateway_id
                      << ". The forwarding route was unavailable or no longer matched ownership.\n";
    }
    if (p.metrics)
        p.metrics->at("gateway_unroutable_targeted_packets_total")
            .add(1, {lookup.status == SessionOwnershipStatus::owned_by_other ? "owned_elsewhere" : "unknown"});
}
template <class Packet> void receive(Ports &p, PacketSource from, const Packet &packet, std::set<std::string> &logged) {
    constexpr bool movement = std::is_same_v<Packet, TargetedMovementSnapshotPacket>;
    constexpr Kind kind = movement ? Kind::movement_latest : Kind::reliable_gameplay;
    auto *zone = p.state.zones.find_by_peer(from.peer);
    if (!zone)
        return;
    if constexpr (!movement) {
        static const auto transferred_header = [] {
            netpacket::NetDataWriter header;
            header.put(NetworkPackets::Zone::ZoneTransferredPacket::type_hash);
            return std::string(header.bytes().begin(), header.bytes().end());
        }();
        const std::string_view body(reinterpret_cast<const char *>(packet.payload.data()), packet.payload.size());
        if (body.find(transferred_header) != body.npos)
            return;
    }
    auto *s = p.state.sessions.find_by_id(packet.session_id);
    if (!s)
        return forward_remote(p, packet, zone->zone_id, kind, logged);
    if constexpr (movement) {
        if (s->zone_peer == from.peer && packet.transfer_sequence == s->current_transfer_sequence && bound(*s))
            frame(p, *s, kind, packet.payload);
    } else {
        if (s->pending_transfer_zone_peer == from.peer && s->zone_peer != from.peer) {
            if (packet.transfer_sequence == s->pending_transfer_sequence)
                buffer_pending_zone_binding_payload(*s, packet.payload, p.disconnect);
            return;
        }
        if ((s->retiring_zone_peer == from.peer && p.clock.utc() <= s->retiring_zone_until_utc) ||
            s->zone_peer != from.peer || (!bound(*s) && packet.transfer_sequence != s->current_transfer_sequence))
            return;
        send_zone_payload(*s, packet.payload, p.send, p.disconnect);
    }
}
} // namespace

void register_targeted_forwarding(Ports &p) {
    auto logged = std::make_shared<std::set<std::string>>();
    p.on(Start::transient_state, [logged] { logged->clear(); });
    for (auto [side, channel] :
         {std::pair{SocketSide::client, 1U}, std::pair{SocketSide::zone, 1U}}) {
        p.subscribe<TargetedPacket>(
            side, channel, [&p, logged](PacketSource s, const auto &packet) { receive(p, s, packet, *logged); });
        p.subscribe<TargetedMovementSnapshotPacket>(
            side, channel, [&p, logged](PacketSource s, const auto &packet) { receive(p, s, packet, *logged); });
    }
    // An empty drain costs a Redis round trip on the main loop. After 200 ms without a message the interval
    // grows by half each time. The 90 ms cap keeps the added delay below 100 ms including one loop turn.
    struct Poll {
        common::AuthTime next{minimum_utc}, last_message{minimum_utc};
        std::chrono::milliseconds interval{20};
    };
    auto poll = std::make_shared<Poll>();
    p.on(Start::transient_state, [poll] { *poll = {}; });
    p.on(Stage::targeted, [&p, poll] {
        if (!p.stores || !p.stores->targeted_forward_consumer)
            return;
        auto now = p.clock.utc();
        if (now < poll->next)
            return;
        constexpr common::AuthTime max_utc{common::AuthTime::duration{2534023007999999999LL}};
        const auto schedule = [&] { poll->next = std::min(now, max_utc - poll->interval) + poll->interval; };
        schedule();
        auto check = [&p](const TargetedForwardEnvelope &e) {
            auto d = preflight(p, e);
            if (d != Disposition::accept)
                count(p, "receive", d == Disposition::retry ? "retry" : "reject");
            return d;
        };
        try {
            int processed = p.stores->targeted_forward_consumer->drain(128, now, check, [&](const auto &e) {
                auto d = check(e);
                if (d != Disposition::accept)
                    return d;
                auto *s = p.state.sessions.find_by_id(e.session_id);
                if (!s || !bound(*s))
                    return Disposition::reject;
                try {
                    if (frame(p, *s, e.kind, e.payload)) {
                        count(p, "receive", "accepted");
                        return Disposition::accept;
                    }
                } catch (const std::exception &) {
                }
                count(p, "receive", "retry");
                return Disposition::retry;
            });
            using namespace std::chrono_literals;
            if (processed > 0) {
                poll->interval = 20ms;
                poll->last_message = now;
            } else if (now - poll->last_message >= 200ms)
                poll->interval = std::min(poll->interval * 3 / 2, std::chrono::milliseconds(90));
            schedule();
            if (processed >= 128)
                poll->next = minimum_utc;
        } catch (const std::exception &error) {
            count(p, "drain", "failed");
            std::cerr << "[ERROR] Targeted forward drain failed: " << error.what() << '\n';
        }
    });
}
} // namespace seamless::gateway
