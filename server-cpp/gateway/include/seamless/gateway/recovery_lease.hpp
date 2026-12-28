#pragma once
#include <future>
#include <atomic>
#include <memory>
#include <seamless/common/http.hpp>

namespace seamless::gateway {
struct OutboxLeaseProof {
    std::string holder_id, request_id, zone_id;
    std::int64_t runtime_generation{};
    std::string user_id;
    std::int64_t session_epoch{};
    std::string placement_id, mode;
    std::int64_t fencing_token{}, expires_ms{};
};
std::optional<std::string> lease_validation_body(const OutboxLeaseProof &,std::int64_t now_ms);
bool matches_lease_response(const common::HttpResult &,const OutboxLeaseProof &);
}
namespace seamless::gateway {
class Ports;
class RecoveryHttpSlots;
class OutboxLeaseClient {
    std::shared_ptr<RecoveryHttpSlots> workers_;
    std::shared_ptr<std::atomic_uint> retained_;
    std::string endpoint_,credential_;
public:
    explicit OutboxLeaseClient(Ports &);
    std::future<bool> validate(OutboxLeaseProof,
        std::chrono::steady_clock::time_point deadline = std::chrono::steady_clock::time_point::max(),
        std::stop_token cancellation = {}) const;
};
void register_outbox_validation(Ports &);
}
