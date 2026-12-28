#pragma once

#include <seamless/gameshared/bounded_event_channel_policy.hpp>
#include <seamless/lnl/net_manager.hpp>
#include <packets.hpp>

namespace seamless::zone {
// GatewayConnector.TryActivateBoundedEventPeer. The LNL policy owns the reorder
// reservation; the caller publishes its prepared peer only after activation.
template<class LookupMtu, class Prepare, class Activate, class Invalidate, class Purge>
bool activate_event_peer(lnl::NetPeer peer, LookupMtu lookup_mtu, Prepare prepare,
                         Activate activate, Invalidate invalidate, Purge purge) {
    if (lookup_mtu(peer) != gameshared::BoundedEventChannelCapacity::fixed_mtu || !prepare(peer))
        return false;
    try {
        if (activate(peer))
            return true;
    } catch (...) {
        // C# invalidates the prepared peer after an activation exception too.
    }
    invalidate(peer);
    try {
        purge(peer);
    } catch (...) {
        // The prepared peer has already been invalidated.
    }
    return false;
}

gameshared::BoundedEventChannelCapacity resolve_event_capacity(std::optional<std::string_view> placements,
    std::optional<std::string_view> current_peers, std::int32_t serialized_placements);
class ZoneEventChannel final : public lnl::IChannelThreeFragmentPolicy {
public:
    using Policy = gameshared::BoundedEventChannelPolicy;
    explicit ZoneEventChannel(gameshared::BoundedEventChannelCapacity capacity);
    Policy::Statistics statistics() const { return policy_.statistics(); }
    bool authenticate(lnl::NetManager&, lnl::NetPeer);
    void invalidate(lnl::NetManager&, lnl::NetPeer);
    bool can_receive(std::uint32_t) override;
    lnl::Token try_reserve_reorder_window(std::uint32_t) override;
    lnl::Token try_begin(std::uint32_t, unsigned, unsigned, lnl::View) override;
    bool try_retain(lnl::Reservation&, unsigned, std::size_t) override;
    bool try_allocate_completed(lnl::Reservation&, std::size_t) override;
    bool is_expired(lnl::Reservation&) override;
    void release(lnl::Token, lnl::ReleaseReason) override;
    void release_reorder_window(lnl::Token, lnl::ReleaseReason) override;
private:
    Policy policy_;
};
using TerminalHandler = std::function<void(lnl::NetPeer, netpacket::packets::ZoneProgressEventTerminal2Packet)>;
bool receive_zone_event(const lnl::Event&, bool current, const TerminalHandler&);
using PrepareEventPeer = std::function<bool(lnl::NetPeer)>;
using InvalidateEventPeer = std::function<void(lnl::NetPeer)>;
bool activate_event_peer(lnl::NetManager& manager, lnl::NetPeer peer,
                         const PrepareEventPeer& prepare, const InvalidateEventPeer& invalidate);
}




