#pragma once
#include "state.hpp"
#include <functional>
namespace seamless::gateway {
using StoreTime = common::AuthTime;
enum class StoreWriteOutcome { committed = 0, stale = 1, rejected = 2 };
enum class PartyWriteRejection {
    none = 0,
    party_not_found = 1,
    party_full = 2,
    user_already_in_party = 3,
    not_a_member = 4,
    party_id_in_use = 5
};
enum class GuildWriteRejection {
    none = 0,
    guild_not_found = 1,
    guild_full = 2,
    user_already_in_guild = 3,
    not_a_member = 4,
    guild_id_in_use = 5
};
enum class PartyRealtimeKind { invite = 0, party_changed = 1, party_removed = 2, presence_changed = 3, party_chat = 4 };
enum class GuildRealtimeKind { guild_changed = 0, guild_chat = 1, invite = 2 };
enum class ChatChannel { say = 0, party = 1, global = 2, guild = 3 };
struct PartyData {
    std::string party_id{};
    std::string leader_user_id{};
    std::vector<std::string> members{};
    std::int64_t revision{};
};
struct GuildData {
    std::string guild_id{};
    std::string name{};
    std::string master_user_id{};
    std::vector<std::string> members{};
    std::int64_t revision{};
};
struct PartyInviteData {
    std::string party_id{};
    std::string from_user_id{};
    StoreTime expires_utc{minimum_utc};
    std::int64_t revision{};
    std::int64_t party_revision{};
};
struct GuildInviteData {
    std::string guild_id{};
    std::string from_user_id{};
    StoreTime expires_utc{minimum_utc};
};
struct GuildInviteRecord {
    std::string guild_id{};
    std::string from_user_id{};
    StoreTime expires_utc{minimum_utc};
    std::int64_t revision{};
};
struct GuildInviteAcceptanceClaim {
    std::string user_id{};
    std::string guild_id{};
    std::string from_user_id{};
    std::int64_t invite_revision{};
    std::string auth_session_id{};
    std::string operation_id{};
};
struct GuildRefreshSnapshot {
    std::optional<GuildData> guild{};
    std::int64_t source_revision{};
};
struct PartyWriteResult {
    StoreWriteOutcome outcome{};
    PartyWriteRejection rejection{};
    std::optional<PartyData> party{};
    bool disbanded{};
};
struct GuildWriteResult {
    StoreWriteOutcome outcome{};
    GuildWriteRejection rejection{};
    std::optional<GuildData> guild{};
    bool disbanded{};
};
struct PartyRealtimeEnvelope {
    std::string message_id{};
    std::string source_gateway_id{};
    PartyRealtimeKind kind{};
    std::string party_id{};
    std::string user_id{};
    std::string from_user_id{};
    std::int64_t revision{};
    std::string text{};
    std::vector<std::string> affected_user_ids{};
    std::string sender_display_name{};
};
struct GuildRealtimeEnvelope {
    std::string message_id{};
    std::string source_gateway_id{};
    GuildRealtimeKind kind{};
    std::string guild_id{};
    std::int64_t revision{};
    std::string user_id{};
    std::string from_user_id{};
    std::string text{};
    std::string sender_display_name{};
    std::string guild_name{};
};
struct RealtimeChatEnvelope {
    std::string message_id{};
    std::string source_gateway_id{};
    ChatChannel channel{};
    std::string sender_user_id{};
    int zone_id{};
    std::string zone_name{};
    std::string text{};
    std::string zone_manager_id{};
    std::string sender_display_name{};
};
struct IPartyStore {
    virtual ~IPartyStore() = default;
    virtual bool try_get_party(std::string_view party_id, std::optional<PartyData> &party) = 0;
    virtual bool try_get_party_id_by_user(std::string_view user_id, std::optional<std::string> &party_id) = 0;
    virtual PartyWriteResult try_create_party(std::string_view party_id, std::string_view leader_user_id) = 0;
    virtual PartyWriteResult try_add_member(std::string_view party_id, std::int64_t expected_revision,
                                            std::string_view user_id, int max_members) = 0;
    virtual PartyWriteResult try_remove_member(std::string_view party_id, std::int64_t expected_revision,
                                               std::string_view user_id,
                                               std::optional<std::string> preferred_successor_user_id,
                                               int disband_when_at_most) = 0;
    virtual PartyWriteResult try_set_leader(std::string_view party_id, std::int64_t expected_revision,
                                            std::string_view new_leader_user_id) = 0;
    virtual PartyWriteResult try_disband(std::string_view party_id, std::int64_t expected_revision) = 0;
    virtual bool try_get_invite(std::string_view user_id, PartyInviteData &invite) = 0;
    virtual bool try_save_invite(std::string_view user_id, PartyInviteData invite, std::int64_t expected_party_revision,
                                 StoreTime now_utc, std::optional<PartyInviteData> &replaced_invite) = 0;
    virtual bool remove_invite(std::string_view user_id) = 0;
    virtual std::optional<std::string> disconnect_party_id(std::string_view user_id) {
        remove_invite(user_id);
        std::optional<std::string> id;
        try_get_party_id_by_user(user_id,id);
        return id;
    }
    virtual bool try_consume_invite(std::string_view user_id, std::string_view expected_party_id,
                                    std::int64_t expected_revision, StoreTime now_utc, PartyInviteData &invite) = 0;
    virtual std::vector<std::pair<std::string, PartyInviteData>> get_all_invites() = 0;
    virtual bool try_disband_abandoned_party(std::string_view party_id, std::int64_t expected_revision,
                                             StoreTime now_utc) = 0;
};
struct IGuildStore {
    virtual ~IGuildStore() = default;
    virtual bool try_get_guild(std::string_view guild_id, std::optional<GuildData> &guild) = 0;
    virtual bool try_get_guild_id_by_user(std::string_view user_id, std::optional<std::string> &guild_id) = 0;
    virtual GuildWriteResult try_create_guild(std::string_view guild_id, std::string_view name,
                                              std::string_view master_user_id) = 0;
    virtual GuildWriteResult try_add_member(std::string_view guild_id, std::int64_t expected_revision,
                                            std::string_view user_id, int max_members) = 0;
    virtual GuildWriteResult try_remove_member(std::string_view guild_id, std::int64_t expected_revision,
                                               std::string_view user_id) = 0;
    virtual bool try_get_invite(std::string_view user_id, GuildInviteData &invite) = 0;
    virtual void save_invite(std::string_view user_id, GuildInviteData invite) = 0;
    virtual bool remove_invite(std::string_view user_id) = 0;
    virtual std::vector<GuildData> get_all_guilds() = 0;
    virtual std::vector<std::pair<std::string, GuildInviteData>> get_all_invites() = 0;
    virtual bool replace_guild(std::string_view guild_id, std::optional<GuildData> snapshot,
                               std::int64_t source_revision) = 0;
    virtual bool restore_guild(std::string_view guild_id, std::optional<GuildData> snapshot,
                               std::int64_t source_revision) = 0;
    virtual GuildRefreshSnapshot export_guild(std::string_view guild_id) = 0;
    virtual void replace_all(std::vector<GuildData> guilds) = 0;
};
struct IGuildInviteStore {
    virtual ~IGuildInviteStore() = default;
    virtual bool locally_has_no_invite(std::string_view) { return false; }
    virtual bool try_get(std::string_view user_id, StoreTime now_utc, GuildInviteRecord &invite) = 0;
    virtual bool try_issue(std::string_view user_id, std::string_view guild_id, std::string_view from_user_id,
                           StoreTime expires_utc, StoreTime now_utc, GuildInviteRecord &issued,
                           std::optional<GuildInviteRecord> &replaced) = 0;
    virtual bool try_consume(std::string_view user_id, std::string_view expected_guild_id,
                             std::int64_t expected_revision, StoreTime now_utc, GuildInviteRecord &invite) = 0;
    virtual bool try_remove(std::string_view user_id, std::int64_t expected_revision) = 0;
    virtual bool try_remove_exact(std::string_view user_id, std::string_view expected_guild_id,
                                  std::string_view expected_from_user_id, std::int64_t expected_revision) = 0;
    virtual bool try_claim_acceptance(std::string_view user_id, std::string_view expected_guild_id,
                                      std::string_view expected_from_user_id, std::int64_t expected_revision,
                                      std::string_view auth_session_id, std::string_view operation_id,
                                      StoreTime now_utc, GuildInviteAcceptanceClaim &claim) = 0;
    virtual bool try_complete_acceptance(GuildInviteAcceptanceClaim claim) = 0;
    virtual bool try_get_pending_acceptance(std::string_view user_id, std::string_view auth_session_id,
                                            std::string_view operation_id, GuildInviteAcceptanceClaim &claim) = 0;
    virtual std::vector<std::string> sweep_expired(StoreTime now_utc) = 0;
};
struct IRealtimeMessageBus {
    virtual ~IRealtimeMessageBus() = default;
    virtual bool is_ready() = 0;
    virtual std::int64_t invalid_message_count() = 0;
    virtual void publish(RealtimeChatEnvelope envelope) = 0;
    virtual int drain(int max_items, const std::function<void(const RealtimeChatEnvelope &)> &sink) = 0;
};
struct IGuildRealtimeBus {
    virtual ~IGuildRealtimeBus() = default;
    virtual bool is_ready() = 0;
    virtual std::int64_t invalid_message_count() = 0;
    virtual std::int64_t dropped_message_count() = 0;
    virtual void publish(GuildRealtimeEnvelope envelope) = 0;
    virtual int drain(int max_items, const std::function<void(const GuildRealtimeEnvelope &)> &sink) = 0;
};
struct IPartyRealtimeBus {
    virtual ~IPartyRealtimeBus() = default;
    virtual bool is_ready() = 0;
    virtual std::int64_t invalid_message_count() = 0;
    virtual void publish(PartyRealtimeEnvelope envelope) = 0;
    virtual int drain(int max_items, const std::function<void(const PartyRealtimeEnvelope &)> &sink) = 0;
};
} // namespace seamless::gateway
