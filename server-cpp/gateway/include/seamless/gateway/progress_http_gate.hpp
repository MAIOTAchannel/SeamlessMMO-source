#pragma once
#include <chrono>
#include <condition_variable>
#include <cstddef>
#include <functional>
#include <mutex>
#include <memory>
#include <stdexcept>
#include <stop_token>
#include <string>

namespace seamless::gateway {
enum class NormalHttpOutcome { response, invalid_input, busy, cancelled, unavailable };
struct NormalHttpResult {
    NormalHttpOutcome outcome;
    std::string body{};
    // A typed HTTP completion sets this only after checking its DTO, before enqueuing the result.
    std::shared_ptr<bool> valid_response{};
    void reject_invalid_response() const noexcept {
        if (valid_response) *valid_response=false;
    }
};

} // namespace seamless::gateway
