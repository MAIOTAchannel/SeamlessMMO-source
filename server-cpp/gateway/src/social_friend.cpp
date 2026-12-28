#include <seamless/gateway/stores_realtime.hpp>
#include <seamless/gateway/social_friend.hpp>
#include <seamless/gateway/social_guild_wire.hpp>
#include <seamless/gateway/session.hpp>
namespace seamless::gateway {
using namespace netpacket::packets;
namespace {
bool one_of(std::string_view value,std::initializer_list<std::string_view> allowed) {
    return std::ranges::find(allowed,value)!=allowed.end();
}
bool guid(std::string_view s) {
    return common::is_guid_d(s) && s!="00000000-0000-0000-0000-000000000000" &&
        s.find_first_of("ABCDEF")==std::string_view::npos;
}
bool valid_tuple(const RemoteFriendConsumer &c) {
    return guild_valid_id(c.user_id) && c.session_epoch>0 && c.consumer_epoch>0 && c.routing_owner_fencing_token>0 &&
        guid(c.auth_session_id) && guid(c.consumer_claim_id) && guild_valid_id(c.gateway_instance_id);
}
std::string field(const boost::json::object &o,const char *key) {
    auto *v=o.if_contains(key);
    return v ? std::string(v->as_string()) : std::string{};
}
std::int64_t number(const boost::json::object &o,const char *key) {
    auto *v=o.if_contains(key);
    return v ? v->as_int64() : 0;
}
FriendPair pair_of(const boost::json::object &o) {
    return {field(o,"UserId"),field(o,"OtherUserId"),field(o,"State"),field(o,"RequesterUserId"),number(o,"Revision")};
}
bool valid_pair(const FriendPair &p,const std::string &user) {
    return p.user==user && guild_valid_id(p.other) && p.other!=user && p.revision>0 &&
        one_of(p.state,{"Pending","Friends",""}) && (p.state.empty() ? p.requester.empty() : guild_valid_id(p.requester));
}
std::shared_ptr<const FriendSnapshot> decode_snapshot(const boost::json::object &o,const std::string &user) {
    auto snapshot=std::make_shared<FriendSnapshot>();
    snapshot->revision=number(o,"Revision");
    if (snapshot->revision<0) return {};
    std::set<std::string> others;
    std::size_t bucket=0;
    for (const auto *key : {"Friends","Incoming","Outgoing"}) {
        if (auto *v=o.if_contains(key)) {
            const auto &list=v->as_array();
            if (list.size()>100) return {};
            for (const auto &entry : list) {
                auto pair=pair_of(entry.as_object());
                if (!valid_pair(pair,user) || !others.insert(pair.other).second ||
                    pair.state!=(bucket==0 ? "Friends" : "Pending") ||
                    (pair.requester!=user && pair.requester!=pair.other) ||
                    (bucket==1 && pair.requester!=pair.other) || (bucket==2 && pair.requester!=user)) return {};
                snapshot->buckets[bucket].push_back(std::move(pair));
            }
        }
        ++bucket;
    }
    return snapshot;
}
FriendReply decode(const NormalHttpResult &http,const FriendOperation &op,bool read) {
    const std::string id=read ? "" : op.command->operation_id;
    FriendReply failure;
    failure.operation=id;
    failure.outcome="Unavailable";
    if (http.outcome!=NormalHttpOutcome::response) {
        if (http.outcome==NormalHttpOutcome::cancelled) failure.outcome="Canceled";
        if (http.outcome==NormalHttpOutcome::busy) failure.outcome="Busy";
        if (http.outcome==NormalHttpOutcome::invalid_input) failure.outcome="InvalidInput";
        return failure;
    }
    try {
        auto doc=boost::json::parse(http.body);
        auto &o=doc.as_object();
        FriendReply reply;
        reply.outcome=field(o,"Outcome");
        reply.operation=field(o,"OperationId");
        reply.message=field(o,"Message");
        if (o.contains("Recorded")) reply.recorded=o.at("Recorded").as_bool();
        if (reply.operation!=id || gameshared::utf16_length(reply.message)>1024) return failure;
        bool has_snapshot=o.contains("Snapshot") && !o.at("Snapshot").is_null();
        bool has_pair=o.contains("Pair") && !o.at("Pair").is_null();
        if (read) {
            if (has_pair || reply.recorded) return failure;
            if (reply.outcome=="Ok" && has_snapshot) {
                reply.snapshot=decode_snapshot(o.at("Snapshot").as_object(),op.consumer.user_id);
                return reply.snapshot ? reply : failure;
            }
            return !has_snapshot && one_of(reply.outcome,{"Busy","Unavailable","ConsumerSuperseded","InvalidInput"}) ? reply : failure;
        }
        if (has_snapshot) return failure;
        if (one_of(reply.outcome,{"Changed","InvalidState","InvalidTarget","NotRequester","NotRecipient","RevisionMismatch","LimitExceeded"})) {
            if (!reply.recorded || has_pair!=(reply.outcome=="Changed")) return failure;
            if (has_pair) {
                reply.pair=pair_of(o.at("Pair").as_object());
                if (!valid_pair(*reply.pair,op.consumer.user_id)) return failure;
            }
            return reply;
        }
        return !reply.recorded && !has_pair && one_of(reply.outcome,{"Busy","Unavailable","ConsumerSuperseded","IdempotencyConflict","InvalidInput"})
            ? reply : failure;
    } catch (const std::exception &) { return failure; }
}
void post(Ports &p,FriendRuntime &r,const FriendOperation &op,bool read) {
    const auto &c=op.consumer;
    boost::json::object body{{"ProtocolVersion",1},{"UserId",c.user_id},{"SessionEpoch",c.session_epoch},
        {"AuthSessionId",c.auth_session_id},{"ConsumerEpoch",c.consumer_epoch},{"ConsumerClaimId",c.consumer_claim_id},
        {"GatewayInstanceId",c.gateway_instance_id},{"RoutingOwnerFencingToken",c.routing_owner_fencing_token}};
    auto read_body=store_detail::serialize_envelope(body);
    if (!read) {
        body.emplace("OperationId",op.command->operation_id);
        body.emplace("Operation",op.command->operation);
        body.emplace("TargetUserId",op.command->target_user_id);
        body.emplace("ExpectedPairRevision",op.command->expected_pair_revision);
    }
    auto finish=[q=r.completed,g=p.state.generation,op,read,http=r.http,read_body](NormalHttpResult response) {
        auto reply=decode(response,op,read);
        if (read || !reply.recorded) {
            q->push(g,FriendResult{op,std::move(reply),{}});
            return;
        }
        http.post("/api/friends/read",read_body,std::chrono::steady_clock::now(),
            [q,g,op,reply=std::move(reply)](NormalHttpResult result) mutable {
                q->push(g,FriendResult{op,std::move(reply),decode(result,op,true).snapshot});
            });
    };
    if (read && !valid_tuple(c)) {
        finish({NormalHttpOutcome::invalid_input});
        return;
    }
    r.http.post(read ? "/api/friends/read" : "/api/friends/command",store_detail::serialize_envelope(body),p.clock.monotonic(),std::move(finish));
}
bool accepted(Ports &p,const GatewaySession &s) {
    return friend_runtime(p) && s.remote_friend_consumer && s.zone_peer &&
        p.state.sessions.find_by_id(s.session_id)==&s && p.state.sessions.find_by_client(s.client_peer)==&s;
}
void begin(Ports &p,GatewaySession &s,std::optional<FriendRequestPacket> command) {
    auto &r=*friend_runtime(p);
    if (r.pending.contains(&s) || r.pending.size()>=32) return;
    FriendOperation op{p.state.sessions.retain_by_client(s.client_peer),s.client_peer,*s.remote_friend_consumer,
                       s.remote_attempt_generation,s.ownership_fencing_token,std::move(command)};
    r.pending.emplace(&s,op);
    post(p,r,op,!op.command);
}
bool snapshot_frames(Ports &p,GatewaySession &s,const FriendSnapshot &snapshot) {
    if (s.remote_friend_batch_sequence==INT64_MAX) return false;
    auto sequence=s.remote_friend_batch_sequence+1;
    std::array<int,3> counts{};
    for (std::size_t i=0;i<3;++i) counts[i]=static_cast<int>(snapshot.buckets[i].size());
    if (!p.send_control(s.client_peer,FriendSnapshotBeginPacket{1,sequence,snapshot.revision,counts[0],counts[1],counts[2]})) return false;
    for (int bucket=0;bucket<3;++bucket) {
        int index=0;
        for (const auto &entry : snapshot.buckets[bucket]) {
            PlayerPresence presence;
            bool online=try_get_presence_safe(p,entry.other,p.clock.utc(),presence);
            if (!p.send_control(s.client_peer,FriendSnapshotEntryPacket{1,sequence,snapshot.revision,bucket,index++,entry.other,
                entry.state,entry.requester,entry.revision,online ? presence.zone_name : "",online})) return false;
        }
    }
    if (!p.send_control(s.client_peer,FriendSnapshotEndPacket{1,sequence,snapshot.revision,counts[0],counts[1],counts[2]})) return false;
    s.remote_friend_batch_sequence=sequence;
    return true;
}
void fail_closed(Ports &p,GatewaySession &s) {
    auto peer=s.client_peer;
    terminate_session(p,p.state.sessions.retain_by_client(peer));
    p.disconnect(peer);
}
} // namespace
void send_friend_candidates(Ports &p,GatewaySession &s) {
    if (s.remote_friend_batch_sequence==INT64_MAX) return;
    std::set<std::string> excluded{s.user_id};
    if (s.remote_friend_snapshot)
        for (const auto &bucket : s.remote_friend_snapshot->buckets)
            for (const auto &pair : bucket) excluded.insert(pair.other);
    auto online=list_live_presence_safe(p,p.clock.utc());
    std::erase_if(online,[&](const auto &item){return is_normal_disconnect_user_pending(p,item.user_id);});
    auto now=p.clock.utc();
    std::vector<PlayerPresence> matches;
    std::set<std::string> visited;
    for (bool party : {true,false}) {
        int count=0;
        for (const auto &entry : online) {
            if (entry.user_id==s.user_id) continue;
            std::optional<std::string> group;
            if (party ? stores(p).party_store->try_get_party_id_by_user(entry.user_id,group)
                      : stores(p).guild_store->try_get_guild_id_by_user(entry.user_id,group)) continue;
            PlayerPresence presence;
            if (visited.insert(entry.user_id).second && !excluded.contains(entry.user_id) &&
                try_get_presence_safe(p,entry.user_id,now,presence)) matches.push_back(std::move(presence));
            if (++count==8) break;
        }
    }
    std::stable_sort(matches.begin(),matches.end(),[](const auto &a,const auto &b){
        return gameshared::compare_ordinal(a.user_id,b.user_id)<0;
    });
    if (matches.size()>8) matches.resize(8);
    auto seq=s.remote_friend_batch_sequence+1;
    auto count=static_cast<int>(matches.size());
    bool sent=p.send_control(s.client_peer,FriendCandidateBeginPacket{1,seq,count});
    for (int i=0;sent && i<count;++i) {
        auto &entry=matches[i];
        sent=p.send_control(s.client_peer,FriendCandidatePacket{1,seq,i,entry.user_id,entry.zone_name,true});
    }
    if (sent && p.send_control(s.client_peer,FriendCandidateEndPacket{1,seq,count})) s.remote_friend_batch_sequence=seq;
    else fail_closed(p,s);
}
void register_social_friend(Ports &p) {
    for (auto side : {SocketSide::client,SocketSide::zone}) {
        p.subscribe<FriendRequestPacket>(side,1,[&p](PacketSource src,const FriendRequestPacket &cmd) {
            auto *s=p.state.sessions.find_by_client(src.peer);
            if (!s || !accepted(p,*s)) return;
            if (cmd.protocol_version!=1 || !valid_tuple(*s->remote_friend_consumer) || !guid(cmd.operation_id) ||
                !one_of(cmd.operation,{"Request","Accept","Reject","Cancel","Remove"}) || !guild_valid_id(cmd.target_user_id) ||
                cmd.target_user_id==s->user_id || (cmd.operation=="Request" ? cmd.expected_pair_revision!=0 : cmd.expected_pair_revision<=0)) {
                p.send_control(src.peer,FriendOperationResultPacket{1,cmd.operation_id,cmd.operation,"InvalidInput",false,0,{}});
                return;
            }
            begin(p,*s,cmd);
        });
        p.subscribe<FriendSnapshotRequestPacket>(side,1,[&p](PacketSource src,const auto &request) {
            auto *s=p.state.sessions.find_by_client(src.peer);
            if (request.protocol_version==1 && s && accepted(p,*s)) begin(p,*s,{});
        });
        p.subscribe<FriendCandidateRequestPacket>(side,1,[&p](PacketSource src,const auto &request) {
            auto *s=p.state.sessions.find_by_client(src.peer);
            if (request.protocol_version==1 && s && accepted(p,*s)) send_friend_candidates(p,*s);
        });
    }
}
void drain_remote_friend_completions(Ports &p) {
    auto *r=friend_runtime(p);
    if (!r) return;
    r->http.pump(p.clock.monotonic());
    r->completed->drain(p.state.generation,32,[&](FriendResult item) {
        auto &op=item.request;
        auto &s=*op.session;
        auto reply=std::move(item.reply);
        auto snapshot=op.command ? item.post_snapshot : reply.snapshot;
        r->pending.erase(&s);
        if (p.state.sessions.find_by_client(op.peer)!=&s || s.client_peer!=op.peer ||
            p.state.sessions.find_by_id(s.session_id)!=&s || op.attempt!=s.remote_attempt_generation ||
            op.ownership<=0 || op.ownership!=s.ownership_fencing_token ||
            !s.remote_friend_consumer || *s.remote_friend_consumer!=op.consumer) return;
        if (snapshot) {
            s.remote_friend_snapshot=snapshot;
            if (!snapshot_frames(p,s,*snapshot)) { fail_closed(p,s); return; }
        } else if (op.command && reply.recorded) return;
        if (!op.command) {
            if (!snapshot) p.send_control(op.peer,FriendOperationResultPacket{1,{},"OwnSnapshot",reply.outcome,false,0,{}});
            return;
        }
        if (!reply.recorded && one_of(reply.outcome,{"Busy","Unavailable","Canceled"})) return;
        p.send_control(op.peer,FriendOperationResultPacket{1,op.command->operation_id,op.command->operation,reply.outcome,
            reply.recorded,reply.pair ? reply.pair->revision : 0,reply.message});
    });
}
} // namespace seamless::gateway
