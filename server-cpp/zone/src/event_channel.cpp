#include <seamless/zone/event_channel.hpp>
#include <charconv>
#include <seamless/netpacket/packet_processor.hpp>

namespace seamless::zone {
namespace {
using Policy = ZoneEventChannel::Policy;
template<class T> struct Held final : lnl::Reservation { std::shared_ptr<T> token; };
template<class T> const T* held(lnl::Reservation* r) {
    const auto* wrapper = dynamic_cast<Held<T>*>(r);
    return wrapper ? wrapper->token.get() : nullptr;
}
Policy::ReleaseReason reason(lnl::ReleaseReason r) {
    using R = Policy::ReleaseReason;
    switch (r) {
    case lnl::ReleaseReason::completed: return R::completed;
    case lnl::ReleaseReason::rejected: return R::rejected;
    case lnl::ReleaseReason::metadata_mismatch: return R::metadata_mismatch;
    case lnl::ReleaseReason::expired: return R::expired;
    case lnl::ReleaseReason::peer_invalidated: return R::peer_invalidated;
    case lnl::ReleaseReason::peer_disconnected: return R::peer_disconnected;
    case lnl::ReleaseReason::manager_stopped: return R::manager_stopped;
    case lnl::ReleaseReason::policy_fault: return R::policy_fault;
    }
    return R::policy_fault;
}
}
gameshared::BoundedEventChannelCapacity resolve_event_capacity(std::optional<std::string_view> placements,
        std::optional<std::string_view> current_peers, std::int32_t serialized_placements) {
    auto positive = [](std::optional<std::string_view> input) {
        auto value = input.value_or("");
        const auto begin = value.find_first_not_of(" \t\r\n\v\f");
        if (begin == value.npos) throw std::invalid_argument("missing event capacity");
        value = value.substr(begin, value.find_last_not_of(" \t\r\n\v\f") - begin + 1);
        if (value.starts_with('+')) value.remove_prefix(1);
        int parsed{};
        const auto end = value.data() + value.size();
        const auto [stop, error] = std::from_chars(value.data(), end, parsed);
        if (error != std::errc{} || stop != end || parsed <= 0) throw std::invalid_argument("invalid event capacity");
        return parsed;
    };
    const int resolved = positive(placements);
    if (serialized_placements && serialized_placements != resolved) throw std::invalid_argument("event capacity mismatch");
    const auto result = gameshared::event_channel_capacity(resolved, positive(current_peers));
    if (!result.capacity) throw std::invalid_argument("event capacity overflow");
    return *result.capacity;
}
ZoneEventChannel::ZoneEventChannel(gameshared::BoundedEventChannelCapacity capacity)
    : policy_(capacity, netpacket::packets::ZoneProgressEventTerminal2Packet::type_hash) {}
bool ZoneEventChannel::authenticate(lnl::NetManager& manager, lnl::NetPeer peer) {
    if (!activate_event_peer(manager, peer,
        [&](auto p) { return policy_.prepare(p.policy_key()) == Policy::Rejection::none; },
        [&](auto p) { policy_.invalidate(p.policy_key()); })) return false;
    if (policy_.publish_prepared_current(peer.policy_key()) == Policy::Rejection::none) return true;
    invalidate(manager, peer);
    return false;
}
void ZoneEventChannel::invalidate(lnl::NetManager& manager, lnl::NetPeer peer) {
    policy_.invalidate(peer.policy_key());
    manager.purge_channel_three(peer);
}
bool ZoneEventChannel::can_receive(std::uint32_t peer) { return policy_.can_receive(peer); }
lnl::Token ZoneEventChannel::try_reserve_reorder_window(std::uint32_t peer) {
    auto wrapper = std::make_unique<Held<Policy::Window>>();
    wrapper->token = policy_.try_reserve_reorder_window(peer).token;
    if (!wrapper->token) return {};
    return wrapper;
}
lnl::Token ZoneEventChannel::try_begin(std::uint32_t peer, unsigned id, unsigned count, lnl::View bytes) {
    if (!std::in_range<std::uint16_t>(id) || !std::in_range<std::uint16_t>(count)) return {};
    auto wrapper = std::make_unique<Held<Policy::Assembly>>();
    wrapper->token = policy_.try_begin(peer, static_cast<std::uint16_t>(id), static_cast<std::uint16_t>(count),
        {reinterpret_cast<const char*>(bytes.data()), bytes.size()}).token;
    if (!wrapper->token) return {};
    return wrapper;
}
bool ZoneEventChannel::try_retain(lnl::Reservation& r, unsigned part, std::size_t bytes) {
    return std::in_range<std::uint16_t>(part) && std::in_range<std::int32_t>(bytes) &&
        policy_.try_retain(held<Policy::Assembly>(&r), static_cast<std::uint16_t>(part),
            static_cast<std::int32_t>(bytes)) == Policy::Rejection::none;
}
bool ZoneEventChannel::try_allocate_completed(lnl::Reservation& r, std::size_t bytes) {
    return std::in_range<std::int32_t>(bytes) && policy_.try_allocate_completed(
        held<Policy::Assembly>(&r), static_cast<std::int32_t>(bytes)) == Policy::Rejection::none;
}
bool ZoneEventChannel::is_expired(lnl::Reservation& r) { return policy_.is_expired(held<Policy::Assembly>(&r)); }
void ZoneEventChannel::release(lnl::Token r, lnl::ReleaseReason why) {
    policy_.release(held<Policy::Assembly>(r.get()), reason(why));
}
void ZoneEventChannel::release_reorder_window(lnl::Token r, lnl::ReleaseReason why) {
    policy_.release_reorder_window(held<Policy::Window>(r.get()), reason(why));
}
bool receive_zone_event(const lnl::Event& event, bool current, const TerminalHandler& dispatch) {
    if (!current || !dispatch || event.channel != 3 ||
        event.method != lnl::DeliveryMethod::reliable_ordered || event.data.empty() ||
        event.data.size() > gameshared::BoundedEventChannelCapacity::maximum_serialized_bytes)
        return false;
    netpacket::NetDataReader reader(event.data);
    while (reader.remaining()) {
        std::uint64_t hash{};
        netpacket::packets::ZoneProgressEventTerminal2Packet terminal;
        if (!reader.get(hash) || hash != terminal.type_hash || !deserialize(reader, terminal)) return false;
        dispatch(event.peer, std::move(terminal));
    }
    return true;
}
bool activate_event_peer(lnl::NetManager& manager, lnl::NetPeer peer,
                         const PrepareEventPeer& prepare, const InvalidateEventPeer& invalidate) {
    return activate_event_peer(peer,
        [&](lnl::NetPeer p) { return manager.mtu(p); }, prepare,
        [&](lnl::NetPeer p) { return manager.activate_channel_three(p); }, invalidate,
        [&](lnl::NetPeer p) { manager.purge_channel_three(p); });
}
}



