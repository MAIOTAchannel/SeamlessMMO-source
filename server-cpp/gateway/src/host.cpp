#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/topology.hpp>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/recovery.hpp>
#include <seamless/gateway/admin.hpp>
#include <seamless/gateway/transfer.hpp>

namespace seamless::gateway {
void Ports::register_executor(std::string name, ExecutorHooks hooks) {
    if (stopping_)
        throw std::logic_error("Gateway executors are stopping");
    if (name.empty() || !hooks.close_intake || !hooks.request_stop || !hooks.join_until)
        throw std::invalid_argument("Incomplete gateway executor registration");
    for (const auto &entry : executors_)
        if (entry.first == name)
            throw std::invalid_argument("Duplicate gateway executor name");
    executors_.emplace_back(std::move(name), std::move(hooks));
}
void Ports::start() {
    auto generation = ++next_generation_;
    std::uint64_t idle = 0;
    if (!active_generation_.compare_exchange_strong(idle, generation))
        throw std::runtime_error("Gateway already running");
    state.generation = generation;
    started_ = true;
    try {
        boot_utc = clock.utc();
        for (auto &phase : startup_)
            for (auto &callback : phase)
                callback();
    } catch (...) {
        stop();
        throw;
    }
}
void Ports::stop() noexcept {
    if (!std::exchange(started_, false))
        return;
    stopping_ = true;
    for (auto &entry : executors_)
        entry.second.close_intake();
    for (auto &entry : executors_)
        entry.second.request_stop();
    for (std::size_t i = 0; i < shutdown_.size(); ++i) {
        auto phase = static_cast<Stop>(i);
        if (phase == Stop::transient_state) {
            const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
            bool timed_out = false;
            for (auto &[name, hooks] : executors_) {
                if (!hooks.join_until(deadline)) {
                    std::fprintf(stderr, "[FATAL] Gateway worker did not exit within 5 seconds: %s\n", name.c_str());
                    timed_out = true;
                }
            }
            if (timed_out)
                std::_Exit(EXIT_FAILURE);
            executors_.clear();
        }
        for (auto &callback : shutdown_[i]) {
            try {
                callback();
            } catch (...) {
            }
        }
    }
    // Stop::transient_state has run after stores, with this generation still reserved.
    state.generation = 0;
    active_generation_ = 0;
}
void register_units(Ports &ports) {
    register_session(ports);
    register_placement(ports);
    register_stores(ports);
    register_topology(ports);
    register_social(ports);
    register_gameshared(ports);
    register_progress(ports);
    register_recovery(ports);
    register_admin(ports);
    register_transfer(ports);
}
void tick(Ports &ports) {
    ports.workers.rethrow_failure();
    ports.run(Stage::starter_town);
    ports.run(Stage::client_poll);
    ports.run(Stage::zone_poll);
    ports.run(Stage::channel_activation);
    ports.run(Stage::zone_event_completion);
    ports.run(Stage::zone_event_tick);
    ports.run(Stage::gather_authority);
    ports.run(Stage::gather_permit);
    ports.run(Stage::gather_recovery);
    ports.run(Stage::lifecycle_recovery);
    ports.run(Stage::replacement_tick);
    ports.run(Stage::replacement_disconnect);
    ports.run(Stage::replacement_diagnostic);
    ports.run(Stage::fresh_auth);
    ports.run(Stage::remote_transfer);
    ports.run(Stage::exhausted_disconnect);
    ports.run(Stage::player_query);
    ports.run(Stage::npc_query);
    // The published artifact is Remote-only. Legacy save has no tick.
    ports.run(Stage::remote_progress);
    ports.run(Stage::replacement_successor);
    ports.run(Stage::fresh_auth_drain);
    ports.run(Stage::realtime);
    ports.run(Stage::targeted);
    ports.run(Stage::ghost_refresh);
    ports.run(Stage::admin_refresh);
    ports.run(Stage::ghost_drain);
    ports.run(Stage::lease_renewal);
}
void housekeeping(Ports &ports) {
    ports.run(Stage::transfer_timeout);
    ports.run(Stage::party_invite);
    ports.run(Stage::recovery_attempt);
    ports.run(Stage::recovery_disconnect);
    ports.run(Stage::housekeeping_lease);
    ports.run(Stage::admin_timeout);
    ports.run(Stage::gauges);
}
} // namespace seamless::gateway
