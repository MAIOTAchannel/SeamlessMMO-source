#include <seamless/gameshared/bounded_event_channel_policy.hpp>

#include <algorithm>
#include <stdexcept>

namespace seamless::gameshared {

BoundedEventChannelPolicy::BoundedEventChannelPolicy(Capacity capacity, std::uint64_t allowed_packet_hash,
    Duration expiry, Timestamp timestamp)
    : capacity_([&] {
          auto checked = event_channel_capacity(capacity.maximum_active_placements, capacity.maximum_current_peers);
          if (!checked.capacity) throw std::invalid_argument(std::string(checked.invalid_parameter));
          return *checked.capacity;
      }()), hash_(allowed_packet_hash), expiry_(expiry),
      timestamp_(timestamp ? std::move(timestamp) : Timestamp{[] {
          return std::chrono::duration_cast<Duration>(std::chrono::steady_clock::now().time_since_epoch()).count();
      }}) {
    if (hash_ == 0) throw std::invalid_argument("allowedPacketHash");
    if (expiry_ <= Duration::zero()) throw std::invalid_argument("expiry");
}

BoundedEventChannelPolicy::Rejection BoundedEventChannelPolicy::reject(Rejection reason) {
    ++stats_.rejects;
    return reason;
}

BoundedEventChannelPolicy::Rejection BoundedEventChannelPolicy::prepare(std::optional<Peer> peer) {
    if (!peer) return Rejection::missing_peer;
    const std::lock_guard lock(mutex_);
    if (prepared_.contains(*peer)) return Rejection::none;
    if (current_.contains(*peer)) return reject(Rejection::current_peer);
    if (prepared_.size() + current_.size() >= static_cast<std::size_t>(capacity_.maximum_current_peers))
        return reject(Rejection::peer_limit);
    prepared_.insert(*peer);
    return Rejection::none;
}

BoundedEventChannelPolicy::Rejection BoundedEventChannelPolicy::publish_prepared_current(std::optional<Peer> peer) {
    if (!peer) return Rejection::missing_peer;
    const std::lock_guard lock(mutex_);
    if (!prepared_.contains(*peer)) return reject(Rejection::not_prepared);
    if (!windows_.contains(*peer)) return reject(Rejection::window_missing);
    current_.insert(*peer);
    prepared_.erase(*peer);
    return Rejection::none;
}

void BoundedEventChannelPolicy::invalidate(std::optional<Peer> peer) {
    if (!peer) return;
    const std::lock_guard lock(mutex_);
    prepared_.erase(*peer);
    current_.erase(*peer);
}

bool BoundedEventChannelPolicy::is_current(std::optional<Peer> peer) const {
    const std::lock_guard lock(mutex_);
    return peer && current_.contains(*peer);
}

bool BoundedEventChannelPolicy::can_receive(std::optional<Peer> peer, Delivery delivery) const {
    return delivery == Delivery::reliable_ordered && is_current(peer);
}

BoundedEventChannelPolicy::ReservationResult<BoundedEventChannelPolicy::Window>
BoundedEventChannelPolicy::try_reserve_reorder_window(std::optional<Peer> peer) {
    const std::lock_guard lock(mutex_);
    if (!peer) return {{}, reject(Rejection::missing_peer)};
    if (!prepared_.contains(*peer)) return {{}, reject(Rejection::not_prepared)};
    if (windows_.contains(*peer)) return {{}, reject(Rejection::window_already_reserved)};
    constexpr auto bytes = Capacity::reorder_window_reservation_bytes;
    if (stats_.current_reorder_bytes > capacity_.maximum_reorder_bytes - bytes)
        return {{}, reject(Rejection::window_budget)};
    auto token = std::shared_ptr<Window>(new Window(this, *peer));
    windows_.insert(*peer);
    stats_.current_reorder_bytes += bytes;
    stats_.peak_reorder_bytes = std::max(stats_.peak_reorder_bytes, stats_.current_reorder_bytes);
    return {std::move(token)};
}

BoundedEventChannelPolicy::ReservationResult<BoundedEventChannelPolicy::Assembly>
BoundedEventChannelPolicy::try_begin(std::optional<Peer> peer, std::uint16_t, std::uint16_t total, std::string_view payload) {
    const std::lock_guard lock(mutex_);
    if (!peer) return {{}, reject(Rejection::missing_peer)};
    if (!current_.contains(*peer)) return {{}, reject(Rejection::not_current)};
    if (!valid_event_fragment_begin(total, payload, hash_)) return {{}, reject(Rejection::invalid_fragment)};
    const auto existing = by_peer_.find(*peer);
    constexpr auto bytes = Capacity::assembly_reservation_bytes;
    if ((existing != by_peer_.end() && existing->second >= capacity_.maximum_active_placements) ||
        stats_.current_assemblies >= capacity_.maximum_assemblies ||
        stats_.current_assembly_bytes > capacity_.maximum_assembly_bytes - bytes)
        return {{}, reject(Rejection::assembly_budget)};

    auto token = std::shared_ptr<Assembly>(new Assembly(this, *peer, timestamp_()));
    ++by_peer_[*peer];
    ++stats_.current_assemblies;
    stats_.current_assembly_bytes += bytes;
    stats_.peak_assemblies = std::max(stats_.peak_assemblies, stats_.current_assemblies);
    stats_.peak_assembly_bytes = std::max(stats_.peak_assembly_bytes, stats_.current_assembly_bytes);
    return {std::move(token)};
}

BoundedEventChannelPolicy::Rejection BoundedEventChannelPolicy::try_retain(const Assembly* token,
    std::uint16_t part, std::int32_t length) {
    const std::lock_guard lock(mutex_);
    if (!token || token->owner_ != this || token->released_) return reject(Rejection::invalid_reservation);
    if (!current_.contains(token->peer_)) return reject(Rejection::not_current);
    if (!valid_event_fragment_retain(part, token->retained_, length)) return reject(Rejection::invalid_length);
    token->retained_ += length;
    return Rejection::none;
}

BoundedEventChannelPolicy::Rejection BoundedEventChannelPolicy::try_allocate_completed(const Assembly* token, std::int32_t length) {
    const std::lock_guard lock(mutex_);
    if (!token || token->owner_ != this || token->released_) return reject(Rejection::invalid_reservation);
    if (!current_.contains(token->peer_)) return reject(Rejection::not_current);
    if (token->completed_) return reject(Rejection::already_completed);
    if (!valid_event_fragment_completion(length)) return reject(Rejection::invalid_length);
    token->completed_ = true;
    return Rejection::none;
}

bool BoundedEventChannelPolicy::is_expired(const Assembly* token) const {
    const std::lock_guard lock(mutex_);
    if (!token || token->owner_ != this || token->released_) return false;
    const auto now = timestamp_();
    return now >= token->started_ &&
        static_cast<std::uint64_t>(now) - static_cast<std::uint64_t>(token->started_) >= static_cast<std::uint64_t>(expiry_.count());
}

void BoundedEventChannelPolicy::release(const Assembly* token, ReleaseReason reason) {
    const std::lock_guard lock(mutex_);
    if (!token || token->owner_ != this || token->released_) return;
    token->released_ = true;
    auto entry = by_peer_.find(token->peer_);
    if (--entry->second == 0) by_peer_.erase(entry);
    --stats_.current_assemblies;
    stats_.current_assembly_bytes -= Capacity::assembly_reservation_bytes;
    if (reason == ReleaseReason::expired) ++stats_.expiries;
}

void BoundedEventChannelPolicy::release_reorder_window(const Window* token, ReleaseReason) {
    const std::lock_guard lock(mutex_);
    if (!token || token->owner_ != this || token->released_) return;
    token->released_ = true;
    if (windows_.erase(token->peer_) != 0) stats_.current_reorder_bytes -= Capacity::reorder_window_reservation_bytes;
}

BoundedEventChannelPolicy::Statistics BoundedEventChannelPolicy::statistics() const {
    const std::lock_guard lock(mutex_);
    auto result = stats_;
    result.current_peers = current_.size();
    result.prepared_peers = prepared_.size();
    return result;
}
}
