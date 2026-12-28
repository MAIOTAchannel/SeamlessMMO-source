#include <seamless/progress/input_rules.hpp>
#include <set>
#include <algorithm>
#include <cctype>
#include <charconv>

namespace seamless::progress {
namespace {
bool identifier(std::string_view s,unsigned limit) {
    std::size_t units=0;bool visible=false;
    for(std::size_t i=0;i<s.size();) {
        unsigned c=static_cast<unsigned char>(s[i++]);
        unsigned n=0;
        if(c>=128){
            if(c<194 || c>244)return false;
            n=c<224?1U:c<240?2U:3U;
            c&=(127U>>(n+1));
            if(i+n>s.size())return false;
            for(unsigned j=0;j<n;++j){unsigned b=static_cast<unsigned char>(s[i++]);if((b&192)!=128)return false;c=(c<<6)|(b&63);}
            if((n==2 && c<2048)||(n==3 && c<65536)||c>0x10ffff || (c>=0xd800 && c<=0xdfff))return false;
        }
        units+=c>65535?2:1;
        bool white=(c>=9 && c<=13)||c==32||c==133||c==160||c==5760||(c>=8192 && c<=8202)||c==8232||c==8233||c==8239||c==8287||c==12288;
        visible|=!white;
    }
    return visible && units<=limit;
}
}
bool valid_user(std::string_view s){return identifier(s,128);}
bool valid_session(std::string_view s){return identifier(s,256);}
namespace {
std::size_t white_prefix(std::string_view s) {
    if (s.empty()) return 0;
    if (s.front() == ' ' || (s.front() >= '\t' && s.front() <= '\r')) return 1;
    for (std::string_view space : {"\u0085","\u00a0","\u1680","\u2000","\u2001","\u2002",
            "\u2003","\u2004","\u2005","\u2006","\u2007","\u2008","\u2009","\u200a",
            "\u2028","\u2029","\u202f","\u205f","\u3000"})
        if (s.starts_with(space)) return space.size();
    return 0;
}

bool take(std::string_view& input, char c) {
    if (!input.starts_with(c)) return false;
    input.remove_prefix(1);
    return true;
}

bool append_guid_part(std::string_view part, int width, bool legacy, bool byte, std::string& digits) {
    if (part.empty()) return false;
    if (legacy) {
        take(part,'+');
        if (part.starts_with("0x") || part.starts_with("0X")) part.remove_prefix(2);
    }
    unsigned number{};
    if (!part.empty()) {
        auto [end,ec] = std::from_chars(part.data(),part.data()+part.size(),number,16);
        if (ec != std::errc{} || end != part.data()+part.size()) return false;
    }
    if (byte && number > 255) return false;
    constexpr char hex[] = "0123456789abcdef";
    for (int shift=(width-1)*4; shift>=0; shift-=4) digits.push_back(hex[(number >> shift) & 15]);
    return true;
}

std::optional<std::string> parse_x_guid(std::string_view input) {
    std::string compact;
    while (!input.empty()) {
        if (auto n = white_prefix(input)) input.remove_prefix(n);
        else { compact.push_back(input.front()); input.remove_prefix(1); }
    }
    std::string_view s = compact;
    if (!take(s, '{')) return {};
    std::string digits;
    for (int part = 0; part < 11; ++part) {
        if (part && !take(s, ',')) return {};
        if (part == 3 && !take(s, '{')) return {};
        if (!take(s, '0') || !(take(s, 'x') || take(s, 'X'))) return {};
        auto end=s.find_first_of(",}");
        if (end==s.npos || !append_guid_part(s.substr(0,end),part==0?8:part<3?4:2,true,part>=3,digits))
            return {};
        s.remove_prefix(end);
    }
    if (s != "}}") return {};
    return digits;
}
}

std::optional<std::string> parse_guid(std::string_view input) {
    while (auto n = white_prefix(input)) input.remove_prefix(n);
    while (!input.empty()) {
        auto start = input.size()-1;
        while (start && (static_cast<unsigned char>(input[start]) & 0xc0) == 0x80) --start;
        if (white_prefix(input.substr(start)) != input.size()-start) break;
        input.remove_suffix(input.size()-start);
    }
    std::string digits;
    if (input.starts_with('{') && input.find(',') != input.npos) {
        auto x = parse_x_guid(input);
        if (!x) return {};
        digits = std::move(*x);
    } else {
        if (input.size() == 38 && ((input.front() == '{' && input.back() == '}') ||
                                   (input.front() == '(' && input.back() == ')')))
            input = input.substr(1,36);
        if (input.size() != 32 && input.size() != 36) return {};
        bool dashed=input.size()==36;
        std::size_t offset=0;
        for (int width : {8,4,4,4,4,8}) {
            if (dashed && offset && offset!=28 && input[offset++]!='-') return {};
            bool legacy=dashed && offset!=28;
            if (!append_guid_part(input.substr(offset,width),width,legacy,false,digits)) return {};
            offset+=width;
        }
    }
    for (auto pos : {20,16,12,8}) digits.insert(pos,1,'-');
    return digits;
}

bool valid_guid(std::string_view s) { return parse_guid(s).has_value(); }
bool valid_kill_reward(const boost::json::object& o) {
    auto text=[&](const char* key)->std::string_view {
        auto p=o.if_contains(key);return p && p->is_string()?std::string_view(p->as_string()):std::string_view{};
    };
    auto protocol=o.if_contains("ProtocolVersion"), epoch=o.if_contains("SessionEpoch");
    return (!protocol || (protocol->is_int64() && protocol->as_int64()==1)) &&
        valid_guid(text("EventId")) && valid_user(text("UserId")) && epoch && epoch->is_int64() &&
        epoch->as_int64()>0 && valid_user(text("EnemyId"));
}
bool trade_mutation(std::string_view op){return op=="CreateTrade" || op=="UpdateOffer" || op=="AcceptOffer" || op=="CancelTrade";}
std::optional<std::string> validate_trade(const boost::json::object& c){
    auto string=[&](const char* k)->std::string_view{auto p=c.if_contains(k);return p && p->is_string()?std::string_view(p->as_string()):std::string_view{};};
    auto num=[&](const char* k){auto p=c.if_contains(k);return p && p->is_int64()?p->as_int64():std::int64_t{};};
    auto lines=c.if_contains("Lines");if(lines && !lines->is_array())return "InvalidInput";
    if(c.contains("ProtocolVersion") && num("ProtocolVersion")!=1)return "ProtocolMismatch";
    auto op=string("Operation");
    if(!trade_mutation(op) && op!="GetTrade" && op!="GetPlayer" && op!="GetActiveTrade" && op!="GetCommandResult" && op!="GetOrOpenCommandEpoch" && op!="ReadOutbox" && op!="AckOutbox")return "InvalidInput";
    if(op=="CreateTrade" && !valid_user(string("PeerUserId")))return "InvalidInput";
    if((op=="UpdateOffer" || op=="AcceptOffer" || op=="CancelTrade" || op=="GetTrade") && !valid_guid(string("TradeId")))return "InvalidInput";
    if(op=="UpdateOffer"){
        if(num("Gold")<0 || num("Gold")>1000000000 || (lines && lines->as_array().size()>8))return "InvalidInput";
        std::set<std::string> seen;
        if(lines) for(auto& l:lines->as_array()){
            if(!l.is_object())return "InvalidInput";
            auto id=l.as_object().if_contains("StackId"),qty=l.as_object().if_contains("Quantity");
            if(!id || !id->is_string() || !valid_guid(id->as_string()) || !qty || !qty->is_int64() || qty->as_int64()<1 || qty->as_int64()>99 || !seen.emplace(id->as_string()).second)return "InvalidInput";
        }
    }
    if(op=="AcceptOffer" && (num("OfferVersion")<0 || !identifier(string("OfferHash"),128)))return "InvalidInput";
    if((trade_mutation(op) || op=="GetCommandResult") && (num("CommandEpoch")<1 || num("Sequence")<1))return "InvalidInput";
    if(op=="AckOutbox" && !valid_guid(string("EventId")))return "InvalidInput";
    return {};
}
}


