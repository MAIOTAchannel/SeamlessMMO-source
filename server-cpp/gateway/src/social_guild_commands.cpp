#include <seamless/gateway/stores_realtime.hpp>
#include <seamless/gateway/social_guild_commands.hpp>
#include <seamless/gateway/social_guild_json.hpp>
#include <seamless/gateway/session.hpp>

namespace seamless::gateway {
using namespace netpacket::packets;
namespace {
bool includes(std::string_view v,std::initializer_list<std::string_view> set) {
    return std::ranges::find(set,v)!=set.end();
}
bool canonical_guid(std::string_view v) {
    return common::is_guid_d(v) && v!="00000000-0000-0000-0000-000000000000" && v.find_first_of("ABCDEF")==v.npos;
}
bool valid_name(std::string_view v) {
    return !v.empty() && v==gameshared::trim(v) && gameshared::utf16_length(v)<=24 && v.size()<=96;
}
bool accepted(Ports &p,GatewaySession &s) {
    return guild_reads(p) && s.remote_guild_consumer && s.zone_peer && p.state.sessions.find_by_id(s.session_id)==&s &&
        p.state.sessions.find_by_client(s.client_peer)==&s;
}
bool valid(const GuildCommand &cmd,const RemoteGuildConsumer &c) {
    if (!canonical_guid(cmd.id) || !canonical_guid(c.auth_session_id) || !canonical_guid(c.consumer_claim_id) ||
        !guild_valid_id(c.user_id) || !guild_valid_id(c.gateway_instance_id) || c.session_epoch<=0 ||
        c.consumer_epoch<=0 || c.routing_owner_fencing_token<=0) return false;
    if (cmd.operation=="Create") return valid_name(cmd.name);
    if (cmd.operation=="Leave") return true;
    if (cmd.operation=="Kick") return guild_valid_id(cmd.target);
    return cmd.operation=="AcceptInvite" && guild_valid_id(cmd.guild) && guild_valid_id(cmd.from) && cmd.revision>0;
}
std::optional<GuildTerminal2Packet> terminal(const GuildMutationResult &result) {
    auto &request=result.mutation.command;
    if (result.response.outcome!=NormalHttpOutcome::response) return {};
    try {
        auto o=parse_guild_reply(result.response.body);
        GuildTerminal2Packet packet;
        packet.protocol_version=2;
        packet.operation_id=std::string(o.at("OperationId").as_string());
        packet.operation=request.operation;
        packet.outcome=std::string(o.at("Outcome").as_string());
        packet.recorded=o.at("Recorded").as_bool();
        packet.guild_id=std::string(o.at("GuildId").as_string());
        packet.revision=o.at("Revision").as_int64();
        packet.message=std::string(o.at("Message").as_string());
        auto name=std::string_view(o.at("GuildName").as_string());
        auto master=std::string_view(o.at("MasterUserId").as_string());
        auto &members=o.at("Members").as_array();
        if (packet.operation_id!=request.id || gameshared::utf16_length(packet.message)>1024 || members.size()>50) return {};
        bool empty=packet.guild_id.empty() && name.empty() && master.empty() && !packet.revision && members.empty();
        if (!packet.recorded) {
            if (empty && includes(packet.outcome,{"Busy","Unavailable","ConsumerSuperseded","IdempotencyConflict","InvalidInput"})) return packet;
            if (empty && result.mutation.replay && packet.outcome=="NotRecorded") return packet;
            return {};
        }
        if (packet.outcome!="Changed") {
            bool allowed=packet.outcome=="InvalidState" || packet.outcome=="LimitExceeded" ||
                (request.operation=="Create" && packet.outcome=="NameInvalid") ||
                (request.operation=="AcceptInvite" && includes(packet.outcome,{"InviteExpired","GuildFull"})) ||
                (request.operation=="Kick" && includes(packet.outcome,{"InvalidTarget","NotMaster"}));
            if (allowed && empty) return packet;
            return {};
        }
        if (!guild_valid_id(packet.guild_id) || !valid_name(name) || packet.revision<=0 || !packet.message.empty()) return {};
        if (members.empty()) {
            if (request.operation=="Leave" && master.empty()) return packet;
            return {};
        }
        std::set<std::string> users;
        std::int64_t previous{};
        for (auto &m : members) {
            auto user=std::string(m.at("UserId").as_string());
            auto join=m.at("JoinOrder").as_int64();
            if (!guild_valid_id(user) || !users.insert(user).second || join<=previous) return {};
            previous=join;
        }
        if (members.front().at("UserId").as_string()!=master) return {};
        const auto &user=result.mutation.fence.consumer.user_id;
        bool ok=request.operation=="Create" ? master==user && packet.revision==1 && members.size()==1 && previous==1 :
            request.operation=="AcceptInvite" ? request.guild==packet.guild_id && members.size()>=2 && users.contains(user) :
            request.operation=="Kick" ? master==user && !users.contains(request.target) : !users.contains(user);
        if (ok) return packet;
    } catch (const std::exception &) {}
    return {};
}
void execute(Ports &p,GuildMutation request) {
    auto &mut=guild_mutations(p);
    auto &cmd=request.command;
    auto &c=request.fence.consumer;
    auto payload=c.user_id+"\x1f"+cmd.id+"\x1f"+cmd.operation+"\x1f"+cmd.name+"\x1f"+cmd.guild+"\x1f"+cmd.from+
        "\x1f"+std::to_string(cmd.revision)+"\x1f"+cmd.target;
    auto it=mut.unknown.find(c.user_id);
    if (it!=mut.unknown.end() && (it->second.auth!=c.auth_session_id || (!request.replay && it->second.payload!=payload))) {
        mut.reserved.erase(request.fence.session.get()); return;
    }
    if (!request.replay && it==mut.unknown.end()) {
        if (mut.unknown.size()>=32768) { mut.reserved.erase(request.fence.session.get()); return; }
        mut.unknown[c.user_id]={c.auth_session_id,payload};
    }
    mut.active.insert(c.user_id);
    boost::json::object body{{"ProtocolVersion",2},{"UserId",c.user_id},{"SessionEpoch",c.session_epoch},{"AuthSessionId",c.auth_session_id},
        {"ConsumerEpoch",c.consumer_epoch},{"ConsumerClaimId",c.consumer_claim_id},{"GatewayInstanceId",c.gateway_instance_id},
        {"RoutingOwnerFencingToken",c.routing_owner_fencing_token},{"OperationId",cmd.id},{"Operation",cmd.operation},{"Name",cmd.name},
        {"GuildId",cmd.guild},{"FromUserId",cmd.from},{"InviteRevision",cmd.revision},{"TargetUserId",cmd.target}};
    std::string path=request.replay ? "recorded-command" : cmd.operation=="AcceptInvite" ? "accept-invite" :
        cmd.operation=="Create" ? "create" : cmd.operation=="Leave" ? "leave" : "kick";
    guild_reads(p)->http.post("/api/guild/"+path,store_detail::serialize_envelope(body),p.clock.monotonic(),
        [q=mut.completed,g=p.state.generation,request=std::move(request)](NormalHttpResult response) mutable {
            q->push(g,{std::move(request),std::move(response)});
        });
}
void queue(Ports &p,GatewaySession &s,GuildCommand cmd) {
    if (s.remote_guild_post_command) return;
    if (!valid(cmd,*s.remote_guild_consumer)) {
        if (cmd.operation!="AcceptInvite") p.send_control(s.client_peer,GuildTerminal2Packet{2,cmd.id,cmd.operation,"InvalidInput",false,{},0,{}});
        return;
    }
    auto &mut=guild_mutations(p);
    if (mut.reserved.contains(&s) || guild_reads(p)->pending.size()+mut.reserved.size()>=32) return;
    GuildMutation request;
    request.fence={p.state.sessions.retain_by_client(s.client_peer),s.client_peer,*s.remote_guild_consumer,
                   s.remote_attempt_generation,s.ownership_fencing_token,0};
    request.command=cmd;
    mut.reserved.insert(&s);
    if (cmd.operation=="AcceptInvite") {
        try {
            GuildInviteAcceptanceClaim claim;
            if (stores(p).guild_invite_store->try_claim_acceptance(s.user_id,cmd.guild,cmd.from,cmd.revision,
                request.fence.consumer.auth_session_id,cmd.id,p.clock.utc(),claim)) request.claim=claim;
            else request.replay=true;
        } catch (...) { mut.reserved.erase(&s); return; }
    }
    if (mut.active.contains(s.user_id)) mut.waiting.emplace_back(std::move(request),p.clock.monotonic()+std::chrono::seconds(1));
    else execute(p,std::move(request));
}
template<class Packet,class F> void route(Ports &p,F handle) {
    for (auto side : {SocketSide::client,SocketSide::zone})
        p.subscribe<Packet>(side,1,[&p,handle](PacketSource src,const Packet &packet) {
            if (auto *s=p.state.sessions.find_by_client(src.peer); s && accepted(p,*s)) handle(p,*s,packet);
        });
}
}
void register_guild_commands(Ports &p) {
    route<GuildCreateRequest2Packet>(p,[](Ports &ports,GatewaySession &s,const auto &r) {
        GuildCommand cmd; cmd.operation="Create"; cmd.id=r.canonical_operation_id; cmd.name=r.name; queue(ports,s,std::move(cmd));
    });
    route<GuildLeaveRequest2Packet>(p,[](Ports &ports,GatewaySession &s,const auto &r) {
        GuildCommand cmd; cmd.operation="Leave"; cmd.id=r.canonical_operation_id; queue(ports,s,std::move(cmd));
    });
    route<GuildKickRequest2Packet>(p,[](Ports &ports,GatewaySession &s,const auto &r) {
        GuildCommand cmd; cmd.operation="Kick"; cmd.id=r.canonical_operation_id; cmd.target=r.target_user_id; queue(ports,s,std::move(cmd));
    });
    route<GuildAcceptInviteRequest2Packet>(p,[](Ports &ports,GatewaySession &s,const auto &r) {
        if (s.remote_guild_post_command) return;
        if (r.protocol_version!=2) {
            ports.send_control(s.client_peer,GuildTerminal2Packet{2,r.canonical_operation_id,"AcceptInvite","InvalidInput",false,{},0,{}});
            return;
        }
        GuildCommand cmd; cmd.operation="AcceptInvite"; cmd.id=r.canonical_operation_id; cmd.guild=r.guild_id;
        cmd.from=r.from_user_id; cmd.revision=r.invite_revision; queue(ports,s,std::move(cmd));
    });
}
void drain_guild_mutations(Ports &p) {
    auto &m=guild_mutations(p);
    m.completed->drain(p.state.generation,32,[&](GuildMutationResult result) {
        auto &req=result.mutation;
        const auto &f=req.fence;
        auto &s=*f.session;
        auto response=terminal(result);
        m.active.erase(f.consumer.user_id);
        if (!req.replay && response && (response->recorded || response->outcome=="InvalidInput")) m.unknown.erase(f.consumer.user_id);
        if (accepted(p,s) && s.client_peer==f.peer && s.remote_attempt_generation==f.attempt && f.ownership>0 &&
            s.ownership_fencing_token==f.ownership && *s.remote_guild_consumer==f.consumer && response) {
            if (response->recorded && response->outcome=="Changed") {
                if (begin_post_guild_read(p,s,std::make_shared<RemoteGuildPostCommand>(RemoteGuildPostCommand{*response,req.claim}))) return;
                terminate_session(p,f.session); p.disconnect(f.peer);
            } else if (response->recorded || includes(response->outcome,{"InvalidInput","IdempotencyConflict","InvalidState","InviteExpired","GuildFull","LimitExceeded","InvalidTarget","NotMaster"})) {
                p.send_control(f.peer,*response);
            }
        }
        m.reserved.erase(&s);
    });
    for (auto it=m.waiting.begin();it!=m.waiting.end();) {
        if (it->second<=p.clock.monotonic()) { m.reserved.erase(it->first.fence.session.get()); it=m.waiting.erase(it); }
        else if (!m.active.contains(it->first.fence.consumer.user_id)) {
            auto req=std::move(it->first); it=m.waiting.erase(it); execute(p,std::move(req));
        } else ++it;
    }
}
} // namespace seamless::gateway
