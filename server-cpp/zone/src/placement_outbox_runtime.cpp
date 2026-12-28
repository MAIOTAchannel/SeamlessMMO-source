#include <array>
#include <cerrno>
#include <seamless/zone/outbox_retirement_diagnostics.hpp>
#include <fcntl.h>
#include <unistd.h>
#include <sys/stat.h>
#include <seamless/common/crypto.hpp>
#include <seamless/common/log.hpp>
#include <seamless/zone/placement_outbox_runtime.hpp>
namespace seamless::zone {
using namespace std::chrono_literals;
using Event=SourceRetirementEvent;
using Diag=SourceRetirementDiagnostics;
namespace {
void deliver_placement_result(const PlacementOutboxRuntime::Done &done, const PlacementCompletion &result) {
    if (!done)
        return;
    try {
        done(result);
    } catch (...) {
        common::plain_log("error", "zone outbox completion callback threw");
    }
}
} // namespace
std::optional<LeaseProof> PlacementStorage::refresh_transport_proof() const {
    if (!authority.current || !authority.current())
        throw std::runtime_error("ownership lease is not current");
    if (authority.mode != LeaseMode::active || !authority.capture)
        return {};
    try {
        auto proof = authority.capture(11s);
        if (!proof || proof->mode != LeaseMode::active || proof->identity.zone != identity.zone ||
            proof->identity.epoch != identity.epoch || proof->identity.placement != identity.placement ||
            proof->identity.user != identity.user || proof->identity.generation != identity.generation)
            return {};
        return proof;
    } catch (const std::exception &) {
        return {};
    }
}
PlacementOutboxRuntime::PlacementOutboxRuntime(
    std::filesystem::path root, JournalLimits limits, std::size_t maximum, std::size_t slots, Acquire acquire,
    std::function<std::chrono::steady_clock::time_point()> monotonic, std::optional<DataLimits> data_limits,
    std::shared_ptr<PersistenceWorker> shared_worker, std::size_t worker_threads)
    : root_(std::move(root)), limits_(limits), maximum_(maximum),
      data_limits_(data_limits.value_or(DataLimits{maximum, limits.payload_bytes})),
      acquire_(std::move(acquire)), monotonic_(std::move(monotonic)), external_worker_(bool(shared_worker)),
      worker_owner_(shared_worker ? common::make_guid().value() : "placement"),
      worker_lifetime_(shared_worker ? std::move(shared_worker) : std::make_shared<PersistenceWorker>(slots, worker_threads)),
      worker_(*worker_lifetime_) {
    if (!root_.is_absolute() || !maximum_ || maximum_ > INT_MAX || !data_limits_.jobs ||
        data_limits_.bytes <= 0 || !acquire_ || !monotonic_)
        throw std::invalid_argument("invalid placement runtime");
}
bool PlacementOutboxRuntime::can_open_placement(std::string_view id) {
    if (!accepting() || generation_ == UINT64_MAX)
        return false;
    if (placements_.size() >= maximum_ || placements_.contains(id))
        std::erase_if(placements_, [](const auto &item) { return item.second->cleanup_finished.load(); });
    return placements_.size() < maximum_ && !placements_.contains(id);
}
bool PlacementOutboxRuntime::enqueue(const std::shared_ptr<Placement> &p, Job job, Done done, bool opening) {
    if (held_control_jobs_ >= maximum_)
        return false;
    auto result = std::make_shared<PlacementCompletion>();
    auto open_fence = opening ? std::make_shared<std::function<bool()>>() : nullptr;
    bool queued = worker_.submit(
        {worker_owner_, p->storage.identity.placement}, p->generation,
        [p, job = std::move(job), result, open_fence] {
            try {
                if (p->failed)
                    throw std::runtime_error("placement requires recovery");
                job(p->storage);
                if (open_fence)
                    *open_fence = p->storage.authority.current;
                if(!p->legacy)
                    result->checkpoint = p->storage.sidecar->checkpoint();
                if (p->storage.journal)
                    result->journal = p->storage.journal->lifecycle_snapshot();
                else if (result->checkpoint.current)
                    result->journal = result->checkpoint.current->outbox;
                result->success = true;
            } catch (...) {
                p->failed = true;
                result->error = std::current_exception();
            }
        },
        [this, p, done = std::move(done), result, open_fence] {
            if (result->success && open_fence && *open_fence && !(*open_fence)()) {
                result->success = false;
                result->error = std::make_exception_ptr(std::runtime_error("open fenced before delivery"));
                p->failed = true;
            }
            if (!result->success && !result->error) {
                result->worker_stopped = true;
                result->error = worker_.fatal();
                p->failed = true;
            }
            if (result->success) {
                p->view.authority = result->checkpoint;
                p->view.journal = result->journal;
            }
            deliver_placement_result(done, *result);
            --held_control_jobs_;
            --p->control_jobs;
            if (p->failed && !stopping_)
                schedule_fault_cleanup(p);
        },
        true);
    if (queued) {
        ++held_control_jobs_;
        ++p->control_jobs;
    }
    return queued;
}
bool PlacementOutboxRuntime::open_legacy(OutboxIdentity id, bool create, Done done) {
    return open_legacy(std::move(id),
                       create ? PlacementOpenMode::create_new : PlacementOpenMode::require_existing,
                       std::move(done));
}
bool PlacementOutboxRuntime::open_legacy(OutboxIdentity id, PlacementOpenMode mode, Done done) {
    if (mode != PlacementOpenMode::create_new && mode != PlacementOpenMode::require_existing)
        return false;
    const bool create = mode == PlacementOpenMode::create_new;
    if (!can_open_placement(id.placement))
        return false;
    auto p=std::make_shared<Placement>();p->legacy=true;p->generation=++generation_;p->storage.identity=id;
    placements_.emplace(id.placement,p);
    if (enqueue(
            p,
            [this, create](auto &s) {
                s.authority = acquire_(s.identity);
                if (s.authority.mode != LeaseMode::active || !s.authority.verify || !s.authority.verify())
                    throw std::runtime_error("active lease required");
                if (s.authority.capture)
                    s.opened_lease = s.authority.capture(5s).value();
                const auto name = outbox_digest(s.identity) + ".lifecycle";
                struct Directory {
                    int fd;
                    ~Directory() { ::close(fd); }
                } dir{open_outbox_directory(root_)};
                struct stat info{};
                if (fstatat(dir.fd, name.c_str(), &info, AT_SYMLINK_NOFOLLOW) == 0 || errno != ENOENT)
                    throw std::runtime_error("authority present or unreadable");
                s.journal = std::make_unique<OutboxJournal>(root_, s.identity, limits_, s.authority, create);
            },
            std::move(done), true))
        return true;
    placements_.erase(id.placement);return false;
}
bool PlacementOutboxRuntime::legacy_placement(std::string_view id) const{
    auto it=placements_.find(id);return it!=placements_.end() && it->second->legacy;
}
bool PlacementOutboxRuntime::open(gameshared::ZoneLifecycleAuthorityRecord initial, Done done) {
    const auto id = gameshared::lifecycle_placement_identity(initial.original_c2);
    if (!can_open_placement(id.placement_id))
        return false;
    auto p = std::make_shared<Placement>();
    p->generation = ++generation_;
    p->storage.identity = {id.zone_id, id.zone_generation, id.user_id, id.session_epoch, id.placement_id};
    placements_.emplace(id.placement_id, p);
    bool queued = enqueue(
        p,
        [this, initial = std::move(initial), id](PlacementStorage &storage) mutable {
            storage.authority = acquire_(storage.identity);
            if (storage.authority.mode != LeaseMode::active || !storage.authority.capture)
                throw std::runtime_error("active authoritative lease required");
            const auto prover = [](auto capture) { return [capture] { return capture(5s).value(); }; };
            const auto proof = prover(storage.authority.capture);
            const auto &remote = storage.authority.capture_remote;
            auto first = proof();
            storage.opened_lease = first;
            initial.original_lease = {id, gameshared::ZoneLifecycleLeaseMode::active, first.token};
            initial.outbox.identity = id;
            storage.sidecar = std::make_unique<AuthoritySidecar>(root_, storage.identity, proof, true,
                                                                 static_cast<int>(maximum_),
                                                                 static_cast<std::int64_t>(maximum_) * 29130, storage.authority.sidecar_boundary,
                                                                 prover(remote ? remote : storage.authority.capture));
            storage.sidecar->persist(encode_authority(initial, storage.identity));
            storage.journal =
                std::make_unique<OutboxJournal>(root_, storage.identity, limits_, storage.authority, true);
        },
        std::move(done), true);
    if (!queued)
        placements_.erase(id.placement_id);
    return queued;
}
namespace {
bool compatible_recovered_journal(const AuthorityRecord &r,
                                  const gameshared::ZoneLifecycleOutboxSnapshot &j) {
    using namespace gameshared;
    const auto &saved = r.outbox;
    if (j.identity != saved.identity || j.last_issued_sequence < saved.last_issued_sequence ||
        j.last_acknowledged_sequence < saved.last_acknowledged_sequence)
        return false;
    switch (saved.seal_state) {
    case ZoneLifecycleOutboxSealState::never_opened:
        return j.seal_state != ZoneLifecycleOutboxSealState::sealed && j.last_issued_sequence == 0 &&
               j.last_acknowledged_sequence == 0;
    case ZoneLifecycleOutboxSealState::sealed:
        return j.seal_state == saved.seal_state && j.final_sequence == saved.final_sequence &&
               j.last_issued_sequence == saved.last_issued_sequence;
    default:
        return j.seal_state != ZoneLifecycleOutboxSealState::sealed ||
               r.phase == ZoneLifecycleAuthorityPhase::drain_intent ||
               r.phase == ZoneLifecycleAuthorityPhase::draining;
    }
}
} // namespace
bool PlacementOutboxRuntime::prepare_recovery(const PlacementTuple &original, Acquire recovery_lease,
                                              std::function<void(RecoveryHandle)> done) {
    if (!done)
        return false;
    return open_recovery(original, std::move(recovery_lease), {},
                         [done = std::move(done)](auto h, auto) { done(std::move(h)); });
}
bool PlacementOutboxRuntime::open_checkpoint_recovery(
    const PlacementTuple &original, Acquire lease, DatabaseCheckpoint proof,
    std::function<void(RecoveryHandle, std::exception_ptr)> done) {
    if (proof.generation < 1 || proof.sha256.size() != 32)
        return false;
    return open_recovery(original, std::move(lease), std::move(proof), std::move(done));
}
bool PlacementOutboxRuntime::open_recovery(const PlacementTuple &original, Acquire recovery_lease,
                                           std::optional<DatabaseCheckpoint> database,
                                           std::function<void(RecoveryHandle, std::exception_ptr)> done) {
    if (!recovery_lease || !done || !can_open_placement(original.placement_id))
        return false;
    auto p = std::make_shared<Placement>();
    p->generation = ++generation_;
    p->storage.identity = {original.zone_id, original.zone_generation, original.user_id,
                           original.session_epoch, original.placement_id};
    auto h = std::make_shared<RecoveryPlacement>();
    h->owner_ = this;
    h->database_open_ = database.has_value();
    h->generation_ = p->generation;
    h->original = original;
    p->recovery = h;
    placements_.emplace(original.placement_id, p);
    bool queued = enqueue(
        p,
        [this, h, database, acquire = std::move(recovery_lease)](PlacementStorage &s) {
            try {
                s.authority = acquire(s.identity);
                if (s.authority.mode != LeaseMode::recovery || !s.authority.current ||
                    !s.authority.current() || !s.authority.capture)
                    throw std::runtime_error("exact recovery lease required");
                const auto prover = [id = s.identity, checked = database.has_value()](auto capture) {
                    return [capture, id, checked] {
                        auto captured = capture(checked ? 0s : 11s);
                        if (!captured || captured->mode != LeaseMode::recovery || captured->token <= 0 ||
                            captured->holder.empty() || captured->request.empty() || captured->expiry_ms <= 0 ||
                            captured->identity.zone != id.zone ||
                            captured->identity.generation != id.generation ||
                            captured->identity.user != id.user || captured->identity.epoch != id.epoch ||
                            captured->identity.placement != id.placement)
                            throw std::runtime_error("recovery proof changed");
                        return *captured;
                    };
                };
                const auto proof = prover(s.authority.capture);
                const auto &remote = s.authority.capture_remote;
                try {
                    s.sidecar = std::make_unique<AuthoritySidecar>(
                        root_, s.identity, proof, false, static_cast<int>(maximum_),
                        static_cast<std::int64_t>(maximum_) * 29130, s.authority.sidecar_boundary,
                        prover(remote ? remote : s.authority.capture));
                } catch (const std::system_error &e) {
                    if (e.code() != std::errc::no_such_file_or_directory)
                        throw;
                    throw AuthorityOpenError(AuthorityLoad::recovery_required, "missing recovery metadata");
                } catch (const std::invalid_argument &) {
                    throw AuthorityOpenError(AuthorityLoad::corrupt, "invalid recovery metadata");
                }
                auto record = s.sidecar->checkpoint().current;
                if (!record || record->original_c2 != h->original)
                    throw AuthorityOpenError(AuthorityLoad::corrupt, "original placement changed");
                if (database) {
                    const auto checkpoint = s.sidecar->checkpoint();
                    auto matches = [&](const auto &slot) {
                        return slot && checkpoint.proves(database->generation, slot->bytes, database->sha256);
                    };
                    if (record->generation == database->generation && matches(checkpoint.current)) {
                        h->checkpoint_pending_ = false;
                    } else if (matches(checkpoint.previous)) {
                        h->checkpoint_pending_ = true;
                    } else {
                        throw AuthorityOpenError(
                            AuthorityLoad::recovery_required,
                            "database checkpoint matches neither retained authority slot");
                    }
                }
                s.journal = std::make_unique<OutboxJournal>(root_, s.identity, limits_, s.authority, false);
                if (!compatible_recovered_journal(*record, s.journal->lifecycle_snapshot()))
                    throw std::invalid_argument("recovered journal differs from checkpoint");
                h->proof = proof();
                h->attempt = common::make_guid().value();
                h->terminal = record->phase == Phase::confirmed && record->correlations.recovery_id.empty();
            } catch (...) {
                s.journal.reset();
                s.sidecar.reset();
                try {
                    if (s.authority.release)
                        s.authority.release();
                } catch (...) {
                    // Preserve the original open failure.
                }
                s.authority = {};
                throw;
            }
        },
        [this, p, h, done = std::move(done)](const PlacementCompletion &c) {
            if (!c.success) {
                placements_.erase(h->original.placement_id);
                done({}, c.error);
                return;
            }
            done(stopping_ ? RecoveryHandle{} : h, {});
        });
    if (!queued)
        placements_.erase(original.placement_id);
    return queued;
}
std::optional<AuthorityCheckpoint>
PlacementOutboxRuntime::recovery_checkpoint(const RecoveryHandle &h) const {
    if (!h || h->owner_ != this || !accepting())
        return {};
    auto it = placements_.find(h->original.placement_id);
    if (it == placements_.end() || it->second->recovery != h || it->second->releasing || it->second->generation != h->generation_ ||
        !available(*it->second))
        return {};
    return it->second->view.authority;
}
std::optional<gameshared::ZoneLifecycleOutboxSnapshot> PlacementOutboxRuntime::recovery_journal(const RecoveryHandle &h) const{
    if(!recovery_checkpoint(h))return {};
    return placements_.at(h->original.placement_id)->view.journal;
}
bool PlacementOutboxRuntime::checkpoint_pending(const RecoveryHandle &h) const {
    return h && h->database_open_ && recovery_checkpoint(h) && h->checkpoint_pending_;
}
bool PlacementOutboxRuntime::acknowledge_checkpoint(const RecoveryHandle &h,
                                                    const DatabaseCheckpoint &proof) {
    auto cp = recovery_checkpoint(h);
    if (!cp || !cp->current || !h->database_open_ || pending_control(h->original.placement_id) ||
        cp->current->generation != proof.generation ||
        !cp->proves(proof.generation, cp->current->bytes, proof.sha256))
        return false;
    h->checkpoint_pending_ = false;
    return true;
}
bool PlacementOutboxRuntime::persist_checkpoint(const RecoveryHandle &h,
                                                gameshared::ZoneLifecycleAuthorityRecord next, Done done) {
    auto cp = recovery_checkpoint(h);
    if (!cp || !cp->current || !h->database_open_ || h->checkpoint_pending_ ||
        pending_control(h->original.placement_id) || !legal_descendant(*cp->current, next))
        return false;
    auto p = placements_.at(h->original.placement_id);
    return enqueue(
        p,
        [next = std::move(next)](PlacementStorage &s) {
            s.sidecar->persist(encode_authority(next, s.identity));
        },
        [h, done = std::move(done)](const auto &c) {
            if (c.success)
                h->checkpoint_pending_ = true;
            if (done)
                done(c);
        });
}
bool PlacementOutboxRuntime::complete_recovery(const RecoveryHandle &h,const std::string &checkpoint,WithRecoveryRegistration authorized,std::function<void(bool)> done){
    auto cp=recovery_checkpoint(h);
    if (!cp || h->database_open_ || !cp->current || cp->current->bytes != checkpoint ||
        cp->current->phase != Phase::confirmed || !cp->current->receipt ||
        cp->current->correlations.recovery_id.empty())
        return false;
    auto p=placements_.at(h->original.placement_id);
    if(p->control_jobs || p->releasing)return false;
    auto result=std::make_shared<bool>(false);
    bool queued = worker_.submit(
        {worker_owner_, p->storage.identity.placement}, p->generation,
        [this, p, authorized = std::move(authorized), result, checkpoint] {
            auto &s=p->storage;
            try{authorized([&]{
                if(!s.authority.verify || !s.authority.verify() || s.sidecar->checkpoint().current->bytes!=checkpoint)return;
                struct Fd{int value;~Fd(){if(value>=0)close(value);}} directory{open_outbox_directory(root_)};
                const std::string stem=outbox_digest(s.identity);
                std::array names{stem+".lifecycle",stem+".outbox",stem+".outbox.lock"};
                for(const auto &name:names){
                    struct stat info{};
                    if(fstatat(directory.value,name.c_str(),&info,AT_SYMLINK_NOFOLLOW)!=0||!S_ISREG(info.st_mode)||info.st_nlink!=1)
                        throw std::runtime_error("recovery cleanup path changed");
                }
                s.sidecar.reset();
                for(const auto &name:names)
                    if(unlinkat(directory.value,name.c_str(),0)!=0)throw std::runtime_error("recovery cleanup failed");
                s.journal.reset();
                if(s.authority.release)s.authority.release();
                s.authority={};*result=true;
            });
            } catch (...) {
                p->failed = true;
            }
        },
        [this, p, result, done = std::move(done)] {
            p->releasing=false;
            if(*result)
                placements_.erase(p->storage.identity.placement);
            done(*result);
        });
    if(queued)p->releasing=true;
    return queued;
}
bool PlacementOutboxRuntime::recovery_post(const RecoveryHandle &h, Job job, Done done) {
    if (!recovery_checkpoint(h) || h->database_open_ || h->terminal)
        return false;
    auto p = placements_.at(h->original.placement_id);
    return !p->control_jobs && enqueue(p, std::move(job), std::move(done));
}
bool PlacementOutboxRuntime::post(std::string_view id, Job job, Done done) {
    auto it = placements_.find(id);
    return accepting() && it != placements_.end() && !it->second->recovery && !it->second->detaching &&
           enqueue(it->second, std::move(job), std::move(done));
}
bool PlacementOutboxRuntime::read_oldest(std::string_view id, Done done) {
    return control(id, PlacementControl::read_oldest, {}, std::move(done));
}
bool PlacementOutboxRuntime::acknowledge_terminal(std::string_view id, std::optional<TerminalAck> ack,
                                                  Done done) {
    return ack && control(id, PlacementControl::terminal_acknowledged, std::move(ack), std::move(done));
}
bool PlacementOutboxRuntime::request_seal(std::string_view id, Done done) {
    return control(id, PlacementControl::sealed, {}, std::move(done));
}
bool PlacementOutboxRuntime::request_close(std::string_view id, Done done) {
    return control(id, PlacementControl::close_eligible, {}, std::move(done));
}
bool PlacementOutboxRuntime::control(std::string_view id, PlacementControl operation,
                                     std::optional<TerminalAck> ack, Done done) {
    using Seal = gameshared::ZoneLifecycleOutboxSealState;
    const auto it = placements_.find(id);
    if (!accepting() || it == placements_.end())
        return false;
    auto p = it->second;
    if (p->failed || p->detaching || p->recovery || p->view.journal.identity.placement_id != id)
        return false;
    if (operation == PlacementControl::sealed) {
        const auto &authority = p->view.authority.current;
        if (p->view.journal.seal_state == Seal::sealed ||
            (authority && (authority->role != gameshared::ZoneLifecycleAuthorityRole::main ||
                           (authority->phase != Phase::drain_intent && authority->phase != Phase::draining))))
            return false;
        p->seal_requested = true;
    }
    if (operation == PlacementControl::close_eligible && !p->legacy)
        return false;
    auto value = std::make_shared<PlacementCompletion>();
    auto queued = enqueue(
        p,
        [operation, ack = std::move(ack), value](PlacementStorage &s) {
            if (!s.authority.verify || !s.authority.verify())
                throw std::runtime_error("outbox lease lost");
            if (s.opened_lease) {
                auto proof = s.authority.capture(5s);
                const auto &old = *s.opened_lease;
                if (!proof || proof->token != old.token || proof->holder != old.holder ||
                    proof->request != old.request || proof->mode != old.mode ||
                    outbox_digest(proof->identity) != outbox_digest(s.identity))
                    throw std::runtime_error("outbox lease changed");
            }
            switch (operation) {
            case PlacementControl::read_oldest: {
                std::optional<JournalEntry> oldest;
                if (s.authority.capture) {
                    auto read = s.journal->transport_read();
                    if (read) {
                        oldest = std::move(read->first);
                        value->transport_proof = std::move(read->second);
                    }
                } else {
                    auto state = s.journal->state();
                    if (!state.pending.empty())
                        oldest = std::move(state.pending.front());
                }
                if (oldest) {
                    value->event = std::move(oldest->event);
                    value->saved_bytes = std::move(oldest->bytes);
                }
                break;
            }
            case PlacementControl::terminal_acknowledged:
                s.journal->acknowledge(*ack);
                break;
            case PlacementControl::sealed:
                if (s.journal->lifecycle_snapshot().seal_state != Seal::sealed)
                    s.journal->seal();
                break;
            case PlacementControl::close_eligible: {
                auto window = s.journal->lifecycle_snapshot();
                if (window.seal_state != Seal::sealed ||
                    window.last_acknowledged_sequence != window.final_sequence)
                    throw std::runtime_error("outbox is not close eligible");
                s.journal.reset();
                auto authority = std::exchange(s.authority, {});
                if (authority.release)
                    authority.release();
                break;
            }
            default:
                throw std::logic_error("unexpected outbox control");
            }
        },
        [this, p, operation, done = std::move(done), value](const PlacementCompletion &result) {
            auto delivered = result;
            if (result.success) {
                delivered.control = operation;
                delivered.event = std::move(value->event);
                delivered.saved_bytes = std::move(value->saved_bytes);
                delivered.transport_proof = std::move(value->transport_proof);
                if (operation == PlacementControl::close_eligible)
                    placements_.erase(p->storage.identity.placement);
                else if (done && operation != PlacementControl::read_oldest &&
                         result.journal.seal_state == Seal::sealed &&
                         result.journal.last_acknowledged_sequence == result.journal.final_sequence) {
                    auto second = result;
                    second.control = PlacementControl::close_eligible;
                    secondary_completions_.emplace_back(
                        [done, second] { deliver_placement_result(done, second); });
                }
            } else if (operation == PlacementControl::close_eligible)
                p->detaching = false;
            deliver_placement_result(done, delivered);
        });
    if (queued && operation == PlacementControl::close_eligible)
        p->detaching = true;
    return queued;
}
PlacementEventTicket PlacementOutboxRuntime::try_reserve_event(gameshared::ZoneProgressEvent event,
                                                               std::int64_t ticks) {
    using namespace gameshared;
    auto pos = placements_.find(event.placement_id);
    if (!accepting() || pos == placements_.end() || held_data_jobs_ >= data_limits_.jobs)
        return {};
    auto p = pos->second;
    const auto &r = p->view.authority.current;
    if (p->detaching || p->recovery || p->seal_requested || p->storage.transfer_production_fenced ||
        p->storage.normal_close_intent_durable || p->failed ||
        (p->legacy ? (p->view.journal.identity.placement_id != event.placement_id ||
                      p->view.journal.seal_state != ZoneLifecycleOutboxSealState::open)
                   : (!r || r->role != ZoneLifecycleAuthorityRole::main ||
                      r->phase != ZoneLifecycleAuthorityPhase::active ||
                      r->recovery_action != ZoneLifecycleRecoveryAction::none ||
                      !r->correlations.recovery_id.empty())))
        return {};
    auto ticket = std::make_shared<PlacementEventReservation>();
    ticket->placement_ = p->storage.identity.placement;
    ticket->generation_ = p->generation;
    ticket->ticks_ = ticks;
    auto reserved = p->storage.journal->reserve(
        std::move(event), ticks, data_limits_.bytes - held_data_bytes_, [&](JournalReservation journal) {
            ticket->journal_ = journal;
            ++p->view.outstanding_data;
            ++held_data_jobs_;
            held_data_bytes_ += journal.payload_bytes;
            try {
                if (!admission_probe_ || admission_probe_()) {
                    auto slot = worker_.reserve({worker_owner_, ticket->placement_});
                    if (slot) {
                        ticket->slot_ = *slot;
                        try {
                            unused_events_.emplace(slot->token, ticket);
                        } catch (...) {
                            worker_.invalidate(*slot);
                            throw;
                        }
                        return true;
                    }
                }
            } catch (...) {
                release_event_charge(*p, *ticket);
                throw;
            }
            release_event_charge(*p, *ticket);
            return false;
        });
    return reserved ? ticket : PlacementEventTicket{};
}
void PlacementOutboxRuntime::release_event_charge(Placement &p, const PlacementEventReservation &ticket) {
    --p.view.outstanding_data;
    --held_data_jobs_;
    held_data_bytes_ -= ticket.journal_.payload_bytes;
}
bool PlacementOutboxRuntime::use_event_ticket(const PlacementEventTicket &ticket, bool commit, Done done) {
    if (!ticket || ticket->slot_.owner != &worker_)
        return false;
    auto reserved = unused_events_.find(ticket->slot_.token);
    auto placement = placements_.find(ticket->placement_);
    if (reserved == unused_events_.end() || reserved->second != ticket || placement == placements_.end() ||
        placement->second->generation != ticket->generation_)
        return false;
    auto p = placement->second;
    auto result = std::make_shared<PlacementCompletion>();
    result->ticket = ticket;
    bool queued = worker_.submit_reserved(
        ticket->slot_, p->generation,
        [p, ticket, result, commit] {
            try {
                if (p->failed || !p->storage.journal ||
                    (p->storage.authority.current && !p->storage.authority.current()))
                    throw std::runtime_error("placement requires recovery");
                if (p->storage.authority.capture && !p->storage.authority.capture(5s))
                    throw std::runtime_error("reservation lease rejected");
                if (commit) {
                    auto bytes = p->storage.journal->commit(ticket->journal_, ticket->ticks_);
                    result->event = gameshared::decode_zone_progress_event(bytes).value();
                    result->saved_bytes = std::move(bytes);
                    result->event_outcome = PlacementEventOutcome::durable_enqueued;
                } else {
                    p->storage.journal->cancel(ticket->journal_);
                    ticket->state_ = PlacementEventTicketState::canceled;
                    result->event_outcome = PlacementEventOutcome::reservation_canceled;
                }
                if (!p->legacy)
                    result->checkpoint = p->storage.sidecar->checkpoint();
                result->journal = p->storage.journal->lifecycle_snapshot();
                result->success = true;
            } catch (const PersistedButFenced &error) {
                p->failed = true;
                result->error = std::current_exception();
                result->event_outcome = PlacementEventOutcome::persisted_but_fenced;
                result->event = gameshared::decode_zone_progress_event(error.bytes);
                result->saved_bytes = error.bytes;
            } catch (...) {
                p->failed = true;
                if (!commit)
                    ticket->state_ = PlacementEventTicketState::shutdown_faulted;
                result->event_outcome = PlacementEventOutcome::faulted;
                result->error = std::current_exception();
            }
        },
        [this, p, ticket, result, done = std::move(done)] {
            if (!result->success && !result->error) {
                result->worker_stopped = true;
                result->event_outcome = PlacementEventOutcome::faulted;
                result->error = worker_.fatal();
                ticket->state_ = PlacementEventTicketState::shutdown_faulted;
                p->failed = true;
            }
            if (result->success)
                p->view.journal = result->journal;
            deliver_placement_result(done, *result);
            release_event_charge(*p, *ticket);
        },
        true);
    unused_events_.erase(reserved);
    if (queued && commit)
        ticket->state_ = PlacementEventTicketState::committed;
    if (!queued) {
        ticket->state_ = PlacementEventTicketState::shutdown_faulted;
        release_event_charge(*p, *ticket);
        p->failed = true;
    }
    close_worker_if_ready();
    return queued;
}
bool PlacementOutboxRuntime::try_commit_reserved(const PlacementEventTicket &t, Done done) {
    return use_event_ticket(t, true, std::move(done));
}
bool PlacementOutboxRuntime::try_cancel_reservation(const PlacementEventTicket &t, Done done) {
    return use_event_ticket(t, false, std::move(done));
}
bool PlacementOutboxRuntime::submit_event(gameshared::ZoneProgressEvent event, std::int64_t ticks,
                                          Done done) {
    auto ticket = try_reserve_event(std::move(event), ticks);
    return ticket && try_commit_reserved(ticket, std::move(done));
}
bool PlacementOutboxRuntime::can_pump_event_sender(std::string_view id) const {
    const auto it = placements_.find(id);
    if (!accepting() || it == placements_.end())
        return false;
    const auto &p = *it->second;
    if (p.failed || p.recovery || p.detaching)
        return false;
    using Seal = gameshared::ZoneLifecycleOutboxSealState;
    const auto &journal = p.view.journal;
    return journal.seal_state == Seal::open ||
           (journal.seal_state == Seal::sealed && journal.last_acknowledged_sequence < journal.final_sequence);
}
std::optional<PlacementOutboxRuntime::View> PlacementOutboxRuntime::current(std::string_view id) const {
    auto pos = placements_.find(id);
    if (!accepting() || pos == placements_.end())
        return {};
    const auto &p = *pos->second;
    if (p.recovery || p.detaching || !available(p))
        return {};
    return p.view;
}
bool PlacementOutboxRuntime::matches(const Maintenance &m, const AuthorityRecord &r, std::int64_t minimum) {
    using namespace gameshared;
    if (r.generation < minimum || r.original_c2 != m.tuple || r.role != ZoneLifecycleAuthorityRole::main ||
        r.original_lease.mode != ZoneLifecycleLeaseMode::active ||
        r.original_lease.fencing_token != m.token ||
        r.original_lease.identity != lifecycle_placement_identity(m.tuple) ||
        r.recovery_action != ZoneLifecycleRecoveryAction::none || !r.correlations.recovery_id.empty() ||
        r.correlations.has_transfer() || r.handoff)
        return false;
    if (r.phase == ZoneLifecycleAuthorityPhase::active)
        return r.operation_intent == ZoneLifecycleOperationIntent::none &&
               r.correlations.retirement_id.empty();
    return r.phase >= ZoneLifecycleAuthorityPhase::drain_intent &&
           r.phase <= ZoneLifecycleAuthorityPhase::confirmed &&
           r.operation_intent == ZoneLifecycleOperationIntent::close &&
           r.correlations.retirement_id == m.retirement;
}
bool PlacementOutboxRuntime::matches(const Maintenance &m, const LeaseProof &p,
                                     const std::optional<LeaseProof> &last) {
    const auto &t = m.tuple;
    auto minimum = std::chrono::duration_cast<std::chrono::milliseconds>(
        (std::chrono::system_clock::now() + 11s).time_since_epoch());
    return p.mode == LeaseMode::active && p.token == m.token && p.identity.zone == t.zone_id &&
           p.identity.generation == t.zone_generation && p.identity.user == t.user_id &&
           p.identity.epoch == t.session_epoch && p.identity.placement == t.placement_id &&
           p.expiry_ms >= minimum.count() &&
           (!last || (last->holder == p.holder && last->request == p.request));
}
bool PlacementOutboxRuntime::bind_maintenance(const PlacementTuple &tuple, std::string_view id,
                                              const OutboxConnection &peer) {
    auto view = current(tuple.placement_id);
    if (id.empty() || !view || !peer || !peer->current())
        return false;
    auto p = placements_.at(tuple.placement_id);
    if (auto old = p->maintenance)
        return old->tuple == tuple && old->retirement == id && old->peer == peer;
    auto m = std::make_shared<Maintenance>();
    auto &r = *view->authority.current;
    m->tuple = tuple;
    m->retirement = id;
    m->peer = peer;
    m->token = r.original_lease.fencing_token;
    if (!matches(*m, r, r.generation))
        return false;
    m->observed_generation = r.generation;
    m->next_attempt = monotonic_() + 5s;
    p->maintenance = m;
    p->view.maintenance = id;
    return true;
}
void PlacementOutboxRuntime::rebind_maintenance(const PlacementTuple &t, std::string_view id,
                                                const OutboxConnection &peer) {
    if (!peer || !peer->current())
        return;
    auto rebind = [&](const auto &placement) {
        auto m = placement->maintenance;
        if (!placement->releasing && m && m->tuple == t && m->retirement == id && m->peer != peer &&
            !m->peer->current()) {
            ++m->revision;
            m->peer = peer;
        }
    };
    if (auto pos = placements_.find(t.placement_id); pos != placements_.end())
        rebind(pos->second);
    for (const auto &[generation, placement] : retired_)
        rebind(placement);
}
void PlacementOutboxRuntime::cancel_maintenance(const PlacementTuple &t, std::string_view id) {
    auto pos = placements_.find(t.placement_id);
    if (pos == placements_.end())
        return;
    auto &m = pos->second->maintenance;
    if (m && m->tuple == t && m->retirement == id) {
        ++m->revision;
        m.reset();
        pos->second->view.maintenance.clear();
    }
}
void PlacementOutboxRuntime::pump_maintenance(const std::shared_ptr<Placement> &p) {
    const auto &id = p->storage.identity.placement;
    auto m = p->maintenance;
    if (!m)
        return;
    if (!m->peer->current()) {
        ++m->revision;
        return;
    }
    if (m->busy || m->unavailable || monotonic_() < m->next_attempt)
        return;
    auto &view = p->view;
    if (!available(*p) || !matches(*m, *view.authority.current, m->observed_generation)) {
        Diag::record(Event::CurrentAuthorityLost);
        m->unavailable = true;
        ++m->revision;
        return;
    }
    auto generation = m->observed_generation = view.authority.current->generation;
    auto revision = m->revision.load();
    auto proof = std::make_shared<std::optional<LeaseProof>>();
    m->busy = worker_.submit(
        {worker_owner_, id}, p->generation,
        [p, m, revision, generation, proof, last = m->last] {
            try {
                auto exact = [&] {
                    if (m->revision.load() != revision || p->failed || !p->storage.authority.current())
                        return false;
                    auto checkpoint = p->storage.sidecar->checkpoint();
                    return checkpoint.current && matches(*m, *checkpoint.current, generation);
                };
                if (!exact())
                    return;
                auto captured = p->storage.authority.capture(11s);
                if (captured && exact() && matches(*m, *captured, last))
                    *proof = std::move(captured);
            } catch (...) {
                proof->reset();
            }
        },
        [this, p, m, revision, proof] {
            m->busy = false;
            m->next_attempt = monotonic_() + 5s;
            if (m->revision.load() != revision)
                return;
            auto &v = p->view;
            if (!*proof || !available(*p) || !m->peer->current() ||
                !matches(*m, *v.authority.current, m->observed_generation) ||
                !matches(*m, **proof, m->last)) {
                Diag::record(Event::CurrentAuthorityLost);
                m->unavailable = true;
                ++m->revision;
            } else
                m->last = std::move(*proof);
        });
}
// The active outbox lease (30 s) was only renewed when an event was written or a retirement had bound
// maintenance. A player who stood still for half a minute therefore had an expired lease by the time they
// logged out: the normal close could not persist its authority, the retirement stalled, and the logout fell
// to lifecycle recovery. Every open placement now queues a refresh on its persistence key every 5 s;
// capture(11s) renews once 11 s or less remain, so there are two renewal attempts before the lease could lapse.
void PlacementOutboxRuntime::pump_keepalive(const std::shared_ptr<Placement> &p) {
    if (!keepalive_ || !p->view.authority.current || p->maintenance || p->keepalive_busy || p->failed ||
        p->recovery || p->legacy ||
        p->storage.authority.mode != LeaseMode::active || !p->storage.authority.capture ||
        monotonic_() < p->next_keepalive)
        return;
    p->keepalive_busy = worker_.submit(
        {worker_owner_, p->storage.identity.placement}, p->generation,
        [p] {
            try {
                if (!p->failed && p->storage.authority.current && p->storage.authority.current())
                    (void)p->storage.authority.capture(11s);
            } catch (...) {
            }
        },
        [this, p] {
            p->keepalive_busy = false;
            p->next_keepalive = monotonic_() + 5s;
        });
    if (!p->keepalive_busy)
        p->next_keepalive = monotonic_() + 1s;
}
std::shared_ptr<PlacementOutboxRuntime::Permit>
PlacementOutboxRuntime::reserve_operation(const gameshared::ZoneLifecycleGatherPermit &permit) {
    auto &id = permit.original_c2.placement_id;
    auto bytes = permit.frozen_request_byte_count;
    auto view = current(id);
    if (!view || !view->authority.current || placements_.at(id)->storage.transfer_production_fenced ||
        placements_.at(id)->storage.normal_close_intent_durable ||
        view->authority.current->original_c2 != permit.original_c2 ||
        view->authority.current->phase != gameshared::ZoneLifecycleAuthorityPhase::active || bytes < 1 ||
        held_data_jobs_ >= data_limits_.jobs || bytes > data_limits_.bytes - held_data_bytes_)
        return {};
    auto t = std::make_shared<Permit>();
    auto p = placements_.at(id);
    auto slot = worker_.reserve({worker_owner_, id});
    if (!slot)
        return {};
    auto r = p->storage.journal->reserve_operation(bytes);
    if (!r) {
        worker_.invalidate(*slot);
        return {};
    }
    t->slot_ = *slot;
    t->journal_ = *r;
    t->generation_ = p->generation;
    t->bytes_ = bytes;
    t->placement_ = id;
    unused_permits_.emplace(t->slot_.token, t);
    ++held_data_jobs_;
    ++p->view.outstanding_data;
    held_data_bytes_ += bytes;
    return t;
}
void PlacementOutboxRuntime::cancel_operation(const std::shared_ptr<Permit> &t) {
    if (!t || t->state_ != Permit::State::reserved || t->slot_.owner != &worker_ ||
        !unused_permits_.contains(t->slot_.token))
        return;
    auto p = placements_.at(t->placement_);
    p->storage.journal->release_operation(t->journal_);
    worker_.invalidate(t->slot_);
    unused_permits_.erase(t->slot_.token);
    t->state_ = Permit::State::released;
    --held_data_jobs_;
    --p->view.outstanding_data;
    held_data_bytes_ -= t->bytes_;
}
bool PlacementOutboxRuntime::release_operation(const std::shared_ptr<Permit> &t, Done done) {
    if (!t || t->state_ != Permit::State::reserved || t->slot_.owner != &worker_ ||
        !unused_permits_.contains(t->slot_.token) || worker_closing_)
        return false;
    auto p = placements_.at(t->placement_);
    auto result = std::make_shared<PlacementCompletion>();
    if (p->generation != t->generation_)
        return false;
    if (!worker_.submit_reserved(
            t->slot_, p->generation,
            [p, t, result] {
                try {
                    p->storage.journal->release_operation(t->journal_);
                    if (!p->legacy)
                        result->checkpoint = p->storage.sidecar->checkpoint();
                    result->success = true;
                } catch (...) {
                    result->error = std::current_exception();
                    p->failed = true;
                }
            },
            [this, p, t, result, done = std::move(done)] {
                if (!result->success && !result->error) {
                    result->worker_stopped = true;
                    result->error = worker_.fatal();
                    p->failed = true;
                }
                t->state_ = result->success ? Permit::State::released : Permit::State::faulted;
                deliver_placement_result(done, *result);
                --held_data_jobs_;
                --p->view.outstanding_data;
                held_data_bytes_ -= t->bytes_;
            },
            true)) {
        // ShutdownFaultOperationPermit rolls back the ticket and fences this generation.
        fault_permit(*p, *t);
        unused_permits_.erase(t->slot_.token);
        return false;
    }
    unused_permits_.erase(t->slot_.token);
    t->state_ = Permit::State::release_pending;
    return true;
}
namespace {
using RetirementReceipt = gameshared::ZoneLifecycleRetirementReceipt;
using RetirementPhase = gameshared::ZoneLifecycleAuthorityPhase;
bool retirement_matches(const AuthorityRecord &r, const PlacementTuple &t, const RetirementReceipt &receipt,
                        RetirementPhase phase) {
    using namespace gameshared;
    if (r.original_c2 != t || r.role != ZoneLifecycleAuthorityRole::main || r.phase != phase ||
        r.correlations.retirement_id != receipt.operation_id ||
        r.outbox.seal_state != ZoneLifecycleOutboxSealState::sealed ||
        r.outbox.final_sequence != receipt.final_sequence ||
        (r.correlations.recovery_id.empty() != (r.recovery_action == ZoneLifecycleRecoveryAction::none)))
        return false;
    if (phase == RetirementPhase::receipt_ready || phase == RetirementPhase::confirmed) {
        if (r.receipt != receipt)
            return false;
    } else if (r.receipt)
        return false;
    if (receipt.reason == ZoneLifecycleReceiptReason::close)
        return r.operation_intent == ZoneLifecycleOperationIntent::close && !r.correlations.has_transfer() &&
               !r.handoff;
    if (receipt.reason != ZoneLifecycleReceiptReason::switch_ ||
        r.operation_intent != ZoneLifecycleOperationIntent::switch_ || !r.correlations.has_transfer() ||
        !r.handoff)
        return false;
    auto h = r.handoff->payload();
    return h && h->source == t;
}
bool sealed_at(const gameshared::ZoneLifecycleOutboxSnapshot &s, std::int64_t n) {
    return n >= 0 && s.seal_state == gameshared::ZoneLifecycleOutboxSealState::sealed &&
           s.final_sequence == n && s.last_acknowledged_sequence == n && s.last_issued_sequence == n;
}
void persist_retirement_record(PlacementStorage &s, const PlacementTuple &t, const RetirementReceipt &receipt,
                               RetirementPhase from, RetirementPhase to) {
    auto r = s.sidecar->checkpoint().current.value();
    if (!retirement_matches(r, t, receipt, from) || r.generation == INT64_MAX ||
        (s.journal && !sealed_at(s.journal->lifecycle_snapshot(), receipt.final_sequence)))
        throw std::runtime_error("source retirement no longer current");
    ++r.generation;
    r.phase = to;
    if (to == RetirementPhase::receipt_ready || to == RetirementPhase::confirmed)
        r.receipt = receipt;
    s.sidecar->persist(encode_authority(r, s.identity));
}
} // namespace
bool PlacementOutboxRuntime::available(const Placement &p) {
    return !p.failed && p.view.authority.current && p.storage.authority.current &&
           p.storage.authority.current();
}
bool PlacementOutboxRuntime::detach_legacy_retirement(const PlacementTuple &t,std::int64_t sequence,std::function<void(bool)> done){
    if(stopping_)return Diag::reject(Event::RuntimeNotAdmitting);
    if(worker_.fatal())return Diag::reject(Event::WorkerUnavailable);
    auto it=placements_.find(t.placement_id);
    if(it==placements_.end())return Diag::reject(Event::RuntimePlacementAbsent);
    auto p=it->second;
    if(p->detaching)return Diag::reject(Event::RetirementAlreadyReserved);
    if(p->recovery)return Diag::reject(Event::RecoveryBlocked);
    auto &id=p->storage.identity;
    if(!p->legacy || id.zone!=t.zone_id || id.generation!=t.zone_generation || id.user!=t.user_id || id.epoch!=t.session_epoch)
        return Diag::reject(Event::AuthorityGateRejected);
    if(p->failed || !sealed_at(p->view.journal,sequence))return Diag::reject(Event::SealOrFinalMismatch);
    if(p->control_jobs || p->view.outstanding_data)return Diag::reject(Event::OutstandingTicket);
    auto completed=std::make_shared<bool>(false);
    if (!worker_.submit(
            {worker_owner_, id.placement}, p->generation,
            [p, sequence, completed] {
                try {
                    auto &s = p->storage;
                    if (!s.authority.verify() || !sealed_at(s.journal->lifecycle_snapshot(), sequence))
                        throw std::runtime_error("legacy retirement fenced");
                    s.journal.reset();
                    if (s.authority.release)
                        s.authority.release();
                    s.authority = {};
                    *completed = true;
                } catch (...) {p->failed=true;
                }
            },
            [this, p, completed, done = std::move(done)] {
                if (*completed)
                    placements_.erase(p->storage.identity.placement);
                done(*completed);
            },
            true))
        return Diag::reject(Event::ControlCapacityBlocked);
    p->detaching=true;return true;
}
bool PlacementOutboxRuntime::current_retirement(const PlacementTuple &t, const Receipt &r,
                                                Phase phase) const {
    auto it=placements_.find(t.placement_id);
    if(it==placements_.end())return Diag::reject(Event::RuntimePlacementAbsent);
    auto &p=*it->second;
    if(p.recovery)return Diag::reject(Event::RecoveryBlocked);
    if(!p.view.authority.current)return Diag::reject(Event::AuthorityGateRejected);
    if(!available(p))return Diag::reject(Event::LeaseMismatch);
    auto &record=*p.view.authority.current;
    if(record.original_c2!=t || record.role!=gameshared::ZoneLifecycleAuthorityRole::main || record.phase!=phase || record.correlations.retirement_id!=r.operation_id || record.receipt)
        return Diag::reject(Event::AuthorityGateRejected);
    if(!sealed_at(p.view.journal,r.final_sequence) || !sealed_at(record.outbox,r.final_sequence))return Diag::reject(Event::SealOrFinalMismatch);
    return retirement_matches(record,t,r,phase) || Diag::reject(Event::AuthorityGateRejected);
}
bool PlacementOutboxRuntime::advance_retirement(const PlacementTuple &t, const Receipt &r, Phase from,
                                                Phase to, Done done) {
    if (!((from == Phase::lifecycle_intent && to == Phase::lifecycle_recorded) ||
          (from == Phase::lifecycle_recorded && to == Phase::retirement_accepted)))
        return false;
    if(stopping_)return Diag::reject(Event::RuntimeNotAdmitting);
    if(worker_.fatal())return Diag::reject(Event::WorkerUnavailable);
    auto it=placements_.find(t.placement_id);
    if(it!=placements_.end() && it->second->detaching)return Diag::reject(Event::RetirementAlreadyReserved);
    if(!current_retirement(t,r,from))return false;
    auto p=it->second;
    if(p->view.authority.current->generation==INT64_MAX || p->control_jobs || (p->maintenance && p->maintenance->busy))return Diag::reject(Event::PendingPersist);
    return enqueue(p,[t,r,from,to](auto &s){persist_retirement_record(s,t,r,from,to);},std::move(done)) || Diag::reject(Event::ControlCapacityBlocked);
}
bool PlacementOutboxRuntime::detach_retirement(const PlacementTuple &t, const Receipt &r,
                                               std::function<void(Metadata)> done) {
    auto v = current(t.placement_id);
    if (!done || !v || !retirement_matches(*v->authority.current, t, r, Phase::retirement_accepted) ||
        v->outstanding_data || !sealed_at(v->journal, r.final_sequence) || retired_.size() >= maximum_)
        return false;
    auto p = placements_.at(t.placement_id);
    if (p->control_jobs || (p->maintenance && p->maintenance->busy))
        return false;
    p->detaching = enqueue(
        p,
        [t, r](auto &s) {
            auto record = s.sidecar->checkpoint().current.value();
            if (!retirement_matches(record, t, r, Phase::retirement_accepted) ||
                !sealed_at(s.journal->lifecycle_snapshot(), r.final_sequence) || !s.authority.verify ||
                !s.authority.verify())
                throw std::runtime_error("retirement fenced before detach");
            s.journal.reset();
            if (!s.authority.current())
                throw std::runtime_error("retirement fenced at detach");
        },
        [this, p, done = std::move(done)](const auto &completion) {
            if (!completion.success || stopping_) {
                done({});
                return;
            }
            auto h = std::make_shared<Retirement>();
            h->generation_ = p->generation;
            h->owner_ = this;
            p->metadata = h;
            retired_.emplace(p->generation, p);
            placements_.erase(p->storage.identity.placement);
            done(std::move(h));
        });
    return p->detaching;
}
std::shared_ptr<PlacementOutboxRuntime::Placement> PlacementOutboxRuntime::owned(const Metadata &m) const {
    if (!m || m->owner_ != this || !accepting())
        return {};
    auto i = retired_.find(m->generation_);
    if (i == retired_.end() || i->second->metadata.lock() != m || i->second->releasing)
        return {};
    return i->second;
}
std::optional<AuthorityRecord> PlacementOutboxRuntime::retired_authority(const Metadata &m) const {
    auto p = owned(m);
    return p && available(*p) ? p->view.authority.current : std::nullopt;
}
bool PlacementOutboxRuntime::persist_retired(const Metadata &m, const PlacementTuple &t, const Receipt &r,
                                             Phase from, Phase to, Done done) {
    if (!((from == Phase::retirement_accepted && to == Phase::receipt_ready) ||
          (from == Phase::receipt_ready && to == Phase::confirmed)))
        return false;
    auto p = owned(m);
    if (!p || !available(*p) || p->control_jobs || (p->maintenance && p->maintenance->busy) ||
        !retirement_matches(*p->view.authority.current, t, r, from))
        return false;
    const auto &previous = *p->view.authority.current;
    if (previous.generation == INT64_MAX)
        return false;
    auto next = previous;
    ++next.generation;
    next.phase = to;
    next.receipt = r;
    if (!legal_descendant(previous, next))
        return false;
    return enqueue(
        p, [t, r, from, to](auto &s) { persist_retirement_record(s, t, r, from, to); }, std::move(done));
}
void PlacementOutboxRuntime::release_retired(const Metadata &m) {
    auto p = owned(m);
    if (!p)
        return;
    p->releasing = true;
    if (p->maintenance)
        ++p->maintenance->revision;
    pump_retirement_cleanup(p);
}
void PlacementOutboxRuntime::pump_retirement_cleanup(const std::shared_ptr<Placement> &p) {
    if (p->cleanup_queued)
        return;
    p->cleanup_queued = worker_.submit(
        {worker_owner_, p->storage.identity.placement}, p->generation,
        [p] {
            p->storage.sidecar.reset();
            try {
                if (p->storage.authority.release)
                    p->storage.authority.release();
            } catch (...) {
                // A failing lease disposal must not skip another placement or the shutdown signal.
            }
            p->storage.authority = {};
        },
        [this, p] { retired_.erase(p->generation); });
}
void PlacementOutboxRuntime::fault_permit(Placement &p, Permit &ticket) {
    worker_.invalidate(ticket.slot_);
    ticket.state_ = Permit::State::faulted;
    --held_data_jobs_;
    --p.view.outstanding_data;
    held_data_bytes_ -= ticket.bytes_;
    p.failed = true;
}
void PlacementOutboxRuntime::schedule_fault_cleanup(const std::shared_ptr<Placement> &p) {
    // A failed physical retire retains its obligation. Recovery entry retains its leased capability.
    if (p->detaching || p->recovery || p->cleanup_queued || p->control_jobs || p->view.outstanding_data)
        return;
    auto key = p->storage.identity.placement;
    p->cleanup_queued = worker_.submit(
        {worker_owner_, key}, p->generation,
        [p] {
            p->storage.sidecar.reset();
            p->storage.journal.reset();
            try {
                if (p->storage.authority.release)
                    p->storage.authority.release();
            } catch (...) {
                // CleanupPlacementWorker suppresses a lease-dispose error after an ordinary fault.
            }
            p->storage.authority = {};
            p->cleanup_finished = true;
        },
        [this, key] { placements_.erase(key); });
}
void PlacementOutboxRuntime::pump() {
    for (auto it = unused_events_.begin(); it != unused_events_.end();) {
        const auto &ticket = it->second;
        auto p = placements_.at(ticket->placement_);
        if (p->failed || !worker_.accepting()) {
            ticket->state_ = PlacementEventTicketState::shutdown_faulted;
            worker_.invalidate(ticket->slot_);
            release_event_charge(*p, *ticket);
            it = unused_events_.erase(it);
        } else {
            ++it;
        }
    }
    for (auto it = unused_permits_.begin(); it != unused_permits_.end();) {
        auto &ticket = *it->second;
        auto p = placements_.at(ticket.placement_);
        if (p->failed || !worker_.accepting()) {
            fault_permit(*p, ticket);
            it = unused_permits_.erase(it);
        } else {
            ++it;
        }
    }
    for (const auto &[id, p] : placements_)
        if (p->failed)
            schedule_fault_cleanup(p);
    if (!worker_.accepting() && !stopping_)
        request_stop();
    close_worker_if_ready();
    if (accepting()) {
        for (const auto &[id, p] : placements_)
            if (!p->detaching) {
                pump_maintenance(p);
                pump_keepalive(p);
            }
        for (const auto &[gen, p] : retired_) {
            if (p->releasing || p->metadata.expired())
                pump_retirement_cleanup(p);
            else
                pump_maintenance(p);
        }
    }
    worker_.deliver_for(worker_owner_, [this](const auto &key, auto gen) {
        auto it = placements_.find(key.second);
        return (it != placements_.end() && it->second->generation == gen) || retired_.contains(gen);
    });
    auto secondary = std::exchange(secondary_completions_, {});
    for (auto &deliver : secondary)
        deliver();
    const bool io_finished = external_worker_ ? owner_finished_->load() : worker_.stopped();
    if (stopping_ && !shutdown_ready_ && io_finished && !held_control_jobs_ && !held_data_jobs_ &&
        !worker_.has_completions(worker_owner_)) {
        shutdown_ready_ = true;
        if (auto ready = std::move(shutdown_callback_))
            ready();
    }
}
PlacementOutboxRuntime::~PlacementOutboxRuntime() {
    request_stop();
    close_worker_if_ready(true);
    if (external_worker_) {
        owner_finished_->wait(false);
        worker_.deliver_for(worker_owner_, [](auto &, auto) { return false; });
    }
}
void PlacementOutboxRuntime::request_stop(std::function<void()> ready) {
    if (stopping_)
        return;
    stopping_ = true;
    shutdown_callback_ = std::move(ready);
    for (const auto &[id, p] : placements_)
        if (p->maintenance)
            ++p->maintenance->revision;
    stop_requested_ = monotonic_();
    close_worker_if_ready();
}
void PlacementOutboxRuntime::close_worker_if_ready(bool force) {
    if (!stopping_ || worker_closing_)
        return;
    if ((!unused_events_.empty() || !unused_permits_.empty()) && !force &&
        monotonic_() - stop_requested_ < 5s)
        return;
    for (const auto &[token, ticket] : unused_events_) {
        ticket->state_ = PlacementEventTicketState::shutdown_faulted;
        worker_.invalidate(ticket->slot_);
        release_event_charge(*placements_.at(ticket->placement_), *ticket);
    }
    unused_events_.clear();
    for (const auto &[token, ticket] : unused_permits_)
        fault_permit(*placements_.at(ticket->placement_), *ticket);
    unused_permits_.clear();
    worker_closing_ = true;
    std::vector<std::shared_ptr<Placement>> retained;
    for (const auto &[id, p] : placements_)
        retained.push_back(p);
    for (const auto &[gen, p] : retired_) {
        if (p->maintenance)
            ++p->maintenance->revision;
        retained.push_back(p);
    }
    auto cleanup = [retained = std::move(retained)] {
        for (const auto &p : retained) {
            p->storage.journal.reset();
            p->storage.sidecar.reset();
            try {
                if (p->storage.authority.release)
                    p->storage.authority.release();
            } catch (...) {
                // A failing lease disposal must not skip another placement or the shutdown signal.
            }
            p->storage.authority = {};
        }
    };
    if (!external_worker_) {
        if (!worker_.finish_owner(worker_owner_, cleanup))
            cleanup();
        worker_.request_stop();
        return;
    }
    auto finish = [finished = owner_finished_, cleanup = std::move(cleanup)] {
        cleanup();
        finished->store(true);
        finished->notify_all();
    };
    if (!worker_.finish_owner(worker_owner_, finish))
        finish();
}
bool PlacementOutboxRuntime::stopped() const { return shutdown_ready_; }
bool PlacementOutboxRuntime::accepting() const { return !stopping_ && worker_.accepting(); }
} // namespace seamless::zone
