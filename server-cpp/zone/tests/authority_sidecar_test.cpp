#include <cstdlib>
#include <fstream>
#include <gtest/gtest.h>
#include <seamless/zone/authority_sidecar.hpp>
namespace {
using namespace seamless::zone;
using namespace seamless::gameshared;
class ZoneLifecycleAuthoritySidecarTest : public testing::Test {
  protected:
    void SetUp() override {
        char d[] = "/tmp/zone-authority-XXXXXX";
        ASSERT_NE(mkdtemp(d), nullptr);
        root = d;
        ready.original_c2 = {
            2,       "session", id.user,       guid, 3,         4, guid, "gateway", 5, id.placement,
            id.zone, "trial",   id.generation, guid, "Initial", ""};
        ready.original_lease.identity = ready.outbox.identity = lifecycle_placement_identity(ready.original_c2);
        ready.generation = 1;
        ready.original_lease.fencing_token = 7;
        ready.role = ZoneLifecycleAuthorityRole::main;
        ready.phase = ZoneLifecycleAuthorityPhase::ready_authorized;
        ready.permit_phase = ZoneLifecyclePermitPhase::none;
        ready.operation_intent = ZoneLifecycleOperationIntent::none;
        ready.recovery_action = ZoneLifecycleRecoveryAction::none;
        ready.original_lease.mode = ZoneLifecycleLeaseMode::active;
        ready.outbox.seal_state = ZoneLifecycleOutboxSealState::never_opened;
        ready.outbox.final_sequence = -1;
    }
    void TearDown() override { std::filesystem::remove_all(root); }
    auto proof() {
        return [this] { return LeaseProof{id, LeaseMode::active, "holder", "request", valid ? 7 : 0, 0}; };
    }
    std::string encoded(const AuthorityRecord &v) { return encode_authority(v, id); }
    AuthorityRecord decoded(const AuthorityRecord &v) { return decode_authority(encoded(v), id); }
    auto file() { return root / (outbox_digest(id) + ".lifecycle"); }
    std::string contents() {
        std::ifstream s(file(), std::ios::binary);
        return {std::istreambuf_iterator<char>(s), {}};
    }
    const std::string guid = "01234567-89ab-4cde-8123-0123456789ab";
    OutboxIdentity id{"11111111111141118111111111111111", 1, "試験", 3, guid};
    AuthorityRecord ready;
    bool valid = true;
    std::filesystem::path root;
};
TEST_F(ZoneLifecycleAuthoritySidecarTest, PreservesNFormatAndCheckpoint) {
    AuthoritySidecar side(root, id, proof(), true);
    auto commit = ready;
    commit.generation = 2;
    commit.phase = ZoneLifecycleAuthorityPhase::commit_intent;
    commit.outbox.seal_state = ZoneLifecycleOutboxSealState::open;
    auto first = encoded(ready), second = encoded(commit);
    side.persist(first);
    side.persist(second);
    auto check = inspect_authority(contents(), id);
    ASSERT_TRUE(check.current && check.previous);
    EXPECT_EQ(check.current->bytes, second);
    EXPECT_EQ(check.previous->bytes, first);
    EXPECT_EQ(check.current->original_c2.zone_id, id.zone);
    EXPECT_NE(check.current->bytes, check.previous->bytes);
    EXPECT_TRUE(check.proves(1, first, journal_sha256(first)));
    EXPECT_TRUE(check.proves(2, second, journal_sha256(second)));
    EXPECT_FALSE(check.proves(2, first, journal_sha256(first)));
    EXPECT_THROW(side.persist(first), std::invalid_argument);
    EXPECT_THROW(side.persist(second), std::invalid_argument);
}
TEST_F(ZoneLifecycleAuthoritySidecarTest, MissingInvalidInitialAndDiskCapacity) {
    EXPECT_THROW(AuthoritySidecar(root, id, proof(), false), std::system_error);
    EXPECT_THROW(AuthoritySidecar(root, id, proof(), true, 2, 29130), std::invalid_argument);
    AuthoritySidecar side(root, id, proof(), true);
    auto wrong = ready;
    wrong.phase = ZoneLifecycleAuthorityPhase::commit_intent;
    EXPECT_THROW(side.persist(encoded(wrong)), std::invalid_argument);
    EXPECT_FALSE(std::filesystem::exists(file()));
    wrong = ready;
    wrong.original_lease.fencing_token++;
    EXPECT_THROW(side.persist(encoded(wrong)), std::invalid_argument);
    EXPECT_FALSE(std::filesystem::exists(file()));
    EXPECT_EQ(inspect_authority("", id).status, AuthorityLoad::recovery_required);
    EXPECT_EQ(inspect_authority("x", id).status, AuthorityLoad::corrupt);
}
TEST_F(ZoneLifecycleAuthoritySidecarTest, WriterLockAndCorruptCommittedBody) {
    AuthoritySidecar side(root, id, proof(), true);
    side.persist(encoded(ready));
    EXPECT_THROW(AuthoritySidecar(root, id, proof(), false), std::system_error);
    auto data = contents();
    auto mismatch = id;
    ++mismatch.generation;
    EXPECT_EQ(inspect_authority(data, mismatch).status, AuthorityLoad::corrupt);
    data[65] ^= 1;
    EXPECT_EQ(inspect_authority(data, id).status, AuthorityLoad::corrupt);
    data[data.size() / 2 - 1] ^= 1;
    EXPECT_EQ(inspect_authority(data, id).status, AuthorityLoad::recovery_required);
}
TEST_F(ZoneLifecycleAuthoritySidecarTest, EqualGenerationRequiresIdenticalBody) {
    AuthoritySidecar side(root, id, proof(), true);
    side.persist(encoded(ready));
    auto bytes = contents();
    auto slot = bytes.substr(0, bytes.size() / 2);
    auto valid_copy = inspect_authority(slot + slot, id);
    EXPECT_EQ(valid_copy.status, AuthorityLoad::valid);
    EXPECT_FALSE(valid_copy.previous);
    auto other = root / "other";
    std::filesystem::create_directory(other);
    auto different = ready;
    different.original_c2.session_id = "else";
    AuthoritySidecar second(other, id, proof(), true);
    second.persist(encoded(different));
    std::ifstream in(other / file().filename(), std::ios::binary);
    std::string different_slot(slot.size(), 0);
    in.read(different_slot.data(), static_cast<std::streamsize>(slot.size()));
    EXPECT_EQ(inspect_authority(slot + different_slot, id).status, AuthorityLoad::corrupt);
}
TEST_F(ZoneLifecycleAuthoritySidecarTest, LifecycleAndSealedPhases) {
    auto previous = decoded(ready);
    for (int phase = 2; phase <= 9; ++phase) {
        auto next = previous;
        next.phase = static_cast<ZoneLifecycleAuthorityPhase>(phase);
        ++next.generation;
        next.outbox.seal_state = static_cast<ZoneLifecycleOutboxSealState>(phase >= 6 ? 3 : 2);
        if (phase >= 4) {
            next.operation_intent = ZoneLifecycleOperationIntent::close;
            next.correlations.retirement_id = guid;
        }
        if (phase >= 6)
            next.outbox.final_sequence = 0;
        next = decoded(next);
        EXPECT_TRUE(legal_descendant(previous, next)) << phase;
        EXPECT_FALSE(legal_descendant(next, previous));
        previous = next;
    }
    auto wrong = previous;
    wrong.outbox.seal_state = ZoneLifecycleOutboxSealState::open;
    wrong.outbox.final_sequence = -1;
    EXPECT_THROW(encoded(wrong), std::invalid_argument);
}
TEST_F(ZoneLifecycleAuthoritySidecarTest, LostLeaseAtEachDurableBoundary) {
    for (int b = 1; b <= 3; ++b) {
        auto dir = root / std::to_string(b);
        std::filesystem::create_directory(dir);
        valid = true;
        AuthoritySidecar side(dir, id, proof(), true);
        side.persist(encoded(ready));
        auto commit = ready;
        commit.phase = ZoneLifecycleAuthorityPhase::commit_intent;
        commit.generation = 2;
        EXPECT_THROW(side.persist(encoded(commit),
                                  [&](int i, bool synced) {
                                      if (i == b && synced)
                                          valid = false;
                                  }),
                     AuthorityPersistedButFenced);
        EXPECT_FALSE(side.checkpoint().current);
        valid = true;
        AuthoritySidecar recovered(dir, id, proof(), false);
        ASSERT_TRUE(recovered.checkpoint().current);
        EXPECT_EQ(recovered.checkpoint().current->generation, b == 3 ? 2 : 1);
    }
}
TEST_F(ZoneLifecycleAuthoritySidecarTest, OnlyTheCheckAfterTheCommitFlushAsksRemotely) {
    int cached = 0, remote = 0;
    bool remote_valid = true;
    auto local = [&] { ++cached; return proof()(); };
    auto fresh = [&] {
        ++remote;
        auto p = proof()();
        if (!remote_valid)
            p.token = 0;
        return p;
    };
    int synced = 0, remote_before_sync = -1;
    AuthoritySidecar side(root, id, local, true, 1, 29130, {}, fresh);
    side.persist(encoded(ready), [&](int i, bool flushed) {
        if (flushed && i == 3) {
            ++synced;
            remote_before_sync = remote;
        }
    });
    EXPECT_EQ(synced, 1);
    EXPECT_EQ(remote_before_sync, 0);
    EXPECT_EQ(remote, 1);
    EXPECT_EQ(cached, 7); // Constructor, the initial check, and five boundaries.
    auto commit = ready;
    commit.phase = ZoneLifecycleAuthorityPhase::commit_intent;
    commit.generation = 2;
    remote_valid = false; // The uncached answer refuses while the cached one is still good.
    EXPECT_THROW(side.persist(encoded(commit)), AuthorityPersistedButFenced);
    EXPECT_FALSE(side.checkpoint().current);
}
TEST_F(ZoneLifecycleAuthoritySidecarTest, GatherPermitTombstoneAndRecoveryRelease) {
    auto permit = [&](char id_byte, int seq) {
        auto permit_id = guid;
        permit_id[0] = id_byte;
        return ZoneLifecycleGatherPermit{ready.original_c2, permit_id, 7, seq, "Gather", std::string(64, 'A'), 12};
    };
    auto a = ready;
    a.phase = ZoneLifecycleAuthorityPhase::active;
    a.outbox.seal_state = ZoneLifecycleOutboxSealState::open;
    auto invalid_permit = a;
    invalid_permit.permit_phase = ZoneLifecyclePermitPhase::grant_intent;
    invalid_permit.latest_permit = permit('a', 1);
    invalid_permit.latest_permit->operation = "Inventory";
    EXPECT_THROW(encoded(invalid_permit), std::invalid_argument);
    auto prev = decoded(a);
    for (int phase = 2; phase <= 5; ++phase) {
        auto b = prev;
        b.permit_phase = static_cast<ZoneLifecyclePermitPhase>(phase);
        b.latest_permit = permit('a', 1);
        ++b.generation;
        b = decoded(b);
        EXPECT_TRUE(legal_descendant(prev, b));
        if (phase == 2) {
            auto skip = b;
            ++skip.generation;
            skip.permit_phase = ZoneLifecyclePermitPhase::release_intent;
            EXPECT_FALSE(legal_descendant(b, decoded(skip)));
            skip.recovery_action = ZoneLifecycleRecoveryAction::recovery_close;
            skip.operation_intent = ZoneLifecycleOperationIntent::close;
            skip.correlations.recovery_id = guid;
            skip.correlations.retirement_id = guid;
            EXPECT_TRUE(legal_descendant(b, decoded(skip)));
        }
        prev = b;
    }
    auto fresh = prev;
    ++fresh.generation;
    fresh.permit_phase = ZoneLifecyclePermitPhase::grant_intent;
    fresh.latest_permit = permit('b', 2);
    EXPECT_TRUE(legal_descendant(prev, decoded(fresh)));
    fresh.latest_permit = permit('a', 2);
    EXPECT_FALSE(legal_descendant(prev, decoded(fresh)));
    fresh.latest_permit = permit('b', 1);
    EXPECT_FALSE(legal_descendant(prev, decoded(fresh)));
}
TEST_F(ZoneLifecycleAuthoritySidecarTest, CancelPreparedToConfirmedAndNoRollback) {
    auto prev = decoded(ready);
    auto b = ready;
    b.recovery_action = ZoneLifecycleRecoveryAction::cancel_prepared;
    b.operation_intent = ZoneLifecycleOperationIntent::cancel_prepared;
    b.correlations.recovery_id = "61616161-6161-6161-6161-616161616161";
    for (int phase = 7; phase <= 11; ++phase) {
        ++b.generation;
        b.phase = static_cast<ZoneLifecycleAuthorityPhase>(phase);
        if (phase >= 10)
            b.receipt = ZoneLifecycleRetirementReceipt{b.correlations.recovery_id,
                                                       ZoneLifecycleReceiptReason::cancel_prepared, 0, guid};
        auto next = decoded(b);
        EXPECT_TRUE(legal_descendant(prev, next));
        prev = next;
    }
    b.phase = ZoneLifecycleAuthorityPhase::receipt_ready;
    ++b.generation;
    EXPECT_FALSE(legal_descendant(prev, decoded(b)));
    b.outbox.seal_state = ZoneLifecycleOutboxSealState::open;
    EXPECT_THROW(encoded(b), std::invalid_argument);
}
TEST_F(ZoneLifecycleAuthoritySidecarTest, TransferPreparedClearsExactIncomingOrIntroducesOutgoing) {
    using namespace seamless::gameshared;
    auto transfer = guid;
    auto src = ready.original_c2, dst = src;
    dst.placement_id = "11111111-1111-4111-8111-111111111111";
    dst.admission_purpose = "Transfer";
    dst.transfer_id = transfer;
    ZoneTransferHandoff h;
    h.source = src;
    h.destination = dst;
    h.transfer_id = transfer;
    h.handoff_id = guid;
    const std::string key(32, 'k');
    auto mac = sign_handoff(h, key).value();
    EXPECT_TRUE(verify_handoff(h, mac, key));
    EXPECT_FALSE(verify_handoff(h, std::string(64, 'b'), key));
    auto bytes = handoff_bytes(h).value();
    ZoneLifecycleSignedHandoff packed{bytes, mac};
    auto bind = [&](AuthorityRecord &r) {
        r.handoff = packed;
        r.correlations.transfer_id = transfer;
        r.correlations.handoff_id = guid;
        r.correlations.handoff_payload_hash = *handoff_hash(h);
    };
    auto outgoing = ready;
    outgoing.phase = ZoneLifecycleAuthorityPhase::active;
    outgoing.outbox.seal_state = ZoneLifecycleOutboxSealState::open;
    auto drain = outgoing;
    ++drain.generation;
    drain.phase = ZoneLifecycleAuthorityPhase::drain_intent;
    drain.operation_intent = ZoneLifecycleOperationIntent::switch_;
    drain.correlations.retirement_id = guid;
    bind(drain);
    EXPECT_TRUE(legal_descendant(decoded(outgoing), decoded(drain)));
    auto wrong = drain;
    wrong.outbox.last_issued_sequence = 1;
    EXPECT_FALSE(legal_descendant(decoded(outgoing), decoded(wrong)));
    id.placement = dst.placement_id;
    auto prepared = ready;
    prepared.original_c2 = dst;
    prepared.original_lease.identity = prepared.outbox.identity = lifecycle_placement_identity(dst);
    prepared.role = ZoneLifecycleAuthorityRole::transfer_prepared;
    bind(prepared);
    auto committed = prepared;
    ++committed.generation;
    committed.role = ZoneLifecycleAuthorityRole::main;
    committed.phase = ZoneLifecycleAuthorityPhase::commit_intent;
    committed.outbox.seal_state = ZoneLifecycleOutboxSealState::open;
    EXPECT_TRUE(legal_descendant(decoded(prepared), decoded(committed)));
    auto active = committed;
    ++active.generation;
    active.phase = ZoneLifecycleAuthorityPhase::active;
    active.handoff.reset();
    active.correlations = {};
    EXPECT_TRUE(legal_descendant(decoded(committed), decoded(active)));
    wrong = active;
    wrong.outbox.last_issued_sequence = 1;
    EXPECT_FALSE(legal_descendant(decoded(committed), decoded(wrong)));
}
TEST_F(ZoneLifecycleAuthoritySidecarTest, MaximumShapeRoundTripsAllSections) {
    using namespace seamless::gameshared;
    const std::string long_text(128, 'x'), transfer = guid;
    id = {guid, INT64_MAX, long_text, INT64_MAX, guid};
    auto &t = ready.original_c2;
    t = {2,         long_text, long_text, guid,      INT64_MAX, INT64_MAX, guid,       long_text,
         INT64_MAX, guid,      guid,      long_text, INT64_MAX, guid,      "Transfer", transfer};
    ZoneTransferHandoff h;
    h.source = t;
    h.destination = t;
    h.destination.placement_id = "11111111-1111-4111-8111-111111111111";
    h.handoff_id = guid;
    h.transfer_id = transfer;
    auto initial = handoff_bytes(h);
    ASSERT_TRUE(initial);
    auto remain = 12288 - initial->size() - 256 * (12 + 4);
    for (int i = 0; i < 256; ++i) {
        auto add = std::min<std::size_t>(124, remain);
        remain -= add;
        auto skill = std::to_string(1000 + i).substr(1) + ":" + std::string(add, 'x');
        h.cooldowns.push_back({skill, INT64_MAX % 3600001});
    }
    ASSERT_EQ(remain, 0U);
    auto raw = handoff_bytes(h);
    ASSERT_TRUE(raw);
    ASSERT_EQ(raw->size(), 12288U);
    ready.original_lease.identity = ready.outbox.identity = lifecycle_placement_identity(t);
    auto v = ready;
    v.generation = INT64_MAX;
    v.original_lease.fencing_token = INT64_MAX;
    v.original_lease.mode = ZoneLifecycleLeaseMode::recovery;
    v.phase = ZoneLifecycleAuthorityPhase::receipt_ready;
    v.operation_intent = ZoneLifecycleOperationIntent::switch_;
    v.outbox.seal_state = ZoneLifecycleOutboxSealState::sealed;
    v.outbox.last_issued_sequence = INT64_MAX;
    v.outbox.last_acknowledged_sequence = INT64_MAX;
    v.outbox.final_sequence = INT64_MAX;
    v.correlations = {guid, "61616161-6161-6161-6161-616161616161", transfer, guid, *handoff_hash(h)};
    v.permit_phase = ZoneLifecyclePermitPhase::released;
    v.latest_permit =
        ZoneLifecycleGatherPermit{t, guid, INT64_MAX, INT64_MAX - 1, "Gather", std::string(64, 'A'), 32768};
    v.receipt = ZoneLifecycleRetirementReceipt{v.correlations.retirement_id, ZoneLifecycleReceiptReason::switch_,
                                               INT64_MAX, guid};
    v.handoff = ZoneLifecycleSignedHandoff{*raw, std::string(64, 'a')};
    auto bytes = encoded(v);
    EXPECT_EQ(bytes.size(), 29130U / 2 - 64 - 132);
    EXPECT_EQ(encoded(decode_authority(bytes, id)), bytes);
    EXPECT_THROW(decode_authority(bytes + "x", id), std::invalid_argument);
}
} // namespace
