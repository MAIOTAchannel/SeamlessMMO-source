#include "outbox_persistence_test_access.hpp"
#include <future>
#include <set>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <gtest/gtest.h>
#include <seamless/zone/durable_admission.hpp>
#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/zone/outbox_gather_permit.hpp>

namespace seamless::zone {
namespace {
using G = GatherPermitRegistry;
using Phase = gameshared::ZoneLifecyclePermitPhase;
using namespace std::chrono_literals;
constexpr auto id = "01234567-89ab-4cde-8123-0123456789ab";
struct TempDir {
    char path[32] = "/tmp/gather-XXXXXX";
    TempDir() {
        if (!mkdtemp(path))
            throw std::runtime_error("mkdtemp failed");
    }
    ~TempDir() { std::filesystem::remove_all(path); }
};
class GatherHandoff : public testing::Test {
  protected:
    TempDir dir;
    std::chrono::steady_clock::time_point mono{};
    bool original_live = true;
    std::atomic<std::int64_t> clock_ms{100};
    std::atomic<unsigned> proof_attempts{};
    bool transient_failures{}, rotate{};
    std::mutex attempts_lock;
    std::vector<std::string> attempted;

    std::atomic<bool> fail_sidecar{};
    std::atomic<bool> lease_live{true};
    PlacementTuple tuple{
        2,       "session", "user", id,        2, 3, id, "gateway", 5, id, "11111111111141118111111111111111",
        "trial", 8,         id,     "Initial", ""};
    OutboxConnection peer = std::make_shared<TrustedOutboxConnection>([this](auto) { return original_live; });
    OutboxConnection replacement = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    PlacementOutboxRuntime runtime{dir.path,
                                   {1, 1024, 3000000000LL, 8192},
                                   4,
                                   16,
                                   [this](auto identity) {
                                       return JournalAuthority{
                                           [this] { return lease_live.load(); },
                                           {},
                                           LeaseMode::active,
                                           [this] { return lease_live.load(); },
                                           [this, identity](auto lead) -> std::optional<LeaseProof> {
                                               if (lead == 11s) {
                                                   auto number = ++proof_attempts;
                                                   if (rotate) {
                                                       std::lock_guard lock(attempts_lock);
                                                       attempted.push_back(identity.placement);
                                                       if (number <= 2)
                                                           return {};
                                                   }
                                                   if (transient_failures && number == 2)
                                                       throw std::runtime_error("transport unavailable");
                                                   if (transient_failures && number < 8)
                                                       return {};
                                               }
                                               return LeaseProof{identity,
                                                                 LeaseMode::active,
                                                                 "11111111111141118111111111111111",
                                                                 "22222222222242228222222222222222",
                                                                 7,
                                                                 clock_ms.load() + 99900};
                                           },
                                           {},
                                           [this](int boundary, bool durable) {
                                               if (boundary == 1 && durable && fail_sidecar.exchange(false))
                                                   throw std::runtime_error("injected sidecar fault");
                                           }};
                                   },
                                   [this] { return mono; },
                                   PlacementOutboxRuntime::DataLimits{2, 4096},
                                   nullptr,
                                   1}; // One thread: tests block the whole worker.
    OutboxLifecycleRegistry registry{4};
    DurableAdmissionCoordinator admission{runtime,
                                          registry,
                                          4,
                                          std::string(32, 'k'),
                                          gameshared::TransferSkillCatalogSnapshot::create({}).value(),
                                          [] { return 100; }};
    PlacementGatherPermitRegistry gather{runtime, registry, 4, [this] { return clock_ms.load(); }};
    template <class T> T message() {
        auto p = outbox_packet<T>(tuple);
        p.permit_id = id;
        p.command_epoch = 7;
        p.sequence = 1;
        p.operation = "Gather";
        p.command_input_hash = std::string(64, 'A');
        p.frozen_request_byte_count = 1024;
        return p;
    }
    G::Request request;
    G::Release release;
    std::optional<G::Grant> grant;
    std::optional<G::Receipt> receipt;
    void SetUp() override {
        request = message<G::Request>();
        request.node_id = "node";
        request.transfer_generation = 1;
        release = message<G::Release>();
        activate(tuple);
    }
    void activate(const PlacementTuple &placement) {
        auto join = outbox_packet<AdmissionCoordinator::Join>(placement);
        ASSERT_TRUE(admission.try_begin(join));
        std::optional<AdmissionCoordinator::Result> ready;
        auto deadline = std::chrono::steady_clock::now() + 5s;
        while (!ready && std::chrono::steady_clock::now() < deadline) {
            admission.pump();
            ready = admission.dequeue_result();
            std::this_thread::yield();
        }
        ASSERT_TRUE(ready);
        ASSERT_TRUE(admission.mark_ready(*ready));
        std::optional<AdmissionCoordinator::Receipt> replay;
        ASSERT_TRUE(
            admission.commit(outbox_packet<AdmissionCoordinator::Committed>(placement), peer, replay));
        std::optional<AdmissionCoordinator::Activation> activation;
        while (!activation && std::chrono::steady_clock::now() < deadline) {
            admission.pump();
            activation = admission.dequeue_activation();
            std::this_thread::yield();
        }
        ASSERT_TRUE(activation);
        AdmissionCoordinator::Receipt committed;
        ASSERT_TRUE(admission.complete(join, committed));
    }
    // FIFO read of the actual worker checkpoint. The test thread does not deliver a completion here.
    Phase checkpoint() {
        auto read = std::make_shared<std::promise<Phase>>();
        auto result = read->get_future();
        if (!runtime.post(
                tuple.placement_id,
                [read](auto &s) { read->set_value(s.sidecar->checkpoint().current.value().permit_phase); },
                {}))
            throw std::runtime_error("checkpoint read refused");
        if (result.wait_for(5s) != std::future_status::ready)
            throw std::runtime_error("checkpoint read timed out");
        return result.get();
    }
    void publish(Phase expected) {
        for (int i = 0; i < 12 && checkpoint() != expected; i++) {
            runtime.pump();
            gather.drain_main_loop();
        }
        ASSERT_EQ(checkpoint(), expected);
        auto verify_no_early_effect = [&] {
            if (expected == Phase::granted) {
                EXPECT_TRUE(gather.request(request, peer, grant));
                EXPECT_FALSE(grant);
                EXPECT_FALSE(gather.current_outbound_control(message<G::Grant>(), peer));
                EXPECT_FALSE(gather.release(release, peer, receipt));
            } else if (expected == Phase::released) {
                EXPECT_EQ(gather.active_count_for_tests(), 1U);
                EXPECT_FALSE(gather.current_outbound_control(message<G::Receipt>(), peer));
            }
        };
        verify_no_early_effect();
        EXPECT_EQ(gather.pending_outbound_count_for_drain(), 0U);
        runtime.pump();
        verify_no_early_effect();
        EXPECT_EQ(gather.pending_outbound_count_for_drain(), 0U);
        gather.drain_main_loop();
        EXPECT_EQ(gather.pending_outbound_count_for_drain(), 1U);
    }
    G::Claim claim(const G::Offer &o, int epoch) {
        auto c = message<G::Claim>();
        c.lease_holder_id = o.lease_holder_id;
        c.lease_request_id = o.lease_request_id;
        c.lease_mode = o.lease_mode;
        c.lease_runtime_generation = o.lease_runtime_generation;
        c.lease_fencing_token = o.lease_fencing_token;
        c.lease_expires_unix_milliseconds = o.lease_expires_unix_milliseconds;
        c.current_consumer_epoch = epoch;
        c.current_consumer_claim_id =
            epoch == 4 ? "00000000-0000-0000-0000-000000000104" : "00000000-0000-0000-0000-000000000105";
        c.current_gateway_instance_id = "recovery-gateway";
        c.current_routing_owner_fencing_token = 100 + epoch;
        return c;
    }
    template <class Packet> Packet take() {
        auto until = std::chrono::steady_clock::now() + 3s;
        do {
            runtime.pump();
            gather.drain_main_loop();
            if (auto p = gather.dequeue_outbound()) {
                if (auto result = std::get_if<Packet>(&*p))
                    return *result;
            }
            std::this_thread::yield();
        } while (std::chrono::steady_clock::now() < until);
        throw std::runtime_error("expected gather packet");
    }
    bool enemy(PlacementOutboxRuntime::Done done = {}) {
        gameshared::ZoneProgressEvent e{gameshared::ZoneProgressEventKind::enemy_killed,
                                        id,
                                        tuple.user_id,
                                        tuple.session_epoch,
                                        tuple.placement_id,
                                        1,
                                        tuple.zone_id,
                                        {},
                                        "one"};
        return runtime.submit_event(e, 100, std::move(done));
    }
    void granted() {
        ASSERT_TRUE(gather.request(request, peer, grant));
        EXPECT_FALSE(grant);
        auto g = take<G::Grant>();
        EXPECT_EQ(g.permit_id, request.permit_id);
    }
    void released() {
        ASSERT_TRUE(gather.release(release, peer, receipt));
        EXPECT_FALSE(receipt);
        auto r = take<G::Receipt>();
        EXPECT_EQ(r.permit_id, request.permit_id);
    }
    void ordinary_drain(bool transfer, bool draining) {
        std::optional<PlacementCompletion> result;
        ASSERT_TRUE(runtime.post(
            tuple.placement_id,
            [&, transfer, draining](auto &storage) {
                using namespace gameshared;
                auto r = *storage.sidecar->checkpoint().current;
                r.correlations.retirement_id = "00000000-0000-4000-8000-000000000700";
                if (transfer) {
                    ZoneTransferHandoff h;
                    h.handoff_id = "00000000-0000-4000-8000-000000000705";
                    h.transfer_id = "00000000-0000-4000-8000-000000000701";
                    h.source = tuple;
                    h.destination = tuple;
                    h.destination.placement_id = "00000000-0000-4000-8000-000000000702";
                    h.destination.zone_id = "00000000-0000-4000-8000-000000000703";
                    h.destination.zone_name = "destination";
                    ++h.destination.zone_generation;
                    h.destination.admission_attempt_id = "00000000-0000-4000-8000-000000000704";
                    h.destination.admission_purpose = "Transfer";
                    h.destination.transfer_id = h.transfer_id;
                    r.handoff = ZoneLifecycleSignedHandoff{handoff_bytes(h).value(),
                                                           sign_handoff(h, std::string(32, 'k')).value()};
                    r.correlations.transfer_id = h.transfer_id;
                    r.correlations.handoff_id = h.handoff_id;
                    r.correlations.handoff_payload_hash = handoff_hash(h).value();
                }
                r.operation_intent =
                    transfer ? ZoneLifecycleOperationIntent::switch_ : ZoneLifecycleOperationIntent::close;
                r.phase = ZoneLifecycleAuthorityPhase::drain_intent;
                ++r.generation;
                storage.sidecar->persist(encode_authority(r, storage.identity));
                if (transfer)
                    storage.transfer_production_fenced = true;
                else
                    storage.normal_close_intent_durable = true;
                if (draining) {
                    r.phase = ZoneLifecycleAuthorityPhase::draining;
                    ++r.generation;
                    storage.sidecar->persist(encode_authority(r, storage.identity));
                }
            },
            [&](const auto &c) { result = c; }));
        const auto end = std::chrono::steady_clock::now() + 3s;
        while (!result && std::chrono::steady_clock::now() < end) {
            runtime.pump();
            std::this_thread::yield();
        }
        ASSERT_TRUE(result && result->success);
    }
    void replace_request() {
        request.permit_id = release.permit_id = "00000000-0000-0000-0000-000000000091";
        ++request.sequence;
        ++release.sequence;
    }
    G::Offer offer() {
        for (int i = 0; i < 12; i++) {
            checkpoint();
            runtime.pump();
            gather.drain_main_loop();
            auto p = gather.dequeue_outbound();
            if (p && std::holds_alternative<G::Offer>(*p))
                return std::get<G::Offer>(*p);
        }
        throw std::runtime_error("expected recovery offer");
    }
};
class PermitGrace : public GatherHandoff, public testing::WithParamInterface<bool> {};
TEST_P(PermitGrace, ShutdownFaultsUnusedAtFiveSecondsAndPreservesAcceptedReleaseUntilOwnerDrain) {
    using State = PlacementOutboxRuntime::Permit::State;
    gameshared::ZoneLifecycleGatherPermit permit{tuple, id, 7, 1, "Gather", std::string(64, 'A'), 1024};
    auto ticket = runtime.reserve_operation(permit);
    ASSERT_TRUE(ticket);
    std::promise<void> started, released;
    auto wait = released.get_future();
    ASSERT_TRUE(PlacementPersistenceTestAccess::worker(runtime).submit({"test", "blocked"}, 1, [&] {
        started.set_value();
        wait.wait();
    }));
    started.get_future().wait();
    runtime.request_stop();
    std::optional<bool> completion;
    if (GetParam()) {
        EXPECT_TRUE(runtime.release_operation(ticket, [&](const auto &c) { completion = c.success; }));
    }
    mono += 5s - 1ns;
    runtime.pump();
    EXPECT_EQ(ticket->state(), GetParam() ? State::release_pending : State::reserved);
    ++mono;
    runtime.pump();
    EXPECT_EQ(ticket->state(), GetParam() ? State::release_pending : State::faulted);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(runtime), GetParam() ? 1024 : 0);
    EXPECT_FALSE(completion);
    released.set_value();
    auto timeout = std::chrono::steady_clock::now() + 3s;
    while ((!runtime.stopped() || (GetParam() && !completion)) &&
           std::chrono::steady_clock::now() < timeout) {
        runtime.pump();
        std::this_thread::yield();
    }
    ASSERT_TRUE(runtime.stopped());
    if (GetParam()) {
        EXPECT_EQ(completion, true);
        EXPECT_EQ(ticket->state(), State::released);
    }
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(runtime), 0u);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(runtime), 0);
}
INSTANTIATE_TEST_SUITE_P(Original, PermitGrace, testing::Bool());
TEST_F(GatherHandoff, RecoveryOfferCoalescesPendingRefresh) {
    ASSERT_TRUE(gather.request(request,peer,grant));gather.request_recovery_offers();gather.request_recovery_offers();
    auto p=offer();EXPECT_TRUE(gameshared::valid_gateway_control_packet(p,clock_ms.load()));EXPECT_EQ(p.permit_id,request.permit_id);
    EXPECT_EQ(p.lease_mode,"Active");EXPECT_EQ(proof_attempts.load(),1U);EXPECT_EQ(gather.active_count_for_tests(),1U);
    released();EXPECT_EQ(gather.active_count_for_tests(),0U);
}
TEST_F(GatherHandoff, RecoveryProofFailureRetriesAtExactBoundariesWithoutRegistrationReset){
    granted();proof_attempts=0;transient_failures=true;gather.request_recovery_offers();
    auto wait_refresh=[&](unsigned count) {
        auto end=std::chrono::steady_clock::now()+3s;
        do {runtime.pump();gather.drain_main_loop();if(proof_attempts.load()==count && !gather.pending_recovery_offer_count_for_tests())break;
            std::this_thread::yield();}while(std::chrono::steady_clock::now()<end);
        ASSERT_EQ(proof_attempts.load(),count);ASSERT_EQ(gather.pending_recovery_offer_count_for_tests(),0U);
        EXPECT_TRUE(runtime.current(tuple.placement_id));EXPECT_EQ(gather.active_count_for_tests(),1U);
    };
    wait_refresh(1);EXPECT_FALSE(gather.dequeue_outbound());
    unsigned expected=1;
    for(int delay:{100,200,400,800,1600,2000,2000}){
        clock_ms+=delay-1;gather.request_recovery_offers();runtime.pump();gather.drain_main_loop();
        EXPECT_EQ(proof_attempts.load(),expected);EXPECT_TRUE(runtime.current(tuple.placement_id));EXPECT_EQ(gather.active_count_for_tests(),1U);
        ++clock_ms;wait_refresh(++expected);
    }
    auto outbound=gather.dequeue_outbound();ASSERT_TRUE(outbound);ASSERT_TRUE(std::holds_alternative<G::Offer>(*outbound));
    EXPECT_EQ(std::get<G::Offer>(*outbound).permit_id,request.permit_id);
}
TEST_F(GatherHandoff, ExpiredOfferCannotClaimOrReleaseAndAFreshProofRecoversTheSamePermit){
    ASSERT_TRUE(gather.request(request,peer,grant));gather.request_recovery_offers();auto expired=offer();
    clock_ms+=120000;auto stale=claim(expired,4);EXPECT_FALSE(gather.claim_recovery(stale,peer));
    EXPECT_FALSE(gather.release_recovery(release,peer,receipt));EXPECT_EQ(gather.active_count_for_tests(),1U);
    auto renewed=offer();EXPECT_GT(renewed.lease_expires_unix_milliseconds,expired.lease_expires_unix_milliseconds);
    EXPECT_EQ(renewed.permit_id,expired.permit_id);ASSERT_TRUE(gather.claim_recovery(claim(renewed,4),peer));
    ASSERT_TRUE(gather.release_recovery(release,peer,receipt));EXPECT_EQ(take<G::Receipt>().permit_id,request.permit_id);
    EXPECT_EQ(gather.active_count_for_tests(),0U);
}
TEST_F(GatherHandoff, ClaimedProofExpiryKeepsSameConsumerUntilRelease){
    ASSERT_TRUE(gather.request(request,peer,grant));gather.request_recovery_offers();auto first=offer();
    auto original=claim(first,4);ASSERT_TRUE(gather.claim_recovery(original,peer));clock_ms=first.lease_expires_unix_milliseconds+1;
    EXPECT_FALSE(gather.release_recovery(release,peer,receipt));EXPECT_EQ(gather.active_count_for_tests(),1U);
    auto next=offer();ASSERT_GT(next.lease_expires_unix_milliseconds,first.lease_expires_unix_milliseconds);
    EXPECT_FALSE(gather.claim_recovery(original,peer));EXPECT_FALSE(gather.claim_recovery(claim(next,5),peer));
    auto renewed=claim(next,4);EXPECT_EQ(renewed.current_consumer_claim_id,original.current_consumer_claim_id);
    ASSERT_TRUE(gather.claim_recovery(renewed,peer));ASSERT_TRUE(gather.release_recovery(release,peer,receipt));
    EXPECT_EQ(take<G::Receipt>().permit_id,request.permit_id);EXPECT_EQ(gather.active_count_for_tests(),0U);
}
TEST_F(GatherHandoff, ExactRequestCoalescesAndReleaseReturnsCapacityOnlyAfterMainLoopCompletion) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    EXPECT_FALSE(grant);
    ASSERT_TRUE(gather.request(request, peer, grant));
    EXPECT_FALSE(grant);
    auto g = take<G::Grant>();
    EXPECT_TRUE(gameshared::valid_gateway_control_packet(g));
    ASSERT_TRUE(gather.request(request, peer, grant));
    ASSERT_TRUE(grant);
    EXPECT_EQ(g.permit_id, grant->permit_id);
    auto other = request;
    other.command_input_hash = std::string(64, 'B');
    EXPECT_FALSE(gather.request(other, peer, grant));
    EXPECT_FALSE(enemy());
    ASSERT_TRUE(gather.release(release, peer, receipt));
    EXPECT_FALSE(receipt);
    EXPECT_FALSE(enemy());
    take<G::Receipt>();
    ASSERT_TRUE(gather.release(release, peer, receipt));
    ASSERT_TRUE(receipt);
    EXPECT_TRUE(gameshared::valid_gateway_control_packet(*receipt));
    EXPECT_TRUE(enemy());
}
TEST_F(GatherHandoff, GrantAndReceiptWaitForEveryDurableLifecycleBoundary) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    EXPECT_FALSE(grant);
    EXPECT_EQ(checkpoint(), Phase::grant_intent);
    EXPECT_FALSE(gather.dequeue_outbound());
    runtime.pump();
    gather.drain_main_loop();
    EXPECT_EQ(checkpoint(), Phase::granted);
    EXPECT_FALSE(gather.dequeue_outbound());
    auto sent = take<G::Grant>();
    EXPECT_EQ(sent.permit_id, id);
    ASSERT_TRUE(gather.release(release, peer, receipt));
    EXPECT_FALSE(receipt);
    EXPECT_EQ(checkpoint(), Phase::release_intent);
    EXPECT_FALSE(gather.dequeue_outbound());
    runtime.pump();
    gather.drain_main_loop();
    EXPECT_EQ(checkpoint(), Phase::release_intent);
    EXPECT_FALSE(gather.dequeue_outbound());
    runtime.pump();
    gather.drain_main_loop();
    EXPECT_EQ(checkpoint(), Phase::released);
    EXPECT_FALSE(gather.dequeue_outbound());
    EXPECT_EQ(take<G::Receipt>().permit_id, id);
}
TEST_F(GatherHandoff, PeerLossAfterGrantIntentRetainsPermitAndPreventsGrantedOrGrant) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    ASSERT_EQ(checkpoint(), Phase::grant_intent);
    original_live = false;
    for (int i = 0; i < 10; ++i) {
        runtime.pump();
        gather.drain_main_loop();
    }
    EXPECT_EQ(checkpoint(), Phase::grant_intent);
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
    EXPECT_FALSE(gather.dequeue_outbound());
    EXPECT_FALSE(gather.request(request, peer, grant));
}
TEST_F(GatherHandoff, LeaseLossBeforeGrantedFlushRetainsPermitWithoutGrant) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    ASSERT_EQ(checkpoint(), Phase::grant_intent);
    lease_live = false;
    runtime.pump();
    gather.drain_main_loop();
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
    EXPECT_FALSE(runtime.current(tuple.placement_id));
    EXPECT_EQ(checkpoint(), Phase::grant_intent);
    EXPECT_FALSE(gather.dequeue_outbound());
    lease_live = true;
}
TEST_F(GatherHandoff, KnownDurableGrantIntentResumesOnlyForTheExactCurrentTransportOwner) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    ASSERT_EQ(checkpoint(), Phase::grant_intent);
    runtime.pump();
    original_live = false;
    gather.drain_main_loop();
    EXPECT_EQ(checkpoint(), Phase::grant_intent);
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
    EXPECT_FALSE(gather.dequeue_outbound());
    EXPECT_FALSE(gather.request(request, replacement, grant));
    ASSERT_TRUE(gather.request(request, replacement, true, grant));
    EXPECT_EQ(take<G::Grant>().permit_id, id);
    EXPECT_EQ(checkpoint(), Phase::granted);
}
TEST_F(GatherHandoff, KnownDurableReleaseIntentResumesOnlyForTheExactCurrentTransportOwner) {
    granted();
    ASSERT_TRUE(gather.release(release, peer, receipt));
    ASSERT_EQ(checkpoint(), Phase::release_intent);
    runtime.pump();
    original_live = false;
    gather.drain_main_loop();
    EXPECT_EQ(checkpoint(), Phase::release_intent);
    EXPECT_EQ(runtime.current(tuple.placement_id)->outstanding_data, 1U);
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
    EXPECT_FALSE(gather.release(release, replacement, receipt));
    ASSERT_TRUE(gather.release_from_current_transport_owner(release, replacement, receipt));
    EXPECT_EQ(take<G::Receipt>().permit_id, id);
    EXPECT_EQ(checkpoint(), Phase::released);
}
TEST_F(GatherHandoff, UnauthenticatedContextAndWrongFrozenTupleHaveNoCapacityEffect) {
    original_live = false;
    EXPECT_FALSE(gather.request(request, peer, grant));
    original_live = true;
    auto wrong = request;
    wrong.transfer_id = id;
    EXPECT_FALSE(gather.request(wrong, peer, grant));
    bool saved = false;
    ASSERT_TRUE(enemy([&](const auto &c) { saved = c.success; }));
    auto until = std::chrono::steady_clock::now() + 3s;
    while (!saved && std::chrono::steady_clock::now() < until) {
        runtime.pump();
        std::this_thread::yield();
    }
    EXPECT_TRUE(saved);
}
class GatherDuringDrain : public GatherHandoff, public testing::WithParamInterface<std::tuple<bool, bool>> {};
TEST_P(GatherDuringDrain, ExistingGrantReleasesAcrossCloseOrTransfer) {
    const auto [transfer, draining] = GetParam();
    granted();
    ordinary_drain(transfer, draining);
    released();
    const auto view = runtime.current(tuple.placement_id);
    ASSERT_TRUE(view && view->authority.current);
    const auto &r = *view->authority.current;
    EXPECT_EQ(r.permit_phase, Phase::released);
    EXPECT_EQ(r.phase, draining ? gameshared::ZoneLifecycleAuthorityPhase::draining
                                : gameshared::ZoneLifecycleAuthorityPhase::drain_intent);
    EXPECT_EQ(r.operation_intent, transfer ? gameshared::ZoneLifecycleOperationIntent::switch_
                                           : gameshared::ZoneLifecycleOperationIntent::close);
    EXPECT_FALSE(r.correlations.retirement_id.empty());
    EXPECT_EQ(r.correlations.has_transfer(), transfer);
}
INSTANTIATE_TEST_SUITE_P(Original, GatherDuringDrain, testing::Combine(testing::Bool(), testing::Bool()));
TEST_F(GatherHandoff, TwoPermitsRotateProofRefreshAfterTheFirstFailedRound) {
    auto first_request = request;
    auto first_release = release;
    tuple.session_id = "session-two";
    tuple.user_id = "bob";
    tuple.auth_session_id = "00000000-0000-4000-8000-000000000021";
    tuple.consumer_claim_id = "00000000-0000-4000-8000-000000000022";
    tuple.placement_id = "00000000-0000-4000-8000-000000000023";
    tuple.admission_attempt_id = "00000000-0000-4000-8000-000000000024";
    activate(tuple);
    request = message<G::Request>();
    release = message<G::Release>();
    request.permit_id = release.permit_id = "00000000-0000-4000-8000-000000000082";
    request.node_id = "node";
    request.transfer_generation = 1;
    rotate = true;
    ASSERT_TRUE(gather.request(first_request, peer, grant));
    ASSERT_TRUE(gather.request(request, peer, grant));
    gather.request_recovery_offers();
    auto wait_round = [&](unsigned count) {
        auto end = std::chrono::steady_clock::now() + 3s;
        do {
            runtime.pump();
            gather.drain_main_loop();
            if (proof_attempts.load() == count && !gather.pending_recovery_offer_count_for_tests())
                return true;
            std::this_thread::yield();
        } while (std::chrono::steady_clock::now() < end);
        return false;
    };
    ASSERT_TRUE(wait_round(2));
    clock_ms += 100;
    ASSERT_TRUE(wait_round(4));
    {
        std::lock_guard lock(attempts_lock);
        ASSERT_EQ(attempted.size(), 4U);
        EXPECT_NE(attempted[0], attempted[1]);
        EXPECT_EQ(attempted[0], attempted[2]);
        EXPECT_EQ(attempted[1], attempted[3]);
    }
    std::set<std::string> offered;
    for (auto n = gather.pending_outbound_count_for_drain(); n != 0; --n) {
        auto p = gather.dequeue_outbound();
        if (p && std::holds_alternative<G::Offer>(*p))
            offered.insert(std::get<G::Offer>(*p).permit_id);
    }
    ASSERT_EQ(offered, (std::set<std::string>{request.permit_id, first_request.permit_id}));
    EXPECT_EQ(gather.active_count_for_tests(), 2U);
    ASSERT_TRUE(gather.release(first_release, peer, receipt));
    ASSERT_TRUE(gather.release(release, peer, receipt));
    offered = {take<G::Receipt>().permit_id, take<G::Receipt>().permit_id};
    EXPECT_EQ(offered, (std::set<std::string>{request.permit_id, first_request.permit_id}));
    EXPECT_EQ(gather.active_count_for_tests(), 0U);
}
class GatherGrantDuringDrain : public GatherHandoff, public testing::WithParamInterface<bool> {};
TEST_P(GatherGrantDuringDrain, RetainedGrantCanRecoverAndReleaseDuringDraining) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    publish(Phase::granted);
    ordinary_drain(GetParam(), true);
    std::function<void(bool)> accepted;
    auto grant_packet = gather.dequeue_outbound(accepted);
    ASSERT_TRUE(grant_packet && std::holds_alternative<G::Grant>(*grant_packet));
    accepted(false);
    original_live = false;
    gather.request_recovery_offers();
    auto next = offer();
    ASSERT_TRUE(gather.claim_recovery(claim(next, 4), replacement, receipt));
    ASSERT_TRUE(gather.release_recovery(release, replacement, receipt));
    ASSERT_EQ(take<G::Receipt>().permit_id, request.permit_id);
    EXPECT_EQ(checkpoint(), Phase::released);
}
INSTANTIATE_TEST_SUITE_P(Original, GatherGrantDuringDrain, testing::Bool());
TEST_F(GatherHandoff, PeerLossAfterPhysicalReleaseResumesWithoutReleasingCapacityTwice) {
    granted();
    ASSERT_TRUE(gather.release(release, peer, receipt));
    ASSERT_EQ(checkpoint(), Phase::release_intent);
    runtime.pump();
    gather.drain_main_loop();
    ASSERT_EQ(checkpoint(), Phase::release_intent);
    original_live = false;
    runtime.pump();
    EXPECT_EQ(runtime.current(tuple.placement_id)->outstanding_data, 0U);
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
    EXPECT_FALSE(gather.dequeue_outbound());
    ASSERT_TRUE(gather.release_from_current_transport_owner(release, replacement, receipt));
    EXPECT_EQ(take<G::Receipt>().permit_id, request.permit_id);
    EXPECT_EQ(checkpoint(), Phase::released);
}
TEST_F(GatherHandoff, InvalidatedWorkerSlotFencesThePlacementAndReturnsTicketCharges) {
    granted();
    PlacementPersistenceTestAccess::invalidate_permit(runtime, gather, tuple.placement_id);
    ASSERT_TRUE(gather.release(release, peer, receipt));
    const auto end = std::chrono::steady_clock::now() + 3s;
    while (runtime.count() != 0 && std::chrono::steady_clock::now() < end) {
        runtime.pump();
        gather.drain_main_loop();
        std::this_thread::yield();
    }
    ASSERT_EQ(runtime.count(), 0U);
    ASSERT_EQ(gather.active_count_for_tests(), 1U);
    ASSERT_FALSE(gather.dequeue_outbound());
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_jobs(runtime), 0U);
    EXPECT_EQ(PlacementPersistenceTestAccess::charged_bytes(runtime), 0);
}
class GatherPersistenceFault : public GatherHandoff, public testing::WithParamInterface<bool> {};
TEST_P(GatherPersistenceFault, UncertainWriteRetainsCapacityAndSuppressesGrantAndReceipt) {
    const bool releasing = GetParam();
    if (releasing)
        granted();
    fail_sidecar = true;
    if (releasing)
        ASSERT_TRUE(gather.release(release, peer, receipt));
    else
        ASSERT_TRUE(gather.request(request, peer, grant));
    const auto deadline = std::chrono::steady_clock::now() + 3s;
    while (runtime.count() != 0 && std::chrono::steady_clock::now() < deadline) {
        runtime.pump();
        gather.drain_main_loop();
        std::this_thread::yield();
    }
    runtime.pump();
    gather.drain_main_loop();
    ASSERT_FALSE(fail_sidecar.load());
    ASSERT_FALSE(runtime.current(tuple.placement_id));
    ASSERT_EQ(gather.active_count_for_tests(), 1U);
    ASSERT_FALSE(gather.dequeue_outbound());
    ASSERT_FALSE(gather.request(request, peer, grant));
    if (releasing) {
        const auto old = release;
        replace_request();
        ASSERT_FALSE(gather.request(request, peer, grant));
        ASSERT_FALSE(gather.release_from_current_transport_owner(old, replacement, receipt));
    }
}
INSTANTIATE_TEST_SUITE_P(Original, GatherPersistenceFault, testing::Bool());
TEST_F(GatherHandoff, FailedReplacementRetainsExactReleasedTombstoneUntilCapacityReturns) {
    granted();
    released();
    const auto old = release;
    std::optional<PlacementCompletion> completed;
    ASSERT_TRUE(enemy([&](auto &c) { completed = c; }));
    const auto deadline = std::chrono::steady_clock::now() + 3s;
    while (!completed && std::chrono::steady_clock::now() < deadline) {
        runtime.pump();
        std::this_thread::yield();
    }
    ASSERT_TRUE(completed && completed->event);
    replace_request();
    ASSERT_FALSE(gather.request(request, peer, grant));
    ASSERT_TRUE(gather.release(old, peer, receipt));
    ASSERT_TRUE(receipt);
    auto ack = TerminalAck::validated(*completed->event, true, "Ok", completed->event->event_id);
    completed.reset();
    ASSERT_TRUE(runtime.post(
        tuple.placement_id, [ack](auto &s) { s.journal->acknowledge(ack); },
        [&](const auto &c) { completed = c; }));
    while (!completed && std::chrono::steady_clock::now() < deadline) {
        runtime.pump();
        std::this_thread::yield();
    }
    ASSERT_TRUE(completed && completed->success);
    granted();
    ASSERT_FALSE(gather.release(old, peer, receipt));
    released();
}
class GatherRecoveryRelease : public GatherHandoff, public testing::WithParamInterface<bool> {};
TEST_P(GatherRecoveryRelease, FreshProofCanResumeOnlyTheFrozenConsumerAfterPeerLoss) {
    granted();
    bool connected = true;
    auto transient = std::make_shared<TrustedOutboxConnection>([&](auto) { return connected; });
    gather.request_recovery_offers();
    auto first = offer();
    auto frozen = claim(first, 4);
    ASSERT_TRUE(gather.claim_recovery(frozen, transient, receipt));
    ASSERT_TRUE(gather.release_recovery(release, transient, receipt));
    ASSERT_EQ(checkpoint(), Phase::release_intent);
    runtime.pump();
    connected = false;
    gather.drain_main_loop();
    ASSERT_TRUE(gather.unbind_recovery_claim(frozen));
    ASSERT_EQ(gather.active_count_for_tests(), 1U);
    clock_ms = first.lease_expires_unix_milliseconds + 1;
    if (!GetParam())
        gather.request_recovery_offers();
    auto refreshed = offer();
    ASSERT_GT(refreshed.lease_expires_unix_milliseconds, first.lease_expires_unix_milliseconds);
    ASSERT_FALSE(gather.claim_recovery(claim(refreshed, 5), replacement, receipt));
    ASSERT_TRUE(gather.claim_recovery(claim(refreshed, 4), replacement, receipt));
    ASSERT_EQ(take<G::Receipt>().permit_id, request.permit_id);
    ASSERT_EQ(checkpoint(), Phase::released);
    ASSERT_EQ(gather.active_count_for_tests(), 0U);
}
INSTANTIATE_TEST_SUITE_P(Original, GatherRecoveryRelease, testing::Bool());
TEST_F(GatherHandoff, UnknownReleaseTupleKeepsActivePermitWithoutReceiptUntilExactRelease) {
    granted();
    auto other = release;
    other.command_input_hash.assign(64, 'B');
    EXPECT_FALSE(gather.release(other, peer, receipt));
    EXPECT_FALSE(gather.dequeue_outbound());
    released();
}
TEST_F(GatherHandoff, WorkerStopAfterAcceptedGrantIntentDoesNotInventGrantOrReleaseCapacity) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    auto &worker = PlacementPersistenceTestAccess::worker(runtime);
    worker.request_stop();
    const auto deadline = std::chrono::steady_clock::now() + 3s;
    while (!worker.stopped() && std::chrono::steady_clock::now() < deadline)
        std::this_thread::yield();
    ASSERT_TRUE(worker.stopped());
    runtime.pump();
    gather.drain_main_loop();
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
    EXPECT_FALSE(gather.dequeue_outbound());
    EXPECT_FALSE(gather.release(release, peer, receipt));
}
TEST_F(GatherHandoff, TombstoneIsBoundedByPlacementAndReplacedOnlyAfterSuccessfulGrant) {
    granted();
    released();
    auto old = release;
    replace_request();
    granted();
    EXPECT_FALSE(gather.release(old, peer, receipt));
    released();
    ASSERT_TRUE(gather.release(release, peer, receipt));
    ASSERT_TRUE(receipt);
    EXPECT_EQ(receipt->permit_id, release.permit_id);
}
TEST_F(GatherHandoff, InvalidAndWrongLifecycleRequestsHaveNoGrantAndTombstoneRequiresNewerSequence) {
    auto bad = request;
    bad.command_input_hash.assign(64, 'a');
    EXPECT_FALSE(gather.request(bad, peer, grant));
    bad = request;
    ++bad.consumer_epoch;
    EXPECT_FALSE(gather.request(bad, peer, grant));
    granted();
    released();
    EXPECT_FALSE(gather.request(request, peer, grant));
    replace_request();
    ASSERT_TRUE(gather.request(request,peer,grant));EXPECT_FALSE(grant);EXPECT_EQ(take<G::Grant>().sequence,request.sequence);released();
}
TEST_F(GatherHandoff, RecoveryClaimFencesNormalControlAndExactRebindKeepsOnePermitUntilStableReceipt) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    ASSERT_NO_FATAL_FAILURE(publish(Phase::granted));
    std::function<void(bool)> done;
    auto first = gather.dequeue_outbound(done);
    ASSERT_TRUE(first && done);
    ASSERT_TRUE(std::holds_alternative<G::Grant>(*first));
    done(true);
    gather.request_recovery_offers();
    auto proof = offer();
    auto original = claim(proof, 4), wrong = original;
    wrong.command_input_hash = std::string(64, 'B');
    EXPECT_FALSE(gather.claim_recovery(wrong, peer));
    ASSERT_TRUE(gather.claim_recovery(original, peer));
    EXPECT_FALSE(gather.current_outbound_control(*first, peer));
    EXPECT_TRUE(gather.obsolete_outbound_control(*first));
    EXPECT_FALSE(gather.claim_recovery(claim(proof, 5), peer));
    EXPECT_FALSE(gather.request(request, peer, grant));
    EXPECT_FALSE(gather.release(release, peer, receipt));
    EXPECT_FALSE(gather.unbind_recovery_claim(claim(proof, 5)));
    ASSERT_TRUE(gather.unbind_recovery_claim(original));
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
    EXPECT_FALSE(gather.request(request, peer, grant));
    EXPECT_FALSE(gather.release(release, peer, receipt));
    EXPECT_FALSE(gather.current_outbound_control(*first, peer));
    EXPECT_FALSE(gather.dequeue_outbound(done));
    auto successor = claim(offer(), 5);
    ASSERT_TRUE(gather.claim_recovery(successor, peer));
    EXPECT_TRUE(gather.claim_recovery(successor, peer));
    ASSERT_TRUE(gather.release_recovery(release, peer, receipt));
    EXPECT_FALSE(receipt);
    ASSERT_NO_FATAL_FAILURE(publish(Phase::released));
    auto emitted = gather.dequeue_outbound();
    ASSERT_TRUE(emitted && std::holds_alternative<G::Receipt>(*emitted));
    EXPECT_EQ(gather.active_count_for_tests(), 0U);
    ASSERT_TRUE(gather.release_recovery(release, peer, receipt));
    ASSERT_TRUE(receipt);
    const auto &sent = std::get<G::Receipt>(*emitted);
    EXPECT_EQ(receipt->permit_id, sent.permit_id);
    wrong = successor;
    wrong.current_consumer_claim_id = id;
    EXPECT_FALSE(gather.claim_recovery(wrong, peer, receipt));
    ASSERT_TRUE(gather.claim_recovery(successor, peer, receipt));
    ASSERT_TRUE(receipt);
    EXPECT_EQ(receipt->permit_id, sent.permit_id);
    EXPECT_EQ(receipt->command_input_hash, sent.command_input_hash);
    EXPECT_FALSE(gather.release(release, peer, receipt));
    EXPECT_FALSE(gather.unbind_recovery_claim(successor));
}
TEST_F(GatherHandoff, DuplicateGrantRequiresCurrentDurableAuthorityAndExactRebindCannotDisplaceLivePeer) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    ASSERT_NO_FATAL_FAILURE(publish(Phase::granted));
    std::function<void(bool)> done;
    auto first = gather.dequeue_outbound(done);
    ASSERT_TRUE(first && done);
    ASSERT_TRUE(std::holds_alternative<G::Grant>(*first));
    done(false);
    EXPECT_FALSE(gather.request(request, replacement, grant));
    lease_live = false;
    EXPECT_FALSE(gather.request(request, peer, grant));
    EXPECT_FALSE(gather.current_outbound_control(*first, peer));
    EXPECT_FALSE(gather.dequeue_outbound(done));
    original_live = false;
    lease_live = true;
    auto second = gather.dequeue_outbound(done);
    ASSERT_TRUE(second && done);
    ASSERT_TRUE(gather.current_outbound_control(*second, replacement, true));
    done(true);
    ASSERT_TRUE(gather.request(request, replacement, grant));
    ASSERT_TRUE(grant);
    EXPECT_EQ(grant->permit_id, request.permit_id);
    EXPECT_TRUE(gather.current_outbound_control(*grant, replacement, true));
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
}
TEST_F(GatherHandoff, OutboundHandoffBackpressureRetainsGrantAndReleasedReceiptCharge) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    ASSERT_NO_FATAL_FAILURE(publish(Phase::granted));
    std::function<void(bool)> done;
    auto first = gather.dequeue_outbound(done);
    ASSERT_TRUE(first && done);
    ASSERT_TRUE(std::holds_alternative<G::Grant>(*first));
    EXPECT_TRUE(gather.current_outbound_control(*first, peer));
    lease_live = false;
    done(true);
    done(true);
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
    EXPECT_FALSE(gather.dequeue_outbound(done));
    lease_live = true;
    auto retry = gather.dequeue_outbound(done);
    ASSERT_TRUE(retry && done);
    EXPECT_EQ(std::get<G::Grant>(*retry).permit_id, request.permit_id);
    done(true);
    ASSERT_TRUE(gather.release(release, peer, receipt));
    ASSERT_NO_FATAL_FAILURE(publish(Phase::released));
    auto last = gather.dequeue_outbound(done);
    ASSERT_TRUE(last && done);
    ASSERT_TRUE(std::holds_alternative<G::Receipt>(*last));
    EXPECT_TRUE(gather.current_outbound_control(*last, peer));
    lease_live = false;
    done(true);
    done(true);
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
    ASSERT_TRUE(gather.release(release, peer, receipt));
    EXPECT_FALSE(receipt);
    EXPECT_FALSE(gather.dequeue_outbound(done));
    lease_live = true;
    auto final = gather.dequeue_outbound(done);
    ASSERT_TRUE(final && done);
    EXPECT_EQ(std::get<G::Receipt>(*final).permit_id, request.permit_id);
    done(true);
    EXPECT_EQ(gather.active_count_for_tests(), 0U);
    ASSERT_TRUE(gather.release(release, peer, receipt));
    EXPECT_TRUE(receipt);
}
TEST_F(GatherHandoff, ReleasedReceiptHandoffRebindsOnlyAfterTheOldAuthenticatedPeerIsGone) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    ASSERT_NO_FATAL_FAILURE(publish(Phase::granted));
    auto granted = gather.dequeue_outbound();
    ASSERT_TRUE(granted && std::holds_alternative<G::Grant>(*granted));
    ASSERT_TRUE(gather.release(release, peer, receipt));
    ASSERT_NO_FATAL_FAILURE(publish(Phase::released));
    std::function<void(bool)> first_done;
    auto first = gather.dequeue_outbound(first_done);
    ASSERT_TRUE(first && first_done);
    ASSERT_TRUE(std::holds_alternative<G::Receipt>(*first));
    EXPECT_FALSE(gather.current_outbound_control(*first, replacement));
    first_done(false);
    original_live = false;
    std::function<void(bool)> next_done;
    auto next = gather.dequeue_outbound(next_done);
    ASSERT_TRUE(next && next_done);
    EXPECT_EQ(std::get<G::Receipt>(*next).permit_id, request.permit_id);
    ASSERT_TRUE(gather.current_outbound_control(*next, replacement, true));
    next_done(true);
    next_done(true);
    first_done(true);
    EXPECT_EQ(gather.active_count_for_tests(), 0U);
    ASSERT_TRUE(gather.release(release, replacement, receipt));
    ASSERT_TRUE(receipt);
    EXPECT_EQ(receipt->permit_id, request.permit_id);
}
TEST_F(GatherHandoff, PeerLossAtDurableGrantedCompletionRecoversThroughAFreshSuccessorClaim) {
    ASSERT_TRUE(gather.request(request, peer, grant));
    ASSERT_EQ(checkpoint(), Phase::grant_intent);
    runtime.pump();
    gather.drain_main_loop();
    ASSERT_EQ(checkpoint(), Phase::granted);
    original_live = false;
    runtime.pump();
    EXPECT_EQ(gather.active_count_for_tests(), 1U);
    EXPECT_FALSE(gather.dequeue_outbound());
    gather.request_recovery_offers();
    ASSERT_TRUE(gather.claim_recovery(claim(offer(), 5), replacement));
    EXPECT_FALSE(gather.request(request, peer, grant));
    EXPECT_FALSE(gather.release(release, peer, receipt));
    ASSERT_TRUE(gather.release_recovery(release, replacement, receipt));
    ASSERT_NO_FATAL_FAILURE(publish(Phase::released));
    auto final = gather.dequeue_outbound();
    ASSERT_TRUE(final && std::holds_alternative<G::Receipt>(*final));
    EXPECT_EQ(checkpoint(), Phase::released);
}
} // namespace
} // namespace seamless::zone
