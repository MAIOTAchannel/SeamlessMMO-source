#include <seamless/zone/transfer_control.hpp>
#include <seamless/zone/outbox_transfer_drain.hpp>
#include <fstream>
#include "outbox_persistence_test_access.hpp"
#include <seamless/zone/outbox_source_retirement.hpp>
#include <future>
#include <gtest/gtest.h>
#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/zone/outbox_normal_close.hpp>
#include <seamless/zone/outbox_runtime_host.hpp>

namespace seamless::zone {
namespace {
using namespace std::chrono_literals;
using Admission = DurableAdmissionCoordinator;
class HostReference : public testing::Test {
  protected:
    std::filesystem::path root;
    std::function<void(int, bool)> boundary;
    std::atomic<unsigned> lease_releases{};
    bool connected = true;
    std::atomic<bool> lease_current{true};
    OutboxConnection peer = std::make_shared<TrustedOutboxConnection>([this](auto) { return connected; });
    OutboxConnection fresh = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    OutboxConnection stale = std::make_shared<TrustedOutboxConnection>([](auto) { return false; });
    std::unique_ptr<PlacementOutboxRuntime> runtime;
    std::unique_ptr<OutboxLifecycleRegistry> registry;
    std::unique_ptr<Admission> admission;
    std::unique_ptr<PlacementNormalCloseCoordinator> close;
    std::unique_ptr<OutboxRuntimeHost> host;
    std::optional<Admission::Activation> activation;
    std::optional<Admission::Receipt> replay;
    static std::string id(int offset) {
        return "00000000-0000-0000-0000-0000000000" + std::to_string(offset);
    }
    static Admission::Join join(int n = 10) {
        Admission::Join j{};
        j.protocol_version = 2;
        j.session_id = id(n);
        j.user_id = "user";
        j.auth_session_id = id(n + 1);
        j.session_epoch = 2;
        j.consumer_epoch = 3;
        j.consumer_claim_id = id(n + 2);
        j.gateway_instance_id = "gateway";
        j.routing_owner_fencing_token = 7;
        j.placement_id = id(n + 3);
        j.zone_id = id(90);
        j.zone_name = "forest";
        j.zone_generation = 7;
        j.admission_attempt_id = id(n + 4);
        j.admission_purpose = "Initial";
        return j;
    }
    void init(int capacity = 2, int active_capacity = 2) {
        char d[] = "/tmp/zone-host-ref-XXXXXX";
        ASSERT_NE(mkdtemp(d), nullptr);
        root = d;
        runtime = std::make_unique<PlacementOutboxRuntime>(
            root, JournalLimits{8, 32768, 3000000000LL, 131072}, capacity, 8, [this](auto identity) {
                JournalAuthority authority{[this] { return lease_current.load(); },
                                           {},
                                           LeaseMode::active,
                                           [this] { return lease_current.load(); },
                                           [this, identity](auto) {
                                               if (!lease_current.load())
                                                   throw std::runtime_error("lease lost");
                                               return LeaseProof{
                                                   identity, LeaseMode::active, id(70), id(71), 7, 30000};
                                           }};
                authority.release = [this] { ++lease_releases; };
                authority.sidecar_boundary = [this](int i, bool flushed) {
                    if (boundary)
                        boundary(i, flushed);
                };
                return authority;
            }, std::chrono::steady_clock::now, std::nullopt, nullptr, 1); // One thread: tests block the whole worker.
        registry = std::make_unique<OutboxLifecycleRegistry>(active_capacity);
        admission = std::make_unique<Admission>(*runtime, *registry, capacity, std::string(32, 'k'),
                                                gameshared::TransferSkillCatalogSnapshot::create({}).value(),
                                                [] { return 100LL; });
        OutboxRuntimeHost::Coordinators components{};
        close = std::make_unique<PlacementNormalCloseCoordinator>(*runtime, *registry, capacity);
        components.close = close.get();
        components.admission = admission.get();
        host = std::make_unique<OutboxRuntimeHost>(*runtime, *registry, components);
    }
    void TearDown() override {
        host.reset();
        admission.reset();
        runtime.reset();
        if (!root.empty())
            std::filesystem::remove_all(root);
    }
    bool until(auto condition) {
        auto end = std::chrono::steady_clock::now() + 4s;
        do {
            host->drain_completions();
            if (condition())
                return true;
            std::this_thread::yield();
        } while (std::chrono::steady_clock::now() < end);
        return false;
    }
    void ready(const Admission::Join &j) {
        ASSERT_TRUE(admission->try_begin(j));
        std::optional<Admission::Result> r;
        ASSERT_TRUE(until([&] {
            r = admission->dequeue_result();
            return r.has_value();
        }));
        ASSERT_EQ(r->outcome, "Ready");
        ASSERT_TRUE(admission->mark_ready(*r));
    }
    static auto committed(const Admission::Join &j) {
        return outbox_packet<Admission::Committed>(outbox_tuple(j));
    }
    void accept(const Admission::Join &j) {
        ASSERT_TRUE(admission->commit(committed(j), peer, replay));
        EXPECT_FALSE(replay);
        ASSERT_TRUE(until([&] {
            activation = admission->dequeue_activation();
            return activation.has_value();
        }));
    }
    void finish(const Admission::Join &j) {
        ready(j);
        accept(j);
        Admission::Receipt r;
        ASSERT_TRUE(admission->complete(activation->join, r));
    }
};
class TransferOriginal : public HostReference {
  protected:
    using Drain = PlacementTransferDrainCoordinator;
    using Phase = gameshared::ZoneLifecycleAuthorityPhase;
    using PermitPhase = gameshared::ZoneLifecyclePermitPhase;
    const std::string key = std::string(32, 'k');
    std::unique_ptr<Drain> drain;
    void SetUp() override {
        init(4, 4);
        drain = std::make_unique<Drain>(*runtime, *registry, key, 2);
    }
    void TearDown() override {
        drain.reset();
        HostReference::TearDown();
    }
    Drain::Begin begin(const Admission::Join &join, int n = 70, int retirement = 90) {
        using namespace gameshared;
        auto source = outbox_tuple(join), dest = source;
        dest.zone_id = id(96);
        dest.zone_name = "next";
        dest.zone_generation = 2;
        dest.placement_id = id(n + 2);
        dest.admission_attempt_id = id(n + 3);
        dest.admission_purpose = "Transfer";
        dest.transfer_id = id(n + 1);
        ZoneTransferHandoff payload{{id(n), dest.transfer_id, source, dest}, {}};
        OrchestrationRequest e;
        e.identity = payload;
        e.kind = OrchestrationKind::drain_begin;
        e.handoff_payload_hash = handoff_hash(payload).value();
        auto packet = transfer_packet<Drain::Begin>(payload, e.handoff_payload_hash);
        e.handoff_payload_base64 = packet.handoff_payload_base64 = encode_handoff_base64(payload).value();
        e.handoff_mac = packet.handoff_mac = sign_handoff(payload, key).value();
        e.retirement_id = packet.retirement_id = id(retirement);
        packet.mac = sign_orchestration(e, key).value();
        return packet;
    }
    void persist_permit(const Admission::Join &j, PermitPhase phase) {
        bool saved = false;
        ASSERT_TRUE(runtime->post(
            j.placement_id,
            [&](auto &s) {
                auto r = *s.sidecar->checkpoint().current;
                ++r.generation;
                r.permit_phase = phase;
                r.latest_permit = gameshared::ZoneLifecycleGatherPermit{
                    outbox_tuple(j), id(99), 1, 1, "Gather", std::string(64, 'A'), 64};
                s.sidecar->persist(encode_authority(r, s.identity));
            },
            [&](const auto &c) { saved = c.success; }));
        ASSERT_TRUE(until([&] { return saved; }));
    }
    bool drive(auto condition) {
        return until([&] {
            drain->drain_main_loop();
            return condition();
        });
    }
};
TEST_F(TransferOriginal, RejectsMissingInvalidOversizedAndConflictingSignedEvidenceWithoutFencing) {
    auto j = join();
    finish(j);
    auto valid = begin(j);
    auto incomplete = valid;
    incomplete.handoff_payload_base64.clear();
    incomplete.mac.clear();
    EXPECT_FALSE(drain->begin(incomplete, peer));
    auto invalid = valid;
    invalid.handoff_mac = std::string(64, '0');
    EXPECT_FALSE(drain->begin(invalid, peer));
    invalid = valid;
    invalid.handoff_payload_base64.assign(gameshared::maximum_handoff_encoded_length + 1, 'A');
    EXPECT_FALSE(drain->begin(invalid, peer));
    EXPECT_EQ(drain->count(), 0u);
    gameshared::ZoneProgressEvent event{gameshared::ZoneProgressEventKind::enemy_killed,
                                        {},
                                        j.user_id,
                                        j.session_epoch,
                                        j.placement_id,
                                        0,
                                        j.zone_id,
                                        {},
                                        "still-open"};
    auto ticket = runtime->try_reserve_event(event, 100);
    ASSERT_TRUE(ticket);
    ASSERT_TRUE(runtime->try_cancel_reservation(ticket));
    ASSERT_TRUE(drain->begin(valid, peer));
    EXPECT_FALSE(drain->begin(begin(j, 70, 99), peer));
    valid.retirement_id = id(98);
    valid.handoff_payload_base64 = "mutated";
    valid.handoff_mac = std::string(64, '0');
    EXPECT_TRUE(drain->begin(begin(j), peer));
    EXPECT_EQ(drain->count(), 1u);
}
TEST_F(TransferOriginal, TwoReadySlotsStayChargedUntilExactCompletion) {
    auto a = join(10), b = join(21), c = join(41);
    finish(a);
    finish(b);
    finish(c);
    auto first = begin(a, 50), second = begin(b, 60), third = begin(c, 70);
    ASSERT_TRUE(drain->begin(first, peer));
    ASSERT_TRUE(drain->begin(second, peer));
    EXPECT_FALSE(drain->begin(third, peer));
    std::optional<Drain::Outbound> out;
    ASSERT_TRUE(drive([&] {
        out = drain->dequeue();
        return bool(out);
    }));
    EXPECT_EQ(drain->count(), 2u);
    EXPECT_FALSE(drain->begin(third, peer));
    auto ready = std::get<Drain::Ready>(*out);
    EXPECT_FALSE(drain->authorize_control(*out, fresh));
    EXPECT_TRUE(drain->authorize_control(*out, peer));
    EXPECT_TRUE(drain->complete(ready.transfer_id));
    EXPECT_TRUE(drain->begin(third, peer));
}
TEST_F(TransferOriginal, FailedDrainIntentFlushRetainsBoundedObligationWithoutReadyOrRollback) {
    auto j = join();
    finish(j);
    bool once = true;
    boundary = [&](int step, bool flushed) {
        if (once && step == 1 && flushed) {
            once = false;
            throw std::runtime_error("unknown footer");
        }
    };
    auto packet = begin(j);
    ASSERT_TRUE(drain->begin(packet, peer));
    ASSERT_TRUE(drive([&] { return !runtime->count(); }));
    gameshared::OrchestrationRequest cancel;
    cancel.identity = transfer_identity(packet);
    cancel.handoff_payload_hash = packet.handoff_payload_hash;
    cancel.kind = gameshared::OrchestrationKind::drain_abort;
    auto abort = transfer_packet<Drain::Abort>(cancel.identity, cancel.handoff_payload_hash);
    abort.mac = gameshared::sign_orchestration(cancel, key).value();
    std::optional<Drain::AbortAck> ack;
    EXPECT_FALSE(drain->abort(abort, peer, ack));
    EXPECT_FALSE(drain->dequeue());
    EXPECT_EQ(drain->count(), 1u);
}
TEST_F(TransferOriginal, GrantIntentMustBecomeGrantedBeforeTransferWritesDrainIntent) {
    auto j = join();
    finish(j);
    persist_permit(j, PermitPhase::grant_intent);
    auto packet = begin(j);
    ASSERT_TRUE(drain->begin(packet, peer));
    for (int i = 0; i < 4; ++i) {
        host->drain_completions();
        drain->drain_main_loop();
    }
    auto v = runtime->current(j.placement_id);
    ASSERT_TRUE(v);
    EXPECT_EQ(v->authority.current->phase, Phase::active);
    EXPECT_FALSE(drain->dequeue());
    persist_permit(j, PermitPhase::granted);
    ASSERT_TRUE(drive(
        [&] { return runtime->current(j.placement_id)->authority.current->phase == Phase::drain_intent; }));
    EXPECT_EQ(runtime->current(j.placement_id)->authority.current->permit_phase, PermitPhase::granted);
    EXPECT_EQ(drain->count(), 1u);
}
TEST_F(TransferOriginal, ReadyWaitsForOwnerDeliveryAfterEveryDurablePhaseAndSeal) {
    auto j = join();
    finish(j);
    auto original = outbox_tuple(j);
    auto packet = begin(j);
    ASSERT_TRUE(drain->begin(packet, peer));
    ASSERT_TRUE(drain->begin(packet, peer));
    auto identity = OutboxIdentity{j.zone_id, j.zone_generation, j.user_id, j.session_epoch, j.placement_id};
    auto stem = outbox_digest(identity);
    auto read = [&](const std::string &ext) {
        std::ifstream f(root / (stem + ext), std::ios::binary);
        return std::string(std::istreambuf_iterator<char>(f), {});
    };
    auto record = [&] {
        std::promise<void> after;
        auto flush = after.get_future();
        EXPECT_TRUE(PlacementPersistenceTestAccess::worker(*runtime).submit({"placement", j.placement_id}, 1,
                                                                            [&] { after.set_value(); }));
        EXPECT_EQ(flush.wait_for(3s), std::future_status::ready);
        return inspect_authority(read(".lifecycle"), identity).current.value();
    };
    auto next = [&] {
        host->drain_completions();
        drain->drain_main_loop();
    };
    auto intent = record();
    EXPECT_EQ(intent.phase, Phase::drain_intent);
    EXPECT_EQ(intent.operation_intent, gameshared::ZoneLifecycleOperationIntent::switch_);
    EXPECT_EQ(intent.correlations.transfer_id, packet.transfer_id);
    EXPECT_EQ(intent.correlations.retirement_id, packet.retirement_id);
    EXPECT_EQ(intent.original_c2, original);
    ASSERT_TRUE(intent.handoff);
    EXPECT_EQ(
        intent.handoff->canonical_bytes,
        gameshared::handoff_bytes(gameshared::decode_handoff_base64(packet.handoff_payload_base64).value()));
    EXPECT_EQ(runtime->current(j.placement_id)->authority.current->phase, Phase::active);
    EXPECT_FALSE(drain->dequeue());
    next();
    EXPECT_EQ(record().phase, Phase::drain_intent);
    next();
    EXPECT_EQ(record().phase, Phase::draining);
    EXPECT_FALSE(inspect_journal(read(".outbox"), identity, {8, 32768, 3000000000LL, 131072}).sealed);
    next();
    EXPECT_EQ(record().phase, Phase::draining);
    EXPECT_TRUE(inspect_journal(read(".outbox"), identity, {8, 32768, 3000000000LL, 131072}).sealed);
    next();
    EXPECT_EQ(record().phase, Phase::drain_ready);
    EXPECT_FALSE(drain->dequeue());
    next();
    EXPECT_EQ(record().phase, Phase::lifecycle_intent);
    EXPECT_FALSE(drain->dequeue());
    next();
    auto out = drain->dequeue();
    ASSERT_TRUE(out);
    auto ready = std::get<Drain::Ready>(*out);
    EXPECT_EQ(ready.final_event_sequence, 0);
    EXPECT_TRUE(drain->authorize_control(*out, peer));
    EXPECT_FALSE(drain->authorize_control(*out, fresh));
    auto request = outbox_packet<progress_wire::ZoneSourceRetire2Packet>(original);
    request.retirement_reason = "Switch";
    request.retirement_id = packet.retirement_id;
    request.final_event_sequence = 1;
    std::string resolved;
    EXPECT_FALSE(drain->resolve_switch_retirement(request, resolved));
    EXPECT_EQ(drain->count(), 1u);
    request.final_event_sequence = 0;
    EXPECT_TRUE(drain->resolve_switch_retirement(request, resolved));
    EXPECT_EQ(resolved, packet.transfer_id);
    EXPECT_TRUE(drain->complete(resolved));
    EXPECT_EQ(drain->count(), 0u);
}
TEST_F(TransferOriginal, ExistingGatherPermitHasToReachDurableReleasedBeforeReady) {
    auto j = join();
    finish(j);
    using G = GatherPermitRegistry;
    PlacementGatherPermitRegistry gather(*runtime, *registry, 2, [] { return 100LL; });
    auto make = [&]<class T> {
        auto packet = outbox_packet<T>(outbox_tuple(j));
        packet.permit_id = id(94);
        packet.command_epoch = 7;
        packet.sequence = 1;
        packet.operation = "Gather";
        packet.command_input_hash = std::string(64, 'A');
        packet.frozen_request_byte_count = 64;
        return packet;
    };
    auto permit = make.template operator()<G::Request>();
    permit.node_id = "node";
    permit.transfer_generation = 1;
    std::optional<G::Grant> grant;
    ASSERT_TRUE(gather.request(permit, peer, grant));
    auto step = [&](auto f) {
        return until([&] {
            gather.drain_main_loop();
            drain->drain_main_loop();
            return f();
        });
    };
    ASSERT_TRUE(step([&] { return gather.request(permit, peer, grant) && grant; }));
    ASSERT_EQ(grant->permit_id, permit.permit_id);
    auto transfer = begin(j);
    ASSERT_TRUE(drain->begin(transfer, peer));
    auto record = [&] { return *runtime->current(j.placement_id)->authority.current; };
    ASSERT_TRUE(step([&] { return record().phase == Phase::drain_intent; }));
    EXPECT_EQ(record().permit_phase, PermitPhase::granted);
    auto later = permit;
    later.permit_id = id(95);
    ++later.sequence;
    EXPECT_FALSE(gather.request(later, peer, grant));
    EXPECT_FALSE(drain->dequeue());
    ASSERT_TRUE(step([&] { return record().phase == Phase::draining; }));
    auto release = make.template operator()<G::Release>();
    std::optional<G::Receipt> receipt;
    ASSERT_TRUE(step([&] { return gather.release(release, peer, receipt); }));
    ASSERT_TRUE(step([&] { return record().permit_phase == PermitPhase::release_intent; }));
    EXPECT_FALSE(drain->dequeue());
    ASSERT_TRUE(step([&] { return record().permit_phase == PermitPhase::released; }));
    std::optional<Drain::Outbound> out;
    ASSERT_TRUE(step([&] {
        out = drain->dequeue();
        return bool(out);
    }));
    EXPECT_TRUE(std::holds_alternative<Drain::Ready>(*out));
    EXPECT_EQ(record().permit_phase, PermitPhase::released);
}
TEST_F(HostReference, CommitAfterExactReadyAdoptsCopiedLifecycleAndOnlyThenEnablesEvents) {
    init();
    auto j = join();
    ready(j);
    EXPECT_FALSE(admission->can_accept_lifecycle_event(j));
    EXPECT_FALSE(admission->commit(committed(j), {}, replay));
    EXPECT_FALSE(admission->commit(committed(j), stale, replay));
    ASSERT_TRUE(admission->commit(committed(j), peer, replay));
    EXPECT_FALSE(replay);
    EXPECT_EQ(registry->count(), 0U);
    ASSERT_TRUE(until([&] {
        activation = admission->dequeue_activation();
        return bool(activation);
    }));
    Admission::Receipt r;
    ASSERT_TRUE(admission->complete(activation->join, r));
    EXPECT_EQ(r.admission_attempt_id, j.admission_attempt_id);
    EXPECT_EQ(r.consumer_claim_id, j.consumer_claim_id);
    EXPECT_EQ(r.protocol_version, 2);
    EXPECT_EQ(registry->count(), 1U);
    EXPECT_EQ(admission->pending_admission_count(), 0U);
    EXPECT_TRUE(admission->can_accept_lifecycle_event(j));
    auto original = j;
    j.consumer_claim_id = id(98);
    j.gateway_instance_id = "changed";
    EXPECT_FALSE(admission->can_accept_lifecycle_event(j));
    EXPECT_TRUE(admission->can_accept_lifecycle_event(original));
    auto copy = admission->active_lifecycle_snapshot(committed(original));
    ASSERT_TRUE(copy);
    copy->consumer_claim_id = id(96);
    EXPECT_TRUE(admission->can_accept_lifecycle_event(original));
    ASSERT_TRUE(admission->commit(committed(original), peer, replay));
    ASSERT_TRUE(replay);
    EXPECT_EQ(replay->admission_attempt_id, r.admission_attempt_id);
    EXPECT_EQ(registry->count(), 1U);
    connected = false;
    EXPECT_FALSE(admission->commit(committed(original), peer, replay));
}
TEST_F(HostReference, ActiveCommitRejectsEarlyWrongTupleAndCancelRaceWithoutEventOrReceipt) {
    init(1, 1);
    auto j = join();
    ASSERT_TRUE(admission->try_begin(j));
    EXPECT_FALSE(admission->commit(committed(j), peer, replay));
    EXPECT_FALSE(admission->can_accept_lifecycle_event(j));
    std::optional<Admission::Result> r;
    ASSERT_TRUE(until([&] {
        r = admission->dequeue_result();
        return bool(r);
    }));
    auto wrong = committed(j);
    wrong.consumer_claim_id = id(97);
    EXPECT_FALSE(admission->commit(wrong, peer, replay));
    EXPECT_EQ(registry->count(), 0U);
    admission->cancel(j, "Canceled");
    EXPECT_FALSE(admission->commit(committed(j), peer, replay));
    EXPECT_FALSE(admission->can_accept_lifecycle_event(j));
    EXPECT_EQ(r->outcome, "Ready");
}
TEST_F(HostReference, ActivationCarriesTheAdmissionsFullJoinNotTheLifecycleTuple) {
    init();
    auto j = join();
    j.spawn_x = 3.5F;
    j.spawn_y = -1;
    j.spawn_z = 12;
    j.velocity_x = 0.25F;
    j.current_health = 100;
    j.max_health = 120;
    j.attack = 9;
    ready(j);
    accept(j);
    auto &a = activation->join;
    EXPECT_EQ(a.admission_attempt_id, j.admission_attempt_id);
    EXPECT_EQ(a.spawn_x, 3.5F);
    EXPECT_EQ(a.spawn_y, -1);
    EXPECT_EQ(a.spawn_z, 12);
    EXPECT_EQ(a.velocity_x, 0.25F);
    EXPECT_EQ(a.current_health, 100);
    EXPECT_EQ(a.max_health, 120);
    EXPECT_EQ(a.attack, 9);
    Admission::Receipt r;
    ASSERT_TRUE(admission->complete(a, r));
    EXPECT_EQ(r.admission_attempt_id, j.admission_attempt_id);
}
TEST_F(HostReference, ActiveSessionLookupReturnsOneDefensiveFullSnapshotOnly) {
    init();
    auto j = join();
    finish(j);
    auto s = host->active_lifecycle_by_session(j.session_id);
    ASSERT_TRUE(s);
    EXPECT_EQ(*s, outbox_tuple(j));
    s->user_id = "changed";
    EXPECT_EQ(host->active_lifecycle_by_session(j.session_id), outbox_tuple(j));
    EXPECT_FALSE(host->active_lifecycle_by_session(id(99)));
    host->request_shutdown();
    EXPECT_FALSE(host->active_lifecycle_by_session(j.session_id));
}
TEST_F(HostReference, AmbiguousSessionCannotSelectOrMutateEitherPlacement) {
    init();
    auto a = outbox_tuple(join());
    auto b = outbox_tuple(join(40));
    b.session_id = a.session_id;
    for (auto j : {a, b}) {
        ASSERT_EQ(registry->adopt({j, gameshared::lifecycle_placement_identity(j)}, peer),
                  LifecycleAdoption::adopted);
    }
    EXPECT_FALSE(host->active_lifecycle_by_session(a.session_id));
    auto copy = registry->snapshot();
    copy.clear();
    EXPECT_EQ(registry->count(), 2U);
}
TEST_F(HostReference, ExactLookupThenHostCloseRejectsReservationWithoutAnEvent) {
    init(1, 1);
    auto j = join();
    finish(j);
    auto s = host->active_lifecycle_by_session(j.session_id);
    ASSERT_TRUE(s);
    host->request_shutdown();
    gameshared::ZoneProgressEvent e{gameshared::ZoneProgressEventKind::enemy_killed,
                                    id(81),
                                    s->user_id,
                                    s->session_epoch,
                                    s->placement_id,
                                    1,
                                    s->zone_id,
                                    {},
                                    "close-race"};
    EXPECT_FALSE(runtime->try_reserve_event(e, 100));
}
TEST_F(HostReference, TransferPurposeWaitsForAnExactSignedHandoffBeforeReadyOrInitialCommit) {
    init(1, 1);
    auto j = join();
    j.admission_purpose = "Transfer";
    j.transfer_id = id(45);
    ASSERT_TRUE(admission->try_begin(j));
    for (int i = 0; i < 5; ++i)
        host->drain_completions();
    EXPECT_FALSE(admission->dequeue_result());
    auto wrong = committed(j);
    wrong.admission_purpose = "Initial";
    wrong.transfer_id.clear();
    EXPECT_FALSE(admission->commit(wrong, peer, replay));
    wrong = committed(j);
    wrong.transfer_id = id(99);
    EXPECT_FALSE(admission->commit(wrong, peer, replay));
    EXPECT_FALSE(admission->commit(committed(j), peer, replay));
    EXPECT_FALSE(admission->mark_initial_admission_event_path_opened(j));
    EXPECT_EQ(registry->count(), 0U);
    EXPECT_EQ(admission->pending_admission_count(), 1U);
    EXPECT_FALSE(admission->can_accept_lifecycle_event(j));
    EXPECT_EQ(runtime->count(), 0U);
}
TEST_F(HostReference, FullRegistryRetainsActivePendingAndDoesNotCreateReceiptOrSecondTrack) {
    init(2, 1);
    auto a = join();
    finish(a);
    auto b = join(30);
    ready(b);
    ASSERT_TRUE(admission->commit(committed(b), peer, replay));
    EXPECT_FALSE(replay);
    ASSERT_TRUE(until([&] {
        auto v = runtime->current(b.placement_id);
        return v && v->authority.current->phase == gameshared::ZoneLifecycleAuthorityPhase::active;
    }));
    EXPECT_FALSE(admission->dequeue_activation());
    EXPECT_EQ(registry->count(), 1U);
    EXPECT_EQ(admission->pending_admission_count(), 1U);
    EXPECT_FALSE(admission->can_accept_lifecycle_event(b));
    auto same = join(60);
    same.session_id = a.session_id;
    EXPECT_FALSE(admission->try_begin(same));
}
TEST_F(HostReference, AbandonedDurableActivationRetainsBoundedAuthorityAndNeverAcknowledgesAReplay) {
    init(1, 1);
    auto j = join();
    ready(j);
    accept(j);
    admission->abandon(activation->join);
    EXPECT_EQ(admission->pending_gameplay_activation_count(), 1U);
    Admission::Receipt r;
    EXPECT_FALSE(admission->complete(j, r));
    EXPECT_FALSE(admission->commit(committed(j), peer, replay));
    EXPECT_FALSE(replay);
    EXPECT_EQ(registry->count(), 1U);
    EXPECT_TRUE(admission->can_accept_lifecycle_event(j));
    EXPECT_FALSE(admission->try_begin(join(60)));
}
TEST_F(HostReference, PreC2InitialDisconnectCannotRetainOrRebindTheOpenAdmission) {
    init(1, 1);
    auto j = join();
    ready(j);
    EXPECT_FALSE(admission->detach_committed(j, peer));
    connected = false;
    EXPECT_FALSE(admission->rebind_committed(committed(j), fresh));
    admission->cancel(j, "Canceled");
    EXPECT_FALSE(admission->commit(committed(j), peer, replay));
}
TEST_F(HostReference, SharedHostOwnsRuntimeDrainAndShutdown) {
    init(1, 1);
    auto j = join();
    ASSERT_TRUE(admission->try_begin(j));
    admission->pump();
    EXPECT_FALSE(admission->dequeue_result());
    std::optional<Admission::Result> r;
    ASSERT_TRUE(until([&] {
        r = admission->dequeue_result();
        return bool(r);
    }));
    ASSERT_TRUE(admission->mark_ready(*r));
    ASSERT_TRUE(admission->commit(committed(j), peer, replay));
    EXPECT_FALSE(admission->recovery_lifecycle_enabled());
    admission->dispose();
    EXPECT_TRUE(runtime->accepting());
    host->request_shutdown();
    ASSERT_TRUE(until([&] { return host->shutdown_completed(); }));
    EXPECT_EQ(registry->count(), 0U);
}
class NormalCloseReference : public HostReference {
  protected:
    using Ready = PlacementNormalCloseCoordinator::Ready;
    using Phase = gameshared::ZoneLifecycleAuthorityPhase;
    Admission::Join active = join();
    progress_wire::ZoneNormalCloseBegin2Packet begin;
    std::optional<Ready> result;
    void SetUp() override {
        init(4, 4);
        finish(active);
        begin = outbox_packet<decltype(begin)>(outbox_tuple(active));
        begin.retirement_id = id(88);
    }
    PlacementEventTicket reserve() {
        return runtime->try_reserve_event({gameshared::ZoneProgressEventKind::enemy_killed,
                                           id(86),
                                           active.user_id,
                                           active.session_epoch,
                                           active.placement_id,
                                           1,
                                           active.zone_id,
                                           {},
                                           "before"},
                                          100);
    }
    auto source(const Ready &r) {
        auto p = outbox_packet<progress_wire::ZoneSourceRetire2Packet>(outbox_tuple(r));
        p.retirement_reason = "Close";
        p.retirement_id = r.retirement_id;
        p.final_event_sequence = r.final_event_sequence;
        return p;
    }
    AuthorityRecord disk_authority() {
        const auto t = outbox_tuple(active);
        const OutboxIdentity identity{t.zone_id, t.zone_generation, t.user_id, t.session_epoch,
                                      t.placement_id};
        std::ifstream f(root / (outbox_digest(identity) + ".lifecycle"), std::ios::binary);
        std::string bytes(std::istreambuf_iterator<char>(f), {});
        return inspect_authority(bytes, identity).current.value();
    }
    void worker_barrier() {
        std::promise<void> signal;
        auto completed = signal.get_future();
        ASSERT_TRUE(PlacementPersistenceTestAccess::worker(*runtime).submit(
            {"placement", active.placement_id}, 1, [&] { signal.set_value(); }));
        ASSERT_EQ(completed.wait_for(3s), std::future_status::ready);
    }
    void wait_ready() {
        ASSERT_TRUE(until([&] {
            result = close->dequeue_ready();
            return bool(result);
        }));
    }
};
class MetadataOwnership : public NormalCloseReference, public testing::WithParamInterface<bool> {};
TEST_P(MetadataOwnership, JournalLockReturnsAtDetachAndSidecarLeaseRemainsOnlyWithClaimedOwnership) {
    ASSERT_TRUE(close->begin(begin, peer, result));
    wait_ready();
    auto tuple = outbox_tuple(active);
    PlacementOutboxRuntime::Receipt receipt{begin.retirement_id,
                                            gameshared::ZoneLifecycleReceiptReason::close, 0, id(89)};
    auto advance = [&](Phase from, Phase to) {
        bool done = false;
        EXPECT_TRUE(
            runtime->advance_retirement(tuple, receipt, from, to, [&](const auto &c) { done = c.success; }));
        return until([&] { return done; });
    };
    ASSERT_TRUE(advance(Phase::lifecycle_intent, Phase::lifecycle_recorded));
    ASSERT_TRUE(advance(Phase::lifecycle_recorded, Phase::retirement_accepted));
    EXPECT_FALSE(runtime->detach_legacy_retirement(tuple, 0, [](bool) {}));
    EXPECT_EQ(lease_releases.load(), 0u);
    PlacementOutboxRuntime::Metadata owned;
    unsigned callbacks = 0;
    ASSERT_TRUE(runtime->detach_retirement(tuple, receipt, [&](auto handle) {
        ++callbacks;
        ASSERT_TRUE(handle);
        if (GetParam())
            owned = std::move(handle);
    }));
    ASSERT_TRUE(until([&] { return callbacks > 0; }));
    EXPECT_FALSE(runtime->current(tuple.placement_id));
    auto identity = OutboxIdentity{tuple.zone_id, tuple.zone_generation, tuple.user_id, tuple.session_epoch,
                                   tuple.placement_id};
    auto proof = [&] { return LeaseProof{identity, LeaseMode::active, "holder", "request", 7, 900000}; };
    auto competitor = [&] { AuthoritySidecar other(root, identity, proof, false); };
    if (owned) {
        EXPECT_EQ(lease_releases.load(), 0u);
        auto record = runtime->retired_authority(owned);
        ASSERT_TRUE(record);
        EXPECT_EQ(record->phase, Phase::retirement_accepted);
        EXPECT_ANY_THROW(competitor());
        JournalAuthority authority{[] { return true; }, {}, LeaseMode::active, [] { return true; }, {}};
        EXPECT_NO_THROW((OutboxJournal(root, identity, {8, 32768, 3000000000LL, 131072}, authority, false)));
        runtime->release_retired(owned);
        runtime->release_retired(owned);
    }
    ASSERT_TRUE(until([&] { return lease_releases.load() == 1; }));
    EXPECT_NO_THROW(competitor());
    runtime->request_stop();
    ASSERT_TRUE(until([&] { return runtime->stopped(); }));
    EXPECT_EQ(lease_releases.load(), 1u);
}
INSTANTIATE_TEST_SUITE_P(Original, MetadataOwnership, testing::Bool());
TEST_F(NormalCloseReference, ConflictsCapacityAndStaleTrustedPeerHaveNoCloseEffects) {
    EXPECT_FALSE(close->begin(begin, stale, result));
    EXPECT_EQ(close->count_for_tests(), 0U);
    auto ticket = reserve();
    ASSERT_TRUE(ticket);
    ASSERT_TRUE(runtime->try_cancel_reservation(ticket));
    ASSERT_TRUE(close->begin(begin, peer, result));
    auto conflict = begin;
    conflict.retirement_id = id(89);
    EXPECT_FALSE(close->begin(conflict, peer, result));
    EXPECT_EQ(close->count_for_tests(), 1U);
}
TEST_F(NormalCloseReference, ShutdownCannotSynthesizeReadyOrAcceptedRetirement) {
    ASSERT_TRUE(close->begin(begin, peer, result));
    host->request_shutdown();
    ASSERT_TRUE(until([&] { return host->shutdown_completed(); }));
    EXPECT_FALSE(close->dequeue_ready());
    progress_wire::ZoneSourceRetire2Packet req{};
    req.placement_id = active.placement_id;
    EXPECT_FALSE(close->notify_source_retirement_accepted(req));
    EXPECT_TRUE(runtime->stopped());
}
TEST_F(NormalCloseReference, FullControlCapacityDefersWithoutFencingProduction) {
    auto gate = std::make_shared<std::promise<void>>();
    auto resume = gate->get_future().share();
    std::promise<void> entered;
    auto blocked = entered.get_future();
    ASSERT_TRUE(runtime->post(active.placement_id,
                              [&entered, resume](auto &) {
                                  entered.set_value();
                                  resume.wait_for(4s);
                              },
                              {}));
    ASSERT_EQ(blocked.wait_for(3s), std::future_status::ready);
    for (int i = 1; i < 4; ++i) {
        ASSERT_TRUE(runtime->post(active.placement_id, [](auto &) {}, {}));
    }
    ASSERT_TRUE(close->begin(begin, peer, result));
    EXPECT_EQ(close->count_for_tests(), 1U);
    EXPECT_EQ(runtime->current(active.placement_id)->authority.current->phase, Phase::active);
    auto ticket = reserve();
    ASSERT_TRUE(ticket);
    ASSERT_TRUE(runtime->try_cancel_reservation(ticket));
    EXPECT_TRUE(close->begin(begin, peer, result));
    gate->set_value();
    wait_ready();
    EXPECT_EQ(result->retirement_id, begin.retirement_id);
    EXPECT_EQ(result->final_event_sequence, 0);
}
TEST_F(NormalCloseReference, PreBeginCommitCompletesNormallyThenSavedEventMustAckBeforeReady) {
    auto ticket = reserve();
    ASSERT_TRUE(ticket);
    ASSERT_TRUE(close->begin(begin, peer, result));
    std::optional<PlacementCompletion> durable;
    ASSERT_TRUE(runtime->try_commit_reserved(ticket, [&](auto &c) { durable = c; }));
    ASSERT_TRUE(until([&] { return durable.has_value(); }));
    ASSERT_TRUE(durable->success);
    EXPECT_FALSE(close->dequeue_ready());
    std::optional<JournalEntry> saved;
    std::optional<bool> read;
    ASSERT_TRUE(runtime->post(
        active.placement_id, [&](auto &s) { saved = s.journal->transport_read().value().first; },
        [&](auto &c) { read = c.success; }));
    ASSERT_TRUE(until([&] { return read.has_value(); }));
    ASSERT_TRUE(*read);
    ASSERT_TRUE(saved);
    auto ack = TerminalAck::validated(saved->event, true, "Ok", saved->event.event_id);
    ASSERT_TRUE(runtime->post(active.placement_id, [ack](auto &s) { s.journal->acknowledge(ack); }, {}));
    wait_ready();
    EXPECT_EQ(result->final_event_sequence, saved->event.event_sequence);
    auto exact = source(*result);
    EXPECT_TRUE(close->allows_source_retirement(exact));
    auto wrong = exact;
    wrong.retirement_reason = "Switch";
    EXPECT_FALSE(close->allows_source_retirement(wrong));
    EXPECT_TRUE(close->has_placement(active.placement_id));
    wrong = exact;
    ++wrong.final_event_sequence;
    EXPECT_FALSE(close->notify_source_retirement_accepted(wrong));
    wrong = exact;
    wrong.retirement_id = id(99);
    EXPECT_FALSE(close->notify_source_retirement_accepted(wrong));
    EXPECT_EQ(close->count_for_tests(), 1U);
    EXPECT_TRUE(close->notify_source_retirement_accepted(exact));
    EXPECT_EQ(close->count_for_tests(), 0U);
}
TEST_F(NormalCloseReference, FailedDrainIntentFlushKeepsTheCloseObligationWithoutReadyOrRetirement) {
    boundary = [](int index, bool flushed) {
        if (index == 1 && flushed)
            throw std::runtime_error("durable intent fault");
    };
    ASSERT_TRUE(close->begin(begin, peer, result));
    ASSERT_TRUE(until([&] { return !runtime->current(active.placement_id); }));
    EXPECT_FALSE(close->dequeue_ready());
    EXPECT_EQ(close->count_for_tests(), 1U);
    Ready r{};
    EXPECT_FALSE(close->allows_source_retirement(source(r)));
}
TEST_F(NormalCloseReference, LostPeerAfterDrainIntentCannotAdvanceUntilExactCurrentPeerRebinds) {
    ASSERT_TRUE(close->begin(begin, peer, result));
    auto end = std::chrono::steady_clock::now() + 4s;
    while (runtime->pending_control(active.placement_id) && std::chrono::steady_clock::now() < end) {
        runtime->pump();
        std::this_thread::yield();
    }
    ASSERT_EQ(runtime->current(active.placement_id)->authority.current->phase, Phase::drain_intent);
    connected = false;
    host->drain_completions();
    EXPECT_EQ(runtime->current(active.placement_id)->authority.current->phase, Phase::drain_intent);
    EXPECT_FALSE(close->dequeue_ready());
    auto wrong = begin;
    wrong.retirement_id = id(98);
    EXPECT_FALSE(close->begin(wrong, fresh, result));
    ASSERT_TRUE(close->begin(begin, fresh, result));
    wait_ready();
    EXPECT_EQ(result->retirement_id, begin.retirement_id);
}
TEST_F(NormalCloseReference, LeaseLossAtDurableDrainIntentKeepsCloseWithoutReady) {
    boundary = [this](int index, bool flushed) {
        if (index == 3 && flushed)
            lease_current = false;
    };
    ASSERT_TRUE(close->begin(begin, peer, result));
    ASSERT_TRUE(until([&] { return runtime->count() == 0; }));
    EXPECT_FALSE(runtime->current(active.placement_id));
    EXPECT_FALSE(close->dequeue_ready());
    EXPECT_EQ(close->count_for_tests(), 1U);
}
TEST_F(NormalCloseReference, UnexpectedWorkerFatalCannotPublishReadyOrReserveRetirement) {
    PlacementGatherPermitRegistry permits(*runtime, *registry, 2, [] { return 100LL; });
    PlacementSourceRetirementCoordinator retirement(*runtime, *registry, permits, nullptr, 2);
    ASSERT_TRUE(close->begin(begin, peer, result));
    auto &worker = PlacementPersistenceTestAccess::worker(*runtime);
    ASSERT_TRUE(
        worker.submit({"placement", active.placement_id}, 1, [] { throw std::runtime_error("fatal"); }));
    ASSERT_TRUE(until([&] { return worker.stopped(); }));
    ASSERT_TRUE(worker.fatal());
    EXPECT_FALSE(close->dequeue_ready());
    EXPECT_FALSE(runtime->post(active.placement_id, [](auto &s) { s.journal->seal(); }, {}));
    EXPECT_EQ(retirement.obligation_count_for_tests(), 0U);
    EXPECT_EQ(close->count_for_tests(), 1U);
}
TEST_F(NormalCloseReference, OnlyExactRetirementFreesEitherOfTwoCloseSlots) {
    auto second = join(21), third = join(41);
    finish(second);
    finish(third);
    PlacementNormalCloseCoordinator bounded(*runtime, *registry, 2);
    auto b = outbox_packet<decltype(begin)>(outbox_tuple(second));
    auto c = outbox_packet<decltype(begin)>(outbox_tuple(third));
    b.retirement_id = id(78);
    c.retirement_id = id(79);
    ASSERT_TRUE(bounded.begin(begin, peer, result));
    ASSERT_TRUE(bounded.begin(b, peer, result));
    EXPECT_FALSE(bounded.begin(c, peer, result));
    auto conflict = begin;
    conflict.retirement_id = id(99);
    EXPECT_FALSE(bounded.begin(conflict, peer, result));
    EXPECT_EQ(bounded.count_for_tests(), 2U);
    ASSERT_TRUE(until([&] {
        bounded.drain_main_loop();
        return bounded.begin(begin, peer, result) && result.has_value();
    }));
    EXPECT_EQ(bounded.count_for_tests(), 2U);
    auto accepted = source(*result), wrong = accepted;
    wrong.consumer_claim_id = id(98);
    EXPECT_FALSE(bounded.notify_source_retirement_accepted(wrong));
    EXPECT_FALSE(bounded.begin(c, peer, result));
    ASSERT_TRUE(bounded.notify_source_retirement_accepted(accepted));
    ASSERT_TRUE(bounded.begin(c, peer, result));
    EXPECT_EQ(bounded.count_for_tests(), 2U);
}
class CloseWithPermit : public NormalCloseReference, public testing::WithParamInterface<bool> {};
TEST_P(CloseWithPermit, PreBeginTicketAndPermitCanFinishWhileNewProductionIsFenced) {
    using G = GatherPermitRegistry;
    PlacementGatherPermitRegistry permits(*runtime, *registry, 4, [] { return 100LL; });
    auto production = reserve();
    ASSERT_TRUE(production);
    auto g = outbox_packet<G::Request>(outbox_tuple(active));
    g.permit_id = id(64);
    g.command_epoch = 7;
    g.sequence = 1;
    g.operation = "Gather";
    g.command_input_hash = std::string(64, 'A');
    g.frozen_request_byte_count = 1024;
    g.node_id = "node";
    g.transfer_generation = 1;
    std::optional<G::Grant> grant;
    ASSERT_TRUE(permits.request(g, peer, grant));
    ASSERT_TRUE(until([&] {
        permits.drain_main_loop();
        auto p = permits.dequeue_outbound();
        return p && std::holds_alternative<G::Grant>(*p);
    }));
    ASSERT_TRUE(close->begin(begin, peer, result));
    ASSERT_TRUE(close->begin(begin, peer, result));
    ASSERT_TRUE(until([&] {
        return runtime->current(active.placement_id)->authority.current->phase == Phase::drain_intent;
    }));
    EXPECT_FALSE(reserve());
    auto later = g;
    later.permit_id = id(99);
    ++later.sequence;
    EXPECT_FALSE(permits.request(later, peer, grant));
    std::optional<PlacementCompletion> commit;
    if (GetParam())
        ASSERT_TRUE(runtime->try_commit_reserved(production, [&](auto &value) { commit = value; }));
    else
        ASSERT_TRUE(runtime->try_cancel_reservation(production));
    auto release = outbox_packet<G::Release>(outbox_tuple(active));
    release.permit_id = g.permit_id;
    release.command_epoch = g.command_epoch;
    release.sequence = g.sequence;
    release.operation = g.operation;
    release.command_input_hash = g.command_input_hash;
    release.frozen_request_byte_count = g.frozen_request_byte_count;
    std::optional<G::Receipt> receipt;
    ASSERT_TRUE(permits.release(release, peer, receipt));
    EXPECT_FALSE(close->dequeue_ready());
    ASSERT_TRUE(until([&] {
        permits.drain_main_loop();
        if (auto p = permits.dequeue_outbound(); p && std::holds_alternative<G::Receipt>(*p))
            receipt = std::get<G::Receipt>(*p);
        return receipt && !permits.active_count_for_placement(active.placement_id);
    }));
    if (GetParam()) {
        ASSERT_TRUE(commit && commit->success && commit->event);
        EXPECT_FALSE(close->dequeue_ready());
        std::optional<LeaseProof> proof;
        std::optional<gameshared::ZoneProgressEvent> oldest;
        ASSERT_TRUE(runtime->post(active.placement_id,
                                  [&](auto &s) {
                                      oldest = s.journal->state().pending.front().event;
                                      proof = s.refresh_transport_proof();
                                  },
                                  {}));
        ASSERT_TRUE(until([&] { return !runtime->pending_control(active.placement_id); }));
        ASSERT_TRUE(proof);
        ASSERT_EQ(oldest, commit->event);
        auto ack = TerminalAck::validated(*oldest, true, "Ok", oldest->event_id);
        ASSERT_TRUE(runtime->post(active.placement_id, [ack](auto &s) { s.journal->acknowledge(ack); }, {}));
    }
    wait_ready();
    EXPECT_EQ(result->final_event_sequence, GetParam() ? 1 : 0);
    EXPECT_FALSE(close->dequeue_ready());
    EXPECT_EQ(runtime->current(active.placement_id)->journal.seal_state,
              gameshared::ZoneLifecycleOutboxSealState::sealed);
}
INSTANTIATE_TEST_SUITE_P(Original, CloseWithPermit, testing::Bool());
class CloseReadyPeer : public NormalCloseReference, public testing::WithParamInterface<bool> {};
TEST_P(CloseReadyPeer, PublishesOnlyAfterTheLifecycleIntentCompletionOnTheCurrentPeer) {
    auto caller = begin;
    ASSERT_TRUE(close->begin(caller, peer, result));
    caller.user_id = "mutated";
    caller.retirement_id = id(91);
    worker_barrier();
    ASSERT_EQ(disk_authority().phase, Phase::drain_intent);
    EXPECT_FALSE(reserve());
    host->drain_completions();
    EXPECT_EQ(runtime->current(active.placement_id)->authority.current->phase, Phase::drain_intent);
    host->drain_completions();
    worker_barrier();
    EXPECT_EQ(disk_authority().phase, Phase::draining);
    host->drain_completions();
    worker_barrier();
    EXPECT_EQ(disk_authority().phase, Phase::draining);
    host->drain_completions();
    worker_barrier();
    EXPECT_EQ(disk_authority().phase, Phase::drain_ready);
    EXPECT_FALSE(close->dequeue_ready());
    host->drain_completions();
    worker_barrier();
    EXPECT_EQ(disk_authority().phase, Phase::lifecycle_intent);
    EXPECT_FALSE(close->dequeue_ready());
    if (GetParam()) {
        connected = false;
        host->drain_completions();
        EXPECT_FALSE(close->dequeue_ready());
        bool rebound_live = true;
        auto rebound = std::make_shared<TrustedOutboxConnection>([&](auto) { return rebound_live; });
        ASSERT_TRUE(close->begin(begin, rebound, result));
        EXPECT_FALSE(result);
        host->drain_completions();
        rebound_live = false;
        EXPECT_FALSE(close->dequeue_ready());
        ASSERT_TRUE(close->begin(begin, fresh, result));
    } else {
        host->drain_completions();
        result = close->dequeue_ready();
    }
    ASSERT_TRUE(result);
    EXPECT_EQ(result->user_id, begin.user_id);
    EXPECT_EQ(result->retirement_id, begin.retirement_id);
}
INSTANTIATE_TEST_SUITE_P(Original, CloseReadyPeer, testing::Bool());
class ExactSourceRetirement : public NormalCloseReference, public testing::WithParamInterface<int> {};
TEST_P(ExactSourceRetirement, RequiresExactPeerAndRetainsRecoveryConfirmedForDatabaseCompletion) {
    using Source = SourceRetirementCoordinator;
    const bool recovery = GetParam() == 2, reconnect = GetParam() == 1;
    PlacementGatherPermitRegistry permits(*runtime, *registry, 2, [] { return 100LL; });
    PlacementSourceRetirementCoordinator retirement(*runtime, *registry, permits, nullptr, 2);
    ASSERT_TRUE(close->begin(begin, peer, result));
    wait_ready();
    if (recovery) {
        std::optional<bool> persisted;
        ASSERT_TRUE(runtime->post(
            active.placement_id,
            [&](auto &s) {
                auto r = *s.sidecar->checkpoint().current;
                ++r.generation;
                r.correlations.recovery_id = id(70);
                r.recovery_action = gameshared::ZoneLifecycleRecoveryAction::recovery_close;
                s.sidecar->persist(encode_authority(r, s.identity));
            },
            [&](auto &c) { persisted = c.success; }));
        ASSERT_TRUE(until([&] { return persisted.has_value(); }));
        ASSERT_TRUE(*persisted);
    }
    const auto r = source(*result);
    bool replayed = false;
    std::optional<Source::Receipt> receipt;
    auto owner = peer;
    ASSERT_TRUE(retirement.request(r, owner, receipt, replayed));
    ASSERT_TRUE(close->notify_source_retirement_accepted(r));
    ASSERT_TRUE(retirement.request(r, owner, receipt, replayed));
    EXPECT_FALSE(receipt);
    if (reconnect) {
        connected = false;
        worker_barrier();
        runtime->pump();
        retirement.drain_main_loop();
        EXPECT_EQ(runtime->count(), 1U);
        EXPECT_FALSE(retirement.claim_local_retirement());
        auto wrong = r;
        wrong.consumer_claim_id = id(98);
        EXPECT_FALSE(retirement.request(wrong, fresh, receipt, replayed));
        owner = fresh;
        ASSERT_TRUE(retirement.request(r, owner, receipt, replayed));
    }
    auto drive = [&](auto condition) {
        return until([&] {
            retirement.drain_main_loop();
            return condition();
        });
    };
    Source::Claim leave;
    ASSERT_TRUE(drive([&] {
        leave = retirement.claim_local_retirement();
        return bool(leave);
    }));
    EXPECT_TRUE(leave->requires_local_leave);
    EXPECT_EQ(disk_authority().phase, Phase::retirement_accepted);
    EXPECT_EQ(runtime->count(), 0U);
    EXPECT_FALSE(retirement.complete_local_retirement(leave, receipt));
    ASSERT_FALSE(receipt);
    ASSERT_TRUE(drive([&] {
        leave = retirement.claim_local_retirement();
        return bool(leave);
    }));
    EXPECT_FALSE(leave->requires_local_leave);
    EXPECT_EQ(disk_authority().phase, Phase::receipt_ready);
    ASSERT_TRUE(retirement.complete_local_retirement(leave, receipt));
    ASSERT_TRUE(receipt && !receipt->receipt_id.empty());
    const auto receipt_id = receipt->receipt_id;
    ASSERT_TRUE(retirement.request(r, owner, receipt, replayed));
    EXPECT_EQ(receipt->receipt_id, receipt_id);
    auto confirm = outbox_packet<Source::Confirm>(outbox_tuple(r));
    confirm.retirement_id = r.retirement_id;
    confirm.retirement_reason = r.retirement_reason;
    confirm.final_event_sequence = r.final_event_sequence;
    confirm.receipt_id = receipt_id;
    std::optional<Source::Applied> applied;
    EXPECT_FALSE(retirement.apply_normal_retirement(confirm, owner, applied));
    ASSERT_TRUE(drive([&] {
        worker_barrier();
        return disk_authority().phase == Phase::confirmed;
    }));
    runtime->pump();
    retirement.drain_main_loop();
    if (recovery) {
        EXPECT_FALSE(retirement.apply_normal_retirement(confirm, owner, applied));
        EXPECT_FALSE(retirement.confirm(confirm, owner));
        EXPECT_EQ(retirement.obligation_count_for_tests(), 1U);
        EXPECT_FALSE(retirement.claim_local_retirement());
    } else {
        ASSERT_TRUE(retirement.apply_normal_retirement(confirm, owner, applied));
        EXPECT_EQ(applied->source_retire_receipt_id, receipt_id);
        EXPECT_EQ(retirement.obligation_count_for_tests(), 1U);
        auto ack = outbox_packet<Source::AppliedReceipt>(outbox_tuple(r));
        ack.retirement_reason = r.retirement_reason;
        ack.retirement_id = r.retirement_id;
        ack.final_event_sequence = r.final_event_sequence;
        ack.applied_id = applied->applied_id;
        ack.source_retire_receipt_id = receipt_id;
        ASSERT_TRUE(retirement.complete_normal_applied_receipt(ack, owner));
        EXPECT_EQ(retirement.obligation_count_for_tests(), 0U);
        ASSERT_TRUE(until([&] { return PlacementPersistenceTestAccess::maintenance_count(*runtime) == 0; }));
    }
}
INSTANTIATE_TEST_SUITE_P(Original, ExactSourceRetirement, testing::Range(0, 3));
class InvalidMaintenanceBegin : public NormalCloseReference, public testing::WithParamInterface<int> {};
TEST_P(InvalidMaintenanceBegin, InvalidBeginCannotRegisterTheLeaseCapability) {
    auto owner = peer;
    switch (GetParam()) {
    case 0:
        begin.protocol_version = 0;
        break;
    case 1:
        ++begin.consumer_epoch;
        break;
    case 2:
        begin.retirement_id = "not-canonical";
        break;
    case 3:
        owner = stale;
        break;
    }
    EXPECT_FALSE(close->begin(begin, owner, result));
    EXPECT_EQ(PlacementPersistenceTestAccess::maintenance_count(*runtime), 0U);
}
INSTANTIATE_TEST_SUITE_P(Original, InvalidMaintenanceBegin, testing::Range(0, 4));
TEST_F(NormalCloseReference, CapacityDeferredDuplicateBeginOwnsOneMaintenanceUntilDispose) {
    for (int i = 0; i < 4; ++i)
        ASSERT_TRUE(runtime->post(active.placement_id, [](auto &) {}, {}));
    ASSERT_TRUE(close->begin(begin, peer, result));
    ASSERT_EQ(PlacementPersistenceTestAccess::maintenance_count(*runtime), 1U);
    auto cap = PlacementPersistenceTestAccess::maintenance(*runtime, active.placement_id);
    ASSERT_TRUE(close->begin(begin, peer, result));
    EXPECT_EQ(PlacementPersistenceTestAccess::maintenance(*runtime, active.placement_id), cap);
    EXPECT_EQ(runtime->current(active.placement_id)->authority.current->phase, Phase::active);
    close->dispose();
    EXPECT_EQ(PlacementPersistenceTestAccess::maintenance_count(*runtime), 0U);
}
class QueuedMaintenanceInvalidation : public NormalCloseReference, public testing::WithParamInterface<int> {};
TEST_P(QueuedMaintenanceInvalidation, LateWorkerCannotReviveInvalidatedProof) {
    PlacementGatherPermitRegistry permits(*runtime, *registry, 2, [] { return 100LL; });
    PlacementSourceRetirementCoordinator retirement(*runtime, *registry, permits, nullptr, 2);
    ASSERT_TRUE(close->begin(begin, peer, result));
    wait_ready();
    auto cap = PlacementPersistenceTestAccess::maintenance(*runtime, active.placement_id);
    ASSERT_TRUE(cap);
    std::promise<void> entered, resume;
    auto started = entered.get_future();
    auto gate = resume.get_future().share();
    ASSERT_TRUE(
        PlacementPersistenceTestAccess::worker(*runtime).submit({"placement", active.placement_id}, 1, [&] {
            entered.set_value();
            gate.wait_for(4s);
        }));
    EXPECT_EQ(started.wait_for(3s), std::future_status::ready);
    cap->last.reset();
    cap->next_attempt = {};
    runtime->pump();
    EXPECT_TRUE(cap->busy);
    auto n = PlacementPersistenceTestAccess::control_jobs(*runtime);
    for (int i = 0; i < 20; ++i)
        runtime->pump();
    EXPECT_EQ(PlacementPersistenceTestAccess::control_jobs(*runtime), n);
    switch (GetParam()) {
    case 0:
        connected = false;
        runtime->pump();
        break;
    case 1:
        runtime->cancel_maintenance(outbox_tuple(active), begin.retirement_id);
        break;
    case 2:
        lease_current = false;
        break;
    case 3:
        runtime->request_stop();
        break;
    }
    resume.set_value();
    ASSERT_TRUE(until([&] { return !cap->busy; }));
    EXPECT_FALSE(cap->last);
    EXPECT_EQ(close->count_for_tests(), 1U);
    EXPECT_FALSE(retirement.claim_local_retirement());
}
INSTANTIATE_TEST_SUITE_P(Original, QueuedMaintenanceInvalidation, testing::Range(0, 4));
class CloseRetirementBoundary : public NormalCloseReference,
                                public testing::WithParamInterface<std::tuple<int, int>> {};
TEST_P(CloseRetirementBoundary, AcceptedFaultRetainsTheExactObligationAtEveryReportedEffect) {
    using Source = SourceRetirementCoordinator;
    PlacementGatherPermitRegistry permits(*runtime, *registry, 2, [] { return 100LL; });
    PlacementSourceRetirementCoordinator retirement(*runtime, *registry, permits, nullptr, 2);
    ASSERT_TRUE(close->begin(begin, peer, result));
    wait_ready();
    const auto request = source(*result);
    const auto [target, flush] = GetParam();
    std::atomic<int> transitions{};
    std::atomic<bool> faulted{};
    boundary = [&](int step, bool durable) {
        if (step != flush || !durable || ++transitions != target)
            return;
        faulted = true;
        throw std::runtime_error("injected retirement checkpoint failure");
    };
    bool replayed = false;
    std::optional<Source::Receipt> receipt;
    std::optional<Source::Applied> applied;
    ASSERT_TRUE(retirement.request(request, peer, receipt, replayed));
    ASSERT_TRUE(close->notify_source_retirement_accepted(request));
    auto drive = [&](auto condition) {
        return until([&] {
            retirement.drain_main_loop();
            return condition();
        });
    };
    if (target >= 3) {
        Source::Claim leave;
        ASSERT_TRUE(drive([&] {
            leave = retirement.claim_local_retirement();
            return bool(leave);
        }));
        ASSERT_TRUE(leave->requires_local_leave);
        EXPECT_FALSE(retirement.complete_local_retirement(leave, receipt));
    }
    Source::Confirm confirm{};
    if (target == 4) {
        Source::Claim delivery;
        ASSERT_TRUE(drive([&] {
            delivery = retirement.claim_local_retirement();
            return bool(delivery);
        }));
        ASSERT_FALSE(delivery->requires_local_leave);
        ASSERT_TRUE(retirement.complete_local_retirement(delivery, receipt));
        confirm = outbox_packet<Source::Confirm>(outbox_tuple(request));
        confirm.retirement_id = request.retirement_id;
        confirm.final_event_sequence = request.final_event_sequence;
        confirm.retirement_reason = request.retirement_reason;
        confirm.receipt_id = receipt->receipt_id;
        EXPECT_FALSE(retirement.apply_normal_retirement(confirm, peer, applied));
    }
    ASSERT_TRUE(drive([&] { return faulted.load(); }));
    // A FIFO marker makes the failed write's owner completion observable without wall-clock sleeps.
    std::promise<void> finished;
    auto complete = finished.get_future();
    ASSERT_TRUE(PlacementPersistenceTestAccess::worker(*runtime).submit({"placement", active.placement_id}, 1,
                                                                        [&] { finished.set_value(); }));
    ASSERT_EQ(complete.wait_for(3s), std::future_status::ready);
    runtime->pump();
    retirement.drain_main_loop();
    EXPECT_FALSE(retirement.claim_local_retirement());
    ASSERT_TRUE(retirement.request(request, peer, receipt, replayed));
    if (target == 4) {
        ASSERT_TRUE(receipt);
        EXPECT_EQ(receipt->receipt_id, confirm.receipt_id);
        EXPECT_FALSE(retirement.apply_normal_retirement(confirm, peer, applied));
        EXPECT_FALSE(applied);
    } else {
        EXPECT_FALSE(receipt);
    }
    EXPECT_EQ(retirement.obligation_count_for_tests(), 1U);
    boundary = {};
}
INSTANTIATE_TEST_SUITE_P(Original, CloseRetirementBoundary,
                         testing::Combine(testing::Range(1, 5), testing::Values(1, 3)));
enum class Action { owner_loss, rebind, fault };
class HostFlush : public HostReference, public testing::WithParamInterface<std::tuple<int, Action>> {};
TEST_P(HostFlush, RevalidatesCapabilityAfterDurableFooter) {
    auto [target, action] = GetParam();
    std::atomic<int> generation{};
    std::promise<void> entered, release;
    auto blocked = entered.get_future();
    auto gate = release.get_future().share();
    boundary = [&, gate](int step, bool flushed) {
        if (!flushed || step != 3 || ++generation != target)
            return;
        entered.set_value();
        if (action == Action::fault)
            throw std::runtime_error("durable footer fault");
        if (gate.wait_for(5s) != std::future_status::ready)
            throw std::runtime_error("host did not release barrier");
    };
    init(1, 1);
    auto j = join();
    ready(j);
    ASSERT_TRUE(admission->commit(committed(j), peer, replay));
    ASSERT_TRUE(until([&] { return blocked.wait_for(0s) == std::future_status::ready; }));
    if (action == Action::rebind) {
        ASSERT_TRUE(admission->detach_committed(j, peer));
    }
    if (action != Action::fault)
        connected = false;
    release.set_value();
    ASSERT_TRUE(until([&] { return !runtime->pending_control(j.placement_id); }));
    EXPECT_FALSE(admission->dequeue_activation());
    EXPECT_EQ(registry->count(), 0U);
    EXPECT_EQ(admission->pending_admission_count(), 1U);
    EXPECT_EQ(admission->pending_gameplay_activation_count(), 0U);
    EXPECT_FALSE(admission->can_accept_lifecycle_event(j));
    if (action == Action::rebind) {
        auto c = committed(j), wrong = c;
        wrong.consumer_claim_id = id(97);
        EXPECT_FALSE(admission->rebind_committed(wrong, fresh));
        EXPECT_FALSE(admission->rebind_committed(c, peer));
        ASSERT_TRUE(admission->rebind_committed(c, fresh));
        ASSERT_TRUE(until([&] {
            activation = admission->dequeue_activation();
            return bool(activation);
        }));
        EXPECT_EQ(activation->join.admission_attempt_id, j.admission_attempt_id);
        EXPECT_FALSE(admission->dequeue_activation());
        Admission::Receipt r;
        ASSERT_TRUE(admission->complete(activation->join, r));
        EXPECT_EQ(registry->count(), 1U);
        EXPECT_FALSE(admission->rebind_committed(c, fresh));
    } else {
        EXPECT_FALSE(admission->commit(committed(j), peer, replay));
        EXPECT_FALSE(admission->try_begin(join(60)));
    }
}
INSTANTIATE_TEST_SUITE_P(Original, HostFlush,
                         testing::Combine(testing::Values(2, 3),
                                          testing::Values(Action::owner_loss, Action::rebind,
                                                          Action::fault)));
} // namespace
} // namespace seamless::zone
