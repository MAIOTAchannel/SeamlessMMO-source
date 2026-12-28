#pragma once
#include <boost/json.hpp>
#include <cstdint>
#include <filesystem>
#include <string>
#include <vector>

namespace seamless::zone {
std::filesystem::path guardian_outbox_path(const std::filesystem::path &root, std::string_view zone,
                                           std::string_view instance);
struct GuardianKill {
    std::string zone, instance, producer, origin, user;
    int enemy{}, spawn{}, killer{};
};
class GuardianOutbox {
  public:
    explicit GuardianOutbox(std::filesystem::path path);
    bool operational() const { return operational_; }
    std::int64_t append(const GuardianKill &, std::int64_t now_ms);
    bool ack(std::string_view producer, std::int64_t sequence, std::int64_t now_ms);
    void mark_attempt(std::int64_t sequence, std::int64_t now_ms);
    std::vector<boost::json::object> due(std::int64_t now_ms) const;

  private:
    void persist(boost::json::object doc);
    std::filesystem::path path_;
    boost::json::object doc_;
    bool operational_{true};
};
} // namespace seamless::zone
