#pragma once
#include <seamless/progress/normal_command.hpp>
#include <seamless/progress/normal_snapshot.hpp>
#include <seamless/progress/audit.hpp>
#include <seamless/gameshared/starter_town.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <seamless/common/crypto.hpp>
#include <cstdlib>
#include <algorithm>

namespace seamless::progress {
bool normal_quest_event(PlayerProgress&,const Catalogs&,const char*,const std::string&);
}

namespace seamless::progress::normal_domain {
using namespace boost::json;
using I64=std::int64_t;
inline std::string s(const object& o,const char* k){auto v=o.if_contains(k);return v && v->is_string()?std::string(v->as_string()):"";}
inline I64 n(const object& o,const char* k,I64 fallback=0){auto v=o.if_contains(k);return v?v->as_int64():fallback;}
inline const object* def(const object& o,const char* collection,const std::string& id){
    auto list=o.if_contains(collection);if(!list)return nullptr;
    for(const auto& v:list->as_array())if(s(v.as_object(),"id")==id)return &v.as_object();
    return nullptr;
}
inline bool town_enabled(){auto env=std::getenv("STARTERTOWN_GAMEPLAY_ENABLED");return env && gameshared::starter_town_enabled(env);}
inline std::string gather_item(const std::string& node) {
    if(town_enabled())if(auto p=gameshared::find_starter_town_gather(node))return std::string(p->material_id);
    static const std::map<std::string,std::string> nodes{{"forest-tree","material_wood"},{"iron-vein","material_iron_ore"},
        {"herb-patch","material_herb"},{"fiber-bush","material_fiber"},{"crystal-vein","material_crystal"},
        {"trail_grassland_iron_ore_01","material_iron_ore"},{"trail_grassland_fiber_01","material_fiber"}};
    auto it=nodes.find(node);return it==nodes.end()?"":it->second;
}
inline bool gather_owner(const std::string& node,I64 expected,I64 epoch,const std::string& zone){
    auto point=gameshared::find_starter_town_gather(node);
    return gameshared::is_starter_town_zone(zone)?point && expected==epoch && point->owner_zone_name==zone:!point;
}
struct Assets {
    I64 gold;
    std::map<int,object> bag,equipment;
    explicit Assets(const object& snapshot):gold(n(snapshot,"Gold")){
        for(auto& v:snapshot.at("Inventory").as_array())bag.emplace(static_cast<int>(n(v.as_object(),"Slot")),v.as_object());
        for(auto& v:snapshot.at("Equipment").as_array())equipment.emplace(static_cast<int>(n(v.as_object(),"EquipmentSlot")),v.as_object());
    }
    I64 count(const std::string& item)const {
        I64 total=0;for(auto& [slot,stack]:bag)if(s(stack,"ItemId")==item)total+=n(stack,"Quantity");return total;
    }
    ItemTotals totals()const {
        ItemTotals t;for(auto& [slot,item]:bag)t[{s(item,"ItemId"),static_cast<int>(n(item,"DefinitionVersion"))}]+=n(item,"Quantity");
        for(auto& [slot,item]:equipment)++t[{s(item,"ItemId"),static_cast<int>(n(item,"DefinitionVersion"))}];
        return t;
    }
    void remove(int slot,I64 qty){auto& item=bag.at(slot);if(qty==n(item,"Quantity"))bag.erase(slot);else item["Quantity"]=n(item,"Quantity")-qty;}
    bool add(const gameshared::ItemCatalog& items,const std::string& id,I64 qty,std::string stack_id={}) {
        auto d=items.find(id);if(!d || qty<=0)return false;
        for(auto& [slot,item]:bag)if(s(item,"ItemId")==id){
            auto more=std::min(qty,static_cast<I64>(d->max_stack)-n(item,"Quantity"));item["Quantity"]=n(item,"Quantity")+more;qty-=more;
        }
        for(int slot=0;qty>0 && slot<24;++slot)if(!bag.contains(slot)){
            auto take=std::min(qty,static_cast<I64>(d->max_stack));
            if(stack_id.empty()){auto generated=common::make_guid();if(!generated)throw DbError("");stack_id=*generated;}
            bag.emplace(slot,object{{"StackId",stack_id},{"Slot",slot},{"ItemId",id},{"DefinitionVersion",d->definition_version},{"Quantity",take}});
            qty-=take;stack_id.clear();
        }
        return qty==0;
    }
};
struct Effect {std::string outcome="Ok", discovered,kind,target;std::set<std::string> domains;bool aggregate=false;};
inline bool add_experience(PlayerProgress& state,I64 amount) {
    if(amount<0 || amount>INT64_MAX-state.experience) return false;
    auto experience=state.experience+amount;
    auto level=state.level,points=state.skill_points;
    while(experience>=100LL*level) {
        if(level>=1000000 || points>=1000000) return false;
        experience-=100LL*level;
        ++level;
        ++points;
    }
    if(experience>INT32_MAX) return false;
    state.experience=experience;
    state.level=level;
    state.skill_points=points;
    return true;
}
inline Effect enemy_killed(PlayerProgress& state,const Catalogs& catalogs,const std::string& enemy,
                           I64 xp,const gameshared::ItemDefinition* drop) {
    Effect result;
    if(gameshared::is_null_or_whitespace(enemy) || xp<0) {
        result.outcome="InvalidInput";
        return result;
    }
    auto trial=state;
    auto& count=trial.kills[enemy];
    if(count<0 || count>=1000000000 || !add_experience(trial,xp)) {
        result.outcome="LimitReached";
        return result;
    }
    ++count;
    bool quest_changed=normal_quest_event(trial,catalogs,"kill",enemy);
    if(drop) {
        const auto* verified=catalogs.item_catalog.find(drop->id);
        if(!verified || verified->definition_version!=drop->definition_version) {
            result.outcome="InvalidState";
            return result;
        }
        trial.discoveries.emplace(verified->id,verified->definition_version);
    }
    state=std::move(trial);
    result.domains.insert("Compendium");
    if(xp) result.domains.insert("Status");
    if(quest_changed) result.domains.insert("Quest");
    return result;
}
inline Effect apply(const NormalProgressCommand& cmd,Assets& a,PlayerProgress& p,const Catalogs& catalogs) {
    Effect e;const auto& op=cmd.operation;auto count=cmd.count;
    auto reject=[&](const char* outcome){e.outcome=outcome;return e;};
    const auto& items=catalogs.item_catalog;
    auto item=items.find(cmd.item_id);
    auto it=a.bag.find(cmd.slot_index);
    if((op=="Buy" || op=="Sell" || op=="DiscardItem") && count>INT32_MAX)return reject("LimitExceeded");
    if(op=="UseItem" || op=="Sell" || op=="DiscardItem" || op=="Equip"){
        if(it==a.bag.end() || ((op=="Sell" || op=="DiscardItem") && count<=0))return reject("InvalidState");
        auto stack=it->second;auto id=s(stack,"ItemId");auto d=items.find(id);
        if(op=="Equip"){
            if(!d || d->category!=gameshared::ItemCategory::equipment)return reject("InvalidState");
            int slot=d->equip_slot?static_cast<int>(*d->equip_slot):-1;
            if(slot<0)return reject("InvalidState");
            a.remove(cmd.slot_index,1);auto previous=a.equipment.find(slot);
            if(previous!=a.equipment.end() && !a.add(items,s(previous->second,"ItemId"),1,s(previous->second,"StackId")))return reject("SlotFull");
            a.equipment[slot]={{"EquipmentSlot",slot},{"StackId",stack.at("StackId")},{"ItemId",id},{"DefinitionVersion",d->definition_version}};
            e.domains.insert("Equipment");e.kind="equip";e.target=id;
        } else {
            if(op=="UseItem" && (!d || d->category!=gameshared::ItemCategory::consumable))return reject("InvalidState");
            if(op=="UseItem")count=1;
            if(count>n(stack,"Quantity"))return reject("NotEnoughItems");
            if(op=="Sell"){
                if(!d)return reject("UnknownItem");
                auto price=d->sell_price;
                if(price && count>(1000000000-a.gold)/price)return reject("LimitExceeded");
                a.gold+=price*count;e.domains.insert("Wallet");
            }
            a.remove(cmd.slot_index,count);
        }
        e.domains.insert("Inventory");return e;
    }
    if(op=="Buy"){
        if(count<=0)return reject("InvalidState");
        if(!item)return reject("UnknownItem");
        if(!item->can_purchase)return reject("InvalidState");
        auto cost=item->buy_price*count;if(cost>a.gold)return reject("NotEnoughGold");
        if(!a.add(items,cmd.item_id,count))return reject("SlotFull");
        a.gold-=cost;e.domains={"Inventory","Wallet"};return e;
    }
    if(op=="Unequip"){
        auto eq=a.equipment.find(cmd.equipment_slot);if(eq==a.equipment.end())return reject("InvalidState");
        if(!a.add(items,s(eq->second,"ItemId"),1,s(eq->second,"StackId")))return reject("SlotFull");
        a.equipment.erase(eq);e.domains={"Equipment","Inventory"};return e;
    }
    if(op=="Gather" || op=="Craft"){
        I64 amount=1;
        if(op=="Gather"){
            e.discovered=gather_item(cmd.gather_node_id);if(e.discovered.empty())return reject("InvalidState");
            if(!items.find(e.discovered))return reject("UnknownItem");
            e.kind="gather";e.target=e.discovered;
        } else {
            auto recipe=items.find_recipe(cmd.recipe_id);if(!recipe)return reject("UnknownRecipe");
            std::map<std::string,I64> needed;
            for(const auto& ingredient:recipe->ingredients)needed[ingredient.item_id]+=ingredient.count;
            for(auto& [id,qty]:needed)if(a.count(id)<qty)return reject("NotEnoughItems");
            for(auto& [id,qty]:needed)for(int slot=0;qty && slot<24;++slot){
                auto stack=a.bag.find(slot);if(stack==a.bag.end() || s(stack->second,"ItemId")!=id)continue;
                auto take=std::min(qty,n(stack->second,"Quantity"));a.remove(slot,take);qty-=take;
            }
            e.discovered=recipe->result_item_id;amount=recipe->result_count;e.kind="craft";e.target=cmd.recipe_id;
        }
        if(!a.add(items,e.discovered,amount))return reject("SlotFull");
        e.domains={"Inventory"};return e;
    }
    e.aggregate=true;
    if(op=="SetCharacterClass"){
        if(cmd.character_class<0 || cmd.character_class>3)return reject("InvalidState");
        if(p.character_class==cmd.character_class)return reject("NoChange");
        p.character_class=cmd.character_class;e.domains={"Status"};return e;
    }
    if(op=="AssignSkillLoadout" || op=="UnlockSkill"){
        auto skill=def(catalogs.skills,"skills",cmd.skill_id);
        if(op=="AssignSkillLoadout"){
            if(cmd.loadout_slot<0 || cmd.loadout_slot>=6)return reject("InvalidSlot");
            if(!cmd.skill_id.empty()){
                if(!skill)return reject("UnknownSkill");
                if(n(*skill,"requiredLevel")>p.level || !p.learned.contains(cmd.skill_id))return reject("Locked");
                for(auto& slot:p.loadout)if(slot==cmd.skill_id)slot.reset();
            }
            auto& slot=p.loadout[static_cast<size_t>(cmd.loadout_slot)];
            if(cmd.skill_id.empty())slot.reset();else slot=cmd.skill_id;
            e.domains={"Skill"};return e;
        }
        if(!skill)return reject("UnknownSkill");
        if(p.learned.contains(cmd.skill_id))return reject("AlreadyLearned");
        if(p.level<n(*skill,"requiredLevel"))return reject("LevelTooLow");
        auto parent=s(*skill,"parentSkillId");if(!parent.empty() && !p.learned.contains(parent))return reject("ParentNotLearned");
        int cost=static_cast<int>(n(*skill,"pointCost"));if(cost>p.skill_points)return reject("NotEnoughPoints");
        p.skill_points-=cost;p.learned.insert(cmd.skill_id);e.domains={"Skill","Status"};return e;
    }
    auto quest=def(catalogs.quests,"quests",cmd.quest_id);
    if(!quest)return reject("UnknownQuest");
    auto q=p.quests.find(cmd.quest_id);
    if(op=="AcceptQuest"){
        if(q!=p.quests.end() && q->second.status!=0)return reject("InvalidState");
        auto prereq=s(*quest,"prerequisiteQuestId");if(!prereq.empty() && (!p.quests.contains(prereq) || p.quests.at(prereq).status!=3))return reject("InvalidState");
        if(std::count_if(p.quests.begin(),p.quests.end(),[](auto& v){return v.second.status==1;})>=n(catalogs.quests,"maxActiveQuests",5))return reject("TooManyActive");
        bool equipped=std::any_of(a.equipment.begin(),a.equipment.end(),[](auto& v){return s(v.second,"ItemId")=="armor_trail";});
        bool armor=equipped || a.count("armor_trail")>0;
        QuestProgress progress;progress.status=1;bool full=!quest->at("objectives").as_array().empty();
        for(auto& v:quest->at("objectives").as_array()){
            auto& o=v.as_object();auto k=s(o,"kind"),id=s(o,"targetId");I64 amount=0;
            if(k=="gather" && (id=="material_iron_ore" || id=="material_fiber"))amount=armor?(id=="material_fiber"?2:3):a.count(id);
            if(k=="craft" && id=="recipe_trail_armor")amount=armor?1:0;
            if(k=="equip" && id=="armor_trail")amount=equipped?1:0;
            amount=std::min(amount,n(o,"requiredCount"));full=full && amount==n(o,"requiredCount");progress.objectives.push_back(static_cast<int>(amount));
        }
        if(full)progress.status=2;
        p.quests[cmd.quest_id]=std::move(progress);e.domains={"Quest"};return e;
    }
    if(op=="AbandonQuest"){if(q==p.quests.end() || q->second.status!=1)return reject("InvalidState");p.quests.erase(q);e.domains={"Quest"};return e;}
    if(op!="ClaimQuestReward" || q==p.quests.end() || q->second.status!=2)return reject("InvalidState");
    I64 xp=n(*quest,"rewardExperience");
    if(xp>INT64_MAX-p.claimed_experience || !add_experience(p,xp))return reject("LimitReached");
    p.claimed_experience+=xp;
    q->second.status=3;e.domains={"Quest","Status"};return e;
}
}
