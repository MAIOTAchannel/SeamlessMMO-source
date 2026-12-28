#include <seamless/gateway/progress_read.hpp>
#include <algorithm>
#include <map>
#include <seamless/gateway/progress_command.hpp>
#include <seamless/gateway/progress_json.hpp>
#include <set>

namespace seamless::gateway {
namespace {
using Names = std::vector<std::string>;
const std::map<std::string_view, Names> failures{
    {"UseItem", {"InvalidState"}},
    {"DiscardItem", {"InvalidState", "NotEnoughItems"}},
    {"Craft", {"UnknownRecipe", "NotEnoughItems", "SlotFull"}},
    {"Gather", {"Cooldown", "InvalidState", "UnknownItem", "SlotFull"}},
    {"Equip", {"InvalidState", "SlotFull"}},
    {"Unequip", {"InvalidState", "SlotFull"}},
    {"Buy", {"InvalidState", "UnknownItem", "NotEnoughGold", "SlotFull"}},
    {"Sell", {"InvalidState", "UnknownItem", "NotEnoughItems"}},
    {"SetCharacterClass", {"InvalidState", "NoChange"}},
    {"AcceptQuest", {"UnknownQuest", "InvalidState", "TooManyActive"}},
    {"AbandonQuest", {"UnknownQuest", "InvalidState"}},
    {"ClaimQuestReward", {"UnknownQuest", "InvalidState", "LimitReached"}},
    {"UnlockSkill", {"UnknownSkill", "AlreadyLearned", "LevelTooLow", "ParentNotLearned", "NotEnoughPoints"}},
    {"AssignSkillLoadout", {"InvalidSlot", "UnknownSkill", "Locked"}}};
bool valid_domains(std::string_view op, const Names &d) {
    if (op == "UseItem" || op == "DiscardItem")
        return d == Names{"Inventory"};
    if (op == "Gather" || op == "Craft")
        return d == Names{"Inventory"} || d == Names{"Compendium", "Inventory"} ||
               d == Names{"Inventory", "Quest"} || d == Names{"Compendium", "Inventory", "Quest"};
    if (op == "Equip" || op == "Unequip")
        return d == Names{"Equipment", "Inventory"} ||
               (op == "Equip" && d == Names{"Equipment", "Inventory", "Quest"});
    if (op == "Buy" || op == "Sell")
        return d == Names{"Inventory", "Wallet"};
    if (op == "SetCharacterClass")
        return d == Names{"Status"};
    if (op == "AcceptQuest" || op == "AbandonQuest")
        return d == Names{"Quest"};
    if (op == "ClaimQuestReward")
        return d == Names{"Quest", "Status"};
    if (op == "UnlockSkill")
        return d == Names{"Skill", "Status"};
    return op == "AssignSkillLoadout" && d == Names{"Skill"};
}
} // namespace
bool valid_progress_command(const gameshared::NormalProgressCommand &c) {
    return c.command_epoch > 0 && c.sequence > 0 && c.sequence < INT64_MAX &&
           c.expected_progress_revision >= 0 && failures.contains(c.operation) && c.item_id.size() <= 128 &&
           c.recipe_id.size() <= 128 && c.quest_id.size() <= 128 && c.skill_id.size() <= 128 &&
           c.gather_node_id.size() <= 128;
}
std::string frozen_command_json(const gameshared::NormalProgressCommand &c) {
    return "{\"CommandEpoch\":" + std::to_string(c.command_epoch) +
           ",\"Sequence\":" + std::to_string(c.sequence) +
           ",\"ExpectedProgressRevision\":" + std::to_string(c.expected_progress_revision) +
           ",\"Operation\":" + progress_json_string(c.operation) +
           ",\"SlotIndex\":" + std::to_string(c.slot_index) + ",\"Count\":" + std::to_string(c.count) +
           ",\"ItemId\":" + progress_json_string(c.item_id) +
           ",\"RecipeId\":" + progress_json_string(c.recipe_id) +
           ",\"EquipmentSlot\":" + std::to_string(c.equipment_slot) +
           ",\"QuestId\":" + progress_json_string(c.quest_id) +
           ",\"SkillId\":" + progress_json_string(c.skill_id) +
           ",\"LoadoutSlot\":" + std::to_string(c.loadout_slot) +
           ",\"CharacterClass\":" + std::to_string(c.character_class) +
           ",\"GatherNodeId\":" + progress_json_string(c.gather_node_id) + "}";
}
std::string normal_command_body(const RemoteProgressConsumer &c, std::string_view json) {
    return "{\"ProtocolVersion\":2,\"UserId\":" + progress_json_string(c.user_id) +
           ",\"SessionEpoch\":" + std::to_string(c.session_epoch) +
           ",\"AuthSessionId\":" + progress_json_string(c.auth_session_id) +
           ",\"ConsumerEpoch\":" + std::to_string(c.consumer_epoch) +
           ",\"ConsumerClaimId\":" + progress_json_string(c.consumer_claim_id) +
           ",\"GatewayInstanceId\":" + progress_json_string(c.gateway_instance_id) +
           ",\"RoutingOwnerFencingToken\":" + std::to_string(c.routing_owner_fencing_token) +
           ",\"Command\":" + std::string(json) + "}";
}
NormalCommandReply decode_normal_command(std::string_view body, const gameshared::NormalProgressCommand &c,
                                         const RemoteProgressConsumer &consumer, int version,
                                         std::string_view fingerprint, bool check_coordinator_snapshot, bool *valid_response) {
    if (valid_response) *valid_response=false;
    NormalCommandReply unavailable;
    unavailable.command_epoch = c.command_epoch;
    unavailable.next_sequence = c.sequence;
    try {
        auto value = boost::json::parse(body);
        const auto &o = value.as_object();
        auto num = [&](const char *key) -> std::int64_t {
            auto *v = o.if_contains(key);
            return v ? v->as_int64() : 0;
        };
        NormalCommandReply r;
        r.outcome = std::string(o.at("Outcome").as_string());
        if (auto *v = o.if_contains("Message"); v && !v->is_null())
            r.message = std::string(v->as_string());
        if (auto *v = o.if_contains("Recorded"))
            r.recorded = v->as_bool();
        r.command_epoch = num("CommandEpoch");
        r.next_sequence = num("NextSequence");
        r.progress_revision = num("ProgressRevision");
        if (auto *d = o.if_contains("ChangedDomains"))
            for (auto &domain : d->as_array())
                r.domains.emplace_back(domain.as_string());
        auto *p = o.if_contains("Player");
        bool player = p && !p->is_null();
        if (r.command_epoch != c.command_epoch || r.next_sequence <= 0 || r.progress_revision < 0)
            return unavailable;
        if (r.recorded) {
            if (r.next_sequence != c.sequence + 1)
                return unavailable;
            if (r.outcome != "Ok") {
                auto &allowed = failures.at(c.operation);
                if (player || !r.domains.empty() ||
                    (r.outcome != "StaleRevision" && r.outcome != "LimitExceeded" &&
                     std::ranges::find(allowed, r.outcome) == allowed.end()))
                    return unavailable;
            } else {
                if (!player || !valid_domains(c.operation, r.domains))
                    return unavailable;
                const auto &obj = p->as_object();
                if (obj.at("UserId").as_string() != consumer.user_id ||

                    (obj.if_contains("ProgressRevision") ? obj.at("ProgressRevision").as_int64() : 0) !=
                        r.progress_revision)
                    return unavailable;
                r.player = std::make_shared<PlayerSnapshot>(decode_player_snapshot(obj));
                if (valid_response) *valid_response=true;
                // RemoteProgressCoordinator.cs:1107-1116 validates command snapshots independently of
                // the stronger NormalProgressClient.ValidPlayer rules used by Register and Query.
                if (check_coordinator_snapshot &&
                    (r.player->fields.at("CatalogVersion").as_int64()!=version ||
                     r.player->fields.at("CatalogFingerprint").as_string()!=fingerprint ||
                     !valid_coordinator_snapshot(r.player->fields))) {
                    unavailable.coordinator_invalid = true;
                    return unavailable;
                }
            }
        } else {
            if (player || !r.domains.empty())
                return unavailable;
            if (r.outcome != "SequenceOutOfOrder" && r.outcome != "IdempotencyConflict") {
                static const std::set<std::string> allowed{
                    "InvalidInput", "SessionExpired", "ConsumerSuperseded", "CommandEpochExpired",
                    "Busy",         "Unavailable",    "OutboxBackpressure"};
                if (!allowed.contains(r.outcome) || r.next_sequence != c.sequence)
                    return unavailable;
            }
        }
        if (valid_response) *valid_response=true;
        return r;
    } catch (const std::exception &) {
        return unavailable;
    }
}
} // namespace seamless::gateway
