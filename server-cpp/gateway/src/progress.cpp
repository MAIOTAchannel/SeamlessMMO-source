#include <seamless/gateway/progress_text.hpp>
#include <seamless/gameshared/zone_transfer.hpp>
#include <iostream>
#include <seamless/common/log.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <packets.hpp>
#include <seamless/gateway/placement.hpp>
#include <seamless/gateway/ports.hpp>
#include <seamless/gateway/progress.hpp>
#include <seamless/gateway/progress_diagnostics.hpp>
#include <seamless/gateway/progress_command.hpp>
#include <seamless/gateway/progress_http.hpp>
#include <seamless/gateway/progress_gather.hpp>
#include <seamless/gateway/progress_json.hpp>
#include <seamless/gateway/progress_placement.hpp>
#include <seamless/gateway/progress_projection.hpp>
#include <seamless/gateway/progress_read.hpp>
#include <seamless/gateway/progress_refresh.hpp>
#include <seamless/gateway/progress_snapshot.hpp>
#include <seamless/gateway/progress_user_lane.hpp>
#include <seamless/gateway/recovery.hpp>
#include <seamless/gateway/recovery_gather.hpp>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/stores.hpp>
#include <seamless/gateway/transfer.hpp>
#include <set>
#include <algorithm>

namespace seamless::gateway {
static void log_poll_streak(std::string_view level, std::string_view message) noexcept {
    try { common::plain_log(level, message); } catch (...) {}
}
struct PendingProgressAdmission {
    std::shared_ptr<GatewaySession> session;
    std::int64_t generation;
    std::stop_source cancellation;
};
struct PendingProgressCommand {
    std::shared_ptr<GatewaySession> session;
    std::int64_t generation, ownership_token;
    std::string frozen_request;
    gameshared::NormalProgressCommand command;
    std::shared_ptr<const RemoteProgressConsumer> consumer;
    PeerKey peer;
    std::uint64_t id;
    std::chrono::steady_clock::time_point deadline;
    std::uint64_t ticket{};
    bool sent{}, acquired{};
};
struct AdmissionCompletion {
    std::int64_t generation, fence;
    std::string user, auth, claim;
    NormalAdmissionResponse result;
    bool acquired{};
    struct Frozen {
        std::string body, fingerprint;
        std::int32_t version;
        bool operator==(const Frozen &) const = default;
    };
    std::optional<Frozen> transmitted{}, successor{};
    std::uint64_t ticket{};
};
struct QueuedRegister {
    AdmissionCompletion completion;
    std::string body, fingerprint;
    std::int32_t version;
    std::size_t bytes;
    std::stop_token cancellation;
    std::chrono::steady_clock::time_point deadline;
    std::uint64_t ticket{};
};
struct AdmissionIdentity {
    std::string user, claim;
    std::shared_ptr<const RemoteProgressConsumer> installed{};
    std::optional<AdmissionCompletion::Frozen> unknown{};
    std::string unknown_command{};
    bool stopped{}, forget_when_retired{};
    std::int64_t latest_generation{}, cached_revision{};
};
class ProgressRuntime {
  public:
    explicit ProgressRuntime(const Options &config)
        : client(config.progress_address, config.progress_secret, config.client_queue_timeout,
                 config.request_timeout, config.progress_http_concurrency, config.progress_http_waiting),
          poll_client(config.progress_address, config.progress_secret, config.progress_poll_client_queue_timeout,
                      config.request_timeout, config.progress_poll_http_concurrency, config.progress_poll_http_waiting) {}
    NormalProgressHttp client;
    NormalProgressHttp poll_client;
    ProgressGatherFences gather_fences;
    ProgressRefreshCommits refresh_commits;
    std::map<std::string,std::weak_ptr<void>,std::less<>> replacement_drains;
    std::shared_ptr<NormalPlacementTransport> placement_transport;
    std::optional<ProgressPlacementBridge> placements;
    struct PlacementCompletion {
        RemotePlacementAttempt attempt;
        PlacementResponse response;
        PlacementCompletionHandler handler;
    };
    std::shared_ptr<CompletionQueue<PlacementCompletion>> placement_results{
        std::make_shared<CompletionQueue<PlacementCompletion>>()};
    std::stop_source placement_stop;
    std::optional<std::vector<PendingProgressAdmission>> admissions;
    std::optional<std::vector<PendingProgressCommand>> commands;
    std::map<std::string, AdmissionIdentity> identities;
    std::deque<QueuedRegister> waiting;
    std::set<std::string> active_users;
    std::int64_t next_attempt{};
    std::uint64_t next_ticket{};
    std::size_t outstanding{};
    std::size_t max_tracked_users{32768};
    std::shared_ptr<CompletionQueue<AdmissionCompletion>> completed{
        std::make_shared<CompletionQueue<AdmissionCompletion>>()};
    std::vector<std::pair<PeerKey, int>> disconnects;
    std::uint64_t next_command{};
    std::shared_ptr<CompletionQueue<std::pair<std::uint64_t, NormalCommandReply>>> command_results{
        std::make_shared<CompletionQueue<std::pair<std::uint64_t, NormalCommandReply>>>()};
    std::stop_source command_stop;
    struct Refresh {
        std::shared_ptr<GatewaySession> session;
        std::shared_ptr<const RemoteProgressConsumer> consumer;
        std::shared_ptr<const PlayerSnapshot> source, target;
        std::int64_t attempt{}, baseline{}, ack{};
        PeerKey peer;
        std::function<bool(Ports &, GatewaySession &)> publish;
        std::stop_source cancel;
        std::optional<ProgressRefreshContext> context{};
        std::int64_t required_revision{};
        std::uint64_t ticket{};
        std::chrono::steady_clock::time_point deadline{};
        bool submitted{}, acquired{}, background_poll{};
    };
    std::map<std::uint64_t, Refresh> refreshes;
    std::uint64_t next_refresh{};
    using ReadCompletion = std::tuple<std::uint64_t, ProgressRead, ProgressReadReply>;
    std::shared_ptr<CompletionQueue<ReadCompletion>> reads{std::make_shared<CompletionQueue<ReadCompletion>>()};
};
static std::string new_claim(Entropy &);
static bool user_queue_has_room(const ProgressRuntime &r, std::string_view user, std::size_t bytes) {
    ProgressUserLane lane;
    for (const auto &item : r.waiting)
        if (item.completion.user == user && !lane.reserve(item.bytes))
            return false;
    for (const auto &item : *r.commands)
        if (!item.sent && item.consumer->user_id == user && !lane.reserve(item.frozen_request.size()))
            return false;
    for (const auto &[id,item] : r.refreshes)
        if (!item.submitted && item.consumer->user_id == user && !lane.reserve(0))
            return false;
    return lane.reserve(bytes);
}
static bool acquire_user_lane(ProgressRuntime &r, const std::string &user, std::uint64_t ticket) {
    if (r.active_users.contains(user)) return false;
    for (const auto &item:r.waiting)
        if (item.completion.user==user && item.ticket<ticket) return false;
    for (const auto &item:*r.commands)
        if (!item.sent && item.consumer->user_id==user && item.ticket<ticket) return false;
    for (const auto &[id,item]:r.refreshes)
        if (!item.submitted && item.consumer->user_id==user && item.ticket<ticket) return false;
    r.active_users.insert(user);
    return true;
}
ProgressPlacementBridge &progress_placements(Ports &ports) { return ports.progress->placements.value(); }
bool begin_progress_placement(Ports &ports, const RemotePlacementAttempt &attempt,
                              PlacementCompletionHandler handler) {
    auto &r = *ports.progress;
    auto &bridge = r.placements.value();
    auto request = bridge.request(attempt);
    if (!handler || !request || !r.placement_transport || !bridge.begin(attempt))
        return false;
    r.placement_transport->submit(*request, r.placement_stop.get_token(), ports.clock.monotonic(),
                                  [queue = r.placement_results, host = ports.state.generation, attempt,
                                   handler = std::move(handler)](PlacementResponse response) {
                                      queue->push(host, {attempt, std::move(response), handler});
                                  });
    return true;
}
static void drain_placements(Ports &ports) {
    expire_remote_ready_deadlines(ports); // GatewayServer.cs:5109-5120, before the first dequeue.
    auto &r = *ports.progress;
    r.placement_results->drain(ports.state.generation, [&](ProgressRuntime::PlacementCompletion result) {
        auto &bridge = r.placements.value();
        auto &a = result.attempt;
        bool valid = result.response.placement_id == a.placement.placement_id;
        auto outcome = valid ? std::move(result.response.outcome) : std::string("Unavailable");
        if (!bridge.complete(a, outcome))
            return;
        struct Release {
            ProgressPlacementBridge &bridge;
            RemotePlacementAttempt &attempt;
            ~Release() { bridge.release(attempt); }
        } release{bridge, a};
        result.handler(a, outcome, valid && (a.operation != RemotePlacementState::prepare || outcome == "Ok"),
                       a.operation == RemotePlacementState::activate && outcome == "Ok");
    });
}
static void send_read(Ports &ports, std::uint64_t id, ProgressRead op) {
    auto &r = *ports.progress;
    auto &pending = r.refreshes.at(id);
    auto c = pending.consumer;
    auto &fields = pending.source->fields;
    auto path = op == ProgressRead::invalidations ? "/api/progress/invalidations/read"
                : op == ProgressRead::player      ? "/api/progress/normal/query"
                                                  : "/api/progress/invalidations/ack";
    (pending.background_poll ? r.poll_client : r.client).post(path, read_body(op, *c, pending.ack), pending.cancel.get_token(), ports.clock.monotonic(),
                  [c, op, id, version = static_cast<int>(fields.at("CatalogVersion").as_int64()),
                   fingerprint = std::string(fields.at("CatalogFingerprint").as_string()),
                   host = ports.state.generation, queue = r.reads,
                   background_poll = pending.background_poll && op == ProgressRead::invalidations,
                   started=std::chrono::steady_clock::now()](NormalHttpResult raw) {
                      ProgressReadReply result;
                      if (raw.outcome == NormalHttpOutcome::response)
                          result = decode_read(op, raw.body, *c, version, fingerprint,raw.valid_response.get());
                      else if (raw.outcome == NormalHttpOutcome::busy)
                          result.outcome = "Busy";
                      else if (raw.outcome == NormalHttpOutcome::cancelled)
                          result.outcome = "Canceled";
                      else if (raw.outcome == NormalHttpOutcome::invalid_input)
                          result.outcome = "InvalidInput";
                      if(result.coordinator_invalid)
                          log_progress_failure("coordinator","RefreshQuerySnapshotInvalid","RefreshQuery",started);
                      else if(result.outcome=="Unavailable" && !background_poll) {
                          if(op==ProgressRead::invalidations) log_progress_failure("coordinator","RefreshReadUnavailable","RefreshRead",started);
                          else if(op==ProgressRead::ack) log_progress_failure("coordinator","RefreshAckUnavailable","RefreshAck",started);
                          else log_progress_failure("coordinator","RefreshQueryUnavailable","RefreshQuery",started);
                      }
                      queue->push(host, {id, op, std::move(result)});
                  });
}
static void retire_exhausted(Ports &ports, const std::shared_ptr<GatewaySession>& session) {
    auto peer = session->client_peer;
    session->remote_batch_sequence_exhaustion = RemoteBatchSequenceExhaustionState::retiring;
    terminate_session(ports, session);
    if (!is_deferred_remote_exhausted_disconnect(ports, peer))
        ports.progress->disconnects.emplace_back(peer, 2);
}
static bool replacement_drain_held(ProgressRuntime &runtime, const std::string &user) {
    auto entry = runtime.replacement_drains.find(user);
    if (entry == runtime.replacement_drains.end()) return false;
    if (!entry->second.expired()) return true;
    runtime.replacement_drains.erase(entry);
    return false;
}
static bool refresh_source_current(const ProgressRefreshContext &context) {
    try {
        return (!context.replacement_drain || !context.replacement_drain->expired()) &&
               context.source_current && context.source_current();
    }
    catch (...) { return false; }
}
static void pump_refreshes(Ports &ports) {
    auto &r=*ports.progress;
    for (auto &[id,p]:r.refreshes) {
        if(p.submitted) continue;
        ProgressReadReply failure;
        if(p.cancel.stop_requested()) failure.outcome="Canceled";
        else if(ports.clock.monotonic()>=p.deadline) failure.outcome="Busy";
        else if(!acquire_user_lane(r,p.consumer->user_id,p.ticket)) continue;
        else {
            p.acquired=true;
            auto identity=r.identities.find(p.consumer->auth_session_id);
            if(identity==r.identities.end() || identity->second.stopped || identity->second.installed!=p.consumer)
                failure.outcome="ConsumerSuperseded";
            else if(!r.refresh_commits.permits_refresh(p.consumer->user_id,replacement_drain_held(r,p.consumer->user_id),
                                                       p.context ? &*p.context : nullptr) ||
                    (p.context && !refresh_source_current(*p.context))) failure.outcome="Busy";
            else {
                p.submitted=true;
                p.source=p.session->remote_progress_snapshot;
                p.baseline=p.session->remote_batch_sequence;
                if(p.source) {
                    if (p.background_poll &&
                        (has_dedicated_remote_transfer_obligation(ports, *p.session) ||
                         p.session->remote_batch_sequence_exhaustion ==
                             RemoteBatchSequenceExhaustionState::awaiting_invalidation_ack)) {
                        p.background_poll = false;
                    }
                    send_read(ports,id,ProgressRead::invalidations);
                    continue;
                }
            }
        }
        p.submitted=true;
        r.reads->push(ports.state.generation,{id,ProgressRead::invalidations,std::move(failure)});
    }
}
static bool begin_refresh(Ports &ports, std::shared_ptr<GatewaySession> session, std::int64_t revision,
                          std::optional<ProgressRefreshContext> context, bool background_poll = false) {
    if(!ports.progress || !session || revision<0 || !session->remote_progress_consumer ||
       !session->remote_progress_snapshot || session->remote_batch_sequence_exhausted() || session->remote_batch_sequence==INT64_MAX ||
       (context && (!context->stage || !refresh_source_current(*context)))) return false;
    auto &r=*ports.progress;
    const auto background_count = static_cast<std::size_t>(std::ranges::count_if(r.refreshes, [](const auto &v) { return v.second.background_poll; }));
    const auto foreground_count = r.refreshes.size() - background_count;
    const auto background_limit = std::size_t{ports.config.progress_poll_http_concurrency} + ports.config.progress_poll_http_waiting;
    auto consumer=session->remote_progress_consumer;
    auto id=r.identities.find(consumer->auth_session_id);
    if(id==r.identities.end() || id->second.installed!=consumer || id->second.stopped ||
       consumer->routing_owner_fencing_token!=session->ownership_fencing_token ||
       !r.refresh_commits.permits_refresh(consumer->user_id,replacement_drain_held(r,consumer->user_id),context ? &*context : nullptr) ||
       (context && context->replacement_drain &&
        (!context->gather_fence || !has_progress_replacement_drain(r,consumer->user_id,context->replacement_drain->lock()))) ||
       (ports.state.sessions.find_by_id(session->session_id)!=session.get() &&
        !(context && context->matches_unindexed_target && context->matches_unindexed_target(*session,*consumer))) ||
       (context && context->gather_fence ? !r.gather_fences.matches(consumer->user_id,context->gather_fence) : r.gather_fences.held(consumer->user_id)) ||
       (background_poll ? background_count>=background_limit : foreground_count+r.outstanding>=32) || std::ranges::any_of(r.refreshes,[&](const auto &v){return v.second.consumer==consumer;})) return false;
    if (context && !refresh_source_current(*context)) return false;
    const bool room=user_queue_has_room(r,consumer->user_id,0);
    const auto key=++r.next_refresh;
    auto &p=r.refreshes.emplace(key,ProgressRuntime::Refresh{session,consumer,session->remote_progress_snapshot,{},session->remote_attempt_generation,
        session->remote_batch_sequence,0,session->client_peer,{},{},std::move(context),revision,++r.next_ticket,
        ports.clock.monotonic()+ports.config.coordinator_queue_timeout}).first->second;
    p.background_poll=background_poll;
    if(room) pump_refreshes(ports);
    else {
        p.submitted=true;
        ProgressReadReply busy;
        busy.outcome="Busy";
        r.reads->push(ports.state.generation,{key,ProgressRead::invalidations,std::move(busy)});
    }
    return true;
}
bool begin_progress_projection_refresh(Ports &ports,std::shared_ptr<GatewaySession> session,
                                      std::int64_t revision,ProgressRefreshContext context) {
    return begin_refresh(ports,std::move(session),revision,std::move(context));
}
static void drain_refreshes(Ports &ports) {
    auto &r = *ports.progress;
    r.reads->drain(ports.state.generation, [&](ProgressRuntime::ReadCompletion item) {
        auto &[id, op, result] = item;
        auto it = r.refreshes.find(id);
        if (it == r.refreshes.end())
            return;
        auto &pending = it->second;
        auto session = pending.session;
        auto &s = *session;
        const auto owner = r.identities.find(pending.consumer->auth_session_id);
        bool current = owner != r.identities.end() && owner->second.installed == pending.consumer &&
                       s.remote_attempt_generation == pending.attempt &&
                       s.remote_progress_consumer == pending.consumer && s.client_peer == pending.peer &&
                       s.ownership_fencing_token == pending.consumer->routing_owner_fencing_token &&
                       (ports.state.sessions.find_by_id(s.session_id) == &s ||
                        (pending.context && pending.context->matches_unindexed_target && pending.context->matches_unindexed_target(s,*pending.consumer))) &&
                       (!pending.context || refresh_source_current(*pending.context)) &&
                       s.remote_progress_snapshot == pending.source &&
                       s.remote_batch_sequence == pending.baseline;
        if (current && !pending.context && op == ProgressRead::invalidations && result.outcome == "Ok" &&
            s.progress_poll_failure_started && s.progress_poll_failure_generation == s.remote_attempt_generation) {
            auto duration = std::chrono::duration_cast<std::chrono::milliseconds>(
                ports.clock.monotonic() - *s.progress_poll_failure_started).count();
            log_poll_streak("INFO", "Progress poll recovered user=" + progress_log_token(s.user_id) +
                              " durationMs=" + std::to_string(duration));
            s.progress_poll_failure_started.reset();
        }
        if (current && result.outcome == "Ok") {
            if (op == ProgressRead::invalidations && (result.revision > 0 || pending.context)) {
                pending.ack = std::max(pending.required_revision,result.revision);
                send_read(ports, id, ProgressRead::player);
                return;
            }
            if (op == ProgressRead::player) {
                auto *v = pending.source->fields.if_contains("ProgressRevision");
                auto baseline = v ? v->as_int64() : 0;
                if (!result.player || result.revision < std::max(baseline, pending.ack)) {
                    log_progress_failure("coordinator",
                                         !result.player ? "RefreshQueryMissingPlayer" : "RefreshQueryStaleRevision",
                                         "RefreshQuery", std::chrono::steady_clock::now());
                    result.outcome = "Unavailable";
                }
                else if (pending.context) {
                    try {
                        pending.publish=pending.context->stage(ports,s,*result.player);
                    } catch (...) {
                        pending.publish={};
                    }
                    if(!pending.publish || !refresh_source_current(*pending.context)
                       || s.remote_progress_snapshot!=pending.source) result.outcome="ApplyFailed";
                }
                else if (result.revision == baseline && result.player->fields != pending.source->fields)
                    result.outcome = "ApplyFailed";
                else if (result.revision != baseline &&
                         !project_remote_snapshot(ports, s, *result.player, {}, ProgressBatchKind::invalidation,
                                                  {}, 0, 0, &pending.publish))
                    result.outcome = "ApplyFailed";
                if (result.outcome=="Ok") {
                    pending.target = std::move(result.player);
                    if (pending.ack > 0) {
                        send_read(ports, id, ProgressRead::ack);
                        return;
                    }
                    op=ProgressRead::ack;
                }
            }
            if (op == ProgressRead::ack) {
                // RemoteGatewayAdmissionBridge.TryFinalizeRefresh catches publication failures.
                ProgressRefreshCommits::Lease commit(r.refresh_commits,pending.consumer->user_id);
                bool published=false;
                try {
                    published=commit && (!pending.context || refresh_source_current(*pending.context)) &&
                              (!pending.publish || pending.publish(ports,s)) &&
                              (!pending.context || refresh_source_current(*pending.context));
                } catch (...) {}
                if (!published) result.outcome = "Unavailable";
                else {
                    s.remote_progress_snapshot = pending.target;
                    auto entry=r.identities.find(pending.consumer->auth_session_id);
                    if(entry!=r.identities.end() && entry->second.installed==pending.consumer)
                        entry->second.cached_revision=pending.target->fields.at("ProgressRevision").as_int64();
                }
            }
        }
        auto context=std::move(pending.context);
        auto consumer=pending.consumer;
        if (pending.acquired) r.active_users.erase(pending.consumer->user_id);
        r.refreshes.erase(it);
        if (!current && context && context->target_lost) context->target_lost();
        if (current && context && result.outcome=="Ok" && op==ProgressRead::ack && context->after_projection && !context->after_projection(s))
            result.outcome="Unavailable";
        if (current && (result.outcome == "ConsumerSuperseded" || result.outcome == "SessionExpired")) {
            auto entry = r.identities.find(consumer->auth_session_id);
            if (entry != r.identities.end() && entry->second.installed == consumer)
                entry->second.stopped = true;
        }
        if (current && result.outcome == "Ok" && op == ProgressRead::ack &&
            s.remote_batch_sequence_exhaustion == RemoteBatchSequenceExhaustionState::awaiting_invalidation_ack)
            retire_exhausted(ports, session);
        if (current && result.outcome != "Ok" && (!context || context->fail_target)) {
            auto peer = s.client_peer;
            if (!context && op == ProgressRead::invalidations &&
                (result.outcome == "Busy" || result.outcome == "Unavailable") &&
                !has_dedicated_remote_transfer_obligation(ports, s) &&
                s.remote_batch_sequence_exhaustion != RemoteBatchSequenceExhaustionState::awaiting_invalidation_ack) {
                const auto now = ports.clock.monotonic();
                if (!s.progress_poll_failure_started || s.progress_poll_failure_generation != s.remote_attempt_generation) {
                    s.progress_poll_failure_started = now;
                    s.progress_poll_failure_generation = s.remote_attempt_generation;
                    log_poll_streak("WARN", "Progress poll failure streak started user=" + progress_log_token(s.user_id) +
                                      " outcome=" + progress_log_token(result.outcome));
                }
                if (now - *s.progress_poll_failure_started < ports.config.progress_poll_failure_grace)
                    return;
                log_poll_streak("WARN", "Progress poll failure grace exhausted user=" + progress_log_token(s.user_id) +
                                  " outcome=" + progress_log_token(result.outcome));
            }
            // Switch can hold the same user's Progress queue until this background read returns Busy.
            // Reject the client as usual, but let the retained transfer owner resolve the Switch and logout.
            if (!context && op == ProgressRead::invalidations && result.outcome == "Busy" &&
                has_dedicated_remote_transfer_obligation(ports, s) && ports.state.sessions.find_by_client(peer) == &s)
                remove_peer(ports, peer);
            else
                terminate_session(ports, session);
            ports.send_control(peer, netpacket::packets::SessionRejectedPacket{result.outcome});
            if (!is_deferred_remote_exhausted_disconnect(ports, peer))
                r.disconnects.emplace_back(peer, 2);
        }
    });
    pump_refreshes(ports);
    auto now=ports.clock.utc();
    ports.state.sessions.for_each_by_id([&](GatewaySession &s) {
        if(!s.zone_peer || !s.remote_progress_consumer || !s.remote_progress_snapshot ||
           s.remote_next_invalidation_poll_utc>now || is_normal_disconnect_pending(ports,s)) return;
        const auto revision=s.remote_progress_snapshot->fields.at("ProgressRevision").as_int64();
        const bool background = !has_dedicated_remote_transfer_obligation(ports,s) && s.remote_batch_sequence_exhaustion != RemoteBatchSequenceExhaustionState::awaiting_invalidation_ack;
        if(begin_refresh(ports,ports.state.sessions.retain_by_id(s.session_id),revision,{},background))
            s.remote_next_invalidation_poll_utc=now+ports.config.progress_poll_interval;
    });
}
static bool terminal(Ports &ports, PeerKey peer, const gameshared::NormalProgressCommand &command,
                     const NormalCommandReply &r) {
    return ports.send_control(peer, netpacket::packets::ProgressTerminalPacket{
                                        2, command.operation, r.outcome, r.recorded,
                                        r.command_epoch ? r.command_epoch : command.command_epoch,
                                        command.sequence, r.next_sequence, r.progress_revision, r.message});
}
static void pump_commands(Ports &ports) {
    auto &r = *ports.progress;
    for (auto it = r.commands->begin(); it != r.commands->end();) {
        if (it->sent) {
            ++it;
            continue;
        }
        const auto &consumer = *it->consumer;
        auto identity = r.identities.find(consumer.auth_session_id);
        bool expired = ports.clock.monotonic() >= it->deadline;
        if (!expired && !acquire_user_lane(r,consumer.user_id,it->ticket)) {
            ++it;
            continue;
        }
        it->acquired = !expired;
        it->sent = true;
        NormalCommandReply refused;
        if (expired || identity == r.identities.end())
            refused.outcome = "Busy";
        else if (identity->second.stopped || identity->second.installed != it->consumer ||
                 !it->session->remote_progress_snapshot || it->session->remote_progress_consumer != it->consumer)
            refused.outcome = "ConsumerSuperseded";
        else if (r.gather_fences.held(consumer.user_id) || replacement_drain_held(r,consumer.user_id) || r.refresh_commits.pending(consumer.user_id)) {
            refused.outcome = "Busy";
            refused.command_epoch = it->command.command_epoch;
            refused.next_sequence = it->command.sequence;
        }
        else if (!identity->second.unknown_command.empty() && identity->second.unknown_command != it->frozen_request)
            refused.outcome = "Unknown";
        else
            refused.outcome.clear();
        if (!refused.outcome.empty()) {
            r.command_results->push(ports.state.generation, {it->id, std::move(refused)});
            ++it;
            continue;
        }
        auto &snap = it->session->remote_progress_snapshot->fields;
        auto version = static_cast<int>(snap.at("CatalogVersion").as_int64());
        auto fingerprint = std::string(snap.at("CatalogFingerprint").as_string());
        r.client.post("/api/progress/normal/command", normal_command_body(consumer, it->frozen_request),
                      r.command_stop.get_token(), ports.clock.monotonic(),
                      [queue = r.command_results, id = it->id, host = ports.state.generation, c = it->command,
                       consumer = it->consumer, version, fingerprint, started=std::chrono::steady_clock::now()](NormalHttpResult raw) {
                          NormalCommandReply result;
                          result.command_epoch = c.command_epoch;
                          result.next_sequence = c.sequence;
                          switch (raw.outcome) {
                          case NormalHttpOutcome::response:
                              result = decode_normal_command(raw.body, c, *consumer, version, fingerprint,true,raw.valid_response.get());
                              break;
                          case NormalHttpOutcome::busy:
                              result.outcome = "Busy";
                              break;
                          case NormalHttpOutcome::cancelled:
                              result.outcome = "Canceled";
                              break;
                          case NormalHttpOutcome::invalid_input:
                              result.outcome = "InvalidInput";
                              break;
                          case NormalHttpOutcome::unavailable:
                              break;
                          }
                          if(result.coordinator_invalid)
                              log_progress_failure("coordinator","CommandResponseInvalid",c.operation,started);
                          else if(result.outcome=="Unavailable")
                              log_progress_failure("coordinator","CommandResponseUnavailable",c.operation,started);
                          queue->push(host, {id, std::move(result)});
                      });
        ++it;
    }
}
static void drain_commands(Ports &ports) {
    auto &r = *ports.progress;
    r.command_results->drain(ports.state.generation, [&](auto completion) {
        auto it = std::ranges::find(*r.commands, completion.first, &PendingProgressCommand::id);
        if (it == r.commands->end())
            return;
        // The bridge permit and exact frozen command survive projection and the terminal callback.
        // The callback may queue work for a different session and invalidate vector iterators.
        auto pending = *it;
        struct ReleaseCommand {
            std::vector<PendingProgressCommand> &commands;
            std::uint64_t id;
            ~ReleaseCommand() {
                std::erase_if(commands,[this](const auto &item){return item.id==id;});
            }
        } release{*r.commands,pending.id};
        auto &s = *pending.session;
        auto &reply = completion.second;
        if (pending.acquired)
            r.active_users.erase(pending.consumer->user_id);
        if (s.client_peer != pending.peer || s.remote_attempt_generation != pending.generation ||
            s.ownership_fencing_token != pending.ownership_token ||
            s.remote_progress_consumer != pending.consumer ||
            ports.state.sessions.find_by_client(s.client_peer) != &s ||
            ports.state.sessions.find_by_id(s.session_id) != &s)
            return;
        auto identity = r.identities.find(pending.consumer->auth_session_id);
        if (identity == r.identities.end() || identity->second.installed != pending.consumer)
            return;
        auto &state = identity->second;
        if (reply.player && s.remote_progress_snapshot) {
            auto *value = s.remote_progress_snapshot->fields.if_contains("ProgressRevision");
            auto revision = value ? value->as_int64() : 0;
            if (revision == reply.progress_revision &&
                reply.player->fields != s.remote_progress_snapshot->fields) {
                log_progress_failure("coordinator","CommandSnapshotMismatch",pending.command.operation,
                                     std::chrono::steady_clock::now());
                reply.outcome = "Unavailable";
            }
            else if (revision < reply.progress_revision) {
                if (!project_remote_snapshot(ports, s, *reply.player, reply.domains, ProgressBatchKind::command,
                                             pending.command.operation, pending.command.command_epoch,
                                             pending.command.sequence)) {
                    terminate_session(ports, pending.session);
                    if (ports.disconnect)
                        ports.disconnect(s.client_peer);
                    return;
                }
                s.remote_progress_snapshot = reply.player;
                state.cached_revision = reply.progress_revision;
            }
        }
        if (reply.outcome == "Unavailable") {
            state.unknown_command = pending.frozen_request;
            if (ports.gameshared) complete_remote_adventure_operation(ports, s, pending.command, reply);
            return;
        }
        if (state.unknown_command == pending.frozen_request)
            state.unknown_command.clear();
        if (reply.outcome == "ConsumerSuperseded")
            state.stopped = true;
        if (reply.recorded && s.remote_command_epoch == reply.command_epoch)
            s.remote_next_sequence = std::max(s.remote_next_sequence, reply.next_sequence);
        static const std::set<std::string> required{"InvalidInput",       "IdempotencyConflict",
                                                    "SequenceOutOfOrder", "CommandEpochExpired",
                                                    "SessionExpired",     "ConsumerSuperseded"};
        if ((reply.recorded || required.contains(reply.outcome)) &&
            !terminal(ports, s.client_peer, pending.command, reply)) {
            terminate_session(ports, pending.session);
            if (ports.disconnect)
                ports.disconnect(s.client_peer);
            return;
        }
        if (ports.gameshared) complete_remote_adventure_operation(ports, s, pending.command, reply);
        if (s.remote_batch_sequence_exhaustion == RemoteBatchSequenceExhaustionState::awaiting_command_terminal)
            retire_exhausted(ports, pending.session);
    });
    pump_commands(ports);
}
bool try_queue_remote_command(Ports &ports, PeerKey peer, std::int32_t protocol, std::int64_t epoch,
                              std::int64_t sequence, std::int64_t revision,
                              gameshared::NormalProgressCommand c) {
    auto s = ports.state.sessions.retain_by_client(peer);
    if (!ports.progress || !s || !s->remote_progress_consumer || !s->remote_progress_snapshot ||
        !s->zone_peer || s->remote_batch_sequence_exhausted() || s->remote_batch_sequence == INT64_MAX)
        return true;
    c.command_epoch = epoch;
    c.sequence = sequence;
    c.expected_progress_revision = revision;
    if (protocol != 2 || !valid_progress_command(c)) {
        NormalCommandReply invalid;
        invalid.outcome = "InvalidInput";
        invalid.command_epoch = epoch;
        invalid.next_sequence = sequence;
        invalid.progress_revision = revision;
        terminal(ports, peer, c, invalid);
        return true;
    }
    if (c.operation == "Gather") {
        auto *zone = ports.state.zones.find_by_peer(*s->zone_peer);
        if (!zone || !ports.current_active_admission) return true;
        auto authority = ports.current_active_admission(*s, *zone);
        if (!authority) return true;
        if (!(epoch == s->remote_command_epoch && sequence < s->remote_next_sequence)) {
            auto result = begin_gather_permit(ports, *authority, c, s->current_transfer_sequence);
            if (result == GatherPermitBeginResult::refresh_busy)
                ports.send_control(peer, gather_refresh_busy_hint(c));
            return true;
        }
    }
    try_begin_verified_adventure_command(ports, *s, std::move(c));
    return true;
}
static void pump_registers(Ports &ports) {
    auto &r = *ports.progress;
    auto now = ports.clock.monotonic();
    r.client.pump(now);
    r.poll_client.pump(now);
    for (auto it = r.waiting.begin(); it != r.waiting.end();) {
        bool cancelled = it->cancellation.stop_requested();
        if (cancelled || now >= it->deadline) {
            it->completion.result.outcome = cancelled ? "Canceled" : "Busy";
            r.completed->push(ports.state.generation, std::move(it->completion));
            it = r.waiting.erase(it);
            continue;
        }
        if (!acquire_user_lane(r,it->completion.user,it->ticket)) {
            ++it;
            continue;
        }
        auto request = std::move(*it);
        it = r.waiting.erase(it);
        request.completion.acquired = true;
        AdmissionCompletion::Frozen current{request.body, request.fingerprint, request.version};
        auto identity = r.identities.find(request.completion.auth);
        if (identity == r.identities.end() || identity->second.claim != request.completion.claim) {
            request.completion.result.outcome = "ConsumerSuperseded";
            r.completed->push(ports.state.generation, std::move(request.completion));
            continue;
        }
        auto &entry = identity->second;
        auto fence = std::ranges::find_if(r.identities, [&](const auto &other) {
            const auto &peer = other.second;
            return peer.user == entry.user && (peer.stopped || (peer.unknown && peer.claim != entry.claim));
        });
        if (fence != r.identities.end()) {
            request.completion.result.outcome = fence->second.stopped ? "ConsumerSuperseded" : "Unknown";
            r.completed->push(ports.state.generation, std::move(request.completion));
            continue;
        }
        if (r.refresh_commits.pending(request.completion.user)) {
            request.completion.result.outcome="Busy";
            r.completed->push(ports.state.generation,std::move(request.completion));
            continue;
        }
        auto frozen = entry.unknown.value_or(current);
        if (frozen != current)
            request.completion.successor = std::move(current);
        request.completion.transmitted = frozen;
        r.client.post("/api/progress/normal/session", std::move(frozen.body), request.cancellation, now,
                      [queue = r.completed, host = ports.state.generation, c = std::move(request.completion),
                       version = frozen.version,
                       fingerprint = std::move(frozen.fingerprint), started=std::chrono::steady_clock::now()](NormalHttpResult reply) mutable {
                          switch (reply.outcome) {
                          case NormalHttpOutcome::response:
                              c.result = decode_normal_admission(reply.body, c.user, version, fingerprint,reply.valid_response.get());
                              break;
                          case NormalHttpOutcome::cancelled:
                              c.result.outcome = "Canceled";
                              break;
                          case NormalHttpOutcome::busy:
                              c.result.outcome = "Busy";
                              break;
                          case NormalHttpOutcome::invalid_input:
                              c.result.outcome = "InvalidInput";
                              break;
                          case NormalHttpOutcome::unavailable:
                              break;
                          }
                          if(c.result.outcome=="Unavailable")
                              log_progress_failure("coordinator","AdmissionResponseUnavailable","Register",started);
                          queue->push(host, std::move(c));
                      });
    }
}
bool is_deferred_remote_exhausted_disconnect(Ports &ports, PeerKey peer) {
    return ports.progress &&
           std::ranges::any_of(ports.progress->disconnects, [peer](const auto &d) { return d.first == peer; });
}
// RemoteGatewayAdmissionBridge.cs:1254-1262,1281-1290,1309-1338.
template <class Matches> static void cancel_admissions(Ports &ports, Matches matches, bool release = true) {
    if (!ports.progress || !ports.progress->admissions)
        return;
    auto &entries = *ports.progress->admissions;
    for (auto it = entries.begin(); it != entries.end();) {
        if (!matches(*it->session)) {
            ++it;
            continue;
        }
        auto pending = std::move(*it);
        it = entries.erase(it);
        pending.cancellation.request_stop();
        auto &s = *pending.session;
        if (!release || !s.ownership_fencing_token)
            continue;
        try {
            stores(ports).player_presence->try_remove(s.user_id, s.session_id, ports.config.gateway_id,
                                                      s.ownership_fencing_token);
        } catch (...) {
        }
        try {
            stores(ports).session_owners->try_release(s.session_id, ports.config.gateway_id,
                                                      s.ownership_fencing_token);
        } catch (...) {
        }
        s.ownership_fencing_token = 0;
        s.remote_progress_consumer.reset();
        s.remote_progress_snapshot.reset();
        s.remote_command_epoch = s.remote_next_sequence = s.remote_batch_sequence = 0;
        s.remote_batch_sequence_exhaustion = RemoteBatchSequenceExhaustionState::none;
    }
}
void set_progress_max_tracked_users_for_test(Ports &ports, std::size_t max_users) {
    if (ports.progress)
        ports.progress->max_tracked_users = max_users;
}
void register_progress(Ports &ports) {
    // GatewayExecutableRun.cs:176-183 and RemoteGatewayAdmissionBridge.cs:1378-1384.
    ports.on(Start::lifecycle, [&ports] {
        ports.progress = std::make_shared<ProgressRuntime>(ports.config);
        ports.progress->client.register_executor(ports);
        ports.progress->poll_client.register_executor(ports, "normal-progress-poll-http");
        std::cout << "Gateway progress timeouts: clientQueue=" << ports.config.client_queue_timeout.count()
                  << "s clientRequest=" << ports.config.request_timeout.count()
                  << "s coordinatorQueue=" << ports.config.coordinator_queue_timeout.count() << "s\n";
        auto &runtime = *ports.progress;
        // RemoteGatewayAdmissionBridge.cs       construction             disposal
        // 1378,1402                             Normal HTTP              last
        // 1385-1388,1398                        optional gather permits  second
        // 1391                                  placement transport      shared by both bridges
        // 1392,1401                             admissions               fifth
        // 1392,1397                             commands                 first
        // 1392,1399                             placements               third
        // 1392,1400                             transfer placements      fourth
        // The timeout log above is observable before these factories. The HTTP client
        // constructor opens no connection. Later stages borrow objects created here.
        if (ports.config.max_placements > 0 && ports.config.max_zones > 0)
            create_progress_gather_permits(ports, runtime.client, runtime);
        // RemoteGatewayAdmissionBridge.cs:1389-1392. Validate before constructing either placement bridge.
        auto handoff_key = gameshared::decode_handoff_secret(ports.config.handoff_secret);
        if (!handoff_key)
            throw std::runtime_error("Remote progress requires the transfer handoff credential.");
        runtime.placement_transport = create_progress_placement_transport(ports, runtime.client);
        runtime.admissions.emplace();
        runtime.commands.emplace();
        create_progress_placements(ports, runtime.placement_transport);

        create_progress_transfer_placements(ports, runtime.placement_transport, std::move(*handoff_key));
    });
    // GatewayExecutableRun.cs:312 and RemoteGatewayAdmissionBridge.cs:1395-1402:
    // the shared Normal client lives through admission shutdown.
    ports.on(Stop::admissions, [&ports] {
        cancel_admissions(ports, [](const GatewaySession &) { return true; });
        if (ports.progress) {
            ports.progress->command_stop.request_stop();
            ports.progress->placement_stop.request_stop();
            for (auto &entry : ports.progress->refreshes)
                entry.second.cancel.request_stop();
            ports.progress->waiting.clear();
            ports.progress->client.cancel_waiters();
            ports.progress->poll_client.cancel_waiters();
        }
    });
    ports.on(Stop::progress, [&ports] {
        if (!ports.progress)
            return;
        ports.progress->commands.reset();
        dispose_progress_gather_permits(ports);
        dispose_progress_placements(ports);

        dispose_progress_transfer_placements(ports);
        ports.progress->admissions.reset();
        ports.progress.reset();
    });
    ports.on(Stage::exhausted_disconnect, [&ports] {
        if (!ports.progress)
            return;
        auto &items = ports.progress->disconnects;
        for (auto i = items.size(); i-- > 0;) {
            if (--items[i].second > 0)
                continue;
            auto peer = items[i].first;
            items.erase(items.begin() + static_cast<std::ptrdiff_t>(i));
            if (ports.disconnect)
                ports.disconnect(peer);
        }
    });
    ports.on(Stage::remote_progress, [&ports] {
        if (!ports.progress)
            return;
        auto &runtime = *ports.progress;
        runtime.completed->drain(ports.state.generation, [&](AdmissionCompletion c) {
            --runtime.outstanding;
            if (c.acquired)
                runtime.active_users.erase(c.user);
            auto identity = runtime.identities.find(c.auth);
            if (identity != runtime.identities.end() && identity->second.claim == c.claim && c.transmitted) {
                if (c.result.outcome == "Unavailable" || c.result.outcome == "Canceled")
                    identity->second.unknown = c.transmitted;
                else
                    identity->second.unknown.reset();
            }
            auto retire_if_unused = [&](bool current_attempt) {
                if (current_attempt && c.result.outcome != "Unavailable" &&
                    (c.result.outcome != "Canceled" || !c.transmitted) &&
                    !identity->second.unknown && !identity->second.installed &&
                    !identity->second.stopped && identity->second.unknown_command.empty() &&
                    !runtime.gather_fences.held(identity->second.user) &&
                    !replacement_drain_held(runtime, identity->second.user))
                    runtime.identities.erase(identity);
            };
            auto &entries = *runtime.admissions;
            auto it = std::ranges::find(entries, c.generation, &PendingProgressAdmission::generation);
            if (it == entries.end() || it->session->remote_attempt_generation != c.generation) {
                const bool current_attempt = identity != runtime.identities.end() &&
                    identity->second.claim == c.claim && identity->second.latest_generation == c.generation;
                retire_if_unused(current_attempt);
                return;
            }
            auto s = it->session;
            if (c.successor && c.result.outcome == "Ok") {
                auto next = std::move(*c.successor);
                c.successor.reset();
                c.transmitted.reset();
                c.result = {};
                c.acquired = false;
                auto bytes = next.body.size();
                auto ticket = c.ticket;
                runtime.waiting.push_front({std::move(c), std::move(next.body), std::move(next.fingerprint),
                                            next.version, bytes, it->cancellation.get_token(),
                                            ports.clock.monotonic() + ports.config.coordinator_queue_timeout, ticket});
                ++runtime.outstanding;
                return;
            }
            auto owner = lookup_session_ownership_safe(ports, s->session_id, ports.clock.utc());
            const bool current_attempt = identity != runtime.identities.end() &&
                identity->second.claim == c.claim && identity->second.latest_generation == c.generation;
            bool revision_current = false;
            if (c.result.player && current_attempt) {
                const auto revision = c.result.player->fields.at("ProgressRevision").as_int64();
                revision_current = std::ranges::none_of(runtime.identities, [&](const auto &row) {
                    return row.second.user == c.user && row.second.installed && row.second.cached_revision > revision;
                });
            }
            if (current_attempt && revision_current && c.result.outcome == "Ok" && owner.status == SessionOwnershipStatus::owned_by_self &&
                owner.ownership.fencing_token == c.fence && s->ownership_fencing_token == c.fence) {
                entries.erase(it);
                s->remote_progress_consumer = std::make_shared<RemoteProgressConsumer>(
                    RemoteProgressConsumer{c.user, c.auth, c.result.session_epoch, c.result.consumer_epoch,
                                           c.claim, ports.config.gateway_id, c.fence});
                s->remote_progress_snapshot = std::move(c.result.player);
                if (identity != runtime.identities.end()) {
                    for (auto &[id, previous] : runtime.identities) {
                        if (id != c.auth && previous.user == c.user) previous.installed.reset();
                    }
                    identity->second.installed = s->remote_progress_consumer;
                    identity->second.cached_revision = s->remote_progress_snapshot->fields.at("ProgressRevision").as_int64();
                    identity->second.unknown.reset();
                    identity->second.unknown_command.clear();
                    identity->second.stopped = false;
                }
                s->remote_recovery_placement_hint = std::move(c.result.hint);
                s->remote_command_epoch = c.result.command_epoch;
                s->remote_next_sequence = c.result.next_sequence;
                start_remote_initial_zone_join(ports, std::move(s));
                return;
            }
            cancel_admissions(ports, [&](const GatewaySession &session) { return &session == s.get(); });
            retire_if_unused(current_attempt);
            auto peer = s->client_peer;
            release_fresh_auth_drain_session(ports, *s);
            terminate_session(ports, s);
            ports.send_control(peer, netpacket::packets::SessionRejectedPacket{
                                         c.result.outcome == "PlacementDrainRequired" ? "RecoveryRequired"
                                                                                      : "ProgressUnavailable"});
            if (!is_deferred_remote_exhausted_disconnect(ports, peer))
                runtime.disconnects.emplace_back(peer, 2);
        });
        pump_registers(ports);
        drain_placements(ports);
        drain_gather_projection_candidates(ports);
        drain_gather_permit_recovery_projections(ports);
        drain_refreshes(ports);
        drain_commands(ports);
        drain_remote_guild_completions(ports);
        drain_remote_friend_completions(ports);
    });
}
static std::string new_claim(Entropy &entropy) {
    std::array<std::byte, 16> bytes;
    entropy.fill(bytes);
    bytes[6] = (bytes[6] & std::byte{0x0f}) | std::byte{0x40};
    bytes[8] = (bytes[8] & std::byte{0x3f}) | std::byte{0x80};
    constexpr char hex[] = "0123456789abcdef";
    std::string claim;
    for (std::size_t i = 0; i < bytes.size(); ++i) {
        if (i == 4 || i == 6 || i == 8 || i == 10)
            claim += '-';
        auto n = std::to_integer<unsigned>(bytes[i]);
        claim += hex[n >> 4];
        claim += hex[n & 15];
    }
    return claim;
}
std::string game_log_server_id() { return common::resolve_server_id("gateway", {"POD_NAME", "GATEWAY_ID"}); }
void record_zone_join_event(Ports &ports, const GatewaySession &session, const ZoneConnection &zone,
                            const common::LogSink &sink) noexcept {
    try {
        static const auto server = game_log_server_id();
        common::StructuredEvent event;
        event.source = "gateway";
        event.server_id = server;
        event.event = "Zone.Join";
        event.outcome = "accepted";
        event.player_id = session.user_id;
        event.operation_id = new_claim(ports.entropy);
        event.session_id = session.session_id;
        event.zone_id = std::to_string(zone.zone_id);
        event.extra = {{"zoneName", zone.zone_name}, {"zoneGeneration", zone.zone_generation}};
        common::write_event(event, sink);
    } catch (...) {
        // A log sink failure must not abort zone admission.
    }
}
bool try_begin_hello(Ports &ports, std::shared_ptr<GatewaySession> s, RemoteProgressAuthMetadata auth,
                     std::int32_t version, std::string fingerprint) {
    auto *runtime = ports.progress.get();
    if (!runtime || !runtime->admissions || !s || s->session_id != auth.auth_session_id ||
        s->user_id != auth.user_id || s->ownership_fencing_token || runtime->admissions->size() >= 32)
        return false;
    SessionOwnership owner;
    try {
        if (!stores(ports).session_owners->try_acquire(s->session_id, ports.config.gateway_id, -1,
                                                       ports.clock.utc(), ports.config.admission_lease(),
                                                       owner))
            return false;
    } catch (...) {
        return false;
    }
    s->ownership_fencing_token = owner.fencing_token;
    schedule_ownership_renewal(*s, ports.clock.utc(), ports.config.admission_lease());
    try {
        if (!progress_guid(s->session_id) ||
            !progress_nonblank(auth.user_id,512,128) || !progress_nonblank(ports.config.gateway_id,512,128) || version <= 0 ||
            !progress_nonblank(fingerprint) || owner.fencing_token <= 0 ||
            runtime->outstanding + static_cast<std::size_t>(std::ranges::count_if(runtime->refreshes, [](const auto &v) { return !v.second.background_poll; })) >= 32) {
            release_session_ownership(ports, *s);
            return false;
        }
        if (runtime->next_attempt == INT64_MAX) {
            release_session_ownership(ports, *s);
            return false;
        }
        auto it = runtime->identities.find(s->session_id);
        if (it == runtime->identities.end()) {
            if (runtime->identities.size() >= runtime->max_tracked_users) {
                release_session_ownership(ports, *s);
                return false;
            }
            it = runtime->identities
                     .emplace(s->session_id, AdmissionIdentity{s->user_id, new_claim(ports.entropy)})
                     .first;
        } else if (it->second.user != s->user_id) {
            release_session_ownership(ports, *s);
            return false;
        }
        it->second.forget_when_retired = false;
        auto claim = it->second.claim;
        auto body =
            normal_session_body(s->user_id, s->session_id, claim, ports.config.gateway_id, owner.fencing_token);
        auto generation = ++runtime->next_attempt;
        it->second.latest_generation = generation;
        runtime->admissions->push_back({s, generation, {}});
        auto token = runtime->admissions->back().cancellation.get_token();
        // RemoteProgressCoordinator.cs:319,1069: capacity counts the serialized coordinator request.
        auto estimate = std::string("{\"UserId\":") + progress_json_string(s->user_id) +
                        ",\"AuthSessionId\":" + progress_json_string(s->session_id) +
                        ",\"ConsumerClaimId\":" + progress_json_string(claim) +
                        ",\"GatewayInstanceId\":" + progress_json_string(ports.config.gateway_id) +
                        ",\"RoutingOwnerFencingToken\":" + std::to_string(owner.fencing_token) +
                        ",\"CatalogVersion\":" + std::to_string(version) +
                        ",\"CatalogFingerprint\":" + progress_json_string(fingerprint) + "}";
        auto ticket = ++runtime->next_ticket;
        AdmissionCompletion completion{generation, owner.fencing_token, s->user_id, s->session_id, claim, {},
                                       false, {}, {}, ticket};
        if (!user_queue_has_room(*runtime, s->user_id, estimate.size())) {
            completion.result.outcome = estimate.size() > 32768 ? "InvalidInput" : "Busy";
            runtime->completed->push(ports.state.generation, std::move(completion));
        } else {
            runtime->waiting.push_back({std::move(completion), std::move(body), std::move(fingerprint), version,
                                        estimate.size(), token,
                                        ports.clock.monotonic() + ports.config.coordinator_queue_timeout, ticket});
            pump_registers(ports);
        }
        ++runtime->outstanding;
        s->progress_poll_failure_started.reset();
        s->remote_attempt_generation = generation;
        return true;
    } catch (...) {
        std::erase_if(*runtime->admissions, [&](const auto &entry) { return entry.session == s; });
        release_session_ownership(ports, *s);
        return false;
    }
}
void cancel_peer(Ports &ports, PeerKey peer) {
    cancel_admissions(ports, [peer](const GatewaySession &s) { return s.client_peer == peer; });
}
void cancel_auth_session(Ports &ports, std::string_view id) {
    cancel_admissions(ports, [id](const GatewaySession &s) { return s.session_id == id; });
}
void cancel_progress_commands(Ports &, const GatewaySession &) noexcept {
    // RemoteProgressCommandBridge.cs:46-51. Cancel leaves the frozen command and its callback permit in place.
    // A late completion is still queued. Its captured session and generation determine whether it may apply.
}
void cancel_session(Ports &ports, const GatewaySession &s) {
    cancel_admissions(ports, [&s](const GatewaySession &pending) { return &s == &pending; }, false);
}
void disconnect_session(Ports &ports, const std::shared_ptr<GatewaySession> &s) {
    if (!s)
        return;
    cancel_session(ports, *s);
    ports.state.sessions.unregister_id(s->session_id, s.get());
    if (ports.progress && s->remote_progress_consumer) {
        auto &identities = ports.progress->identities;
        auto it = identities.find(s->session_id);
        if (it != identities.end() && !it->second.unknown && it->second.installed == s->remote_progress_consumer) {
            it->second.forget_when_retired = true;
            retire_progress_consumer(*ports.progress, *s->remote_progress_consumer);
        }
    }
    if (!s->ownership_fencing_token)
        return;
    release_session_ownership(ports, *s);
    s->remote_progress_consumer.reset();
    s->remote_progress_snapshot.reset();
    s->remote_command_epoch = s->remote_next_sequence = s->remote_batch_sequence = 0;
    s->remote_batch_sequence_exhaustion = RemoteBatchSequenceExhaustionState::none;
}
} // namespace seamless::gateway
namespace seamless::gateway {
// RemoteGatewayAdmissionBridge.cs:1392,1399.
void open_progress_placement_bridge(Ports &ports, const std::shared_ptr<NormalPlacementTransport> &transport) {
    if (!transport)
        throw std::invalid_argument("Missing Normal placement transport");
    ports.progress->placements.emplace([&ports] { return new_claim(ports.entropy); },
                                       ports.config.effective_progress_placement_limit());
}
void close_progress_placement_bridge(Ports &ports) noexcept {
    if (ports.progress)
        ports.progress->placements.reset();
}
bool try_begin_verified_adventure_command(Ports &ports, GatewaySession &session, gameshared::NormalProgressCommand c) {
    auto peer = session.client_peer;
    auto s = ports.state.sessions.retain_by_client(peer);
    if (!ports.progress || !s || s.get() != &session || !s->remote_progress_consumer || !s->remote_progress_snapshot)
        return false;
    auto &r = *ports.progress;
    if (!valid_progress_command(c)) return false;
    auto frozen = frozen_command_json(c);
    auto other = std::ranges::find(*r.commands, s, &PendingProgressCommand::session);
    if (other != r.commands->end()) return other->frozen_request == frozen;
    if (r.commands->size() >= 32) return false;
    const bool room = user_queue_has_room(r, s->user_id, frozen.size());
    r.commands->push_back({s, s->remote_attempt_generation, s->ownership_fencing_token, std::move(frozen),
                           std::move(c), s->remote_progress_consumer, peer, ++r.next_command,
                           ports.clock.monotonic() + ports.config.coordinator_queue_timeout, ++r.next_ticket});
    if (!room) {
        auto &pending = r.commands->back();
        pending.sent = true;
        NormalCommandReply busy;
        busy.outcome = "Busy";
        r.command_results->push(ports.state.generation,{pending.id,std::move(busy)});
    } else pump_commands(ports);
    return true;
}
} // namespace seamless::gateway
namespace seamless::gateway {
bool has_progress_replacement_drain(const ProgressRuntime &r, std::string_view user,
                                    const std::shared_ptr<void> &lease) {
    const auto token=r.replacement_drains.find(user);
    return lease && token!=r.replacement_drains.end() && token->second.lock()==lease;
}
static bool can_drain_progress_consumer(ProgressRuntime &r, const RemoteProgressConsumer &c) {
    const auto identity=r.identities.find(c.auth_session_id);
    if(identity==r.identities.end() || identity->second.stopped || !identity->second.installed ||
       *identity->second.installed!=c || replacement_drain_held(r,c.user_id) || r.refresh_commits.pending(c.user_id) || r.active_users.contains(c.user_id))
        return false;
    const auto user=c.user_id;
    if(std::ranges::any_of(r.identities,[&](const auto &pair) {
        return pair.second.user==user && (pair.second.unknown || !pair.second.unknown_command.empty());
    }) || std::ranges::any_of(r.refreshes,[&](const auto &pair){return pair.second.consumer->user_id==user;}) ||
        std::ranges::any_of(r.waiting,[&](const auto &reg){return reg.completion.user==user;}) ||
        (r.commands && std::ranges::any_of(*r.commands,[&](const auto &cmd){return cmd.consumer->user_id==user && (!cmd.sent || cmd.acquired);})))
        return false;
    return true;
}
bool try_retire_recovered_progress(Ports &ports, const GatewaySession &session) {
    if (!ports.progress || !session.remote_progress_consumer)
        return false;
    auto &runtime = *ports.progress;
    const auto &consumer = *session.remote_progress_consumer;
    if (!can_drain_progress_consumer(runtime, consumer) || !retire_progress_consumer(runtime, consumer))
        return false;
    runtime.identities.erase(consumer.auth_session_id);
    return true;
}
std::shared_ptr<void> acquire_progress_replacement_drain(ProgressRuntime &r, const RemoteProgressConsumer &c) {
    if (!can_drain_progress_consumer(r, c))
        return {};
    auto lease=std::make_shared<RemoteProgressConsumer>(c);
    r.replacement_drains.insert_or_assign(c.user_id,lease);
    return lease;
}
bool retire_progress_consumer(ProgressRuntime &runtime, const RemoteProgressConsumer &consumer) {
    auto it = runtime.identities.find(consumer.auth_session_id);
    if (it == runtime.identities.end() || !it->second.installed || *it->second.installed != consumer)
        return false;
    if (!it->second.unknown_command.empty() || runtime.gather_fences.held(consumer.user_id) ||
        replacement_drain_held(runtime, consumer.user_id) ||
        std::ranges::any_of(runtime.identities, [&](const auto &row) {
            return row.second.user == consumer.user_id && row.second.unknown.has_value();
        })) return false;
    // Session snapshots belong to their sessions. Clearing the coordinator's installed
    // consumer makes those snapshots unavailable to command, refresh and permit authority.
    it->second.installed.reset();
    it->second.cached_revision = 0;
    it->second.stopped = false;
    if (it->second.forget_when_retired) runtime.identities.erase(it);
    return true;
}
bool has_progress_gather_fence(const ProgressRuntime &runtime, const RemoteProgressConsumer &current,
                               const std::shared_ptr<void> &lease) {
    const auto it = runtime.identities.find(current.auth_session_id);
    return it != runtime.identities.end() && it->second.installed &&
           *it->second.installed == current && runtime.gather_fences.matches(current.user_id, lease);
}
std::shared_ptr<void> acquire_progress_gather_fence(ProgressRuntime &r, const RemoteProgressConsumer &c,
    std::int64_t epoch, std::int64_t sequence, std::string_view hash, bool &refresh_busy) {
    GatherFenceConditions state;
    auto id=r.identities.find(c.auth_session_id);
    if(id!=r.identities.end()) {
        const auto &identity=id->second;
        state.matching_consumer=identity.installed && *identity.installed==c;
        state.stopped=identity.stopped;
        state.unknown_command=!identity.unknown_command.empty();
    }
    state.unknown_admission=std::ranges::any_of(r.identities,[&](const auto &pair){
        return pair.second.user==c.user_id && pair.second.unknown.has_value();
    });
    state.refresh_reserved=std::ranges::any_of(r.refreshes,[&](const auto &pair){
        return pair.second.consumer->user_id==c.user_id;
    });
    state.pending_refresh_commit=r.refresh_commits.pending(c.user_id);
    state.serial_busy=r.active_users.contains(c.user_id);
    if(r.commands) for(const auto &cmd:*r.commands) {
        if(cmd.consumer->user_id!=c.user_id) continue;
        state.normal_active |= cmd.acquired;
        state.waiting |= !cmd.sent;
    }
    state.waiting |= std::ranges::any_of(r.waiting,[&](const auto &work){return work.completion.user==c.user_id;});
    return r.gather_fences.acquire(c,epoch,sequence,hash,state,refresh_busy);
}
}
