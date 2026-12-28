#pragma once
#include "internal_packets.hpp"
#include <atomic>
#include <functional>
#include <mutex>
#include <string_view>
namespace seamless::lnl::port {
enum class ConnectionRequestResult { none, accept, reject, reject_force };
class ConnectionRequest {
public:
    using Solved = std::function<bool(ConnectionRequestResult,const NetConnectRequestPacket&,View)>;
    ConnectionRequest(NetConnectRequestPacket packet,Solved listener);
    void update_request(NetConnectRequestPacket next);
    bool accept_if_key(std::string_view key);
    bool accept();
    bool reject(View reason,bool force);
private:
public:
    Bytes data() {std::lock_guard lock(lock_);return packet_.data;}
private:
    bool try_activate();
    std::atomic<bool> used_{};
    std::mutex lock_;
    NetConnectRequestPacket packet_;
    Solved solved_;
};
}
