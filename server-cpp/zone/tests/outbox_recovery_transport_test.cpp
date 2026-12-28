#include "test_peer.hpp"
#include "outbox_persistence_test_access.hpp"
#include <future>
#include <fstream>
#include <seamless/common/crypto.hpp>
#include <gtest/gtest.h>
#include <seamless/gameshared/lifecycle_recovery.hpp>
#include <seamless/netpacket/packet_processor.hpp>
#include <seamless/zone/outbox_recovery_transport.hpp>
using seamless::test_support::test_peer;
namespace seamless::zone {
namespace {
using namespace std::chrono_literals;
using namespace gameshared;
class ColdRecovery : public testing::Test {
  protected:
    std::filesystem::path root;
    const JournalLimits limits{2, 32768, 100, 65536};
    PlacementTuple original{2,
                            "session",
                            "user",
                            "01234567-89ab-4cde-8123-0123456789ab",
                            3,
                            4,
                            "01234567-89ab-4cde-8123-0123456789ab",
                            "gateway",
                            5,
                            "01234567-89ab-4cde-8123-0123456789ab",
                            "11111111111141118111111111111111",
                            "trial",
                            1,
                            "01234567-89ab-4cde-8123-0123456789ab",
                            "Initial",
                            ""};
    std::chrono::system_clock::time_point now{100s};
    std::atomic<std::int64_t> expiry{200000};
    std::atomic<int> acquired{};
    JournalAuthority lease(OutboxIdentity id, LeaseMode mode) {
        return {[] { return true; },
                {},
                mode,
                [] { return true; },
                [=, this](auto) {
                    return LeaseProof{id,
                                      mode,
                                      "11111111111141118111111111111111",
                                      "22222222222242228222222222222222",
                                      mode == LeaseMode::active ? 7 : 8,
                                      expiry.load()};
                }};
    }
    void SetUp() override {
        char path[] = "/tmp/zone-cold-XXXXXX";
        ASSERT_TRUE(mkdtemp(path));
        root = std::filesystem::path(path) / "storage";
        std::filesystem::create_directory(root);
    }
    void TearDown() override { if (!root.empty()) std::filesystem::remove_all(root.parent_path()); }
    template <class F> bool wait(F test) {
        auto end = std::chrono::steady_clock::now() + 4s;
        do {
            if (test())
                return true;
            std::this_thread::yield();
        } while (std::chrono::steady_clock::now() < end);
        return false;
    }
    auto owner_reply(const auto &refreshed) {
        progress_wire::ZoneLifecycleRecoveryOwnerBindingReply2Packet reply{};
        reply.protocol_version = refreshed.protocol_version;
        reply.bootstrap_attempt_id = refreshed.bootstrap_attempt_id;
        reply.proof_revision = refreshed.proof_revision;
        reply.original_authority_key = refreshed.original_authority_key;
        reply.original_authority_sha256 = refreshed.original_authority_sha256;
        reply.zone_id = refreshed.zone_id;
        reply.zone_name = refreshed.zone_name;
        reply.zone_generation = refreshed.zone_generation;
        reply.recovery_lease_holder_id = refreshed.recovery_lease_holder_id;
        reply.recovery_lease_request_id = refreshed.recovery_lease_request_id;
        reply.recovery_lease_zone_id = refreshed.recovery_lease_zone_id;
        reply.recovery_lease_runtime_generation = refreshed.recovery_lease_runtime_generation;
        reply.recovery_lease_user_id = refreshed.recovery_lease_user_id;
        reply.recovery_lease_session_epoch = refreshed.recovery_lease_session_epoch;
        reply.recovery_lease_placement_id = refreshed.recovery_lease_placement_id;
        reply.recovery_lease_mode = refreshed.recovery_lease_mode;
        reply.recovery_lease_fencing_token = refreshed.recovery_lease_fencing_token;
        reply.recovery_lease_expires_unix_milliseconds = refreshed.recovery_lease_expires_unix_milliseconds;
        reply.current_authority_generation = refreshed.current_authority_generation;
        reply.current_authority_sha256 = refreshed.current_authority_sha256;
        reply.has_previous_authority = refreshed.has_previous_authority;
        reply.previous_authority_generation = refreshed.previous_authority_generation;
        reply.previous_authority_sha256 = refreshed.previous_authority_sha256;
        reply.outbox_zone_id = refreshed.outbox_zone_id;
        reply.outbox_runtime_generation = refreshed.outbox_runtime_generation;
        reply.outbox_user_id = refreshed.outbox_user_id;
        reply.outbox_session_epoch = refreshed.outbox_session_epoch;
        reply.outbox_placement_id = refreshed.outbox_placement_id;
        reply.outbox_seal_state = refreshed.outbox_seal_state;
        reply.outbox_last_issued_sequence = refreshed.outbox_last_issued_sequence;
        reply.outbox_last_acknowledged_sequence = refreshed.outbox_last_acknowledged_sequence;
        reply.outbox_final_sequence = refreshed.outbox_final_sequence;
        reply.request_sha256 = *lifecycle_recovery_request_digest(refreshed, 14369);
        reply.binding_kind = 1;
        reply.owner_binding_revision = 1;
        reply.gateway_instance_id = "gateway";
        reply.routing_owner_fencing_token = 7;
        reply.zone_registration_reference = original.placement_id;
        reply.zone_connection_attempt = 1;
        reply.gateway_host_generation = 1;
        return reply;
    }
    auto preclaim_reply(const progress_wire::ZoneLifecycleRecoveryOffer2Packet &refreshed) {
        auto rebind = owner_reply(refreshed);
        rebind.recovery_id = refreshed.recovery_id;
        rebind.binding_kind = static_cast<int>(LifecycleRecoveryOwnerBindingKind::pre_claim_rebind);
        rebind.owner_binding_revision = refreshed.owner_binding_revision + 1;
        rebind.gateway_instance_id = "replacement";
        rebind.routing_owner_fencing_token = refreshed.routing_owner_fencing_token + 1;
        rebind.has_current_ordinary_consumer = true;
        rebind.current_consumer_session_epoch = original.session_epoch;
        rebind.current_consumer_auth_session_id = original.auth_session_id;
        rebind.current_consumer_epoch = original.consumer_epoch;
        rebind.current_consumer_claim_id = original.consumer_claim_id;
        rebind.current_consumer_gateway_instance_id = original.gateway_instance_id;
        rebind.current_consumer_routing_owner_fencing_token = original.routing_owner_fencing_token;
        return rebind;
    }
    template <class C> C claim_ack(const auto &offer) {
        C claim{};
        claim.protocol_version = 2;
        claim.bootstrap_attempt_id = offer.bootstrap_attempt_id;
        claim.proof_revision = offer.proof_revision;
        claim.request_owner_binding_revision = offer.owner_binding_revision;
        claim.request_sha256 = *lifecycle_recovery_request_digest(offer, 14369);
        claim.claim_user_id = original.user_id;
        claim.claim_recovery_id = offer.recovery_id;
        claim.claim_original_authority_key = offer.original_authority_key;
        claim.claim_original_authority_sha256 = offer.original_authority_sha256;
        claim.claim_gateway_instance_id = offer.gateway_instance_id;
        claim.claim_routing_owner_fencing_token = offer.routing_owner_fencing_token;
        claim.claim_recovery_epoch = 1;
        claim.claim_version = 1;
        claim.claim_sidecar_generation = offer.current_authority_generation;
        claim.claim_sidecar_sha256 = offer.current_authority_sha256;
        auto record =
            ZoneLifecycleAuthorityCodec::decode(common::base64_decode(offer.current_authority_base64).value())
                .value();
        claim.claim_main_phase = lifecycle_wire_name(record.phase);
        claim.claim_correlation_id = lifecycle_correlation_id(record);
        claim.claim_permit_phase = lifecycle_wire_name(record.permit_phase);
        claim.claim_recovery_role = "Main";
        claim.claim_operation_intent = lifecycle_wire_name(record.operation_intent);
        claim.claim_recovery_action = lifecycle_wire_name(record.recovery_action);
        claim.claim_authority = std::string(43, 'A');
        claim.recovery_lease_holder_id = offer.recovery_lease_holder_id;
        claim.recovery_lease_request_id = offer.recovery_lease_request_id;
        claim.recovery_lease_zone_id = offer.recovery_lease_zone_id;
        claim.recovery_lease_runtime_generation = offer.recovery_lease_runtime_generation;
        claim.recovery_lease_user_id = offer.recovery_lease_user_id;
        claim.recovery_lease_session_epoch = offer.recovery_lease_session_epoch;
        claim.recovery_lease_placement_id = offer.recovery_lease_placement_id;
        claim.recovery_lease_mode = offer.recovery_lease_mode;
        claim.recovery_lease_fencing_token = offer.recovery_lease_fencing_token;
        claim.recovery_lease_expires_unix_milliseconds = offer.recovery_lease_expires_unix_milliseconds;
        claim.current_authority_generation = offer.current_authority_generation;
        claim.current_authority_sha256 = offer.current_authority_sha256;
        claim.gateway_instance_id = offer.gateway_instance_id;
        claim.routing_owner_fencing_token = offer.routing_owner_fencing_token;
        claim.zone_registration_reference = offer.zone_registration_reference;
        claim.zone_connection_attempt = offer.zone_connection_attempt;
        claim.gateway_host_generation = offer.gateway_host_generation;
        claim.owner_binding_revision = offer.owner_binding_revision;
        return claim;
    }
    template <class C> C echo(const auto &p) {
        C result{};
        result.protocol_version = p.protocol_version;
        result.bootstrap_attempt_id = p.bootstrap_attempt_id;
        result.proof_revision = p.proof_revision;
        result.request_owner_binding_revision = p.request_owner_binding_revision;
        result.recovery_lease_holder_id = p.recovery_lease_holder_id;
        result.recovery_lease_request_id = p.recovery_lease_request_id;
        result.recovery_lease_zone_id = p.recovery_lease_zone_id;
        result.recovery_lease_runtime_generation = p.recovery_lease_runtime_generation;
        result.recovery_lease_user_id = p.recovery_lease_user_id;
        result.recovery_lease_session_epoch = p.recovery_lease_session_epoch;
        result.recovery_lease_placement_id = p.recovery_lease_placement_id;
        result.recovery_lease_mode = p.recovery_lease_mode;
        result.recovery_lease_fencing_token = p.recovery_lease_fencing_token;
        result.recovery_lease_expires_unix_milliseconds = p.recovery_lease_expires_unix_milliseconds;
        result.current_authority_generation = p.current_authority_generation;
        result.current_authority_sha256 = p.current_authority_sha256;
        result.gateway_instance_id = p.gateway_instance_id;
        result.routing_owner_fencing_token = p.routing_owner_fencing_token;
        result.zone_registration_reference = p.zone_registration_reference;
        result.zone_connection_attempt = p.zone_connection_attempt;
        result.gateway_host_generation = p.gateway_host_generation;
        result.owner_binding_revision = p.owner_binding_revision;
        result.request_sha256 = p.request_sha256;
        result.claim_user_id = p.claim_user_id;
        result.claim_recovery_id = p.claim_recovery_id;
        result.claim_original_authority_key = p.claim_original_authority_key;
        result.claim_original_authority_sha256 = p.claim_original_authority_sha256;
        result.claim_gateway_instance_id = p.claim_gateway_instance_id;
        result.claim_routing_owner_fencing_token = p.claim_routing_owner_fencing_token;
        result.claim_recovery_epoch = p.claim_recovery_epoch;
        result.claim_version = p.claim_version;
        result.claim_sidecar_generation = p.claim_sidecar_generation;
        result.claim_sidecar_sha256 = p.claim_sidecar_sha256;
        result.claim_main_phase = p.claim_main_phase;
        result.claim_correlation_id = p.claim_correlation_id;
        result.claim_permit_phase = p.claim_permit_phase;
        result.claim_recovery_role = p.claim_recovery_role;
        result.claim_operation_intent = p.claim_operation_intent;
        result.claim_recovery_action = p.claim_recovery_action;
        result.claim_authority = p.claim_authority;
        return result;
    }
    void seed(bool with_pending = false, bool with_permit = false, bool drain_intent = false,
              bool active_only = false) {
        PlacementOutboxRuntime runtime(root, limits, 2, 8,
                                       [&](auto id) { return lease(id, LeaseMode::active); });
        ZoneLifecycleAuthorityRecord r{};
        r.generation = 1;
        r.original_c2 = original;
        r.role = ZoneLifecycleAuthorityRole::main;
        r.phase = ZoneLifecycleAuthorityPhase::ready_authorized;
        r.permit_phase = ZoneLifecyclePermitPhase::none;
        r.operation_intent = ZoneLifecycleOperationIntent::none;
        r.recovery_action = ZoneLifecycleRecoveryAction::none;
        r.outbox.seal_state = ZoneLifecycleOutboxSealState::never_opened;
        std::optional<bool> created;
        ASSERT_TRUE(runtime.open(r, [&](const auto &v) { created = v.success; }));
        ASSERT_TRUE(wait([&] {
            runtime.pump();
            return created.has_value();
        }));
        ASSERT_TRUE(*created);
        if (with_pending || with_permit || drain_intent || active_only) {
            std::optional<bool> seeded;
            ASSERT_TRUE(runtime.post(
                original.placement_id,
                [&](auto &s) {
                    auto record = *s.sidecar->checkpoint().current;
                    for (auto phase :
                         {ZoneLifecycleAuthorityPhase::commit_intent, ZoneLifecycleAuthorityPhase::active}) {
                        ++record.generation;
                        record.phase = phase;
                        record.outbox = s.journal->lifecycle_snapshot();
                        s.sidecar->persist(encode_authority(record, s.identity));
                    }
                    if (with_permit) {
                        ++record.generation;
                        record.permit_phase = ZoneLifecyclePermitPhase::grant_intent;
                        record.latest_permit = ZoneLifecycleGatherPermit{original, original.placement_id, 3, 5,
                                                                        "Gather", std::string(64, 'A'), 64};
                        s.sidecar->persist(encode_authority(record, s.identity));
                    }
                    if (with_pending) {
                        ZoneProgressEvent event{ZoneProgressEventKind::zone_visited,
                                                original.placement_id,
                                                original.user_id,
                                                original.session_epoch,
                                                original.placement_id,
                                                1,
                                                original.zone_id,
                                                original.placement_id,
                                                {}};
                        if (drain_intent) {
                            event.kind = ZoneProgressEventKind::enemy_killed;
                            event.transfer_id.clear();
                            event.enemy_id = "cold-enemy";
                        }
                        s.journal->enqueue(encode_zone_progress_event(event).value(), 100);
                    }
                    if (drain_intent) {
                        ++record.generation;
                        record.phase = ZoneLifecycleAuthorityPhase::drain_intent;
                        record.operation_intent = ZoneLifecycleOperationIntent::close;
                        record.correlations.retirement_id = original.placement_id;
                        record.outbox = s.journal->lifecycle_snapshot();
                        s.sidecar->persist(encode_authority(record, s.identity));
                    }
                },
                [&](const auto &c) { seeded = c.success; }));
            ASSERT_TRUE(wait([&] {
                runtime.pump();
                return seeded.has_value();
            }));
            ASSERT_TRUE(*seeded);
        }
    }
    void replay_to_completion(bool drain_intent, bool with_pending);
    void resume_confirmed(const std::filesystem::path &storage, int final_sequence) {
        using namespace progress_wire;
        PlacementOutboxRuntime runtime(storage, limits, 2, 8, [](auto) -> JournalAuthority {
            throw std::logic_error("unexpected active acquire");
        });
        PlacementRecoveryTransportCoordinator recovery(
            runtime, {storage, 2, 58260}, [&](auto id){ return lease(id, LeaseMode::recovery); },
            [&]{ return now; });
        recovery.bind(test_peer(2));
        recovery.update_registration(original.zone_id, original.zone_name, 2);
        decltype(recovery.dequeue_outbound()) packet;
        auto take = [&] {
            runtime.pump();
            recovery.drain_main_loop();
            packet = recovery.dequeue_outbound();
            return bool(packet);
        };
        ASSERT_TRUE(wait(take));
        auto hello = std::get<ZoneLifecycleRecoveryBootstrapHello2Packet>(packet->second);
        ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(2), owner_reply(hello)),
                  RecoveryIngress::accepted);
        ASSERT_TRUE(wait(take));
        auto offer = std::get<ZoneLifecycleRecoveryOffer2Packet>(packet->second);
        ASSERT_EQ(offer.current_authority_generation, hello.current_authority_generation);
        ASSERT_EQ(offer.current_authority_sha256, hello.current_authority_sha256);
        ASSERT_EQ(offer.outbox_final_sequence, final_sequence);
        auto completed = owner_reply(offer);
        completed.recovery_id = offer.recovery_id;
        completed.binding_kind = static_cast<int>(LifecycleRecoveryOwnerBindingKind::recovery_completed);
        completed.owner_binding_revision = 2;
        auto wrong = completed;
        wrong.recovery_id = original.placement_id;
        ASSERT_NE(wrong.recovery_id, completed.recovery_id);
        EXPECT_EQ(recovery.on_owner_binding_reply(test_peer(2), wrong), RecoveryIngress::invalid);
        EXPECT_EQ(recovery.on_owner_binding_reply(test_peer(1), completed), RecoveryIngress::ignored);
        ASSERT_EQ(std::distance(std::filesystem::directory_iterator(storage),{}),3);
        auto handle = PlacementPersistenceTestAccess::recovery_handle(recovery);
        ASSERT_TRUE(runtime.recovery_checkpoint(handle));
        EXPECT_EQ(recovery.on_owner_binding_reply(test_peer(2), completed), RecoveryIngress::accepted);
        EXPECT_EQ(runtime.count(), 1u);
        EXPECT_FALSE(runtime.recovery_checkpoint(handle));
        EXPECT_FALSE(runtime.recovery_journal(handle));
        ASSERT_TRUE(wait([&]{runtime.pump();return recovery.obligation_count()==0;}));
        EXPECT_TRUE(std::filesystem::is_empty(storage));
    }
};
class AuthorizedOpenBoundary : public ColdRecovery, public testing::WithParamInterface<int> {};
TEST_P(AuthorizedOpenBoundary, FlushesAuthorityBeforeCreatingOutbox) {
    PlacementOutboxRuntime runtime(root, limits, 2, 8, [&](auto id) {
        auto auth = lease(id, LeaseMode::active);
        auth.sidecar_boundary = [target = GetParam()](int step, bool flushed) {
            if (step == target && flushed)
                throw std::runtime_error("authority flush");
        };
        return auth;
    });
    ZoneLifecycleAuthorityRecord record{};
    record.generation = 1;
    record.role = ZoneLifecycleAuthorityRole::main;
    record.phase = ZoneLifecycleAuthorityPhase::ready_authorized;
    record.original_c2 = original;
    record.permit_phase = ZoneLifecyclePermitPhase::none;
    record.operation_intent = ZoneLifecycleOperationIntent::none;
    record.recovery_action = ZoneLifecycleRecoveryAction::none;
    record.outbox.seal_state = ZoneLifecycleOutboxSealState::never_opened;
    std::optional<PlacementCompletion> result;
    ASSERT_TRUE(runtime.open(record, [&](const auto &c) { result = c; }));
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return bool(result);
    }));
    EXPECT_FALSE(result->success);
    EXPECT_TRUE(result->error);
    EXPECT_FALSE(runtime.current(original.placement_id));
    for (const auto &file : std::filesystem::directory_iterator(root)) {
        EXPECT_NE(file.path().extension(), ".outbox");
    }
}
INSTANTIATE_TEST_SUITE_P(Original, AuthorizedOpenBoundary, testing::Values(1, 2, 3));
class DatabaseRecovery : public ColdRecovery {
  protected:
    using Runtime = PlacementOutboxRuntime;
    using Phase = ZoneLifecycleAuthorityPhase;
    OutboxIdentity identity() const {
        return {original.zone_id, original.zone_generation, original.user_id, original.session_epoch,
                original.placement_id};
    }
    AuthorityCheckpoint committed() {
        auto id = identity();
        auto auth = lease(id, LeaseMode::active);
        AuthoritySidecar side(root, id, [&] { return *auth.capture(0ms); }, false);
        OutboxJournal journal(root, id, limits, auth, false);
        auto r = *side.checkpoint().current;
        ++r.generation;
        r.phase = Phase::commit_intent;
        r.outbox = journal.lifecycle_snapshot();
        side.persist(encode_authority(r, id));
        return side.checkpoint();
    }
    static auto proof_of(const AuthorityRecord &r) {
        return Runtime::DatabaseCheckpoint{r.generation, journal_sha256(r.bytes)};
    }
    static std::string bytes(const std::filesystem::path &file) {
        std::ifstream f(file, std::ios::binary);
        return {std::istreambuf_iterator<char>(f), {}};
    }
    std::exception_ptr error;
    Runtime::RecoveryHandle open(Runtime &r, const PlacementTuple &c2, Runtime::DatabaseCheckpoint proof,
                                 bool current = true) {
        std::optional<Runtime::RecoveryHandle> result;
        EXPECT_TRUE(r.open_checkpoint_recovery(
            c2,
            [&](auto id) {
                auto grant = lease(id, LeaseMode::recovery);
                grant.current = [current] { return current; };
                return grant;
            },
            std::move(proof),
            [&](auto h, auto problem) {
                result = h;
                error = problem;
            }));
        EXPECT_TRUE(wait([&] {
            r.pump();
            return result.has_value();
        }));
        return result.value_or(nullptr);
    }
};
class DatabaseCheckpointSlot : public DatabaseRecovery, public testing::WithParamInterface<bool> {};
TEST_P(DatabaseCheckpointSlot, PreviousOnlyProvesCurrentAndEachLaterWriteNeedsItsExactAck) {
    seed();
    auto cp = committed();
    ASSERT_TRUE(cp.current && cp.previous);
    Runtime r(root, limits, 2, 8, [&](auto id) { return lease(id, LeaseMode::active); });
    auto h = open(r, original, proof_of(GetParam() ? *cp.previous : *cp.current));
    ASSERT_TRUE(h);
    ASSERT_FALSE(error);
    ASSERT_EQ(r.recovery_checkpoint(h)->current->generation, 2);
    ASSERT_EQ(r.checkpoint_pending(h), GetParam());
    EXPECT_FALSE(r.recovery_post(h, [](auto &) {}, {}));
    auto next = *cp.current;
    ++next.generation;
    next.phase = Phase::active;
    if (GetParam()) {
        EXPECT_FALSE(r.persist_checkpoint(h, next, {}));
        EXPECT_FALSE(r.acknowledge_checkpoint(h, proof_of(*cp.previous)));
        auto wrong = proof_of(*cp.current);
        wrong.sha256[0] ^= 1;
        EXPECT_FALSE(r.acknowledge_checkpoint(h, wrong));
        ASSERT_TRUE(r.acknowledge_checkpoint(h, proof_of(*cp.current)));
    }
    std::optional<PlacementCompletion> result;
    ASSERT_TRUE(r.persist_checkpoint(h, next, [&](auto &c) { result = c; }));
    ASSERT_TRUE(wait([&] {
        r.pump();
        return result.has_value();
    }));
    ASSERT_TRUE(result->success);
    EXPECT_TRUE(r.checkpoint_pending(h));
    auto written = *r.recovery_checkpoint(h)->current;
    ASSERT_EQ(written.generation, 3);
    next = written;
    ++next.generation;
    ++next.outbox.last_issued_sequence;
    EXPECT_FALSE(r.persist_checkpoint(h, next, {}));
    ASSERT_TRUE(r.acknowledge_checkpoint(h, proof_of(written)));
    result.reset();
    ASSERT_TRUE(r.persist_checkpoint(h, next, [&](auto &c) { result = c; }));
    ASSERT_TRUE(wait([&] {
        r.pump();
        return result.has_value();
    }));
    ASSERT_TRUE(result->success);
    EXPECT_EQ(r.recovery_checkpoint(h)->current->generation, 4);
    EXPECT_TRUE(r.checkpoint_pending(h));
}
INSTANTIATE_TEST_SUITE_P(Original, DatabaseCheckpointSlot, testing::Bool());
enum class OpenRejection {
    missing_metadata,
    missing_outbox,
    wrong_checkpoint,
    wrong_original,
    lost_lease,
    journal_behind
};
class RejectedDatabaseOpen : public DatabaseRecovery, public testing::WithParamInterface<OpenRejection> {};
TEST_P(RejectedDatabaseOpen, RefusesWithoutCreatingReplacingOrRewindingFiles) {
    seed();
    auto cp = committed();
    const auto id = identity();
    auto jp = root / (outbox_digest(id) + ".outbox"), sp = root / (outbox_digest(id) + ".lifecycle");
    auto proof = proof_of(*cp.current);
    auto c2 = original;
    switch (GetParam()) {
    case OpenRejection::missing_metadata:
        ASSERT_TRUE(std::filesystem::remove(sp));
        break;
    case OpenRejection::missing_outbox:
        ASSERT_TRUE(std::filesystem::remove(jp));
        break;
    case OpenRejection::wrong_checkpoint:
        proof.sha256[0] ^= 1;
        break;
    case OpenRejection::wrong_original:
        ++c2.routing_owner_fencing_token;
        break;
    case OpenRejection::lost_lease:
        break;
    case OpenRejection::journal_behind: {
        auto auth = lease(id, LeaseMode::active);
        AuthoritySidecar side(root, id, [&] { return *auth.capture(0ms); }, false);
        auto r = *cp.current;
        r.phase = Phase::active;
        ++r.generation;
        side.persist(encode_authority(r, id));
        ++r.generation;
        ++r.outbox.last_issued_sequence;
        side.persist(encode_authority(r, id));
        proof = proof_of(*side.checkpoint().current);
        break;
    }
    }
    const auto journal = bytes(jp), side = bytes(sp);
    Runtime r(root, limits, 2, 8, [&](auto i) { return lease(i, LeaseMode::active); });
    EXPECT_FALSE(open(r, c2, proof, GetParam() != OpenRejection::lost_lease));
    EXPECT_TRUE(error);
    if (GetParam() == OpenRejection::wrong_checkpoint || GetParam() == OpenRejection::wrong_original ||
        GetParam() == OpenRejection::missing_metadata) {
        ASSERT_TRUE(error);
        try {
            std::rethrow_exception(error);
        } catch (const Runtime::AuthorityOpenError &e) {
            EXPECT_EQ(e.status, GetParam() == OpenRejection::wrong_original
                                    ? AuthorityLoad::corrupt
                                    : AuthorityLoad::recovery_required);
        }
    }
    EXPECT_EQ(std::filesystem::exists(jp), GetParam() != OpenRejection::missing_outbox);
    EXPECT_EQ(std::filesystem::exists(sp), GetParam() != OpenRejection::missing_metadata);
    EXPECT_EQ(bytes(jp), journal);
    EXPECT_EQ(bytes(sp), side);
}
INSTANTIATE_TEST_SUITE_P(Original, RejectedDatabaseOpen,
                         testing::Values(OpenRejection::missing_metadata, OpenRejection::missing_outbox,
                                         OpenRejection::wrong_checkpoint, OpenRejection::wrong_original,
                                         OpenRejection::lost_lease, OpenRejection::journal_behind));
TEST_F(DatabaseRecovery, SealPersistedAfterDrainIntentDoesNotRollBackCurrentOrRewriteJournal) {
    seed();
    committed();
    const auto id = identity();
    Runtime::DatabaseCheckpoint proof;
    {
        auto auth = lease(id, LeaseMode::active);
        AuthoritySidecar side(root, id, [&] { return *auth.capture(0ms); }, false);
        OutboxJournal journal(root, id, limits, auth, false);
        auto r = *side.checkpoint().current;
        ++r.generation;
        r.phase = Phase::active;
        side.persist(encode_authority(r, id));
        ++r.generation;
        r.phase = Phase::drain_intent;
        r.operation_intent = ZoneLifecycleOperationIntent::close;
        r.correlations.retirement_id = "01234567-89ab-4cde-8123-0123456789ab";
        side.persist(encode_authority(r, id));
        proof = proof_of(*side.checkpoint().current);
        journal.seal();
    }
    const auto jp = root / (outbox_digest(id) + ".outbox");
    const auto sealed = bytes(jp);
    Runtime runtime(root, limits, 2, 8, [&](auto i) { return lease(i, LeaseMode::active); });
    auto h = open(runtime, original, proof);
    ASSERT_TRUE(h);
    const auto cp = runtime.recovery_checkpoint(h);
    ASSERT_TRUE(cp && cp->current);
    EXPECT_EQ(cp->current->generation, proof.generation);
    EXPECT_EQ(cp->current->phase, Phase::drain_intent);
    EXPECT_EQ(cp->current->outbox.seal_state, ZoneLifecycleOutboxSealState::open);
    EXPECT_EQ(runtime.recovery_journal(h)->seal_state, ZoneLifecycleOutboxSealState::sealed);
    EXPECT_EQ(bytes(jp), sealed);
}
TEST_F(DatabaseRecovery, NeverOpenedProofRejectsJournalEffectsAndPreservesTheEntireJournal) {
    seed();
    auto id = identity();
    auto auth = lease(id, LeaseMode::active);
    Runtime::DatabaseCheckpoint proof;
    {
        AuthoritySidecar side(root, id, [&] { return *auth.capture(0ms); }, false);
        proof = proof_of(*side.checkpoint().current);
        OutboxJournal journal(root, id, limits, auth, false);
        ZoneProgressEvent enemy{ZoneProgressEventKind::enemy_killed,
                                original.admission_attempt_id,
                                original.user_id,
                                original.session_epoch,
                                original.placement_id,
                                1,
                                original.zone_id,
                                {},
                                "not-authorized"};
        journal.enqueue(encode_zone_progress_event(enemy).value(), 100);
    }
    auto jp = root / (outbox_digest(id) + ".outbox");
    const auto before = bytes(jp);
    Runtime runtime(root, limits, 2, 8, [&](auto i) { return lease(i, LeaseMode::active); });
    EXPECT_FALSE(open(runtime, original, proof));
    ASSERT_TRUE(error);
    EXPECT_THROW(std::rethrow_exception(error), std::invalid_argument);
    EXPECT_EQ(bytes(jp), before);
}
TEST(AuthorityOriginal, DatabaseKeyBindsAllC2FieldsAndStrictUtf8ByteLimit) {
    auto guid = [](int value) {
        char key[37]{};
        std::snprintf(key, sizeof(key), "%08x-0000-0000-0000-000000000000", value);
        return std::string(key);
    };
    PlacementTuple c2{2, "session", "user",  guid(1), 2, 3,       guid(2),   "gateway",
                      4, guid(3),   guid(4), "zone",  5, guid(5), "Initial", ""};
    const std::string expected = "3dbdaf071898b89a830deefa2e9cea98d67b4b1e8b6dc531aa4a72bb204b29a0";
    EXPECT_EQ(lifecycle_original_authority_hash(c2), expected);
    EXPECT_EQ(lifecycle_original_authority_key(c2), "lifecycle-recovery-original-v1:" + expected);
    std::vector<std::function<void(PlacementTuple &)>> mutations{
        [&](auto &t) { t.session_id = "session-2"; },
        [&](auto &t) { t.user_id = "user-2"; },
        [&](auto &t) { t.auth_session_id = guid(11); },
        [&](auto &t) { t.session_epoch = 12; },
        [&](auto &t) { t.consumer_epoch = 13; },
        [&](auto &t) { t.consumer_claim_id = guid(12); },
        [&](auto &t) { t.gateway_instance_id = "gateway-2"; },
        [&](auto &t) { t.routing_owner_fencing_token = 14; },
        [&](auto &t) { t.placement_id = guid(13); },
        [&](auto &t) { t.zone_id = guid(14); },
        [&](auto &t) { t.zone_name = "zone-2"; },
        [&](auto &t) { t.zone_generation = 15; },
        [&](auto &t) { t.admission_attempt_id = guid(15); },
        [&](auto &t) {
            t.admission_purpose = "Transfer";
            t.transfer_id = guid(16);
        }};
    for (auto &change : mutations) {
        auto t = c2;
        change(t);
        auto hash = lifecycle_original_authority_hash(t);
        ASSERT_TRUE(hash);
        EXPECT_NE(*hash, expected);
    }
    auto t = c2;
    mutations.back()(t);
    auto hash = lifecycle_original_authority_hash(t);
    t.transfer_id = guid(17);
    EXPECT_NE(lifecycle_original_authority_hash(t), hash);
    EXPECT_TRUE(c2.transfer_id.empty());
    c2.user_id.clear();
    for (int i = 0; i < 42; ++i)
        c2.user_id += "\xe7\x95\x8c";
    ASSERT_TRUE(valid_admission_tuple(c2));
    ASSERT_EQ(lifecycle_original_authority_hash(c2).value().size(), 64U);
    c2.user_id += "\xe7\x95\x8c";
    EXPECT_FALSE(valid_admission_tuple(c2));
    c2.user_id =
        std::string("bad") + static_cast<char>(0xed) + static_cast<char>(0xa0) + static_cast<char>(0x80);
    EXPECT_FALSE(valid_admission_tuple(c2));
}
class BootstrapRestart : public DatabaseRecovery, public testing::WithParamInterface<int> {};
TEST_P(BootstrapRestart, ReaderResumesOnlyTheDurableIdentityAfterAnInterruptedOwnerEntry) {
    using Hello = progress_wire::ZoneLifecycleRecoveryBootstrapHello2Packet;
    using Offer = progress_wire::ZoneLifecycleRecoveryOffer2Packet;
    seed();
    const auto id = identity();
    const auto jp = root / (outbox_digest(id) + ".outbox"), sp = root / (outbox_digest(id) + ".lifecycle");
    const auto input = bytes(jp);
    const bool first_durable = GetParam() == 0 || GetParam() == 3;
    const std::string first_id = "00000046-0000-0000-0000-000000000000";
    const std::string second_id = "00000047-0000-0000-0000-000000000000";
    for (int launch = 0; launch < 2; ++launch) {
        std::atomic<int> generated{};
        std::atomic<bool> interrupted{};
        Runtime runtime(root, limits, 1, 8, [&](auto i) { return lease(i, LeaseMode::active); });
        PlacementRecoveryTransportCoordinator recovery(
            runtime, {root, 1, 29130},
            [&](auto i) {
                auto grant = lease(i, LeaseMode::recovery);
                grant.sidecar_boundary = [&](int step, bool flushed) {
                    if (!launch && step == GetParam() && flushed) {
                        interrupted = true;
                        throw std::runtime_error("simulated stop during recovery identity");
                    }
                };
                return grant;
            },
            [&] { return now; },
            [&] {
                ++generated;
                return launch ? second_id : first_id;
            });
        recovery.bind(test_peer(1));
        recovery.update_registration(original.zone_id, original.zone_name, original.zone_generation + 1);
        decltype(recovery.dequeue_outbound()) packet;
        auto sent = [&] {
            runtime.pump();
            recovery.drain_main_loop();
            packet = recovery.dequeue_outbound();
            return bool(packet);
        };
        ASSERT_TRUE(wait(sent));
        ASSERT_TRUE(std::holds_alternative<Hello>(packet->second));
        auto hello = std::get<Hello>(packet->second);
        ASSERT_EQ(generated.load(), 0);
        ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(1), owner_reply(hello)),
                  RecoveryIngress::accepted);
        if (!launch && GetParam() != 0) {
            ASSERT_TRUE(wait([&] {
                runtime.pump();
                return interrupted.load() && !runtime.pending_control(original.placement_id);
            }));
            EXPECT_EQ(generated.load(), 1);
            EXPECT_FALSE(sent());
            EXPECT_EQ(recovery.obligation_count(), 1U);
            EXPECT_FALSE(runtime.current(original.placement_id));
            EXPECT_FALSE(runtime.post(original.placement_id, [](auto &) {}, {}));
        } else {
            ASSERT_TRUE(wait(sent));
            ASSERT_TRUE(std::holds_alternative<Offer>(packet->second));
            const auto offer = std::get<Offer>(packet->second);
            EXPECT_EQ(offer.recovery_id, (!launch || first_durable) ? first_id : second_id);
            EXPECT_EQ(generated.load(), launch && first_durable ? 0 : 1);
            const auto cp = inspect_authority(bytes(sp), id);
            ASSERT_TRUE(cp.current);
            EXPECT_EQ(cp.current->generation, 2);
            EXPECT_EQ(cp.current->correlations.recovery_id, offer.recovery_id);
        }
        ASSERT_EQ(bytes(jp), input);
        auto before_shutdown = bytes(sp);
        recovery.dispose();
        runtime.request_stop();
        ASSERT_TRUE(wait([&] {
            runtime.pump();
            return runtime.stopped();
        }));
        EXPECT_EQ(bytes(sp), before_shutdown);
        if (!launch) {
            const auto cp = inspect_authority(before_shutdown, id);
            ASSERT_TRUE(cp.current);
            EXPECT_EQ(cp.current->generation, first_durable ? 2 : 1);
            EXPECT_EQ(cp.current->correlations.recovery_id, first_durable ? first_id : "");
        }
    }
}
INSTANTIATE_TEST_SUITE_P(Original, BootstrapRestart, testing::Range(0, 4));
enum class StorageMutation { authority_corrupt, outbox_ahead, outbox_swap, c2_field };
class RecoveryStorageMutation : public ColdRecovery, public testing::WithParamInterface<StorageMutation> {};
TEST_P(RecoveryStorageMutation, RejectsInvalidStorageWithoutPublishingCapabilityOrChangingFiles) {
    seed();
    auto id = OutboxIdentity{original.zone_id, original.zone_generation, original.user_id,
                             original.session_epoch, original.placement_id};
    auto journal = root / (outbox_digest(id) + ".outbox");
    auto side = root / (outbox_digest(id) + ".lifecycle");
    auto requested = original;
    switch (GetParam()) {
    case StorageMutation::authority_corrupt: {
        std::ofstream data(side, std::ios::trunc | std::ios::binary);
        data.write("C1", 3);
        break;
    }
    case StorageMutation::outbox_ahead: {
        OutboxJournal outbox(root, id, limits, lease(id, LeaseMode::active), false);
        ZoneProgressEvent enemy{ZoneProgressEventKind::enemy_killed,
                                original.admission_attempt_id,
                                original.user_id,
                                original.session_epoch,
                                original.placement_id,
                                1,
                                original.zone_id,
                                {},
                                "unauthorized-before-prepare"};
        outbox.enqueue(encode_zone_progress_event(enemy).value(), 100);
        break;
    }
    case StorageMutation::outbox_swap: {
        auto other = id;
        other.user = "other";
        other.epoch = 1;
        {
            OutboxJournal outbox(root, other, limits, lease(other, LeaseMode::active), true);
        }
        std::filesystem::copy_file(root / (outbox_digest(other) + ".outbox"), journal,
                                   std::filesystem::copy_options::overwrite_existing);
        break;
    }
    case StorageMutation::c2_field:
        ++requested.consumer_epoch;
        break;
    }
    auto contents = [](const auto &path) {
        std::ifstream in(path, std::ios::binary);
        return std::string(std::istreambuf_iterator<char>(in), {});
    };
    auto old_side = contents(side), old_journal = contents(journal);
    {
        PlacementOutboxRuntime recovery(root, limits, 2, 8, [&](auto) -> JournalAuthority {
            throw std::logic_error("unexpected active lease");
        });
        std::optional<PlacementOutboxRuntime::RecoveryHandle> result;
        ASSERT_TRUE(recovery.prepare_recovery(
            requested, [&](auto identity) { return lease(identity, LeaseMode::recovery); },
            [&](auto h) { result = h; }));
        ASSERT_TRUE(wait([&] {
            recovery.pump();
            return result.has_value();
        }));
        EXPECT_FALSE(*result);
        EXPECT_EQ(recovery.count(), 0U);
        EXPECT_FALSE(recovery.current(original.placement_id));
    }
    EXPECT_EQ(contents(side), old_side);
    EXPECT_EQ(contents(journal), old_journal);
}
INSTANTIATE_TEST_SUITE_P(Original, RecoveryStorageMutation,
                         testing::Values(StorageMutation::authority_corrupt, StorageMutation::outbox_ahead,
                                         StorageMutation::outbox_swap, StorageMutation::c2_field));
TEST_F(ColdRecovery, BarrierRequiresRealLineageAndRetainsOnlyLocalDiagnostics) {
    // ZoneLifecycleRecoveryTransportCoordinatorTests: empty scan (both GUID formats), missing journal,
    // foreign zone, and same-name lineage conflict. No case may acquire a recovery lease or write.
    auto inspect = [&](std::string zone, std::string name, RecoveryBarrier expected,
                       std::size_t diagnostics) {
        PlacementOutboxRuntime runtime(root, limits, 2, 8, [](auto) -> JournalAuthority {
            throw std::logic_error("unexpected active lease");
        });
        PlacementRecoveryTransportCoordinator recovery(
            runtime, {root, 2, 58260},
            [&](auto id) {
                ++acquired;
                return lease(id, LeaseMode::recovery);
            },
            [&] { return now; });
        recovery.bind(test_peer(1));
        recovery.drain_main_loop();
        EXPECT_EQ(recovery.barrier(),RecoveryBarrier::awaiting_lineage);
        recovery.update_registration("",name,0);
        recovery.drain_main_loop();
        EXPECT_FALSE(recovery.ordinary_admission_open());
        recovery.update_registration(zone,name,1);
        for (int i=0;i<3;++i) {
            recovery.drain_main_loop();
            runtime.pump();
        }
        EXPECT_EQ(recovery.barrier(),expected);
        EXPECT_EQ(recovery.ordinary_admission_open(),expected==RecoveryBarrier::open);
        EXPECT_EQ(recovery.obligation_count(),0U);
        EXPECT_EQ(recovery.retained_diagnostic_count(),diagnostics);
        EXPECT_EQ(acquired.load(),0);
        EXPECT_EQ(runtime.count(),0U);
        EXPECT_FALSE(recovery.dequeue_outbound());
    };
    inspect(original.zone_id,original.zone_name,RecoveryBarrier::open,0);
    const std::string other_zone="22222222-2222-4222-8222-222222222222";
    inspect(other_zone,original.zone_name,RecoveryBarrier::open,0);
    seed();
    inspect(other_zone,original.zone_name,RecoveryBarrier::lineage_unavailable,1);
    inspect(other_zone,"other",RecoveryBarrier::open,0);
    const auto stem=outbox_digest({original.zone_id, original.zone_generation, original.user_id,
                                  original.session_epoch, original.placement_id});
    ASSERT_TRUE(std::filesystem::remove(root/(stem+".outbox")));
    inspect(original.zone_id,original.zone_name,RecoveryBarrier::retained,1);
    EXPECT_TRUE(std::filesystem::exists(root/(stem+".lifecycle")));
}

enum class WorkerFence { enter_peer, enter_holder, claim_holder, claim_unavailable, claim_peer };
class RecoveryWorkerFence : public DatabaseRecovery, public testing::WithParamInterface<WorkerFence> {};
TEST_P(RecoveryWorkerFence, RechecksExactCapabilityAndLeaseBeforeMintingOrAdopting) {
    using Hello = progress_wire::ZoneLifecycleRecoveryBootstrapHello2Packet;
    using Offer = progress_wire::ZoneLifecycleRecoveryOffer2Packet;
    using Ack = progress_wire::ZoneLifecycleRecoveryCreateClaimAck2Packet;
    const auto phase = GetParam();
    const bool enter = phase == WorkerFence::enter_peer || phase == WorkerFence::enter_holder;
    const bool disconnect = phase == WorkerFence::enter_peer || phase == WorkerFence::claim_peer;
    std::atomic<bool> replace{}, frame_io{};
    std::atomic<int> minted{};
    auto frame = std::this_thread::get_id();
    seed();
    PlacementOutboxRuntime runtime(root, limits, 2, 8, [](auto) -> JournalAuthority {
        throw std::logic_error("unexpected active lease");
    }, std::chrono::steady_clock::now, std::nullopt, nullptr, 1);
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260},
        [&](auto id) {
            auto a = lease(id, LeaseMode::recovery);
            a.capture = [&, capture = a.capture](auto lead) {
                if (std::this_thread::get_id() == frame)
                    frame_io = true;
                auto proof = capture(lead);
                if (replace && phase == WorkerFence::claim_unavailable)
                    proof.reset();
                else if (replace && proof)
                    proof->holder = "wrong-holder";
                return proof;
            };
            return a;
        },
        [&] { return now; },
        [&] {
            ++minted;
            return original.placement_id;
        });
    recovery.bind(test_peer(1));
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    decltype(recovery.dequeue_outbound()) out;
    auto take = [&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    };
    ASSERT_TRUE(wait(take));
    auto hello = std::get<Hello>(out->second);
    auto reply = owner_reply(hello);
    std::optional<Ack> ack;
    if (!enter) {
        ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(1), reply), RecoveryIngress::accepted);
        ASSERT_TRUE(wait(take));
        ack = claim_ack<Ack>(std::get<Offer>(out->second));
    }
    auto stem = outbox_digest(identity());
    auto before = bytes(root / (stem + ".lifecycle"));
    auto journal = bytes(root / (stem + ".outbox"));
    std::promise<void> blocked, release;
    auto unblock = release.get_future();
    ASSERT_TRUE(PlacementPersistenceTestAccess::worker(runtime).submit({"test", "barrier"}, 1, [&] {
        blocked.set_value();
        unblock.wait();
    }));
    blocked.get_future().wait();
    auto ingress = enter ? recovery.on_owner_binding_reply(test_peer(1), reply)
                         : recovery.on_claim_ack(test_peer(1), *ack);
    if (disconnect) {
        recovery.bind(test_peer(2));
        recovery.unbind(test_peer(1));
    } else
        replace = true;
    release.set_value();
    ASSERT_EQ(ingress, RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return !runtime.pending_control(original.placement_id);
    }));
    EXPECT_EQ(minted.load(), enter ? 0 : 1);
    EXPECT_EQ(bytes(root / (stem + ".lifecycle")), before);
    EXPECT_EQ(bytes(root / (stem + ".outbox")), journal);
    EXPECT_EQ(recovery.obligation_count(), 1u);
    EXPECT_FALSE(runtime.current(original.placement_id));
    replace = false;
    now += 6s;
    ASSERT_TRUE(wait(take));
    if (enter) {
        auto exact = std::get<Hello>(out->second);
        EXPECT_EQ(exact.bootstrap_attempt_id, hello.bootstrap_attempt_id);
        ASSERT_EQ(recovery.on_owner_binding_reply(out->first, owner_reply(exact)), RecoveryIngress::accepted);
        ASSERT_TRUE(wait(take));
    }
    auto offer = std::get<Offer>(out->second);
    EXPECT_EQ(minted.load(), 1);
    if (phase == WorkerFence::claim_peer) {
        EXPECT_EQ(recovery.on_claim_ack(test_peer(1), *ack), RecoveryIngress::ignored);
        auto new_owner = preclaim_reply(offer);
        ASSERT_EQ(recovery.on_owner_binding_reply(out->first, new_owner), RecoveryIngress::accepted);
        ASSERT_TRUE(wait(take));
        offer = std::get<Offer>(out->second);
    }
    auto current = claim_ack<Ack>(offer);
    ASSERT_EQ(recovery.on_claim_ack(out->first, current), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return !runtime.pending_control(original.placement_id);
    }));
    recovery.drain_main_loop();
    EXPECT_FALSE(recovery.dequeue_outbound());
    EXPECT_FALSE(frame_io.load());
}
INSTANTIATE_TEST_SUITE_P(Original, RecoveryWorkerFence,
                         testing::Values(WorkerFence::enter_peer, WorkerFence::enter_holder,
                                         WorkerFence::claim_holder, WorkerFence::claim_unavailable,
                                         WorkerFence::claim_peer));
class RecoveryRevoke : public DatabaseRecovery, public testing::WithParamInterface<bool> {};
TEST_P(RecoveryRevoke, ClearsTheCapabilityBeforeWaitingForTheRunningJob) {
    seed();
    std::atomic<bool> hold{};
    std::promise<void> entered, release;
    const auto gate = release.get_future().share();
    PlacementOutboxRuntime runtime(root, limits, 2, 8, [](auto) -> JournalAuthority {
        throw std::logic_error("unexpected active lease");
    });
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260},
        [&](auto id) {
            auto a = lease(id, LeaseMode::recovery);
            a.capture = [&, gate, capture = a.capture](auto lead) {
                if (hold.exchange(false)) {
                    entered.set_value();
                    gate.wait_for(10s);
                }
                return capture(lead);
            };
            return a;
        },
        [&] { return now; });
    recovery.bind(test_peer(1));
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    decltype(recovery.dequeue_outbound()) out;
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    }));
    const auto reply = owner_reply(std::get<progress_wire::ZoneLifecycleRecoveryBootstrapHello2Packet>(out->second));
    const auto capability = PlacementPersistenceTestAccess::recovery_capability(recovery);
    hold = true;
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(1), reply), RecoveryIngress::accepted);
    ASSERT_EQ(entered.get_future().wait_for(5s), std::future_status::ready); // This job now holds the gate.
    // Another job of the same connection waits for the gate on a second persistence thread.
    std::promise<void> queued;
    std::atomic<bool> queued_saw_current{true};
    ASSERT_TRUE(PlacementPersistenceTestAccess::worker(runtime).submit({"test", "queued"}, 1, [&] {
        queued.set_value();
        std::lock_guard lock(capability->gate);
        queued_saw_current = capability->current.load();
    }));
    ASSERT_EQ(queued.get_future().wait_for(5s), std::future_status::ready);
    auto revoked = std::async(std::launch::async, [&] {
        if (GetParam())
            recovery.dispose();
        else
            recovery.unbind(test_peer(1));
    });
    const auto limit = std::chrono::steady_clock::now() + 5s;
    while (capability->current && std::chrono::steady_clock::now() < limit)
        std::this_thread::yield();
    EXPECT_FALSE(capability->current); // Cleared although the running job still holds the gate.
    EXPECT_EQ(revoked.wait_for(20ms), std::future_status::timeout); // It still waits for that job.
    release.set_value();
    ASSERT_EQ(revoked.wait_for(5s), std::future_status::ready);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return !runtime.pending_control(original.placement_id);
    }));
    ASSERT_TRUE(wait([&] { return !queued_saw_current; }));
}
INSTANTIATE_TEST_SUITE_P(UnbindAndDispose, RecoveryRevoke, testing::Bool());
TEST_F(ColdRecovery, PreparationWithoutPeerAndRejectedBindingsKeepOneReplayableHello) {
    seed();
    PlacementOutboxRuntime runtime(root, limits, 2, 8, [](auto) -> JournalAuthority {
        throw std::logic_error("unexpected active lease");
    });
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260},
        [&](auto id) {
            ++acquired;
            return lease(id, LeaseMode::recovery);
        },
        [&] { return now; });
    recovery.update_registration(original.zone_id, original.zone_name, original.zone_generation + 1);
    recovery.drain_main_loop();
    ASSERT_EQ(recovery.barrier(), RecoveryBarrier::preparing);
    ASSERT_EQ(recovery.obligation_count(), 1u);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        recovery.drain_main_loop();
        return recovery.ordinary_admission_open();
    }));
    EXPECT_FALSE(recovery.dequeue_outbound());
    recovery.bind(test_peer(1));
    recovery.drain_main_loop();
    auto out = recovery.dequeue_outbound();
    ASSERT_TRUE(out);
    ASSERT_EQ(out->first, test_peer(1));
    using Hello = progress_wire::ZoneLifecycleRecoveryBootstrapHello2Packet;
    using Offer = progress_wire::ZoneLifecycleRecoveryOffer2Packet;
    auto hello = std::get<Hello>(out->second);
    EXPECT_EQ(hello.zone_generation, original.zone_generation);
    EXPECT_EQ(hello.owner_binding_revision, 0);
    EXPECT_FALSE(recovery.dequeue_outbound());
    auto reply = owner_reply(hello);
    EXPECT_EQ(recovery.on_owner_binding_reply(test_peer(2), reply), RecoveryIngress::ignored);
    for (int change = 0; change < 4; ++change) {
        auto bad = reply;
        switch (change) {
        case 0:
            bad.request_sha256 = std::string(64, 'f');
            break;
        case 1:
            ++bad.recovery_lease_fencing_token;
            break;
        case 2:
            ++bad.owner_binding_revision;
            break;
        case 3:
            bad.gateway_instance_id.clear();
            break;
        }
        EXPECT_EQ(recovery.on_owner_binding_reply(test_peer(1), bad), RecoveryIngress::invalid);
    }
    runtime.pump();
    EXPECT_FALSE(recovery.dequeue_outbound());
    now += 3s;
    recovery.drain_main_loop();
    out = recovery.dequeue_outbound();
    ASSERT_TRUE(out);
    EXPECT_EQ(lifecycle_recovery_request_digest(std::get<Hello>(out->second), 14369),
              lifecycle_recovery_request_digest(hello, 14369));
    EXPECT_EQ(recovery.on_owner_binding_reply(test_peer(1), reply), RecoveryIngress::accepted);
    EXPECT_EQ(recovery.on_owner_binding_reply(test_peer(1), reply), RecoveryIngress::duplicate);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    }));
    auto offer = std::get<Offer>(out->second);
    EXPECT_EQ(offer.owner_binding_revision, 1);
    EXPECT_EQ(offer.gateway_instance_id, reply.gateway_instance_id);
    EXPECT_FALSE(offer.recovery_id.empty());
    auto disk = discover_outboxes(root, root, original.zone_id, original.zone_name,
                                  original.zone_generation + 1, 2, 58260);
    ASSERT_EQ(disk.candidates.size(), 1u);
    EXPECT_EQ(disk.candidates.front().checkpoint.current->correlations.recovery_id, offer.recovery_id);
    auto ack = claim_ack<progress_wire::ZoneLifecycleRecoveryCreateClaimAck2Packet>(offer);
    EXPECT_EQ(recovery.on_claim_ack(test_peer(1), ack), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.on_claim_ack(test_peer(1), ack) == RecoveryIngress::ignored;
    }));
    recovery.drain_main_loop();
    EXPECT_TRUE(recovery.ordinary_admission_open());
    EXPECT_FALSE(recovery.dequeue_outbound());
}

TEST_F(ColdRecovery, ColdOpenBindsExactProofAndReplaysHelloOnCurrentPeer) {
    seed();
    PlacementOutboxRuntime runtime(root, limits, 2, 8, [](const auto &) -> JournalAuthority {
        throw std::logic_error("unexpected active acquire");
    });
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260},
        [&](auto id) {
            ++acquired;
            return lease(id, LeaseMode::recovery);
        },
        [&] { return now; });
    recovery.bind(test_peer(1));
    recovery.bind(test_peer(2));
    ASSERT_EQ(recovery.current_peer(), test_peer(1));
    recovery.drain_main_loop();
    ASSERT_EQ(recovery.barrier(), RecoveryBarrier::awaiting_lineage);
    recovery.update_registration(original.zone_id, original.zone_name, original.zone_generation + 1);
    std::optional<std::pair<lnl::NetPeer, RecoveryOutbound>> out;
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    }));
    ASSERT_EQ(acquired, 1);
    ASSERT_EQ(recovery.barrier(), RecoveryBarrier::open);
    ASSERT_EQ(out->first, test_peer(1));
    ASSERT_FALSE(runtime.current(original.placement_id));
    ASSERT_FALSE(runtime.post(original.placement_id, [](auto &) {}, {}));
    using Hello = progress_wire::ZoneLifecycleRecoveryBootstrapHello2Packet;
    auto hello = std::get<Hello>(out->second);
    ASSERT_TRUE(validate_lifecycle_recovery(hello, 14369));
    ASSERT_EQ(hello.zone_generation, original.zone_generation);
    ASSERT_EQ(hello.recovery_lease_fencing_token, 8);
    ASSERT_EQ(hello.proof_revision, 1);
    ASSERT_EQ(hello.owner_binding_revision, 0);
    auto hash = lifecycle_recovery_request_digest(hello, 14369);
    ASSERT_TRUE(hash);
    recovery.drain_main_loop();
    ASSERT_FALSE(recovery.dequeue_outbound());
    now += 2s;
    recovery.drain_main_loop();
    out = recovery.dequeue_outbound();
    ASSERT_TRUE(out);
    ASSERT_EQ(lifecycle_recovery_request_digest(std::get<Hello>(out->second), 14369), hash);
    now += 2s;
    recovery.drain_main_loop();
    recovery.unbind(test_peer(1));
    ASSERT_FALSE(recovery.dequeue_outbound());
    ASSERT_EQ(recovery.current_peer(), test_peer(2));
    // Neither the old peer nor the replacement can apply a draft before the current owner sends it.
    EXPECT_EQ(recovery.on_owner_binding_reply(test_peer(1), owner_reply(hello)), RecoveryIngress::ignored);
    EXPECT_NE(recovery.on_owner_binding_reply(test_peer(2), owner_reply(hello)), RecoveryIngress::accepted);
    recovery.drain_main_loop();
    out = recovery.dequeue_outbound();
    ASSERT_TRUE(out);
    ASSERT_EQ(out->first, test_peer(2));
    ASSERT_EQ(lifecycle_recovery_request_digest(std::get<Hello>(out->second), 14369), hash);
    if (const char *output = std::getenv("ZONE_RECOVERY_REFERENCE_OUTPUT")) {
        netpacket::NetDataWriter frame;
        ASSERT_TRUE(netpacket::NetPacketProcessor::write(frame, hello));
        std::ofstream file(std::filesystem::path(output) / "hello.bin", std::ios::binary);
        auto bytes = frame.bytes();
        file.write(reinterpret_cast<const char *>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
        ASSERT_TRUE(file.good());
        std::ofstream(std::filesystem::path(output) / "digest") << *hash;
    }
    now = std::chrono::system_clock::time_point(181s);
    expiry = 250000;
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    }));
    auto refreshed = std::get<Hello>(out->second);
    ASSERT_EQ(refreshed.proof_revision, 2);
    ASSERT_EQ(refreshed.recovery_lease_expires_unix_milliseconds, 250000);
    ASSERT_EQ(refreshed.bootstrap_attempt_id, hello.bootstrap_attempt_id);
    auto reply = owner_reply(refreshed);
    ASSERT_TRUE(validate_lifecycle_recovery(reply, 14369));
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(1), reply), RecoveryIngress::ignored);
    auto wrong = reply;
    wrong.request_sha256 = *hash;
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(2), wrong), RecoveryIngress::invalid);
    wrong = reply;
    wrong.current_authority_generation++;
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(2), wrong), RecoveryIngress::invalid);
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(2), reply), RecoveryIngress::accepted);
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(2), reply), RecoveryIngress::duplicate);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    }));
    using Offer = progress_wire::ZoneLifecycleRecoveryOffer2Packet;
    ASSERT_TRUE(std::holds_alternative<Offer>(out->second));
    auto offer = std::get<Offer>(out->second);
    ASSERT_TRUE(validate_lifecycle_recovery(offer, 14369));
    ASSERT_EQ(offer.current_authority_generation, refreshed.current_authority_generation + 1);
    ASSERT_EQ(offer.previous_authority_sha256, refreshed.current_authority_sha256);
    ASSERT_EQ(offer.gateway_instance_id, reply.gateway_instance_id);
    ASSERT_EQ(offer.owner_binding_revision, 1);
    const auto frozen_digest=lifecycle_recovery_request_digest(offer,14369);
    auto &caller_copy=std::get<Offer>(out->second);
    caller_copy.gateway_instance_id += "-changed";
    EXPECT_NE(lifecycle_recovery_request_digest(caller_copy,14369),frozen_digest);
    now+=2s;
    recovery.drain_main_loop();
    out=recovery.dequeue_outbound();
    ASSERT_TRUE(out);
    EXPECT_EQ(lifecycle_recovery_request_digest(std::get<Offer>(out->second),14369),frozen_digest);
    auto claim = claim_ack<progress_wire::ZoneLifecycleRecoveryCreateClaimAck2Packet>(offer);
    ASSERT_TRUE(validate_lifecycle_recovery(claim, 14369));
    auto stale = claim;
    stale.claim_sidecar_sha256 = refreshed.current_authority_sha256;
    ASSERT_EQ(recovery.on_claim_ack(test_peer(2), stale), RecoveryIngress::invalid);
    stale=claim; ++stale.zone_connection_attempt;
    ASSERT_EQ(recovery.on_claim_ack(test_peer(2), stale), RecoveryIngress::invalid);
    ASSERT_EQ(recovery.on_claim_ack(test_peer(1), claim), RecoveryIngress::ignored);
    ASSERT_EQ(recovery.on_claim_ack(test_peer(2), claim), RecoveryIngress::accepted);
    ASSERT_EQ(recovery.on_claim_ack(test_peer(2), claim), RecoveryIngress::duplicate);
    auto conflicting=claim;
    conflicting.request_sha256=std::string(64,'0');
    EXPECT_EQ(recovery.on_claim_ack(test_peer(2),conflicting),RecoveryIngress::invalid);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.on_claim_ack(test_peer(2), claim) == RecoveryIngress::ignored;
    }));
    recovery.bind(test_peer(3));
    recovery.unbind(test_peer(2));
    recovery.drain_main_loop();
    out = recovery.dequeue_outbound();
    ASSERT_TRUE(out);
    ASSERT_EQ(out->first, test_peer(3));
    using Known = progress_wire::ZoneLifecycleClaimRecoveryOffer2Packet;
    ASSERT_TRUE(std::holds_alternative<Known>(out->second));
    const auto &known = std::get<Known>(out->second);
    ASSERT_TRUE(validate_lifecycle_recovery(known, 14369));
    ASSERT_EQ(known.claim_authority, claim.claim_authority);
    ASSERT_EQ(known.claim_sidecar_sha256, claim.claim_sidecar_sha256);
    // ZoneLifecycleAuthorityRuntimeTests.cs:882. A new owner can take over the exact last
    // claim; a later host can locate a more advanced claim using that predecessor.
    auto successor = [&](auto ack, const auto &prior, const Known &request, int advance) {
        ack.previous_recovery_epoch = prior.claim_recovery_epoch;
        ack.previous_claim_version = prior.claim_version;
        ack.previous_sidecar_generation = prior.claim_sidecar_generation;
        ack.previous_sidecar_sha256 = prior.claim_sidecar_sha256;
        ack.request_sha256 = *lifecycle_recovery_request_digest(request, 14369);
        ack.request_owner_binding_revision = request.owner_binding_revision;
        ack.owner_binding_revision = request.owner_binding_revision + 1;
        ack.gateway_instance_id = prior.gateway_instance_id + "-next";
        ack.claim_gateway_instance_id = ack.gateway_instance_id;
        ack.routing_owner_fencing_token = prior.routing_owner_fencing_token + 1;
        ack.claim_routing_owner_fencing_token = ack.routing_owner_fencing_token;
        ack.claim_recovery_epoch = prior.claim_recovery_epoch + advance;
        ack.claim_version = prior.claim_version + advance;
        ack.zone_connection_attempt = prior.zone_connection_attempt + 1;
        return ack;
    };
    auto takeover = successor(echo<progress_wire::ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(claim),
                              claim, known, 1);
    ASSERT_TRUE(validate_lifecycle_recovery(takeover, 14369));
    auto incorrect = takeover;
    --incorrect.routing_owner_fencing_token;
    incorrect.claim_routing_owner_fencing_token = incorrect.routing_owner_fencing_token;
    ASSERT_EQ(recovery.on_claim_ack(test_peer(3), incorrect), RecoveryIngress::invalid);
    ASSERT_EQ(recovery.on_claim_ack(test_peer(2), takeover), RecoveryIngress::ignored);
    ASSERT_EQ(recovery.on_claim_ack(test_peer(3), takeover), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.on_claim_ack(test_peer(3), takeover) == RecoveryIngress::ignored;
    }));
    recovery.bind(test_peer(4));
    recovery.unbind(test_peer(3));
    recovery.drain_main_loop();
    out = recovery.dequeue_outbound();
    ASSERT_TRUE(out);
    ASSERT_EQ(out->first, test_peer(4));
    auto next_request = std::get<Known>(out->second);
    ASSERT_EQ(next_request.claim_version, takeover.claim_version);
    ASSERT_EQ(next_request.claim_gateway_instance_id, takeover.claim_gateway_instance_id);
    auto located = successor(echo<progress_wire::ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>(takeover),
                             takeover, next_request, 3);
    ASSERT_TRUE(validate_lifecycle_recovery(located, 14369));
    auto wrong_previous = located;
    --wrong_previous.previous_claim_version;
    ASSERT_TRUE(validate_lifecycle_recovery(wrong_previous, 14369));
    ASSERT_EQ(recovery.on_claim_ack(test_peer(4), wrong_previous), RecoveryIngress::invalid);
    ASSERT_EQ(recovery.on_claim_ack(test_peer(4), located), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.on_claim_ack(test_peer(4), located) == RecoveryIngress::ignored;
    }));
    recovery.bind(test_peer(5));
    recovery.unbind(test_peer(4));
    recovery.drain_main_loop();
    out = recovery.dequeue_outbound();
    ASSERT_TRUE(out);
    ASSERT_EQ(out->first, test_peer(5));
    const auto adopted = std::get<Known>(out->second);
    ASSERT_EQ(adopted.claim_recovery_epoch, located.claim_recovery_epoch);
    ASSERT_EQ(adopted.claim_version, located.claim_version);
    ASSERT_EQ(adopted.claim_gateway_instance_id, located.claim_gateway_instance_id);
    recovery.update_registration(original.zone_id, "different", 3);
    recovery.drain_main_loop();
    ASSERT_EQ(recovery.barrier(), RecoveryBarrier::lineage_unavailable);
}

TEST_F(ColdRecovery, RejectedRefreshRetainsAttemptAndRetriesAfterFiveSeconds) {
    seed();
    PlacementOutboxRuntime runtime(root, limits, 2, 8, [](const auto &) -> JournalAuthority {
        throw std::logic_error("unexpected active acquire");
    });
    std::atomic<int> fault{}, captures{};
    PlacementRecoveryTransportCoordinator recovery(runtime, {root, 2, 58260}, [&](auto id) {
        auto grant = lease(id, LeaseMode::recovery);
        auto capture = grant.capture;
        grant.capture = [&, capture](auto minimum) {
            ++captures;
            auto proof = capture(minimum);
            switch (fault.load()) {
            case 1: throw std::runtime_error("unavailable");
            case 2: ++proof->identity.epoch; break;
            case 3: ++proof->token; break;
            case 4: proof->expiry_ms = 200000; break;
            case 5: proof->expiry_ms = 205000; break;
            }
            return proof;
        };
        return grant;
    }, [&] { return now; });
    recovery.bind(test_peer(1));
    recovery.update_registration(original.zone_id, original.zone_name, original.zone_generation + 1);
    decltype(recovery.dequeue_outbound()) out;
    auto sent = [&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return out.has_value();
    };
    using Hello = progress_wire::ZoneLifecycleRecoveryBootstrapHello2Packet;
    ASSERT_TRUE(wait(sent));
    const auto initial = std::get<Hello>(out->second);
    now = std::chrono::system_clock::time_point(181s);
    expiry = 300000;
    for (int failure = 1; failure <= 5; ++failure) {
        fault = failure;
        const int before = captures;
        ASSERT_FALSE(sent());
        ASSERT_TRUE(wait([&] {
            runtime.pump();
            return captures.load() > before && !runtime.pending_control(original.placement_id);
        }));
        ASSERT_FALSE(sent());
        now += 4999ms;
        ASSERT_FALSE(sent());
        ASSERT_EQ(captures.load(), before + 1);
        now += 1ms;
    }
    fault = 0;
    ASSERT_TRUE(wait(sent));
    const auto next = std::get<Hello>(out->second);
    EXPECT_EQ(next.bootstrap_attempt_id, initial.bootstrap_attempt_id);
    EXPECT_EQ(next.proof_revision, initial.proof_revision + 1);
    EXPECT_EQ(next.recovery_lease_expires_unix_milliseconds, 300000);
    EXPECT_EQ(next.current_authority_sha256, initial.current_authority_sha256);
}
class RecoveryRefreshStage : public DatabaseRecovery, public testing::WithParamInterface<int> {};
TEST_P(RecoveryRefreshStage, NewProofKeepsClaimEvidenceAndBothSlotsAcrossRetainedStages) {
    using namespace progress_wire;
    const int stage = GetParam(); // Prepared, ClaimPending, Claimed, CheckpointPending, CheckpointApplied
    seed(false, false, stage >= 3);
    PlacementOutboxRuntime runtime(root, limits, 2, 8,
                                   [](auto) -> JournalAuthority { throw std::logic_error("active lease"); });
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260}, [&](auto id) { return lease(id, LeaseMode::recovery); },
        [&] { return now; });
    auto peer = test_peer(1);
    recovery.bind(peer);
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    decltype(recovery.dequeue_outbound()) out;
    auto take = [&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    };
    ASSERT_TRUE(wait(take));
    if (stage >= 1) {
        auto hello = std::get<ZoneLifecycleRecoveryBootstrapHello2Packet>(out->second);
        ASSERT_EQ(recovery.on_owner_binding_reply(peer, owner_reply(hello)), RecoveryIngress::accepted);
        ASSERT_TRUE(wait(take));
    }
    auto replace_peer = [&] {
        auto previous = peer;
        peer = test_peer(2);
        recovery.bind(peer);
        recovery.unbind(previous);
    };
    if (stage >= 2) {
        auto offer = std::get<ZoneLifecycleRecoveryOffer2Packet>(out->second);
        auto initial = claim_ack<ZoneLifecycleRecoveryCreateClaimAck2Packet>(offer);
        ASSERT_EQ(recovery.on_claim_ack(peer, initial), RecoveryIngress::accepted);
        ASSERT_TRUE(wait([&] {
            runtime.pump();
            return !runtime.pending_control(original.placement_id);
        }));
        if (stage == 2)
            replace_peer();
        ASSERT_TRUE(wait(take));
    }
    if (stage == 4) {
        auto request = std::get<ZoneLifecycleRecoveryCheckpointRequest2Packet>(out->second);
        auto ack = claim_ack<ZoneLifecycleRecoveryCheckpointAck2Packet>(request);
        ack.previous_recovery_epoch = request.claim_recovery_epoch;
        ack.previous_claim_version = request.claim_version;
        ack.previous_sidecar_generation = request.claim_sidecar_generation;
        ack.previous_sidecar_sha256 = request.claim_sidecar_sha256;
        ack.claim_version = request.claim_version + 1;
        ASSERT_EQ(recovery.on_claim_ack(peer, ack), RecoveryIngress::accepted);
        ASSERT_TRUE(wait([&] {
            runtime.pump();
            return !runtime.pending_control(original.placement_id);
        }));
        replace_peer();
        ASSERT_TRUE(wait(take));
    }
    auto previous = out->second;
    auto stem = outbox_digest(identity());
    auto sidecar = bytes(root / (stem + ".lifecycle"));
    auto journal = bytes(root / (stem + ".outbox"));
    now = std::chrono::system_clock::time_point(185s);
    expiry = 300000;
    ASSERT_TRUE(wait(take));
    ASSERT_EQ(previous.index(), out->second.index());
    std::visit(
        [&](const auto &old) {
            using Packet = std::remove_cvref_t<decltype(old)>;
            const auto &fresh = std::get<Packet>(out->second);
            EXPECT_EQ(fresh.proof_revision, old.proof_revision + 1);
            EXPECT_EQ(fresh.recovery_lease_expires_unix_milliseconds, expiry.load());
            EXPECT_EQ(fresh.recovery_lease_fencing_token, old.recovery_lease_fencing_token);
            EXPECT_EQ(fresh.bootstrap_attempt_id, old.bootstrap_attempt_id);
            EXPECT_EQ(fresh.owner_binding_revision, old.owner_binding_revision);
            EXPECT_EQ(fresh.current_authority_sha256, old.current_authority_sha256);
            EXPECT_EQ(fresh.previous_authority_sha256, old.previous_authority_sha256);
            if constexpr (requires { old.claim_version; }) {
                EXPECT_EQ(fresh.claim_version, old.claim_version);
                EXPECT_EQ(fresh.claim_sidecar_sha256, old.claim_sidecar_sha256);
            }
            EXPECT_NE(lifecycle_recovery_request_digest(old, 14369),
                      lifecycle_recovery_request_digest(fresh, 14369));
        },
        previous);
    EXPECT_EQ(bytes(root / (stem + ".lifecycle")), sidecar);
    EXPECT_EQ(bytes(root / (stem + ".outbox")), journal);
}
INSTANTIATE_TEST_SUITE_P(Original, RecoveryRefreshStage, testing::Range(0, 5));
TEST_F(DatabaseRecovery, MissingJournalOrInvalidRecoveryLeaseNeverPublishesOrChangesStorage) {
    seed();
    auto stem = outbox_digest(identity());
    auto side = root / (stem + ".lifecycle"), journal = root / (stem + ".outbox");
    auto before = bytes(side), outbox = bytes(journal);
    enum class Invalid { missing, unavailable, identity, empty_holder, empty_request, invalid_expiry };
    for (auto failure : {Invalid::missing, Invalid::unavailable, Invalid::identity, Invalid::empty_holder,
                         Invalid::empty_request, Invalid::invalid_expiry}) {
        SCOPED_TRACE(static_cast<int>(failure));
        if (failure == Invalid::missing)
            std::filesystem::remove(journal);
        PlacementOutboxRuntime runtime(
            root, limits, 1, 8, [](auto) -> JournalAuthority { throw std::logic_error("active lease"); });
        bool done = false;
        ASSERT_TRUE(runtime.prepare_recovery(
            original,
            [&](auto id) {
                auto result = lease(id, LeaseMode::recovery);
                result.capture = [&, capture = result.capture](auto lead) -> std::optional<LeaseProof> {
                    auto proof = capture(lead);
                    switch (failure) {
                    case Invalid::missing:
                        break;
                    case Invalid::unavailable:
                        return {};
                    case Invalid::identity:
                        proof->identity.zone = "different";
                        break;
                    case Invalid::empty_holder:
                        proof->holder.clear();
                        break;
                    case Invalid::empty_request:
                        proof->request.clear();
                        break;
                    case Invalid::invalid_expiry:
                        proof->expiry_ms = 0;
                        break;
                    }
                    return proof;
                };
                return result;
            },
            [&](auto handle) {
                EXPECT_FALSE(handle);
                done = true;
            }));
        ASSERT_TRUE(wait([&] {
            runtime.pump();
            return done;
        }));
        EXPECT_FALSE(runtime.current(original.placement_id));
        EXPECT_EQ(bytes(side), before);
        if (failure == Invalid::missing) {
            EXPECT_FALSE(std::filesystem::exists(journal));
            std::ofstream(journal, std::ios::binary)
                .write(outbox.data(), static_cast<std::streamsize>(outbox.size()));
        }
        EXPECT_EQ(bytes(journal), outbox);
    }
}
class ConfirmedBootstrap : public DatabaseRecovery, public testing::WithParamInterface<bool> {};
TEST_P(ConfirmedBootstrap, TerminalRecoveryNeverAllocatesAnIdentityOrChangesEitherFile) {
    using namespace progress_wire;
    seed();
    auto stored = identity();
    auto stem = outbox_digest(stored);
    std::string recovery_id = "00000000-0000-0000-0000-000000000070";
    auto retirement = "00000000-0000-0000-0000-000000000040";
    {
        auto a = lease(stored, LeaseMode::active);
        AuthoritySidecar side(root, stored, [&] { return a.capture(0ms).value(); }, false);
        OutboxJournal journal(root, stored, limits, a, false);
        auto r = *side.checkpoint().current;
        for (auto phase : {Phase::commit_intent, Phase::active, Phase::drain_intent, Phase::draining,
                           Phase::drain_ready, Phase::lifecycle_intent, Phase::lifecycle_recorded,
                           Phase::retirement_accepted, Phase::receipt_ready, Phase::confirmed}) {
            if (phase == Phase::active && GetParam())
                r.correlations.recovery_id = recovery_id;
            if (phase == Phase::drain_intent) {
                r.correlations.retirement_id = retirement;
                r.operation_intent = ZoneLifecycleOperationIntent::close;
            }
            if (phase == Phase::draining)
                journal.seal();
            if (phase == Phase::receipt_ready)
                r.receipt = ZoneLifecycleRetirementReceipt{retirement, ZoneLifecycleReceiptReason::close, 0,
                                                           original.placement_id};
            r.phase = phase;
            ++r.generation;
            r.outbox = journal.lifecycle_snapshot();
            side.persist(encode_authority(r, stored));
        }
    }
    auto sidecar = bytes(root / (stem + ".lifecycle")), journal = bytes(root / (stem + ".outbox"));
    auto checkpoint = inspect_authority(sidecar, stored);
    ASSERT_EQ(checkpoint.current->generation, 11);
    std::atomic<unsigned> minted{};
    PlacementOutboxRuntime runtime(root, limits, 1, 8,
                                   [](auto) -> JournalAuthority { throw std::logic_error("active lease"); });
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 1, 29130}, [&](auto id) { return lease(id, LeaseMode::recovery); },
        [&] { return now; },
        [&] {
            ++minted;
            return original.placement_id;
        });
    auto peer = test_peer(1);
    recovery.bind(peer);
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        recovery.drain_main_loop();
        return runtime.count() == 1 && recovery.ordinary_admission_open();
    }));
    auto handle = PlacementPersistenceTestAccess::recovery_handle(recovery);
    ASSERT_TRUE(handle);
    EXPECT_EQ(handle->terminal, !GetParam());
    PlacementOutboxRuntime foreign(root, limits, 1, 8,
                                   [](auto) -> JournalAuthority { throw std::logic_error("foreign lease"); });
    EXPECT_FALSE(foreign.recovery_checkpoint(handle));
    EXPECT_FALSE(foreign.recovery_post(handle, [](auto &) {}, {}));
    if (handle->terminal) {
        EXPECT_FALSE(runtime.recovery_post(handle, [](auto &) {}, {}));
    }
    EXPECT_EQ(recovery.obligation_count(), 1u);
    EXPECT_FALSE(runtime.read_oldest(original.placement_id, {}));
    EXPECT_FALSE(runtime.post(original.placement_id, [](auto &) {}, {}));
    auto other = stored;
    other.placement = recovery_id;
    EXPECT_FALSE(runtime.open_legacy(other, true, {}));
    decltype(recovery.dequeue_outbound()) out;
    auto take = [&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    };
    if (GetParam()) {
        ASSERT_TRUE(wait(take));
        auto hello = std::get<ZoneLifecycleRecoveryBootstrapHello2Packet>(out->second);
        ASSERT_EQ(recovery.on_owner_binding_reply(peer, owner_reply(hello)), RecoveryIngress::accepted);
        ASSERT_TRUE(wait(take));
        auto offer = std::get<ZoneLifecycleRecoveryOffer2Packet>(out->second);
        EXPECT_EQ(offer.recovery_id, recovery_id);
        EXPECT_EQ(offer.current_authority_generation, 11);
        EXPECT_EQ(offer.current_authority_sha256, hello.current_authority_sha256);
    } else {
        for (int i = 0; i < 4; ++i) {
            now += 5s;
            EXPECT_FALSE(take());
        }
    }
    EXPECT_EQ(minted, 0u);
    EXPECT_EQ(bytes(root / (stem + ".lifecycle")), sidecar);
    EXPECT_EQ(bytes(root / (stem + ".outbox")), journal);
}
INSTANTIATE_TEST_SUITE_P(Original, ConfirmedBootstrap, testing::Bool());
TEST_F(DatabaseRecovery, OwnerBindingOfferAndClaimUseTheSameUtf16AndUtf8Limits) {
    seed();
    PlacementOutboxRuntime runtime(root, limits, 2, 8,
                                   [](auto) -> JournalAuthority { throw std::logic_error("active lease"); });
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260}, [&](auto id) { return lease(id, LeaseMode::recovery); },
        [&] { return now; });
    auto peer = test_peer(1);
    recovery.bind(peer);
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    decltype(recovery.dequeue_outbound()) out;
    auto next = [&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    };
    ASSERT_TRUE(wait(next));
    auto hello = std::get<progress_wire::ZoneLifecycleRecoveryBootstrapHello2Packet>(out->second);
    auto reply = owner_reply(hello);
    const std::string character = "\xe7\x95\x8c";
    std::string allowed, too_long;
    for (int i = 0; i < 171; ++i) {
        too_long += character;
        if (i < 128)
            allowed += character;
    }
    ASSERT_EQ(allowed.size(), 384u);
    ASSERT_EQ(too_long.size(), 513u);
    std::array<std::string, 3> invalid{std::string(129, 'a'), too_long, std::string("bad\xed\xa0\x80")};
    for (auto &name : invalid) {
        auto bad = reply;
        bad.gateway_instance_id = name;
        EXPECT_EQ(recovery.on_owner_binding_reply(peer, bad), RecoveryIngress::invalid);
    }
    reply.gateway_instance_id = allowed;
    ASSERT_EQ(recovery.on_owner_binding_reply(peer, reply), RecoveryIngress::accepted);
    ASSERT_TRUE(wait(next));
    auto offer = std::get<progress_wire::ZoneLifecycleRecoveryOffer2Packet>(out->second);
    EXPECT_EQ(offer.gateway_instance_id, allowed);
    auto ack = claim_ack<progress_wire::ZoneLifecycleRecoveryCreateClaimAck2Packet>(offer);
    for (auto &name : invalid) {
        auto incorrect = offer;
        incorrect.gateway_instance_id = name;
        EXPECT_FALSE(validate_lifecycle_recovery(incorrect, 14369));
        auto bad = ack;
        bad.claim_gateway_instance_id = bad.gateway_instance_id = name;
        EXPECT_EQ(recovery.on_claim_ack(peer, bad), RecoveryIngress::invalid);
    }
    EXPECT_EQ(recovery.on_claim_ack(peer, ack), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return !runtime.pending_control(original.placement_id);
    }));
    recovery.drain_main_loop();
    EXPECT_FALSE(recovery.dequeue_outbound());
}
TEST_F(DatabaseRecovery, ClaimedTransitionSupersedesPendingOfferBeforeProofRefresh) {
    using namespace progress_wire;
    seed();
    PlacementOutboxRuntime runtime(root, limits, 1, 8,
                                   [](auto) -> JournalAuthority { throw std::logic_error("active lease"); },
                                   std::chrono::steady_clock::now, std::nullopt, nullptr, 1);
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260}, [&](auto id) { return lease(id, LeaseMode::recovery); },
        [&] { return now; });
    auto peer = test_peer(1);
    recovery.bind(peer);
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    decltype(recovery.dequeue_outbound()) out;
    auto take = [&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    };
    ASSERT_TRUE(wait(take));
    auto hello = std::get<ZoneLifecycleRecoveryBootstrapHello2Packet>(out->second);
    ASSERT_EQ(recovery.on_owner_binding_reply(peer, owner_reply(hello)), RecoveryIngress::accepted);
    ASSERT_TRUE(wait(take));
    auto pending = std::get<ZoneLifecycleRecoveryOffer2Packet>(out->second);
    auto claim = claim_ack<ZoneLifecycleRecoveryCreateClaimAck2Packet>(pending);
    std::promise<void> entered, unblock;
    auto gate = unblock.get_future();
    ASSERT_TRUE(
        PlacementPersistenceTestAccess::worker(runtime).submit({"test", "claim-before-refresh"}, 1, [&] {
            entered.set_value();
            gate.wait();
        }));
    entered.get_future().wait();
    auto accepted = recovery.on_claim_ack(peer, claim);
    now = std::chrono::system_clock::time_point(185s);
    recovery.drain_main_loop();
    EXPECT_FALSE(recovery.dequeue_outbound());
    unblock.set_value();
    ASSERT_EQ(accepted, RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.quiescent();
    }));
    expiry = 300000;
    recovery.bind(test_peer(2));
    recovery.unbind(peer);
    ASSERT_TRUE(wait(take));
    ASSERT_TRUE(std::holds_alternative<ZoneLifecycleClaimRecoveryOffer2Packet>(out->second));
    auto claimed = std::get<ZoneLifecycleClaimRecoveryOffer2Packet>(out->second);
    EXPECT_EQ(claimed.proof_revision, pending.proof_revision + 1);
    EXPECT_EQ(claimed.claim_version, claim.claim_version);
    EXPECT_EQ(claimed.claim_authority, claim.claim_authority);
    EXPECT_EQ(claimed.current_authority_sha256, pending.current_authority_sha256);
    EXPECT_EQ(recovery.on_claim_ack(peer, claim), RecoveryIngress::ignored);
}
TEST_F(DatabaseRecovery, ExpiredFrozenClaimNeedsWorkerRefreshAndRevisionCannotOverflow) {
    using namespace progress_wire;
    seed();
    PlacementOutboxRuntime runtime(root, limits, 1, 8,
                                   [](auto) -> JournalAuthority { throw std::logic_error("active lease"); });
    std::atomic<unsigned> calls{};
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260},
        [&](auto id) {
            auto result = lease(id, LeaseMode::recovery);
            result.capture = [&, capture = result.capture](auto lead) {
                ++calls;
                return capture(lead);
            };
            return result;
        },
        [&] { return now; });
    auto peer = test_peer(1);
    recovery.bind(peer);
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    decltype(recovery.dequeue_outbound()) out;
    auto next = [&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    };
    ASSERT_TRUE(wait(next));
    auto hello = std::get<ZoneLifecycleRecoveryBootstrapHello2Packet>(out->second);
    ASSERT_EQ(recovery.on_owner_binding_reply(peer, owner_reply(hello)), RecoveryIngress::accepted);
    ASSERT_TRUE(wait(next));
    auto offer = std::get<ZoneLifecycleRecoveryOffer2Packet>(out->second);
    auto ack = claim_ack<ZoneLifecycleRecoveryCreateClaimAck2Packet>(offer);
    now = std::chrono::system_clock::time_point(220s);
    expiry = 219000;
    ASSERT_EQ(recovery.on_claim_ack(peer, ack), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.quiescent();
    }));
    auto stem = outbox_digest(identity()), side = bytes(root / (stem + ".lifecycle"));
    auto retry = [&] {
        now += 5s;
        unsigned before = calls;
        EXPECT_FALSE(next());
        return wait([&] {
            runtime.pump();
            return calls > before && recovery.quiescent();
        });
    };
    ASSERT_TRUE(retry());
    EXPECT_FALSE(next());
    expiry = 300000;
    PlacementPersistenceTestAccess::recovery_revision(recovery, INT64_MAX);
    ASSERT_TRUE(retry());
    EXPECT_FALSE(next());
    EXPECT_EQ(bytes(root / (stem + ".lifecycle")), side);
    EXPECT_EQ(recovery.obligation_count(), 1u);
    PlacementPersistenceTestAccess::recovery_revision(recovery, offer.proof_revision);
    now += 5s;
    ASSERT_TRUE(wait(next));
    auto fresh = std::get<ZoneLifecycleRecoveryOffer2Packet>(out->second);
    EXPECT_EQ(fresh.recovery_id, offer.recovery_id);
    EXPECT_EQ(fresh.proof_revision, offer.proof_revision + 1);
    EXPECT_EQ(recovery.on_claim_ack(peer, ack), RecoveryIngress::invalid);
    auto exact = claim_ack<ZoneLifecycleRecoveryCreateClaimAck2Packet>(fresh);
    ASSERT_EQ(recovery.on_claim_ack(peer, exact), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.quiescent();
    }));
    EXPECT_EQ(bytes(root / (stem + ".lifecycle")), side);
}
enum class RefreshFailure { before, after, holder, unavailable, fault };
class ClaimRefreshFailure : public DatabaseRecovery, public testing::WithParamInterface<RefreshFailure> {};
TEST_P(ClaimRefreshFailure, RetainsExactPendingClaimAcrossLeaseFailureAndRetriesWithCurrentProof) {
    seed();
    PlacementOutboxRuntime runtime(root, limits, 1, 8,
                                   [](auto) -> JournalAuthority { throw std::logic_error("active lease"); });
    std::atomic<bool> current{true}, armed{}, observed{};
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260},
        [&](auto id) {
            auto a = lease(id, LeaseMode::recovery);
            a.current = [&] { return current.load(); };
            a.capture = [&, original_capture = a.capture](auto lead) -> std::optional<LeaseProof> {
                if (!armed)
                    return original_capture(lead);
                observed = true;
                if (GetParam() == RefreshFailure::before)
                    current = false;
                if (GetParam() == RefreshFailure::fault)
                    throw std::runtime_error("injected proof failure");
                if (GetParam() == RefreshFailure::unavailable || !current)
                    return {};
                auto proof = original_capture(lead);
                if (GetParam() == RefreshFailure::holder)
                    proof->holder = "replacement";
                if (GetParam() == RefreshFailure::after)
                    current = false;
                return proof;
            };
            return a;
        },
        [&] { return now; });
    auto peer = test_peer(1);
    recovery.bind(peer);
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    decltype(recovery.dequeue_outbound()) out;
    auto next = [&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    };
    ASSERT_TRUE(wait(next));
    auto hello = std::get<progress_wire::ZoneLifecycleRecoveryBootstrapHello2Packet>(out->second);
    ASSERT_EQ(recovery.on_owner_binding_reply(peer, owner_reply(hello)), RecoveryIngress::accepted);
    ASSERT_TRUE(wait(next));
    using Offer = progress_wire::ZoneLifecycleRecoveryOffer2Packet;
    auto old = std::get<Offer>(out->second);
    auto storage = root / (outbox_digest(identity()) + ".lifecycle");
    auto previous = bytes(storage);
    armed = true;
    expiry = 300000;
    now = std::chrono::system_clock::time_point(181s);
    ASSERT_FALSE(next());
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return observed && !runtime.pending_control(original.placement_id);
    }));
    EXPECT_EQ(recovery.obligation_count(), 1u);
    EXPECT_EQ(runtime.count(), 1u);
    EXPECT_EQ(bytes(storage), previous);
    EXPECT_FALSE(next());
    armed = false;
    current = true;
    now += 5s;
    ASSERT_TRUE(wait(next));
    auto fresh = std::get<Offer>(out->second);
    EXPECT_EQ(fresh.proof_revision, old.proof_revision + 1);
    EXPECT_EQ(fresh.recovery_id, old.recovery_id);
    EXPECT_EQ(fresh.owner_binding_revision, old.owner_binding_revision);
    EXPECT_EQ(fresh.bootstrap_attempt_id, old.bootstrap_attempt_id);
    auto stale = claim_ack<progress_wire::ZoneLifecycleRecoveryCreateClaimAck2Packet>(old);
    EXPECT_EQ(recovery.on_claim_ack(peer, stale), RecoveryIngress::invalid);
    EXPECT_EQ(bytes(storage), previous);
    EXPECT_EQ(recovery.on_claim_ack(
                  peer, claim_ack<progress_wire::ZoneLifecycleRecoveryCreateClaimAck2Packet>(fresh)),
              RecoveryIngress::accepted);
}
INSTANTIATE_TEST_SUITE_P(Original, ClaimRefreshFailure,
                         testing::Values(RefreshFailure::before, RefreshFailure::after,
                                         RefreshFailure::holder, RefreshFailure::unavailable,
                                         RefreshFailure::fault));
TEST_F(ColdRecovery, InitialEntryAdoptsRenewalButClaimRequiresExactFrozenExpiry) {
    seed();
    PlacementOutboxRuntime runtime(root, limits, 2, 8, [](auto) -> JournalAuthority {
        throw std::logic_error("unexpected active acquire");
    });
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260}, [&](auto id) { return lease(id, LeaseMode::recovery); },
        [&] { return now; });
    recovery.bind(test_peer(1));
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    decltype(recovery.dequeue_outbound()) out;
    auto take = [&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    };
    ASSERT_TRUE(wait(take));
    using Hello = progress_wire::ZoneLifecycleRecoveryBootstrapHello2Packet;
    auto first = std::get<Hello>(out->second);
    expiry = 250000;
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(1), owner_reply(first)), RecoveryIngress::accepted);
    ASSERT_TRUE(wait(take));
    using Offer = progress_wire::ZoneLifecycleRecoveryOffer2Packet;
    ASSERT_TRUE(std::holds_alternative<Offer>(out->second));
    auto offer = std::get<Offer>(out->second);
    ASSERT_EQ(offer.recovery_lease_expires_unix_milliseconds, 250000);
    auto stale = claim_ack<progress_wire::ZoneLifecycleRecoveryCreateClaimAck2Packet>(offer);
    expiry = 300000;
    ASSERT_EQ(recovery.on_claim_ack(test_peer(1), stale), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.on_claim_ack(test_peer(1), stale) == RecoveryIngress::ignored;
    }));
    now = std::chrono::system_clock::time_point(240s);
    ASSERT_TRUE(wait(take));
    ASSERT_TRUE(std::holds_alternative<Offer>(out->second));
    auto refreshed = std::get<Offer>(out->second);
    ASSERT_EQ(refreshed.proof_revision, offer.proof_revision + 1);
    ASSERT_EQ(refreshed.recovery_lease_expires_unix_milliseconds, 300000);
    ASSERT_EQ(refreshed.current_authority_sha256, offer.current_authority_sha256);
    ASSERT_EQ(recovery.on_claim_ack(test_peer(1), stale), RecoveryIngress::invalid);
    recovery.bind(test_peer(2));
    recovery.unbind(test_peer(1));
    ASSERT_TRUE(wait(take));
    refreshed = std::get<Offer>(out->second);
    auto rebind = preclaim_reply(refreshed);
    ASSERT_TRUE(validate_lifecycle_recovery(rebind, 14369));
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(1), rebind), RecoveryIngress::ignored);
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(2), rebind), RecoveryIngress::accepted);
    ASSERT_TRUE(wait(take));
    auto rebound = std::get<Offer>(out->second);
    ASSERT_EQ(rebound.gateway_instance_id, rebind.gateway_instance_id);
    ASSERT_EQ(rebound.owner_binding_revision, rebind.owner_binding_revision);
    ASSERT_EQ(rebound.current_authority_sha256, refreshed.current_authority_sha256);
    auto located = claim_ack<progress_wire::ZoneLifecycleRecoveryLocatedClaimAck2Packet>(rebound);
    located.claim_recovery_epoch = 7;
    located.claim_version = 9;
    ASSERT_EQ(recovery.on_claim_ack(test_peer(2), located), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.on_claim_ack(test_peer(2), located) == RecoveryIngress::ignored;
    }));
    recovery.bind(test_peer(3));
    recovery.unbind(test_peer(2));
    ASSERT_TRUE(wait(take));
    using Known = progress_wire::ZoneLifecycleClaimRecoveryOffer2Packet;
    auto known = std::get<Known>(out->second);
    ASSERT_EQ(known.claim_recovery_epoch, 7);
    ASSERT_EQ(known.claim_version, 9);
    auto same = owner_reply(known);
    same.binding_kind = static_cast<int>(LifecycleRecoveryOwnerBindingKind::claimed_same_owner_rebind);
    same.gateway_instance_id = known.gateway_instance_id;
    same.routing_owner_fencing_token = known.routing_owner_fencing_token;
    same.owner_binding_revision = known.owner_binding_revision;
    same.recovery_id = known.recovery_id;
    ++same.zone_connection_attempt;
    ASSERT_TRUE(validate_lifecycle_recovery(same, 14369));
    auto wrong_owner = same;
    ++wrong_owner.routing_owner_fencing_token;
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(3), wrong_owner), RecoveryIngress::invalid);
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(3), same), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.on_owner_binding_reply(test_peer(3), same) == RecoveryIngress::ignored;
    }));
    recovery.bind(test_peer(4));
    recovery.unbind(test_peer(3));
    ASSERT_TRUE(wait(take));
    auto adopted = std::get<Known>(out->second);
    ASSERT_EQ(adopted.claim_authority, located.claim_authority);
    ASSERT_EQ(adopted.claim_version, located.claim_version);
    ASSERT_EQ(adopted.zone_connection_attempt, same.zone_connection_attempt);
}

TEST_F(ColdRecovery, GatherVerdictReleasesExactPermitBeforeDraining) {
    using namespace progress_wire;
    seed(false, true);
    PlacementOutboxRuntime runtime(root, limits, 2, 8, [](auto) -> JournalAuthority {
        throw std::logic_error("unexpected active acquire");
    });
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260}, [&](auto id) { return lease(id, LeaseMode::recovery); },
        [&] { return now; });
    recovery.bind(test_peer(1));
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    decltype(recovery.dequeue_outbound()) out;
    auto take = [&] {
        runtime.pump();
        recovery.drain_main_loop();
        out = recovery.dequeue_outbound();
        return bool(out);
    };
    ASSERT_TRUE(wait(take));
    auto hello = std::get<ZoneLifecycleRecoveryBootstrapHello2Packet>(out->second);
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(1), owner_reply(hello)), RecoveryIngress::accepted);
    ASSERT_TRUE(wait(take));
    auto offer = std::get<ZoneLifecycleRecoveryOffer2Packet>(out->second);
    auto created = claim_ack<ZoneLifecycleRecoveryCreateClaimAck2Packet>(offer);
    ASSERT_EQ(created.claim_permit_phase, "GrantIntent");
    ASSERT_EQ(recovery.on_claim_ack(test_peer(1), created), RecoveryIngress::accepted);
    auto settled = [&](const auto &claim) {
        return wait([&] {
            runtime.pump();
            return recovery.on_claim_ack(test_peer(1), claim) == RecoveryIngress::ignored;
        });
    };
    ASSERT_TRUE(settled(created));
    auto verdict = [&](const auto &claim) {
        auto p = echo<ZoneLifecycleRecoveredGatherResult2Packet>(claim);
        p.classification = "RecoveredGather";
        p.source_state = "Recorded";
        p.source_final_sequence = -1;
        p.permit_id = original.placement_id;
        p.command_epoch = 3;
        p.sequence = 5;
        p.command_input_hash = std::string(64, 'A');
        p.recorded_outcome = "Cooldown";
        return p;
    };
    ASSERT_TRUE(validate_lifecycle_recovery(verdict(created), 14369));
    EXPECT_EQ(recovery.on_lifecycle_command(test_peer(1), verdict(created)), RecoveryIngress::invalid);
    auto begin = echo<ZoneLifecycleRecoveryCloseBegin2Packet>(created);
    begin.classification = "Active";
    begin.retirement_id = original.placement_id;
    begin.source_final_sequence = -1;
    ASSERT_EQ(recovery.on_lifecycle_command(test_peer(1), begin), RecoveryIngress::accepted);
    const auto permit = ZoneLifecycleAuthorityCodec::decode(common::base64_decode(offer.current_authority_base64).value())->latest_permit;
    ASSERT_TRUE(permit);
    auto previous = created.current_authority_generation;
    ZoneLifecycleRecoveredGatherResult2Packet accepted;
    for (const auto &phase : {"GrantIntent", "ReleaseIntent", "Released", "Draining"}) {
        SCOPED_TRACE(phase);
        ASSERT_TRUE(wait(take));
        auto request = std::get<ZoneLifecycleRecoveryCheckpointRequest2Packet>(out->second);
        auto record = ZoneLifecycleAuthorityCodec::decode(common::base64_decode(request.current_authority_base64).value());
        ASSERT_TRUE(record);
        EXPECT_EQ(record->latest_permit, permit);
        EXPECT_EQ(record->generation, ++previous);
        auto ack = claim_ack<ZoneLifecycleRecoveryCheckpointAck2Packet>(request);
        ack.previous_recovery_epoch = request.claim_recovery_epoch;
        ack.previous_claim_version = request.claim_version;
        ack.previous_sidecar_generation = request.claim_sidecar_generation;
        ack.previous_sidecar_sha256 = request.claim_sidecar_sha256;
        ack.claim_version = request.claim_version + 1;
        if (std::string_view(phase) == "Draining") {
            EXPECT_EQ(ack.claim_main_phase,"Draining");
            EXPECT_EQ(ack.claim_permit_phase,"Released");
            break;
        }
        EXPECT_EQ(ack.claim_main_phase,"DrainIntent");
        EXPECT_EQ(ack.claim_permit_phase,phase);
        if (std::string_view(phase) == "ReleaseIntent") {
            EXPECT_NE(recovery.on_lifecycle_command(test_peer(1), accepted), RecoveryIngress::accepted);
        }
        ASSERT_EQ(recovery.on_claim_ack(test_peer(1), ack), RecoveryIngress::accepted);
        ASSERT_TRUE(settled(ack));
        if (std::string_view(phase) == "GrantIntent") {
            for (int repeat = 0; repeat < 3; ++repeat) {
                now += 3s;
                EXPECT_FALSE(take());
            }
            accepted = verdict(ack);
            auto wrong = accepted;
            wrong.permit_id = "22222222-2222-4222-8222-222222222222";
            EXPECT_EQ(recovery.on_lifecycle_command(test_peer(1), wrong), RecoveryIngress::invalid);
            wrong = accepted;
            wrong.source_state = "IdempotencyConflict";
            EXPECT_EQ(recovery.on_lifecycle_command(test_peer(1), wrong), RecoveryIngress::invalid);
            ASSERT_EQ(recovery.on_lifecycle_command(test_peer(1), accepted), RecoveryIngress::accepted);
        }
    }
}

TEST_F(ColdRecovery, ReplaysOldestSavedBytesAndRetiresOnlyOnExactCompleted) {
    replay_to_completion(false, true);
}
TEST_F(ColdRecovery, ClaimedActiveWithoutEventsWaitsForExactGatewayCloseAndConverges) {
    replay_to_completion(false, false);
}
class SavedDrainIntent : public ColdRecovery, public testing::WithParamInterface<bool> {};
TEST_P(SavedDrainIntent, ReplaysOneCheckpointAtATimeAndNeverAdvancesAnUnacknowledgedEvent) {
    replay_to_completion(true, GetParam());
}
INSTANTIATE_TEST_SUITE_P(Original, SavedDrainIntent, testing::Bool());
void ColdRecovery::replay_to_completion(bool drain_intent, bool with_pending) {
    const char *csharp_input = drain_intent ? nullptr : std::getenv("ZONE_RECOVERY_CSHARP_INPUT");
    const char *switch_input = drain_intent ? nullptr : std::getenv("ZONE_RECOVERY_SWITCH_INPUT");
    const char *checkpoint_input = std::getenv("ZONE_RECOVERY_CSHARP_CHECKPOINT");
    std::string starting_phase;
    if (checkpoint_input)
        starting_phase = std::filesystem::path(checkpoint_input).filename().string();
    if (switch_input || checkpoint_input) {
        for (const auto &file :
             std::filesystem::directory_iterator(checkpoint_input ? checkpoint_input : switch_input)) {
            auto ext = file.path().extension();
            if (ext == ".lock" || ext == ".outbox" || ext == ".lifecycle")
                std::filesystem::copy_file(file.path(), root / file.path().filename());
        }
    } else if (csharp_input) {
        for (const auto &file : std::filesystem::directory_iterator(std::filesystem::path(csharp_input) / "storage"))
            std::filesystem::copy_file(file.path(), root / file.path().filename());
    } else {
        seed(with_pending, false, drain_intent, !with_pending);
    }
    if (auto directory = std::getenv("ZONE_RECOVERY_RESTART_OUTPUT")) {
        auto saved = std::filesystem::path(directory) / "Active";
        std::filesystem::create_directories(saved);
        for (const auto &file : std::filesystem::directory_iterator(root))
            std::filesystem::copy_file(file.path(), saved / file.path().filename());
    }
    PlacementOutboxRuntime runtime(root, limits, 2, 8, [](auto) -> JournalAuthority {
        throw std::logic_error("unexpected active acquire");
    });
    PlacementRecoveryTransportCoordinator recovery(
        runtime, {root, 2, 58260}, [&](auto id) { return lease(id, LeaseMode::recovery); },
        [&] { return now; });
    recovery.bind(test_peer(1));
    recovery.update_registration(original.zone_id, original.zone_name, 2);
    auto next = [&]() -> std::optional<RecoveryOutbound> {
        decltype(recovery.dequeue_outbound()) packet;
        if (!wait([&] {
                runtime.pump();
                recovery.drain_main_loop();
                packet = recovery.dequeue_outbound();
                return bool(packet);
            }))
            return {};
        return packet->second;
    };
    using namespace progress_wire;
    auto packet = next();
    ASSERT_TRUE(packet);
    auto hello = std::get<ZoneLifecycleRecoveryBootstrapHello2Packet>(*packet);
    EXPECT_EQ(hello.outbox_last_issued_sequence,
              switch_input || checkpoint_input || (drain_intent && with_pending) ? 1 : 0);
    EXPECT_EQ(hello.outbox_last_acknowledged_sequence,
              switch_input ||
                      (checkpoint_input && starting_phase != "DrainIntent" && starting_phase != "Draining")
                  ? 1
                  : 0);
    ASSERT_EQ(recovery.on_owner_binding_reply(test_peer(1), owner_reply(hello)), RecoveryIngress::accepted);
    packet = next();
    ASSERT_TRUE(packet);
    auto offer = std::get<ZoneLifecycleRecoveryOffer2Packet>(*packet);
    EXPECT_EQ(offer.outbox_last_issued_sequence,
              switch_input || checkpoint_input || (drain_intent && with_pending) ? 1 : 0);
    auto initial = claim_ack<ZoneLifecycleRecoveryCreateClaimAck2Packet>(offer);
    ASSERT_EQ(recovery.on_claim_ack(test_peer(1), initial), RecoveryIngress::accepted);
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.on_claim_ack(test_peer(1), initial) == RecoveryIngress::ignored;
    }));
    auto begin = echo<ZoneLifecycleRecoveryCloseBegin2Packet>(initial);
    begin.classification = "Active";
    begin.retirement_id = original.placement_id;
    begin.source_final_sequence = -1;
    if (switch_input) {
        auto record = ZoneLifecycleAuthorityCodec::decode(common::base64_decode(offer.current_authority_base64).value()).value();
        ASSERT_EQ(record.operation_intent, ZoneLifecycleOperationIntent::switch_);
        ASSERT_EQ(initial.claim_main_phase, "LifecycleIntent");
        begin.retirement_id = record.correlations.retirement_id;
        auto result = echo<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(initial);
        result.retirement_id = begin.retirement_id;
        result.source_final_sequence = 1;
        result.classification = "RecordedClose";
        ASSERT_EQ(recovery.on_lifecycle_command(test_peer(1), result), RecoveryIngress::invalid);
        result.classification = "RecordedSwitchHistorical";
        ASSERT_EQ(recovery.on_lifecycle_command(test_peer(2), result), RecoveryIngress::ignored);
        ASSERT_EQ(recovery.on_lifecycle_command(test_peer(1), result), RecoveryIngress::accepted);
    } else if (checkpoint_input) {
        ASSERT_EQ(initial.claim_main_phase, starting_phase);
        auto record =
            ZoneLifecycleAuthorityCodec::decode(common::base64_decode(offer.current_authority_base64).value())
                .value();
        begin.retirement_id = record.correlations.retirement_id;
        if (starting_phase == "LifecycleIntent") {
            auto result = echo<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(initial);
            result.classification = "RecordedClose";
            result.retirement_id = begin.retirement_id;
            result.source_final_sequence = 1;
            ASSERT_EQ(recovery.on_lifecycle_command(test_peer(1), result), RecoveryIngress::accepted);
        }
    } else if (!drain_intent) {
        EXPECT_EQ(initial.claim_main_phase, "Active");
        EXPECT_EQ(initial.claim_operation_intent, "None");
        for (int retry = 0; retry < 3; ++retry) {
            now += 3s;
            recovery.drain_main_loop();
            runtime.pump();
        }
        EXPECT_FALSE(recovery.dequeue_outbound());
        auto foreign = begin;
        ++foreign.zone_connection_attempt;
        EXPECT_EQ(recovery.on_lifecycle_command(test_peer(1), foreign), RecoveryIngress::invalid);
        ASSERT_EQ(recovery.on_lifecycle_command(test_peer(1), begin), RecoveryIngress::accepted);
    }
    auto snapshot = [&](const std::string &phase) {
        if (auto directory = std::getenv("ZONE_RECOVERY_RESTART_OUTPUT")) {
            auto path = std::filesystem::path(directory) / phase;
            std::filesystem::create_directories(path);
            for (const auto &file : std::filesystem::directory_iterator(root))
                std::filesystem::copy_file(file.path(), path / file.path().filename());
        }
    };
    const std::string expected_phases[] = {"DrainIntent",     "Draining",          "DrainReady",
                                           "LifecycleIntent", "LifecycleRecorded", "RetirementAccepted",
                                           "ReceiptReady",    "Confirmed"};
    auto replay_event = [&](const auto &ack) {
        packet = next();
        ASSERT_TRUE(packet);
        auto event = std::get<ZoneLifecycleRecoveredEventOffer2Packet>(*packet);
        auto digest = lifecycle_recovery_request_digest(event, 14369);
        ASSERT_TRUE(digest);
        now += 2s;
        packet = next();
        ASSERT_TRUE(packet);
        ASSERT_EQ(lifecycle_recovery_request_digest(
                      std::get<ZoneLifecycleRecoveredEventOffer2Packet>(*packet), 14369),
                  digest);
        auto receipt = echo<ZoneLifecycleRecoveredEventAck2Packet>(ack);
        receipt.request_sha256 = *digest;
        receipt.event_id = event.event_id;
        receipt.event_sequence = event.event_sequence;
        receipt.event_kind = (csharp_input || drain_intent) ? "EnemyKilled" : "ZoneVisited";
        receipt.recorded = true;
        receipt.outcome = "Ok";
        std::string bytes(event.saved_event_bytes.begin(), event.saved_event_bytes.end());
        if (csharp_input) {
            std::ifstream expected(std::filesystem::path(csharp_input) / "expected.zpev", std::ios::binary);
            ASSERT_TRUE(expected);
            std::string saved{std::istreambuf_iterator<char>(expected), {}};
            EXPECT_EQ(bytes, saved);
            auto decoded = decode_zone_progress_event(bytes);
            ASSERT_TRUE(decoded);
            EXPECT_EQ(decoded->enemy_id, "cold-enemy");
        }
        if (drain_intent) {
            ASSERT_TRUE(validate_lifecycle_recovery(event, 14369));
            EXPECT_TRUE(bytes.starts_with("ZPEV"));
            EXPECT_EQ(decode_zone_progress_event(bytes).value().enemy_id, "cold-enemy");
            EXPECT_EQ(event.event_sequence, 1);
            EXPECT_EQ(event.outbox_last_issued_sequence, 1);
            EXPECT_EQ(event.outbox_last_acknowledged_sequence, 0);
            EXPECT_EQ(event.claim_version, ack.claim_version);
            EXPECT_EQ(event.current_authority_generation, 6);
            receipt.outcome = "UnknownEnemy";
        }
        auto hash = journal_sha256(bytes);
        constexpr char hex[] = "0123456789abcdef";
        for (unsigned char c : hash) {
            receipt.saved_bytes_sha256 += hex[c >> 4];
            receipt.saved_bytes_sha256 += hex[c & 15];
        }
        auto wrong = receipt;
        wrong.saved_bytes_sha256 = std::string(64, '0');
        ASSERT_EQ(recovery.on_recovered_event_ack(test_peer(1), wrong), RecoveryIngress::invalid);
        wrong = receipt;
        wrong.recorded = false;
        ASSERT_EQ(recovery.on_recovered_event_ack(test_peer(1), wrong), RecoveryIngress::invalid);
        wrong = receipt;
        wrong.outcome = (csharp_input || drain_intent) ? "Unrecognized" : "UnknownEnemy";
        ASSERT_EQ(recovery.on_recovered_event_ack(test_peer(1), wrong), RecoveryIngress::invalid);
        wrong = receipt;
        ++wrong.claim_version;
        ASSERT_EQ(recovery.on_recovered_event_ack(test_peer(1), wrong), RecoveryIngress::invalid);
        if (auto output = std::getenv("ZONE_RECOVERY_RESTART_OUTPUT")) {
            std::ofstream saved(std::filesystem::path(output) / "pending.zpev", std::ios::binary);
            saved.write(bytes.data(), static_cast<std::streamsize>(bytes.size()));
        }
        ASSERT_EQ(recovery.on_recovered_event_ack(test_peer(2), receipt), RecoveryIngress::ignored);
        ASSERT_EQ(recovery.on_recovered_event_ack(test_peer(1), receipt), RecoveryIngress::accepted);
        ASSERT_EQ(recovery.on_recovered_event_ack(test_peer(1), receipt), RecoveryIngress::duplicate);
        ASSERT_TRUE(wait([&] {
            runtime.pump();
            return recovery.on_recovered_event_ack(test_peer(1), receipt) == RecoveryIngress::ignored;
        }));
    };
    if (starting_phase == "Draining")
        replay_event(initial);
    std::size_t first = switch_input ? 4u : (drain_intent ? 1u : 0u);
    if (checkpoint_input) {
        const auto saved = std::ranges::find(expected_phases, starting_phase);
        ASSERT_NE(saved, std::end(expected_phases));
        first = static_cast<std::size_t>(saved - std::begin(expected_phases)) + 1;
    }
    for (std::size_t i = first; i < std::size(expected_phases); ++i) {
        auto phase = expected_phases[i];
        SCOPED_TRACE(phase);
        packet = next();
        ASSERT_TRUE(packet);
        ASSERT_TRUE(std::holds_alternative<ZoneLifecycleRecoveryCheckpointRequest2Packet>(*packet));
        auto request = std::get<ZoneLifecycleRecoveryCheckpointRequest2Packet>(*packet);
        auto ack = claim_ack<ZoneLifecycleRecoveryCheckpointAck2Packet>(request);
        ack.previous_recovery_epoch = request.claim_recovery_epoch;
        ack.previous_claim_version = request.claim_version;
        ack.previous_sidecar_generation = request.claim_sidecar_generation;
        ack.previous_sidecar_sha256 = request.claim_sidecar_sha256;
        ack.claim_version = request.claim_version + 1;
        ASSERT_EQ(ack.claim_main_phase, phase);
        if (phase == "DrainIntent") {
            auto record = ZoneLifecycleAuthorityCodec::decode(
                              common::base64_decode(request.current_authority_base64).value())
                              .value();
            EXPECT_EQ(record.original_c2, original);
            EXPECT_EQ(record.correlations.recovery_id, offer.recovery_id);
            EXPECT_EQ(record.correlations.retirement_id, begin.retirement_id);
            EXPECT_EQ(record.operation_intent, ZoneLifecycleOperationIntent::close);
            EXPECT_EQ(record.recovery_action, ZoneLifecycleRecoveryAction::recovery_close);
            EXPECT_NE(recovery.on_lifecycle_command(test_peer(1), begin), RecoveryIngress::accepted);
        }
        if (drain_intent) {
            auto record = ZoneLifecycleAuthorityCodec::decode(
                              common::base64_decode(request.current_authority_base64).value())
                              .value();
            EXPECT_EQ(record.generation, 5 + static_cast<int>(i));
            EXPECT_EQ(record.correlations.retirement_id, begin.retirement_id);
            if (phase == "Draining") {
                now += 5s;
                auto replay = next();
                ASSERT_TRUE(replay);
                EXPECT_EQ(lifecycle_recovery_request_digest(
                              std::get<ZoneLifecycleRecoveryCheckpointRequest2Packet>(*replay), 14369),
                          lifecycle_recovery_request_digest(request, 14369));
            }
            if (phase == "DrainReady") {
                EXPECT_EQ(record.outbox.seal_state, ZoneLifecycleOutboxSealState::sealed);
                EXPECT_EQ(record.outbox.final_sequence, with_pending ? 1 : 0);
                EXPECT_EQ(record.outbox.last_acknowledged_sequence, with_pending ? 1 : 0);
            }
        }
        if (switch_input && (phase == "ReceiptReady" || phase == "Confirmed")) {
            auto record = ZoneLifecycleAuthorityCodec::decode(common::base64_decode(request.current_authority_base64).value()).value();
            ASSERT_TRUE(record.receipt);
            ASSERT_EQ(record.receipt->reason, ZoneLifecycleReceiptReason::switch_);
            ASSERT_EQ(record.outbox.final_sequence, 1);
            ASSERT_EQ(record.correlations.retirement_id, begin.retirement_id);
        }
        ASSERT_EQ(recovery.on_claim_ack(test_peer(1), ack), RecoveryIngress::accepted);
        ASSERT_TRUE(wait([&] {
            runtime.pump();
            return recovery.on_claim_ack(test_peer(1), ack) == RecoveryIngress::ignored;
        }));
        if (phase == "Confirmed" && !csharp_input)
            std::filesystem::copy(root, root.parent_path() / "restart", std::filesystem::copy_options::recursive);
        snapshot(phase);
        if (phase == "Draining" && with_pending)
            replay_event(ack);
        if (phase == "LifecycleIntent" || phase == "Confirmed") {
            auto cmd = echo<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(ack);
            cmd.retirement_id = begin.retirement_id;
            cmd.classification = phase == "Confirmed" ? "Completed" : "RecordedClose";
            cmd.source_final_sequence = with_pending ? 1 : 0;
            if (phase == "Confirmed") {
                auto stale = cmd;
                stale.retirement_id = "22222222-2222-4222-8222-222222222222";
                ASSERT_EQ(recovery.on_lifecycle_command(test_peer(1), stale), RecoveryIngress::invalid);
                ASSERT_FALSE(std::filesystem::is_empty(root));
            }
            ASSERT_EQ(recovery.on_lifecycle_command(test_peer(1), cmd), RecoveryIngress::accepted);
        }
    }
    ASSERT_TRUE(wait([&] {
        runtime.pump();
        return recovery.obligation_count() == 0;
    }));
    ASSERT_TRUE(std::filesystem::is_empty(root));
    auto storage = root.parent_path() / "restart";
    if (csharp_input) {
        auto checkpoint = std::filesystem::path(csharp_input).parent_path() / "csharp-stages" / "Confirmed";
        std::filesystem::copy(checkpoint, storage, std::filesystem::copy_options::recursive);
    }
    resume_confirmed(storage, with_pending ? 1 : 0);
}
} // namespace
} // namespace seamless::zone
