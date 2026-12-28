#pragma once
#include <seamless/gateway/session_entity_id.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gameshared/dotnet_text.hpp>

namespace seamless::gateway {
enum class GuildCommandResult { changed, invalid_target, invalid_state, not_master, guild_full, invite_expired, name_invalid };
class GuildService {
    IGuildStore &store_;
    GatewayEntityIdGenerator &ids_;
    IGuildInviteStore &invites_;
  public:
    GuildService(IGuildStore &store, GatewayEntityIdGenerator &ids, IGuildInviteStore &invites)
        : store_(store), ids_(ids), invites_(invites) {}
    std::optional<std::string> guild_id(std::string_view user) {
        std::optional<std::string> result;
        if (!store_.try_get_guild_id_by_user(user, result)) return {};
        return result;
    }
    void remove_invite(std::string_view user,StoreTime now) {
        GuildInviteRecord invite;
        if (invites_.try_get(user,now,invite)) invites_.try_remove(user,invite.revision);
    }
    bool disconnect(std::string_view user,StoreTime now,std::string &id) {
        remove_invite(user,now);
        auto found=guild_id(user);
        id=found.value_or("");
        return found.has_value();
    }
    GuildCommandResult remove(std::string_view actor,std::optional<std::string_view> kicked,StoreTime now,
                              std::string &id,bool &disbanded,std::vector<std::string> &affected) {
        id.clear(); disbanded=false; affected.clear();
        auto user=kicked.value_or(actor);
        for (int attempt=0;attempt<StoreRetry::max_attempts;++attempt) {
            auto current=guild_id(actor);
            std::optional<GuildData> guild;
            if (!current || !store_.try_get_guild(*current,guild)) return GuildCommandResult::invalid_state;
            if (kicked && actor!=guild->master_user_id) return GuildCommandResult::not_master;
            if (kicked && (user==actor || std::ranges::find(guild->members,user)==guild->members.end()))
                return GuildCommandResult::invalid_target;
            id=*current; affected=guild->members;
            auto write=store_.try_remove_member(id,guild->revision,user);
            if (write.outcome==StoreWriteOutcome::stale) continue;
            if (write.outcome!=StoreWriteOutcome::committed) break;
            disbanded=write.disbanded;
            remove_invite(user,now);
            return GuildCommandResult::changed;
        }
        return GuildCommandResult::invalid_state;
    }
    GuildCommandResult create(std::string_view user, std::string_view name, std::string &id) {
        id.clear();
        if (user.empty()) return GuildCommandResult::invalid_target;
        if (guild_id(user)) return GuildCommandResult::invalid_state;
        name = gameshared::trim(name);
        if (name.empty() || gameshared::utf16_length(name) > 24) return GuildCommandResult::name_invalid;
        auto next = ids_.next("guild");
        if (store_.try_create_guild(next, name, user).outcome != StoreWriteOutcome::committed)
            return GuildCommandResult::invalid_state;
        id = std::move(next);
        return GuildCommandResult::changed;
    }
    GuildCommandResult invite(std::string_view from, std::string_view to, StoreTime now,
                              std::string &id, std::string &name, std::int64_t &revision) {
        id.clear();
        name.clear();
        revision = 0;
        if (from.empty() || to.empty() || from == to) return GuildCommandResult::invalid_target;
        if (guild_id(to)) return GuildCommandResult::invalid_state;
        auto current = guild_id(from);
        std::optional<GuildData> guild;
        if (!current || !store_.try_get_guild(*current, guild)) return GuildCommandResult::invalid_state;
        if (guild->master_user_id != from) return GuildCommandResult::not_master;
        if (guild->members.size() >= 50) return GuildCommandResult::guild_full;
        id = *current;
        name = guild->name;
        GuildInviteRecord issued;
        std::optional<GuildInviteRecord> replaced;
        if (!invites_.try_issue(to,id,from,now+std::chrono::seconds(60),now,issued,replaced))
            return GuildCommandResult::invalid_state;
        revision = issued.revision;
        return GuildCommandResult::changed;
    }
    GuildCommandResult respond(std::string_view user, std::string_view id, bool accept, StoreTime now, std::string &from) {
        from.clear();
        GuildInviteRecord invite;
        if (!invites_.try_get(user,now,invite) || invite.guild_id != id) return GuildCommandResult::invite_expired;
        from = invite.from_user_id;
        if (!invites_.try_consume(user,id,invite.revision,now,invite)) return GuildCommandResult::invite_expired;
        if (!accept) return GuildCommandResult::changed;
        if (guild_id(user)) return GuildCommandResult::invalid_state;
        for (int attempt = 0; attempt < StoreRetry::max_attempts; ++attempt) {
            std::optional<GuildData> guild;
            if (!store_.try_get_guild(id,guild)) return GuildCommandResult::invite_expired;
            auto write = store_.try_add_member(id,guild->revision,user,50);
            if (write.outcome == StoreWriteOutcome::committed) return GuildCommandResult::changed;
            if (write.outcome == StoreWriteOutcome::stale) continue;
            if (write.rejection == GuildWriteRejection::guild_full) return GuildCommandResult::guild_full;
            if (write.rejection == GuildWriteRejection::guild_not_found) return GuildCommandResult::invite_expired;
            break;
        }
        return GuildCommandResult::invalid_state;
    }
};
enum class GuildInviteDecision { reject, ready, needs_guild_refresh };
inline GuildInviteDecision guild_invite_delivery(IGuildInviteStore &invites, GuildService &guilds,
        std::string_view user, std::string_view guild, std::string_view from, std::int64_t revision,
        StoreTime now, GuildInviteRecord &out) {
    if (!invites.try_get(user,now,out) || out.revision != revision || out.guild_id != guild || out.from_user_id != from) {
        out = {};
        return GuildInviteDecision::reject;
    }
    return guilds.guild_id(from) == guild ? GuildInviteDecision::ready : GuildInviteDecision::needs_guild_refresh;
}
inline std::vector<std::string> guild_chat_audience(const GuildRealtimeEnvelope &e, GuildService &guilds,
                                                    const std::vector<std::string> &local) {
    std::vector<std::string> result;
    if (e.kind != GuildRealtimeKind::guild_chat || guilds.guild_id(e.user_id) != e.guild_id) return result;
    for (const auto &user : local)
        if (guilds.guild_id(user) == e.guild_id && std::ranges::find(result,user) == result.end())
            result.push_back(user);
    return result;
}
} // namespace seamless::gateway
