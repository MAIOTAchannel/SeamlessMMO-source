#include "seamless/lnl/net_manager.hpp"
#include <algorithm>
#include <chrono>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <thread>
using namespace seamless::lnl;
using namespace std::chrono_literals;
int main(int argc, char **argv) {
    if (argc != 3)
        return 2;
    std::filesystem::path dir = argv[1];
    int target = std::stoi(argv[2]);
    Settings cfg;
    cfg.channels_count = 3;
    NetManager server(cfg);
    if (!server.start(29660, false))
        return 2;
    std::ofstream(dir / "ready") << 1;
    int active = 0, peak = 0, minimum = target, total = 0, closed = 0;
    auto start = std::chrono::steady_clock::now(), next = start;
    while (std::chrono::steady_clock::now() - start < 380s) {
        server.poll_events([&](const Event &e) {
            if (e.type == EventType::request)
                server.accept_if_key(e, "scale");
            if (e.type == EventType::connected) {
                ++total;
                ++active;
                peak = std::max(peak, active);
            }
            if (e.type == EventType::disconnected) {
                ++closed;
                --active;
            }
        });
        if (std::filesystem::exists(dir / "hold"))
            minimum = std::min(active, minimum);
        auto now = std::chrono::steady_clock::now();
        if (now >= next) {
            std::cout << "ms="
                      << std::chrono::duration_cast<std::chrono::milliseconds>(now - start).count()
                      << " active=" << active << " total=" << total << " closed=" << closed
                      << std::endl;
            next += 1s;
        }
        if (std::filesystem::exists(dir / "done"))
            break;
        std::this_thread::sleep_for(2ms);
    }
    std::cout << "SUMMARY server=cpp target=" << target << " active=" << active << " peak=" << peak
              << " hold_min=" << minimum << " closed=" << closed << std::endl;
    std::ofstream(dir / "udp-before-server-stop") << std::ifstream("/proc/net/snmp").rdbuf();
    std::ofstream(dir / "sockets-before-server-stop") << std::ifstream("/proc/net/udp").rdbuf();
    server.stop();
    std::ofstream(dir / "udp-after-server-stop") << std::ifstream("/proc/net/snmp").rdbuf();
    return total == target && active == target && minimum == target && closed == 0 ? 0 : 4;
}
