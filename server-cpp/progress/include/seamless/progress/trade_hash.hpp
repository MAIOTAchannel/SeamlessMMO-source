#pragma once
#include <boost/json.hpp>
#include <algorithm>
#include <string>
#include <vector>

namespace seamless::gameshared { struct TradeRequest; }
namespace seamless::progress::trade {
using Object = boost::json::object;
struct OfferLine {
    std::string id,item;
    std::int64_t version,quantity;
};
using Offer = std::vector<OfferLine>;
struct Ordinal {
    bool operator()(const std::string& a,const std::string& b) const {
        // UTF-16 orders supplementary characters before the BMP range U+E000..U+FFFF.
        auto rank=[](unsigned char ch){return ch>=0xf0?static_cast<int>(ch)-2:ch>=0xee?static_cast<int>(ch)+8:ch;};
        return std::lexicographical_compare(a.begin(),a.end(),b.begin(),b.end(),
            [&](unsigned char l,unsigned char r){return rank(l)<rank(r);});
    }
};

inline std::string cmd_text(const Object& cmd,const char* key) {
    auto p=cmd.if_contains(key);
    return p && p->is_string()?std::string(p->as_string()):"";
}
inline std::int64_t cmd_number(const Object& cmd,const char* key) {
    auto p=cmd.if_contains(key);return p?p->as_int64():0;
}
std::string input_hash(const gameshared::TradeRequest& cmd);
std::string offer_hash(std::int64_t gold_a,std::int64_t gold_b,Offer a,Offer b);
}
