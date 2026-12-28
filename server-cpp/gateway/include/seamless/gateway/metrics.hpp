#pragma once
#include <seamless/common/metrics.hpp>
#include <span>
#include <array>
#include <atomic>
#include <unordered_map>

namespace seamless::gateway {
enum class SocketSide;
struct GatewayMetrics {
    common::Metrics registry;
    std::map<std::string, common::Metrics::Metric> families;
    GatewayMetrics();
    ~GatewayMetrics();
    void receive_packet(SocketSide side, unsigned channel, std::size_t bytes);
    void receive_outcome(SocketSide side, unsigned channel, std::span<const std::uint8_t> data, bool ok);
    void dispatch_control(bool client, std::uint64_t hash) {
        const auto it = payload_categories_.find(hash);
        if (it != payload_categories_.end() && !it->second.control_name.empty())
            at("gateway_control_packets_total").add(1, {it->second.control_name, "in", client ? "client" : "zone"});
    }
    void send_outcome(SocketSide side, unsigned channel, std::span<const std::uint8_t> data, bool ok);
    std::string render() const;
    const common::Metrics::Metric &at(const std::string &name) const { return families.at(name); }
  private:
    struct SendSamples {
        common::Metrics::Metric::Child packets, bytes, route_packets, route_bytes;
        SendSamples(common::Metrics::Metric::Child packet_child, common::Metrics::Metric::Child byte_child,
                    common::Metrics::Metric::Child route_packet_child, common::Metrics::Metric::Child route_byte_child)
            : packets(std::move(packet_child)), bytes(std::move(byte_child)), route_packets(std::move(route_packet_child)),
              route_bytes(std::move(route_byte_child)) {}
    };
    struct PayloadType {
        const char *category;
        std::string control_name;
    };
    std::unordered_map<std::uint64_t, PayloadType> payload_categories_;
    static constexpr std::size_t send_sample_slots_ = 2 * 4 * 7 * 2;
    std::array<std::atomic<SendSamples *>, send_sample_slots_> send_samples_{};
    SendSamples &send_samples(SocketSide side, unsigned channel, const char *category, bool ok);
    const char *payload_category(std::span<const std::uint8_t> data) const;
};
} // namespace seamless::gateway
