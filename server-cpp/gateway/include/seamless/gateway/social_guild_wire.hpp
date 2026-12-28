#pragma once
#include <seamless/gateway/stores.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <boost/json.hpp>
#include <set>

namespace seamless::gateway {
struct RemoteGuildSnapshot {
    std::string id,name,master;
    std::int64_t revision{};
    std::vector<std::pair<std::string,std::int64_t>> members;
    bool operator==(const RemoteGuildSnapshot &) const = default;
};
inline bool guild_valid_id(std::string_view id) {
    if (id.empty() || id.size()>512 || gameshared::trim(id)!=id || gameshared::utf16_length(id)>128) return false;
    for (std::size_t i=0; i<id.size(); ++i) {
        auto b=static_cast<unsigned char>(id[i]);
        if (b<32 || b==127 || (b==194 && i+1<id.size() &&
            static_cast<unsigned char>(id[i+1])>=128 && static_cast<unsigned char>(id[i+1])<=159)) return false;
    }
    return true;
}
inline bool decode_guild_read(const boost::json::object &o,std::string_view user,
                              std::shared_ptr<const RemoteGuildSnapshot> &snapshot) {
    if (o.size()!=9 || o.at("Recorded").as_bool() || !o.at("OperationId").as_string().empty()) return false;
    auto message=std::string_view(o.at("Message").as_string());
    if (gameshared::utf16_length(message)>1024) return false;
    auto state=std::make_shared<RemoteGuildSnapshot>();
    state->id=o.at("GuildId").as_string();
    state->name=o.at("GuildName").as_string();
    state->master=o.at("MasterUserId").as_string();
    state->revision=o.at("Revision").as_int64();
    const auto &members=o.at("Members").as_array();
    if (o.at("Outcome").as_string()=="InvalidState" && state->id.empty() && state->name.empty() &&
        state->master.empty() && state->revision==0 && members.empty()) { snapshot.reset(); return true; }
    if (o.at("Outcome").as_string()!="Ok" || !message.empty() || !guild_valid_id(state->id) ||
        state->name.empty() || gameshared::trim(state->name)!=state->name || gameshared::utf16_length(state->name)>24 ||
        state->name.size()>96 || !guild_valid_id(state->master) || state->revision<=0 ||
        members.empty() || members.size()>50) return false;
    std::int64_t previous=0;
    std::set<std::string> seen;
    for (const auto &entry : members) {
        const auto &member=entry.as_object();
        auto id=std::string(member.at("UserId").as_string());
        auto order=member.at("JoinOrder").as_int64();
        if (member.size()!=2 || !guild_valid_id(id) || order<=previous || !seen.insert(id).second) return false;
        previous=order;
        state->members.emplace_back(std::move(id),order);
    }
    if (state->members.front().first!=state->master || !seen.contains(std::string(user))) return false;
    if (snapshot && (state->revision<snapshot->revision ||
        (state->revision==snapshot->revision && *state!=*snapshot))) return false;
    if (!snapshot || *state!=*snapshot) snapshot=std::move(state);
    return true;
}
} // namespace seamless::gateway
