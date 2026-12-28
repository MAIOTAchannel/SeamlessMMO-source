#include <seamless/gameshared/contracts.hpp>
#include <seamless/progress/trade_hash.hpp>
#include <seamless/progress/database.hpp>
#include <seamless/common/crypto.hpp>

namespace seamless::progress::trade {
std::string digest(std::string_view s) {
    auto bytes=common::sha256(s);if(!bytes) throw DbError("");
    std::string out;
    for(unsigned char b:*bytes) {constexpr char hex[]="0123456789ABCDEF";out+=hex[b>>4];out+=hex[b&15];}
    return out;
}
std::string input_hash(const gameshared::TradeRequest& cmd) {
    auto canon=cmd.operation+"|"+cmd.trade_id+"|"+cmd.peer_user_id+"|"+
        std::to_string(cmd.offer_version)+"|"+cmd.offer_hash+"|"+std::to_string(cmd.gold);
    std::vector<std::pair<std::string,std::int64_t>> lines;
    for(auto& line:cmd.lines) lines.emplace_back(line.stack_id,line.quantity);
    std::stable_sort(lines.begin(),lines.end(),[](auto& a,auto& b){return Ordinal{}(a.first,b.first);});
    for(auto& [id,q]:lines) canon+="|"+id+":"+std::to_string(q);
    return digest(canon);
}
std::string offer_hash(std::int64_t ga,std::int64_t gb,Offer a,Offer b) {
    auto part=[](Offer& lines) {
        std::sort(lines.begin(),lines.end(),[](auto& l,auto& r){return l.id<r.id;});
        std::string output;
        for(auto& l:lines) {
            if(!output.empty()) output+='|';
            auto id=l.id;std::erase(id,'-');
            output+=id+":"+l.item+":"+std::to_string(l.version)+":"+std::to_string(l.quantity);
        }
        return output;
    };
    return digest("A:"+std::to_string(ga)+"|"+part(a)+"|B:"+std::to_string(gb)+"|"+part(b));
}
}
