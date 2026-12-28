#include <seamless/gateway/social_guild.hpp>
#include <seamless/gateway/social_guild_commands.hpp>
#include <seamless/gateway/social_friend.hpp>
#include <seamless/gateway/social_guild_reads.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <format>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/social_party.hpp>
#include <packets.hpp>

namespace seamless::gateway {
using namespace netpacket::packets;
namespace {
GatewaySession *find_user(Ports &p, std::string_view id) {
    for (auto &session : p.state.sessions.entries_by_client())
        if (session.user_id == id) return &session;
    return nullptr;
}
std::string zone_name(Ports &p, const std::string &user) {
    if (auto *local = find_user(p,user)) return local->current_zone_name;
    PlayerPresence presence;
    return try_get_presence_safe(p,user,p.clock.utc(),presence) ? presence.zone_name : std::string{};
}
}
class SocialRuntime {
  public:
    GatewayEntityIdGenerator ids;
    std::unique_ptr<GuildReads> guild_reads;
    GuildMutations mutations;
    std::unique_ptr<FriendRuntime> friends;
    PartyService parties;
    GuildService guilds;
    StoreTime next_sweep{minimum_utc};
    std::map<std::string,std::int64_t> invite_revision;
    std::map<std::string,std::string> fingerprints;
    StoreTime next_reconcile{minimum_utc};
    std::set<std::string> seen;
    std::deque<std::string> seen_order;
    std::map<std::string,std::int64_t> last_revision;
    explicit SocialRuntime(Ports &p)
        : ids(p.config.gateway_id,p.boot_utc), parties(*stores(p).party_store,ids), guilds(*stores(p).guild_store,ids,*stores(p).guild_invite_store) {}
};
namespace {
struct PartyState {
    PartyStatePacket summary;
    std::vector<PartyMemberStatePacket> members;
    std::string fingerprint;
    std::int64_t revision{};
};
std::string fingerprint_string(const std::string &s) {
    return std::to_string(gameshared::utf16_length(s))+":"+s;
}
PartyState state_of(Ports &p,const std::string &id) {
    PartyState result;
    result.summary.party_id=id;
    std::optional<PartyData> party;
    if (!stores(p).party_store->try_get_party(id,party)) return result;
    result.revision=party->revision;
    result.summary.leader_user_id=party->leader_user_id;
    result.summary.member_count=static_cast<int>(party->members.size());
    result.fingerprint=fingerprint_string(id)+"|"+std::to_string(party->revision)+"|"+fingerprint_string(party->leader_user_id)+"|";
    auto now=p.clock.utc();
    for (const auto &user : party->members) {
        PartyMemberStatePacket member;
        member.member_index=static_cast<int>(result.members.size());
        member.party_id=id;
        member.user_id=user;
        member.is_leader=user==party->leader_user_id;
        std::string manager;
        PresenceVitals vitals;
        PlayerPresence presence;
        if (auto *local=find_user(p,user)) {
            member.is_online=true;
            member.zone_name=local->current_zone_name;
            manager=local->current_zone_manager_id;
            vitals=resolve_vitals(p,user);
        } else if (try_get_presence_safe(p,user,now,presence)) {
            member.is_online=true;
            member.zone_name=presence.zone_name;
            manager=presence.zone_manager_id;
            vitals={presence.current_health,presence.max_health,presence.current_mana,presence.max_mana,presence.character_class};
        }
        member.current_health=vitals.current_health;
        member.max_health=vitals.max_health;
        member.current_mana=vitals.current_mana;
        member.max_mana=vitals.max_mana;
        member.class_id=vitals.character_class;
        if (member.member_index) result.fingerprint+=";";
        result.fingerprint+=std::format("{}|{}|{}|{}|{}|{}|{}|{}|{}|{}",fingerprint_string(user),int(member.is_online),
            fingerprint_string(manager),fingerprint_string(member.zone_name),member.current_health,member.max_health,
            member.current_mana,member.max_mana,member.class_id,int(member.is_leader));
        result.members.push_back(std::move(member));
    }
    return result;
}
bool send_state(Ports &p,GatewaySession &s,const PartyState &state) {
    if (!p.send_control(s.client_peer,state.summary)) return false;
    for (const auto &member : state.members)
        if (!p.send_control(s.client_peer,member)) return false;
    return true;
}
void queue_party(Ports &p,PartyRealtimeEnvelope e,bool immediate) {
    auto publish=[&p,e=std::move(e)]() mutable {
        if (redis_lost_during_stop(p)) return true;
        try {
            e.message_id=common::make_guid().value();
            std::erase(e.message_id,'-');
            e.source_gateway_id=p.config.gateway_id;
            stores(p).party_realtime_bus->publish(std::move(e));
        } catch (...) {
            if (p.metrics) p.metrics->at("gateway_realtime_effect_failures_total").add(1,{"party","exception"});
            std::fputs("[ERROR] Cross-gateway party publish failed\n",stderr);
        }
        return true;
    };
    if (!immediate && p.state.sends.in_transaction()) p.state.sends.defer_effect(false,std::move(publish));
    else publish();
}
void broadcast(Ports &p,const std::string &id,bool publish,bool immediate) {
    auto state=state_of(p,id);
    if (state.fingerprint.empty()) return;
    PartyRealtimeEnvelope e;
    e.kind=PartyRealtimeKind::party_changed;
    e.party_id=id;
    e.revision=state.revision;
    for (const auto &member : state.members) {
        e.affected_user_ids.push_back(member.user_id);
        auto *session=find_user(p,member.user_id);
        if (session && send_state(p,*session,state) && (immediate || !p.state.sends.in_transaction()))
            p.social->fingerprints[session->session_id]=state.fingerprint;
    }
    if (publish) queue_party(p,std::move(e),immediate);
}
void candidates(Ports &p, GatewaySession &session) {
    std::vector<std::string> online;
    for (auto &presence : list_live_presence_safe(p,p.clock.utc()))
        if (!is_normal_disconnect_user_pending(p,presence.user_id)) online.push_back(presence.user_id);
    auto list = p.social->parties.candidates(session.user_id,online);
    if (list.empty()) p.send_control(session.client_peer,PartyCandidatePacket{-1,0,{},{}});
    for (std::size_t i = 0; i < list.size(); ++i)
        p.send_control(session.client_peer,PartyCandidatePacket{static_cast<int>(i),static_cast<int>(list.size()),list[i],zone_name(p,list[i])});
}
void invite(Ports &p,GatewaySession &s,const PartyInviteRequestPacket &request) {
    std::string id;
    bool created;
    if (p.social->parties.invite(s.user_id,request.target_user_id,p.clock.utc(),id,created)!=PartyCommandResult::changed)
        return;
    auto *target=find_user(p,request.target_user_id);
    bool delivered=target && p.send_control(target->client_peer,PartyInvitePacket{id,s.user_id,60});
    PartyInviteData data;
    auto revision=stores(p).party_store->try_get_invite(request.target_user_id,data) ? data.revision : 0;
    if (delivered && revision>0) p.social->invite_revision[target->session_id]=revision;
    PartyRealtimeEnvelope e;
    e.kind=PartyRealtimeKind::invite;
    e.party_id=id;
    e.user_id=request.target_user_id;
    e.from_user_id=s.user_id;
    e.revision=revision;
    queue_party(p,std::move(e),true);
    if (created) broadcast(p,id,true,true);
    candidates(p,s);
}
void respond(Ports &p,GatewaySession &s,const PartyInviteResponsePacket &request) {
    std::string from;
    bool disbanded;
    auto &id=request.party_id;
    if (p.social->parties.respond(s.user_id,id,request.accept,p.clock.utc(),from,disbanded)!=PartyCommandResult::changed)
        return;
    if (request.accept) broadcast(p,id,true,true);
    else {
        if (auto *inviter=find_user(p,from); disbanded && inviter)
            p.send_control(inviter->client_peer,PartyStatePacket{id,{},0});
        PartyRealtimeEnvelope e;
        e.kind=disbanded ? PartyRealtimeKind::party_removed : PartyRealtimeKind::party_changed;
        e.party_id=id;
        std::optional<PartyData> data;
        if (stores(p).party_store->try_get_party(id,data)) e.revision=data->revision;
        e.affected_user_ids={s.user_id,from};
        queue_party(p,std::move(e),true);
    }
    candidates(p,s);
    if (auto *inviter=find_user(p,from)) candidates(p,*inviter);
}
bool online(Ports &p,std::string_view user) {
    PlayerPresence presence;
    return !is_normal_disconnect_user_pending(p,user) &&
        (find_user(p,user) || try_get_presence_safe(p,user,p.clock.utc(),presence));
}
void remove_member(Ports &p,GatewaySession &s,std::optional<std::string_view> kicked) {
    std::string id;
    bool disbanded;
    std::vector<std::string> affected;
    if (p.social->parties.remove(s.user_id,kicked,[&](auto user){return online(p,user);},id,disbanded,affected)!=PartyCommandResult::changed)
        return;
    auto removed=kicked.value_or(s.user_id);
    if (auto *target=kicked ? find_user(p,removed) : &s)
        p.send_control(target->client_peer,PartyStatePacket{id,{},0});
    PartyRealtimeEnvelope e;
    e.party_id=id;
    e.affected_user_ids=affected;
    if (disbanded) {
        e.kind=PartyRealtimeKind::party_removed;
        for (const auto &user : affected)
            if (user!=removed)
                if (auto *target=find_user(p,user)) p.send_control(target->client_peer,PartyStatePacket{id,{},0});
    } else {
        e.kind=PartyRealtimeKind::party_changed;
        broadcast(p,id,false,true);
        std::optional<PartyData> data;
        if (stores(p).party_store->try_get_party(id,data)) e.revision=data->revision;
    }
    queue_party(p,std::move(e),true);
    for (const auto &user : affected)
        if (auto *target=find_user(p,user)) candidates(p,*target);
}
template<class Packet,class F> void party_handler(Ports &p,F action) {
    for (auto side : {SocketSide::client,SocketSide::zone})
        p.subscribe<Packet>(side,1,[&p,action](PacketSource src,const Packet &request) {
            try {
                if (auto *s=p.state.sessions.find_by_client(src.peer)) action(p,*s,request);
            } catch (...) {
                if (p.metrics) p.metrics->at("gateway_realtime_effect_failures_total").add(1,{"party_handler","exception"});
                std::fputs("[ERROR] Party handler failed\n",stderr);
            }
        });
}
template <class F> std::vector<std::string> sweep(Ports &p, const char *kind, F action) {
    try { return action(); } catch (...) {
        if (p.metrics) p.metrics->at("gateway_realtime_effect_failures_total").add(1,{kind,"exception"});
        std::fprintf(stderr,"[ERROR] Invite sweep failed: kind=%s\n",kind);
        return {};
    }
}
void deliver_invite(Ports &p,GatewaySession &s,const PartyInviteData &invite,StoreTime now) {
    auto seconds=std::chrono::ceil<std::chrono::seconds>(invite.expires_utc-now).count();
    if (p.send_control(s.client_peer,PartyInvitePacket{invite.party_id,invite.from_user_id,static_cast<int>(std::max<std::int64_t>(seconds,0))}))
        p.social->invite_revision[s.session_id]=invite.revision;
}
void deliver_state(Ports &p,GatewaySession &s,const PartyState &state) {
    if (send_state(p,s,state)) p.social->fingerprints[s.session_id]=state.fingerprint;
}
void party_realtime(Ports &p) {
    auto now=p.clock.utc();
    auto &r=*p.social;
    // Copied when the first event arrives: this runs on every loop turn and the bus is nearly always empty.
    std::optional<decltype(p.state.sessions.entries_by_client())> recipients;
    stores(p).party_realtime_bus->drain(128,[&](const PartyRealtimeEnvelope &e) {
        if (e.source_gateway_id==p.config.gateway_id || !r.seen.insert(e.message_id).second) return;
        r.seen_order.push_back(e.message_id);
        if (r.seen_order.size()>2048) {
            r.seen.erase(r.seen_order.front());
            r.seen_order.pop_front();
        }
        if (e.revision>0) {
            auto key=std::to_string(int(e.kind))+":"+e.party_id+":"+e.user_id;
            auto found=r.last_revision.find(key);
            if (found!=r.last_revision.end() && e.revision<=found->second) return;
            if (r.last_revision.size()>=2048) r.last_revision.clear();
            r.last_revision[key]=e.revision;
        }
        if (!recipients) recipients.emplace(p.state.sessions.entries_by_client());
        auto &local=*recipients;
        if (e.kind==PartyRealtimeKind::invite) {
            PartyInviteData invite;
            if (stores(p).party_store->try_get_invite(e.user_id,invite) && invite.expires_utc>=now &&
                invite.party_id==e.party_id && invite.from_user_id==e.from_user_id)
                for (auto &s : local) if (s.user_id==e.user_id) deliver_invite(p,s,invite,now);
        } else if (e.kind==PartyRealtimeKind::party_changed || e.kind==PartyRealtimeKind::party_removed) {
            for (auto &s : local) {
                if (std::ranges::find(e.affected_user_ids,s.user_id)==e.affected_user_ids.end()) continue;
                auto current=r.parties.party_id(s.user_id);
                PartyState state;
                if (current && !current->empty()) state=state_of(p,*current);
                if (state.fingerprint.empty()) state.summary.party_id=e.party_id;
                deliver_state(p,s,state);
            }
        } else if (e.kind==PartyRealtimeKind::presence_changed) {
            auto current=r.parties.party_id(e.user_id);
            if (!current || current->empty()) return;
            auto state=state_of(p,*current);
            if (state.fingerprint.empty()) return;
            for (auto &s : local) if (r.parties.party_id(s.user_id)==current) deliver_state(p,s,state);
        } else if (e.kind==PartyRealtimeKind::party_chat && r.parties.party_id(e.user_id)==e.party_id) {
            ChatMessagePacket message{1,e.user_id,e.sender_display_name,e.text,zone_name(p,e.user_id),false};
            for (auto &s : local) if (r.parties.party_id(s.user_id)==e.party_id) p.send_control(s.client_peer,message);
        }
    });
    if (now<r.next_reconcile) return;
    r.next_reconcile=now+std::chrono::seconds(5);
    for (auto &s : p.state.sessions.entries_by_client()) {
        if (s.remote_progress_consumer && !s.zone_peer) continue;
        PlayerPresence presence;
        if (!try_get_presence_safe(p,s.user_id,now,presence) || presence.session_id!=s.session_id ||
            presence.fencing_token!=s.ownership_fencing_token) {
            if (!try_upsert_presence_immediate(p,s,now)) { stop_session_after_ownership_loss(p,s); continue; }
        }
        auto current=r.parties.party_id(s.user_id).value_or("");
        auto first=current.empty() ? PartyState{} : state_of(p,current);
        auto it=r.fingerprints.find(s.session_id);
        if (it==r.fingerprints.end() || it->second!=first.fingerprint) {
            if (auto *latest=find_user(p,s.user_id)) {
                auto id=r.parties.party_id(s.user_id).value_or("");
                if (id.empty()) {
                    PartyState empty;
                    empty.summary.party_id=current;
                    deliver_state(p,*latest,empty);
                } else {
                    auto state=state_of(p,id);
                    if (!state.fingerprint.empty()) deliver_state(p,*latest,state);
                }
            }
        }
        PartyInviteData invite;
        if (stores(p).party_store->try_get_invite(s.user_id,invite) && invite.expires_utc>=now) {
            auto previous=r.invite_revision.find(s.session_id);
            if (previous==r.invite_revision.end() || previous->second!=invite.revision) deliver_invite(p,s,invite,now);
        } else r.invite_revision.erase(s.session_id);
    }
}
void print_expired(const char *kind,const std::vector<std::string> &expired) {
    if (expired.empty()) return;
    std::string users;
    for (const auto &user : expired) {
        if (!users.empty()) users += ", ";
        users += user;
    }
    std::printf("%s invites expired: %s\n",kind,users.c_str());
}
}
FriendRuntime *friend_runtime(Ports &p) { return p.social ? p.social->friends.get() : nullptr; }
GuildMutations &guild_mutations(Ports &p) { return p.social->mutations; }
GuildReads *guild_reads(Ports &p) { return p.social ? p.social->guild_reads.get() : nullptr; }
void register_social_party(Ports &p) {
    p.on(Start::stores,[&p]{p.social=std::make_shared<SocialRuntime>(p);});
    p.on(Start::guild,[&p]{p.social->guild_reads=std::make_unique<GuildReads>(p);});
    p.on(Start::friends,[&p]{p.social->friends=std::make_unique<FriendRuntime>(p);});
    p.on(Stop::friends,[&p]{if (auto *r=friend_runtime(p)) r->http.cancel_waiters(); if (p.social) p.social->friends.reset();});
    p.on(Stop::guild,[&p]{if (auto *r=guild_reads(p)) r->http.cancel_waiters(); if (p.social) p.social->guild_reads.reset();});
    p.on(Stop::transient_state,[&p]{p.social.reset();});
    party_handler<PartyCandidateRequestPacket>(p,[](Ports &ports,GatewaySession &s,const auto &){candidates(ports,s);});
    party_handler<PartyInviteRequestPacket>(p,invite);
    party_handler<PartyInviteResponsePacket>(p,respond);
    party_handler<PartyLeaveRequestPacket>(p,[](Ports &ports,GatewaySession &s,const auto &){remove_member(ports,s,std::nullopt);});
    party_handler<PartyKickRequestPacket>(p,[](Ports &ports,GatewaySession &s,const auto &r){remove_member(ports,s,r.target_user_id);});
    p.on(Stage::realtime,[&p]{
        try { party_realtime(p); } catch (...) {
            if (p.metrics) p.metrics->at("gateway_realtime_effect_failures_total").add(1,{"party_drain","exception"});
            std::fputs("[ERROR] Realtime party drain failed\n",stderr);
        }
    });
    p.on(Stage::party_invite,[&p] {
        auto now=p.clock.utc();
        if (now < p.social->next_sweep) return;
        p.social->next_sweep=now+std::chrono::seconds(5);
        auto party=sweep(p,"party_sweep",[&]{return p.social->parties.sweep_expired(now);});
        print_expired("Party",party);
        for (const auto &user : party)
            if (!user.empty())
                if (auto *s=find_user(p,user)) candidates(p,*s);
        auto guild=sweep(p,"guild_sweep",[&]{return stores(p).guild_invite_store->sweep_expired(now);});
        print_expired("Guild",guild);
    });
}
void remove_party_reconcile_session(Ports &p,std::string_view session) {
    if (!p.social) return;
    p.social->fingerprints.erase(std::string(session));
    p.social->invite_revision.erase(std::string(session));
}
bool handle_party_disconnect(Ports &p,std::string_view user,std::string &party) {
    if (!p.social) { party.clear(); return false; }
    return p.social->parties.disconnect(user,[&p](auto id){
        const bool result=online(p,id);
        if (redis_lost_during_stop(p)) throw StoreRedisConnectionError("Redis was lost while the Gateway was stopping");
        return result;
    },party);
}
void broadcast_party_state(Ports &p,std::string_view id) {
    if (p.social) broadcast(p,std::string(id),true,false);
}
void publish_party_presence_changed(Ports &p,std::string_view user) {
    if (!p.social) return;
    PartyRealtimeEnvelope e;
    e.kind=PartyRealtimeKind::presence_changed;
    e.user_id=user;
    queue_party(p,std::move(e),true);
}
void forget_chat(Ports &p,std::string_view user) {
    if (!p.stores) return;
    if (auto *cleanup=dynamic_cast<IChatRateLimitCleanup*>(p.stores->chat_rate_limits.get())) cleanup->forget(user);
}
bool handle_guild_disconnect(Ports &p,std::string_view user,std::string &id) {
    if (!p.social) { id.clear(); return false; }
    auto &store=stores(p);
    if (store.local_guild_authority && store.guild_invite_store->locally_has_no_invite(user) &&
        !p.social->guilds.guild_id(user)) {
        id.clear();
        return false;
    }
    return p.social->guilds.disconnect(user,p.clock.utc(),id);
}
void broadcast_guild_state(Ports &p,std::string_view id) {
    if (!p.social) return;
    std::optional<GuildData> guild;
    if (!stores(p).guild_store->try_get_guild(id,guild)) return;
    GuildStatePacket summary{guild->guild_id,guild->name,guild->master_user_id,static_cast<int>(guild->members.size())};
    std::vector<GuildMemberStatePacket> members;
    for (const auto &user : guild->members) {
        members.push_back({guild->guild_id,static_cast<int>(members.size()),user,zone_name(p,user),
            user==guild->master_user_id,online(p,user)});
    }
    for (const auto &user : guild->members)
        if (auto *recipient=find_user(p,user)) {
            p.send_control(recipient->client_peer,summary);
            for (const auto &member : members) p.send_control(recipient->client_peer,member);
        }
}
} // namespace seamless::gateway
