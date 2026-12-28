#include <algorithm>
#include <boost/locale/encoding_utf.hpp>
#include <map>
#include <seamless/gameshared/catalogs.hpp>
#include <seamless/gateway/progress_probe.hpp>
namespace seamless::gateway {
std::optional<netpacket::packets::DevelopmentProgressProbePacket>
development_progress_probe(const PlayerSnapshot *snapshot, const gameshared::QuestCatalog &catalog) {
    if (!snapshot)
        return {};
    try {
        const auto &p = snapshot->fields;
        auto rows = [](const boost::json::object &o, const char *key) -> const boost::json::array & {
            static const boost::json::array empty;
            auto *v = o.if_contains(key);
            return v ? v->as_array() : empty;
        };
        auto number = [](const boost::json::object &o, const char *key) {
            auto *v = o.if_contains(key);
            return v ? v->as_int64() : 0;
        };
        auto text = [](const boost::json::object &o, const char *key) {
            auto *v = o.if_contains(key);
            return v ? std::string(v->as_string()) : std::string{};
        };
        std::array<const boost::json::object *, 24> slots{};
        for (const auto &v : rows(p, "Inventory")) {
            const auto &row = v.as_object();
            auto slot = number(row, "Slot");
            if (slot < 0 || slot >= 24 || slots[static_cast<unsigned>(slot)])
                return {};
            slots[static_cast<unsigned>(slot)] = &row;
        }
        std::map<std::string, const boost::json::object *> accepted;
        for (const auto &v : rows(p, "Quests")) {
            const auto &row = v.as_object();
            auto id = text(row, "QuestId");
            auto *def = catalog.find(id);
            if (!def || rows(row, "ObjectiveCounts").size() > def->objectives.size() ||
                !accepted.emplace(id, &row).second)
                return {};
        }
        netpacket::packets::DevelopmentProgressProbePacket probe;
        for (unsigned i = 0; i < slots.size(); ++i) {
            auto *row = slots[i];
            std::string id = row ? text(*row, "ItemId") : "";
            auto quantity = row ? number(*row, "Quantity") : 0;
            if (i)
                probe.inventory_digest += '|';
            probe.inventory_digest += std::to_string(i) + ":" + id + ":" + std::to_string(quantity);
            probe.has_non_empty_inventory |= !id.empty() && quantity > 0;
        }
        // StringComparer.Ordinal compares UTF-16 code units.
        std::map<std::u16string, const gameshared::QuestDefinition *> ordered;
        for (const auto &def : catalog.quests)
            ordered.emplace(boost::locale::conv::utf_to_utf<char16_t>(def.id), &def);
        for (const auto &[key, def] : ordered) {
            auto found = accepted.find(def->id);
            auto *row = found == accepted.end() ? nullptr : found->second;
            auto status = row ? number(*row, "Status") : 0;
            if (!probe.quest_digest.empty())
                probe.quest_digest += '|';
            probe.quest_digest += def->id + ":" + std::to_string(status) + ":";
            auto size = row ? rows(*row, "ObjectiveCounts").size() : def->objectives.size();
            for (std::size_t i = 0; i < size; ++i) {
                auto progress = row ? rows(*row, "ObjectiveCounts")[i].as_int64() : 0;
                if (i)
                    probe.quest_digest += ',';
                probe.quest_digest +=
                    std::to_string(progress) + ":" + std::to_string(def->objectives[i].required_count);
                probe.has_quest_progress |= progress > 0;
            }
            probe.has_quest_progress |= status != 0;
        }
        return probe;
    } catch (const std::exception &) {
        return {};
    }
}
} // namespace seamless::gateway
