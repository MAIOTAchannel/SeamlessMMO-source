#include "outbox_persistence_test_access.hpp"
#include <seamless/zone/outbox_transfer_drain.hpp>
#include <seamless/netpacket/packet_processor.hpp>
#include <seamless/zone/outbox_source_retirement.hpp>
#include <cstdlib>
#include <fstream>
#include <future>
#include <gtest/gtest.h>
#include <seamless/zone/durable_admission.hpp>
#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/zone/outbox_gather_permit.hpp>
#include <seamless/zone/outbox_normal_close.hpp>
#include <seamless/zone/outbox_runtime_host.hpp>
namespace seamless::zone {
namespace {
template <class P> P join_fields() {
    P p{};
    p.protocol_version = 2;
    p.session_id = "session";
    p.user_id = "user";
    p.auth_session_id = p.consumer_claim_id = p.placement_id = p.admission_attempt_id =
        "01234567-89ab-4cde-8123-0123456789ab";
    p.session_epoch = 3;
    p.consumer_epoch = 4;
    p.gateway_instance_id = "gateway";
    p.routing_owner_fencing_token = 5;
    p.zone_id = "11111111111141118111111111111111";
    p.zone_name = "trial";
    p.zone_generation = 1;
    p.admission_purpose = "Initial";
    return p;
}
// ZoneTransferSkillHandoffDirectTests uses six visits against a single ledger slot.
class DirectHandoff : public testing::Test {
  protected:
    std::string guid(int suffix) { return "00000000-0000-0000-0000-000000000" + std::to_string(suffix); }
    gameshared::ZoneTransferHandoff payload(int visit = 0) {
        auto source = outbox_tuple(join_fields<AdmissionCoordinator::Join>());
        auto destination = source;
        destination.placement_id = guid(300 + 3 * visit);
        destination.admission_attempt_id = guid(301 + 3 * visit);
        destination.transfer_id = guid(302 + 3 * visit);
        destination.admission_purpose = "Transfer";
        destination.zone_id = guid(600);
        destination.zone_name = "destination";
        return {{guid(400 + visit), destination.transfer_id, source, destination}, {{"s", 1}}};
    }
    std::array<gameshared::TransferSkillCatalogEntry, 1> entries{{{"s", 1000}}};
    gameshared::TransferSkillCatalogSnapshot catalog =
        gameshared::TransferSkillCatalogSnapshot::create(entries).value();
};
TEST_F(DirectHandoff, RetiredDestinationReleasesOnlyExactImportAcrossSixVisits) {
    gameshared::ZoneTransferSkillHandoffImportLedger ledger(1, catalog);
    for (int visit = 0; visit < 6; ++visit) {
        auto p = payload(visit);
        auto hash = gameshared::handoff_hash(p);
        ASSERT_TRUE(hash);
        auto first = ledger.try_import(p, *hash, p.destination.gateway_instance_id, p.destination, 100);
        ASSERT_TRUE(first);
        EXPECT_EQ(ledger.try_import(p, *hash, p.destination.gateway_instance_id, p.destination, 101), first);
        EXPECT_EQ(ledger.count(), 1u);
        auto wrong = p.destination;
        wrong.admission_attempt_id = guid(500 + visit);
        EXPECT_FALSE(ledger.try_release_retired_destination(wrong));
        EXPECT_EQ(ledger.count(), 1u);
        EXPECT_TRUE(ledger.try_release_retired_destination(p.destination));
        EXPECT_EQ(ledger.count(), 0u);
    }
}
TEST_F(DirectHandoff, MissingCatalogAndUnknownOrExcessiveCooldownFailClosed) {
    auto p = payload();
    EXPECT_FALSE(validate_handoff(p, nullptr).empty());
    EXPECT_TRUE(validate_handoff(p, &catalog).empty());
    p.cooldowns = {{"unknown", 1}};
    EXPECT_FALSE(validate_handoff(p, &catalog).empty());
    p.cooldowns = {{"s", 1001}};
    EXPECT_FALSE(validate_handoff(p, &catalog).empty());
}
TEST_F(DirectHandoff, RequiresSameGatewayFenceAndDistinctPlacements) {
    auto valid = payload();
    ASSERT_TRUE(validate_handoff(valid, &catalog).empty());
    auto wrong = valid;
    wrong.source.gateway_instance_id = "other-gateway";
    EXPECT_EQ(validate_handoff(wrong, &catalog), "MismatchedBinding");
    wrong = valid;
    ++wrong.source.routing_owner_fencing_token;
    EXPECT_EQ(validate_handoff(wrong, &catalog), "MismatchedBinding");
    wrong = valid;
    wrong.source.placement_id = wrong.destination.placement_id;
    EXPECT_EQ(validate_handoff(wrong, &catalog), "SamePlacement");
}
enum class AdmissionScenario {
    ready_d,
    ready_n,
    duplicate,
    timeout,
    bounded_cancel,
    opened_path,
    unsigned_transfer,
    invalid
};
class AdmissionReference : public testing::TestWithParam<AdmissionScenario> {};
TEST_P(AdmissionReference, MatchesOriginalStateAndOutput) {
    char directory[] = "/tmp/zone-admit-reference-XXXXXX";
    ASSERT_NE(mkdtemp(directory), nullptr);
    struct Cleanup {
        std::filesystem::path root;
        ~Cleanup() { std::filesystem::remove_all(root); }
    } cleanup{directory};
    std::int64_t ticks = 100;
    PlacementOutboxRuntime runtime(directory, {8, 4096, 3000000000LL, 65536}, 1, 4, [](auto id) {
        return JournalAuthority{
            [] { return true; },
            {},
            LeaseMode::active,
            [] { return true; },
            [id](auto) { return LeaseProof{id, LeaseMode::active, "holder", "request", 1, 30000}; }};
    });
    OutboxLifecycleRegistry registry(1);
    DurableAdmissionCoordinator admission(runtime, registry, 1, std::string(32, 'k'),
                                          gameshared::TransferSkillCatalogSnapshot::create({}).value(),
                                          [&] { return ticks; });
    auto join = join_fields<AdmissionCoordinator::Join>();
    auto scenario = GetParam();
    if (scenario != AdmissionScenario::ready_n)
        join.zone_id = "11111111-1111-4111-8111-111111111111";
    auto competitor = join;
    competitor.session_id = "another-session";
    competitor.placement_id = competitor.admission_attempt_id = "22222222-2222-4222-8222-222222222222";
    if (scenario == AdmissionScenario::invalid) {
        const std::pair<std::string, std::string> invalid[] = {
            {"", ""},
            {"initial", ""},
            {"Initial", join.placement_id},
            {"Transfer", ""},
            {"Transfer", "01234567-89AB-4CDE-8123-0123456789AB"},
            {"Unknown", ""}};
        for (auto &[purpose, id] : invalid) {
            join.admission_purpose = purpose;
            join.transfer_id = id;
            EXPECT_FALSE(admission.try_begin(join));
        }
        EXPECT_FALSE(admission.dequeue_result());
        EXPECT_EQ(admission.pending_admission_count(), 0U);
        EXPECT_EQ(runtime.count(), 0U);
        return;
    }
    if (scenario == AdmissionScenario::unsigned_transfer) {
        join.admission_purpose = "Transfer";
        join.transfer_id = competitor.placement_id;
        ASSERT_TRUE(admission.try_begin(join));
        EXPECT_EQ(admission.pending_admission_count(), 1U);
        EXPECT_EQ(runtime.count(), 0U);
        ticks += 36000000000LL;
        admission.pump();
        EXPECT_FALSE(admission.dequeue_result());
        EXPECT_EQ(admission.pending_admission_count(), 1U);
        EXPECT_FALSE(admission.try_begin(competitor));
        admission.cancel(join, "Canceled");
        EXPECT_EQ(admission.pending_admission_count(), 0U);
        return;
    }
    ASSERT_TRUE(admission.try_begin(join));
    EXPECT_FALSE(admission.dequeue_result());
    EXPECT_FALSE(admission.try_begin(join));
    if (scenario == AdmissionScenario::timeout) {
        auto wrong = join;
        wrong.consumer_claim_id = competitor.placement_id;
        admission.cancel(wrong, "wrong");
    }
    const bool canceled = scenario == AdmissionScenario::duplicate ||
                          scenario == AdmissionScenario::bounded_cancel ||
                          scenario == AdmissionScenario::opened_path;
    if (scenario == AdmissionScenario::opened_path) {
        EXPECT_TRUE(admission.mark_initial_admission_event_path_opened(join));
    }
    if (canceled)
        admission.cancel(join, "Canceled");
    // Drain the open completion before advancing admission on its owner thread.
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    while (runtime.pending_control(join.placement_id) && std::chrono::steady_clock::now() < deadline) {
        runtime.pump();
        std::this_thread::yield();
    }
    ASSERT_FALSE(runtime.pending_control(join.placement_id));
    admission.pump();
    auto ready = admission.dequeue_result();
    if (canceled) {
        EXPECT_FALSE(ready);
        EXPECT_FALSE(admission.cleanup_proof());
        if (scenario == AdmissionScenario::bounded_cancel) {
            auto ack =
                outbox_packet<netpacket::packets::ZoneInitialAdmissionCleanupAck2Packet>(outbox_tuple(join));
            ack.receipt_id = competitor.placement_id;
            auto receipt = admission.acknowledge(ack);
            ASSERT_TRUE(receipt);
            EXPECT_EQ(receipt->receipt_id, ack.receipt_id);
        }
        EXPECT_EQ(admission.pending_admission_count(), 1U);
        EXPECT_FALSE(admission.try_begin(competitor));
        return;
    }
    ASSERT_TRUE(ready);
    EXPECT_EQ(ready->outcome, "Ready");
    EXPECT_EQ(outbox_tuple(*ready), outbox_tuple(join));
    EXPECT_TRUE(admission.can_publish(*ready));
    if (scenario == AdmissionScenario::timeout) {
        ticks += 90000000;
        admission.pump();
        EXPECT_FALSE(admission.can_publish(*ready));
        EXPECT_FALSE(admission.cleanup_proof());
        auto expired = admission.dequeue_result();
        ASSERT_TRUE(expired);
        EXPECT_EQ(expired->outcome, "RecoveryRequired");
        EXPECT_EQ(expired->reason, "AdmissionTimeout");
    }
}
INSTANTIATE_TEST_SUITE_P(Original, AdmissionReference,
                         testing::Values(AdmissionScenario::ready_d, AdmissionScenario::ready_n,
                                         AdmissionScenario::duplicate, AdmissionScenario::timeout,
                                         AdmissionScenario::bounded_cancel, AdmissionScenario::opened_path,
                                         AdmissionScenario::unsigned_transfer, AdmissionScenario::invalid));
enum class Change {
    same,
    disconnected,
    reconnect,
    rebind,
    gather,
    refresh,
    peer_loss,
    cancel_refresh,
    lease_loss,
    shutdown_refresh,
    short_proof,
    rebound,
    retire_metadata,
    retire_coordinator,
    switch_retirement,
    abort_transfer,
    switch_after_visit, consecutive_switch, consecutive_visit, transfer_close
};
class DurableAdmissionConnection : public testing::TestWithParam<Change> {};
TEST_P(DurableAdmissionConnection, RecheckAfterActiveFlush) {
    char directory[] = "/tmp/zone-admission-XXXXXX";
    ASSERT_NE(mkdtemp(directory), nullptr);
    struct Cleanup {
        std::filesystem::path root;
        ~Cleanup() { std::filesystem::remove_all(root); }
    } cleanup{directory};
    auto now = std::chrono::steady_clock::time_point{};
    std::atomic<int> captures{};
    std::atomic<bool> lease_current{true};
    auto variant = GetParam();
    const bool transferred = variant >= Change::consecutive_switch;
    const bool maintenance = variant >= Change::refresh && variant <= Change::rebound;
    PlacementOutboxRuntime runtime(
        directory, {2, 32768, 100, 65536}, (variant == Change::switch_after_visit || transferred) ? 3 : 2, 8,
        [&](auto id) {
            return JournalAuthority{[] { return true; },
                                    {},
                                    LeaseMode::active,
                                    [&] { return lease_current.load(); },
                                    [&, id](auto lead) {
                                        if (lead == std::chrono::seconds(11))
                                            ++captures;
                                        auto expiry = std::chrono::duration_cast<std::chrono::milliseconds>(
                                                          std::chrono::system_clock::now().time_since_epoch())
                                                          .count() +
                                                      (variant == Change::short_proof ? 100 : 30000);
                                        return LeaseProof{id,    LeaseMode::active, "holder", "request", 7,
                                                          expiry};
                                    }};
        },
        [&] { return now; });
    OutboxLifecycleRegistry registry(2);
    DurableAdmissionCoordinator coord(runtime, registry, 2, std::string(32, 'k'),
                                      gameshared::TransferSkillCatalogSnapshot::create({}).value(),
                                      [] { return 100; });
    auto j = join_fields<AdmissionCoordinator::Join>();
    auto c = join_fields<AdmissionCoordinator::Committed>();
    bool live = true;
    auto original = std::make_shared<TrustedOutboxConnection>([&](auto) { return live; });
    bool fresh_live = true;
    auto fresh = std::make_shared<TrustedOutboxConnection>([&](auto) { return fresh_live; });
    gameshared::OrchestrationRequest incoming;
    if (transferred) {
        j.admission_purpose = c.admission_purpose = "Transfer";
        j.transfer_id = c.transfer_id = "00000000-0000-0000-0000-000000000160";
    }
    auto after_write = [&](auto expected) {
        auto observed = std::make_shared<std::promise<gameshared::ZoneLifecycleAuthorityPhase>>();
        auto future = observed->get_future();
        ASSERT_TRUE(PlacementPersistenceTestAccess::observe_durable_phase(
            runtime, j.placement_id, [observed](auto phase) { observed->set_value(phase); }));
        ASSERT_EQ(future.wait_for(std::chrono::seconds(2)), std::future_status::ready);
        EXPECT_EQ(future.get(), expected);
    };
    using Phase = gameshared::ZoneLifecycleAuthorityPhase;
    ASSERT_TRUE(coord.try_begin(j));
    EXPECT_EQ(coord.pending_admission_count(), 1U);
    EXPECT_EQ(coord.active_lifecycle_count(), 0U);
    EXPECT_FALSE(coord.recovery_lifecycle_enabled());
    EXPECT_EQ(coord.mark_initial_admission_event_path_opened(j), !transferred);
    if (transferred) {
        using namespace gameshared;
        auto dest = outbox_tuple(j);
        auto source = dest;
        source.zone_id = "00000000-0000-0000-0000-000000000011";
        source.zone_name = "previous";
        source.placement_id = "00000000-0000-0000-0000-000000000013";
        source.admission_attempt_id = "00000000-0000-0000-0000-000000000014";
        source.admission_purpose = "Initial";
        source.transfer_id.clear();
        incoming.identity = {"00000000-0000-0000-0000-000000000015", dest.transfer_id, source, dest};
        incoming.kind = OrchestrationKind::commit;
        ZoneTransferHandoff handoff{incoming.identity, {}};
        incoming.handoff_payload_hash = handoff_hash(handoff).value();
        netpacket::packets::ZoneTransferSkillHandoff2Packet packet{};
        packet.protocol_version = 2;
        packet.payload_hash = incoming.handoff_payload_hash;
        packet.payload_base64 = encode_handoff_base64(handoff).value();
        packet.mac = std::string(64, '0');
        EXPECT_FALSE(coord.authorize(dest, packet, original));
        packet.mac = sign_handoff(handoff, std::string(32, 'k')).value();
        ASSERT_TRUE(coord.authorize(dest, packet, original));
    }
    EXPECT_FALSE(coord.can_accept_lifecycle_event(j));
    EXPECT_FALSE(coord.active_lifecycle_snapshot(c));
    after_write(Phase::ready_authorized);
    coord.pump();
    auto ready = coord.dequeue_result();
    ASSERT_TRUE(ready);
    if (transferred) {
        ASSERT_TRUE(coord.retain_prepared_ready(*ready));
        EXPECT_FALSE(coord.current_prepared(outbox_tuple(j)));
    }
    ASSERT_TRUE(coord.mark_ready(*ready));
    std::optional<AdmissionCoordinator::Receipt> receipt;
    if (transferred) {
        ASSERT_TRUE(coord.current_prepared(outbox_tuple(j)));
        EXPECT_FALSE(coord.commit(c, original, receipt));
        EXPECT_FALSE(coord.commit_prepared(incoming, fresh));
        ASSERT_TRUE(coord.commit_prepared(incoming, original));
    } else {
        ASSERT_TRUE(coord.commit(c, original, receipt));
    }
    EXPECT_FALSE(receipt);
    coord.pump();
    after_write(Phase::commit_intent);
    if (transferred) {
        runtime.pump();
        auto r = runtime.current(j.placement_id)->authority.current.value();
        EXPECT_EQ(r.outbox.seal_state, gameshared::ZoneLifecycleOutboxSealState::open);
        EXPECT_EQ(r.outbox.last_issued_sequence, 0);
        EXPECT_EQ(r.outbox.last_acknowledged_sequence, 0);
        EXPECT_EQ(r.outbox.final_sequence, -1);
        ASSERT_TRUE(r.handoff);
        EXPECT_EQ(r.correlations.transfer_id, j.transfer_id);
    }
    coord.pump();
    after_write(Phase::active);
    EXPECT_FALSE(coord.detach_committed(j, fresh));
    live = variant >= Change::retire_metadata || maintenance || GetParam() == Change::same ||
           GetParam() == Change::gather;
    if (GetParam() == Change::rebind) {
        ASSERT_TRUE(coord.detach_committed(j, original));
    }
    if (GetParam() == Change::reconnect) {
        EXPECT_FALSE(coord.commit(c, fresh, receipt));
    }
    coord.pump();
    if (GetParam() == Change::rebind) {
        ASSERT_FALSE(coord.dequeue_activation());
        ASSERT_FALSE(coord.rebind_committed(c, original));
        ASSERT_TRUE(coord.rebind_committed(c, fresh));
    }
    bool accepted = variant >= Change::retire_metadata || maintenance || GetParam() == Change::gather ||
                    GetParam() == Change::same || GetParam() == Change::rebind;
    EXPECT_EQ(coord.dequeue_activation().has_value(), accepted);
    EXPECT_EQ(registry.count(), accepted ? 1U : 0U);
    if (accepted) {
        AdmissionCoordinator::Receipt final;
        ASSERT_TRUE(coord.complete(j, final));
        if (transferred) {
            auto r = runtime.current(j.placement_id)->authority.current.value();
            EXPECT_EQ(r.outbox.last_issued_sequence, 0);
            EXPECT_EQ(r.outbox.last_acknowledged_sequence, 0);
            EXPECT_EQ(r.outbox.identity, gameshared::lifecycle_placement_identity(outbox_tuple(j)));
            EXPECT_EQ(r.outbox.seal_state, gameshared::ZoneLifecycleOutboxSealState::open);
            EXPECT_EQ(r.outbox.final_sequence, -1);
            EXPECT_EQ(r.original_c2.transfer_id, j.transfer_id);
            EXPECT_TRUE(r.correlations.transfer_id.empty());
            EXPECT_FALSE(r.handoff);
        } else {
            ASSERT_TRUE(coord.commit(c, GetParam() == Change::rebind ? fresh : original, receipt));
            ASSERT_TRUE(receipt);
        }
        if (variant == Change::switch_retirement || variant == Change::abort_transfer || variant==Change::switch_after_visit || transferred) {
            using namespace gameshared;
            using Drain = PlacementTransferDrainCoordinator;
            auto source = outbox_tuple(j), dest = source;
            const std::string transfer = "00000000-0000-0000-0000-000000000071",
                              handoff = "00000000-0000-0000-0000-000000000070",
                              retirement = "00000000-0000-0000-0000-000000000090", key(32, 'k');
            dest.placement_id = "00000000-0000-0000-0000-000000000080";
            dest.zone_id = "00000000-0000-0000-0000-000000000081";
            dest.zone_name = "destination";
            dest.zone_generation = 6;
            dest.admission_attempt_id = "00000000-0000-0000-0000-000000000082";
            dest.admission_purpose = "Transfer";
            dest.transfer_id = transfer;
            ZoneTransferIdentity id{handoff, transfer, source, dest};
            ZoneTransferHandoff payload{id, {}};
            const auto final_sequence = variant==Change::switch_after_visit || variant==Change::consecutive_visit || variant==Change::transfer_close ? 1 : 0;
            if(final_sequence){
                auto visit_id = transferred ? source.transfer_id : transfer;
                ZoneProgressEvent event{ZoneProgressEventKind::zone_visited,visit_id,
                    source.user_id,source.session_epoch,source.placement_id,1,source.zone_id,visit_id,{}};
                bool saved=false;
                ASSERT_TRUE(runtime.submit_event(event,100,[&](auto &result){saved=result.success;}));
                auto until=std::chrono::steady_clock::now()+std::chrono::seconds(4);
                while(!saved && std::chrono::steady_clock::now()<until){coord.pump();std::this_thread::yield();}
                ASSERT_TRUE(saved);
                auto terminal=TerminalAck::validated(event,true,"NoChange",event.event_id);
                bool acked=false;ASSERT_TRUE(runtime.post(source.placement_id,[terminal](auto &s){s.journal->acknowledge(terminal);},[&](const auto &result){acked=result.success;}));
                while(!acked && std::chrono::steady_clock::now()<until){coord.pump();std::this_thread::yield();}
                ASSERT_TRUE(acked);
            }
            if (variant == Change::transfer_close) {
                PlacementNormalCloseCoordinator close(runtime,registry,2);
                auto begin = outbox_packet<progress_wire::ZoneNormalCloseBegin2Packet>(source);
                begin.retirement_id = retirement;
                std::optional<PlacementNormalCloseCoordinator::Ready> ready_close;
                ASSERT_TRUE(close.begin(begin,original,ready_close));
                auto until = std::chrono::steady_clock::now()+std::chrono::seconds(5);
                while (!ready_close && std::chrono::steady_clock::now()<until) {
                    coord.pump(); close.drain_main_loop(); ready_close=close.dequeue_ready();
                    std::this_thread::yield();
                }
                ASSERT_TRUE(ready_close);
                EXPECT_EQ(ready_close->final_event_sequence,1);
                EXPECT_EQ(outbox_tuple(*ready_close),source);
                EXPECT_EQ(ready_close->retirement_id,retirement);
                return;
            }
            auto hash = handoff_hash(payload);
            ASSERT_TRUE(hash);
            auto begin = transfer_packet<Drain::Begin>(id, *hash);
            begin.handoff_payload_base64 = encode_handoff_base64(payload).value();
            begin.handoff_mac = sign_handoff(payload, key).value();
            begin.retirement_id = retirement;
            OrchestrationRequest evidence;
            evidence.identity = id;
            evidence.handoff_payload_hash = *hash;
            evidence.kind = OrchestrationKind::drain_begin;
            evidence.handoff_payload_base64 = begin.handoff_payload_base64;
            evidence.handoff_mac = begin.handoff_mac;
            evidence.retirement_id = retirement;
            begin.mac = sign_orchestration(evidence, key).value();
            // Round-trip signed Begin through the production packet processor before admission.
            netpacket::NetDataWriter begin_frame;
            ASSERT_TRUE(netpacket::NetPacketProcessor::write(begin_frame, begin));
            netpacket::NetPacketProcessor reader;
            std::optional<Drain::Begin> decoded_begin;
            reader.subscribe<Drain::Begin>([&](const auto &packet) { decoded_begin = packet; });
            netpacket::NetDataReader begin_bytes(begin_frame.bytes());
            ASSERT_EQ(reader.read_all_packets(begin_bytes), netpacket::ReadResult::ok);
            ASSERT_TRUE(decoded_begin);
            EXPECT_EQ(decoded_begin->transfer_id, begin.transfer_id);
            EXPECT_EQ(decoded_begin->retirement_id, retirement);
            ASSERT_EQ(handoff_hash(decode_handoff_base64(decoded_begin->handoff_payload_base64).value()),
                      hash);
            begin = *decoded_begin;
            Drain drain(runtime, registry, key, 2);
            auto invalid = begin;
            invalid.retirement_id = handoff;
            EXPECT_FALSE(drain.begin(invalid, original));
            EXPECT_EQ(drain.count(), 0U);
            invalid = begin;
            invalid.handoff_payload_base64.assign(17000, 'A');
            EXPECT_FALSE(drain.begin(invalid, original));
            auto abort = transfer_packet<Drain::Abort>(id, *hash);
            OrchestrationRequest a;
            a.identity = id;
            a.handoff_payload_hash = *hash;
            a.kind = OrchestrationKind::drain_abort;
            abort.mac = sign_orchestration(a, key).value();
            std::optional<Drain::AbortAck> abort_ack;
            if (variant == Change::abort_transfer) {
                ASSERT_TRUE(runtime.post(j.placement_id, [](auto &) {}, {}));
                ASSERT_TRUE(drain.begin(begin, original));
                ASSERT_TRUE(drain.abort(abort, original, abort_ack));
                ASSERT_TRUE(abort_ack);
                auto stable = abort_ack->abort_receipt_id;
                ASSERT_TRUE(drain.abort(abort, original, abort_ack));
                ASSERT_EQ(abort_ack->abort_receipt_id, stable);
                auto queued = drain.dequeue();
                ASSERT_TRUE(queued);
                ASSERT_TRUE(drain.authorize_control(*queued, original));
                ASSERT_FALSE(drain.authorize_control(*queued, fresh));
                auto wrong = *abort_ack;
                wrong.abort_receipt_id = handoff;
                ASSERT_FALSE(drain.complete_abort_ack(wrong));
                ASSERT_EQ(drain.count(), 1U);
                ASSERT_TRUE(drain.complete_abort_ack(*abort_ack));
                ASSERT_EQ(drain.count(), 0U);
                return;
            }
            ASSERT_TRUE(drain.begin(begin, original));
            ASSERT_FALSE(drain.abort(abort, original, abort_ack));
            after_write(Phase::drain_intent);
            if(final_sequence){
                std::promise<std::int64_t> capture;
                auto captured=capture.get_future();
                ASSERT_TRUE(runtime.post(source.placement_id,[&](auto &s){capture.set_value(s.sidecar->checkpoint().current->outbox.last_issued_sequence);},{}));
                ASSERT_EQ(captured.wait_for(std::chrono::seconds(4)),std::future_status::ready);
                ASSERT_EQ(captured.get(),0);
            }
            ZoneLifecycleGatherPermit new_permit{source, handoff, 1, 1, "Gather", std::string(64, 'A'), 1};
            ASSERT_FALSE(runtime.reserve_operation(new_permit));
            live = false;
            coord.pump();
            drain.drain_main_loop();
            ASSERT_FALSE(drain.dequeue());
            ASSERT_FALSE(drain.begin(invalid, fresh));
            ASSERT_TRUE(drain.begin(begin, fresh));
            ASSERT_TRUE(drain.begin(begin, fresh));
            auto wait = [&](auto test) {
                auto end = std::chrono::steady_clock::now() + std::chrono::seconds(5);
                do {
                    coord.pump();
                    drain.drain_main_loop();
                    if (test())
                        return true;
                    std::this_thread::yield();
                } while (std::chrono::steady_clock::now() < end);
                return false;
            };
            if (variant == Change::consecutive_visit) {
                ASSERT_TRUE(wait([&] {
                    auto view = runtime.current(source.placement_id);
                    return view && view->authority.current->phase == Phase::draining;
                }));
                EXPECT_EQ(runtime.current(source.placement_id)->authority.current->outbox.last_issued_sequence, 1);
            }
            std::optional<Drain::Outbound> out;
            ASSERT_TRUE(wait([&] {
                out = drain.dequeue();
                return bool(out);
            }));
            ASSERT_TRUE(std::holds_alternative<Drain::Ready>(*out));
            auto ready_packet = std::get<Drain::Ready>(*out);
            ASSERT_EQ(ready_packet.final_event_sequence,final_sequence);
            ASSERT_TRUE(drain.authorize_control(*out, fresh));
            ASSERT_FALSE(drain.authorize_control(*out, original));
            ASSERT_TRUE(drain.begin(begin, fresh));
            out = drain.dequeue();
            ASSERT_TRUE(out);
            ASSERT_EQ(std::get<Drain::Ready>(*out).mac, ready_packet.mac);
            auto req = outbox_packet<SourceRetirementCoordinator::Request>(source);
            req.retirement_id = retirement;
            req.retirement_reason = "Switch";
            req.final_event_sequence=final_sequence;
            std::string resolved;
            ASSERT_TRUE(drain.resolve_switch_retirement(req, resolved));
            ASSERT_EQ(resolved, transfer);
            if (transferred) {
                ASSERT_EQ(req.transfer_id, j.transfer_id);
                auto wrong = req;
                wrong.transfer_id = transfer;
                EXPECT_FALSE(drain.resolve_switch_retirement(wrong, resolved));
            }
            if (auto root = std::getenv("ZONE_SWITCH_REFERENCE_OUTPUT")) {
                auto target = std::filesystem::path(root);
                for (auto &file : std::filesystem::directory_iterator(directory))
                    if (file.path().extension() == ".outbox" || file.path().extension() == ".lifecycle")
                        std::filesystem::copy_file(file.path(), target / file.path().filename());
                netpacket::NetDataWriter frame;
                ASSERT_TRUE(netpacket::NetPacketProcessor::write(frame, ready_packet));
                std::ofstream bytes(target / "ready.bin", std::ios::binary);
                auto data = frame.bytes();
                bytes.write(reinterpret_cast<const char *>(data.data()),
                            static_cast<std::streamsize>(data.size()));
                ASSERT_TRUE(bytes.good());
            }
            PlacementGatherPermitRegistry gather(runtime, registry, 2, [] { return 100LL; });
            PlacementSourceRetirementCoordinator retire(runtime, registry, gather, nullptr, 2);
            std::optional<SourceRetirementCoordinator::Receipt> receipt2;
            bool replay = false;
            ASSERT_TRUE(retire.request(req, fresh, receipt2, replay));
            ASSERT_FALSE(receipt2);
            SourceRetirementCoordinator::Claim claim;
            auto get_claim = [&] {
                retire.drain_main_loop();
                claim = retire.claim_local_retirement();
                return bool(claim);
            };
            ASSERT_TRUE(wait(get_claim));
            ASSERT_TRUE(claim->requires_local_leave);
            ASSERT_FALSE(retire.complete_local_retirement(claim, receipt2));
            ASSERT_TRUE(wait(get_claim));
            ASSERT_FALSE(claim->requires_local_leave);
            ASSERT_TRUE(retire.complete_local_retirement(claim, receipt2));
            ASSERT_TRUE(receipt2);
            auto confirm = outbox_packet<SourceRetirementCoordinator::Confirm>(source);
            confirm.retirement_id = retirement;
            confirm.retirement_reason = "Switch";
            confirm.final_event_sequence=final_sequence;
            confirm.receipt_id = receipt2->receipt_id;
            ASSERT_FALSE(retire.confirm(confirm, fresh));
            ASSERT_TRUE(wait([&] {
                retire.drain_main_loop();
                return retire.confirm(confirm, fresh);
            }));
            ASSERT_TRUE(retire.request(req, fresh, receipt2, replay));
            ASSERT_TRUE(replay);
            std::optional<Drain::Applied> applied;
            ASSERT_TRUE(drain.apply_retirement(confirm, fresh, applied));
            ASSERT_TRUE(applied);
            netpacket::NetDataWriter applied_frame;
            ASSERT_TRUE(netpacket::NetPacketProcessor::write(applied_frame, *applied));
            std::optional<Drain::Applied> decoded_applied;
            reader.subscribe<Drain::Applied>([&](const auto &packet) { decoded_applied = packet; });
            netpacket::NetDataReader applied_bytes(applied_frame.bytes());
            ASSERT_EQ(reader.read_all_packets(applied_bytes), netpacket::ReadResult::ok);
            ASSERT_TRUE(decoded_applied);
            EXPECT_EQ(decoded_applied->applied_id, applied->applied_id);
            auto signed_applied = a;
            signed_applied.kind = OrchestrationKind::retirement_applied;
            signed_applied.applied_id = decoded_applied->applied_id;
            signed_applied.source_retire_receipt_id = decoded_applied->source_retire_receipt_id;
            signed_applied.retirement_id = decoded_applied->retirement_id;
            signed_applied.final_event_sequence = decoded_applied->final_event_sequence;
            EXPECT_EQ(sign_orchestration(signed_applied, key), decoded_applied->mac);
            std::optional<Drain::Applied> duplicate;
            ASSERT_TRUE(drain.apply_retirement(confirm, fresh, duplicate));
            EXPECT_EQ(duplicate->applied_id, applied->applied_id);
            auto next_peer = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
            EXPECT_FALSE(drain.authorize_control(*applied, next_peer));
            fresh_live = false;
            ASSERT_TRUE(drain.apply_retirement(confirm, next_peer, duplicate));
            EXPECT_EQ(duplicate->applied_id, applied->applied_id);
            EXPECT_FALSE(drain.authorize_control(*applied, fresh));
            EXPECT_TRUE(drain.authorize_control(*applied, next_peer));
            auto other_confirm = confirm;
            other_confirm.receipt_id = handoff;
            EXPECT_FALSE(drain.apply_retirement(other_confirm, next_peer, duplicate));
            auto ack = transfer_packet<Drain::AppliedReceipt>(id, *hash);
            ack.retirement_id = retirement;
            ack.source_retire_receipt_id = confirm.receipt_id;
            ack.applied_id = applied->applied_id;
            a.kind = OrchestrationKind::retirement_applied_receipt;
            a.retirement_id = retirement;
            a.final_event_sequence = ack.final_event_sequence=final_sequence;
            a.source_retire_receipt_id = confirm.receipt_id;
            a.applied_id = ack.applied_id;
            ack.mac = sign_orchestration(a, key).value();
            ASSERT_FALSE(drain.complete_applied_receipt(ack, original));
            auto wrong = ack;
            wrong.applied_id = handoff;
            ASSERT_FALSE(drain.complete_applied_receipt(wrong, next_peer));
            ASSERT_EQ(drain.count(), 1U);
            ASSERT_TRUE(drain.complete_applied_receipt(ack, next_peer));
            ASSERT_EQ(drain.count(), 0U);
            return;
        }
        if (GetParam() == Change::same) {
            if (auto output = std::getenv("ZONE_ADMISSION_REFERENCE_OUTPUT")) {
                auto target = std::filesystem::path(output);
                for (auto &f : std::filesystem::directory_iterator(directory)) {
                    if (f.path().extension() == ".outbox" || f.path().extension() == ".lifecycle")
                        std::filesystem::copy_file(f.path(), target / f.path().filename());
                }
                std::ofstream trace(target / "trace");
                trace << ready->outcome << "\n"
                      << final.admission_attempt_id << "\n"
                      << (receipt->admission_attempt_id == final.admission_attempt_id ? "duplicate"
                                                                                      : "no duplicate")
                      << "\n";
                ASSERT_TRUE(trace.good());
            }
        }
        if (variant >= Change::retire_metadata || GetParam() == Change::same || maintenance) {
            PlacementNormalCloseCoordinator close(runtime, registry, 2);
            auto begin = join_fields<progress_wire::ZoneNormalCloseBegin2Packet>();
            begin.retirement_id = "00000000-0000-4000-8000-000000000022";
            std::optional<PlacementNormalCloseCoordinator::Ready> proof;
            ASSERT_TRUE(close.begin(begin, original, proof));
            ASSERT_FALSE(proof);
            ASSERT_FALSE(close.begin(begin, fresh, proof));
            auto retirement = join_fields<progress_wire::ZoneSourceRetire2Packet>();
            retirement.retirement_id = begin.retirement_id;
            retirement.retirement_reason = "Close";
            EXPECT_FALSE(close.allows_source_retirement(retirement));
            auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
            while (!proof && std::chrono::steady_clock::now() < deadline) {
                coord.pump();
                close.drain_main_loop();
                proof = close.dequeue_ready();
                std::this_thread::sleep_for(std::chrono::milliseconds(1));
            }
            ASSERT_TRUE(proof);
            EXPECT_EQ(proof->final_event_sequence, 0);
            ASSERT_TRUE(close.begin(begin, original, proof));
            ASSERT_TRUE(proof);
            if (variant == Change::retire_coordinator) {
                PlacementGatherPermitRegistry gather(runtime, registry, 2, [] { return 100LL; });
                PlacementSourceRetirementCoordinator source(runtime, registry, gather, nullptr, 2);
                std::optional<SourceRetirementCoordinator::Receipt> delivered;
                bool replay{}, permit_ok{}, sender_ok{};
                int permit_calls{}, sender_calls{};
                source.retire_permits_for_tests = [&](auto &) {
                    ++permit_calls;
                    return permit_ok;
                };
                source.retire_sender_for_tests = [&](auto &) {
                    ++sender_calls;
                    return sender_ok;
                };
                auto wait_until = [&](auto predicate) {
                    auto until = std::chrono::steady_clock::now() + std::chrono::seconds(5);
                    do {
                        coord.pump();
                        source.drain_main_loop();
                        if (predicate())
                            return true;
                        std::this_thread::yield();
                    } while (std::chrono::steady_clock::now() < until);
                    return false;
                };
                auto bad = retirement;
                bad.final_event_sequence++;
                ASSERT_FALSE(source.request(bad, original, delivered, replay));
                ASSERT_TRUE(source.request(retirement, original, delivered, replay));
                ASSERT_FALSE(delivered);
                ASSERT_FALSE(source.request(retirement, fresh, delivered, replay));
                ASSERT_TRUE(close.notify_source_retirement_accepted(retirement));
                ASSERT_TRUE(wait_until([&] { return permit_calls > 0; }));
                ASSERT_EQ(sender_calls, 0);
                ASSERT_TRUE(registry.session(j.session_id));
                permit_ok = true;
                ASSERT_TRUE(wait_until([&] { return sender_calls > 0; }));
                ASSERT_FALSE(source.claim_local_retirement());
                ASSERT_TRUE(registry.session(j.session_id));
                sender_ok = true;
                SourceRetirementCoordinator::Claim claim;
                ASSERT_TRUE(wait_until([&] {
                    claim = source.claim_local_retirement();
                    return bool(claim);
                }));
                ASSERT_FALSE(registry.session(j.session_id));
                ASSERT_TRUE(claim->requires_local_leave);
                ASSERT_TRUE(source.abort_local_retirement(claim));
                auto next = source.claim_local_retirement();
                ASSERT_TRUE(next);
                ASSERT_NE(claim, next);
                ASSERT_FALSE(source.complete_local_retirement(claim, delivered));
                ASSERT_FALSE(source.complete_local_retirement(next, delivered));
                ASSERT_FALSE(delivered);
                ASSERT_TRUE(wait_until([&] {
                    claim = source.claim_local_retirement();
                    return bool(claim);
                }));
                ASSERT_FALSE(claim->requires_local_leave);
                ASSERT_TRUE(source.complete_local_retirement(claim, delivered));
                ASSERT_TRUE(delivered);
                auto confirm = join_fields<SourceRetirementCoordinator::Confirm>();
                confirm.retirement_id = retirement.retirement_id;
                confirm.retirement_reason = "Close";
                confirm.receipt_id = delivered->receipt_id;
                ASSERT_TRUE(source.request(retirement, original, delivered, replay));
                ASSERT_TRUE(delivered);
                ASSERT_EQ(delivered->receipt_id, confirm.receipt_id);
                std::optional<SourceRetirementCoordinator::Applied> applied;
                auto other = confirm;
                other.receipt_id = j.placement_id;
                ASSERT_FALSE(source.apply_normal_retirement(other, original, applied));
                ASSERT_FALSE(source.apply_normal_retirement(confirm, fresh, applied));
                ASSERT_FALSE(source.apply_normal_retirement(confirm, original, applied));
                ASSERT_FALSE(applied);
                ASSERT_TRUE(
                    wait_until([&] { return source.apply_normal_retirement(confirm, original, applied); }));
                ASSERT_TRUE(applied);
                ASSERT_TRUE(source.current_normal_applied_confirm(confirm, original));
                ASSERT_TRUE(source.authorize_normal_applied(*applied, original));
                bool rebound{};
                ASSERT_FALSE(source.rebind_normal_applied(j.placement_id, fresh, rebound));
                live = false;
                ASSERT_TRUE(source.rebind_normal_applied(j.placement_id, fresh, rebound));
                ASSERT_TRUE(rebound);
                auto ack = join_fields<SourceRetirementCoordinator::AppliedReceipt>();
                ack.retirement_id = retirement.retirement_id;
                ack.retirement_reason = "Close";
                ack.source_retire_receipt_id = confirm.receipt_id;
                ack.applied_id = applied->applied_id;
                ASSERT_FALSE(source.complete_normal_applied_receipt(ack, original));
                auto invalid_ack = ack;
                invalid_ack.applied_id = confirm.receipt_id;
                ASSERT_FALSE(source.complete_normal_applied_receipt(invalid_ack, fresh));
                ASSERT_TRUE(source.complete_normal_applied_receipt(ack, fresh));
                ASSERT_EQ(source.obligation_count_for_tests(), 0U);
                if (auto root = std::getenv("ZONE_RETIREMENT_REFERENCE_OUTPUT")) {
                    const auto target = std::filesystem::path(root);
                    for (const auto &file : std::filesystem::directory_iterator(directory)) {
                        auto suffix = file.path().extension();
                        if (suffix == ".outbox" || suffix == ".lifecycle")
                            std::filesystem::copy_file(file.path(), target / file.path().filename());
                    }
                    std::ofstream receipt_file(target / "receipt");
                    receipt_file << confirm.receipt_id;
                    ASSERT_TRUE(receipt_file.good());
                }
                return;
            }
            if (variant == Change::retire_metadata) {

                auto tuple = outbox_tuple(begin);
                PlacementOutboxRuntime::Receipt stable{begin.retirement_id,
                                                       gameshared::ZoneLifecycleReceiptReason::close, 0,
                                                       "10000000-0000-4000-8000-000000000001"};
                auto wrong = stable;
                wrong.final_sequence++;
                auto wait = [&](auto pred) {
                    auto end = std::chrono::steady_clock::now() + std::chrono::seconds(4);
                    while (!pred() && std::chrono::steady_clock::now() < end) {
                        runtime.pump();
                        std::this_thread::yield();
                    }
                    return pred();
                };
                ASSERT_FALSE(runtime.advance_retirement(tuple, wrong, Phase::lifecycle_intent,
                                                        Phase::lifecycle_recorded, {}));
                for (auto pair : {std::pair{Phase::lifecycle_intent, Phase::lifecycle_recorded},
                                  std::pair{Phase::lifecycle_recorded, Phase::retirement_accepted}}) {
                    bool completed = false;
                    ASSERT_TRUE(runtime.advance_retirement(tuple, stable, pair.first, pair.second,
                                                           [&](const auto &v) { completed = v.success; }));
                    ASSERT_TRUE(wait([&] { return completed; }));
                }
                ASSERT_TRUE(close.notify_source_retirement_accepted(retirement));
                std::string digest = outbox_digest({tuple.zone_id, tuple.zone_generation, tuple.user_id,
                                                    tuple.session_epoch, tuple.placement_id});
                EXPECT_ANY_THROW({ OutboxJournalFiles files(directory, digest, false); });
                PlacementOutboxRuntime::Metadata handle;
                ASSERT_TRUE(runtime.detach_retirement(tuple, stable, [&](auto h) { handle = std::move(h); }));
                EXPECT_FALSE(runtime.current(tuple.placement_id));
                ASSERT_TRUE(wait([&] { return bool(handle); }));
                ASSERT_EQ(runtime.count(), 0U);
                {
                    OutboxJournalFiles files(directory, digest, false);
                }
                ASSERT_EQ(runtime.retired_authority(handle)->phase, Phase::retirement_accepted);
                auto invalid = stable;
                invalid.receipt_id = "invalid";
                EXPECT_FALSE(runtime.persist_retired(handle, tuple, invalid, Phase::retirement_accepted,
                                                     Phase::receipt_ready, {}));
                now += std::chrono::seconds(5);
                runtime.pump();
                ASSERT_TRUE(wait([&] { return captures.load() == 1; }));
                for (auto pair : {std::pair{Phase::retirement_accepted, Phase::receipt_ready},
                                  std::pair{Phase::receipt_ready, Phase::confirmed}}) {
                    bool queued = false, completed = false;
                    ASSERT_TRUE(wait([&] {
                        if (!queued)
                            queued = runtime.persist_retired(handle, tuple, stable, pair.first, pair.second,
                                                             [&](const auto &v) { completed = v.success; });
                        return completed;
                    }));
                    auto record = runtime.retired_authority(handle);
                    ASSERT_TRUE(record);
                    EXPECT_EQ(record->phase, pair.second);
                    EXPECT_EQ(record->receipt, stable);
                }
                runtime.release_retired(handle);
                runtime.release_retired(handle);
                EXPECT_FALSE(runtime.retired_authority(handle));
                EXPECT_FALSE(runtime.persist_retired(handle, tuple, stable, Phase::receipt_ready,
                                                     Phase::confirmed, {}));
                now += std::chrono::seconds(6);
                runtime.pump();
                EXPECT_EQ(captures.load(), 1);
                return;
            }
            if (maintenance) {
                std::promise<void> release;
                auto signal = release.get_future().share();
                ASSERT_TRUE(runtime.post(j.placement_id, [signal](auto &) { signal.wait(); }, {}));
                now += std::chrono::seconds(5);
                for (int n = 0; n < 20; ++n)
                    runtime.pump();

                if (variant == Change::peer_loss || variant == Change::rebound) {
                    live = false;
                    runtime.pump();
                    if (variant == Change::rebound) {
                        EXPECT_TRUE(close.begin(begin, fresh, proof));
                    }
                }
                if (variant == Change::cancel_refresh)
                    close.dispose();
                if (variant == Change::lease_loss)
                    lease_current = false;
                if (variant == Change::shutdown_refresh)
                    runtime.request_stop();
                release.set_value();
                if (variant == Change::shutdown_refresh) {
                    const auto shutdown_deadline = std::chrono::steady_clock::now() + std::chrono::seconds(3);
                    while (!runtime.stopped() && std::chrono::steady_clock::now() < shutdown_deadline) {
                        runtime.pump();
                        std::this_thread::yield();
                    }
                    ASSERT_TRUE(runtime.stopped());
                } else {
                    after_write(Phase::lifecycle_intent);
                    runtime.pump();
                }
                bool attempted = variant == Change::refresh || variant == Change::short_proof;
                EXPECT_EQ(captures.load(), attempted ? 1 : 0);
                if (variant == Change::shutdown_refresh)
                    return;
                now += std::chrono::seconds(5);
                runtime.pump();
                after_write(Phase::lifecycle_intent);
                runtime.pump();
                int expected = variant == Change::refresh
                                   ? 2
                                   : (variant == Change::short_proof || variant == Change::rebound ? 1 : 0);
                EXPECT_EQ(captures.load(), expected);
                close.dispose();
                return;
            }
            ++retirement.final_event_sequence;
            EXPECT_FALSE(close.notify_source_retirement_accepted(retirement));
            --retirement.final_event_sequence;
            ASSERT_TRUE(close.notify_source_retirement_accepted(retirement));
            EXPECT_FALSE(close.has_placement(begin.placement_id));
            if (auto output = std::getenv("ZONE_ADMISSION_REFERENCE_OUTPUT")) {
                for (auto &f : std::filesystem::directory_iterator(directory)) {
                    if (f.path().extension() == ".outbox" || f.path().extension() == ".lifecycle")
                        std::filesystem::copy_file(f.path(), std::filesystem::path(output) /
                                                                 ("closed-" + f.path().filename().string()));
                }
            }
        }
        if (GetParam() == Change::gather) {
            PlacementGatherPermitRegistry gather(runtime, registry, 2, [] { return 100LL; });
            auto request = join_fields<GatherPermitRegistry::Request>();
            request.permit_id = "00000000-0000-4000-8000-000000000033";
            request.command_epoch = 1;
            request.sequence = 1;
            request.operation = "Gather";
            request.command_input_hash = std::string(64, 'A');
            request.frozen_request_byte_count = 32768;
            request.node_id = "node";
            request.transfer_generation = 1;
            auto release = join_fields<GatherPermitRegistry::Release>();
            release.permit_id = request.permit_id;
            release.operation = request.operation;
            release.command_epoch = request.command_epoch;
            release.sequence = request.sequence;
            release.command_input_hash = request.command_input_hash;
            release.frozen_request_byte_count = request.frozen_request_byte_count;
            std::optional<GatherPermitRegistry::Grant> grant;
            ASSERT_TRUE(gather.request(request, original, grant));
            EXPECT_FALSE(grant);
            ASSERT_TRUE(gather.request(request, original, grant));
            EXPECT_FALSE(grant);
            auto conflicting = request;
            conflicting.node_id = "second";
            EXPECT_FALSE(gather.request(conflicting, original, grant));
            auto wait_control = [&] {
                auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
                while (std::chrono::steady_clock::now() < deadline) {
                    coord.pump();
                    gather.drain_main_loop();
                    if (gather.pending_outbound_count_for_drain())
                        return true;
                    std::this_thread::sleep_for(std::chrono::milliseconds(1));
                }
                return false;
            };
            ASSERT_TRUE(wait_control());
            std::function<void(bool)> finish;
            auto first = gather.dequeue_outbound(finish);
            ASSERT_TRUE(first && finish);
            ASSERT_TRUE(std::holds_alternative<GatherPermitRegistry::Grant>(*first));
            finish(false);
            EXPECT_EQ(gather.pending_outbound_count_for_drain(), 1U);
            auto second = gather.dequeue_outbound(finish);
            ASSERT_TRUE(second && finish);
            finish(true);
            ASSERT_TRUE(gather.request(request, original, grant));
            ASSERT_TRUE(grant);
            std::optional<GatherPermitRegistry::Receipt> receipt2;
            ASSERT_TRUE(gather.release(release, original, receipt2));
            EXPECT_FALSE(receipt2);
            ASSERT_TRUE(wait_control());
            auto third = gather.dequeue_outbound(finish);
            ASSERT_TRUE(third && finish);
            ASSERT_TRUE(std::holds_alternative<GatherPermitRegistry::Receipt>(*third));
            finish(true);
            EXPECT_EQ(gather.active_count_for_tests(), 0U);
            ASSERT_TRUE(gather.release(release, original, receipt2));
            EXPECT_TRUE(receipt2);
            EXPECT_FALSE(gather.request(request, original, grant));
            if (auto output = std::getenv("ZONE_ADMISSION_REFERENCE_OUTPUT")) {
                for (auto &f : std::filesystem::directory_iterator(directory)) {
                    if (f.path().extension() == ".outbox" || f.path().extension() == ".lifecycle")
                        std::filesystem::copy_file(f.path(), std::filesystem::path(output) /
                                                                 ("gather-" + f.path().filename().string()));
                }
            }
        }
        EXPECT_FALSE(coord.dequeue_activation());
    }
}
TEST(OutboxRuntimeHostTest, RecoveryBarrierAndUniqueShutdownSnapshot) {
    struct Recovery : LifecycleRecoveryTransportCoordinator {
        RecoveryBarrier state{RecoveryBarrier::discovering};
        RecoveryBarrier barrier() const override { return state; }
    } recovery;
    PlacementOutboxRuntime runtime(std::filesystem::temp_directory_path(), {2, 32768, 100, 65536}, 2, 8,
                                   [](const OutboxIdentity &) -> JournalAuthority {
                                       throw std::logic_error("unexpected lease acquisition");
                                   });
    OutboxLifecycleRegistry registry(2);
    DurableAdmissionCoordinator admission(runtime, registry, 2, std::string(32, 'k'),
                                          gameshared::TransferSkillCatalogSnapshot::create({}).value(),
                                          [] { return 100LL; });
    OutboxRuntimeHost::Coordinators components{};
    components.admission = &admission;
    components.recovery = &recovery;
    OutboxRuntimeHost host(runtime, registry, components);
    auto join = join_fields<AdmissionCoordinator::Join>();
    auto tuple = outbox_tuple(join);
    EXPECT_FALSE(admission.try_begin(join));
    recovery.state = RecoveryBarrier::open;
    EXPECT_TRUE(admission.ordinary_admission_open());
    auto peer = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    ASSERT_EQ(registry.adopt({tuple, gameshared::lifecycle_placement_identity(tuple)}, peer),
              LifecycleAdoption::adopted);
    host.request_shutdown();
    EXPECT_FALSE(admission.ordinary_admission_open());
    EXPECT_EQ(host.retained_during_shutdown(tuple.session_id), tuple);
    EXPECT_EQ(registry.count(), 0U);
    auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(2);
    while (!host.shutdown_completed() && std::chrono::steady_clock::now() < deadline) {
        host.drain_completions();
        std::this_thread::yield();
    }
    EXPECT_TRUE(host.shutdown_completed());
    EXPECT_FALSE(host.retained_during_shutdown(tuple.session_id));
}
TEST(OutboxRuntimeHostTest, DisposeAdmissionInvalidatesUndeliveredWorkAndDetachesBeforeShutdown) {
    char root[] = "/tmp/admission-dispose-XXXXXX";
    ASSERT_NE(mkdtemp(root), nullptr);
    struct Cleanup {
        std::filesystem::path root;
        ~Cleanup() { std::filesystem::remove_all(root); }
    } cleanup{root};
    PlacementOutboxRuntime runtime(root, {2, 32768, 100, 65536}, 2, 8, [](auto identity) {
        return JournalAuthority{
            [] { return true; },
            {},
            LeaseMode::active,
            [] { return true; },
            [identity](auto) { return LeaseProof{identity, LeaseMode::active, "h", "r", 7, 30000}; }};
    });
    OutboxLifecycleRegistry registry(2);
    int before_calls = 0;
    DurableAdmissionCoordinator admission(runtime, registry, 2, std::string(32, 'k'),
                                          gameshared::TransferSkillCatalogSnapshot::create({}).value(), [&] {
                                              ++before_calls;
                                              return 100;
                                          });
    OutboxRuntimeHost::Coordinators components{};
    components.admission = &admission;
    OutboxRuntimeHost host(runtime, registry, components);
    auto join = join_fields<AdmissionCoordinator::Join>();
    ASSERT_TRUE(admission.try_begin(join));
    auto flushed = std::make_shared<std::promise<void>>();
    auto signal = flushed->get_future();
    ASSERT_TRUE(runtime.post(join.placement_id, [flushed](auto &) { flushed->set_value(); }, {}));
    ASSERT_EQ(signal.wait_for(std::chrono::seconds(5)), std::future_status::ready);
    auto active = outbox_tuple(join);
    active.session_id = "retained";
    active.admission_attempt_id = "20000000-0000-4000-8000-000000000001";
    auto peer = std::make_shared<TrustedOutboxConnection>([](auto) { return true; });
    ASSERT_EQ(registry.adopt({active, gameshared::lifecycle_placement_identity(active)}, peer),
              LifecycleAdoption::adopted);
    ASSERT_EQ(admission.pending_admission_count(), 1U);
    AdmissionCoordinator &endpoint = admission;
    endpoint.dispose();
    endpoint.dispose();
    auto at_detach = before_calls;
    host.drain_completions();
    EXPECT_EQ(before_calls, at_detach);
    EXPECT_TRUE(runtime.accepting());
    EXPECT_FALSE(admission.ordinary_admission_open());
    EXPECT_FALSE(admission.try_begin(join));
    EXPECT_FALSE(admission.mark_initial_admission_event_path_opened(join));
    EXPECT_EQ(admission.reserved_count(), 0U);
    EXPECT_EQ(admission.pending_admission_count(), 0U);
    EXPECT_EQ(admission.pending_gameplay_activation_count(), 0U);
    EXPECT_FALSE(admission.dequeue_result());
    EXPECT_FALSE(admission.dequeue_activation());
    EXPECT_FALSE(admission.cleanup_proof());
    auto committed = outbox_packet<AdmissionCoordinator::Committed>(active);
    std::optional<AdmissionCoordinator::Receipt> replay;
    EXPECT_FALSE(admission.commit(committed, peer, replay));
    EXPECT_FALSE(replay);
    EXPECT_FALSE(admission.active_lifecycle_snapshot(committed));
    EXPECT_FALSE(admission.can_accept_lifecycle_event(outbox_packet<AdmissionCoordinator::Join>(active)));
    EXPECT_EQ(admission.active_lifecycle_count(), 1U);
    auto ack = outbox_packet<netpacket::packets::ZoneInitialAdmissionCleanupAck2Packet>(active);
    ack.receipt_id = active.admission_attempt_id;
    EXPECT_FALSE(admission.acknowledge(ack));
    host.request_shutdown();
    EXPECT_EQ(host.retained_during_shutdown(active.session_id), active);
}
INSTANTIATE_TEST_SUITE_P(Incarnation, DurableAdmissionConnection,
                         testing::Values(Change::same, Change::disconnected, Change::reconnect,
                                         Change::rebind, Change::gather, Change::refresh, Change::peer_loss,
                                         Change::cancel_refresh, Change::lease_loss, Change::shutdown_refresh,
                                         Change::short_proof, Change::rebound, Change::retire_metadata,
                                         Change::retire_coordinator, Change::switch_retirement,
                                         Change::abort_transfer,Change::switch_after_visit, Change::consecutive_switch, Change::consecutive_visit, Change::transfer_close));
} // namespace
} // namespace seamless::zone
