#pragma once
#include "ports.hpp"
#include "recovery_admission.hpp"
#include "session.hpp"
#include <chrono>
#include <iostream>
#include <set>
#include <string>
#include <thread>
#include <vector>

namespace seamless::gateway {
// Logs every connected player out through the ordinary disconnect path before the process stops, so each
// placement is retired normally. Stopping straight away left every online player to lifecycle recovery on
// each redeploy. Kubernetes gives the pod 60 s (deploy/k8s-cpp/gateway.yaml), so the drain stops at 35 s and
// whatever has not finished by then is left to recovery as before. A failure for one player, such as a Redis
// timeout, must neither stop the others from draining nor keep the process from its ordinary stop.
template<class Iterate> void drain_sessions(Ports &ports, Iterate &iterate) {
    constexpr auto limit = std::chrono::seconds(35);
    ports.draining = true;
    const auto started = ports.clock.monotonic();
    ports.shutdown_started = started;
    const auto expired = [&] { return ports.clock.monotonic() - started >= limit; };
    const auto clients = ports.state.sessions.client_count();
    std::size_t failures = 0;
    std::set<std::string, std::less<>> reported; // Each distinct error once: an outage fails for every player.
    const auto attempt = [&](const auto &source, auto &&action) {
        try {
            action();
            return true;
        } catch (const std::exception &error) {
            ++failures;
            if (reported.size() < 16 && reported.emplace(error.what()).second)
                std::cerr << "[ERROR] Gateway drain failure: source=" << source() << ", error=" << error.what()
                          << std::endl;
            return false;
        }
    };
    std::cout << "Gateway draining before stop: clients=" << clients << std::endl;
    for (;;) {
        std::vector<PeerKey> peers;
        for (auto &session : ports.state.sessions.entries_by_client())
            peers.push_back(session.client_peer);
        for (auto peer : peers) {
            if (expired())
                break;
            const auto source = [&] { return "client peer " + std::to_string(peer.peer.id()); };
            attempt(source, [&] { remove_peer(ports, peer); });
            attempt(source, [&] { ports.disconnect(peer); });
        }
        if (!attempt([] { return "main loop iteration"; }, [&] { iterate(); }))
            std::this_thread::sleep_for(std::chrono::milliseconds(10)); // The failed iteration skipped its own sleep.
        const auto pending = normal_disconnects_in_progress(ports);
        if (ports.state.sessions.client_count() == 0 && pending == 0) {
            const auto elapsed = ports.clock.monotonic() - started;
            std::cout << "Gateway drain finished: clients=" << clients << ", failures=" << failures << ", elapsedMs="
                      << std::chrono::duration_cast<std::chrono::milliseconds>(elapsed).count() << std::endl;
            return;
        }
        if (expired()) {
            std::cout << "[WARN] Gateway drain timed out: unfinishedLogouts=" << pending
                      << ", clients=" << ports.state.sessions.client_count() << ", failures=" << failures << std::endl;
            return;
        }
    }
}
} // namespace seamless::gateway
