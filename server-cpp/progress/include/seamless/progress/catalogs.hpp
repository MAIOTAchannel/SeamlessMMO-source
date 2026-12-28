#pragma once
#include <seamless/progress/database.hpp>
#include <boost/json.hpp>
#include <seamless/gameshared/catalogs.hpp>
namespace seamless::progress {
void normalize_catalog_keys(boost::json::value&);
// Apply the typed QuestCatalog definitions to the same document after key normalization.
void normalize_quest_objectives(boost::json::object& catalog, std::string_view source);
struct Catalogs {
    boost::json::object items, quests, skills, rewards;
    gameshared::ItemCatalog item_catalog{};
    std::string fingerprint() const;
    bool validate_rows(PGconn*) const;
    void validate() const;
};
}

