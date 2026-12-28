#include "../../src/lite_net_peer.hpp"
#include <iostream>
using namespace seamless::lnl;
using namespace seamless::lnl::port;
int main() {
    std::string trace;
    while(std::getline(std::cin,trace)) {
        Bytes address(16);
        LiteNetPeer peer(address,1,true,0,[](const NetPacket&){return 0;});
        bool first=true;
        for (char op:trace) {
            int result=0;
            if(op=='a') peer.initiate_endpoint_change();
            else if(op=='b') peer.finish_endpoint_change(address);
            else if(op>='c' && op<='g') {
                auto size=constants::mtu[static_cast<unsigned>(op-'c'+1)];
                NetPacket packet(size);
                packet.property(Property::mtu_ok);
                for(unsigned i=0;i<4;++i) {
                    auto b=static_cast<std::uint8_t>(size>>(8*i));
                    packet.raw_data[1+i]=packet.raw_data[size-4+i]=b;
                }
                peer.process_mtu_packet(packet);
            } else if(op=='h') {
                NetPacket disc(Property::disconnect,0);
                result=static_cast<int>(peer.process_disconnect(disc));
            } else return 2;
            if(!first) std::cout << ' ';
            first=false;
            std::cout << static_cast<unsigned>(peer.state()) << ':' <<peer.mtu()<<':'<<result;
        }
        std::cout<<'\n';
    }
}
