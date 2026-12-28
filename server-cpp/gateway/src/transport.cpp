#include <seamless/gateway/transport.hpp>
#include <seamless/gateway/recovery.hpp>
#include <seamless/gameshared/zone_geometry.hpp>
#include <stdexcept>
#include <packets.hpp>
#include <iostream>
#include <algorithm>
#include <bit>

namespace seamless::gateway {
namespace {
template<class T> auto admission_fields(const T &a) {
    return std::tie(a.session_id, a.user_id, a.auth_session_id, a.session_epoch, a.consumer_epoch,
                    a.consumer_claim_id, a.gateway_instance_id, a.routing_owner_fencing_token, a.placement_id,
                    a.zone_id, a.zone_name, a.zone_generation, a.admission_attempt_id, a.admission_purpose, a.transfer_id);
}
std::shared_ptr<const ActiveAdmissionSnapshot> current_admission(Ports &ports, const GatewaySession &session) {
    if (!session.zone_peer || !ports.current_active_admission) return {};
    auto zone = ports.state.zones.find_by_peer(*session.zone_peer);
    if (!zone || !zone->registration_is_current) return {};
    auto active = ports.current_active_admission(session, *zone);
    if (!active || active->zone_peer != *session.zone_peer) return {};
    return active;
}
bool same_admission(const std::shared_ptr<const ActiveAdmissionSnapshot> &a,
                    const std::shared_ptr<const ActiveAdmissionSnapshot> &b) {
    return a == b || (a->zone_peer == b->zone_peer && admission_fields(*a) == admission_fields(*b));
}
bool pending_destination(Ports &ports, const ActiveAdmissionSnapshot &active) {
    return ports.has_pending_destination_transfer &&
           ports.has_pending_destination_transfer(active.session_id, active.transfer_id);
}
// A failure leaves a partial packet behind, so the caller must reject the whole frame.
template<class Packet> bool append_packet(netpacket::NetDataWriter &writer, const Packet &packet) {
    writer.put(Packet::type_hash);
    return Packet::visit_fields(packet, [&](auto, const auto &value) { return writer.put(value); });
}
template<class Packet>
bool relay_packet(Ports &ports, const GatewaySession &sender, netpacket::NetDataReader &reader,
                  netpacket::NetDataWriter &canonical, netpacket::NetDataWriter &translated, bool &changed) {
    Packet packet;
    if (!netpacket::deserialize(reader, packet)) return false;
    const auto canonical_start = canonical.bytes().size();
    if (!append_packet(canonical, packet)) return false;
    std::int32_t target = packet.entity_id;
    if (!resolve_gameplay_entity(ports, sender, packet.entity_id, target)) return false;
    if (target == packet.entity_id) {
        if (changed) translated.put_raw(canonical.bytes().subspan(canonical_start));
        return true;
    }
    if (!changed) {
        translated.reserve(canonical.bytes().size());
        translated.put_raw(canonical.bytes().first(canonical_start));
        changed = true;
    }
    packet.entity_id = target;
    return append_packet(translated, packet);
}
bool relay_allowed_packet(Ports &ports, const GatewaySession &sender, netpacket::NetDataReader &reader,
                          netpacket::NetDataWriter &canonical, netpacket::NetDataWriter &translated, bool &changed) {
    std::uint64_t hash{};
    if (!reader.get(hash)) return false;
    using namespace netpacket::packets::NetworkPackets;
    switch (hash) {
    case Movement::MoveInputPacket::type_hash:
        return relay_packet<Movement::MoveInputPacket>(ports, sender, reader, canonical, translated, changed);
    case Combat::AttackRequestPacket::type_hash:
        return relay_packet<Combat::AttackRequestPacket>(ports, sender, reader, canonical, translated, changed);
    case Combat::DodgeRequestPacket::type_hash:
        return relay_packet<Combat::DodgeRequestPacket>(ports, sender, reader, canonical, translated, changed);
    case Entity::PlayerInterestSettingsPacket::type_hash:
        return relay_packet<Entity::PlayerInterestSettingsPacket>(ports, sender, reader, canonical, translated, changed);
    default:
        return false;
    }
}
lnl::Settings settings(SocketSide side, std::shared_ptr<lnl::IChannelThreeFragmentPolicy> policy = {}) {
    lnl::Settings options;
    options.max_peers = 9999;
    options.channels_count = side == SocketSide::client ? 3u : 4u;
    options.enable_statistics = true;
    options.allow_peer_address_change = side == SocketSide::client;
    options.channel_three_policy = std::move(policy);
    // The C# listener queues received events without a limit. The main loop can stall for
    // seconds under load (progress commits), so leave room for that many relayed packets:
    // 400 clients at 20 Hz fill this in about 8 seconds. Each queued datagram can hold a pooled
    // 1432-byte buffer, so the worst case is about 100 MiB against the 512 MiB pod limit.
    // Past this level the transport drops data before acknowledging it and the senders retransmit.
    options.max_receive_events = 65536;
    return options;
}
} // namespace
void on_player_entity_binding2(Ports &ports, PeerKey peer, const netpacket::packets::PlayerEntityBinding2Packet &packet) {
    if (packet.protocol_version != 2 || packet.entity_id < 0) return;
    auto session = ports.state.sessions.find_by_id(packet.session_id);
    if (!session || session->zone_peer != peer) return;
    auto active = current_admission(ports, *session);
    if (!active || admission_fields(packet) != admission_fields(*active)) return;
    auto &bindings = ports.state.sessions.gameplay_bindings;
    auto existing = bindings.find(session->session_id);
    RemoteGameplayBinding next{packet.entity_id, active, -1, {}};
    if (existing != bindings.end()) {
        const auto &old = existing->second;
        if (old.entity_id == packet.entity_id && same_admission(old.admission, active)) return;
        if (old.entity_id != packet.entity_id && pending_destination(ports, *active)) {
            next.previous_entity_id = old.entity_id;
            next.previous_transfer_id = active->transfer_id;
        }
    }
    bindings.insert_or_assign(session->session_id, std::move(next));
}
bool resolve_gameplay_entity(Ports &ports, const GatewaySession &session, std::int32_t entity, std::int32_t &target) {
    target = entity;
    const auto &bindings = ports.state.sessions.gameplay_bindings;
    auto it = bindings.find(session.session_id);
    if (it == bindings.end()) return false;
    auto active = current_admission(ports, session);
    if (!active) return false;
    const auto &binding = it->second;
    if (!same_admission(binding.admission, active)) return false;
    if (binding.entity_id == entity) return true;
    if (entity < 0 || binding.previous_entity_id != entity || binding.previous_transfer_id.empty() ||
        binding.previous_transfer_id != active->transfer_id ||
        !(session.is_awaiting_zone_binding_acknowledgement || pending_destination(ports, *active))) return false;
    target = binding.entity_id;
    return true;
}
bool is_current_gameplay_entity(Ports &ports, const GatewaySession &session, std::int32_t entity) {
    std::int32_t target;
    return resolve_gameplay_entity(ports, session, entity, target);
}
Transport::Transport(std::string connection_key, std::shared_ptr<EventPolicy> policy)
    : policy_(policy), client_(settings(SocketSide::client)),
      zone_(settings(SocketSide::zone, std::move(policy))), key_(std::move(connection_key)) {}
lnl::NetManager &Transport::manager(SocketSide side) { return side == SocketSide::client ? client_ : zone_; }
void Transport::start(std::uint16_t client_port, std::uint16_t zone_port) {
    if (!client_.start(client_port))
        throw std::runtime_error("client UDP listen failed");
    if (!zone_.start(zone_port)) {
        client_.stop();
        throw std::runtime_error("zone UDP listen failed");
    }
}
// GameplaySenderValidator.cs:33-83. Decide on the complete frame before sending
// any part of it. Re-encoding also catches noncanonical primitive representations.
void Transport::relay_gameplay(Ports &ports, PacketSource from, lnl::View body) {
    auto endpoint_text = [&] {
        auto endpoint = ports.peer_endpoint(from.peer);
        if (!endpoint) return std::to_string(from.peer.peer.id());
        auto address = endpoint->first;
        if (address.find(':') != std::string::npos) address = "[" + address + "]";
        return address + ":" + std::to_string(endpoint->second);
    };
    if (ports.state.zones.find_by_peer(from.peer)) {
        std::cout << "[WARN] Dropped unframed gameplay from zone peer=" << endpoint_text() << ".\n";
        return;
    }
    const auto started = ports.clock.monotonic();
    auto sender = ports.state.sessions.find_by_client(from.peer);
    bool authorized = sender && sender->zone_peer && sender->is_initial_zone_ready && !sender->is_recovering;
    auto &canonical = canonical_, &translated = translated_;
    canonical.clear();
    translated.clear();
    bool changed = false;
    if (authorized && !body.empty()) {
        canonical.reserve(body.size());
        netpacket::NetDataReader reader(body);
        try {
            while (reader.remaining() && authorized)
                authorized = relay_allowed_packet(ports, *sender, reader, canonical, translated, changed);
            if (!std::ranges::equal(canonical.bytes(), body)) authorized = false;
        } catch (...) {
            authorized = false;
        }
    } else authorized = false;
    if (!authorized) {
        if (metrics_) metrics_->at("gateway_gameplay_sender_rejections_total").add();
        return;
    }
    if (ports.state.peers.contains(from.peer, *sender->zone_peer)) {
        ports.send.enqueue(*sender->zone_peer, changed ? lnl::View(translated.bytes()) : body, from.channel, from.method);
    } else {
        const auto now = ports.clock.utc();
        auto [it, inserted] = no_route_logs_.try_emplace(from.peer.peer.id(), NoRouteLog{now});
        auto &log = it->second;
        if (!inserted && now - log.last < std::chrono::seconds(1)) ++log.suppressed;
        else {
            std::cout << "No gameplay route for peer: " << endpoint_text();
            auto skipped = std::bit_cast<std::int32_t>(log.suppressed);
            if (skipped > 0) std::cout << " (suppressed " << skipped << ")";
            std::cout << '\n';
            log = {now};
        }
    }
    if (metrics_) metrics_->at("gateway_gameplay_relay_duration_seconds").observe(
        std::chrono::duration<double>(ports.clock.monotonic() - started).count());
}

void Transport::bind(Ports &ports) {
    ports.gameplay = [this, &ports](PacketSource source, lnl::View data) { relay_gameplay(ports, source, data); };
    metrics_ = ports.metrics;
    ports.on(Stop::transient_state, [&ports] { ports.state.sessions.gameplay_bindings.clear(); });
    ports.peer_connection_state = [this](PeerKey peer) {
        auto it = peers_.find({peer.side, peer.peer});
        if (it != peers_.end() && it->second != peer) return PeerConnectionState::stale;
        auto state = manager(peer.side).connection_state(peer.peer);
        if (!state) return PeerConnectionState::missing;
        if (*state == lnl::ConnectionState::disconnected) return PeerConnectionState::disconnected;
        if (it == peers_.end()) return PeerConnectionState::missing;
        switch (*state) {
        case lnl::ConnectionState::outgoing: return PeerConnectionState::outgoing;
        case lnl::ConnectionState::connected: return PeerConnectionState::connected;
        case lnl::ConnectionState::shutdown_requested: return PeerConnectionState::shutdown_requested;
        case lnl::ConnectionState::endpoint_change: return PeerConnectionState::endpoint_change;
        case lnl::ConnectionState::disconnected: return PeerConnectionState::disconnected;
        }
        return PeerConnectionState::missing;
    };
    ports.peer_is_connected = [state = ports.peer_connection_state](PeerKey peer) {
        return state(peer) == PeerConnectionState::connected;
    };
    ports.peer_endpoint = [this](PeerKey key) -> std::optional<Endpoint> {
        auto it = peers_.find({key.side, key.peer});
        if (it == peers_.end() || it->second != key) return {};
        auto endpoint = manager(key.side).remote_endpoint(key.peer);
        // Linux dual-stack sockets report IPv4-mapped addresses. The C# IPv4 listener
        // uses the dotted address as the ZonesByAddress / PendingZonesByAddress key.
        if (endpoint && endpoint->first.starts_with("::ffff:") && endpoint->first.find('.') != std::string::npos)
            endpoint->first.erase(0, 7);
        return endpoint;
    };
    ports.connect_zone = [this](const auto &host, auto port) { return connect_zone(host, port); };
    ports.disconnect = [this](auto peer) { return disconnect(peer); };
    ports.rtt_ms = [this](PeerKey peer) { return rtt_ms(peer); };
    ports.reliable_queue = [this](auto peer, auto ch, bool ordered) {
        return reliable_queue(peer, ch, ordered);
    };
    ports.zone_event_capability_current = [this](PeerKey peer) {
        auto it = peers_.find({peer.side, peer.peer});
        return peer.side == SocketSide::zone && it != peers_.end() && it->second == peer &&
               policy_ && policy_->is_current(peer.peer);
    };
    ports.invalidate_events = [this](auto peer) { invalidate_events(peer); };
    ports.activate_events = [this](auto peer) { return activate_events(peer); };
    ports.on(Stop::capabilities, [this, &ports] {
        for (auto peer : ports.state.zones.peer_keys())
            invalidate_events(peer);
    });
    ports.on(Stop::sockets, [this] { stop(); });
    using Ack = netpacket::packets::NetworkPackets::Zone::ZoneBindingAcknowledgedPacket;
    ports.subscribe_binding_ack<Ack>([&ports](PacketSource src, const Ack &ack) {
        if (auto s = ports.state.sessions.find_by_client(src.peer))
            acknowledge_binding(*s, ack.zone_id, ack.boot_lifecycle_id, ack.binding_nonce, ports.send, [&] {
                if (ports.binding_permit)
                    ports.binding_permit(*s);
            });
    });
    ports.on(Stage::client_poll, [this, &ports] { poll(SocketSide::client, ports); });
    ports.on(Stage::zone_poll, [this, &ports] { poll(SocketSide::zone, ports); });
    // Install the public-port boundary after all units have registered their packet handlers.
    ports.on(Start::packets, [this, &ports] {
        auto reject = [this, &ports](PacketSource source, const auto &) {
            auto addr = ports.peer_endpoint(source.peer);
            std::cout << "[WARN] Rejected zone registration on the client port from "
                      << (addr ? addr->first : std::string{}) << '.' << std::endl;
            disconnect(source.peer);
        };
        using namespace netpacket::packets;
        ports.subscribe<ZoneRegister2Packet>(SocketSide::client, 1, reject);
        ports.subscribe<ZoneRegister3Packet>(SocketSide::client, 1, reject);
        ports.subscribe<ZoneRegister4Packet>(SocketSide::client, 1, reject);
    });
}
bool Transport::activate_events(PeerKey peer) {
    auto it = peers_.find({peer.side, peer.peer});
    if (!policy_ || peer.side != SocketSide::zone || it == peers_.end() || it->second != peer)
        return false;
    if (zone_.mtu(peer.peer) != gameshared::BoundedEventChannelCapacity::fixed_mtu)
        return false;
    if (policy_->can_receive(peer.peer.policy_key()))
        return true;
    if (!policy_->prepare(peer.peer))
        return false;
    if (zone_.activate_channel_three(peer.peer) && policy_->publish(peer.peer))
        return true;
    invalidate_events(peer);
    return false;
}
void Transport::invalidate_events(PeerKey peer) {
    auto it = peers_.find({peer.side, peer.peer});
    if (!policy_ || peer.side != SocketSide::zone || it == peers_.end() || it->second != peer)
        return;
    policy_->invalidate(peer.peer);
    zone_.purge_channel_three(peer.peer);
}
bool Transport::disconnect(PeerKey peer) {
    auto it = peers_.find({peer.side, peer.peer});
    return it != peers_.end() && it->second == peer && manager(peer.side).disconnect(peer.peer);
}
std::optional<std::size_t> Transport::reliable_queue(PeerKey peer, unsigned channel, bool ordered) {
    auto it = peers_.find({peer.side, peer.peer});
    if (it == peers_.end() || it->second != peer)
        return {};
    return manager(peer.side).packets_count_in_reliable_queue(peer.peer, channel, ordered);
}
std::optional<int> Transport::rtt_ms(PeerKey peer) {
    auto it = peers_.find({peer.side, peer.peer});
    if (it == peers_.end() || it->second != peer)
        return {};
    return manager(peer.side).rtt(peer.peer);
}
void Transport::stop() {
    for (const auto &entry : peers_) invalidate_events(entry.second);
    client_.stop();
    zone_.stop();
    peers_.clear();
    connected_.clear();
    no_route_logs_.clear();
    client_connections_ = 0;
}
PeerKey Transport::track(SocketSide side, lnl::NetPeer id) {
    auto [it, inserted] = peers_.try_emplace({side, id});
    if (inserted)
        it->second = {side, id, ++incarnation_};
    return it->second;
}
std::optional<PeerKey> Transport::connect_zone(const std::string &host, std::uint16_t port) {
    auto peer = zone_.connect(host, port, key_);
    if (peer)
        return track(SocketSide::zone, *peer);
    return {};
}
void Transport::poll(SocketSide side, Ports &ports) {
    auto &socket = manager(side);
    socket.poll_events([&](const lnl::Event &event) {
        if (event.type == lnl::EventType::request) {
            if (side == SocketSide::client && client_connections_ < 9999)
                socket.accept_if_key(event, key_);
            else
                socket.reject(event.peer);
            return;
        }
        if (event.type == lnl::EventType::connected && connected_.insert(track(side, event.peer)).second &&
            side == SocketSide::client)
            ++client_connections_;
        auto it = peers_.find({side, event.peer});
        if (it == peers_.end())
            return;
        auto peer = it->second;
        if (event.type == lnl::EventType::received) {
            std::uint64_t hash{};
            netpacket::NetDataReader reader(event.data);
            bool zone_event =
                reader.get(hash) && (hash == netpacket::packets::ZoneProgressEventRequest2Packet::type_hash ||
                                     hash == netpacket::packets::ZoneProgressEventTerminal2Packet::type_hash);
            PacketSource source{peer, event.channel, event.method};
            if (ports.metrics) ports.metrics->receive_packet(side, event.channel, event.data.size());
            bool ok = true;
            try {
                if (event.channel != 3 && zone_event) {
                    // A zone-event packet on another channel is ignored successfully.
                } else if (event.channel != 1 && event.channel != 3 &&
                           !(event.channel == 2 && side == SocketSide::zone)) {
                    ports.gameplay(source, event.data);
                } else if (event.channel < 3 || (event.channel == 3 && side == SocketSide::zone &&
                           event.method == lnl::DeliveryMethod::reliable_ordered)) {
                    // GatewayServer.cs HandleControlPackets times the control channel only.
                    const bool control = event.channel == 1 && ports.metrics;
                    const auto started = control ? ports.clock.monotonic() : decltype(ports.clock.monotonic()){};
                    struct Observe {
                        Ports &ports;
                        bool enabled;
                        decltype(started) since;
                        ~Observe() {
                            if (enabled)
                                ports.metrics->at("gateway_control_handler_duration_seconds")
                                    .observe(std::chrono::duration<double>(ports.clock.monotonic() - since).count());
                        }
                    } observe{ports, control, started};
                    ok = ports.receive(source, event.data) == netpacket::ReadResult::ok;
                }
            } catch (...) {
                ok = false;
                std::cerr << "[ERROR] NetworkReceiveEvent" << std::endl;
            }
            if (ports.metrics) ports.metrics->receive_outcome(side, event.channel, event.data, ok);
            if (!ok && event.channel == 3) {
                invalidate_events(peer);
                disconnect(peer);
            }
        } else {
            if (event.type == lnl::EventType::disconnected) {
                no_route_logs_.erase(peer.peer.id());
                struct FinalUnlink {
                    PeerManager &links;
                    PeerKey key;
                    ~FinalUnlink() { links.unlink_all(key); }
                } final_unlink{ports.state.peers, peer};
                if (connected_.erase(peer) && side == SocketSide::client)
                    --client_connections_;
                invalidate_events(peer);
                peers_.erase(it);
                auto notify = [&](auto &handler) {
                    try {
                        handler(peer, event);
                    } catch (...) {
                        std::cerr << "[ERROR] PeerDisconnectedEvent handler failed\n";
                    }
                };
                if (peer_event) notify(peer_event);
                for (auto &handler : ports.peer_events) notify(handler);
                if (side == SocketSide::zone)
                    std::erase_if(ports.state.sessions.gameplay_bindings,
                                  [&](const auto &row) { return row.second.admission->zone_peer == peer; });
                return;
            }
            if (peer_event)
                peer_event(peer, event);
            for (auto &handler : ports.peer_events)
                handler(peer, event);
        }
    });
}
bool Transport::enqueue(PeerKey peer, lnl::View data, unsigned channel, lnl::DeliveryMethod method) {
    auto it = peers_.find({peer.side, peer.peer});
    bool sent = false;
    if (it != peers_.end() && it->second == peer) {
        try {
            sent = manager(peer.side).send(peer.peer, data, channel, method);
        } catch (...) {
            if (channel != 1) throw;
            // C# catches socket failures in the immediate and deferred control send paths.
        }
    }
    if (metrics_) metrics_->send_outcome(peer.side, channel, data, sent);
    if (!sent) return false;
    (peer.side == SocketSide::client ? client_pending_ : zone_pending_) = true;
    return true;
}
void Transport::flush() {
    if (std::exchange(client_pending_, false))
        client_.trigger_update();
    if (std::exchange(zone_pending_, false))
        zone_.trigger_update();
}
} // namespace seamless::gateway
