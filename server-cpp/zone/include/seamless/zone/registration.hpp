#pragma once
#include <future>
#include <string>
#include <vector>

namespace seamless::zone {
class Registration {
public:
    Registration(std::string address, std::string name, int port, int runtime_id, std::string advertise);
    // Game thread only. Return true whenever the published lineage changes.
    bool update(float time, const std::vector<std::string>& sessions);
    const std::string& id() const { return id_; }
    std::int64_t generation() const { return generation_; }
private:
    struct Result { bool clear{}; std::string id; std::int64_t generation{}; };
    std::string address_, name_, advertise_, id_;
    int port_, runtime_id_;
    std::int64_t generation_{}, sequence_{};
    std::future<Result> rpc_;
    float next_{};
    bool started_{};
    // False after ZoneManager rejected a heartbeat. The published lineage is kept and the next Register asks
    // to resume it, so a ZoneManager that lost the entry does not force a new generation on a live zone.
    bool registered_{};
};
}
