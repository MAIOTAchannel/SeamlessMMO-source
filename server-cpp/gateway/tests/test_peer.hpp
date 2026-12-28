#pragma once
#include <seamless/lnl/net_manager.hpp>
#include <map>
#include <mutex>
#include <stdexcept>

namespace seamless::test_support {
// Scenario labels name real handles. Distinct labels may have the same wire ID.
inline lnl::NetPeer test_peer(unsigned label) {
    static std::mutex mutex;
    static std::map<unsigned, lnl::NetPeer> peers;
    const std::lock_guard lock(mutex);
    if (auto found = peers.find(label); found != peers.end()) return found->second;
    lnl::NetManager listener, client;
    if (!listener.start(0, false) || !client.start(0, false))
        throw std::runtime_error("loopback peer fixture could not bind");
    auto peer = client.connect("127.0.0.1", listener.local_port(), "fixture").value();
    peers.emplace(label, peer);
    return peer;
}
}
