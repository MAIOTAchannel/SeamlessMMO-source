#include "test_peer.hpp"
using seamless::test_support::test_peer;
#include <seamless/gateway/recovery_connections.hpp>
#include <gtest/gtest.h>

namespace seamless::gateway {
namespace {
struct Sink : SendPort {
    bool enqueue(PeerKey, lnl::View, unsigned, lnl::DeliveryMethod) override { return true; }
    void flush() override {}
};

TEST(RecoveryConnections, OnlyDisconnectedPendingPeerAllowsAnotherConnect) {
    Sink sink;
    Ports ports(sink);
    const Endpoint address{"127.0.0.1", 1234};
    const PeerKey peer{SocketSide::zone, test_peer(1), 1};
    unsigned attempts{};
    ports.connect_zone = [&](const auto &, auto) -> std::optional<PeerKey> {
        ++attempts;
        return {};
    };
    using State = PeerConnectionState;
    for (auto state : {State::outgoing, State::connected, State::shutdown_requested,
                       State::endpoint_change, State::disconnected}) {
        ports.state.zones.pending[address] = peer;
        ports.peer_connection_state = [&](PeerKey key) {
            EXPECT_EQ(key, peer);
            return state;
        };
        ensure_recovery_connection(ports, "manager", "zone", address);
        EXPECT_EQ(attempts, state == State::disconnected ? 1u : 0u);
        EXPECT_EQ(ports.state.zones.pending.contains(address), state != State::disconnected);
    }
    // The socket id is reused, but the pending entry still refers to its old incarnation.
    const PeerKey current{peer.side, peer.peer, peer.incarnation + 1};
    ports.state.zones.pending[address] = peer;
    ports.peer_connection_state = [&](PeerKey key) {
        return key == current ? State::connected : State::stale;
    };
    ensure_recovery_connection(ports, "manager", "zone", address);
    EXPECT_EQ(attempts, 2u);
    EXPECT_FALSE(ports.state.zones.pending.contains(address));
}
}
}
