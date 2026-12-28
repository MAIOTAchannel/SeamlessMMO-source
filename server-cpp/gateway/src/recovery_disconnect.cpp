#include <seamless/gateway/ports.hpp>
#include <seamless/common/crypto.hpp>
#include <seamless/gateway/recovery_disconnect.hpp>
#include <seamless/gateway/recovery_lifecycle.hpp>
#include <seamless/gateway/gameshared.hpp>
#include <seamless/gateway/progress.hpp>
#include <unordered_map>
#include <unordered_set>
#include <seamless/gateway/recovery_admission.hpp>
#include <seamless/gateway/session.hpp>
#include <seamless/gateway/social.hpp>
#include <seamless/gateway/transfer.hpp>
#include <seamless/gateway/metrics.hpp>
#include <limits>
#include <map>
namespace seamless::gateway {
struct DisconnectIntent {
    std::shared_ptr<GatewaySession> session;
    std::uint64_t generation{};
    std::optional<ActiveAdmissionSnapshot> source, frozen;
    std::string retirement;
    // Runs only while the retirement cannot start for a reason other than local pacing.
    // The clock for a started retirement is NormalRetirement::last_progress.
    std::optional<std::chrono::steady_clock::time_point> waiting_since;
    common::AuthTime next{minimum_utc};
    unsigned exponent{};
    bool recovery{}, ownership_lost{};
};
struct DisconnectLedger {
    OrderedIndex<std::string,std::shared_ptr<GatewaySession>> retained;
    OrderedIndex<std::string,std::shared_ptr<DisconnectIntent>> intents;
    std::unordered_set<const GatewaySession*> replacement_only;
    std::string last_started_zone; // Starts resume with the Zone after this one.
};
namespace {
DisconnectLedger *disconnects(Ports &p) {
    auto ledger=admission_ledger(p);
    return ledger ? ledger->disconnects.get() : nullptr;
}
bool capacity(Ports &p,const DisconnectLedger &d) {
    return d.intents.size() < static_cast<std::size_t>(p.config.max_placements)*p.config.max_zones;
}
// The admission is still held but its zone is not registered right now: a zone that is only reconnecting
// (link blip, or a ZoneManager entry revived with the same generation) comes back under the registration the
// admission was committed with, so the normal retirement can still run. The 30 s deadline in
// pump_normal_disconnects hands the logout to recovery if it never returns. A zone that is registered under
// another generation restarted, and the retirement can no longer be proven.
bool awaiting_zone_reconnect(Ports &p,const GatewaySession &s) {
    ActiveAdmissionSnapshot held;
    if(!try_get_frozen_active_admission(p,s,held)) return false;
    auto z=p.state.zones.find_by_manager(held.zone_id);
    return !z || !is_current_zone_registration(p,*z);
}
}
bool is_normal_disconnect_pending(Ports &p,const GatewaySession &s) {
    auto d=disconnects(p);
    return d && d->retained.get(s.user_id).get()==&s && !pending_normal_replacement(p,s.user_id) &&
        !d->replacement_only.contains(&s);
}
bool is_normal_disconnect_user_pending(Ports &p,std::string_view user) {
    auto d=disconnects(p);
    if(!d) return false;
    if(d->intents.get(user)) return true;
    auto retained=d->retained.get(user);
    return retained && is_normal_disconnect_pending(p,*retained);
}
bool is_normal_disconnect_handed_to_recovery(Ports &p,std::string_view user) {
    auto d=disconnects(p);
    auto intent=d ? d->intents.get(user) : nullptr;
    return intent && intent->recovery;
}
bool is_normal_disconnect_ownership_lost(Ports &p,const GatewaySession &s) {
    auto d=disconnects(p);
    auto intent=d ? d->intents.get(s.user_id) : nullptr;
    if(intent && intent->session.get()==&s && intent->ownership_lost) return true;
    return disconnect_owner_lost(false,is_normal_disconnect_pending(p,s),[&]{return has_lost_transfer_session_owner(p,s);});
}
bool record_normal_disconnect_ownership_loss(Ports &p,const GatewaySession &s) {
    auto d=disconnects(p);
    auto intent=d ? d->intents.get(s.user_id) : nullptr;
    if(!intent || intent->session.get()!=&s) return false;
    intent->recovery=true;
    intent->ownership_lost=true;
    if(has_dedicated_remote_transfer_obligation(p,s))
        p.state.sessions.unregister_id(s.session_id,&s);
    if(!intent->retirement.empty()) fail_replacement(p,s.user_id,intent->retirement);
    return true;
}
std::vector<std::shared_ptr<GatewaySession>> retained_normal_replacement_sources(Ports &p) {
    std::vector<std::shared_ptr<GatewaySession>> result;
    if(auto d=disconnects(p))
        for(const auto &[user,s]:d->retained) result.push_back(s);
    return result;
}
void remove_retained_normal_replacement_source(Ports &p,const GatewaySession &s) {
    auto d=disconnects(p);
    if(d && d->retained.get(s.user_id).get()==&s) {
        d->replacement_only.erase(&s);
        d->retained.erase(s.user_id);
    }
}
bool try_retain_normal_replacement_source(Ports &p,const std::shared_ptr<GatewaySession> &s,
                                          bool client_disconnected) {
    auto l=admission_ledger(p);
    if(!l || !s) return false;
    const bool transferring=has_dedicated_remote_transfer_obligation(p,*s);
    const bool replacement_only=s->remote_batch_sequence_exhausted() ||
        s->remote_batch_sequence==std::numeric_limits<std::int64_t>::max();
    if(transferring && (!client_disconnected || replacement_only || has_lost_transfer_session_owner(p,*s)))
        return false;
    ActiveAdmissionSnapshot source;
    bool frozen=false;
    if(!transferring) {
        frozen=!(try_get_unique_active_admission_by_user(p,s->user_id,source) &&
            try_resolve_normal_replacement_source_session(p,source)==s);
        if(frozen && (p.state.sessions.find_by_id(s->session_id)!=s.get() ||
            !try_get_frozen_active_admission(p,*s,source))) return false;
    }
    if(!l->disconnects) l->disconnects=std::make_shared<DisconnectLedger>();
    auto &d=*l->disconnects;
    if(auto old=d.retained.get(s->user_id); old && old!=s) return false;
    if(replacement_only && frozen) return false;
    d.retained.set(s->user_id,s);
    if(replacement_only) d.replacement_only.insert(s.get());
    else if(!d.intents.get(s->user_id) && capacity(p,d)) {
        auto intent=std::make_shared<DisconnectIntent>();
        intent->session=s;
        intent->generation=p.state.generation;
        // A pending transfer can still change the active placement. Capture it once the
        // transfer obligation clears.
        if(!transferring) {
            if(frozen) intent->waiting_since=p.clock.monotonic();
            intent->frozen=source;
            intent->recovery=frozen && !awaiting_zone_reconnect(p,*s);
            if(!frozen) intent->source=source;
        }
        d.intents.set(s->user_id,intent);
    }
    cancel_progress_commands(p,*s);
    s->remote_guild_consumer.reset();
    s->remote_guild_snapshot.reset();
    s->remote_guild_post_command.reset();
    l->pending.erase(s->session_id);
    auto &queries=p.state.routes.queries;
    if(auto it=queries.find(s->session_id);it!=queries.end()) {
        if(it->second.query_version==INT32_MAX) throw std::overflow_error("Zone query version overflow");
        if(auto current=p.state.sessions.find_by_id(s->session_id))
            current->last_zone_query_version=std::max(current->last_zone_query_version,it->second.query_version+1);
        queries.erase(it);
    }
    if(p.state.sessions.find_by_client(s->client_peer)==s.get()) p.state.sessions.erase_client(s->client_peer);
    if(transferring) disconnect_remote_transfer_client(p,*s);
    if(replacement_only) p.state.sessions.unregister_id(s->session_id,s.get());
    else try {
        stores(p).player_presence->try_remove(s->user_id,s->session_id,p.config.gateway_id,s->ownership_fencing_token);
    } catch(const std::exception &) {
        if(p.metrics) p.metrics->at("gateway_realtime_effect_failures_total").add(1,{"presence_remove","exception"});
    }
    remove_guild_progress_session(p,s->session_id);
    remove_last_guild_invite_revision(p,s->session_id);
    remove_party_reconcile_session(p,s->session_id);
    remove_skill_execution_session(p,s->session_id);
    p.state.peers.unlink_all(s->client_peer);
    std::string group;
    if(handle_party_disconnect(p,s->user_id,group)) broadcast_party_state(p,group);
    if(handle_guild_disconnect(p,s->user_id,group)) broadcast_guild_state(p,group);
    forget_chat(p,s->user_id);
    return true;
}
// GatewayServer.cs:5857-5883, after the placement retirement proof is obtained.
void detach_retired_normal_source(Ports &p,const std::shared_ptr<GatewaySession> &session) {
    if(!session) throw std::invalid_argument("Frozen source session is unavailable.");
    auto &s=*session;
    remove_retained_normal_replacement_source(p,s);
    disconnect_session(p,session);
    cancel_progress_commands(p,s);
    if(auto l=admission_ledger(p)) l->pending.erase(s.session_id);
    auto &queries=p.state.routes.queries;
    if(auto it=queries.find(s.session_id);it!=queries.end()) {
        if(it->second.query_version==INT32_MAX) throw std::overflow_error("Zone query version overflow");
        if(auto current=p.state.sessions.find_by_id(s.session_id))
            current->last_zone_query_version=std::max(current->last_zone_query_version,it->second.query_version+1);
        queries.erase(it);
    }
    remove_guild_progress_session(p,s.session_id);
    remove_last_guild_invite_revision(p,s.session_id);
    remove_party_reconcile_session(p,s.session_id);
    remove_skill_execution_session(p,s.session_id);
    p.state.sessions.gameplay_bindings.erase(s.session_id);
    if(p.state.sessions.find_by_client(s.client_peer)==&s) p.state.sessions.erase_client(s.client_peer);
    p.state.sessions.unregister_id(s.session_id,&s);
    p.state.peers.unlink_all(s.client_peer);
    std::string group;
    if(handle_party_disconnect(p,s.user_id,group)) broadcast_party_state(p,group);
    if(handle_guild_disconnect(p,s.user_id,group)) broadcast_guild_state(p,group);
    forget_chat(p,s.user_id);
    release_session_ownership(p,s);
}
namespace {
bool same_commit(const ActiveAdmissionSnapshot &a,const ActiveAdmissionSnapshot &b) {
    auto fields=[](const auto &s) {
        return std::tie(s.session_id,s.user_id,s.auth_session_id,s.session_epoch,s.consumer_epoch,
            s.consumer_claim_id,s.gateway_instance_id,s.routing_owner_fencing_token,s.placement_id,
            s.zone_id,s.zone_name,s.zone_generation,s.admission_attempt_id,s.admission_purpose,s.transfer_id);
    };
    return fields(a)==fields(b);
}
}
bool try_retire_recovered_initial_disconnect(Ports &p, std::string_view user, std::string_view incoming_auth) {
    auto d = disconnects(p);
    auto intent = d ? d->intents.get(user) : nullptr;
    if (!intent || !intent->recovery || intent->ownership_lost || intent->generation != p.state.generation ||
        !intent->frozen || !intent->retirement.empty())
        return false;
    const auto &old = *intent->frozen;
    auto session = intent->session;
    if (!session || d->retained.get(user) != session || old.user_id != user || old.auth_session_id == incoming_auth ||
        old.admission_purpose != "Initial" || !old.transfer_id.empty() || old.gateway_instance_id != p.config.gateway_id ||
        old.routing_owner_fencing_token <= 0 || old.routing_owner_fencing_token != session->ownership_fencing_token ||
        p.state.sessions.find_by_id(old.session_id) != session.get() || p.state.sessions.find_by_client(session->client_peer) == session.get() ||
        !p.peer_connection_state || !peer_was_disconnected(p.peer_connection_state(session->client_peer)) ||
        session->is_transfer_pending || session->pending_transfer_zone_peer || has_dedicated_remote_transfer_obligation(p, *session) ||
        pending_normal_replacement(p, old.user_id) ||
        (has_active_replacement(p, user) && !has_failed_disconnect_retirement(p, old, *session)) ||
        has_active(p, user) || has_local_gather_permit(p, user))
        return false;
    ActiveAdmissionSnapshot frozen;
    auto zone = p.state.zones.find_by_manager(old.zone_id);
    if (!zone || !is_current_zone_registration(p, *zone) || zone->zone_name != old.zone_name ||
        !try_get_frozen_active_admission(p, *session, frozen) || !same_commit(old, frozen) ||
        !has_completed_initial_close(p, old, *zone))
        return false;
    auto ledger = admission_ledger(p);
    if (ledger->pending.get(old.session_id) || ledger->commits.get(old.session_id) || !p.stores || !p.stores->session_owners)
        return false;
    try {
        const auto owner = p.stores->session_owners->lookup(old.auth_session_id, p.config.gateway_id, p.clock.utc());
        if (owner.status != SessionOwnershipStatus::owned_by_self || owner.ownership.fencing_token != old.routing_owner_fencing_token)
            return false;
    } catch (const std::exception &) {
        return false;
    }
    // Zone recovery closed this exact placement, so the retirement that its restart failed has nothing left to
    // protect. Its drain lease would block the Progress step below.
    if (has_active_replacement(p, user) && !discard_failed_disconnect_retirement(p, old, *session))
        return false;
    // The lifecycle ACK still uses the old session lease. Only retire the disconnected gameplay identity.
    if (!try_retire_recovered_progress(p, *session))
        return false;
    // The main tick checked the unique frozen tuple above. No callback runs between the check and erase.
    ledger->active.erase(frozen.placement_id);
    p.state.sessions.unregister_id(session->session_id, session.get());
    remove_retained_normal_replacement_source(p, *session);
    d->intents.erase(old.user_id);
    return true;
}

std::size_t normal_disconnects_in_progress(Ports &p) {
    auto d=disconnects(p);
    if(!d) return 0;
    std::size_t count=0;
    for(const auto &[user,i]:d->intents) if(!i->recovery) ++count;
    return count;
}
void pump_normal_disconnects(Ports &p) {
    auto d=disconnects(p);
    if(!d) return;
    const auto now=p.clock.utc();
    const auto steady_now=p.clock.monotonic();
    // Only per-Zone shares limit what is active. A total limit could be used up by Zones that do not answer.
    constexpr unsigned starts_per_tick=8, max_active_per_zone=32;
    const auto zone_limit=std::min(max_active_per_zone,static_cast<unsigned>(std::max(1,p.config.max_placements)));
    std::unordered_map<std::string,unsigned> active_by_zone;
    for(const auto &[user,i]:d->intents)
        if(!i->recovery && !i->retirement.empty()) ++active_by_zone[i->source->zone_id];
    std::map<std::string,std::vector<std::shared_ptr<DisconnectIntent>>> startable;
    for(auto &s:retained_normal_replacement_sources(p)) {
        if(is_normal_disconnect_pending(p,*s) && !d->intents.get(s->user_id) && capacity(p,*d)) {
            auto intent=std::make_shared<DisconnectIntent>();
            intent->session=s;intent->generation=p.state.generation;
            d->intents.set(s->user_id,intent);
        }
    }
    std::vector<std::shared_ptr<DisconnectIntent>> intents;
    for(const auto &[user,i]:d->intents) intents.push_back(i);
    auto retry=[&](DisconnectIntent &i) {
        if(!i.waiting_since) i.waiting_since=steady_now;
        if(steady_now-*i.waiting_since>=disconnect_stall_timeout) {
            i.recovery=true;
            return;
        }
        const auto exponent=std::min(i.exponent,5u);
        i.exponent=std::min(exponent+1,5u);
        i.next=now+std::chrono::milliseconds(std::min(100u<<exponent,2000u));
    };
    for(auto &i:intents) {
        auto &s=*i->session;
        bool retained=d->retained.get(s.user_id)==i->session;
        if(i->ownership_lost && retained) {
            remove_retained_normal_replacement_source(p,s);
            p.state.sessions.unregister_id(s.session_id,&s);
            retained=false;
        }
        // After an ownership loss nothing here may finish the logout, so a failed retirement ends the intent too.
        if(!retained && (i->retirement.empty() || !has_active_replacement(p,s.user_id) ||
           (i->ownership_lost &&
            disconnect_retirement_status(p,s.user_id,i->retirement)==DisconnectRetirementStatus::failed))) {
            d->intents.erase(s.user_id);continue;
        }
        // A stalled retirement keeps retrying after the handoff. Forget it once it can no longer finish.
        if(i->recovery && !i->ownership_lost && !i->retirement.empty() &&
           disconnect_retirement_status(p,s.user_id,i->retirement)==DisconnectRetirementStatus::failed)
            i->retirement.clear();
        if(i->generation!=p.state.generation || i->recovery) continue;
        if(i->retirement.empty() &&
           !continue_disconnect_retirement(i->recovery,[&]{return consume_transfer_obligation_for_disconnect(p,s);})) continue;
        if(!i->retirement.empty()) {
            const auto status=disconnect_retirement_status(p,s.user_id,i->retirement);
            if(status==DisconnectRetirementStatus::progressing) continue;
            --active_by_zone[i->source->zone_id];
            if(status==DisconnectRetirementStatus::missing) {
                if(!has_active_replacement(p,s.user_id)) {
                    d->intents.erase(s.user_id);
                    continue;
                }
                // Another replacement now holds this user. Give it the usual time to finish.
                if(!i->waiting_since) i->waiting_since=steady_now;
                if(steady_now-*i->waiting_since<disconnect_stall_timeout) continue;
            }
            i->recovery=true;
            // Do not fail a merely stalled retirement: the Zone may already have closed its side, and
            // a failed one rejects the late replies, which would lock the user out of this Gateway.
            if(status!=DisconnectRetirementStatus::stalled) i->retirement.clear();
            continue;
        }
        ActiveAdmissionSnapshot current;
        const bool has_current = retained && try_get_unique_active_admission_by_user(p,s.user_id,current);
        if(retained && !has_current && awaiting_zone_reconnect(p,s)) {
            if(now>=i->next || (i->waiting_since && steady_now-*i->waiting_since>=disconnect_stall_timeout))
                retry(*i);
            continue;
        }
        if(now<i->next) continue;
        if(!has_current ||
           try_resolve_normal_replacement_source_session(p,current)!=i->session ||
           (i->source && !same_commit(*i->source,current)) || (i->frozen && !same_commit(*i->frozen,current))) {
            i->recovery=true;continue;
        }
        i->source=current;
        if(!i->frozen) i->frozen=current;
        auto z=p.state.zones.find_by_manager(current.zone_id);
        if(!z || !is_current_zone_registration(p,*z) || z->zone_name!=current.zone_name || z->zone_generation!=current.zone_generation) {
            i->recovery=true;continue;
        }
        startable[current.zone_id].push_back(i);
    }
    // One start per Zone and round. The next tick continues with the following Zone.
    unsigned starts_left=starts_per_tick;
    std::size_t round=0;
    auto zone=startable.upper_bound(d->last_started_zone);
    for(bool any=!startable.empty();any && starts_left;++round) {
        any=false;
        for(std::size_t n=startable.size();n && starts_left;--n,++zone) {
            if(zone==startable.end()) zone=startable.begin();
            auto &zone_active=active_by_zone[zone->first];
            if(round>=zone->second.size() || zone_active>=zone_limit) continue;
            any=true;
            --starts_left;
            d->last_started_zone=zone->first;
            auto &i=zone->second[round];
            const auto &current=*i->source;
            const auto result=begin_disconnect_retirement(p,current,
                {current.zone_id,current.zone_name,current.zone_generation,p.state.zones.find_by_manager(current.zone_id)->peer},
                i->session,i->retirement);
            if(result==ReplacementBeginResult::rejected) retry(*i);
            else {
                i->waiting_since.reset();
                ++zone_active;
            }
        }
    }
    // The rest wait for local pacing only, which is not a stall.
    for(const auto &[id,waiting]:startable)
        for(const auto &i:waiting)
            if(i->retirement.empty() && !i->recovery && now>=i->next) i->waiting_since.reset();
}
}
