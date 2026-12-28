#include <seamless/gateway/recovery_replacement_diagnostics.hpp>
#include <list>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/placement.hpp>
#include <iostream>
#include <cstdlib>
#include <seamless/gameshared/starter_town.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/dotnet_text.hpp>
#include <seamless/gateway/progress_refresh.hpp>
#include <seamless/gateway/progress_recorded.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/progress_command.hpp>
#include <seamless/gateway/progress_http.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <tuple>
#include <unordered_map>

namespace seamless::gateway {
using namespace netpacket::packets;
bool matches_gather_zone(const ZoneConnection &zone, std::string_view id, std::string_view name,
                         std::int64_t generation) {
    return zone.zone_manager_id == id && zone.zone_name == name && zone.zone_generation == generation;
}
ProgressTerminalPacket gather_refresh_busy_hint(const gameshared::NormalProgressCommand &c) {
    return {2, "Gather", "Busy", false, c.command_epoch, c.sequence, c.sequence,
            c.expected_progress_revision, "GatherRefreshRetry:" + c.gather_node_id};
}
namespace {
template<class Tuple> auto commit_tuple(Tuple &s) {
    return std::tie(s.session_id, s.user_id, s.auth_session_id, s.session_epoch, s.consumer_epoch,
                    s.consumer_claim_id, s.gateway_instance_id, s.routing_owner_fencing_token, s.placement_id,
                    s.zone_id, s.zone_name, s.zone_generation, s.admission_attempt_id, s.admission_purpose, s.transfer_id);
}
template<class Packet>
bool send_control(Ports &p, const ActiveAdmissionSnapshot &current, const Packet &packet) {
    auto *zone = p.state.zones.find_by_manager(current.zone_id);
    if (!zone || !is_current_zone_registration(p, *zone) ||
        !matches_gather_zone(*zone, current.zone_id, current.zone_name, current.zone_generation))
        return false;
    if constexpr (std::is_same_v<Packet, ZoneGatherPermitRequest2Packet>) {
        const auto *session = p.state.sessions.find_by_id(current.session_id);
        if (!session || session->zone_peer != zone->peer || !p.current_active_admission)
            return false;
        auto actual = p.current_active_admission(*session, *zone);
        if (!actual || commit_tuple(*actual) != commit_tuple(current))
            return false;
    }
    try {
        auto queued = p.reliable_queue(zone->peer, 1, true);
        if (!queued || *queued >= 64)
            return false;
    } catch (...) { return false; }
    return p.send_control(zone->peer, packet);
}
}
bool send_gather_control(Ports &p, const ActiveAdmissionSnapshot &s, const ZoneGatherPermitRequest2Packet &packet) {
    return send_control(p, s, packet);
}
bool send_gather_control(Ports &p, const ActiveAdmissionSnapshot &s, const ZoneGatherPermitRelease2Packet &packet) {
    return send_control(p, s, packet);
}
}

namespace seamless::gateway {
struct GatherEntry {
    enum class Phase { grant, executing, retry, release, candidate, projection };
    ActiveAdmissionSnapshot placement;
    RemoteProgressConsumer consumer;
    gameshared::NormalProgressCommand command;
    std::string frozen_body, command_hash, permit_id;
    std::int32_t transfer_sequence;
    std::shared_ptr<void> fence;
    std::chrono::steady_clock::time_point next_control;
    unsigned retry{};
    Phase phase{Phase::grant};
    std::future<NormalCommandReply> response{};
    NormalCommandReply candidate{};
    std::optional<RemoteProgressConsumer> replacement{}, replay_owner{};
    std::future<RecordedProgressReply> replay{};
    bool replay_pending{}, release_acknowledged{};
    std::optional<std::weak_ptr<void>> retired_drain{};
    std::uint64_t projection_token{};
};
struct NormalRetirement {
    using Phase=NormalRetirementPhase;
    Phase phase{Phase::draining};
    ActiveAdmissionSnapshot source;
    ReplacementAuthority authority;
    std::optional<ReplacementIncoming> incoming;
    std::shared_ptr<GatewaySession> source_reference;
    std::shared_ptr<void> drain;
    std::string id;
    std::optional<RemoteProgressConsumer> staged;
    std::optional<RemotePlacementAttempt> close;
    std::shared_ptr<RetiredPlacementProof> placement_proof;
    std::int64_t final_sequence{-1};
    std::string receipt;
    std::chrono::steady_clock::time_point next{}, last_progress{};
    bool sent{}; // The current phase's request has gone out at least once.
    unsigned retry{}, close_retry{};
    void advanced(Ports &p) { last_progress=p.clock.monotonic(); }
    void advance(Ports &p,Phase value) { phase=value;sent=false;advanced(p); }
    bool event_retired{}, detached{}, confirmed{}, confirm_pending{}, retirement_applied{};
    std::optional<std::weak_ptr<GatherEntry>> retired_candidate{};
    bool gather_completed{}, gather_moved{};
    std::string pending_receipt;
    std::string applied_id;
    std::weak_ptr<void> successor;
    ReplacementStallDiagnostic diagnostic;
};
struct AppliedAcknowledgment {
    ReplacementAuthority authority;
    ZoneNormalRetirementAppliedReceipt2Packet receipt;
};
class RecoveryRuntime {
  public:
    NormalProgressHttp &http;
    AdmissionLedger ledger;
    OrderedIndex<std::string,std::shared_ptr<NormalRetirement>> replacements;
    OrderedIndex<std::string,std::shared_ptr<NormalRetirement>> confirmed;
    std::list<AppliedAcknowledgment> applied_receipts;
    GatherFenceFactory acquire_fence;
    GatherFenceVerifier verify_fence;
    OrderedIndex<std::string, std::shared_ptr<GatherEntry>> permits;
    std::size_t cursor{}, replacement_cursor{}, confirmed_cursor{};
    bool confirmed_first{};
    std::list<std::string> confirmed_order;
    RecoveryRuntime(NormalProgressHttp &client, GatherFenceFactory acquire) : http(client), acquire_fence(std::move(acquire)) {}
};
AdmissionLedger *admission_ledger(Ports &ports) { return ports.recovery ? &ports.recovery->ledger : nullptr; }
NormalProgressHttp *recovery_progress_http(Ports &p) {return p.recovery ? &p.recovery->http : nullptr;}
void create_progress_gather_permits(Ports &ports, NormalProgressHttp &http, ProgressRuntime &progress) {
    create_gather_permits(ports, http, [&progress](const RemoteProgressConsumer &consumer, std::int64_t epoch,
                                                   std::int64_t seq, std::string_view hash, bool &busy) {
        return acquire_progress_gather_fence(progress, consumer, epoch, seq, hash, busy);
    },[&progress](const auto &current,const auto &lease){return has_progress_gather_fence(progress,current,lease);});
}
void create_gather_permits(Ports &ports, NormalProgressHttp &http, GatherFenceFactory acquire, GatherFenceVerifier verify) {
    if (ports.config.max_placements <= 0 || ports.config.max_zones <= 0 ||
        ports.config.max_placements > std::numeric_limits<int>::max() / ports.config.max_zones)
        throw std::invalid_argument("Invalid gather permit capacity");
    ports.recovery = std::make_shared<RecoveryRuntime>(http, std::move(acquire));
    ports.recovery->verify_fence=std::move(verify);
}
void dispose_progress_gather_permits(Ports &ports) noexcept { ports.recovery.reset(); }
namespace {
bool gather_diagnostics_enabled() {
    auto enabled=std::getenv("STARTERTOWN_GAMEPLAY_ENABLED");
    auto diagnostics=std::getenv("STARTERTOWN_GAMEPLAY_DIAGNOSTICS");
    return enabled && diagnostics && gameshared::starter_town_enabled(enabled) &&
           gameshared::equals_ordinal_ignore_case(diagnostics,"true");
}
void execute_gather(Ports &ports, GatherEntry &entry) {
    if(!ports.recovery->verify_fence(entry.consumer,entry.fence)) return;
    auto reply = std::make_shared<std::promise<NormalCommandReply>>();
    entry.response = reply->get_future();
    entry.phase = GatherEntry::Phase::executing;
    ports.recovery->http.post("/api/progress/normal/command", entry.frozen_body, {}, ports.clock.monotonic(),
        [reply, command=entry.command, consumer=entry.consumer](NormalHttpResult result) {
            NormalCommandReply value;
            if (result.outcome == NormalHttpOutcome::response)
                value = decode_normal_command(result.body, command, consumer, 0, {}, false);
            else if (result.outcome == NormalHttpOutcome::invalid_input)
                value.outcome = "InvalidInput";
            reply->set_value(std::move(value));
        });
}
void schedule_gather(Ports &ports, GatherEntry &entry) {
    auto delay = std::chrono::milliseconds(std::min(2000u,100u << entry.retry));
    entry.retry = std::min(5u, entry.retry + 1);
    const auto now = ports.clock.monotonic();
    const auto limit = std::chrono::steady_clock::time_point::max();
    entry.next_control = now > limit-delay ? limit : now+delay;
}
template<class Packet> void receive_gather(Ports &ports, PacketSource src, const Packet &packet) {
    auto *zone = ports.state.zones.find_by_peer(src.peer);
    if (!ports.recovery || !zone || !is_current_zone_registration(ports,*zone) ||
        !matches_gather_zone(*zone,packet.zone_id,packet.zone_name,packet.zone_generation)) return;
    auto e = ports.recovery->permits.get(packet.user_id);
    if (!e || !gameshared::valid_gateway_control_packet(packet) || commit_tuple(packet) != commit_tuple(e->placement) ||
        packet.permit_id != e->permit_id || packet.command_epoch != e->command.command_epoch ||
        packet.sequence != e->command.sequence || packet.operation != "Gather" ||
        packet.command_input_hash != e->command_hash ||
        packet.frozen_request_byte_count != static_cast<std::int32_t>(e->frozen_body.size())) return;
    if constexpr (std::is_same_v<Packet,ZoneGatherPermitGrant2Packet>) {
        if (e->phase == GatherEntry::Phase::grant) execute_gather(ports,*e);
    } else if (e->phase == GatherEntry::Phase::release) {
        e->release_acknowledged=true;
        e->phase = GatherEntry::Phase::candidate;
    }
}
}
void register_gather_handlers(Ports &ports) {
    for (auto side : {SocketSide::zone, SocketSide::client}) {
        ports.subscribe<ZoneGatherPermitGrant2Packet>(side,1,[&ports](auto src,const auto &p){receive_gather(ports,src,p);});
        ports.subscribe<ZoneGatherPermitReleaseReceipt2Packet>(side,1,[&ports](auto src,const auto &p){receive_gather(ports,src,p);accept_recovered_gather_receipt(ports,src.peer,p);});
    }
}
bool process_gather_replay(Ports &, GatherEntry &);
void pump_gather_requests(Ports &ports) {
    if (!ports.recovery || !ports.recovery->permits.size()) return;
    auto &r = *ports.recovery;
    std::vector<std::shared_ptr<GatherEntry>> ordered;
    for (const auto &[user, entry] : r.permits) ordered.push_back(entry);
    auto start = r.cursor % ordered.size();
    r.cursor = (start + 1) % ordered.size();
    for (std::size_t i = 0; i < ordered.size(); ++i) {
        auto &entry = *ordered[(i + start) % ordered.size()];
        using Phase = GatherEntry::Phase;
        if (process_gather_replay(ports,entry)) continue;
        if (entry.phase == Phase::executing) {
            if (entry.response.wait_for(std::chrono::seconds(0)) != std::future_status::ready) continue;
            bool transport_exception=false;
            NormalCommandReply response;
            try {response=entry.response.get();} catch(const std::exception &) {transport_exception=true;}
            if(gather_diagnostics_enabled()) {
                std::cout<<"[ST-GATHER-HTTP] transportException="<<(transport_exception?"True":"False")<<" outcome="<<response.outcome
                    <<" recorded="<<(response.recorded?"True":"False")<<" epoch="<<entry.command.command_epoch
                    <<" seq="<<entry.command.sequence<<" next="<<response.next_sequence<<"\n";
            }
            const auto &outcome = response.outcome;
            if (response.recorded || outcome == "InvalidInput" || outcome == "SequenceOutOfOrder" ||
                outcome == "IdempotencyConflict" || outcome == "CommandEpochExpired" ||
                outcome == "SessionExpired" || outcome == "ConsumerSuperseded") {
                entry.candidate = std::move(response);
                entry.phase = Phase::release;
                entry.retry = 0;
                entry.next_control = ports.clock.monotonic();
            } else {
                entry.phase = Phase::retry;
                schedule_gather(ports,entry);
            }
            continue;
        }
        if (entry.phase == Phase::candidate || entry.phase == Phase::projection) continue;
        if (ports.clock.monotonic() < entry.next_control) continue;
        if(entry.phase==Phase::grant && !r.verify_fence(entry.consumer,entry.fence)) continue;
        if (entry.phase == Phase::retry) { execute_gather(ports,entry); continue; }
        const auto &s = entry.placement;
        ZoneGatherPermitRequest2Packet packet{2,s.session_id,s.user_id,s.auth_session_id,s.session_epoch,
            s.consumer_epoch,s.consumer_claim_id,s.gateway_instance_id,s.routing_owner_fencing_token,
            s.placement_id,s.zone_id,s.zone_name,s.zone_generation,s.admission_attempt_id,s.admission_purpose,
            s.transfer_id,entry.permit_id,entry.command.command_epoch,entry.command.sequence,"Gather",
            entry.command_hash,static_cast<std::int32_t>(entry.frozen_body.size()),entry.command.gather_node_id,
            entry.transfer_sequence};
        if (entry.phase == Phase::release) {
            ZoneGatherPermitRelease2Packet release{2,s.session_id,s.user_id,s.auth_session_id,s.session_epoch,
                s.consumer_epoch,s.consumer_claim_id,s.gateway_instance_id,s.routing_owner_fencing_token,
                s.placement_id,s.zone_id,s.zone_name,s.zone_generation,s.admission_attempt_id,s.admission_purpose,
                s.transfer_id,entry.permit_id,entry.command.command_epoch,entry.command.sequence,"Gather",
                entry.command_hash,static_cast<std::int32_t>(entry.frozen_body.size())};
            send_gather_control(ports,s,release);
        } else send_gather_control(ports,s,packet);
        schedule_gather(ports,entry);
    }
}
namespace {
bool valid_admission(const ActiveAdmissionSnapshot &s) {
    ZoneAdmissionCommitted2Packet packet;
    packet.protocol_version=2;
    std::tie(packet.session_id,packet.user_id,packet.auth_session_id,packet.session_epoch,packet.consumer_epoch,packet.consumer_claim_id,packet.gateway_instance_id,packet.routing_owner_fencing_token,packet.placement_id,packet.zone_id,packet.zone_name,packet.zone_generation,packet.admission_attempt_id,packet.admission_purpose,packet.transfer_id)=commit_tuple(s);
    return gameshared::valid_gateway_control_packet(packet);
}
}
GatherPermitBeginResult begin_gather_permit(Ports &ports, const ActiveAdmissionSnapshot &s,
                                           const gameshared::NormalProgressCommand &cmd, std::int32_t sequence) {
    using Result = GatherPermitBeginResult;
    auto trace=[&](Result result,std::string_view outcome) {
        if(gather_diagnostics_enabled()) {
            auto node=gameshared::utf16_prefix(cmd.gather_node_id,96);
            std::ranges::replace(node,'\r','_');std::ranges::replace(node,'\n','_');
            std::cout<<"[ST-GATHER-FLOW] session="<<s.session_id<<" epoch="<<cmd.command_epoch<<" seq="
                <<cmd.sequence<<" node="<<node<<" stage=begin outcome="<<outcome<<"\n";
        }
        return result;
    };
    if (!ports.recovery || !valid_admission(s) || cmd.operation != "Gather" || sequence < 0 || !valid_progress_command(cmd))
        return trace(Result::rejected,"invalid-entry");
    auto &runtime = *ports.recovery;
    RemoteProgressConsumer consumer{s.user_id,s.auth_session_id,s.session_epoch,s.consumer_epoch,s.consumer_claim_id,
                                    s.gateway_instance_id,s.routing_owner_fencing_token};
    auto hash = gameshared::normal_progress_command_hash(cmd);
    auto body = normal_command_body(consumer, frozen_command_json(cmd));
    if (!hash || body.empty() || body.size() > 4096) return trace(Result::rejected,"freeze-rejected"); // NormalProgressClient.TryPrepareFrozen
    if(runtime.replacements.get(s.user_id)) return trace(Result::rejected,"replacement-drain");
    if (auto entry = runtime.permits.get(s.user_id)) {
        bool same = entry->consumer == consumer && entry->command.command_epoch == cmd.command_epoch &&
                    entry->command.sequence == cmd.sequence && entry->command_hash == *hash && entry->transfer_sequence == sequence;
        return same ? trace(Result::coalesced,"coalesced") : trace(Result::rejected,"existing-conflict");
    }
    if (runtime.permits.size() >= static_cast<std::size_t>(ports.config.max_placements * ports.config.max_zones))
        return trace(Result::rejected,"capacity");
    int in_zone = 0;
    for (const auto &[user, entry] : runtime.permits)
        if (entry->placement.zone_id == s.zone_id && ++in_zone >= ports.config.max_placements)
            return trace(Result::rejected,"capacity");
    bool refresh_busy = false;
    auto fence = runtime.acquire_fence(consumer, cmd.command_epoch, cmd.sequence, *hash, refresh_busy);
    if (!fence) return refresh_busy ? trace(Result::refresh_busy,"refresh-busy") : trace(Result::rejected,"fence-rejected");
    auto id = common::make_guid();
    if (!id) return Result::rejected;
    runtime.permits.set(s.user_id, std::make_shared<GatherEntry>(GatherEntry{s,consumer,cmd,std::move(body),*hash,*id,
                                                                            sequence,std::move(fence),ports.clock.monotonic()}));
    return trace(Result::started,"started");
}
}
namespace seamless::gateway {
namespace {
ProgressTerminalPacket gather_terminal(const GatherEntry &entry) {
    const auto &r=entry.candidate;
    return {2,"Gather",r.outcome,r.recorded,r.command_epoch ? r.command_epoch : entry.command.command_epoch,
        entry.command.sequence,r.next_sequence,r.progress_revision,r.message};
}
}
void finish_retired_gather_projection(Ports &,GatewaySession &);
static void project_gather_candidate(Ports &p,GatewaySession &s,bool retired) {
        auto e=p.recovery->permits.get(s.user_id);
        if(!e || e->phase!=GatherEntry::Phase::candidate || is_normal_disconnect_pending(p,s) ||
           !s.remote_progress_consumer || *s.remote_progress_consumer!=e->replacement.value_or(e->consumer)) return;
        if(retired!=e->retired_drain.has_value() || (!retired && p.recovery->replacements.get(s.user_id))) return;
        if(!p.recovery->verify_fence(*s.remote_progress_consumer,e->fence)) return;
        auto terminal=gather_terminal(*e);
        if(e->candidate.outcome=="NotRecorded") {
            terminal.outcome="ConsumerSuperseded";
            auto revision=s.remote_progress_snapshot ? s.remote_progress_snapshot->fields.if_contains("ProgressRevision") : nullptr;
            terminal.progress_revision=revision ? revision->as_int64() : 0;
        }
        if(!e->candidate.recorded) {
            if(p.send_control(s.client_peer,terminal)) {
                p.recovery->permits.erase(s.user_id);
                if(retired) finish_retired_gather_projection(p,s);
            }
            return;
        }
        e->phase=GatherEntry::Phase::projection;
        const auto claim_token=++e->projection_token;
        const auto claimed_consumer=*s.remote_progress_consumer;
        ProgressRefreshContext context;
        context.gather_fence=e->fence;
        context.replacement_drain=e->retired_drain;
        auto current=[&p,e,claim_token,claimed_consumer] {
            ActiveAdmissionSnapshot actual;
            return p.recovery && p.recovery->permits.get(e->consumer.user_id)==e &&
                e->phase==GatherEntry::Phase::projection && e->projection_token==claim_token &&
                e->replacement.value_or(e->consumer)==claimed_consumer && p.recovery->verify_fence(claimed_consumer,e->fence) &&
                (e->retired_drain ? (!e->retired_drain->expired() && p.progress &&
                    has_progress_replacement_drain(*p.progress,e->consumer.user_id,e->retired_drain->lock())) :
                    (try_get_unique_active_admission_by_user(p,e->consumer.user_id,actual) && commit_tuple(actual)==commit_tuple(e->placement)));
        };
        context.source_current=current;
        context.stage=[terminal](Ports &ports,GatewaySession &session,const PlayerSnapshot &snapshot) {
            return prepare_gather_projection(ports,session,snapshot,terminal);
        };
        context.after_projection=[&p,e,current,retired](GatewaySession &session) {
            if(!current() || e->candidate.command_epoch!=e->command.command_epoch || e->candidate.next_sequence<=e->command.sequence) return false;
            if(!retired || (session.remote_command_epoch==e->candidate.command_epoch && e->candidate.next_sequence>session.remote_next_sequence)) {
                session.remote_command_epoch=e->candidate.command_epoch;session.remote_next_sequence=e->candidate.next_sequence;
            }
            p.recovery->permits.erase(e->consumer.user_id);
            if(retired) finish_retired_gather_projection(p,session);
            return true;
        };
        context.target_lost=[e,claim_token] {if(e->projection_token==claim_token && e->phase==GatherEntry::Phase::projection)e->phase=GatherEntry::Phase::candidate;};
        if(!begin_progress_projection_refresh(p,p.state.sessions.retain_by_id(s.session_id),e->candidate.progress_revision,std::move(context)))
            e->phase=GatherEntry::Phase::candidate;
}
void drain_gather_projection_candidates(Ports &p) {
    pump_initial_cleanup(p);
    if(!p.recovery || !p.recovery->permits.size()) return;
    const auto waiting=p.state.sessions.select([&](const GatewaySession &s) {
        auto entry=p.recovery->permits.get(s.user_id);
        return entry && entry->phase==GatherEntry::Phase::candidate;
    });
    for(auto &session:waiting) project_gather_candidate(p,*session,false);
}
namespace {
void begin_replay(Ports &p,GatherEntry &e) {
    if(!e.replacement) return;
    e.replay_pending=true;
    e.replay_owner=e.replacement;
    auto result=std::make_shared<std::promise<RecordedProgressReply>>();
    e.replay=result->get_future();
    replay_recorded_progress(p.recovery->http,{*e.replacement,e.consumer,e.command},{},p.clock.monotonic(),
        [result](RecordedProgressReply reply){result->set_value(std::move(reply));});
}
}
void notify_gather_authorities(Ports &p) {
    if(!p.recovery || !p.current_active_admission || !p.recovery->permits.size()) return;
    const auto holders=p.state.sessions.select([&](const GatewaySession &s) {return s.zone_peer && p.recovery->permits.get(s.user_id);});
    for(auto &holder:holders) {
        auto &s=*holder;
        auto entry=p.recovery->permits.get(s.user_id);
        if(!entry || !s.zone_peer) continue;
        auto *zone=p.state.zones.find_by_peer(*s.zone_peer);
        if(!zone) continue;
        auto current=p.current_active_admission(s,*zone);
        if(!current || !s.remote_progress_consumer) continue;
        auto &e=*entry;
        const auto &consumer=*s.remote_progress_consumer;
        if(consumer==e.consumer && commit_tuple(*current)==commit_tuple(e.placement)) {
            if(e.placement.zone_peer!=current->zone_peer && (e.phase==GatherEntry::Phase::grant ||
               e.phase==GatherEntry::Phase::executing || e.phase==GatherEntry::Phase::retry)) {
                e.placement=*current;e.next_control=p.clock.monotonic();e.retry=0;
            }
        } else if(consumer.user_id==e.consumer.user_id && consumer.consumer_epoch>e.consumer.consumer_epoch &&
                  (!e.replacement || consumer.consumer_epoch>e.replacement->consumer_epoch)) {
            e.replacement=consumer;
            if(e.phase==GatherEntry::Phase::projection) e.phase=GatherEntry::Phase::candidate;
            if(!e.replay_pending && !e.response.valid()) begin_replay(p,e);
        }
    }
}
bool process_gather_replay(Ports &p,GatherEntry &e) {
    if(!e.replay_pending) {
        if(e.replacement && !e.response.valid() &&
           (e.phase==GatherEntry::Phase::grant || e.phase==GatherEntry::Phase::retry)) begin_replay(p,e);
        return e.replay_pending;
    }
    if(!e.replay.valid()) {
        if(p.clock.monotonic()>=e.next_control) begin_replay(p,e);
        return true;
    }
    if(e.replay.wait_for(std::chrono::seconds(0))!=std::future_status::ready) return true;
    auto reply=e.replay.get();
    if(e.replay_owner!=e.replacement) {begin_replay(p,e);return true;}
    if(reply.outcome!="Recorded" && reply.outcome!="NotRecorded") {schedule_gather(p,e);return true;}
    e.replay_pending=false;
    e.candidate=reply.recorded.value_or(NormalCommandReply{});
    if(reply.outcome=="NotRecorded") {
        e.candidate.outcome="NotRecorded";e.candidate.command_epoch=e.command.command_epoch;
        e.candidate.next_sequence=e.command.sequence;
    }
    e.phase=e.release_acknowledged ? GatherEntry::Phase::candidate : GatherEntry::Phase::release;
    e.retry=0;e.next_control=p.clock.monotonic();return true;
}
}

namespace seamless::gateway {
namespace {
auto incoming_fields(const ReplacementIncoming &i) {
    return std::tie(i.session_id,i.user_id,i.auth_session_id,i.desired_zone_name,i.peer);
}
bool valid_incoming(const ActiveAdmissionSnapshot &s,const ReplacementIncoming &i) {
    auto text=[](const std::string &v){return v.size()<=128 && !gameshared::is_null_or_whitespace(v);};
    return i.user_id==s.user_id && text(i.session_id) && text(i.desired_zone_name) && i.peer.incarnation &&
        common::is_guid_d(i.auth_session_id) && i.auth_session_id.find_first_of("ABCDEF")==std::string::npos &&
        i.auth_session_id!="00000000-0000-0000-0000-000000000000";
}
ReplacementBeginResult begin_retirement(Ports &p,const ActiveAdmissionSnapshot &s,const ReplacementAuthority &a,
    std::optional<ReplacementIncoming> incoming,std::shared_ptr<GatewaySession> ref,std::string &id) {
    using Result=ReplacementBeginResult;
    id.clear();
    if(!p.recovery || !p.progress || !ref || !valid_admission(s) || !s.zone_peer.incarnation ||
       a.zone_manager_id!=s.zone_id || a.zone_name!=s.zone_name || a.zone_generation!=s.zone_generation ||
       a.peer!=s.zone_peer || (incoming && !valid_incoming(s,*incoming))) return Result::rejected;
    auto &r=*p.recovery;
    if(auto old=r.replacements.get(s.user_id)) {
        if(commit_tuple(old->source)!=commit_tuple(s) || old->source.zone_peer!=s.zone_peer ||
           old->authority.peer!=a.peer || old->source_reference!=ref || old->incoming.has_value()!=incoming.has_value() ||
           (incoming && incoming_fields(*incoming)!=incoming_fields(*old->incoming))) return Result::rejected;
        id=old->id;
        return Result::coalesced;
    }
    if(r.replacements.size()+r.confirmed.size()>=static_cast<std::size_t>(p.config.max_zones)*p.config.max_placements) return Result::rejected;
    int zone_count=0;
    for(const auto &[user,state]:r.replacements) if(state->source.zone_id==s.zone_id) ++zone_count;
    for(const auto &[confirmed_id,state]:r.confirmed) if(state->source.zone_id==s.zone_id) ++zone_count;
    if(zone_count>=p.config.max_placements) return Result::rejected;
    RemoteProgressConsumer source{s.user_id,s.auth_session_id,s.session_epoch,s.consumer_epoch,s.consumer_claim_id,
        s.gateway_instance_id,s.routing_owner_fencing_token};
    auto e=r.permits.get(s.user_id);
    if(e && e->consumer!=source) return Result::rejected;
    if(e && e->phase==GatherEntry::Phase::projection) e->phase=GatherEntry::Phase::candidate;
    auto drain=acquire_progress_replacement_drain(*p.progress,source);
    if(!drain) return Result::rejected;
    auto guid=common::make_guid();
    if(!guid) return Result::rejected;
    auto state=std::make_shared<NormalRetirement>();
    state->source=s;state->authority=a;state->incoming=std::move(incoming);state->source_reference=std::move(ref);
    state->drain=std::move(drain);state->id=*guid;
    state->advanced(p);
    r.replacements.set(s.user_id,state);
    id=state->id;
    return Result::started;
}
}
bool has_local_gather_permit(Ports &p,std::string_view user) {return p.recovery && p.recovery->permits.get(user);}
bool has_active_replacement(Ports &p,std::string_view user) {return p.recovery && p.recovery->replacements.get(user);}
ReplacementBeginResult try_begin(Ports &p,const ActiveAdmissionSnapshot &s,const ReplacementAuthority &a,
    const ReplacementIncoming &i,std::shared_ptr<GatewaySession> ref,std::string &id) {
    return begin_retirement(p,s,a,i,std::move(ref),id);
}
ReplacementBeginResult begin_disconnect_retirement(Ports &p,const ActiveAdmissionSnapshot &s,const ReplacementAuthority &a,
    std::shared_ptr<GatewaySession> ref,std::string &id) {
    return begin_retirement(p,s,a,{},std::move(ref),id);
}
bool try_reauthenticate_incoming(Ports &p,std::string_view user,std::string_view auth,std::string_view zone,PeerKey peer,std::string &id) {
    id.clear();
    auto state=p.recovery ? p.recovery->replacements.get(user) : nullptr;
    if(!state || !peer.incarnation || !state->incoming || state->incoming->auth_session_id!=auth ||
       state->incoming->desired_zone_name!=zone || state->phase==NormalRetirement::Phase::recovery) return false;
    state->incoming->peer=peer;
    id=state->id;
    return true;
}
bool needs_successor_register(Ports &p,std::string_view user,std::string_view id) {
    auto state=p.recovery ? p.recovery->replacements.get(user) : nullptr;
    return state && state->incoming && state->id==id && (state->phase==NormalRetirement::Phase::successor || state->phase==NormalRetirement::Phase::successor_in_flight) && !state->staged;
}
void fail_replacement(Ports &p,std::string_view user,std::string_view id) {
    auto state=p.recovery ? p.recovery->replacements.get(user) : nullptr;
    if(state && state->id==id) state->phase=NormalRetirement::Phase::recovery;
}
DisconnectRetirementStatus disconnect_retirement_status(Ports &p,std::string_view user,std::string_view id) {
    auto state=p.recovery ? p.recovery->replacements.get(user) : nullptr;
    if(!state || state->id!=id) return DisconnectRetirementStatus::missing;
    if(state->phase==NormalRetirement::Phase::recovery) return DisconnectRetirementStatus::failed;
    if(p.clock.monotonic()-state->last_progress>=disconnect_stall_timeout)
        return DisconnectRetirementStatus::stalled;
    return DisconnectRetirementStatus::progressing;
}
// A failed retirement that got as far as a retire receipt has already detached its session, so it never matches.
bool has_failed_disconnect_retirement(Ports &p,const ActiveAdmissionSnapshot &s,const GatewaySession &session) {
    auto state=p.recovery ? p.recovery->replacements.get(s.user_id) : nullptr;
    return state && state->phase==NormalRetirement::Phase::recovery && !state->incoming && !state->placement_proof &&
        !state->detached && !state->event_retired && state->source_reference.get()==&session &&
        commit_tuple(state->source)==commit_tuple(s);
}
bool discard_failed_disconnect_retirement(Ports &p,const ActiveAdmissionSnapshot &s,const GatewaySession &session) {
    if(!has_failed_disconnect_retirement(p,s,session) ||
       !progress_placements(p).forget(s.auth_session_id,s.placement_id)) return false;
    p.recovery->replacements.get(s.user_id)->drain.reset();
    p.recovery->replacements.erase(s.user_id);
    return true;
}
}
namespace seamless::gateway {
namespace {
using Retirement=std::shared_ptr<NormalRetirement>;
using Phase=NormalRetirement::Phase;
bool registered(Ports &p,const ReplacementAuthority &a) {
    auto z=p.state.zones.find_by_manager(a.zone_manager_id);
    return z && z->peer==a.peer && z->zone_generation==a.zone_generation && z->zone_name==a.zone_name && is_current_zone_registration(p,*z);
}
bool bound(Ports &p,const NormalRetirement &r) {
    auto &l=p.recovery->ledger;
    auto active=l.active.get(r.source.placement_id);
    return registered(p,r.authority) && active && commit_tuple(*active)==commit_tuple(r.source) && !l.commits.get(r.source.session_id);
}
void schedule_retirement(Ports &p,NormalRetirement &r,unsigned &exponent) {
    auto now=p.clock.monotonic();
    auto delay=std::chrono::milliseconds(std::min(2000u,100u<<std::min(exponent,5u)));
    exponent=std::min(exponent+1,5u);
    r.next=now>decltype(now)::max()-delay ? decltype(now)::max() : now+delay;
}
template<class Packet> Packet retirement_packet(const NormalRetirement &r) {
    Packet packet;
    packet.protocol_version=2;
    commit_tuple(packet)=commit_tuple(r.source);
    packet.retirement_id=r.id;
    if constexpr(requires {packet.retirement_reason;}) {
        packet.retirement_reason="Close";packet.final_event_sequence=r.final_sequence;
    }
    if constexpr(requires {packet.receipt_id;}) packet.receipt_id=r.receipt;
    return packet;
}
template<class Packet> bool send_retirement_control(Ports &p,const ReplacementAuthority &authority,const Packet &packet,
                                                  bool *queue_full=nullptr) {
    if(!registered(p,authority)) return false;
    try {
        const auto depth=p.reliable_queue(authority.peer,1,true);
        if(!depth) return false;
        if(*depth>=63) { // The next send must leave channel 1 below 64.
            if(queue_full) *queue_full=true;
            return false;
        }
    } catch(...) {return false;}
    return p.send_control(authority.peer,packet);
}
// Waiting for room on channel 1 is queueing, not a stall. Only a request the Zone was sent can stall on its
// reply. A Zone that stops acknowledging is disconnected by the transport, and that does count as a stall.
template<class Packet> bool send_retirement(Ports &p,NormalRetirement &r,const Packet &packet) {
    bool queue_full=false;
    const bool sent=send_retirement_control(p,r.authority,packet,&queue_full);
    if(!r.sent && (sent || queue_full)) r.advanced(p);
    r.sent=r.sent || sent;
    return sent;
}
RemoteProgressConsumer original(const NormalRetirement &r) {
    const auto &s=r.source;
    return {s.user_id,s.auth_session_id,s.session_epoch,s.consumer_epoch,s.consumer_claim_id,s.gateway_instance_id,s.routing_owner_fencing_token};
}
void submit_retirement_close(Ports &,const Retirement &);
bool restart_retirement_close(Ports &p,const Retirement &r,const RemoteProgressConsumer &current) {
    auto next=progress_placements(p).attempt(current,r->source.zone_id,r->source.zone_generation,r->source.zone_name);
    if(!next) return false;
    r->close=std::move(next);r->retry=0;submit_retirement_close(p,r);return true;
}
void submit_retirement_close(Ports &p,const Retirement &r) {
    const bool started=begin_progress_placement(p,*r->close,[&p,r](const auto &attempt,std::string_view outcome,bool,bool) {
        if(!p.recovery || p.recovery->replacements.get(r->source.user_id)!=r || r->phase!=Phase::closing ||
           !r->close || attempt.attempt_generation!=r->close->attempt_generation) return;
        auto &bridge=progress_placements(p);
        bridge.release(attempt);
        if(outcome=="Ok") {r->advance(p,Phase::receipt);r->next=p.clock.monotonic();r->retry=0;return;}
        if(outcome=="ConsumerSuperseded" && r->incoming && r->incoming->auth_session_id==r->source.auth_session_id) {
            if(r->staged && r->staged->consumer_epoch>attempt.placement.consumer.consumer_epoch) restart_retirement_close(p,r,*r->staged);
            else r->close.reset();
            return;
        }
        if(outcome=="Busy" || outcome=="Unavailable" || outcome=="Canceled") {
            const auto consumer=r->staged.value_or(original(*r));
            r->close=bridge.attempt(consumer,r->source.zone_id,r->source.zone_generation,r->source.zone_name);
            if(r->close) {schedule_retirement(p,*r,r->close_retry);return;}
        }
        r->phase=Phase::recovery;
    });
    if(started) {r->next=decltype(r->next)::max();r->retry=0;}
    else schedule_retirement(p,*r,r->retry);
}
template<class Packet> Retirement find_retirement(Ports &p,PeerKey peer,const Packet &pkt) {
    auto r=p.recovery ? p.recovery->replacements.get(pkt.user_id) : nullptr;
    if((!r || r->id!=pkt.retirement_id) && p.recovery) r=p.recovery->confirmed.get(pkt.retirement_id);
    if(!r || pkt.retirement_id!=r->id || !gameshared::valid_gateway_control_packet(pkt) || r->authority.peer!=peer ||
       !registered(p,r->authority) || commit_tuple(pkt)!=commit_tuple(r->source)) return {};
    return r;
}
}
bool handle_normal_close_ready(Ports &p,PeerKey peer,const ZoneNormalCloseReady2Packet &packet) {
    auto r=find_retirement(p,peer,packet);
    if(!r || r->phase!=Phase::ready || !bound(p,*r)) return false;
    const auto &s=r->source;
    RemotePlacementAttempt active;
    active.placement={r->staged.value_or(original(*r)),s.placement_id,s.zone_id,s.zone_name};
    active.zone_generation=s.zone_generation;
    r->close=progress_placements(p).close_normal(active,packet.final_event_sequence);
    if(!r->close) return false;
    r->advance(p,Phase::closing);r->final_sequence=packet.final_event_sequence;r->retry=0;
    submit_retirement_close(p,r);return true;
}
bool handle_normal_retire_receipt(Ports &p,PeerKey peer,const ZoneSourceRetireReceipt2Packet &packet) {
    auto r=find_retirement(p,peer,packet);
    if(!r || !r->close || packet.retirement_reason!="Close" || r->final_sequence!=packet.final_event_sequence) return false;
    if(!r->receipt.empty()) {
        if(r->receipt!=packet.receipt_id) return false;
        if(p.recovery->confirmed.get(r->id)==r) {
            if(!r->placement_proof || !r->placement_proof->current()) return false;
        } else if(r->phase==Phase::recovery) return false;
        if(!r->retirement_applied && !r->confirm_pending && r->phase!=Phase::confirm) {
            r->confirm_pending=true;r->next=p.clock.monotonic();r->retry=0;
        }
        return true;
    }
    if(r->phase!=Phase::receipt || !bound(p,*r)) return false;
    if(!r->pending_receipt.empty() && r->pending_receipt!=packet.receipt_id) return false;
    if(r->pending_receipt.empty()) r->advanced(p);
    r->pending_receipt=packet.receipt_id;
    if(!r->gather_moved) {
        if(!p.progress || !has_progress_replacement_drain(*p.progress,r->source.user_id,r->drain)) return false;
        if(auto gather=p.recovery->permits.get(r->source.user_id)) {
            if(gather->phase!=GatherEntry::Phase::candidate || gather->response.valid() || gather->replay.valid() || gather->replay_pending) return false;
            gather->retired_drain=r->drain;
            r->retired_candidate=gather;
        }
        r->gather_moved=true;
    }
    if(!r->placement_proof) r->placement_proof=progress_placements(p).retire_normal(*r->close,r->final_sequence,packet.receipt_id);
    if(!r->placement_proof) return false;
    if(!r->detached) {
        try {detach_retired_normal_source(p,r->source_reference);}
        catch(const std::exception &) {return false;}
        r->detached=true;r->advanced(p);
    }
    if(!r->event_retired) {
        if(!retire_transfer_source(p,r->source)) return false;
        r->event_retired=true;
    }
    r->receipt=packet.receipt_id;r->advance(p,Phase::confirm);r->retry=0;r->next=p.clock.monotonic();
    return true;
}
// GatewayNormalReplacementLocalRuntime.TryCompleteDisconnect. Applied receipts may be
// replayed while local retirement is incomplete. Retain each successful step on retry.
static void complete_disconnect_retirement(Ports &p,const Retirement &r) {
    if(!p.progress || !r->retirement_applied || !r->placement_proof || !r->placement_proof->current()) return;
    auto consumer=original(*r);
    if(!r->gather_completed) {
        if(!has_progress_replacement_drain(*p.progress,consumer.user_id,r->drain)) return;
        auto entry=p.recovery->permits.get(consumer.user_id);
        if(entry) {
            if(!r->retired_candidate || r->retired_candidate->lock()!=entry || entry->consumer!=consumer ||
               !entry->retired_drain || entry->retired_drain->lock()!=r->drain || entry->phase!=GatherEntry::Phase::candidate ||
               !entry->release_acknowledged || entry->replay_pending || entry->response.valid() || entry->replay.valid()) return;
            const auto &outcome=entry->candidate.outcome;
            if(!entry->candidate.recorded && outcome!="InvalidInput" && outcome!="SequenceOutOfOrder" &&
               outcome!="IdempotencyConflict" && outcome!="CommandEpochExpired" && outcome!="SessionExpired" && outcome!="ConsumerSuperseded") return;
            p.recovery->permits.erase(consumer.user_id);
        } else if(r->retired_candidate) return;
        r->gather_completed=true;
    }
    r->drain.reset();
    if(retire_progress_consumer(*p.progress,consumer)) p.recovery->replacements.erase(consumer.user_id);
}

bool handle_normal_retire_applied(Ports &p,PeerKey peer,const ZoneNormalRetirementApplied2Packet &packet) {
    if (!p.recovery || !gameshared::valid_gateway_control_packet(packet)) return false;
    auto &receipts = p.recovery->applied_receipts;
    auto cached = std::find_if(receipts.begin(), receipts.end(), [&](const auto &item) {
        return item.receipt.retirement_id == packet.retirement_id;
    });
    if (cached != receipts.end()) {
        const auto &ack = cached->receipt;
        if (cached->authority.peer != peer || !registered(p,cached->authority) ||
            commit_tuple(ack) != commit_tuple(packet) || ack.applied_id != packet.applied_id ||
            ack.source_retire_receipt_id != packet.source_retire_receipt_id ||
            ack.final_event_sequence != packet.final_event_sequence ||
            ack.retirement_reason != packet.retirement_reason) return false;
        receipts.splice(receipts.end(), receipts, cached);
        send_retirement_control(p,cached->authority,ack);
        return true;
    }
    auto r=find_retirement(p,peer,packet);
    if(!r || r->receipt.empty() || r->receipt!=packet.source_retire_receipt_id ||
       packet.retirement_reason!="Close" || packet.final_event_sequence!=r->final_sequence) return false;
    const bool confirmed = p.recovery->confirmed.get(r->id)==r;
    if (confirmed) {
        if (!r->placement_proof || !r->placement_proof->current()) return false;
    } else if (r->phase != Phase::applied && r->phase != Phase::successor && r->phase != Phase::successor_in_flight) {
        return false;
    }
    if(!r->applied_id.empty() && r->applied_id!=packet.applied_id) return false;
    if(!r->retirement_applied) r->advanced(p);
    r->retirement_applied=true;r->confirm_pending=false;r->applied_id=packet.applied_id;
    auto ack=retirement_packet<ZoneNormalRetirementAppliedReceipt2Packet>(*r);
    ack.source_retire_receipt_id=r->receipt;ack.applied_id=packet.applied_id;
    receipts.push_back({r->authority,ack});
    const auto maximum = static_cast<std::size_t>(p.config.max_zones)*p.config.max_placements;
    if (receipts.size() > maximum) receipts.pop_front();
    if(confirmed) {p.recovery->confirmed.erase(r->id);p.recovery->confirmed_order.remove(r->id);}
    else if(!r->incoming) complete_disconnect_retirement(p,r);
    send_retirement(p,*r,ack);
    return true;
}
static bool retirement_drained(Ports &p,const NormalRetirement &r) {
    auto gather=p.recovery->permits.get(r.source.user_id);
    return p.progress && has_progress_replacement_drain(*p.progress,r.source.user_id,r.drain) &&
        (!gather || (gather->phase==GatherEntry::Phase::candidate && !gather->response.valid() &&
                     !gather->replay.valid() && !gather->replay_pending));
}
static void process_retirement(Ports &p,const Retirement &r,unsigned &close_begins_left) {
    if(r->phase==Phase::recovery) return;
    if(!r->incoming && r->retirement_applied) {
        complete_disconnect_retirement(p,r);
        return;
    }
    if(r->phase==Phase::draining) {
        if(!retirement_drained(p,*r) ||
           (r->incoming && r->incoming->auth_session_id==r->source.auth_session_id && !r->staged) || !bound(p,*r)) return;
        r->advance(p,Phase::ready);r->next=p.clock.monotonic();r->retry=0;
    }
    if(p.clock.monotonic()<r->next) return;
    if(r->phase==Phase::ready || r->phase==Phase::receipt) {
        if(!bound(p,*r)) return;
        if(r->phase==Phase::ready) {
            if(!close_begins_left) {
                // Waiting for the per-tick budget before the first send is local pacing.
                if(!r->sent) r->advanced(p);
                return;
            }
            if(send_retirement(p,*r,retirement_packet<ZoneNormalCloseBegin2Packet>(*r))) --close_begins_left;
        } else send_retirement(p,*r,retirement_packet<ZoneSourceRetire2Packet>(*r));
    } else if(r->phase==Phase::closing && r->close) {submit_retirement_close(p,r);return;}
    else if((r->phase==Phase::confirm || r->confirm_pending) && !r->receipt.empty()) {
        if(send_retirement(p,*r,retirement_packet<ZoneSourceRetireConfirm2Packet>(*r))) {
            r->confirmed=true;r->confirm_pending=false;r->retry=0;
            if(r->phase==Phase::confirm) r->advance(p,r->incoming ? Phase::successor : Phase::applied);
            return;
        }
    } else return;
    schedule_retirement(p,*r,r->retry);
}
void pump_normal_replacements(Ports &p) {
    if(!p.recovery || !p.progress) return;
    auto &runtime=*p.recovery;
    std::vector<Retirement> active,confirmed;
    for(const auto &[user,r]:runtime.replacements) active.push_back(r);
    for(const auto &id:runtime.confirmed_order) confirmed.push_back(runtime.confirmed.get(id));
    auto rotate=[](auto &entries,std::size_t &cursor) {
        if(entries.empty()) return;
        const auto start=cursor%entries.size();
        std::rotate(entries.begin(),entries.begin()+start,entries.end());
        cursor=(start+1)%entries.size();
    };
    rotate(active,runtime.replacement_cursor);
    rotate(confirmed,runtime.confirmed_cursor);
    auto process_confirmed=[&] {
        for(const auto &r:confirmed) {
            if(runtime.confirmed.get(r->id)!=r || !r->confirm_pending || p.clock.monotonic()<r->next) continue;
            if(send_retirement(p,*r,retirement_packet<ZoneSourceRetireConfirm2Packet>(*r))) {
                r->confirm_pending=false;r->retry=0;
            } else schedule_retirement(p,*r,r->retry);
        }
    };
    const bool both=!active.empty() && !confirmed.empty();
    const bool confirmed_first=both && runtime.confirmed_first;
    if(both) runtime.confirmed_first=!runtime.confirmed_first;
    if(confirmed_first) process_confirmed();
    // Per Zone and tick, retries included. Retries to a silent Zone must not use up another Zone's share.
    constexpr unsigned close_begins_per_tick=8;
    std::unordered_map<std::string_view,unsigned> close_begins_left;
    for(const auto &r:active)
        if(runtime.replacements.get(r->source.user_id)==r)
            process_retirement(p,r,close_begins_left.try_emplace(r->source.zone_id,close_begins_per_tick).first->second);
    if(!confirmed_first) process_confirmed();
}

}
namespace seamless::gateway {
bool complete_staged_replacement(Ports &p,const std::shared_ptr<GatewaySession> &s) {
    auto pending=pending_normal_replacement(p,s->user_id);
    if(!pending || pending->staged!=s) return false;
    pending->admission_started=false;
    auto r=p.recovery ? p.recovery->replacements.get(s->user_id) : nullptr;
    auto accept=[&] {
        if(!r || r->id!=pending->retirement_id || !r->incoming || !s->remote_progress_consumer) return false;
        const auto &c=*s->remote_progress_consumer;
        bool same=r->incoming->auth_session_id==r->source.auth_session_id;
        if(c.user_id!=r->source.user_id || c.auth_session_id!=r->incoming->auth_session_id ||
           c.gateway_instance_id!=r->source.gateway_instance_id || c.routing_owner_fencing_token<=0 ||
           c.session_epoch<=0 || c.consumer_epoch<=0 || (same && c.session_epoch!=r->source.session_epoch) ||
           (!same && (c.session_epoch<=r->source.session_epoch || (r->phase!=Phase::successor && r->phase!=Phase::successor_in_flight)))) return false;
        if(r->staged) {
            if(*r->staged==c) return true;
            if(c.auth_session_id!=r->staged->auth_session_id || c.session_epoch!=r->staged->session_epoch ||
               c.consumer_epoch<=r->staged->consumer_epoch) return false;
        }
        if(same) {
            if(c.consumer_epoch<=r->source.consumer_epoch) return false;
            auto e=p.recovery->permits.get(c.user_id);
            if(e) {
                auto known=e->replacement.value_or(e->consumer);
                if(c.consumer_epoch<=known.consumer_epoch && c!=known) return false;
                if(c.consumer_epoch>known.consumer_epoch) {
                    e->replacement=c;
                    if(e->phase==GatherEntry::Phase::projection) e->phase=GatherEntry::Phase::candidate;
                    if(!e->retired_drain && !e->replay_pending && !e->response.valid()) begin_replay(p,*e);
                }
            }
        }
        r->staged=c;
        if(r->phase==Phase::closing && !r->close) return restart_retirement_close(p,r,c);
        return true;
    };
    if(!accept()) {
        fail_replacement(p,s->user_id,pending->retirement_id);
        terminate_session(p,s);
        p.send_control(s->client_peer,SessionRejectedPacket{"RecoveryRequired"});
        p.disconnect(s->client_peer);
    }
    return true;
}
std::shared_ptr<GatewaySession> retain_normal_replacement_successor(Ports &p,const GatewaySession &s) {
    auto pending=pending_normal_replacement(p,s.user_id);
    return pending && pending->staged.get()==&s && pending->successor ? pending->staged : nullptr;
}
void finish_retired_gather_projection(Ports &p,GatewaySession &s) {
    auto pending=pending_normal_replacement(p,s.user_id);
    if(!pending || pending->staged.get()!=&s || !pending->successor) return;
    auto r=p.recovery->replacements.get(s.user_id);
    if(!r || r->id!=pending->retirement_id || r->successor.lock()!=pending->successor) return;
    pending->successor_ready_to_complete=true;
    if(r->phase!=Phase::successor_in_flight || !r->confirmed || !r->placement_proof || !r->placement_proof->current()) return;
    if(!r->retirement_applied) {
        r->confirm_pending=false;
        p.recovery->confirmed.set(r->id,r);p.recovery->confirmed_order.push_back(r->id);
    }
    p.recovery->replacements.erase(s.user_id);
    r->drain.reset();
    pending->successor.reset();
    remove_pending_normal_replacement(p,s.user_id,r->id);
}
void start_retired_gather_projection(Ports &p,GatewaySession &s) {
    if(!p.recovery || !retain_normal_replacement_successor(p,s)) return;
    auto e=p.recovery->permits.get(s.user_id);
    if(!e) {finish_retired_gather_projection(p,s);return;}
    if(!p.progress || !e->retired_drain || !s.remote_progress_consumer || e->phase!=GatherEntry::Phase::candidate ||
       !has_progress_replacement_drain(*p.progress,s.user_id,e->retired_drain->lock())) return;
    const auto &target=*s.remote_progress_consumer;
    if(!p.recovery->verify_fence(target,e->fence)) return;
    const auto &original=e->consumer;
    if(target!=e->replacement.value_or(original)) {
        if(target.user_id!=original.user_id) return;
        if(e->replacement) {
            const auto &known=*e->replacement;
            if(target.auth_session_id!=known.auth_session_id || target.session_epoch!=known.session_epoch ||
               target.consumer_epoch<=known.consumer_epoch) return;
        } else if(target.auth_session_id==original.auth_session_id || target.session_epoch<=original.session_epoch) return;
        e->replacement=target;
    }
    project_gather_candidate(p,s,true);
}
void pump_replacement_successors(Ports &p) {
    if(!p.recovery) return;
    for(const auto &pending:pending_normal_replacements(p)) {
        auto r=p.recovery->replacements.get(pending->incoming.user_id);
        if(!r || r->id!=pending->retirement_id) continue;
        auto s=pending->staged;
        if(pending->successor_ready_to_complete && s && pending->successor) {
            finish_retired_gather_projection(p,*s);
            continue;
        }
        if(needs_successor_register(p,r->source.user_id,r->id)) {try_start_normal_replacement_admission(p,*pending);continue;}
        if(!s || !s->remote_progress_consumer) continue;
        if(pending->successor) {
            if(p.state.sessions.find_by_id(s->session_id)==s.get()) start_retired_gather_projection(p,*s);
            continue;
        }
        if(r->phase!=Phase::successor || !r->staged || !r->placement_proof || !r->placement_proof->current()) continue;
        r->phase=Phase::successor_in_flight;
        auto lease=std::shared_ptr<void>(new int(0),[weak=std::weak_ptr<NormalRetirement>(r)](void *value){
            delete static_cast<int*>(value);
            if(auto state=weak.lock();state && state->phase==Phase::successor_in_flight) state->phase=Phase::successor;
        });
        r->successor=lease;pending->successor=std::move(lease);pending->successor_ready_to_complete=false;
        s->remote_guild_consumer=std::make_shared<RemoteGuildConsumer>(RemoteGuildConsumer{*r->staged});
        query_initial_zone(p,*s);
    }
}
void pump_replacement_diagnostics(Ports &p) {
    if(!p.recovery) return;
    const auto now=p.clock.utc();
    for_each_pending_normal_replacement(p,[&](PendingNormalReplacement &pending) {
        auto r=p.recovery->replacements.get(pending.incoming.user_id);
        if(!r || r->id!=pending.retirement_id) return;
        if(!r->diagnostic.should_emit(r->phase,now)) return;
        static constexpr const char *names[]{"Draining","AwaitingCloseReady","ClosingPlacement","AwaitingSourceReceipt",
            "AwaitingSourceRetireConfirmQueue","AwaitingDisconnectApplied","AwaitingSuccessor","SuccessorInFlight","RecoveryRequired"};
        auto flag=[](bool b){return b?"True":"False";};
        std::cout<<"[WARN] Normal replacement stalled: sourceZone="<<r->source_reference->current_zone_id
                 <<", destinationZone="<<pending.incoming.initial_zone_id<<", phase="<<names[static_cast<unsigned>(r->phase)]
                 <<", drainReady="<<flag(retirement_drained(p,*r))
                 <<", sameAuthentication="<<flag(r->incoming && r->source.auth_session_id==r->incoming->auth_session_id)
                 <<", stagedConsumerReady="<<flag(r->staged.has_value())<<", sourceOwnerBound="<<flag(bound(p,*r))<<".\n";
    });
}
}

namespace seamless::gateway {
// GatewayNormalReplacementCoordinator.NotifyAuthority. Same-name replacements keep their
// retry deadline only while the original peer still owns the registration.
void notify_normal_authority(Ports &p, const ZoneConnection &zone) {
    if (!p.recovery) return;
    const auto same_zone = [&](const ReplacementAuthority &a) {
        return a.zone_manager_id == zone.zone_manager_id && a.zone_name == zone.zone_name;
    };
    const auto rebind = [&](NormalRetirement &r) {
        if (r.authority.peer == zone.peer) return;
        r.authority.peer = zone.peer;
        r.next = p.clock.monotonic();
        r.retry = 0;
    };
    for (const auto &[user, entry] : p.recovery->replacements) {
        if (!same_zone(entry->authority)) continue;
        if (entry->authority.zone_generation != zone.zone_generation)
            entry->phase = NormalRetirement::Phase::recovery;
        else rebind(*entry);
    }
    for (const auto &[id, entry] : p.recovery->confirmed) {
        if (same_zone(entry->authority) && entry->authority.zone_generation == zone.zone_generation)
            rebind(*entry);
    }
    auto &receipts = p.recovery->applied_receipts;
    for (auto it = receipts.begin(); it != receipts.end();) {
        if (same_zone(it->authority)) {
            if (it->authority.zone_generation != zone.zone_generation) {
                it = receipts.erase(it);
                continue;
            }
            it->authority.peer = zone.peer;
        }
        ++it;
    }
}
}
