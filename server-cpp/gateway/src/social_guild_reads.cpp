#include <seamless/gateway/stores_realtime.hpp>
#include <seamless/gateway/social_guild_commands.hpp>
#include <seamless/gateway/social_guild_json.hpp>
#include <seamless/gateway/social_guild_reads.hpp>
#include <seamless/gateway/social_guild_wire.hpp>
#include <seamless/gateway/session.hpp>
#include <packets.hpp>
namespace seamless::gateway {
using namespace netpacket::packets;
namespace {
bool current(Ports &p,const GatewaySession &s) {
    return s.remote_guild_consumer && s.zone_peer && p.state.sessions.find_by_client(s.client_peer)==&s &&
        p.state.sessions.find_by_id(s.session_id)==&s;
}
GuildCandidatePresenceCache::Snapshot candidate_snapshot(Ports &p,GuildReads &runtime) {
    GuildCandidatePresenceCache::Snapshot snapshot{};
    try { snapshot=runtime.candidates.get_snapshot(stores(p).player_presence,p.clock.utc()); }
    catch (...) {
        if (p.metrics) p.metrics->at("gateway_realtime_effect_failures_total").add(1,{"presence_list","exception"});
        std::fputs("[ERROR] Guild candidate presence lookup failed\n",stderr);
    }
    return snapshot;
}
void send_candidates(Ports &p,GatewaySession &s,const GuildCandidatePresenceCache::Snapshot &snapshot) {
    auto list=snapshot.select_for(s.user_id);
    for (std::size_t i=0;i<list.size();++i)
        p.send_control(s.client_peer,GuildCandidatePacket{static_cast<int>(i),static_cast<int>(list.size()),list[i].user_id,list[i].zone_name});
    if (list.empty()) p.send_control(s.client_peer,GuildCandidatePacket{-1,0,{},{}});
}
bool start_read(Ports &p,GuildReads &r,GatewaySession &s,std::string target={},std::shared_ptr<const RemoteGuildPostCommand> post={}) {
    if (!s.remote_guild_consumer || s.remote_guild_post_command || (!post && r.pending.size()+guild_mutations(p).reserved.size()>=32) ||
        s.remote_guild_read_generation==INT64_MAX || (!post && r.pending.contains(&s))) return false;
    const auto &c=*s.remote_guild_consumer;
    GuildReadRequestState request{p.state.sessions.retain_by_client(s.client_peer),s.client_peer,c,s.remote_attempt_generation,
                                s.ownership_fencing_token,++s.remote_guild_read_generation};
    if (request.session.get()!=&s) return false;
    if (post) s.remote_guild_post_command=post; else r.pending.insert(&s);
    request.post=post; request.target=target;
    boost::json::object body{{"ProtocolVersion",2},{"UserId",c.user_id},{"SessionEpoch",c.session_epoch},
        {"AuthSessionId",c.auth_session_id},{"ConsumerEpoch",c.consumer_epoch},{"ConsumerClaimId",c.consumer_claim_id},
        {"GatewayInstanceId",c.gateway_instance_id},{"RoutingOwnerFencingToken",c.routing_owner_fencing_token},
        {"ReadKind",target.empty() ? "OwnSnapshot" : "InviteEligibility"},{"TargetUserId",target}};
    auto finish=[q=r.completed,g=p.state.generation,request=std::move(request)](NormalHttpResult response) mutable {
        q->push(g,GuildReadResult{std::move(request),std::move(response)});
    };
    auto guid=[](const std::string &id) {
        return common::is_guid_d(id) && id!="00000000-0000-0000-0000-000000000000" && id.find_first_of("ABCDEF")==id.npos;
    };
    if (!guild_valid_id(c.user_id) || !guild_valid_id(c.gateway_instance_id) || !guid(c.auth_session_id) ||
        !guid(c.consumer_claim_id) || c.session_epoch<=0 || c.consumer_epoch<=0 || c.routing_owner_fencing_token<=0 ||
        (!target.empty() && (!guild_valid_id(target) || target==c.user_id))) {
        finish({NormalHttpOutcome::invalid_input});
        return true;
    }
    r.http.post(target.empty() ? "/api/guild/own-snapshot" : "/api/guild/invite-eligibility",store_detail::serialize_envelope(body),p.clock.monotonic(),std::move(finish));
    return true;
}
struct GuildFrames {
    GuildState2BeginPacket begin;
    std::vector<GuildState2MemberPacket> members;
    GuildState2EndPacket end;
};
std::optional<GuildFrames> prepare_frames(Ports &p,const GatewaySession &s,
        const std::shared_ptr<const RemoteGuildSnapshot> &candidate,const std::string &source) {
    if (s.remote_guild_batch_sequence==INT64_MAX) return {};
    auto sequence=s.remote_guild_batch_sequence+1;
    const RemoteGuildSnapshot empty;
    const auto &state=candidate ? *candidate : empty;
    auto count=static_cast<int>(state.members.size());
    GuildFrames frames{{2,sequence,state.id,state.revision,state.name,state.master,count,source},{},
                       {2,sequence,state.id,state.revision,count,source}};
    int index=0;
    for (const auto &[user,order] : state.members) {
        PlayerPresence presence;
        bool online=try_get_presence_safe(p,user,p.clock.utc(),presence);
        frames.members.push_back({2,sequence,state.id,state.revision,index++,order,user,online ? presence.zone_name : "",online});
    }
    return frames;
}
bool send_frames(Ports &p,PeerKey peer,const GuildFrames &frames) {
    if (!p.send_control(peer,frames.begin)) return false;
    for (const auto &frame : frames.members) if (!p.send_control(peer,frame)) return false;
    return p.send_control(peer,frames.end);
}
}
bool complete_claim(Ports &p,const GuildInviteAcceptanceClaim &claim) {
    try { return stores(p).guild_invite_store->try_complete_acceptance(claim); }
    catch (...) { return false; }
}
void publish_guild(Ports &p,GuildRealtimeEnvelope e) {
    try {
        e.message_id=common::make_guid().value(); std::erase(e.message_id,'-'); e.source_gateway_id=p.config.gateway_id;
        stores(p).guild_realtime_bus->publish(std::move(e));
    } catch (...) {
        if (p.metrics) p.metrics->at("gateway_realtime_effect_failures_total").add(1,{"guild","exception"});
        std::fputs("[ERROR] Cross-gateway guild publish failed\n",stderr);
    }
}
void deliver_guild_invite(Ports &p,GatewaySession &s,const GuildInviteDelivery2Packet &packet) {
    GuildInviteRecord invite;
    if (current(p,s) && packet.protocol_version==2 && !packet.guild_name.empty() &&
        stores(p).guild_invite_store->try_get(s.user_id,p.clock.utc(),invite) &&
        invite.guild_id==packet.guild_id && invite.from_user_id==packet.from_user_id && invite.revision==packet.invite_revision)
        p.send_control(s.client_peer,packet);
}
void guild_events(Ports &p) {
    auto *r=guild_reads(p);
    if (!r) return;
    auto now=p.clock.utc();
    try {
        stores(p).guild_realtime_bus->drain(128,[&](const GuildRealtimeEnvelope &e) {
            auto key=std::pair{e.source_gateway_id,e.message_id};
            if (e.source_gateway_id==p.config.gateway_id || r->seen.contains(key)) return;
            if (e.kind==GuildRealtimeKind::guild_changed) {
                for (auto &s : p.state.sessions.entries_by_client())
                    if (current(p,s) && s.remote_guild_snapshot && s.remote_guild_snapshot->id==e.guild_id) start_read(p,*r,s);
            } else if (e.kind==GuildRealtimeKind::invite && !e.guild_name.empty()) {
                for (auto &s : p.state.sessions.entries_by_client()) {
                    if (s.user_id!=e.user_id) continue;
                    GuildInviteRecord invite;
                    if (current(p,s) && stores(p).guild_invite_store->try_get(s.user_id,now,invite) &&
                        invite.guild_id==e.guild_id && invite.from_user_id==e.from_user_id && invite.revision==e.revision) {
                        auto sec=std::chrono::ceil<std::chrono::seconds>(invite.expires_utc-now).count();
                        GuildInviteDelivery2Packet delivery;
                        delivery.protocol_version=2;
                        delivery.guild_id=invite.guild_id;
                        delivery.guild_name=e.guild_name;
                        delivery.from_user_id=invite.from_user_id;
                        delivery.invite_revision=invite.revision;
                        delivery.expires_in_sec=static_cast<int>(std::max<std::int64_t>(0,sec));
                        deliver_guild_invite(p,s,delivery);
                    }
                    break;
                }
            }
            r->seen.insert(key);
            r->seen_order.push_back(key);
            if (r->seen_order.size()>2048) { r->seen.erase(r->seen_order.front()); r->seen_order.pop_front(); }
        });
    } catch (...) {
        if (p.metrics) p.metrics->at("gateway_realtime_effect_failures_total").add(1,{"guild_drain","exception"});
        std::fputs("[ERROR] Realtime guild drain failed\n",stderr);
    }
}
void register_social_guild_events(Ports &p) {
    for (auto side : {SocketSide::client,SocketSide::zone})
        p.subscribe<GuildInviteRequest2Packet>(side,1,[&p](PacketSource src,const auto &packet) {
            auto *s=p.state.sessions.find_by_client(src.peer);
            if (s && guild_reads(p) && current(p,*s) && packet.protocol_version==2 &&
                !gameshared::is_null_or_whitespace(packet.target_user_id) && packet.target_user_id!=s->user_id)
                start_read(p,*guild_reads(p),*s,packet.target_user_id);
        });
    p.on(Stage::realtime,[&p]{guild_events(p);});
    for (auto side : {SocketSide::client,SocketSide::zone})
        p.subscribe<GuildDeclineInviteRequest2Packet>(side,1,[&p](PacketSource src,const auto &packet) {
            auto *s=p.state.sessions.find_by_client(src.peer);
            if (!guild_reads(p) || !s || !current(p,*s) || packet.protocol_version!=2 || packet.invite_revision<=0 ||
                gameshared::is_null_or_whitespace(packet.guild_id) || gameshared::is_null_or_whitespace(packet.from_user_id)) return;
            try { stores(p).guild_invite_store->try_remove_exact(s->user_id,packet.guild_id,packet.from_user_id,packet.invite_revision); }
            catch (...) {}
        });
}
bool begin_post_guild_read(Ports &p,GatewaySession &s,std::shared_ptr<const RemoteGuildPostCommand> post) {
    return start_read(p,*guild_reads(p),s,{},std::move(post));
}
void begin_admitted_guild_reads(Ports &p,GatewaySession &s) {
    if (auto *r=guild_reads(p)) {
        start_read(p,*r,s);
        if (current(p,s)) send_candidates(p,s,candidate_snapshot(p,*r));
    }
}
void drain_remote_guild_completions(Ports &p) {
    auto *r=guild_reads(p);
    if (!r) return;
    drain_guild_mutations(p);
    r->http.pump(p.clock.monotonic());
    r->completed->drain(p.state.generation,32,[&](GuildReadResult result) {
        auto &request=result.request;
        auto &s=*request.session;
        struct Release {
            GuildReads &reads;
            GuildMutations &mutations;
            GuildReadRequestState &request;
            ~Release() {
                auto &session=*request.session;
                if (request.post) {
                    mutations.reserved.erase(&session);
                    if (session.remote_guild_post_command==request.post) session.remote_guild_post_command.reset();
                } else reads.pending.erase(&session);
            }
        } release{*r,guild_mutations(p),request};
        auto matches=[&] {
            return p.state.sessions.find_by_client(request.peer)==&s && p.state.sessions.find_by_id(s.session_id)==&s &&
                s.client_peer==request.peer && s.remote_attempt_generation==request.attempt &&
                s.remote_guild_read_generation==request.read_generation && request.ownership>0 &&
                s.ownership_fencing_token==request.ownership && s.remote_guild_consumer && *s.remote_guild_consumer==request.consumer;
        };
        if (!matches()) return;
        auto fail=[&] { terminate_session(p,request.session); p.disconnect(request.peer); };
        if (result.response.outcome!=NormalHttpOutcome::response) { if (request.post) fail(); return; }
        auto candidate=s.remote_guild_snapshot;
        try {
            auto doc=parse_guild_reply(result.response.body);
            if (!request.target.empty()) {
                if (doc.at("Outcome").as_string()!="Changed" || doc.at("Recorded").as_bool() ||
                    !doc.at("OperationId").as_string().empty() || !doc.at("Members").as_array().empty() ||
                    !doc.at("Message").as_string().empty() || doc.at("MasterUserId").as_string()!=s.user_id ||
                    doc.at("Revision").as_int64()<=0) return;
                std::string id(doc.at("GuildId").as_string()), name(doc.at("GuildName").as_string());
                if (!guild_valid_id(id) || name.empty() || gameshared::trim(name)!=name ||
                    gameshared::utf16_length(name)>24 || name.size()>96) return;
                auto now=p.clock.utc();
                GuildInviteRecord invite;
                std::optional<GuildInviteRecord> replaced;
                if (!stores(p).guild_invite_store->try_issue(request.target,id,s.user_id,now+std::chrono::seconds(60),now,invite,replaced)) return;
                GuildRealtimeEnvelope e;
                e.kind=GuildRealtimeKind::invite; e.guild_id=id; e.guild_name=name; e.user_id=request.target;
                e.from_user_id=s.user_id; e.revision=invite.revision;
                publish_guild(p,std::move(e));
                for (auto &recipient : p.state.sessions.entries_by_client())
                    if (recipient.user_id==request.target) {
                        deliver_guild_invite(p,recipient,GuildInviteDelivery2Packet{2,id,name,s.user_id,invite.revision,60});
                        break;
                    }
                return;
            }
            if (!decode_guild_read(doc,s.user_id,candidate)) { if (request.post) fail(); return; }
        } catch (const std::exception &) { if (request.post) fail(); return; }
        if (!request.post) s.remote_guild_snapshot=candidate;
        auto frames=prepare_frames(p,s,candidate,request.post ? request.post->terminal.operation_id : "");
        if (!frames || (request.post && ((request.post->claim && !complete_claim(p,*request.post->claim)) || !matches()))) {
            fail(); return;
        }
        s.remote_guild_snapshot=candidate;
        ++s.remote_guild_batch_sequence;
        if (!send_frames(p,s.client_peer,*frames)) { fail(); return; }
        if (request.post) {
            const auto &terminal=request.post->terminal;
            GuildRealtimeEnvelope e;
            e.kind=GuildRealtimeKind::guild_changed; e.guild_id=terminal.guild_id; e.revision=terminal.revision;
            publish_guild(p,std::move(e));
            std::optional<GuildCandidatePresenceCache::Snapshot> snapshot;
            for (auto &recipient : p.state.sessions.entries_by_client()) {
                if (!current(p,recipient)) continue;
                if (!snapshot) snapshot=candidate_snapshot(p,*r);
                send_candidates(p,recipient,*snapshot);
            }
            if (!p.send_control(request.peer,terminal)) fail();
        }
    });
}
} // namespace seamless::gateway
