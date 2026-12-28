#include "seamless/lnl/net_manager.hpp"
#include <bitset>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <stdexcept>
#include <thread>
using namespace seamless::lnl;
using namespace std::chrono_literals;
using Clock = std::chrono::steady_clock;
class Policy final : public IChannelThreeFragmentPolicy {
  public:
    bool can_receive(std::uint32_t) override { return true; }
    Token try_reserve_reorder_window(std::uint32_t) override { return std::make_unique<Reservation>(); }
    Token try_begin(std::uint32_t, unsigned, unsigned count, View) override {
        return count <= 128 ? std::make_unique<Reservation>() : nullptr;
    }
    bool try_retain(Reservation &, unsigned, std::size_t) override { return true; }
    bool try_allocate_completed(Reservation &, std::size_t n) override { return n <= 60000; }
    bool is_expired(Reservation &) override { return false; }
    void release(Token, ReleaseReason) noexcept override {}
    void release_reorder_window(Token, ReleaseReason) noexcept override {}
};
static Bytes message(unsigned n) {
    Bytes data(n == 7 ? 50000 : 32);
    for (unsigned i = 0; i < 4; ++i)
        data[i] = static_cast<std::uint8_t>(n >> (8 * i));
    for (std::size_t i = 4; i < data.size(); ++i)
        data[i] = static_cast<std::uint8_t>(n + i);
    return data;
}
int main(int argc, char **argv) {
    if (argc != 4)
        return 1;
    bool server = std::string(argv[1]) == "server";
    auto port = static_cast<std::uint16_t>(std::stoi(argv[2]));
    std::string mode = argv[3];
    Settings cfg;
    cfg.mtu_discovery = mode != "fixed-mtu";
    if (mode == "wrap")
        cfg.update_time = 3ms;
    cfg.allow_peer_address_change = true;
    cfg.disconnect_timeout = 2500ms;
    cfg.channel_three_policy = std::make_shared<Policy>();
    NetManager net(cfg);
    if (!net.start(server ? port
                          : (mode == "simultaneous" ? static_cast<std::uint16_t>(port + 1) : 0),
                   false))
        return 2;
    std::optional<NetPeer> remote;
    auto target = static_cast<std::uint16_t>(port + (server && mode == "simultaneous" ? 1
                                                     : !server && (mode == "migration" || ((mode == "loss" || mode == "wrap") && std::getenv("LNL_IMPAIRMENT_SEED"))) ? 2
                                                                                      : 0));
    if ((!server || mode == "simultaneous") &&
        !net.connect("127.0.0.1", target, mode == "reject" ? "incorrect" : "interop"))
        return 3;
    constexpr unsigned wrap_total = 40000;
    std::bitset<wrap_total> wrap_seen;
    unsigned wrap_received = 0, wrap_latest_count = 0;
    int wrap_latest = -1;
    std::bitset<40> unordered;
    int latest = -1;
    unsigned sent = 0, received = 0, connects = 0;
    bool migrated = false;
    std::array<unsigned, 4> next_seq{0, 1, 2, 3};
    bool finished = false, closing = false, unreliable = false, sequenced = false;
    auto start = Clock::now(), next = start;
    while (!finished && Clock::now() - start < 65s) {
        net.poll_events([&](const Event &e) {
            switch (e.type) {
            case EventType::request:
                net.accept_if_key(e, "interop");
                break;
            case EventType::connected:
                if (mode == "reject")
                    throw std::runtime_error("unexpected accept");
                if ((mode == "limit" || mode == "loss") && !net.activate_channel_three(e.peer))
                    throw std::runtime_error("activate");
                if (mode == "fixed-mtu") {
                    if (net.mtu(e.peer) != 1024 || !net.activate_channel_three(e.peer))
                        throw std::runtime_error("bounded peer MTU");
                    std::puts("fixed peer MTU=1024");
                }
                remote = e.peer;
                if (mode == "state" && server) {
                    if (!net.is_connected(e.peer) ||
                        !net.send(e.peer, Bytes{77}, 0, DeliveryMethod::reliable_ordered))
                        throw std::runtime_error("connection-state setup");
                    auto until = Clock::now() + 2s;
                    while (net.is_connected(e.peer) && Clock::now() < until)
                        std::this_thread::sleep_for(1ms);
                    if (net.connection_state(e.peer) != ConnectionState::disconnected)
                        throw std::runtime_error("remote state before disconnect event");
                    std::puts("pre-poll state=Disconnected");
                }
                ++connects;
                break;
            case EventType::disconnected:
                if (mode == "simultaneous" && !remote)
                    break;
                if (mode == "reconnect" && connects < 2)
                    break;
                if (mode == "limit") {
                    finished = server ? e.reason == DisconnectReason::invalid_protocol : true;
                    break;
                }
                if (mode == "reject")
                    finished = server || e.reason == DisconnectReason::rejected;
                else if (mode == "timeout")
                    finished = server && e.reason == DisconnectReason::timeout;
                else
                    finished = server ? e.reason == DisconnectReason::remote : closing;
                break;
            case EventType::address_changed:
                migrated = e.previous_endpoint && net.remote_endpoint(e.peer) != e.previous_endpoint;
                break;
            case EventType::received:
                if (mode == "state") {
                    if (server || e.data != Bytes{77} || !net.disconnect(e.peer))
                        throw std::runtime_error("state signal");
                    closing = true;
                    break;
                }
                if (mode == "wrap") {
                    if (e.data.size() != 4)
                        throw std::runtime_error("wrap size");
                    unsigned value = 0;
                    for (unsigned i = 0; i < 4; ++i)
                        value |= static_cast<unsigned>(e.data[i]) << (i * 8);
                    if (value >= wrap_total)
                        throw std::runtime_error("wrap value");
                    if (e.method == DeliveryMethod::reliable_unordered && e.channel == 2 &&
                        !wrap_seen.test(value)) {
                        wrap_seen.set(value);
                        ++wrap_received;
                    } else if (e.method == DeliveryMethod::reliable_sequenced && e.channel == 1 &&
                               static_cast<int>(value) > wrap_latest) {
                        wrap_latest = static_cast<int>(value);
                        ++wrap_latest_count;
                    } else
                        throw std::runtime_error("wrap method, duplicate or sequence");
                    // One intermediate latest-value echo is deliberately omitted at the
                    // historical stall boundary. Only the final latest value is mandatory.
                    bool omit = e.method == DeliveryMethod::reliable_sequenced && value == 30783;
                    if (server && !omit && !net.send(e.peer, e.data, e.channel, e.method))
                        throw std::runtime_error("wrap echo");
                    break;
                }
                if (mode == "limit") {
                    std::fputs("over-limit delivery\n", stderr);
                    std::exit(9);
                }
                if (mode == "migration") {
                    if (server) {
                        if (migrated)
                            net.send(e.peer, Bytes{1}, 0, DeliveryMethod::unreliable);
                    } else {
                        if (e.data != Bytes{1})
                            throw std::runtime_error("migration echo");
                        finished = true;
                        closing = true;
                        net.disconnect(e.peer);
                    }
                    break;
                }
                if (server) {
                    if (!net.send(e.peer, e.data, e.channel, e.method))
                        throw std::runtime_error("echo");
                } else if (e.method == DeliveryMethod::reliable_unordered) {
                    if (e.data.empty() || e.data[0] >= unordered.size() || e.channel != 2 ||
                        unordered.test(e.data[0]) || e.data != message(e.data[0]))
                        throw std::runtime_error("unordered echo");
                    unordered.set(e.data[0]);
                } else if (e.method == DeliveryMethod::reliable_sequenced) {
                    if (e.data.size() != 1 || e.channel != 1 || e.data[0] <= latest ||
                        e.data[0] >= 40)
                        throw std::runtime_error("latest echo");
                    latest = e.data[0];
                } else if (e.method == DeliveryMethod::unreliable)
                    unreliable = e.channel == 0 && e.data == Bytes{91};
                else if (e.method == DeliveryMethod::sequenced)
                    sequenced = e.channel == 1 && e.data == Bytes{92};
                else {
                    auto &expected = next_seq.at(e.channel);
                    if (e.data != message(expected))
                        throw std::runtime_error("reliable echo mismatch");
                    expected += 4;
                    ++received;
                }
            }
        });
        if (server && mode == "reject" && Clock::now() - start > 4s)
            finished = true;
        if (!server && remote && !closing && mode != "state") {
            if (mode == "timeout")
                std::_Exit(0);
            if (mode == "fixed-mtu" || mode == "stop" || mode == "simultaneous" || mode == "reconnect") {
                if (net.connect("127.0.0.1", target, "interop") != remote)
                    return 6;
                if (mode == "reconnect" && connects == 1) {
                    auto previous = *remote;
                    net.disconnect(previous);
                    remote.reset();
                    auto fresh = net.connect("127.0.0.1", target, "interop");
                    if (!fresh || fresh == previous)
                        return 7;
                } else {
                    net.stop();
                    finished = true;
                }
            } else if (mode == "wrap") {
                if (sent < wrap_total && wrap_received == sent && Clock::now() >= next) {
                    for (unsigned n = 0; n < 64 && sent < wrap_total; ++n, ++sent) {
                        Bytes b(4);
                        for (unsigned i = 0; i < 4; ++i)
                            b[i] = static_cast<std::uint8_t>(sent >> (i * 8));
                        if (!net.send(*remote, b, 2, DeliveryMethod::reliable_unordered) ||
                            !net.send(*remote, b, 1, DeliveryMethod::reliable_sequenced))
                            return 11;
                    }
                    if (sent == 32704) next = Clock::now() + 750ms;
                    net.trigger_update();
                }
                if (wrap_received == wrap_total && wrap_latest == static_cast<int>(wrap_total) - 1) {
                    closing = true;
                    net.disconnect(*remote);
                }
            } else if (mode == "limit") {
                if (sent == 0 && Clock::now() - start > 500ms) {
                    if (!net.send(*remote, Bytes(61000), 3, DeliveryMethod::reliable_ordered))
                        return 8;
                    ++sent;
                }
            } else if (mode == "migration") {
                if (Clock::now() >= next) {
                    net.send(*remote, Bytes{1}, 0, DeliveryMethod::unreliable);
                    next = Clock::now() + 100ms;
                }
            } else {
                if (sent < 220 && Clock::now() >= next) {
                    if (!net.send(*remote, message(sent), sent % 4, DeliveryMethod::reliable_ordered))
                        return 4;
                    if (sent < 40 &&
                        (!net.send(*remote, message(sent), 2, DeliveryMethod::reliable_unordered) ||
                         !net.send(*remote, Bytes{static_cast<std::uint8_t>(sent)}, 1,
                                   DeliveryMethod::reliable_sequenced)))
                        return 10;
                    ++sent;
                    const auto cadence = std::getenv("LNL_IMPAIRMENT_SEED") ? 10ms : 100ms;
                    next = Clock::now() + (sent == 100 ? 750ms : cadence);
                }
                if (!unreliable)
                    net.send(*remote, Bytes{91}, 0, DeliveryMethod::unreliable);
                if (!sequenced)
                    net.send(*remote, Bytes{92}, 1, DeliveryMethod::sequenced);
                if (received == 220 && unreliable && sequenced && unordered.all() && latest == 39) {
                    closing = true;
                    net.disconnect(*remote);
                }
            }
        }
        std::this_thread::sleep_for(5ms);
    }
    if (closing)
        std::this_thread::sleep_for(1500ms);
    std::printf("%s %s %s received=%u\n", finished ? "PASS" : "FAIL", argv[1], argv[3], received);
    if (mode == "loss" && !server)
        std::printf("unordered=%zu latest=%d\n", unordered.count(), latest);
    if (mode == "wrap") {
        std::printf("unordered=%u latest=%d latest_received=%u\n", wrap_received, wrap_latest,
                    wrap_latest_count);
        finished = finished && wrap_received == wrap_total && wrap_latest_count > 32768 &&
                   wrap_latest == 39999;
    }
    return finished ? 0 : 5;
}
