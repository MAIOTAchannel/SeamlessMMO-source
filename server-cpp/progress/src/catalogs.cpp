#include <seamless/progress/catalogs.hpp>
#include <seamless/common/crypto.hpp>
#include <algorithm>
#include <bit>
#include <map>
#include <set>
namespace seamless::progress {
namespace {
using Object=boost::json::object;
std::string text(const Object& o,const char* key) {
    auto v=o.if_contains(key); return v && !v->is_null()?std::string(v->as_string()):"";
}
bool blank(std::string_view s) {return s.find_first_not_of(" \t\r\n")==s.npos;}
std::string display(const Object& o,const char* key,const char* fallback) {
    auto v=text(o,key);return blank(v)?text(o,fallback):v;
}
std::int64_t num(const Object& o,const char* key,std::int64_t fallback=0) {
    auto v=o.if_contains(key);return v?v->as_int64():fallback;
}
auto sorted(const Object& root,const char* key,const char* id="id") {
    std::vector<const Object*> out;
    if(auto arr=root.if_contains(key)) for(auto& v:arr->as_array()) out.push_back(&v.as_object());
    std::ranges::sort(out,{},[&](auto p){return text(*p,id);});return out;
}
int enumeration(std::string raw,std::initializer_list<std::string_view> options) {
    for(auto& c:raw) c=static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    int n=0;
    for(auto option:options){if(raw==option) return n;++n;}
    throw std::invalid_argument("Unknown catalog enumeration");
}
struct Writer {
    std::string data;
    void number(std::int64_t value) {
        auto bits=static_cast<std::uint64_t>(value);
        for(int shift=56;shift>=0;shift-=8)data.push_back(static_cast<char>((bits>>shift)&255));
    }
    void string(std::string_view s){number(static_cast<std::int64_t>(s.size()));data+=s;}
    void real(const Object& o,const char* key) {
        auto p=o.if_contains(key);double n=p?p->to_number<double>():0.;number(std::bit_cast<std::int64_t>(n==0.?0.:n));
    }
    std::string finish() const {
        auto digest=common::sha256(data).value();std::string result;
        for(unsigned char b:digest){constexpr char h[]="0123456789ABCDEF";result+=h[b>>4];result+=h[b&15];}return result;
    }
};
auto definitions(const Object& root) {
    std::map<std::string,const Object*> items;
    for(auto& entry:root.at("items").as_array()) {
        auto& obj=entry.as_object();
        if(!items.emplace(text(obj,"id"),&obj).second) throw std::invalid_argument("Duplicate item");
    }
    return items;
}
}
void normalize_catalog_keys(boost::json::value& v) {
    static const auto names=[] {
        std::map<std::string,std::string> keys;
        for(std::string name:{"skills","id","name","description","requiredLevel","pointCost","parentSkillId","treeRow","treeColumn",
             "cooldownSeconds","effectKind","powerMultiplier","durationSeconds","range","halfAngleDeg","valuePercent","distance",
             "quests","maxActiveQuests","requesterNodeIds","requesterNodeId","prerequisiteQuestId","title","summary","rewardExperience",
             "objectives","kind","targetId","requiredCount","rewards","enemyId","experience","dropItemId","dropDefinitionVersion","dropMaxStack"}){
            std::string lower=name;for(char& c:lower)if(c>='A' && c<='Z')c=static_cast<char>(c-'A'+'a');
            keys.emplace(lower,name);
        }
        return keys;
    }();
    if(v.is_array()){for(auto& element:v.as_array())normalize_catalog_keys(element);return;}
    if(!v.is_object())return;
    Object normalized;
    for(auto& member:v.as_object()){
        auto key=std::string(member.key());
        auto lower=key;for(char& c:lower)if(c>='A' && c<='Z')c=static_cast<char>(c-'A'+'a');
        if(auto found=names.find(lower);found!=names.end())key=found->second;
        normalize_catalog_keys(member.value());
        normalized[key]=std::move(member.value());
    }
    v=std::move(normalized);
}
void normalize_quest_objectives(Object& catalog, std::string_view source) {
    auto parsed = gameshared::parse_quests(source);
    if (!parsed) throw std::invalid_argument(parsed.message);
    constexpr std::array kinds{"kill", "visitzone", "gather", "craft", "equip"};
    auto& quests = catalog.at("quests").as_array();
    for (std::size_t i = 0; i < quests.size(); ++i) {
        boost::json::array objectives;
        for (const auto& objective : parsed.value.quests.at(i).objectives) {
            objectives.emplace_back(Object{
                {"kind", kinds.at(static_cast<std::size_t>(objective.kind))},
                {"targetId", objective.target_id},
                {"requiredCount", objective.required_count},
                {"description", objective.description}
            });
        }
        quests[i].as_object()["objectives"] = std::move(objectives);
    }
}
std::string Catalogs::fingerprint() const {
    Writer item,quest,skill,bundle;
    item.string("item-catalog-v1");item.number(num(items,"catalogVersion"));item.number(num(items,"startingGold"));
    auto& start=items.at("startingItems").as_array();item.number(static_cast<long>(start.size()));
    for(auto& v:start){item.string(text(v.as_object(),"itemId"));item.number(num(v.as_object(),"count"));}
    auto defs=sorted(items,"items"); item.number(static_cast<long>(defs.size()));
    for(auto p:defs){
        item.string(text(*p,"id"));item.string(display(*p,"name","id"));item.number(enumeration(text(*p,"category"),{"consumable","equipment","material"}));
        item.number(num(*p,"definitionVersion"));auto slot=text(*p,"equipSlot");
        if(!slot.empty()){int i=enumeration(slot,{"weapon","head","body"});slot=std::array{"Weapon","Head","Body"}[static_cast<std::size_t>(i)];}
        item.string(slot);
        for(auto k:{"maxStack","buyPrice","sellPrice"})item.number(num(*p,k));
        item.number(p->at("tradable").as_bool());
    }
    auto recipes=sorted(items,"recipes");item.number(static_cast<long>(recipes.size()));
    for(auto p:recipes){
        item.string(text(*p,"id"));item.string(display(*p,"name","id"));item.string(text(*p,"resultItemId"));
        item.number(num(*p,"resultCount"));auto ingredients=sorted(*p,"ingredients","itemId");item.number(static_cast<long>(ingredients.size()));
        for(auto v:ingredients){item.string(text(*v,"itemId"));item.number(num(*v,"count"));}
    }
    quest.string("quest-catalog-v1");quest.number(std::max<std::int64_t>(1,num(quests,"maxActiveQuests",5)));
    auto qs=sorted(quests,"quests");quest.number(static_cast<long>(qs.size()));
    for(auto p:qs){
        quest.string(text(*p,"id"));quest.string(p->if_contains("title") && !p->at("title").is_null()?text(*p,"title"):text(*p,"id"));quest.string(text(*p,"summary"));
        quest.number(num(*p,"rewardExperience"));auto& goals=p->at("objectives").as_array();quest.number(static_cast<long>(goals.size()));
        for(auto& v:goals){auto& g=v.as_object();int kind=enumeration(text(g,"kind"),{"kill","visitzone","gather","craft","equip"});
            quest.number(kind);quest.string(text(g,"targetId"));quest.number(num(g,"requiredCount"));quest.string(text(g,"description"));}
    }
    skill.string("skill-catalog-v1");auto ss=sorted(skills,"skills");skill.number(static_cast<long>(ss.size()));
    for(auto p:ss){
        skill.string(text(*p,"id"));skill.string(display(*p,"name","id"));skill.string(text(*p,"description"));
        skill.number(num(*p,"requiredLevel"));skill.number(num(*p,"pointCost"));skill.string(text(*p,"parentSkillId"));
        skill.number(num(*p,"treeRow"));skill.number(num(*p,"treeColumn"));skill.real(*p,"cooldownSeconds");
        skill.number(enumeration(text(*p,"effectKind"),{"none","powerstrike","guard","heal","cleave","berserk","counter","barrier","regeneration","purify","dash"}));
        for(auto k:{"powerMultiplier","durationSeconds","range","halfAngleDeg","valuePercent","distance"})skill.real(*p,k);
    }
    bundle.string("progress-catalog-bundle-v1");bundle.string(item.finish());bundle.string(quest.finish());bundle.string(skill.finish());return bundle.finish();
}
void Catalogs::validate() const {
    auto defs=definitions(items);
    const auto require=[](bool ok){if(!ok) throw std::invalid_argument("Invalid catalog definition");};
    require(items.at("catalogVersion").as_int64()>0 && items.at("startingGold").as_int64()>=0 && num(items,"startingGold")<=1000000000);
    for(auto& [id,p]:defs){
        require(!blank(id) && p->at("definitionVersion").as_int64()>0 && p->at("tradable").is_bool() &&
          p->at("maxStack").as_int64()>0 && num(*p,"maxStack")<=1000000 && p->at("buyPrice").as_int64()>=0 && p->at("sellPrice").as_int64()>=0);
        int cat=enumeration(text(*p,"category"),{"consumable","equipment","material"});
        if(cat==1) {
            int slot=enumeration(text(*p,"equipSlot"),{"weapon","head","body"});
            require(num(*p,"maxStack")==1 && (id!="armor_trail" || slot==2));
        } else require(blank(text(*p,"equipSlot")) && id!="armor_trail");
    }
    const auto& starting=items.at("startingItems").as_array();
    require(starting.size()<=24);
    for(auto& v:starting){auto& o=v.as_object();auto p=defs.at(text(o,"itemId"));require(num(o,"count")>0 && num(o,"count")<=num(*p,"maxStack"));}
    std::set<std::string> enemies;
    for(auto& v:rewards.at("rewards").as_array()){
        const auto& o=v.as_object();auto id=text(o,"enemyId");require(!id.empty() && enemies.insert(id).second && num(o,"experience")>=0 && num(o,"experience")<=1000000);
        auto drop=text(o,"dropItemId");if(!drop.empty()){auto p=defs.at(drop);
            require(num(o,"dropDefinitionVersion",1)==num(*p,"definitionVersion") && num(o,"dropMaxStack")==num(*p,"maxStack"));}
    }
    require(!enemies.empty());
    std::set<std::string> recipes;
    for(auto p:sorted(items,"recipes")){
        require(!blank(text(*p,"id")) && recipes.insert(text(*p,"id")).second);
        require(defs.contains(text(*p,"resultItemId")) && num(*p,"resultCount")>0);
        const auto& ingredients=p->at("ingredients").as_array();require(!ingredients.empty());
        for(auto& v:ingredients){auto& o=v.as_object();require(defs.contains(text(o,"itemId")) && num(o,"count")>0);}
    }
    std::map<std::string,std::string> prerequisites;
    std::set<std::string> nodes;
    if(auto a=quests.if_contains("requesterNodeIds")) for(auto& v:a->as_array()){
        std::string n(v.as_string());require(!blank(n) && nodes.insert(n).second);
    }
    for(auto& v:quests.at("quests").as_array()){
        auto& q=v.as_object();auto id=text(q,"id");require(!blank(id) && prerequisites.emplace(id,text(q,"prerequisiteQuestId")).second);
        require(blank(text(q,"requesterNodeId")) || nodes.contains(text(q,"requesterNodeId")));
        require(num(q,"rewardExperience")>=0 && !q.at("objectives").as_array().empty());
        for(auto& obj:q.at("objectives").as_array()){
            auto& g=obj.as_object();
            enumeration(text(g,"kind"),{"kill","visitzone","gather","craft","equip"});
            require(!blank(text(g,"targetId")) && num(g,"requiredCount")>0);
        }
    }
    for(auto& [id,next]:prerequisites){
        std::set<std::string> visited{id};
        for(auto key=next;!blank(key);key=prerequisites.at(key)) require(visited.insert(key).second);
    }
    std::map<std::string,std::string> parents;
    for(auto& v:skills.at("skills").as_array()){
        auto& p=v.as_object();auto id=text(p,"id");require(!blank(id) && parents.emplace(id,text(p,"parentSkillId")).second);
        auto real=[&](const char* k){auto n=p.if_contains(k);return n?n->to_number<double>():0.;};
        auto bound=[&](const char* k,double upper){require(real(k)>0 && real(k)<=upper);};
        require(num(p,"requiredLevel")>=1 && num(p,"pointCost")>=0 && real("cooldownSeconds")>=0 && real("cooldownSeconds")<=3600);
        for(auto k:{"powerMultiplier","durationSeconds","range","halfAngleDeg","valuePercent","distance"})require(real(k)>=0);
        switch(enumeration(text(p,"effectKind"),{"none","powerstrike","guard","heal","cleave","berserk","counter","barrier","regeneration","purify","dash"})){
        case 1: case 4: bound("powerMultiplier",10);bound("range",50);bound("halfAngleDeg",180);break;
        case 2: case 8: bound("durationSeconds",300);bound("valuePercent",1);break;
        case 3: case 9: bound("valuePercent",10);break;
        case 5: case 7: bound("durationSeconds",300);bound("valuePercent",10);break;
        case 6: bound("durationSeconds",60);break;
        case 10: bound("distance",50);break;
        default: require(false);
        }
    }
    for(auto& entry:parents) require(entry.second.empty() || parents.contains(entry.second));
}
bool Catalogs::validate_rows(PGconn* c) const {
    auto defs=definitions(items);
    for(auto [kind,sql]:std::initializer_list<std::pair<int,const char*>>{
        {0,"SELECT item_definition_id,definition_version,quantity,slot_no FROM trade_proof.inventory_stack;"},
        {1,"SELECT item_definition_id,definition_version,equipment_slot FROM trade_proof.player_equipment;"},
        {2,"SELECT item_definition_id,definition_version FROM trade_proof.player_discovered_item;"}}) {
        auto rows=query(c,sql);
        for(int i=0;i<PQntuples(rows.get());++i){
            auto it=defs.find(typed_field(rows,i,0,{25,1043,1042}).value());if(it==defs.end())return false;
            auto& item=*it->second;if(std::stoll(typed_field(rows,i,1,{20,21,23}).value())!=num(item,"definitionVersion")) return false;
            if(kind==0){auto q=std::stoll(typed_field(rows,i,2,{20,21,23}).value()),slot=std::stoll(typed_field(rows,i,3,{20,21,23}).value());
                if(q<1 || q>num(item,"maxStack") || slot<0 || slot>=24) return false;}
            if(kind==1 && (text(item,"category")!="equipment" || enumeration(text(item,"equipSlot"),{"weapon","head","body"})!=std::stoi(typed_field(rows,i,2,{20,21,23}).value())))return false;
        }
    }
    return field(query(c,"SELECT EXISTS(SELECT 1 FROM trade_proof.inventory_stack i JOIN trade_proof.player_equipment e USING(stack_id));"),0,0)=="f";
}
}



