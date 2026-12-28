#include <seamless/gateway/placement_rpc.hpp>
#include <seamless/common/grpc_web.hpp>
#include <zone.pb.h>
#include <iostream>

int main(int argc, char **argv) {
    using namespace seamless::gateway;
    if (argc != 2) return 2;
    std::stop_source source;
    const auto stop = source.get_token();
    const std::string address = argv[1];
    try {
        namespace zm = ::zone::zone_manager::v1;
        zm::RegisterRequest registration;
        registration.set_runtime_zone_id(27);
        registration.set_zone_name("PlacementCompare");
        registration.set_port(30027);
        registration.set_advertise_host("127.0.0.1");
        seamless::common::HttpCall call;
        call.url = address + "/zone.zone_manager.v1.ZoneAndZoneManager/Register";
        call.cancellation = stop;
        zm::RegisterReply registered;
        auto status = seamless::common::grpc_unary(std::move(call),registration,registered);
        if (status.status.code != 0 || !registered.success()) throw std::runtime_error("Register failed");
        auto topology = placement_get_topology(address,std::chrono::seconds(2),stop);
        if (topology.zones_size()!=1 || topology.zones(0).manager_zone_id()!=registered.zone_id() ||
            topology.zones(0).runtime_zone_id()!=27) throw std::runtime_error("Topology mismatch");
        zone_rpc::GetZoneRequest req;
        req.set_preferred_zone_name("PlacementCompare");
        auto reply = placement_get_zone(address,req,"session",QueryFence{20,4},{},false,stop);
        if (!reply.found() || reply.zone().zone_id()!=registered.zone_id() || reply.zone().port()!=30027)
            throw std::runtime_error("GetZone mismatch");
        auto npc = placement_get_zone(address,req,"",{},{},false,stop);
        if (!npc.found() || npc.zone().zone_id()!=registered.zone_id()) throw std::runtime_error("NPC GetZone mismatch");
        auto stale = placement_release_zone(address,"session",19,4,stop);
        auto match = placement_release_zone(address,"session",20,4,stop);
        auto repeat = placement_release_zone(address,"session",20,4,stop);
        std::cout << "topology=1 runtime=27 player=1 npc=1 release(stale,matched,repeated)="
                  << stale << ',' << match << ',' << repeat << '\n';
        return stale==0 && match==1 && repeat==0 ? 0 : 1;
    } catch (const std::exception &e) {
        std::cerr << e.what() << '\n';
        return 1;
    }
}
