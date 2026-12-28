#pragma once
#include <seamless/gateway/session_entity_id.hpp>
#include <seamless/gateway/stores.hpp>

namespace seamless::gateway {
enum class PartyCommandResult { changed, invalid_target, invalid_state, not_leader, party_full, invite_expired };

class PartyService {
    IPartyStore &store_;
    GatewayEntityIdGenerator &ids_;

    bool cleanup(const PartyInviteData &invite, StoreTime now) {
        return store_.try_disband_abandoned_party(invite.party_id, invite.party_revision, now);
    }
  public:
    PartyService(IPartyStore &store, GatewayEntityIdGenerator &ids) : store_(store), ids_(ids) {}
    using Online = std::function<bool(std::string_view)>;

    static std::optional<std::string> successor(const PartyData &party, std::string_view leaving, const Online &online) {
        for (const auto &member : party.members)
            if (member != leaving && online(member)) return member;
        return {};
    }

    PartyCommandResult remove(std::string_view actor, std::optional<std::string_view> kicked,
                              const Online &online, std::string &id, bool &disbanded,
                              std::vector<std::string> &affected) {
        id.clear();
        disbanded = false;
        affected.clear();
        auto user = kicked.value_or(actor);
        for (int i = 0; i < StoreRetry::max_attempts; ++i) {
            auto found = party_id(actor);
            std::optional<PartyData> data;
            if (!found || !store_.try_get_party(*found, data)) return PartyCommandResult::invalid_state;
            if (kicked) {
                if (data->leader_user_id != actor) return PartyCommandResult::not_leader;
                if (actor == user || std::ranges::find(data->members, user) == data->members.end())
                    return PartyCommandResult::invalid_target;
            }
            id = *found;
            affected = data->members;
            auto next = data->leader_user_id == user ? successor(*data, user, online) : std::nullopt;
            auto write = store_.try_remove_member(id, data->revision, user, next, 1);
            if (write.outcome == StoreWriteOutcome::committed) {
                disbanded = write.disbanded;
                store_.remove_invite(user);
                return PartyCommandResult::changed;
            }
            if (write.outcome != StoreWriteOutcome::stale) break;
        }
        return PartyCommandResult::invalid_state;
    }

    bool disconnect(std::string_view user, const Online &online, std::string &id) {
        id.clear();
        auto found = store_.disconnect_party_id(user);
        if (!found) return false;
        id = *found;
        for (int i = 0; i < StoreRetry::max_attempts; ++i) {
            std::optional<PartyData> data;
            if (!store_.try_get_party(id, data) || data->leader_user_id != user) break;
            auto next = successor(*data, user, online);
            if (!next || store_.try_set_leader(id, data->revision, *next).outcome != StoreWriteOutcome::stale) break;
        }
        return true;
    }

    std::vector<std::string> candidates(std::string_view requester, const std::vector<std::string> &online) {
        std::vector<std::string> result;
        for (const auto &user : online) {
            if (result.size() == 8) break;
            if (user != requester && !party_id(user)) result.push_back(user);
        }
        return result;
    }
    std::optional<std::string> party_id(std::string_view user) {
        std::optional<std::string> id;
        store_.try_get_party_id_by_user(user, id);
        return id;
    }
    PartyCommandResult invite(std::string_view from, std::string_view to, StoreTime now,
                              std::string &id, bool &created) {
        id.clear();
        created = false;
        if (from.empty() || to.empty() || from == to) return PartyCommandResult::invalid_target;
        if (party_id(to)) return PartyCommandResult::invalid_state;
        auto existing = party_id(from);
        std::optional<PartyData> party;
        if (existing) {
            if (!store_.try_get_party(*existing, party)) return PartyCommandResult::invalid_state;
            if (party->leader_user_id != from) return PartyCommandResult::not_leader;
            if (party->members.size() >= 4) return PartyCommandResult::party_full;
            id = *existing;
        } else {
            auto fresh = ids_.next("party");
            if (store_.try_create_party(fresh, from).outcome != StoreWriteOutcome::committed)
                return PartyCommandResult::invalid_state;
            id = fresh;
            created = true;
            if (!store_.try_get_party(id, party)) return PartyCommandResult::invalid_state;
        }
        PartyInviteData data{id, std::string(from), now + std::chrono::seconds(60)};
        std::optional<PartyInviteData> replaced;
        if (!store_.try_save_invite(to, data, party->revision, now, replaced)) {
            if (created) store_.try_disband_abandoned_party(id, party->revision, now);
            return PartyCommandResult::invalid_state;
        }
        if (replaced && replaced->party_id != id) cleanup(*replaced, now);
        return PartyCommandResult::changed;
    }
    PartyCommandResult respond(std::string_view user, std::string_view id, bool accept, StoreTime now,
                               std::string &inviter, bool &disbanded) {
        inviter.clear();
        disbanded = false;
        PartyInviteData invite, consumed;
        if (!store_.try_get_invite(user, invite) || invite.party_id != id ||
            !store_.try_consume_invite(user, id, invite.revision, now, consumed))
            return PartyCommandResult::invite_expired;
        inviter = consumed.from_user_id;
        if (now > consumed.expires_utc || !accept) {
            disbanded = cleanup(consumed, now);
            return now > consumed.expires_utc ? PartyCommandResult::invite_expired : PartyCommandResult::changed;
        }
        if (party_id(user)) return PartyCommandResult::invalid_state;
        for (int i = 0; i < StoreRetry::max_attempts; ++i) {
            std::optional<PartyData> party;
            if (!store_.try_get_party(id, party)) return PartyCommandResult::invite_expired;
            auto write = store_.try_add_member(id, party->revision, user, 4);
            if (write.outcome == StoreWriteOutcome::committed) return PartyCommandResult::changed;
            if (write.outcome == StoreWriteOutcome::stale) continue;
            if (write.rejection == PartyWriteRejection::party_full) return PartyCommandResult::party_full;
            if (write.rejection == PartyWriteRejection::party_not_found) return PartyCommandResult::invite_expired;
            break;
        }
        return PartyCommandResult::invalid_state;
    }
    bool cleanup_abandoned(std::string_view id,StoreTime now) {
        std::optional<PartyData> party;
        return store_.try_get_party(id,party) && store_.try_disband_abandoned_party(id,party->revision,now);
    }
    std::vector<std::string> sweep_expired(StoreTime now) {
        auto invites = store_.get_all_invites();
        std::vector<std::string> expired;
        for (const auto &[user, invite] : invites) {
            PartyInviteData consumed;
            if (now > invite.expires_utc &&
                store_.try_consume_invite(user, invite.party_id, invite.revision, now, consumed)) {
                expired.push_back(user);
                cleanup(consumed, now);
            }
        }
        return expired;
    }
};
} // namespace seamless::gateway
