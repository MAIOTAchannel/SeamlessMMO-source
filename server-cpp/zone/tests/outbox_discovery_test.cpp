#include <algorithm>
#include <fcntl.h>
#include <fstream>
#include <gtest/gtest.h>
#include <seamless/gameshared/lifecycle_recovery.hpp>
#include <seamless/zone/outbox_discovery.hpp>
#include <sys/file.h>
#include <unistd.h>

namespace seamless::zone {
namespace {
using namespace gameshared;
namespace fs = std::filesystem;
using Phase = ZoneLifecycleAuthorityPhase;
using Seal = ZoneLifecycleOutboxSealState;
class DiscoveryReference : public testing::Test {
  protected:
    fs::path root, authority, journals;
    const std::string zone = "000000c8-0000-0000-0000-000000000000";
    struct Files {
        fs::path side, journal;
        ZoneTransferAdmissionTuple tuple;
    };
    void SetUp() override {
        char d[] = "/tmp/zone-discovery-ref-XXXXXX";
        ASSERT_NE(mkdtemp(d), nullptr);
        root = d;
        authority = root / "authority";
        journals = root / "outbox";
        fs::create_directories(authority);
        fs::create_directories(journals);
    }
    void TearDown() override {
        if (!root.empty())
            fs::remove_all(root);
    }
    static std::string id(int i) {
        std::ostringstream s;
        s << std::hex << std::setfill('0') << std::setw(8) << i << "-0000-0000-0000-000000000000";
        return s.str();
    }
    Files seed(int seed = 1, int generations = 1, std::string zone_id = {}, std::string name = "zone",
               int generation = 6) {
        if (zone_id.empty())
            zone_id = zone;
        ZoneTransferAdmissionTuple t{2,
                                     "session",
                                     "user-" + std::to_string(seed),
                                     id(2),
                                     3,
                                     4,
                                     id(3),
                                     "gateway",
                                     5,
                                     id(seed + 100),
                                     zone_id,
                                     name,
                                     generation,
                                     id(seed + 300),
                                     "Initial",
                                     ""};
        OutboxIdentity key{zone_id, generation, t.user_id, t.session_epoch, t.placement_id};
        ZoneLifecycleAuthorityRecord r{};
        r.original_c2 = t;
        r.original_lease.identity = r.outbox.identity = lifecycle_placement_identity(t);
        r.original_lease.mode = ZoneLifecycleLeaseMode::active;
        r.original_lease.fencing_token = 7;
        r.role = ZoneLifecycleAuthorityRole::main;
        r.permit_phase = ZoneLifecyclePermitPhase::none;
        r.operation_intent = ZoneLifecycleOperationIntent::none;
        r.recovery_action = ZoneLifecycleRecoveryAction::none;
        r.outbox.seal_state = Seal::never_opened;
        r.outbox.final_sequence = -1;
        AuthoritySidecar side(
            authority, key, [key] { return LeaseProof{key, LeaseMode::active, "holder", "request", 7, 0}; },
            true, 8, 8 * 29130);
        const Phase phases[] = {
            Phase::ready_authorized, Phase::commit_intent,      Phase::active,
            Phase::drain_intent,     Phase::draining,           Phase::drain_ready,
            Phase::lifecycle_intent, Phase::lifecycle_recorded, Phase::retirement_accepted,
            Phase::receipt_ready,    Phase::confirmed};
        for (int i = 0; i < generations; ++i) {
            r.generation = i + 1;
            r.phase = phases[i];
            if (i == 1)
                r.outbox.seal_state = Seal::open;
            if (i == 3) {
                r.correlations.retirement_id = id(700);
                r.operation_intent = ZoneLifecycleOperationIntent::close;
            }
            if (i == 4) {
                r.outbox.seal_state = Seal::sealed;
                r.outbox.final_sequence = 0;
            }
            if (i == 9)
                r.receipt =
                    ZoneLifecycleRetirementReceipt{id(700), ZoneLifecycleReceiptReason::close, 0, id(701)};
            side.persist(encode_authority(r, key));
        }
        auto digest = outbox_digest(key);
        auto journal = journals / (digest + ".outbox");
        std::ofstream{journal};
        return {authority / (digest + ".lifecycle"), journal, t};
    }
    DiscoveryResult scan(std::size_t maximum = 2, std::uint64_t budget = 58260, int gen = 6,
                         std::string zone_id = {}, std::string name = "zone") {
        return discover_outboxes(authority, journals, zone_id.empty() ? zone : zone_id, name, gen, maximum,
                                 budget);
    }
    static void only_issue(const DiscoveryResult &r, DiscoveryIssue issue) {
        EXPECT_EQ(r.status, DiscoveryStatus::complete);
        EXPECT_TRUE(r.candidates.empty());
        ASSERT_EQ(r.diagnostics.size(), 1U);
        EXPECT_EQ(r.diagnostics[0].first, issue);
    }
};
TEST_F(DiscoveryReference, DiscoversCurrentAndPreviousWithCanonicalIdentityAndClosesEveryProbeHandle) {
    auto f = seed(1, 2);
    auto r = scan();
    ASSERT_EQ(r.status, DiscoveryStatus::complete);
    EXPECT_EQ(r.charged, 1U);
    EXPECT_EQ(r.read_bytes, 29130U);
    EXPECT_TRUE(r.diagnostics.empty());
    ASSERT_EQ(r.candidates.size(), 1U);
    auto &c = r.candidates.front();
    EXPECT_FALSE(c.terminal_cleanup);
    EXPECT_EQ(c.authority_path, f.side);
    EXPECT_EQ(c.outbox_path, f.journal);
    EXPECT_EQ(c.original_key, *lifecycle_original_authority_key(f.tuple));
    EXPECT_EQ(c.storage_digest, f.side.stem());
    ASSERT_TRUE(c.checkpoint.current);
    ASSERT_TRUE(c.checkpoint.previous);
    EXPECT_EQ(c.checkpoint.current->generation, 2);
    EXPECT_EQ(c.checkpoint.previous->generation, 1);
    for (auto &path : {f.side, f.journal}) {
        int fd = open(path.c_str(), O_RDWR);
        ASSERT_GE(fd, 0);
        EXPECT_EQ(flock(fd, LOCK_EX | LOCK_NB), 0);
        close(fd);
    }
}
TEST_F(DiscoveryReference, NFormatRegistrationMatchesItsOwnPersistedLineage) {
    auto n = zone;
    std::erase(n, '-');
    seed(1, 1, n);
    auto r = scan(2, 58260, 6, n);
    EXPECT_EQ(r.status, DiscoveryStatus::complete);
    EXPECT_TRUE(r.diagnostics.empty());
    ASSERT_EQ(r.candidates.size(), 1U);
    EXPECT_EQ(r.candidates[0].checkpoint.current->original_c2.zone_id, n);
}
TEST_F(DiscoveryReference, ConfirmedWithoutRecoveryIdIsOnlyATerminalCleanupHint) {
    seed(1, 11);
    auto r = scan(1);
    EXPECT_EQ(r.status, DiscoveryStatus::complete);
    ASSERT_EQ(r.candidates.size(), 1U);
    auto &c = r.candidates[0];
    EXPECT_TRUE(c.terminal_cleanup);
    EXPECT_EQ(c.checkpoint.current->phase, Phase::confirmed);
    EXPECT_TRUE(c.checkpoint.current->correlations.recovery_id.empty());
}
TEST_F(DiscoveryReference, MaxPlusOneChargesEveryLifecycleChildBeforeParsingItsName) {
    for (auto name : {"bad.lifecycle", "A.LIFECYCLE", "ignored.txt"})
        std::ofstream{authority / name};
    auto r = scan(1);
    EXPECT_EQ(r.status, DiscoveryStatus::capacity_exceeded);
    EXPECT_EQ(r.charged, 2U);
    EXPECT_TRUE(r.candidates.empty());
    EXPECT_TRUE(r.diagnostics.empty());
}
TEST_F(DiscoveryReference, AggregateReadBudgetSuppressesPartialCandidates) {
    seed();
    seed(20);
    auto r = scan(2, 29130);
    EXPECT_EQ(r.status, DiscoveryStatus::capacity_exceeded);
    EXPECT_EQ(r.charged, 2U);
    EXPECT_EQ(r.read_bytes, 29130U);
    EXPECT_TRUE(r.candidates.empty());
}
class DiscoveryMutation : public DiscoveryReference, public testing::WithParamInterface<DiscoveryIssue> {};
TEST_P(DiscoveryMutation, RetainsAmbiguousStorage) {
    auto f = seed();
    auto issue = GetParam();
    switch (issue) {
    case DiscoveryIssue::invalid_file_size:
        fs::resize_file(f.side, 3);
        break;
    case DiscoveryIssue::invalid_authority: {
        std::fstream data(f.side, std::ios::binary | std::ios::in | std::ios::out);
        char c{};
        data.read(&c, 1);
        data.seekp(0);
        data.put(static_cast<char>(~c));
        break;
    }
    case DiscoveryIssue::malformed_name: {
        auto target = authority / (std::string(64, '0') + ".lifecycle");
        fs::rename(f.side, target);
        f.side = target;
        issue = DiscoveryIssue::invalid_authority;
        break;
    }
    case DiscoveryIssue::missing_or_unsafe_outbox:
        fs::remove(f.journal);
        break;
    case DiscoveryIssue::not_a_file:
        fs::create_directory(f.journal.string() + ".lock");
        issue = DiscoveryIssue::missing_or_unsafe_outbox;
        break;
    default:
        FAIL() << "unexpected mutation";
    }
    only_issue(scan(1), issue);
    EXPECT_TRUE(fs::exists(f.side));
}
INSTANTIATE_TEST_SUITE_P(Original, DiscoveryMutation,
                         testing::Values(DiscoveryIssue::invalid_file_size, DiscoveryIssue::invalid_authority,
                                         DiscoveryIssue::malformed_name,
                                         DiscoveryIssue::missing_or_unsafe_outbox,
                                         DiscoveryIssue::not_a_file));
TEST_F(DiscoveryReference, StableLineageAcceptsEarlierOriginalGenerations) {
    seed(1, 2);
    for (int gen : {6, 7, 46}) {
        auto r = scan(2, 58260, gen);
        EXPECT_EQ(r.status, DiscoveryStatus::complete);
        EXPECT_TRUE(r.diagnostics.empty());
        ASSERT_EQ(r.candidates.size(), 1U);
        EXPECT_EQ(r.candidates[0].checkpoint.current->original_c2.zone_generation, 6);
    }
}
class DiscoveryLineage : public DiscoveryReference, public testing::WithParamInterface<bool> {};
TEST_P(DiscoveryLineage, SameNameMismatchSuppressesEvenValidCandidates) {
    seed();
    auto suspect = seed(2, 1, GetParam() ? zone : id(901), "zone", GetParam() ? 7 : 6);
    auto foreign = seed(3, 1, id(902), "other-zone", 1);
    auto r = scan(3, 3 * 29130);
    EXPECT_EQ(r.status, DiscoveryStatus::lineage_unavailable);
    EXPECT_EQ(r.charged, 3U);
    EXPECT_TRUE(r.candidates.empty());
    std::ranges::sort(r.diagnostics);
    decltype(r.diagnostics) expected{{DiscoveryIssue::foreign_zone, foreign.side.filename().string()},
                                     {DiscoveryIssue::lineage_mismatch, suspect.side.filename().string()}};
    EXPECT_EQ(r.diagnostics, expected);
}
INSTANTIATE_TEST_SUITE_P(Original, DiscoveryLineage, testing::Bool());
TEST_F(DiscoveryReference, ForeignZoneAndMalformedCaseRemainBounded) {
    auto foreign = seed();
    auto malformed = seed(2);
    auto upper = malformed.side.filename().string();
    std::transform(upper.begin(), upper.end(), upper.begin(),
                   [](unsigned char c) { return static_cast<char>(std::toupper(c)); });
    fs::rename(malformed.side, authority / upper);
    auto r = scan(2, 58260, 99, id(900), "other-zone");
    EXPECT_EQ(r.status, DiscoveryStatus::complete);
    EXPECT_EQ(r.charged, 2U);
    EXPECT_TRUE(r.candidates.empty());
    std::ranges::sort(r.diagnostics);
    decltype(r.diagnostics) expected{{DiscoveryIssue::malformed_name, upper},
                                     {DiscoveryIssue::foreign_zone, foreign.side.filename().string()}};
    EXPECT_EQ(r.diagnostics, expected);
    for (const auto &issue : r.diagnostics) {
        EXPECT_LE(issue.second.size(), 96U);
    }
}
TEST_F(DiscoveryReference, UnsafeRootAuthorityAndOutboxSuppressCandidatePublication) {
    auto f = seed();
    auto link = root / "alias";
    fs::create_directory_symlink(authority, link);
    auto r = discover_outboxes(link, journals, zone, "zone", 6, 1, 29130);
    EXPECT_EQ(r.status, DiscoveryStatus::unsafe_root);
    EXPECT_TRUE(r.candidates.empty());
    auto saved = root / "saved";
    fs::rename(f.side, saved);
    fs::create_symlink(saved, f.side);
    only_issue(scan(), DiscoveryIssue::reparse_point);
    fs::remove(f.side);
    fs::rename(saved, f.side);
    fs::rename(f.journal, saved);
    fs::create_symlink(saved, f.journal);
    only_issue(scan(), DiscoveryIssue::missing_or_unsafe_outbox);
}
} // namespace
} // namespace seamless::zone
