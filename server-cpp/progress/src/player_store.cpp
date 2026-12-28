#include <seamless/progress/player_store.hpp>
#include <charconv>

namespace seamless::progress {
namespace {
Param number(std::int64_t n, Oid type=23) {return {type,std::to_string(n)};}
std::string required(const Result& r,int row,int col,std::initializer_list<Oid> allowed={25,1043,1042}) {
    auto value=typed_field(r,row,col,allowed);
    if(!value) throw DbError("42804");
    return *value;
}
template<class T> T read_number(const Result& r,int row,int col,std::initializer_list<Oid> allowed={20,21,23}) {
    auto value=required(r,row,col,allowed);
    T n{};auto parsed=std::from_chars(value.data(),value.data()+value.size(),n);
    if(parsed.ec!=std::errc{} || parsed.ptr!=value.data()+value.size()) throw DbError("42804");
    return n;
}
void transaction_required(PGconn* c) {
    if(PQtransactionStatus(c)!=PQTRANS_INTRANS) throw std::logic_error("Player store requires an active transaction");
}
}
void seed_player(PGconn* c,const std::string& user,const std::vector<std::string>& roots) {
    transaction_required(c);
    Param u{25,user};
    query(c,"INSERT INTO trade_proof.player_status(user_id) VALUES($1);",{u});
    query(c,"INSERT INTO trade_proof.player_quest_summary(user_id) VALUES($1);",{u});
    for(const auto& skill:roots) query(c,"INSERT INTO trade_proof.player_learned_skill(user_id,skill_id) VALUES($1,$2);",{u,{25,skill}});
    for(int i=0;i<6;++i) query(c,"INSERT INTO trade_proof.player_skill_loadout(user_id,slot_no) VALUES($1,$2);",{u,number(i)});
}
std::optional<PlayerProgress> load_player(PGconn* c,const std::string& user,const PlayerValidator& valid, bool lock_rows) {
    transaction_required(c);
    PlayerProgress state;
    const auto rows=[&](const char* sql){std::string statement(sql); if (!lock_rows) { auto pos=statement.find(" FOR UPDATE"); if(pos!=std::string::npos) statement.erase(pos, statement.find(';',pos)-pos); } return query(c,statement.c_str(),{{25,user}});};
    auto status=rows("SELECT level,experience_within_level,unspent_skill_points,character_class FROM trade_proof.player_status WHERE user_id=$1 FOR UPDATE;");
    if(!PQntuples(status.get())) return {};
    state.level=read_number<int>(status,0,0); state.experience=read_number<std::int64_t>(status,0,1);
    state.skill_points=read_number<int>(status,0,2);state.character_class=read_number<int>(status,0,3);
    auto summary=rows("SELECT claimed_experience FROM trade_proof.player_quest_summary WHERE user_id=$1 FOR UPDATE;");
    if(!PQntuples(summary.get())) return {};
    state.claimed_experience=read_number<std::int64_t>(summary,0,0,{20});
    auto quests=rows(R"(SELECT q.quest_id,q.status,o.objective_index,o.objective_count FROM trade_proof.player_quest q LEFT JOIN trade_proof.player_quest_objective o ON o.user_id=q.user_id AND o.quest_id=q.quest_id WHERE q.user_id=$1 ORDER BY q.quest_id COLLATE "C",o.objective_index FOR UPDATE OF q;)");
    for(int i=0;i<PQntuples(quests.get());++i) {
        auto& q=state.quests[required(quests,i,0)];q.status=read_number<int>(quests,i,1);
        if(field(quests,i,2)) {
            if(read_number<std::size_t>(quests,i,2)!=q.objectives.size()) return {};
            q.objectives.push_back(read_number<int>(quests,i,3));
        }
    }
    auto skills=rows(R"(SELECT skill_id FROM trade_proof.player_learned_skill WHERE user_id=$1 ORDER BY skill_id COLLATE "C" FOR UPDATE;)");
    for(int i=0;i<PQntuples(skills.get());++i) state.learned.insert(required(skills,i,0));
    auto slots=rows("SELECT slot_no,skill_id FROM trade_proof.player_skill_loadout WHERE user_id=$1 ORDER BY slot_no FOR UPDATE;");
    if(PQntuples(slots.get())!=6) return {};
    for(int i=0;i<6;++i) {
        if(read_number<int>(slots,i,0)!=i) return {};
        state.loadout[static_cast<std::size_t>(i)]=typed_field(slots,i,1,{25,1043,1042});
    }
    auto discoveries=rows(R"(SELECT item_definition_id,definition_version FROM trade_proof.player_discovered_item WHERE user_id=$1 ORDER BY item_definition_id COLLATE "C",definition_version FOR UPDATE;)");
    for(int i=0;i<PQntuples(discoveries.get());++i) state.discoveries.emplace(required(discoveries,i,0),read_number<int>(discoveries,i,1));
    auto kills=rows(R"(SELECT enemy_id,kill_count FROM trade_proof.enemy_kill_count WHERE user_id=$1 ORDER BY enemy_id COLLATE "C" FOR UPDATE;)");
    for(int i=0;i<PQntuples(kills.get());++i) if(!state.kills.emplace(required(kills,i,0),read_number<int>(kills,i,1)).second) return {};
    if(!valid(state)) return {};
    return state;
}
void save_player(PGconn* c,const std::string& user,const PlayerProgress& s,const PlayerValidator& valid) {
    transaction_required(c);
    if(!valid(s)) throw DbError("42804");
    Param u{25,user};
    query(c,"UPDATE trade_proof.player_status SET level=$2,experience_within_level=$3,unspent_skill_points=$4,character_class=$5 WHERE user_id=$1;",
          {u,number(s.level),number(s.experience,20),number(s.skill_points),number(s.character_class)});
    query(c,"UPDATE trade_proof.player_quest_summary SET claimed_experience=$2 WHERE user_id=$1;",{u,number(s.claimed_experience,20)});
    for(auto table:{"player_quest","player_learned_skill","player_skill_loadout","player_discovered_item","enemy_kill_count"})
        query(c,("DELETE FROM trade_proof."+std::string(table)+" WHERE user_id=$1;").c_str(),{u});
    for(const auto& [id,q]:s.quests) {
        Param quest{25,id};
        query(c,"INSERT INTO trade_proof.player_quest(user_id,quest_id,status) VALUES($1,$2,$3);",{u,quest,number(q.status)});
        for(std::size_t i=0;i<q.objectives.size();++i)
            query(c,"INSERT INTO trade_proof.player_quest_objective(user_id,quest_id,objective_index,objective_count) VALUES($1,$2,$3,$4);",{u,quest,number(static_cast<int>(i)),number(q.objectives[i])});
    }
    for(auto& id:s.learned) query(c,"INSERT INTO trade_proof.player_learned_skill(user_id,skill_id) VALUES($1,$2);",{u,{25,id}});
    for(std::size_t i=0;i<s.loadout.size();++i) query(c,"INSERT INTO trade_proof.player_skill_loadout(user_id,slot_no,skill_id) VALUES($1,$2,$3);",{u,number(static_cast<int>(i)),{25,s.loadout[i]}});
    for(auto& [id,v]:s.discoveries) query(c,"INSERT INTO trade_proof.player_discovered_item(user_id,item_definition_id,definition_version) VALUES($1,$2,$3);",{u,{25,id},number(v)});
    for(auto& [id,n]:s.kills) query(c,"INSERT INTO trade_proof.enemy_kill_count(user_id,enemy_id,kill_count) VALUES($1,$2,$3);",{u,{25,id},number(n)});
}
}
