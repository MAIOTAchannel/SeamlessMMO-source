#include <seamless/gateway/event_policy.hpp>
#include <seamless/gameshared/bounded_event_channel_policy.hpp>
#include <packets.hpp>
#include <limits>
#include <utility>

namespace seamless::gateway {
namespace {
using Policy = gameshared::BoundedEventChannelPolicy;
using Capacity = gameshared::BoundedEventChannelCapacity;
template<class T> struct Token final : lnl::Reservation { std::shared_ptr<T> held; };
template<class T> const T *unwrap(const lnl::Reservation *reservation) {
    auto token = dynamic_cast<const Token<T> *>(reservation);
    return token ? token->held.get() : nullptr;
}
Policy::ReleaseReason reason(lnl::ReleaseReason value) {
    using R = Policy::ReleaseReason;
    switch (value) {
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
int length(std::size_t bytes) { return std::in_range<int>(bytes) ? static_cast<int>(bytes) : -1; }
} // namespace
EventPolicy::EventPolicy(std::size_t placements, std::size_t zones) {
    auto result = gameshared::event_channel_capacity(length(placements), length(zones));
    if (!result.capacity) throw std::invalid_argument(std::string(result.invalid_parameter));
    policy_ = std::make_unique<Policy>(*result.capacity, netpacket::packets::ZoneProgressEventRequest2Packet::type_hash);
}
EventPolicy::~EventPolicy() = default;
bool EventPolicy::prepare(Peer peer) { return policy_->prepare(peer.policy_key()) == Policy::Rejection::none; }
bool EventPolicy::publish(Peer peer) { return policy_->publish_prepared_current(peer.policy_key()) == Policy::Rejection::none; }
void EventPolicy::invalidate(Peer peer) { policy_->invalidate(peer.policy_key()); }
bool EventPolicy::is_current(Peer peer) const { return policy_->is_current(peer.policy_key()); }
bool EventPolicy::can_receive(std::uint32_t peer) { return policy_->can_receive(peer); }
EventUsage EventPolicy::usage() {
    const auto stats = policy_->statistics();
    constexpr auto unit = Capacity::reorder_window_reservation_bytes;
    return {static_cast<std::size_t>(stats.current_assemblies), static_cast<std::size_t>(stats.peak_assemblies),
            static_cast<std::size_t>(stats.current_reorder_bytes / unit), static_cast<std::size_t>(stats.peak_reorder_bytes / unit),
            stats.rejects, stats.expiries};
}
lnl::Token EventPolicy::try_reserve_reorder_window(std::uint32_t peer) {
    auto token = std::make_unique<Token<Policy::Window>>();
    token->held = policy_->try_reserve_reorder_window(peer).token;
    return token->held ? std::move(token) : nullptr;
}
lnl::Token EventPolicy::try_begin(std::uint32_t peer, unsigned id, unsigned count, lnl::View payload) {
    auto token = std::make_unique<Token<Policy::Assembly>>();
    auto total = std::in_range<std::uint16_t>(count) ? static_cast<std::uint16_t>(count) : std::uint16_t{0};
    token->held = policy_->try_begin(peer, static_cast<std::uint16_t>(id), total,
        {reinterpret_cast<const char *>(payload.data()), payload.size()}).token;
    return token->held ? std::move(token) : nullptr;
}
bool EventPolicy::try_retain(lnl::Reservation &r, unsigned part, std::size_t bytes) {
    auto index = std::in_range<std::uint16_t>(part) ? static_cast<std::uint16_t>(part) : std::numeric_limits<std::uint16_t>::max();
    return policy_->try_retain(unwrap<Policy::Assembly>(&r), index, length(bytes)) == Policy::Rejection::none;
}
bool EventPolicy::try_allocate_completed(lnl::Reservation &r, std::size_t bytes) {
    return policy_->try_allocate_completed(unwrap<Policy::Assembly>(&r), length(bytes)) == Policy::Rejection::none;
}
bool EventPolicy::is_expired(lnl::Reservation &r) { return policy_->is_expired(unwrap<Policy::Assembly>(&r)); }
void EventPolicy::release(lnl::Token token, lnl::ReleaseReason why) {
    policy_->release(unwrap<Policy::Assembly>(token.get()), reason(why));
}
void EventPolicy::release_reorder_window(lnl::Token token, lnl::ReleaseReason why) {
    policy_->release_reorder_window(unwrap<Policy::Window>(token.get()), reason(why));
}
} // namespace seamless::gateway
