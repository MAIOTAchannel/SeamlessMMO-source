#pragma once
#include "net_packet.hpp"
#include <atomic>
namespace seamless::lnl::port {
class ReaderManager {
public:
    virtual ~ReaderManager()=default;
    virtual bool release_completion(NetPacket&) noexcept=0;
    virtual void mark_receive_failed(const std::shared_ptr<void>&) noexcept=0;
    virtual void disconnect_invalid_protocol(const std::shared_ptr<void>&)=0;
    virtual void recycle_packet(Packet) noexcept=0;
    virtual void recycle_event() noexcept=0;
};
class NetPacketReader {
public:
    // NetPacketReader.cs:13
    explicit NetPacketReader(ReaderManager& manager):manager_(manager) {}
    void set_source(Packet packet,std::size_t header);
    void recycle_internal() noexcept;
    void recycle(bool auto_recycle);
    View data() const {return data_;}
private:
    ReaderManager& manager_;
    std::atomic<bool> recycle_started_{};
    Packet packet_;
    View data_;
};
}
