#pragma once
#include <seamless/common/http.hpp>
#include <array>
#include <chrono>
#include <optional>
#include <map>
#include <mutex>
#include <vector>
namespace seamless::zone {
class ZoneMetrics {
public:
    ZoneMetrics();
    void set(std::string key, double value);
    void add(std::string key, double value);
    std::string render() const;
    void publish_retirement(std::optional<std::array<int,16>>, std::size_t leaves, std::size_t receipts);
    unsigned short listen(unsigned short port);
    ~ZoneMetrics();
private:
    struct Family { std::string name, kind, help; std::vector<std::string> suffixes; };
    std::vector<Family> families_;
    std::optional<std::array<int,16>> stages_;
    std::uint64_t sequence_{};
    std::size_t leaves_{}, receipts_{};
    std::chrono::steady_clock::time_point published_{};
    mutable std::mutex mutex_;
    std::map<std::string,double> values_;
    std::unique_ptr<common::HttpServer> server_;
};
}
