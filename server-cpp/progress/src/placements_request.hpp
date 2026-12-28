#pragma once
#include <cstdint>
#include <optional>
#include <string>

namespace seamless::progress::placements {
struct Consumer {
    std::string user, auth, claim, gateway;
    std::int64_t session{}, epoch{}, token{};
    bool operator==(const Consumer&) const = default;
};

struct Placement {
    Consumer consumer;
    std::int32_t version{2};
    std::int64_t heartbeat{};
    std::string id, zone, name;
    bool null_zone{};
};

struct Request {
    Placement source, destination;
    std::int64_t sequence{};
    std::string transfer, handoff, payload;
    bool missing_nested{};
};
bool valid_placement(const Placement& placement, bool zone_name_required);
std::optional<std::string> switch_hash(const Request& request);
}
