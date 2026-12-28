#include <packets.hpp>
#include <seamless/gameshared/catalogs.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress_projection.hpp>
#include <set>

namespace seamless::gateway {
namespace {
using namespace netpacket::packets;
using Object = boost::json::object;
const boost::json::array &rows(const Object &obj, const char *key) {
    static const boost::json::array empty;
    auto *v = obj.if_contains(key);
    return v ? v->as_array() : empty;
}
std::int64_t number(const Object &obj, const char *key) {
    auto *v = obj.if_contains(key);
    return v ? v->as_int64() : 0;
}
std::string field(const Object &obj, const char *key) {
    auto *v = obj.if_contains(key);
    return v ? std::string(v->as_string()) : std::string{};
}
int count(std::int64_t n) {
    if (n < INT32_MIN || n > INT32_MAX)
        throw std::overflow_error("progress projection");
    return static_cast<int>(n);
}
const Object *single_slot(const Object &p, const char *array, const char *key, int slot) {
    const Object *found = nullptr;
    for (const auto &v : rows(p, array)) {
        const auto &row = v.as_object();
        if (number(row, key) != slot)
            continue;
        if (found)
            throw std::invalid_argument("duplicate progress slot");
        found = &row;
    }
    return found;
}
} // namespace
static bool build_projection(Ports &ports, GatewaySession &s, const PlayerSnapshot &snapshot,
                             std::span<const std::string> domains, ProgressBatchKind kind,
                             std::string operation, std::int64_t epoch, std::int64_t sequence,
                             std::function<bool(Ports &, GatewaySession &)> *prepared, PreparedAdmissionProjection *admission,
                             std::optional<ProgressTerminalPacket> terminal = {}) {
    try {
        const auto &p = snapshot.fields;
        auto catalog = progress_catalogs(ports);
        auto has = [&](std::string_view domain) {
            return kind != ProgressBatchKind::command || std::ranges::find(domains, domain) != domains.end();
        };
        ProgressStateBatchBeginPacket begin;
        begin.protocol_version = 2;
        if (s.remote_batch_sequence == INT64_MAX)
            return false;
        begin.batch_sequence = s.remote_batch_sequence + 1;
        begin.kind = static_cast<int>(kind);
        begin.operation = std::move(operation);
        begin.command_epoch = epoch;
        begin.requested_sequence = sequence;
        begin.progress_revision = number(p, "ProgressRevision");
        constexpr std::string_view masks[]{"Inventory", "Equipment", "Wallet",    "Status",
                                           "Quest",     "Skill",     "Compendium"};
        for (int i = 0; i < 7; ++i)
            if (has(masks[i]))
                begin.changed_domain_mask |= 1 << i;
        if (kind == ProgressBatchKind::admission)
            begin.changed_domain_mask |= 128;
        int hp = s.remote_current_health, maximum = s.remote_maximum_health;
        std::vector<std::function<bool(Ports &,PeerKey)>> packets;
        auto queue = [&](auto packet) {
            packets.emplace_back([packet=std::move(packet)](Ports &target, PeerKey peer) {
                return target.send_control(peer,packet);
            });
        };
        if (has("Inventory")) {
            begin.inventory_slot_count = 24;
            for (int slot = 0; slot < 24; ++slot) {
                auto *v = single_slot(p, "Inventory", "Slot", slot);
                queue(InventorySlotStatePacket{slot, v ? field(*v, "ItemId") : "",
                                               v ? number(*v, "Quantity") : 0});
            }
        }
        if (has("Equipment")) {
            begin.equipment_slot_count = 3;
            for (int slot = 0; slot < 3; ++slot) {
                auto *v = single_slot(p, "Equipment", "EquipmentSlot", slot);
                queue(EquipmentSlotStatePacket{slot, v ? field(*v, "ItemId") : ""});
            }
        }
        if (has("Wallet")) {
            begin.currency_count = 1;
            queue(CurrencyStatePacket{number(p, "Gold")});
        }
        if (has("Status")) {
            const auto &status = p.at("Status").as_object();
            int level = count(number(status, "Level"));
            if (level < 1)
                return false;
            maximum = count(100 + 20LL * (level - 1));
            hp = hp < 0 ? maximum
                        : count(std::clamp<std::int64_t>(
                              maximum - std::max<std::int64_t>(0, std::int64_t{s.remote_maximum_health} - hp),
                              0, maximum));
            int mana = count(50 + 10LL * (level - 1));
            queue(StatusStatePacket{level, number(status, "Experience"), 100LL * level,
                                    count(number(status, "UnspentSkillPoints")), maximum, hp, mana, mana,
                                    count(10 + 2LL * (level - 1)), count(number(status, "CharacterClass"))});
            begin.status_count = 1;
        }
        if (has("Quest")) {
            std::map<std::string, const Object *> accepted;
            for (const auto &v : rows(p, "Quests")) {
                const auto &q = v.as_object();
                auto id = field(q, "QuestId");
                auto *def = catalog.quests.find(id);
                if (!def || rows(q, "ObjectiveCounts").size() > def->objectives.size() ||
                    !accepted.emplace(id, &q).second)
                    return false;
            }
            for (const auto &def : catalog.quests.quests) {
                auto it = accepted.find(def.id);
                std::vector<std::int64_t> counts;
                int status = 0;
                if (it != accepted.end()) {
                    status = count(number(*it->second, "Status"));
                    for (auto &n : rows(*it->second, "ObjectiveCounts"))
                        counts.push_back(n.as_int64());
                } else
                    counts.resize(def.objectives.size());
                bool allowed =
                    status == 0 && (!def.prerequisite_quest_id ||
                                    (accepted.contains(*def.prerequisite_quest_id) &&
                                     number(*accepted.at(*def.prerequisite_quest_id), "Status") == 3));
                std::string next;
                for (std::size_t i = 0; i < counts.size(); ++i)
                    if (counts[i] < def.objectives[i].required_count) {
                        next = def.objectives[i].description;
                        break;
                    }
                queue(QuestStatePacket{def.id, status, def.title, def.summary,
                                       count(static_cast<std::int64_t>(counts.size())), def.reward_experience,
                                       allowed, def.can_abandon,
                                       (!allowed && status == 0) ? def.unavailable_reason : "",
                                       def.requester_node_id.value_or(""), next});
                ++begin.quest_count;
                for (std::size_t i = 0; i < counts.size(); ++i) {
                    queue(QuestObjectiveStatePacket{def.id, static_cast<int>(i), def.objectives[i].description,
                                                    counts[i], def.objectives[i].required_count});
                    ++begin.quest_objective_count;
                }
            }
        }
        if (has("Skill")) {
            auto level = number(p.at("Status").as_object(), "Level");
            std::set<std::string> learned;
            for (const auto &v : rows(p, "LearnedSkillIds"))
                learned.emplace(v.as_string());
            for (const auto &skill : catalog.skills.skills) {
                bool unlocked = level >= skill.required_level, known = learned.contains(skill.id);
                queue(SkillStatePacket{skill.id, skill.name, skill.description, skill.required_level,
                                       skill.point_cost, skill.parent_skill_id, skill.tree_row,
                                       skill.tree_column, static_cast<float>(skill.cooldown_seconds), unlocked,
                                       known, unlocked && !known});
                ++begin.skill_count;
            }
            for (const auto &v : rows(p, "SkillLoadout"))
                queue(SkillLoadoutStatePacket{begin.skill_loadout_count++, std::string(v.as_string())});
        }
        if (has("Compendium")) {
            std::set<std::string> found;
            for (const auto &v : rows(p, "DiscoveredItems"))
                found.insert(field(v.as_object(), "ItemId"));
            for (const auto &item : catalog.items.items) {
                queue(CompendiumEntryStatePacket{item.id, false, item.name, found.contains(item.id), 0});
                ++begin.compendium_count;
            }
            for (const auto &v : rows(p, "EnemyKills")) {
                queue(CompendiumEntryStatePacket{field(v.as_object(), "EnemyId"), true, "", true,
                                                 number(v.as_object(), "Count")});
                ++begin.compendium_count;
            }
        }
        if (kind == ProgressBatchKind::admission) {
            for (const auto &item : catalog.items.items) {
                queue(ShopCatalogEntryPacket{item.id, item.name, static_cast<int>(item.category),
                                             item.equip_slot ? static_cast<int>(*item.equip_slot) : -1,
                                             item.buy_price, item.sell_price, item.max_stack, item.flat_defense,
                                             item.can_purchase});
                ++begin.shop_catalog_count;
            }
            for (const auto &recipe : catalog.items.recipes) {
                queue(RecipeStatePacket{recipe.id, recipe.name, recipe.result_item_id, recipe.result_count,
                                        count(static_cast<std::int64_t>(recipe.ingredients.size()))});
                ++begin.recipe_count;
                int i = 0;
                for (const auto &item : recipe.ingredients) {
                    queue(RecipeIngredientStatePacket{recipe.id, i++, item.item_id, item.count});
                    ++begin.recipe_ingredient_count;
                }
            }
        }
        ProgressStateBatchEndPacket end{begin.protocol_version,
                                        begin.batch_sequence,
                                        begin.kind,
                                        begin.operation,
                                        begin.command_epoch,
                                        begin.requested_sequence,
                                        begin.progress_revision,
                                        begin.changed_domain_mask,
                                        begin.inventory_slot_count,
                                        begin.equipment_slot_count,
                                        begin.currency_count,
                                        begin.status_count,
                                        begin.quest_count,
                                        begin.quest_objective_count,
                                        begin.skill_count,
                                        begin.skill_loadout_count,
                                        begin.compendium_count,
                                        begin.shop_catalog_count,
                                        begin.recipe_count,
                                        begin.recipe_ingredient_count};
        const auto batch=begin.batch_sequence;
        auto send_packets = [begin=std::move(begin), end=std::move(end), packets=std::move(packets),
                             peer=s.client_peer, terminal=std::move(terminal)](Ports &target, GatewaySession &session) {
            if(session.client_peer!=peer || !target.send_control(peer,begin)) return false;
            for(const auto &packet:packets) {
                if(!packet(target,peer)) return false;
            }
            if (!target.send_control(peer,end)) return false;
            return !terminal || target.send_control(session.client_peer,*terminal);
        };
        if(admission) {
            *admission={batch,hp,maximum,std::move(send_packets)};
            return true;
        }
        auto publish=[send_packets=std::move(send_packets),baseline=s.remote_batch_sequence,
                      staged=prepared!=nullptr,started=std::make_shared<bool>(false),batch,maximum,hp,kind]
            (Ports &target,GatewaySession &session) {
            // PreparedRemoteProjection.Publish consumes its sequence even if a later send fails.
            if(std::exchange(*started,true) || session.remote_batch_sequence!=baseline) return false;
            if(staged) session.remote_batch_sequence=batch;
            if(!send_packets(target,session)) return false;
            if(staged && session.remote_batch_sequence!=batch) return false;
            session.remote_batch_sequence=batch;
            if (session.remote_batch_sequence == INT64_MAX)
                session.remote_batch_sequence_exhaustion =
                    kind == ProgressBatchKind::command
                        ? RemoteBatchSequenceExhaustionState::awaiting_command_terminal
                    : kind == ProgressBatchKind::invalidation
                        ? RemoteBatchSequenceExhaustionState::awaiting_invalidation_ack
                        : RemoteBatchSequenceExhaustionState::none;
            session.remote_current_health = hp;
            session.remote_maximum_health = maximum;
            return true;
        };
        if (!prepared)
            return publish(ports, s);
        *prepared = std::move(publish);
        return true;
    } catch (const std::exception &) {
        return false;
    }
}
bool project_remote_snapshot(Ports &ports, GatewaySession &s, const PlayerSnapshot &snapshot,
                             std::span<const std::string> domains, ProgressBatchKind kind,
                             std::string operation, std::int64_t epoch, std::int64_t sequence,
                             std::function<bool(Ports &, GatewaySession &)> *prepared) {
    return build_projection(ports,s,snapshot,domains,kind,std::move(operation),epoch,sequence,prepared,nullptr);
}
std::function<bool(Ports &, GatewaySession &)> prepare_gather_projection(
    Ports &ports, GatewaySession &session, const PlayerSnapshot &snapshot, const ProgressTerminalPacket &terminal) {
    const auto &source = session.remote_progress_snapshot;
    if (!source) return {};
    const auto revision = number(snapshot.fields, "ProgressRevision");
    const auto source_revision = number(source->fields, "ProgressRevision");
    if (revision > source_revision) {
        std::function<bool(Ports &, GatewaySession &)> publish;
        if (!build_projection(ports, session, snapshot, {}, ProgressBatchKind::invalidation,
                              {}, 0, 0, &publish, nullptr, terminal)) return {};
        return publish;
    }
    if (revision != source_revision) return {};
    // Deserialized C# DTOs compare with defaults filled and unknown properties discarded.
    if (snapshot.fields != source->fields &&
        decode_player_snapshot(snapshot.fields).fields != decode_player_snapshot(source->fields).fields) return {};
    return [baseline=session.remote_batch_sequence, started=std::make_shared<bool>(false), terminal]
        (Ports &target, GatewaySession &current) {
        if (std::exchange(*started, true) || current.remote_batch_sequence != baseline) return false;
        return target.send_control(current.client_peer, terminal) && current.remote_batch_sequence == baseline;
    };
}
bool prepare_admission_projection(Ports &ports,GatewaySession &s,const PlayerSnapshot &snapshot,
                                  PreparedAdmissionProjection &result) {
    result={};
    return build_projection(ports,s,snapshot,{},ProgressBatchKind::admission,{},0,0,nullptr,&result);
}
} // namespace seamless::gateway
