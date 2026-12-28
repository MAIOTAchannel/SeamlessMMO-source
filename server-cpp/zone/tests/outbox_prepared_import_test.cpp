#include "test_peer.hpp"
#include <seamless/zone/outbox_authority_adapters.hpp>
#include <seamless/zone/durable_admission.hpp>
#include <seamless/zone/transfer_control.hpp>
#include <gtest/gtest.h>
#include <cstdlib>
#include <chrono>
#include <filesystem>
#include <thread>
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

TEST(PreparedImport, ExactSignedReplayUsesCurrentDurableAdmissionAndCancellationRevokesIt) {
    using namespace gameshared;
    char path[] = "/tmp/zone-signed-import-XXXXXX";
    ASSERT_NE(mkdtemp(path), nullptr);
    struct Cleanup {
        std::filesystem::path dir;
        ~Cleanup() { std::filesystem::remove_all(dir); }
    } cleanup{path};
    PlacementOutboxRuntime runtime(path, {8, 32768, 100, 65536}, 2, 8, [](auto id) {
        return JournalAuthority{
            [] { return true; },
            {},
            LeaseMode::active,
            [] { return true; },
            [id](auto) { return LeaseProof{id, LeaseMode::active, "holder", "request", 7, 3999999999999}; }};
    });
    auto catalog = TransferSkillCatalogSnapshot::create({}).value();
    OutboxLifecycleRegistry registry(2);
    const std::string key(32, 'k');
    DurableAdmissionCoordinator admission(runtime, registry, 2, key, catalog, [] { return 100; });
    TransferControl control(admission, 2, key, catalog, [] { return 100; });
    auto peer = test_support::test_peer(1);
    bool live = true;
    auto connection = std::make_shared<TrustedOutboxConnection>([&](auto) { return live; });
    control.authenticated(peer, connection);
    auto join = join_fields<AdmissionCoordinator::Join>();
    join.transfer_id = "66666666-6666-4666-8666-666666666666";
    join.admission_purpose = "Transfer";
    ASSERT_TRUE(control.join(peer, join));
    auto dst = outbox_tuple(join);
    auto src = outbox_tuple(join_fields<AdmissionCoordinator::Join>());
    src.placement_id = "88888888-8888-4888-8888-888888888888";
    ZoneTransferHandoff payload{{"77777777-7777-4777-8777-777777777777", join.transfer_id, src, dst}, {}};
    TransferControl::Handoff packet{2, encode_handoff_base64(payload).value(), handoff_hash(payload).value(),
                                    sign_handoff(payload, key).value()};
    std::vector<std::string> acks;
    auto send = [&](auto, const TransferControl::Outbound &v) {
        if (auto *ack = std::get_if<netpacket::packets::ZoneTransferSkillHandoffAck2Packet>(&v))
            acks.push_back(ack->acknowledgement);
        return true;
    };
    auto receive = [&](const auto &p) {
        return control.handoff(peer, p, dst.zone_id, dst.zone_generation, send);
    };
    auto bad = packet;
    bad.mac.assign(64, '0');
    EXPECT_FALSE(receive(bad));
    for (int i = 0; i < 3; ++i)
        admission.pump();
    EXPECT_FALSE(admission.dequeue_result());
    EXPECT_TRUE(std::filesystem::is_empty(path));
    ASSERT_TRUE(receive(packet));
    auto until = [&](auto fn) {
        const auto end = std::chrono::steady_clock::now() + std::chrono::seconds(3);
        do {
            admission.pump();
            if (fn())
                return true;
            std::this_thread::yield();
        } while (std::chrono::steady_clock::now() < end);
        return false;
    };
    ASSERT_TRUE(until([&] {
        control.pump(100, [](auto) { return true; }, send, [](auto, const auto &) { FAIL(); });
        return !acks.empty();
    }));
    ASSERT_TRUE(admission.current_prepared(dst));
    EXPECT_FALSE(receive(bad));
    ASSERT_TRUE(receive(packet));
    ASSERT_EQ(acks.size(), 2u);
    EXPECT_EQ(acks[0], acks[1]);
    OrchestrationRequest commit;
    commit.identity = payload;
    commit.handoff_payload_hash = packet.payload_hash;
    commit.kind = OrchestrationKind::commit;
    ASSERT_TRUE(admission.commit_prepared(commit, connection));
    EXPECT_FALSE(admission.can_accept_lifecycle_event(join));
    std::optional<AdmissionCoordinator::Activation> activation;
    ASSERT_TRUE(until([&] {
        activation = admission.dequeue_activation();
        return bool(activation);
    }));
    EXPECT_EQ(activation->join.admission_purpose, "Transfer");
    EXPECT_TRUE(admission.can_accept_lifecycle_event(join));
    AdmissionCoordinator::Receipt receipt;
    ASSERT_TRUE(admission.complete(join, receipt));
    admission.cancel(join, "Cancel");
    EXPECT_FALSE(receive(packet));
    live = false;
    EXPECT_FALSE(receive(packet));
    EXPECT_EQ(acks.size(), 2u);
}
} // namespace
} // namespace seamless::zone
