#include "net_packet_reader.hpp"
#include <stdexcept>
namespace seamless::lnl::port {
// NetPacketReader.cs:18
void NetPacketReader::set_source(Packet packet,std::size_t header) {
    recycle_started_=false;
    if(!packet) return;
    if(header>packet->size || packet->size>packet->raw_data.size())
        throw std::invalid_argument("Reader range exceeds packet");
    data_=View(packet->raw_data).first(packet->size).subspan(header);
    packet_=std::move(packet);
}
// NetPacketReader.cs:30
void NetPacketReader::recycle_internal() noexcept {
    if(recycle_started_.exchange(true)) return;
    data_={};
    auto packet=std::move(packet_);
    if(packet) {
        auto peer=packet->completion_peer;
        if(!manager_.release_completion(*packet)) {
            manager_.mark_receive_failed(peer);
            try { manager_.disconnect_invalid_protocol(peer); } catch(...) {}
        }
        manager_.recycle_packet(std::move(packet));
    }
    manager_.recycle_event();
}
// NetPacketReader.cs:65
void NetPacketReader::recycle(bool auto_recycle) {
    if(!auto_recycle) recycle_internal();
}
}
