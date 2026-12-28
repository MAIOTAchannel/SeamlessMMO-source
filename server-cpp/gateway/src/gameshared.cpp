#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/gameshared_skills.hpp>
#include <seamless/gateway/gameshared_handoff.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <cmath>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/transport.hpp>
#include <seamless/gateway/progress_command.hpp>
#include <seamless/gateway/progress_probe.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/progress_scenario_gate.hpp>
#include <seamless/gameshared/catalogs.hpp>
#include <seamless/gameshared/starter_town.hpp>
#include <seamless/common/crypto.hpp>
#include <cstdlib>
#include <packets.hpp>
#include <algorithm>
#include <map>
#include <iostream>
#include <stdexcept>

namespace seamless::gateway {
namespace town = netpacket::packets::NetworkPackets::StarterTown;

struct PendingTownEntry {
    std::shared_ptr<GatewaySession> session;
    std::shared_ptr<const ZoneConnection> zone;
    town::StarterTownServiceValidateRequestPacket request;
    common::AuthTime deadline;
};
class GameSharedRuntime {
public:
    gameshared::QuestCatalog quests;
    gameshared::ItemCatalog items;
    gameshared::SkillCatalog skills;
    struct Status {
        std::int32_t level{1}, experience{}, unspent_skill_points{}, character_class{};
    };
    std::map<std::string, Status, std::less<>> statuses;
    std::map<std::string, PresenceVitals, std::less<>> vitals;
    std::map<std::string, PendingTownEntry> town_entries;
    std::map<std::pair<PeerKey, std::int32_t>, std::string> sessions_by_zone_entity;
    struct Execution {
        std::string skill;
        std::int64_t id;
        common::AuthTime requested;
    };
    std::map<std::string, Execution> executions;
    std::set<std::string> draining_skills;
    SkillService skill_service{skills};
    std::uint64_t next_execution{};
    struct Permit {
        netpacket::packets::AdventureOperationPermitPacket packet;
        std::string user, gateway;
        std::int64_t fence{};
        common::AuthTime expires;
    };
    std::map<std::string, Permit> permits;
    struct Alias { std::string previous; Permit replacement; common::AuthTime until; };
    std::map<std::string, std::deque<Alias>> aliases;
    std::uint64_t next_permit_epoch{};
    using Request = netpacket::packets::AdventureInteractionRequestPacket;
    std::map<std::shared_ptr<GatewaySession>, Request> staged;
    struct PendingAdventure { Request request; std::string success; };
    std::map<std::shared_ptr<GatewaySession>, PendingAdventure> operations;
};

using AdventureRequest = GameSharedRuntime::Request;
// Guid.TryParseExact trims .NET whitespace before matching the requested N or D format.
static bool guid_format(std::string_view value, bool dashed) {
    const auto body = gameshared::trim(value);
    if (body.size() != (dashed ? 36U : 32U)) return false;
    for (std::size_t i = 0; i < body.size(); ++i) {
        if (dashed && (i == 8 || i == 13 || i == 18 || i == 23)) {
            if (body[i] != '-') return false;
        } else if (std::string_view("0123456789abcdefABCDEF").find(body[i]) == std::string_view::npos) return false;
    }
    return true;
}

static void adventure_result(Ports &ports, const GatewaySession &s, const AdventureRequest &r, bool ok,
                             std::string code, std::string message, bool consumed, bool retryable) {
    ports.send_control(s.client_peer, netpacket::packets::AdventureOperationResultPacket{
        r.interaction_execution_id, r.operation_sequence, ok, std::move(code), std::move(message), consumed, retryable});
}

static std::string permit_error(Ports &ports, const GatewaySession &s, const AdventureRequest &r,
                                GameSharedRuntime::Permit *refresh = nullptr) {
    auto now = ports.clock.utc();
    SessionOwnershipLookup owned;
    try {
        owned = stores(ports).session_owners->lookup(s.session_id, ports.config.gateway_id, now);
    } catch (...) { return "OwnershipUnavailable"; }
    if (gameshared::is_null_or_whitespace(r.adventure_operation_permit) || r.operation_sequence <= 0 ||
        r.operation_sequence > INT32_MAX || !guid_format(r.interaction_execution_id, false)) return "Malformed";
    auto &permits = ports.gameshared->permits;
    auto it = std::ranges::find_if(permits, [&r](const auto &entry) {
        return entry.second.packet.adventure_operation_permit == r.adventure_operation_permit;
    });
    const GameSharedRuntime::Permit *found = it == permits.end() ? nullptr : &it->second;
    if (!found && refresh) {
        for (const auto &[session_id, aliases] : ports.gameshared->aliases)
            for (const auto &alias : aliases)
                if (alias.previous == r.adventure_operation_permit && alias.until > now) found = &alias.replacement;
    }
    if (!found) return "UnknownOrSuperseded";
    const auto &permit = *found;
    if (!refresh && permit.expires <= now) return "Expired";
    if (owned.status != SessionOwnershipStatus::owned_by_self || owned.ownership.is_lease_expired(now) ||
        owned.ownership.session_id != s.session_id || owned.ownership.gateway_id != ports.config.gateway_id ||
        owned.ownership.zone_id != s.current_zone_id || owned.ownership.fencing_token != permit.fence ||
        owned.ownership.fencing_token != s.ownership_fencing_token || permit.gateway != ports.config.gateway_id)
        return "OwnershipLost";
    const auto &p = permit.packet;
    if (permit.user != s.user_id || p.session_id != s.session_id || p.zone_id != s.current_zone_id ||
        p.zone_instance_id != s.current_zone_manager_id || p.transfer_generation != s.current_transfer_sequence ||
        r.session_id != s.session_id || r.zone_instance_id != s.current_zone_manager_id ||
        r.transfer_generation != s.current_transfer_sequence) return "BindingMismatch";
    if (refresh) *refresh = permit;
    return {};
}

static bool adventure_ready(Ports &ports, const GatewaySession &s, const AdventureRequest &r) {
    auto error = permit_error(ports, s, r);
    if (!error.empty()) {
        adventure_result(ports, s, r, false, "Rejected", error, false, true);
        return false;
    }
    if (!s.zone_peer || s.is_transfer_pending || !s.is_initial_zone_ready) {
        adventure_result(ports, s, r, false, "NotReady", "Current zone is not ready.", false, true);
        return false;
    }
    return true;
}

static bool valid_metadata(const AdventureRequest &r) {
    return r.protocol_version == 2 && r.command_epoch > 0 && r.sequence > 0 && r.sequence < INT64_MAX &&
           r.expected_progress_revision >= 0;
}

static void invalid_terminal(Ports &ports, const GatewaySession &s, const AdventureRequest &r) {
    ports.send_control(s.client_peer, netpacket::packets::ProgressTerminalPacket{
        2, r.operation, "InvalidInput", false, r.command_epoch, r.sequence, r.sequence, r.expected_progress_revision, {}});
}

static void start_adventure(Ports &ports, const std::shared_ptr<GatewaySession> &s, const AdventureRequest &r,
                            gameshared::NormalProgressCommand command, std::string success) {
    command.command_epoch = r.command_epoch;
    command.sequence = r.sequence;
    command.expected_progress_revision = r.expected_progress_revision;
    if (!s->remote_progress_consumer || !s->zone_peer || s->remote_batch_sequence_exhausted() ||
        s->remote_batch_sequence == INT64_MAX || !valid_progress_command(command) || !ports.progress) {
        adventure_result(ports, *s, r, false, "NotReady", "Remote progress is not ready for this session.", false, true);
        return;
    }
    ports.gameshared->operations.insert_or_assign(s, GameSharedRuntime::PendingAdventure{r, std::move(success)});
    if (!try_begin_verified_adventure_command(ports, *s, std::move(command))) {
        ports.gameshared->operations.erase(s);
        adventure_result(ports, *s, r, false, "NotReady", "Remote command bridge is busy.", false, true);
    }
}

void complete_remote_adventure_operation(Ports &ports, GatewaySession &s, const gameshared::NormalProgressCommand &command,
                                         const NormalCommandReply &reply) {
    auto &ops = ports.gameshared->operations;
    auto it = std::ranges::find_if(ops, [&s](const auto &entry) { return entry.first.get() == &s; });
    if (it == ops.end()) return;
    auto &r = it->second.request;
    if (r.command_epoch != command.command_epoch || r.sequence != command.sequence || r.operation != command.operation) return;
    auto pending = std::move(it->second);
    ops.erase(it);
    bool retry = reply.outcome == "Busy" || reply.outcome == "OutboxBackpressure" || reply.outcome == "Unavailable" ||
                 reply.outcome == "Canceled" || reply.outcome == "Unknown";
    bool ok = reply.outcome == "Ok" && reply.recorded;
    adventure_result(ports, s, pending.request, ok, ok ? pending.success : retry ? "NotReady" : reply.outcome,
                     ok ? "Interaction completed." : reply.message, !retry && reply.recorded, retry);
}

static void on_adventure_request(Ports &ports, PeerKey peer, const AdventureRequest &r) {
    auto s = ports.state.sessions.retain_by_client(peer);
    if (!s || !adventure_ready(ports, *s, r)) return;
    auto zone = ports.state.zones.find_by_peer(*s->zone_peer);
    if (!zone || !zone->is_adventure_mode) {
        adventure_result(ports, *s, r, false, "NotReady", "Adventure interaction is unavailable in this zone.", false, true);
        return;
    }
    if (!valid_metadata(r) || (r.operation != "Gather" && r.operation != "Craft" && r.operation != "AcceptQuest" &&
        r.operation != "ClaimQuestReward" && r.operation != "Equip" && r.operation != "Unequip")) {
        if (valid_metadata(r) && !gameshared::is_null_or_whitespace(r.operation)) invalid_terminal(ports, *s, r);
        adventure_result(ports, *s, r, false, "InvalidInput", "Adventure interaction requires v2 command metadata.", false, false);
        return;
    }
    if (ports.gameshared->operations.contains(s)) {
        adventure_result(ports, *s, r, false, "NotReady", "Previous adventure operation is still pending.", false, true);
        return;
    }
    ports.gameshared->staged[s] = r;
    if (!ports.send_control(*s->zone_peer, netpacket::packets::AdventureZoneInteractionRequestPacket{
            r.node_id, r.interaction_kind, r.interaction_execution_id, r.adventure_operation_permit, r.operation_sequence,
            s->session_id, s->current_zone_manager_id, s->current_transfer_sequence, s->user_id}))
        adventure_result(ports, *s, r, false, "NotReady", "Current zone could not receive interaction.", false, true);
}

static int quest_status(const GatewaySession &s, std::string_view id) {
    if (!s.remote_progress_snapshot) return 0;
    auto quests = s.remote_progress_snapshot->fields.if_contains("Quests");
    if (!quests || !quests->is_array()) return 0;
    for (const auto &row : quests->as_array()) {
        auto &q = row.as_object();
        if (q.at("QuestId").as_string() == id) return static_cast<int>(q.at("Status").as_int64());
    }
    return 0;
}

static void on_adventure_verified(Ports &ports, PeerKey peer, const netpacket::packets::AdventureZoneInteractionResultPacket &p) {
    auto zone = ports.state.zones.find_by_peer(peer);
    auto s = ports.state.sessions.retain_by_id(p.session_id);
    if (!zone || !s || s->zone_peer != peer || s->is_transfer_pending || s->user_id != p.user_id ||
        s->current_zone_id != zone->zone_id || p.zone_instance_id != s->current_zone_manager_id ||
        p.transfer_generation != s->current_transfer_sequence) return;
    AdventureRequest r;
    r.node_id = p.node_id;
    r.interaction_kind = p.interaction_kind;
    r.interaction_execution_id = p.interaction_execution_id;
    r.adventure_operation_permit = p.adventure_operation_permit;
    r.operation_sequence = p.operation_sequence;
    r.session_id = p.session_id;
    r.zone_instance_id = p.zone_instance_id;
    r.transfer_generation = p.transfer_generation;
    if (!permit_error(ports, *s, r).empty()) {
        adventure_result(ports, *s, r, false, "Rejected", "Permit no longer valid.", false, true);
        return;
    }
    auto staged = ports.gameshared->staged.extract(s);
    if (!staged || staged.mapped().interaction_execution_id != p.interaction_execution_id ||
        staged.mapped().operation_sequence != p.operation_sequence) {
        adventure_result(ports, *s, r, false, "NotReady", "Interaction metadata was not staged.", false, true);
        return;
    }
    if (!p.verified) {
        adventure_result(ports, *s, r, false, p.result_code, "Zone verification failed.", false, true);
        return;
    }
    gameshared::NormalProgressCommand command;
    std::string success;
    if (p.interaction_kind == 3 && (p.node_id == "trail_grassland_iron_ore_01" || p.node_id == "trail_grassland_fiber_01")) {
        command.operation = "Gather";
        command.gather_node_id = p.node_id;
        success = "Gathered";
    } else if (p.interaction_kind == 2 && p.node_id == "trail_village_crafting_station") {
        command.operation = "Craft";
        command.recipe_id = "recipe_trail_armor";
        success = "Crafted";
    } else if (p.interaction_kind == 1 && p.node_id == "trail_village_requester") {
        const auto prep = quest_status(*s, "q_trail_preparation"), guardian = quest_status(*s, "q_trail_guardian");
        if (prep == 0 || prep == 2) {
            command.quest_id = "q_trail_preparation";
            command.operation = prep == 0 ? "AcceptQuest" : "ClaimQuestReward";
        } else if ((guardian == 0 && prep == 3) || guardian == 2) {
            command.quest_id = "q_trail_guardian";
            command.operation = guardian == 0 ? "AcceptQuest" : "ClaimQuestReward";
        } else {
            adventure_result(ports, *s, r, false, "InvalidState", "Node does not authorize this interaction.", false, false);
            return;
        }
        success = "QuestUpdated";
    } else {
        adventure_result(ports, *s, r, false, "InvalidNode", "Node does not authorize this interaction.", false, false);
        return;
    }
    if (command.operation != staged.mapped().operation) {
        invalid_terminal(ports, *s, staged.mapped());
        adventure_result(ports, *s, r, false, "OperationMismatch", "Declared operation no longer matches the node state.", false, false);
        return;
    }
    start_adventure(ports, s, staged.mapped(), std::move(command), std::move(success));
}

template<class Packet>
static void equipment(Ports &ports, PeerKey peer, const Packet &p) {
    gameshared::NormalProgressCommand c;
    if constexpr (requires { p.slot_index; }) {
        c.operation = "Equip";
        c.slot_index = p.slot_index;
    } else {
        c.operation = "Unequip";
        c.equipment_slot = p.equip_slot;
    }
    auto s = ports.state.sessions.retain_by_client(peer);
    auto zone = s && s->zone_peer ? ports.state.zones.find_by_peer(*s->zone_peer) : nullptr;
    if (!zone || !zone->is_adventure_mode) {
        try_queue_remote_command(ports, peer, p.protocol_version, p.command_epoch, p.sequence, p.expected_progress_revision, std::move(c));
        return;
    }
    AdventureRequest r;
    r.operation = c.operation;
    r.adventure_operation_permit = p.adventure_operation_permit;
    r.operation_sequence = p.operation_sequence;
    r.interaction_execution_id = p.interaction_execution_id;
    r.session_id = p.session_id;
    r.zone_instance_id = p.zone_instance_id;
    r.transfer_generation = p.transfer_generation;
    r.protocol_version = p.protocol_version;
    r.command_epoch = p.command_epoch;
    r.sequence = p.sequence;
    r.expected_progress_revision = p.expected_progress_revision;
    if (!adventure_ready(ports, *s, r)) return;
    if (!valid_metadata(r)) {
        invalid_terminal(ports, *s, r);
        adventure_result(ports, *s, r, false, "InvalidInput", "Adventure equipment requires v2 command metadata.", false, false);
        return;
    }
    if (ports.gameshared->operations.contains(s)) {
        adventure_result(ports, *s, r, false, "NotReady", "Previous adventure operation is still pending.", false, true);
        return;
    }
    start_adventure(ports, s, r, std::move(c), r.operation == "Equip" ? "Equipped" : "Unequipped");
}

static void store_permit(GameSharedRuntime &r, GameSharedRuntime::Permit replacement, common::AuthTime now) {
    const auto id = replacement.packet.session_id;
    if (auto old = r.permits.find(id); old != r.permits.end()) {
        auto &aliases = r.aliases[id];
        while (!aliases.empty() && (aliases.front().until <= now || aliases.size() >= 2)) aliases.pop_front();
        aliases.push_back({old->second.packet.adventure_operation_permit, replacement, now + std::chrono::seconds(30)});
    }
    r.permits.insert_or_assign(id, std::move(replacement));
}

static std::optional<std::string> new_permit_token(Ports &ports) {
    auto guid = common::make_guid([&ports](std::span<unsigned char> bytes) {
        ports.entropy.fill(std::as_writable_bytes(bytes));
        return true;
    });
    if (guid) std::erase(*guid, '-');
    return guid;
}

static bool send_binding_permit(Ports &ports, GatewaySession &s) {
    netpacket::packets::AdventureOperationPermitPacket packet;
    packet.session_id = s.session_id;
    packet.zone_id = s.current_zone_id;
    packet.zone_instance_id = s.current_zone_manager_id;
    packet.transfer_generation = s.current_transfer_sequence;
    auto zone = s.zone_peer ? ports.state.zones.find_by_peer(*s.zone_peer) : nullptr;
    packet.is_adventure_mode = zone && zone->is_adventure_mode;
    if (packet.is_adventure_mode) {
        auto &runtime = *ports.gameshared;
        packet.adventure_permit_epoch = static_cast<std::int64_t>(++runtime.next_permit_epoch);
        if (packet.adventure_permit_epoch <= 0 ||
            (runtime.permits.size() >= 4096 && !runtime.permits.contains(s.session_id))) return false;
        auto guid = new_permit_token(ports);
        if (!guid) return false;
        packet.adventure_operation_permit = *guid;
        auto expires = ports.clock.utc() + std::chrono::minutes(20);
        packet.expires_at_unix_milliseconds = std::chrono::floor<std::chrono::milliseconds>(expires).time_since_epoch().count();
        store_permit(runtime, {packet, s.user_id, ports.config.gateway_id, s.ownership_fencing_token, expires}, ports.clock.utc());
    }
    return ports.send_control(s.client_peer, packet);
}

void try_send_initial_adventure_permit(Ports &ports, GatewaySession &s) {
    if (!s.is_initial_adventure_permit_issued && s.is_initial_zone_ready && s.is_initial_full_sync_sent)
        s.is_initial_adventure_permit_issued = send_binding_permit(ports, s);
}

// Remote requests mutate canonical progress; expired-permit recovery explicitly reads
// the separate Gateway-local services (GatewayAdventureOperations.cs:570-575).
static bool send_recovery_states(Ports &ports, const GatewaySession &s) try {
    using namespace netpacket::packets;
    auto &r = *ports.gameshared;
    // The four C# projection actions discard SendControl's return value. They
    // stop on a thrown projection error or disconnect; the final permit checks its send.
    auto send = [&](const auto &p) { ports.send_control(s.client_peer, p); };
    auto connected = [&] { return ports.peer_is_connected && ports.peer_is_connected(s.client_peer); };
    if (!connected()) return false;
    for (const auto &q : r.quests.quests) {
        std::string next;
        for (const auto &o : q.objectives) if (o.required_count > 0) { next = o.description; break; }
        send(QuestStatePacket{q.id, 0, q.title, q.summary, static_cast<int>(q.objectives.size()), q.reward_experience,
            !q.prerequisite_quest_id, q.can_abandon, q.prerequisite_quest_id ? q.unavailable_reason : "",
            q.requester_node_id.value_or(""), next});
        int index = 0;
        for (const auto &o : q.objectives) send(QuestObjectiveStatePacket{q.id, index++, o.description, 0, o.required_count});
    }
    if (!connected()) return false;
    if (!r.items.items.empty()) {
        std::array<gameshared::ItemCount, 24> slots{};
        for (const auto &item : r.items.starting_items) {
            auto def = r.items.find(item.item_id);
            if (!def) continue;
            auto left = item.count;
            for (bool existing : {true, false}) {
                for (auto &slot : slots) {
                    if (left <= 0) break;
                    if (existing ? slot.item_id != item.item_id : !slot.item_id.empty()) continue;
                    auto amount = std::min(left, def->max_stack - slot.count);
                    slot.item_id = item.item_id;
                    slot.count += amount;
                    left -= amount;
                }
            }
        }
        int index = 0;
        for (const auto &slot : slots) send(InventorySlotStatePacket{index++, slot.item_id, slot.count});
        for (int n = 0; n < 3; ++n) send(EquipmentSlotStatePacket{n, {}});
        send(CurrencyStatePacket{r.items.starting_gold});
        for (const auto &i : r.items.items) if (i.can_purchase)
            send(ShopCatalogEntryPacket{i.id, i.name, static_cast<int>(i.category), i.equip_slot ? static_cast<int>(*i.equip_slot) : -1,
                i.buy_price, i.sell_price, i.max_stack, i.flat_defense, i.can_purchase});
        for (const auto &i : r.items.items)
            send(ItemDisplayEntryPacket{i.id, i.name, static_cast<int>(i.category), i.equip_slot ? static_cast<int>(*i.equip_slot) : -1,
                i.max_stack, i.flat_defense});
        for (const auto &recipe : r.items.recipes) {
            send(RecipeStatePacket{recipe.id, recipe.name, recipe.result_item_id, recipe.result_count, static_cast<int>(recipe.ingredients.size())});
            index = 0;
            for (const auto &i : recipe.ingredients) send(RecipeIngredientStatePacket{recipe.id, index++, i.item_id, i.count});
        }
        for (const auto &i : r.items.items) if (i.can_purchase) send(CompendiumEntryStatePacket{i.id, false, i.name, false, 0});
    }
    if (!connected()) return false;
    const auto &status = r.statuses[s.user_id];
    auto v = resolve_vitals(ports, s.user_id);
    send(StatusStatePacket{status.level, status.experience, 100LL * status.level, status.unspent_skill_points,
        v.max_health, v.current_health, v.max_mana, v.current_mana, 10 + 2 * (status.level - 1), v.character_class});
    if (!connected()) return false;
    if (!r.skills.skills.empty()) {
        auto now = ports.clock.utc();
        for (const auto &d : r.skills.skills) {
            bool known = r.skill_service.learned(s.user_id, d.id);
            bool meets = status.level >= d.required_level;
            bool parent = d.parent_skill_id.empty() || r.skill_service.learned(s.user_id, d.parent_skill_id);
            send(SkillStatePacket{d.id, d.name, d.description, d.required_level, d.point_cost, d.parent_skill_id, d.tree_row,
                d.tree_column, static_cast<float>(d.cooldown_seconds), known && meets, known,
                !known && meets && parent && status.unspent_skill_points >= d.point_cost,
                static_cast<float>(r.skill_service.remaining(s.user_id, d, now))});
        }
        int index = 0;
        for (const auto &slot : r.skill_service.loadout(s.user_id)) send(SkillLoadoutStatePacket{index++, slot});
    }
    return connected();
} catch (const std::exception &e) {
    std::cerr << "[WARN] Adventure recovery sync failed: " << e.what() << '\n';
    return false;
}

static void refresh_adventure(Ports &ports, PeerKey peer, const netpacket::packets::AdventureOperationPermitRefreshRequestPacket &p) {
    auto s = ports.state.sessions.retain_by_client(peer);
    if (!s || s->is_transfer_pending || !s->is_initial_zone_ready) return;
    AdventureRequest r;
    r.session_id = p.session_id;
    r.zone_instance_id = p.zone_instance_id;
    r.transfer_generation = p.transfer_generation;
    r.adventure_operation_permit = p.adventure_operation_permit;
    r.operation_sequence = 1;
    r.interaction_execution_id = std::string(32, '0');
    GameSharedRuntime::Permit current;
    auto error = permit_error(ports, *s, r, &current);
    auto reject = [&](const char *reason) {
        ports.send_control(peer, netpacket::packets::SessionRejectedPacket{reason});
        if (ports.peer_is_connected && ports.peer_is_connected(peer) && ports.disconnect) ports.disconnect(peer);
    };
    if (!error.empty()) {
        if (error == "UnknownOrSuperseded" || error == "Expired") reject("Adventure permit refresh requires reconnect.");
        return;
    }
    if (current.packet.adventure_operation_permit != p.adventure_operation_permit) {
        if (!ports.send_control(peer, current.packet)) reject("Adventure permit refresh response could not be delivered.");
        return;
    }
    const auto now = ports.clock.utc();
    if (current.expires - now > std::chrono::minutes(2)) {
        if (!ports.send_control(peer, current.packet)) reject("Adventure permit refresh requires reconnect.");
        return;
    }
    bool expired = current.expires <= now;
    if (expired && (!ports.peer_is_connected || !ports.peer_is_connected(peer))) return;
    auto fail = [&] {
        if (expired) {
            revoke_adventure_permit_session(ports, s->session_id);
        }
        reject(expired ? "Adventure permit recovery requires reconnect." : "Adventure permit refresh requires reconnect.");
    };
    auto token = new_permit_token(ports);
    if (!token) { fail(); return; }
    auto replacement = current;
    replacement.expires = now + std::chrono::minutes(20);
    replacement.packet.adventure_operation_permit = *token;
    replacement.packet.expires_at_unix_milliseconds =
        std::chrono::floor<std::chrono::milliseconds>(replacement.expires).time_since_epoch().count();
    if (expired && (!permit_error(ports, *s, r, &current).empty() || !send_recovery_states(ports, *s) ||
        !permit_error(ports, *s, r, &current).empty())) { fail(); return; }
    if (!ports.send_control(peer, replacement.packet) || (expired && !permit_error(ports, *s, r, &current).empty())) {
        fail(); return;
    }
    store_permit(*ports.gameshared, std::move(replacement), ports.clock.utc());
    if (expired) s->is_initial_full_sync_sent = true;
}

void forget_remote_adventure_operations(Ports &ports, const GatewaySession &s) {
    if (!ports.gameshared) return;
    auto &runtime = *ports.gameshared;
    std::erase_if(runtime.operations, [&s](const auto &e) { return e.first.get() == &s; });
    std::erase_if(runtime.staged, [&s](const auto &e) { return e.first.get() == &s; });
}

void revoke_adventure_permit_session(Ports &ports, const std::string &session_id) {
    if (!ports.gameshared) return;
    auto &runtime = *ports.gameshared;
    runtime.permits.erase(session_id);
    runtime.aliases.erase(session_id);
}

void remove_skill_execution_session(Ports &ports, const std::string &session_id) {
    if (!ports.gameshared) return;
    auto &runtime = *ports.gameshared;
    runtime.executions.erase(session_id);
    runtime.draining_skills.erase(session_id);
}

void forget_gameshared_zone_entity_bindings(Ports &ports, PeerKey peer) {
    if (!ports.gameshared) return;
    std::erase_if(ports.gameshared->sessions_by_zone_entity, [peer](const auto &row) { return row.first.first == peer; });
}

void forget_gameshared_session(Ports &ports, const GatewaySession &s) {
    revoke_adventure_permit_session(ports, s.session_id);
    forget_remote_adventure_operations(ports, s);
    remove_skill_execution_session(ports, s.session_id);
}

bool begin_skill_drain(Ports &ports, const std::string &session, common::AuthTime now, bool &complete) {
    complete = false;
    if (session.empty()) return false;
    auto &runtime = *ports.gameshared;
    runtime.draining_skills.insert(session);
    auto pending = runtime.executions.find(session);
    if (pending != runtime.executions.end()) {
        if (now - pending->second.requested <= std::chrono::seconds(3)) return true;
        runtime.executions.erase(pending);
    }
    complete = true;
    return true;
}

void end_skill_drain(Ports &ports, const std::string &session) {
    ports.gameshared->draining_skills.erase(session);
}

std::vector<gameshared::ZoneTransferSkillCooldown> export_skill_cooldowns(Ports &ports, const std::string &user,
                                                                        common::AuthTime now) {
    const auto &r = *ports.gameshared;
    std::vector<gameshared::ZoneTransferSkillCooldown> cooldowns;
    for (const auto &s : r.skills.skills) {
        const auto remaining = r.skill_service.remaining(user, s, now);
        if (remaining > 0) {
            const auto ms = std::clamp(std::ceil(remaining * 1000.0), 1.0,
                                       static_cast<double>(gameshared::maximum_cooldown_milliseconds));
            cooldowns.push_back({s.id, static_cast<std::int64_t>(ms)});
        }
    }
    std::ranges::sort(cooldowns, [](const auto &a, const auto &b) {
        return gameshared::compare_ordinal(a.skill_id, b.skill_id) < 0;
    });
    return cooldowns;
}

static int combat_level(const GatewaySession &s) {
    if (!s.remote_progress_snapshot) return 0;
    const auto *status = s.remote_progress_snapshot->fields.if_contains("Status");
    if (!status || !status->is_object()) return 0;
    const auto *value = status->as_object().if_contains("Level");
    if (!value || !value->is_int64() || value->as_int64() < 1 ||
        value->as_int64() > (INT32_MAX - 100) / 20 + 1) return 0;
    return static_cast<int>(value->as_int64());
}

static void use_skill(Ports &ports, PeerKey peer, const netpacket::packets::SkillUseRequestPacket &p) {
    auto s = ports.state.sessions.find_by_client(peer);
    if (!s || !s->zone_peer || s->pending_transfer_zone_id >= 0) return;
    auto &runtime = *ports.gameshared;
    const int level = combat_level(*s);
    const auto *skill = runtime.skills.find(p.skill_id);
    if (!level || !skill || runtime.draining_skills.contains(s->session_id)) return;
    auto pending = runtime.executions.find(s->session_id);
    const auto now = ports.clock.utc();
    if (pending != runtime.executions.end()) {
        if (now - pending->second.requested <= std::chrono::seconds(3)) return;
        runtime.executions.erase(pending);
    }
    if (runtime.skill_service.can_use(s->user_id, skill->id, level, now) != SkillUse::changed) return;
    const auto id = static_cast<std::int64_t>(++runtime.next_execution);
    runtime.executions.emplace(s->session_id, GameSharedRuntime::Execution{skill->id, id, now});
    ports.send_control(*s->zone_peer, netpacket::packets::ExecuteSkillPacket{
        s->session_id, skill->id, id, static_cast<int>(skill->effect_kind), 10 + (level - 1) * 2, 100 + (level - 1) * 20,
        static_cast<float>(skill->power_multiplier), static_cast<float>(skill->duration_seconds),
        static_cast<float>(skill->range), static_cast<float>(skill->half_angle_deg),
        static_cast<float>(skill->value_percent), static_cast<float>(skill->distance)});
}

static void skill_result(Ports &ports, PeerKey peer, const netpacket::packets::ExecuteSkillResultPacket &p) {
    if (!ports.state.zones.find_by_peer(peer)) return;
    auto s = ports.state.sessions.find_by_id(p.session_id);
    if (!s || s->zone_peer != peer) return;
    const int level = combat_level(*s);
    auto &runtime = *ports.gameshared;
    auto pending = runtime.executions.find(s->session_id);
    if (!level || pending == runtime.executions.end() || pending->second.id != p.execution_id ||
        pending->second.skill != p.skill_id) return;
    auto requested = pending->second.requested;
    runtime.executions.erase(pending);
    auto now = ports.clock.utc();
    if (now - requested > std::chrono::seconds(3)) return;
    const auto &skill = *runtime.skills.find(p.skill_id);
    auto &service = runtime.skill_service;
    if (p.success) service.use(s->user_id, skill.id, level, now);
    bool learned = service.learned(s->user_id, skill.id);
    const auto &status = runtime.statuses[s->user_id];
    bool unlockable = !learned && status.level >= skill.required_level && status.unspent_skill_points >= skill.point_cost &&
                      (skill.parent_skill_id.empty() || service.learned(s->user_id, skill.parent_skill_id));
    ports.send_control(s->client_peer, netpacket::packets::SkillStatePacket{
        skill.id, skill.name, skill.description, skill.required_level, skill.point_cost, skill.parent_skill_id,
        skill.tree_row, skill.tree_column, static_cast<float>(skill.cooldown_seconds),
        learned && status.level >= skill.required_level, learned, unlockable,
        static_cast<float>(service.remaining(s->user_id, skill, now))});
}

static void expire_town_entries(Ports &ports) {
    const auto now = ports.clock.utc();
    std::erase_if(ports.gameshared->town_entries, [now](const auto &entry) { return entry.second.deadline <= now; });
}

static std::shared_ptr<const ZoneConnection> town_zone(Ports &ports, const std::shared_ptr<GatewaySession> &s) {
    if (!s || !s->zone_peer || s->is_transfer_pending || s->is_awaiting_zone_binding_acknowledgement ||
        s->current_zone_binding_nonce.empty() || ports.state.sessions.retain_by_client(s->client_peer) != s ||
        ports.state.sessions.retain_by_id(s->session_id) != s) return {};
    auto &zones = ports.state.zones;
    auto z = zones.retain_by_peer(*s->zone_peer);
    if (!z || !z->registration_is_current || !ports.state.generation || z->connection_attempt <= 0 ||
        z->registration_reference == decltype(z->registration_reference){} || z->zone_generation <= 0 ||
        !ports.peer_is_connected || !ports.peer_is_connected(z->peer) ||
        zones.find_by_manager(z->zone_manager_id) != z.get() || zones.find_by_id(z->zone_id) != z.get() ||
        z->zone_id != s->current_zone_id || z->zone_name != s->current_zone_name ||
        z->zone_manager_id != s->current_zone_manager_id || !gameshared::is_starter_town_zone(z->zone_name)) return {};
    return z;
}

template<class Request>
static void town_result(Ports &ports, const GatewaySession &s, const Request &request, bool accepted, std::string reason) {
    ports.send_control(s.client_peer, town::StarterTownServiceEnterResultPacket{
        s.session_id, request.request_id, request.point_id, request.zone_id, request.boot_lifecycle_id,
        request.binding_nonce, accepted, std::move(reason)});
}

static void town_enter(Ports &ports, PeerKey peer, const town::StarterTownServiceEnterRequestPacket &r) {
    expire_town_entries(ports);
    auto s = ports.state.sessions.retain_by_client(peer);
    auto zone = town_zone(ports, s);
    if (!zone) return;
    const char *enabled = std::getenv("STARTERTOWN_GAMEPLAY_ENABLED");
    auto point = gameshared::find_starter_town_service(r.point_id);
    auto &pending = ports.gameshared->town_entries;
    if (!gameshared::starter_town_enabled(enabled ? enabled : "") || !guid_format(r.request_id, true) || !point ||
        r.session_id != s->session_id || r.zone_id != zone->zone_id || r.boot_lifecycle_id != zone->boot_lifecycle_id ||
        r.binding_nonce != s->current_zone_binding_nonce || point->owner_zone_id != zone->zone_id ||
        point->owner_zone_name != zone->zone_name || pending.contains(r.request_id) || pending.size() >= 256) {
        town_result(ports, *s, r, false, "NotAvailable");
        return;
    }
    town::StarterTownServiceValidateRequestPacket validation{s->session_id, r.request_id, r.point_id,
        s->current_transfer_sequence, zone->zone_id, zone->zone_name, zone->zone_manager_id, zone->zone_generation,
        zone->boot_lifecycle_id, s->current_zone_binding_nonce};
    pending.emplace(r.request_id, PendingTownEntry{s, zone, validation, ports.clock.utc() + std::chrono::seconds(5)});
    if (!ports.send_control(zone->peer, validation)) {
        pending.erase(r.request_id);
        town_result(ports, *s, r, false, "ZoneUnavailable");
    }
}

static void town_validate(Ports &ports, PeerKey peer, const town::StarterTownServiceValidateResultPacket &r) {
    expire_town_entries(ports);
    auto &pending = ports.gameshared->town_entries;
    auto it = pending.find(r.request_id);
    if (it == pending.end()) return;
    const auto &[s, zone, v, deadline] = it->second;
    if (zone->peer != peer || town_zone(ports, s) != zone || s->current_transfer_sequence != v.transfer_generation ||
        s->current_zone_binding_nonce != v.binding_nonce || r.session_id != v.session_id || r.point_id != v.point_id ||
        r.transfer_generation != v.transfer_generation || r.zone_id != v.zone_id || r.zone_name != v.zone_name ||
        r.zone_manager_id != v.zone_manager_id || r.zone_generation != v.zone_generation ||
        r.boot_lifecycle_id != v.boot_lifecycle_id || r.binding_nonce != v.binding_nonce) return;
    const auto session = s;
    pending.erase(it);
    town_result(ports, *session, r, r.accepted, r.accepted ? "" : "NotAvailable");
}

template<class Catalog, class Log>
static Catalog loaded_catalog(gameshared::CatalogResult<Catalog> result, const char* feature, Log loaded) {
    if (result) {
        loaded(result.value);
        return std::move(result.value);
    }
    if (gameshared::catalog_startup_action(result.error, result.exception_type, false) ==
        gameshared::CatalogStartupAction::reject_startup)
        throw std::runtime_error(result.exception_type + ": " + result.message);
    std::cout << feature << " system disabled: " << result.message << '\n';
    return {};
}

template<class Packet, class Mapper>
static void register_command(Ports &ports, SocketSide side, const char *operation, Mapper map) {
    ports.subscribe<Packet>(side, 1, [&ports, operation, map](PacketSource source, const Packet &p) {
        gameshared::NormalProgressCommand c;
        c.operation = operation;
        map(c, p);
        try_queue_remote_command(ports, source.peer, p.protocol_version, p.command_epoch, p.sequence,
                                 p.expected_progress_revision, std::move(c));
    });
}

void register_gameshared(Ports &ports) {
    using namespace netpacket::packets;
    ports.peer_events.push_back([&ports](PeerKey peer, const lnl::Event &e) {
        if (peer.side == SocketSide::zone && e.type == lnl::EventType::disconnected)
            forget_gameshared_zone_entity_bindings(ports, peer);
    });
    ports.binding_permit = [&ports](GatewaySession &s) {
        if (s.is_initial_zone_ready && !s.is_initial_adventure_permit_issued)
            try_send_initial_adventure_permit(ports, s);
        else
            send_binding_permit(ports, s);
    };
    ports.on(Stage::starter_town, [&ports] { expire_town_entries(ports); });
    for (auto side : {SocketSide::client, SocketSide::zone}) {
        ports.subscribe<AdventureOperationPermitRefreshRequestPacket>(side, 1,
            [&ports](PacketSource src, const auto &p) { refresh_adventure(ports, src.peer, p); });
        ports.subscribe<AdventureInteractionRequestPacket>(side, 1,
            [&ports](PacketSource src, const auto &p) { on_adventure_request(ports, src.peer, p); });
        ports.subscribe<AdventureZoneInteractionResultPacket>(side, 1,
            [&ports](PacketSource src, const auto &p) { on_adventure_verified(ports, src.peer, p); });
        ports.subscribe<EquipmentEquipRequestPacket>(side, 1,
            [&ports](PacketSource src, const auto &p) { equipment(ports, src.peer, p); });
        ports.subscribe<EquipmentUnequipRequestPacket>(side, 1,
            [&ports](PacketSource src, const auto &p) { equipment(ports, src.peer, p); });
        ports.subscribe<DevelopmentProgressProbeRequestPacket>(side, 1, [&ports](PacketSource src, const auto &) {
            if (!ports.config.enable_test_commands) return;
            auto s = ports.state.sessions.find_by_client(src.peer);
            if (s) {
                auto probe = development_progress_probe(s->remote_progress_snapshot.get(), ports.gameshared->quests);
                if (probe) ports.send_control(s->client_peer, *probe);
            }
        });
        ports.subscribe<DevelopmentScenarioCommandRequestPacket>(side, 1, [&ports](PacketSource src, const auto &p) {
            const auto *s = ports.state.sessions.find_by_client(src.peer);
            if (s && development_scenario_command_allowed(ports.config.enable_test_commands, true,
                    s->zone_peer.has_value() && !s->is_transfer_pending, p.command, p.entity_id))
                ports.send_control(*s->zone_peer, DevelopmentScenarioCommandPacket{p.entity_id, p.command, s->session_id});
        });
        ports.subscribe<SkillUseRequestPacket>(side, 1,
            [&ports](PacketSource src, const auto &p) { use_skill(ports, src.peer, p); });
        ports.subscribe<ExecuteSkillResultPacket>(side, 1,
            [&ports](PacketSource src, const auto &p) { skill_result(ports, src.peer, p); });
        // GatewayServer.cs:2407. Remote progress receives durable zone events separately.
        ports.subscribe<QuestKillEventPacket>(side, 1, [](PacketSource, const QuestKillEventPacket &) {});
        ports.subscribe<PlayerEntityBindingPacket>(side, 1, [&ports](PacketSource src, const auto &p) {
            auto s = ports.state.sessions.find_by_id(p.session_id);
            if (!s || p.entity_id < 0 || !ports.state.zones.find_by_peer(src.peer) || s->user_id != p.user_id ||
                (s->zone_peer != src.peer && s->pending_transfer_zone_peer != src.peer && s->prewarm_zone_peer != src.peer))
                return;
            ports.gameshared->sessions_by_zone_entity[{src.peer, p.entity_id}] = s->session_id;
        });
        ports.subscribe<PlayerVitalsReportPacket>(side, 1, [&ports](PacketSource src, const auto &p) {
            auto s = ports.state.sessions.find_by_id(p.session_id);
            if (!s || s->zone_peer != src.peer) return;
            const auto level = combat_level(*s);
            if (!level) return;
            auto maximum = 100 + (level - 1) * 20;
            s->remote_maximum_health = maximum;
            s->remote_current_health = std::clamp(p.current_health, 0, maximum);
        });
        register_command<CharacterClassChangeRequestPacket>(ports, side, "SetCharacterClass",
            [](auto &c, const auto &p) { c.character_class = p.class_id; });
        register_command<QuestAcceptRequestPacket>(ports, side, "AcceptQuest",
            [](auto &c, const auto &p) { c.quest_id = p.quest_id; });
        register_command<QuestAbandonRequestPacket>(ports, side, "AbandonQuest",
            [](auto &c, const auto &p) { c.quest_id = p.quest_id; });
        register_command<QuestClaimRequestPacket>(ports, side, "ClaimQuestReward",
            [](auto &c, const auto &p) { c.quest_id = p.quest_id; });
        register_command<InventoryUseRequestPacket>(ports, side, "UseItem",
            [](auto &c, const auto &p) { c.slot_index = p.slot_index; });
        register_command<InventoryDiscardRequestPacket>(ports, side, "DiscardItem",
            [](auto &c, const auto &p) { c.slot_index = p.slot_index; c.count = p.count; });
        register_command<CraftRequestPacket>(ports, side, "Craft",
            [](auto &c, const auto &p) { c.recipe_id = p.recipe_id; });
        register_command<GatherRequestPacket>(ports, side, "Gather",
            [](auto &c, const auto &p) { c.gather_node_id = p.gather_node_id; });
        register_command<ShopBuyRequestPacket>(ports, side, "Buy",
            [](auto &c, const auto &p) { c.item_id = p.item_id; c.count = p.count; });
        register_command<ShopSellRequestPacket>(ports, side, "Sell",
            [](auto &c, const auto &p) { c.slot_index = p.slot_index; c.count = p.count; });
        register_command<SkillLoadoutAssignRequestPacket>(ports, side, "AssignSkillLoadout",
            [](auto &c, const auto &p) { c.loadout_slot = p.slot; c.skill_id = p.skill_id; });
        register_command<SkillUnlockRequestPacket>(ports, side, "UnlockSkill",
            [](auto &c, const auto &p) { c.skill_id = p.skill_id; });
        ports.subscribe<town::StarterTownServiceEnterRequestPacket>(side, 1,
            [&ports](PacketSource src, const auto &r) { town_enter(ports, src.peer, r); });
        ports.subscribe<town::StarterTownServiceValidateResultPacket>(side, 1,
            [&ports](PacketSource src, const auto &r) { town_validate(ports, src.peer, r); });
        ports.subscribe<netpacket::packets::PlayerEntityBinding2Packet>(side, 1,
            [&ports](PacketSource src, const auto &packet) { on_player_entity_binding2(ports, src.peer, packet); });
    }
    ports.on(Start::catalogs, [&ports] {
        auto runtime = std::make_shared<GameSharedRuntime>();
        const auto &c = ports.config;
        runtime->quests = loaded_catalog(gameshared::load_quests(c.quest_catalog), "Quest", [&](const auto &catalog) {
            std::cout << "Quest catalog loaded: path=" << c.quest_catalog << ", quests=" << catalog.quests.size()
                      << ", maxActive=" << catalog.max_active_quests << '\n';
        });
        runtime->items = loaded_catalog(gameshared::load_items(c.item_catalog), "Inventory", [&](const auto &catalog) {
            std::cout << "Item catalog loaded: path=" << c.item_catalog << ", items=" << catalog.items.size()
                      << ", startingGold=" << catalog.starting_gold << '\n';
        });
        runtime->skills = loaded_catalog(gameshared::load_skills(c.skill_catalog), "Skill", [&](const auto &catalog) {
            std::cout << "Skill catalog loaded: path=" << c.skill_catalog << ", skills=" << catalog.skills.size() << '\n';
        });
        ports.gameshared = std::move(runtime);
    });
    ports.on(Stop::transient_state, [&ports] { ports.gameshared.reset(); });
}
PresenceVitals resolve_vitals(Ports &ports, std::string_view user) {
    auto &runtime = *ports.gameshared;
    const std::string key(user);
    const auto &status = runtime.statuses[key];
    auto &vitals = runtime.vitals[key];
    const auto maximum = static_cast<std::int32_t>(100U + (static_cast<unsigned>(status.level) - 1U) * 20U);
    if (vitals.max_health <= 0) {
        vitals.current_health = maximum;
    } else if (vitals.current_health > 0) {
        const auto lost = std::max(0, vitals.max_health - vitals.current_health);
        if (maximum < 1) throw std::out_of_range("Invalid maximum health");
        vitals.current_health = std::clamp(maximum - lost, 1, maximum);
    }
    vitals.max_health = maximum;
    vitals.max_mana = static_cast<std::int32_t>(50U + (static_cast<unsigned>(status.level) - 1U) * 10U);
    vitals.current_mana = vitals.max_mana;
    vitals.character_class = status.character_class;
    return vitals;
}
std::optional<std::pair<std::int32_t, std::string>> current_progress_catalog(Ports &ports) {
    if (!ports.gameshared) return std::nullopt;
    const auto &runtime = *ports.gameshared;
    auto hash = gameshared::progress_catalog_bundle_fingerprint(runtime.items, runtime.quests, runtime.skills);
    if (!hash) throw std::runtime_error("Failed to compute progress catalog fingerprint");
    return std::pair{runtime.items.catalog_version, std::move(*hash)};
}
} // namespace seamless::gateway

namespace seamless::gateway {
ProgressCatalogView progress_catalogs(Ports &ports) {
    const auto &runtime = *ports.gameshared;
    return {runtime.items,runtime.quests,runtime.skills};
}
}
