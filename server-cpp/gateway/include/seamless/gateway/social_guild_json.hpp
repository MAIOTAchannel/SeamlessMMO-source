#pragma once
#include <boost/json.hpp>
#include <set>
#include <vector>
namespace seamless::gateway {
// Boost's object parser keeps the final value for repeated names. The guild HTTP
// contract enumerates all members, so also inspect the keys in the original JSON.
inline boost::json::object parse_guild_reply(std::string_view input) {
    auto doc=boost::json::parse(input);
    std::vector<std::set<std::string>> objects;
    for (std::size_t i=0;i<input.size();++i) {
        if (input[i]=='{') { objects.emplace_back(); continue; }
        if (input[i]=='}') { objects.pop_back(); continue; }
        if (input[i]!='"') continue;
        auto start=i++;
        while (input[i]!='"') {
            if (input[i]=='\\') ++i;
            ++i;
        }
        auto next=input.find_first_not_of(" \t\r\n",i+1);
        if (next!=input.npos && input[next]==':') {
            auto key=boost::json::parse(input.substr(start,i-start+1));
            if (!objects.back().emplace(key.as_string()).second) throw std::invalid_argument("Duplicate guild response property");
        }
    }
    auto &o=doc.as_object();
    if (o.size()!=9) throw std::invalid_argument("Guild response property count");
    for (const char *name : {"Outcome","OperationId","GuildId","GuildName","MasterUserId","Message"})
        (void)o.at(name).as_string();
    (void)o.at("Revision").as_int64();
    (void)o.at("Recorded").as_bool();
    for (const auto &entry : o.at("Members").as_array()) {
        auto &member=entry.as_object();
        if (member.size()!=2) throw std::invalid_argument("Guild member property count");
        (void)member.at("UserId").as_string();
        (void)member.at("JoinOrder").as_int64();
    }
    return std::move(o);
}
} // namespace seamless::gateway
