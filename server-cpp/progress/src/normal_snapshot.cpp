#include <seamless/progress/normal_snapshot.hpp>
#include <seamless/progress/player_store.hpp>
#include <algorithm>
#include <seamless/gameshared/dotnet_text.hpp>

namespace seamless::progress {
namespace {
using namespace boost::json;
const object* definition(const object& catalog,const char* collection,const std::string& id) {
    if(auto entries=catalog.if_contains(collection))
        for(const auto& entry:entries->as_array()) if(entry.as_object().at("id")==value(id)) return &entry.as_object();
    return nullptr;
}
bool valid_progress(const PlayerProgress& p,const Catalogs& catalogs) {
    if(p.level<1 || p.level>1000000 || p.experience<0 || p.experience>=100LL*p.level ||
       p.skill_points<0 || p.skill_points>1000000 || p.character_class<0 || p.character_class>3 || p.claimed_experience<0) return false;
    for(const auto& [enemy,count]:p.kills)
        if(gameshared::is_null_or_whitespace(enemy) || count<1 || count>1000000000) return false;
    for(const auto& [id,version]:p.discoveries) {
        auto item=catalogs.item_catalog.find(id);
        if(!item || item->definition_version!=version) return false;
    }
    for(const auto& entry:catalogs.skills.at("skills").as_array()) {
        const auto& skill=entry.as_object();
        auto parent=skill.if_contains("parentSkillId");
        std::string id(skill.at("id").as_string());
        if(!parent || parent->is_null() || *parent=="") {if(!p.learned.contains(id)) return false;}
        else if(p.learned.contains(id) && !p.learned.contains(std::string(parent->as_string()))) return false;
    }
    for(const auto& id:p.learned) if(!definition(catalogs.skills,"skills",id)) return false;
    std::set<std::string> assigned;
    for(const auto& slot:p.loadout) if(slot && !slot->empty() && (!p.learned.contains(*slot) || !assigned.insert(*slot).second)) return false;
    for(auto& [id,quest]:p.quests) {
        auto def=definition(catalogs.quests,"quests",id);
        if(!def || quest.status<0 || quest.status>3) return false;
        const auto& obj=def->at("objectives").as_array();
        if(quest.objectives.size()!=obj.size()) return false;
        bool full=true;
        for(std::size_t i=0;i<obj.size();++i) {
            auto required=obj[i].as_object().at("requiredCount").as_int64();
            auto count=quest.objectives[i];
            if(count<0 || count>required || (quest.status==0 && count)) return false;
            full=full && count==required;
        }
        if((quest.status==1 && full) || (quest.status>=2 && !full)) return false;
    }
    return true;
}
}
object normal_load_assets(PGconn* c,Services& svc,const std::string& user,bool lock_rows) {
    auto rows=[&](const char* sql){std::string statement(sql); if (!lock_rows) { auto pos=statement.find(" FOR UPDATE"); if(pos!=std::string::npos) statement.erase(pos, statement.find(';',pos)-pos); } return query(c,statement.c_str(),{{25,user}});};
    auto invalid=[&]{svc.pool.mark_catalog_invalid();throw DbError("");};
    auto wallet=rows("SELECT balance FROM trade_proof.wallet WHERE user_id=$1 FOR UPDATE;");
    auto balance=typed_field(wallet,0,0,{20});
    if(!balance) invalid();
    auto stacks=rows("SELECT stack_id,slot_no,item_definition_id,definition_version,quantity FROM trade_proof.inventory_stack WHERE user_id=$1 ORDER BY slot_no FOR UPDATE;");
    auto equipped=rows("SELECT equipment_slot,stack_id,item_definition_id,definition_version FROM trade_proof.player_equipment WHERE user_id=$1 FOR UPDATE;");
    std::set<std::string> ids;
    array inventory,equipment;
    auto gold=std::stoll(*balance);
    if(gold<0 || gold>1000000000) invalid();
    for(int i=0;i<PQntuples(stacks.get());++i) {
        auto id=typed_field(stacks,i,0,{2950}).value(),item=typed_field(stacks,i,2,{25,1043,1042}).value();
        auto slot=std::stoi(typed_field(stacks,i,1,{20,21,23}).value()),version=std::stoi(typed_field(stacks,i,3,{20,21,23}).value());
        auto quantity=std::stoll(typed_field(stacks,i,4,{20,21,23}).value());auto d=svc.catalogs.item_catalog.find(item);
        if(!d || d->definition_version!=version || quantity<1 || quantity>d->max_stack || slot<0 || slot>=24 || !ids.insert(id).second) invalid();
        inventory.emplace_back(object{{"StackId",id},{"Slot",slot},{"ItemId",item},{"DefinitionVersion",version},{"Quantity",quantity}});
    }
    for(int i=0;i<PQntuples(equipped.get());++i) {
        auto slot=std::stoi(typed_field(equipped,i,0,{20,21,23}).value()),version=std::stoi(typed_field(equipped,i,3,{20,21,23}).value());
        auto id=typed_field(equipped,i,1,{2950}).value(),item=typed_field(equipped,i,2,{25,1043,1042}).value();
        auto d=svc.catalogs.item_catalog.find(item);
        if(slot<0 || slot>2 || !d || d->definition_version!=version || d->category!=gameshared::ItemCategory::equipment ||
           !d->equip_slot || static_cast<int>(*d->equip_slot)!=slot || !ids.insert(id).second) invalid();
        equipment.emplace_back(object{{"EquipmentSlot",slot},{"StackId",id},{"ItemId",item},{"DefinitionVersion",version}});
    }
    std::sort(equipment.begin(),equipment.end(),[](const value& a,const value& b){return a.as_object().at("EquipmentSlot").as_int64()<b.as_object().at("EquipmentSlot").as_int64();});
    return {{"Inventory",std::move(inventory)},{"Equipment",std::move(equipment)},{"Gold",gold}};
}
object normal_load_snapshot(PGconn* c,Services& svc,const std::string& user,bool lock_rows) {
    auto revision=typed_field(query(c,"SELECT progress_revision FROM trade_proof.player_root WHERE user_id=$1;",{{25,user}}),0,0,{20});
    if(!revision){svc.pool.schema_failure_flag()=true;throw DbError("42804");}
    auto assets=normal_load_assets(c,svc,user,lock_rows);
    array discoveries,quests,learned,loadout,kills;
    auto progress=load_player(c,user,[&](const auto& p){return valid_progress(p,svc.catalogs);},lock_rows);
    if(!progress) {svc.pool.mark_catalog_invalid();throw DbError("");}
    auto& p=*progress;
    for(auto& [id,version]:p.discoveries) discoveries.emplace_back(object{{"ItemId",id},{"DefinitionVersion",version}});
    for(auto& [id,q]:p.quests) {
        array counts;for(auto n:q.objectives)counts.emplace_back(n);
        quests.emplace_back(object{{"QuestId",id},{"Status",q.status},{"ObjectiveCounts",std::move(counts)}});
    }
    for(auto& id:p.learned) learned.emplace_back(id);
    for(auto& slot:p.loadout) loadout.emplace_back(slot.value_or(""));
    for(auto& [id,count]:p.kills) kills.emplace_back(object{{"EnemyId",id},{"Count",count}});
    // StringComparer.Ordinal orders UTF-16 code units, including surrogate pairs.
    auto sort_ordinal=[](array& entries,const char* key) {
        auto text=[key](const value& entry)->std::string_view {
            return (key?entry.as_object().at(key):entry).as_string();
        };
        std::sort(entries.begin(),entries.end(),[&](const value& a,const value& b){
            return gameshared::compare_ordinal(text(a),text(b))<0;
        });
    };
    sort_ordinal(quests,"QuestId");
    sort_ordinal(learned,nullptr);
    sort_ordinal(kills,"EnemyId");
    return {{"CatalogVersion",svc.catalogs.item_catalog.catalog_version},{"UserId",user},{"ProgressRevision",std::stoll(*revision)},{"Gold",assets.at("Gold")},
        {"Inventory",std::move(assets.at("Inventory"))},{"Equipment",std::move(assets.at("Equipment"))},{"DiscoveredItems",std::move(discoveries)},
        {"Status",object{{"Level",p.level},{"Experience",p.experience},{"UnspentSkillPoints",p.skill_points},{"CharacterClass",p.character_class}}},
        {"ClaimedExperience",p.claimed_experience},{"Quests",std::move(quests)},{"LearnedSkillIds",std::move(learned)},
        {"SkillLoadout",std::move(loadout)},{"EnemyKills",std::move(kills)},{"CatalogFingerprint",svc.fingerprint}};
}
bool normal_valid_progress(const PlayerProgress& state,const Catalogs& catalogs) {return valid_progress(state,catalogs);}
}
