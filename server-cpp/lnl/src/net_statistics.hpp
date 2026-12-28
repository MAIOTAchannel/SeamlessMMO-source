#pragma once
#include <atomic>
#include <cstdint>
namespace seamless::lnl::port {
class NetStatistics {
    std::atomic<std::uint64_t> sent_{},received_{},sent_bytes_{},received_bytes_{},loss_{};
public:
    // NetStatistics.cs:19
    auto packets_sent() const {return sent_.load();}
    // NetStatistics.cs:24
    auto packets_received() const {return received_.load();}
    // NetStatistics.cs:29
    auto bytes_sent() const {return sent_bytes_.load();}
    // NetStatistics.cs:34
    auto bytes_received() const {return received_bytes_.load();}
    // NetStatistics.cs:39
    auto packet_loss() const {return loss_.load();}
    // NetStatistics.cs:45
    auto packet_loss_percent() const {
        auto sent=packets_sent(),lost=packet_loss();
        return sent==0?0:lost*100/sent;
    }
    // NetStatistics.cs:58
    void reset() {sent_.exchange(0);received_.exchange(0);sent_bytes_.exchange(0);received_bytes_.exchange(0);loss_.exchange(0);}
    // NetStatistics.cs:70
    void increment_packets_sent() {++sent_;}
    // NetStatistics.cs:76
    void increment_packets_received() {++received_;}
    // NetStatistics.cs:83
    void add_bytes_sent(std::uint64_t n) {sent_bytes_+=n;}
    // NetStatistics.cs:90
    void add_bytes_received(std::uint64_t n) {received_bytes_+=n;}
    // NetStatistics.cs:96
    void increment_packet_loss() {++loss_;}
    // NetStatistics.cs:103
    void add_packet_loss(std::uint64_t n) {loss_+=n;}
};
}
