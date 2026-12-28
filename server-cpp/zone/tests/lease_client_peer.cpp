#include <chrono>
#include <cstdlib>
#include <iostream>
#include <seamless/zone/lease_client.hpp>
#include <seamless/zone/outbox_journal.hpp>
#include <thread>
using namespace seamless::zone;
using namespace std::chrono_literals;
int main(int argc, char **argv) try {
    if (argc != 3 && argc != 4)
        return 2;
    const std::string op(argv[2]);
    auto secret = [](const char *key) -> std::string {
        const auto *value = std::getenv(key);
        if (!value)
            throw std::runtime_error("missing test credential");
        return value;
    };
    LeaseClient client(argv[1], op == "bad" ? "incorrect-test-secret" : secret("ZONE_OUTBOX_LEASE_ACTIVE_SECRET"),
                       secret("ZONE_OUTBOX_LEASE_RECOVERY_SECRET"), 2s);
    OutboxIdentity identity{"試験-zone", 1, "試験-user", 1, "11111111-1111-4111-8111-111111111111"};
    std::shared_ptr<OutboxLease> lease =
        client.acquire(identity, op == "recovery" ? LeaseMode::recovery : LeaseMode::active);
    auto proof = lease->refresh(5s);
    if (!proof || !client.validate(*proof, secret("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET")) ||
        client.validate(*proof, "incorrect-test-validator"))
        return 3;
    if (op == "renew") {
        std::this_thread::sleep_until(
            std::chrono::system_clock::time_point(std::chrono::milliseconds(proof->expiry_ms)) - 9s);
        auto renewed = lease->refresh(11s);
        if (!renewed || renewed->expiry_ms <= proof->expiry_ms || renewed->token != proof->token)
            return 4;
    }
    if (op == "open-existing") {
        if (argc != 4)
            return 2;
        OutboxJournal journal(argv[3], identity, {1, 32768, 36000000000, 65536},
                              journal_authority(lease, identity), false);
        if (journal.state().sequence != 0)
            return 6;
        journal.seal();
    }
    if (!lease->release() || client.validate(*proof, secret("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET")))
        return 5;
    std::cout << "acquired checked validated released\n";
    return 0;
} catch (const std::exception &e) {
    std::cerr << e.what() << '\n';
    return 1;
}
