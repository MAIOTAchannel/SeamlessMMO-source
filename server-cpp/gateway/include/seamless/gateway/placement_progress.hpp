#pragma once
#include "progress_snapshot.hpp"
#include <functional>
#include <stop_token>
#include <chrono>
namespace seamless::gateway {
class NormalProgressHttp;
enum class PlacementOperation { prepare, activate, cancel, close, orphan_close, switch_zone };
struct ProgressPlacement {
    RemoteProgressConsumer consumer;
    std::string placement_id, zone_id, zone_name;
};
struct PlacementRequest {
    PlacementOperation operation{};
    ProgressPlacement source, destination;
    std::int64_t sequence{}, expired_seconds{};
    std::string transfer_id, handoff_id, payload_hash;
};
struct PlacementResponse {
    std::string outcome, placement_id, message;
};
class NormalPlacementTransport {
    NormalProgressHttp &client_;
public:
    explicit NormalPlacementTransport(NormalProgressHttp &client) : client_(client) {}
    void submit(const PlacementRequest &, std::stop_token, std::chrono::steady_clock::time_point,
                std::function<void(PlacementResponse)>);
};
}
