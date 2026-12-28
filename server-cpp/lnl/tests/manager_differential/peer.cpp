#include "../../src/lite_net_manager.hpp"
#include <iostream>
#include <sstream>
#include <cstring>
namespace seamless::lnl {
namespace {
constexpr std::int64_t epoch=621355968000000000LL;
std::string hex(View b) {
    constexpr char digits[]="0123456789ABCDEF";std::string s;
    for(auto c:b){s+=digits[c>>4];s+=digits[c&15];}return s;
}
struct Policy final:IChannelThreeFragmentPolicy {
    int held{},released{};bool expire{};
    bool can_receive(std::uint32_t) override{return true;}
    Token try_reserve_reorder_window(std::uint32_t) override{return std::make_unique<Reservation>();}
    Token try_begin(std::uint32_t,unsigned,unsigned,View) override{++held;return std::make_unique<Reservation>();}
    bool try_retain(Reservation&,unsigned,std::size_t) override{return true;}
    bool try_allocate_completed(Reservation&,std::size_t) override{return true;}
    bool is_expired(Reservation&) override{return expire;}
    void release(Token,ReleaseReason) override{--held;++released;}
    void release_reorder_window(Token,ReleaseReason) override{}
};
}
class ProtocolFixture {
    using Address=port::SocketAddress;
    static Address address(unsigned port) {
        sockaddr_in a{};a.sin_family=AF_INET;a.sin_port=htons(static_cast<std::uint16_t>(port));a.sin_addr.s_addr=htonl(INADDR_LOOPBACK);
        Address ep;ep.length=sizeof(a);std::memcpy(&ep.addr,&a,sizeof(a));return ep;
    }
    std::shared_ptr<Policy> policy=std::make_shared<Policy>();
    std::chrono::system_clock::time_point clock{};
    Settings config() {
        Settings cfg;cfg.allow_peer_address_change=true;cfg.channel_three_policy=policy;
        cfg.utc_now=[this]{return clock;};return cfg;
    }
    NetManager manager{config()};NetManager::Impl& m=*manager.impl_;
    NetPeer handle;
    std::shared_ptr<port::NetPeerData> peer;
    std::unordered_map<NetPeer,std::shared_ptr<port::NetPeerData>> history;
    Address ep=address(25001),other=address(25002);
    unsigned seq{};bool fail{};
    std::vector<std::string> items;
    void input(const Address& target,Bytes b){
        auto p=m.pool.get(b.size());std::copy(b.begin(),b.end(),p->raw_data.begin());m.receive(target,std::move(p));
    }
    std::string chan(unsigned idx) {
        if(!peer)return "-";
        auto s=peer->channel_state(idx);if(!s)return "-";
        std::ostringstream out;out<<s->tx<<'.'<<s->rx<<'.'<<s->tx_start<<'.'<<s->rx_start<<'.'<<s->pending<<'.'<<s->ack;
        return out.str();
    }
    void remember(NetPeer h){handle=h;peer=m.find(h);if(peer) history[h]=peer;else if(history.contains(h)) peer=history.at(h);}
public:
    bool episode_ended{};
    ProtocolFixture() {
        m.running=true;
        m.test_transport=[this](const Address& target,const port::NetPacket& p){
            Bytes b(p.raw_data.data(),p.raw_data.data()+p.size);
            items.push_back("s"+std::to_string(target.endpoint().second)+"."+hex(b));return 0;
        };
    }
    ~ProtocolFixture(){m.running=false;}
    std::string step(char op) {
        items.clear();auto time=peer?peer->core().connect_time():epoch;
        auto num=peer?peer->core().number():0u;
        switch(op) {
        case 'M':m.settings.mtu_override=1432;break;
        case 'B':{
            constexpr auto maximum=Settings::max_wire_fragment_body;
            Bytes payload(maximum+1);
            if(manager.send(handle,payload,0,DeliveryMethod::reliable_ordered)) throw std::logic_error("65536 fragments accepted");
            payload.pop_back();
            if(!manager.send(handle,payload,0,DeliveryMethod::reliable_ordered)) throw std::logic_error("65535 fragments rejected");
            items.emplace_back(std::to_string(manager.packets_count_in_reliable_queue(handle,0,true)));break;
        }
        case 'I':{auto req=port::NetConnectRequestPacket::make({},other.serialize(),epoch,0);input(other,req->raw_data);break;}
        case 'A':if(peer)items.push_back(manager.activate_channel_three(handle)?"W1":"W0");break;
        case 'T':case 'U':case 'W':{
            const auto ms=op=='T'?501:op=='U'?1:250;
            clock+=std::chrono::milliseconds(ms);m.update(static_cast<float>(ms));break;
        }
        case 'h':items.emplace_back("handled0");break;
        case 'y':manager.connect("127.0.0.1",25002,"");break;
        case '?':
            for(const auto& addr:{ep,other}) {
                auto it=m.endpoints.find(addr);items.emplace_back(it==m.endpoints.end()?"none":it->second==handle?"current":"prior");
            }break;
        case 'i':case 'l':case 'n': {
            auto t=op=='i'?epoch:time+(op=='n'?1:-1);
            auto req=port::NetConnectRequestPacket::make({},ep.serialize(),t,0);input(ep,req->raw_data);break;
        }
        case 'p':
            manager.poll_events([this](const Event& e){
                switch(e.type){
                case EventType::request:items.emplace_back("q");if(auto accepted=manager.accept_peer(e.peer)) remember(*accepted);break;
                case EventType::connected:items.emplace_back("c");remember(e.peer);break;
                case EventType::address_changed:items.push_back("m"+std::to_string(e.previous_endpoint->second));break;
                case EventType::disconnected:{
                    auto why=e.reason==DisconnectReason::reconnect?"Reconnect":e.reason==DisconnectReason::peer_to_peer_connection?"PeerToPeerConnection":e.reason==DisconnectReason::local?"DisconnectPeerCalled":e.reason==DisconnectReason::timeout?"Timeout":
                        e.reason==DisconnectReason::invalid_protocol?"InvalidProtocol":e.reason==DisconnectReason::rejected?"ConnectionRejected":e.reason==DisconnectReason::peer_not_found?"PeerNotFound":
                        e.reason==DisconnectReason::attempts?"ConnectionFailed":"RemoteConnectionClose";
                    items.emplace_back(std::string("d")+why);break;}
                case EventType::received:
                    items.push_back("r"+std::to_string(e.channel)+"."+std::to_string(static_cast<unsigned>(e.method))+"."+hex(e.data));
                    if(fail && e.channel==3){fail=false;throw 1;}break;
                }
            });break;
        case 'o': {
            auto prev=m.endpoints.find(ep);NetPeer old=prev==m.endpoints.end()?NetPeer{}:prev->second;
            bool check=std::getenv("LNL_DIFF_EPISODES") && std::any_of(m.events.begin(),m.events.end(),[&](const auto& q){return q.event.type==EventType::address_changed && q.event.peer==old;});
            auto result=manager.connect("127.0.0.1",25001,"");remember(result.value_or(NetPeer{}));
            if(check && result && old!=*result) {
                auto prior=std::move(items);
                if(m.endpoints.at(ep)!=*result) throw std::logic_error("replacement missing before poll");
                step('p');
                if(std::find(items.begin(),items.end(),"m25001")!=items.end() || m.endpoints.at(ep)!=*result || m.endpoints.contains(other) ||
                    manager.connection_state(*result)!=ConnectionState::outgoing) throw std::logic_error("unexpected stale route disposition");
                prior.insert(prior.end(),items.begin(),items.end());items=std::move(prior);episode_ended=true;
            }break;
        }
        case 'x':input(ep,port::NetConnectAcceptPacket::make(time,num,0)->raw_data);break;
        case 'd':if(peer) manager.disconnect(handle);break;
        case 'k':input(ep,Bytes{14});break;
        case 'm':if(peer)input(other,port::NetConnectAcceptPacket::make_network_changed(time,num,static_cast<int>(handle.id()))->raw_data);break;
        case 'a':if(peer)manager.activate_channel_three(handle);break;
        case 'z':if(peer)manager.purge_channel_three(handle);break;
        case 'b':if(peer)manager.send(handle,Bytes{11},0,DeliveryMethod::reliable_ordered);break;
        case 's':case 'f':case 'g':{
            bool frag=op!='s';
            port::NetPacket p(Property::channeled,frag?7:1);p.connection_number(num);
            p.channel_id(frag?14:2);p.sequence(static_cast<std::uint16_t>(seq++));
            if(frag){p.mark_fragmented();p.fragment_id(9);p.fragment_part(op=='g'?1:0);p.fragments_total(2);}
            p.raw_data.back()=117;input(peer?port::PeerAccess::record(handle)->address:ep,p.raw_data);break;
        }
        case 'v':input(ep,Bytes{static_cast<std::uint8_t>(num<<5),23});break;
        case 'e':policy->expire=true;[[fallthrough]];
        case 't':case 'u':if(peer){peer->core().update(*peer,op=='t'?6000.0F:1.0F);m.synchronize(handle);}break;
        case 'j':fail=true;break;
        default:throw std::invalid_argument("unknown op");
        }
        std::ostringstream out;
        if(episode_ended) out<<"A:";else out<<(peer?static_cast<int>(peer->core().state()):0)<<':'<<(peer?peer->mtu():0)<<':'<<chan(2)<<':'<<chan(14)
           <<':'<<policy->held<<'.'<<policy->released<<':';
        for(std::size_t i=0;i<items.size();++i){if(i)out<<',';out<<items[i];}
        return out.str();
    }
};
}
int main() {
    std::string trace;
    while(std::getline(std::cin,trace)){
        auto s=std::make_unique<seamless::lnl::ProtocolFixture>();
        for(std::size_t i=0;i<trace.size();++i){if(i)std::cout<<' ';std::cout<<s->step(trace[i]);if(s->episode_ended)s=std::make_unique<seamless::lnl::ProtocolFixture>();}
        std::cout<<'\n';
    }
}
