#pragma once
#include <boost/json.hpp>
#include <cstdint>
#include <stdexcept>
#include <utility>
namespace seamless::progress::normal_payload {
using namespace boost::json;
inline std::int32_t int32_field(const value& input) {
    const auto number=input.as_int64();
    if(!std::in_range<std::int32_t>(number)) throw std::out_of_range("Int32");
    return static_cast<std::int32_t>(number);
}
// Restore the declared ProgressionContracts.cs property order after PostgreSQL JSONB storage.
inline object project_ProgressInventoryStack(const object& source) {
    object out;
    out["StackId"]="";
    if(auto field=source.if_contains("StackId")) {const auto& v=*field;out["StackId"]=v.is_null()?value(nullptr):value(v.as_string());}
    out["Slot"]=0;
    if(auto field=source.if_contains("Slot")) {const auto& v=*field;out["Slot"]=value(int32_field(v));}
    out["ItemId"]="";
    if(auto field=source.if_contains("ItemId")) {const auto& v=*field;out["ItemId"]=v.is_null()?value(nullptr):value(v.as_string());}
    out["DefinitionVersion"]=0;
    if(auto field=source.if_contains("DefinitionVersion")) {const auto& v=*field;out["DefinitionVersion"]=value(int32_field(v));}
    out["Quantity"]=0;
    if(auto field=source.if_contains("Quantity")) {const auto& v=*field;out["Quantity"]=value(v.as_int64());}
    return out;
}
inline object project_ProgressEquipmentStack(const object& source) {
    object out;
    out["EquipmentSlot"]=0;
    if(auto field=source.if_contains("EquipmentSlot")) {const auto& v=*field;out["EquipmentSlot"]=value(int32_field(v));}
    out["StackId"]="";
    if(auto field=source.if_contains("StackId")) {const auto& v=*field;out["StackId"]=v.is_null()?value(nullptr):value(v.as_string());}
    out["ItemId"]="";
    if(auto field=source.if_contains("ItemId")) {const auto& v=*field;out["ItemId"]=v.is_null()?value(nullptr):value(v.as_string());}
    out["DefinitionVersion"]=0;
    if(auto field=source.if_contains("DefinitionVersion")) {const auto& v=*field;out["DefinitionVersion"]=value(int32_field(v));}
    return out;
}
inline object project_ProgressDiscoveredItem(const object& source) {
    object out;
    out["ItemId"]="";
    if(auto field=source.if_contains("ItemId")) {const auto& v=*field;out["ItemId"]=v.is_null()?value(nullptr):value(v.as_string());}
    out["DefinitionVersion"]=0;
    if(auto field=source.if_contains("DefinitionVersion")) {const auto& v=*field;out["DefinitionVersion"]=value(int32_field(v));}
    return out;
}
inline object project_ProgressStatusSnapshot(const object& source) {
    object out;
    out["Level"]=0;
    if(auto field=source.if_contains("Level")) {const auto& v=*field;out["Level"]=value(int32_field(v));}
    out["Experience"]=0;
    if(auto field=source.if_contains("Experience")) {const auto& v=*field;out["Experience"]=value(v.as_int64());}
    out["UnspentSkillPoints"]=0;
    if(auto field=source.if_contains("UnspentSkillPoints")) {const auto& v=*field;out["UnspentSkillPoints"]=value(int32_field(v));}
    out["CharacterClass"]=0;
    if(auto field=source.if_contains("CharacterClass")) {const auto& v=*field;out["CharacterClass"]=value(int32_field(v));}
    return out;
}
inline object project_ProgressQuestSnapshot(const object& source) {
    object out;
    out["QuestId"]="";
    if(auto field=source.if_contains("QuestId")) {const auto& v=*field;out["QuestId"]=v.is_null()?value(nullptr):value(v.as_string());}
    out["Status"]=0;
    if(auto field=source.if_contains("Status")) {const auto& v=*field;out["Status"]=value(int32_field(v));}
    out["ObjectiveCounts"]=array{};
    if(auto field=source.if_contains("ObjectiveCounts")) {
        if(field->is_null()) out["ObjectiveCounts"]=nullptr;
        else for(const auto& v:field->as_array()) out["ObjectiveCounts"].as_array().emplace_back(value(v.as_int64()));
    }
    return out;
}
inline object project_ProgressEnemyKillCount(const object& source) {
    object out;
    out["EnemyId"]="";
    if(auto field=source.if_contains("EnemyId")) {const auto& v=*field;out["EnemyId"]=v.is_null()?value(nullptr):value(v.as_string());}
    out["Count"]=0;
    if(auto field=source.if_contains("Count")) {const auto& v=*field;out["Count"]=value(v.as_int64());}
    return out;
}
inline object project_PlayerSnapshot(const object& source) {
    object out;
    out["CatalogVersion"]=0;
    if(auto field=source.if_contains("CatalogVersion")) {const auto& v=*field;out["CatalogVersion"]=value(int32_field(v));}
    out["UserId"]="";
    if(auto field=source.if_contains("UserId")) {const auto& v=*field;out["UserId"]=v.is_null()?value(nullptr):value(v.as_string());}
    out["ProgressRevision"]=0;
    if(auto field=source.if_contains("ProgressRevision")) {const auto& v=*field;out["ProgressRevision"]=value(v.as_int64());}
    out["Gold"]=0;
    if(auto field=source.if_contains("Gold")) {const auto& v=*field;out["Gold"]=value(v.as_int64());}
    out["Inventory"]=array{};
    if(auto field=source.if_contains("Inventory")) {
        if(field->is_null()) out["Inventory"]=nullptr;
        else for(const auto& v:field->as_array()) out["Inventory"].as_array().emplace_back(v.is_null()?value(nullptr):value(project_ProgressInventoryStack(v.as_object())));
    }
    out["Equipment"]=array{};
    if(auto field=source.if_contains("Equipment")) {
        if(field->is_null()) out["Equipment"]=nullptr;
        else for(const auto& v:field->as_array()) out["Equipment"].as_array().emplace_back(v.is_null()?value(nullptr):value(project_ProgressEquipmentStack(v.as_object())));
    }
    out["DiscoveredItems"]=array{};
    if(auto field=source.if_contains("DiscoveredItems")) {
        if(field->is_null()) out["DiscoveredItems"]=nullptr;
        else for(const auto& v:field->as_array()) out["DiscoveredItems"].as_array().emplace_back(v.is_null()?value(nullptr):value(project_ProgressDiscoveredItem(v.as_object())));
    }
    out["Status"]=nullptr;
    if(auto field=source.if_contains("Status")) {const auto& v=*field;out["Status"]=v.is_null()?value(nullptr):value(project_ProgressStatusSnapshot(v.as_object()));}
    out["ClaimedExperience"]=0;
    if(auto field=source.if_contains("ClaimedExperience")) {const auto& v=*field;out["ClaimedExperience"]=value(v.as_int64());}
    out["Quests"]=array{};
    if(auto field=source.if_contains("Quests")) {
        if(field->is_null()) out["Quests"]=nullptr;
        else for(const auto& v:field->as_array()) out["Quests"].as_array().emplace_back(v.is_null()?value(nullptr):value(project_ProgressQuestSnapshot(v.as_object())));
    }
    out["LearnedSkillIds"]=array{};
    if(auto field=source.if_contains("LearnedSkillIds")) {
        if(field->is_null()) out["LearnedSkillIds"]=nullptr;
        else for(const auto& v:field->as_array()) out["LearnedSkillIds"].as_array().emplace_back(v.is_null()?value(nullptr):value(v.as_string()));
    }
    out["SkillLoadout"]=array{};
    if(auto field=source.if_contains("SkillLoadout")) {
        if(field->is_null()) out["SkillLoadout"]=nullptr;
        else for(const auto& v:field->as_array()) out["SkillLoadout"].as_array().emplace_back(v.is_null()?value(nullptr):value(v.as_string()));
    }
    out["EnemyKills"]=array{};
    if(auto field=source.if_contains("EnemyKills")) {
        if(field->is_null()) out["EnemyKills"]=nullptr;
        else for(const auto& v:field->as_array()) out["EnemyKills"].as_array().emplace_back(v.is_null()?value(nullptr):value(project_ProgressEnemyKillCount(v.as_object())));
    }
    out["CatalogFingerprint"]="";
    if(auto field=source.if_contains("CatalogFingerprint")) {const auto& v=*field;out["CatalogFingerprint"]=v.is_null()?value(nullptr):value(v.as_string());}
    return out;
}
inline object project_NormalProgressResponse(const object& source) {
    object out;
    out["Outcome"]="";
    if(auto field=source.if_contains("Outcome")) {const auto& v=*field;out["Outcome"]=v.is_null()?value(nullptr):value(v.as_string());}
    out["Recorded"]=false;
    if(auto field=source.if_contains("Recorded")) {const auto& v=*field;out["Recorded"]=value(v.as_bool());}
    out["CommandEpoch"]=0;
    if(auto field=source.if_contains("CommandEpoch")) {const auto& v=*field;out["CommandEpoch"]=value(v.as_int64());}
    out["NextSequence"]=0;
    if(auto field=source.if_contains("NextSequence")) {const auto& v=*field;out["NextSequence"]=value(v.as_int64());}
    out["ProgressRevision"]=0;
    if(auto field=source.if_contains("ProgressRevision")) {const auto& v=*field;out["ProgressRevision"]=value(v.as_int64());}
    out["ChangedDomains"]=array{};
    if(auto field=source.if_contains("ChangedDomains")) {
        if(field->is_null()) out["ChangedDomains"]=nullptr;
        else for(const auto& v:field->as_array()) out["ChangedDomains"].as_array().emplace_back(v.is_null()?value(nullptr):value(v.as_string()));
    }
    out["Player"]=nullptr;
    if(auto field=source.if_contains("Player")) {const auto& v=*field;out["Player"]=v.is_null()?value(nullptr):value(project_PlayerSnapshot(v.as_object()));}
    out["Message"]="";
    if(auto field=source.if_contains("Message")) {const auto& v=*field;out["Message"]=v.is_null()?value(nullptr):value(v.as_string());}
    return out;
}
}
