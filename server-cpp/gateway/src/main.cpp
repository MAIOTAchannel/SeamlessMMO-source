#include <seamless/gateway/config.hpp>
#include <seamless/gateway/drain.hpp>
#include <seamless/gateway/progress_security.hpp>
#include <seamless/gateway/metrics.hpp>
#include <seamless/gateway/transport.hpp>
#include <seamless/common/shutdown.hpp>
#include <algorithm>
#include <string_view>
#include <cstdlib>
#include <iostream>
#include <thread>
#include <filesystem>
#include <unistd.h>
#include <fcntl.h>

using namespace seamless;
namespace {
// Names follow LiteNetLib's DisconnectReason where a C# counterpart exists.
const char *disconnect_reason_name(lnl::DisconnectReason reason) {
    using enum lnl::DisconnectReason;
    switch (reason) {
    case local: return "DisconnectPeerCalled";
    case remote: return "RemoteConnectionClose";
    case timeout: return "Timeout";
    case rejected: return "ConnectionRejected";
    case attempts: return "ConnectionFailed";
    case invalid_protocol: return "InvalidProtocol";
    case peer_not_found: return "PeerNotFound";
    case resource_limit: return "ResourceLimit";
    case channel_three_handler_fault: return "ChannelThreeHandlerFault";
    case reconnect: return "Reconnect";
    case peer_to_peer_connection: return "PeerToPeerConnection";
    }
    return "Unknown";
}
// Linux environment values are bytes. .NET decodes malformed UTF-8 to U+FFFD
// before Encoding.UTF8.GetByteCount, once for each maximal ill-formed subpart.
std::size_t environment_utf8_bytes(std::string_view input) {
    std::size_t bytes = 0;
    while (!input.empty() && bytes <= 256) {
        const auto lead = static_cast<unsigned char>(input.front());
        input.remove_prefix(1);
        if (lead <= 0x7f) { ++bytes; continue; }
        if (lead < 0xc2 || lead > 0xf4) { bytes += 3; continue; }
        const unsigned width = lead <= 0xdf ? 2 : lead <= 0xef ? 3 : 4;
        unsigned consumed = 1;
        while (consumed < width && !input.empty()) {
            const auto c = static_cast<unsigned char>(input.front());
            if (c < 0x80 || c > 0xbf) break;
            if (consumed == 1 && ((lead == 0xe0 && c < 0xa0) || (lead == 0xed && c > 0x9f) ||
                                  (lead == 0xf0 && c < 0x90) || (lead == 0xf4 && c > 0x8f))) break;
            input.remove_prefix(1);
            ++consumed;
        }
        bytes += consumed == width ? width : 3;
    }
    return bytes;
}
// PrivateRuntimeControl.Start validates the configuration before checking the OS.
const char *private_control_failure() {
    const char *pipe = std::getenv("SEAMLESS_RUNTIME_CONTROL_PIPE");
    const char *token = std::getenv("SEAMLESS_RUNTIME_CONTROL_TOKEN");
    const char *id = std::getenv("SEAMLESS_RUNTIME_CONTROL_ID");
    if (!pipe && !token && !id) return nullptr;
    auto valid_name = [](const char *value) {
        const std::string_view name(value ? value : "");
        return !name.empty() && name.size() <= 128 && std::ranges::all_of(name, [](char c) {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                   (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
        });
    };
    const auto bytes = token ? environment_utf8_bytes(token) : 0;
    if (!valid_name(pipe) || !valid_name(id) || bytes < 32 || bytes > 256)
        return "InvalidOperationException";
    return "PlatformNotSupportedException";
}
void check_admin_store(const gateway::Options &config) {
    if (gateway::dotnet_is_null_or_whitespace(config.admin_world_store))
        throw std::invalid_argument("Invalid SEAMLESS_ADMIN_WORLD_STORE");
    std::filesystem::create_directories(config.admin_world_store);
    auto path = (std::filesystem::path(config.admin_world_store) / ".write-probe-XXXXXX").string();
    int fd = mkstemp(path.data());
    if (fd < 0)
        throw std::invalid_argument("Invalid SEAMLESS_ADMIN_WORLD_STORE");
    bool removed = unlink(path.c_str()) == 0;
    bool written = write(fd, "x", 1) == 1 && fsync(fd) == 0;
    bool closed = close(fd) == 0;
    if (!removed || !written || !closed)
        throw std::invalid_argument("Invalid SEAMLESS_ADMIN_WORLD_STORE");
    if (!config.admin_build_queue.empty())
        std::filesystem::create_directories(config.admin_build_queue);
}
} // namespace
int main(int argc, char **) {
    bool running = false;
    try {
        if (argc > 1)
            std::cout << "[WARN] Ignoring command-line arguments; use environment variables.\n";
        auto config = gateway::read_options([](const char *name) -> std::optional<std::string> {
            if (auto p = std::getenv(name))
                return p;
            return {};
        });
        check_admin_store(config);
        common::ShutdownSignal shutdown;
        gateway::GatewayMetrics metrics;
        auto policy = std::make_shared<gateway::EventPolicy>(config.max_placements, config.max_zones);
        gateway::Transport transport(config.key, policy);
        gateway::Ports ports(transport, config);
        ports.metrics = &metrics;
        transport.bind(ports);
        register_units(ports);
        ports.on(gateway::Stage::gauges, [&] {
            auto set = [&](const char *name, std::size_t n, const common::Metrics::Labels &labels = {}) {
                metrics.at(name).set(static_cast<double>(n), labels);
            };
            set("gateway_client_sessions", ports.state.sessions.client_count());
            set("gateway_zone_connections", ports.state.zones.size());
            set("gateway_connected_peers", transport.connected_count());
            set("gateway_deferred_control_sends", ports.state.sends.size());
            set("gateway_pending_zone_queries", ports.state.routes.queries.size());
            auto u = policy->usage();
            set("gateway_zone_event_assemblies", u.assemblies, {"current"});
            set("gateway_zone_event_assemblies", u.peak_assemblies, {"peak"});
            constexpr unsigned assembly_bytes = 35 * 1024 + 35 * 8 + 34816 + 256;
            set("gateway_zone_event_assembly_bytes", u.assemblies * assembly_bytes, {"current"});
            set("gateway_zone_event_assembly_bytes", u.peak_assemblies * assembly_bytes, {"peak"});
            set("gateway_zone_event_reorder_bytes", u.windows * 64 * (1024 + 64), {"current"});
            set("gateway_zone_event_reorder_bytes", u.peak_windows * 64 * (1024 + 64), {"peak"});
            set("gateway_zone_event_rejects", u.rejects);
            set("gateway_zone_event_expiries", u.expiries);
        });
        ports.start();
        transport.peer_event = [&](gateway::PeerKey peer, const lnl::Event &event) {
            if (event.type == lnl::EventType::address_changed && event.previous_endpoint) {
                metrics.at("gateway_peer_address_changes_total").add();
                std::cout << "Client address changed from " << event.previous_endpoint->first << ':'
                          << event.previous_endpoint->second << std::endl;
            }
            if (event.type == lnl::EventType::disconnected) {
                const bool client = peer.side == gateway::SocketSide::client;
                // GatewayExecutableRun.cs:457-466 logs the reason for both sockets.
                std::cout << (client ? "Client" : "Zone") << " peer disconnected: id=" << peer.peer.id()
                          << ", reason=" << disconnect_reason_name(event.reason) << std::endl;
                metrics.at("gateway_disconnects_total").add(1, {client ? "client" : "zone"});
            }
        };
        transport.start(config.client_port, config.zone_port);
        tick(ports);
        common::HttpServerOptions http;
        http.address = "0.0.0.0";
        http.port = config.metrics_port;
        // Stop order is drain (35 s), this server (5 s), then workers (5 s). Together they must stay under the
        // pod's 60 s, so a slow scrape may not use the default 30 s.
        http.shutdown_timeout = std::chrono::seconds(5);
        common::HttpServer server(http);
        server.route(common::http::verb::get, "/metrics", [&](const auto &, const auto &) {
            return common::response(common::http::status::ok, metrics.render() + common::render_process_metrics(),
                                    "text/plain; version=0.0.4; charset=utf-8");
        });
        server.start();
        std::cout << "Gateway metrics on TCP " << http.port << " (/metrics)\n"
                  << "Gateway listening on UDP " << config.client_port << " (clients) / UDP "
                  << config.zone_port << " (zones), loop sleep " << config.sleep.count() << "ms" << std::endl;
        running = true;
        using Seconds = std::chrono::duration<double>;
        auto previous = ports.clock.monotonic();
        auto due = previous;
        struct BackpressureWarning {
            std::uint64_t drops{};
            std::chrono::steady_clock::time_point at{};
        } backpressure_warned[2];
        if (auto failure = private_control_failure()) {
            std::cerr << "[FATAL] Gateway main loop terminated with unhandled exception: " << failure << std::endl;
            server.stop();
            ports.stop();
            return 1;
        }
        auto iterate = [&] {
            auto now = ports.clock.monotonic();
            metrics.at("gateway_loop_interval_seconds").observe(Seconds(now - previous).count());
            previous = now;
            tick(ports);
            bool collect = now >= due;
            if (collect) {
                housekeeping(ports);
                due = now + std::chrono::milliseconds(15);
            }
            transport.flush();
            if (collect)
                for (auto side : {gateway::SocketSide::client, gateway::SocketSide::zone}) {
                    auto s = transport.statistics(side);
                    std::string label = side == gateway::SocketSide::client ? "client" : "zone";
                    metrics.at("gateway_litenetlib_packets")
                        .set(static_cast<double>(s.received), {"in", label});
                    metrics.at("gateway_litenetlib_packets").set(static_cast<double>(s.sent), {"out", label});
                    metrics.at("gateway_litenetlib_bytes")
                        .set(static_cast<double>(s.bytes_received), {"in", label});
                    metrics.at("gateway_litenetlib_bytes")
                        .set(static_cast<double>(s.bytes_sent), {"out", label});
                    metrics.at("gateway_litenetlib_packet_loss_percent")
                        .set(s.sent ? static_cast<double>(100 * s.packet_loss / s.sent) : 0.0, {label});
                    metrics.at("gateway_litenetlib_packet_loss")
                        .set(static_cast<double>(s.packet_loss), {label});
                    metrics.at("gateway_litenetlib_receive_backpressure_drops")
                        .set(static_cast<double>(s.backpressure_drops), {label});
                    auto &warned = backpressure_warned[side == gateway::SocketSide::client ? 0 : 1];
                    if (s.backpressure_drops > warned.drops && now - warned.at >= std::chrono::seconds(1)) {
                        std::cout << "[WARN] Receive backlog full on the " << label << " socket: refused "
                                  << s.backpressure_drops - warned.drops
                                  << " data packets (senders retransmit reliable data)." << std::endl;
                        warned = {s.backpressure_drops, now};
                    }
                }
            metrics.at("gateway_loop_work_duration_seconds")
                .observe(Seconds(ports.clock.monotonic() - now).count());
            std::this_thread::sleep_for(config.sleep);
        };
        while (!shutdown.stop_requested())
            iterate();
        gateway::drain_sessions(ports, iterate);
        server.stop();
        ports.stop();
        return 0;
    } catch (const gateway::GatewaySecurityConfigurationError &ex) {
        std::cerr << "[FATAL] Gateway security configuration rejected: " << ex.what() << '\n';
        return 78;
    } catch (const std::exception &ex) {
        if (running) {
            std::cerr << "[ERROR] Gateway loop failed\n";
            return 1;
        }
        std::cerr << "[FATAL] Gateway startup failed: ";
        if (auto config = dynamic_cast<const std::invalid_argument *>(&ex))
            std::cerr << config->what();
        else
            std::cerr << "InvalidOperationException";
        std::cerr << std::endl;
        return 78;
    }
}
