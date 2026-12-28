#include <fstream>
#include <iostream>
#include <iterator>
#include <seamless/zone/authority_sidecar.hpp>
#include <unistd.h>
using namespace seamless::zone;
using namespace seamless::gameshared;
int main(int argc, char **argv) try {
    if (argc < 3)
        return 2;
    std::filesystem::path root = argv[1];
    std::string op = argv[2];
    const std::string guid = "11111111-1111-4111-8111-111111111111";
    OutboxIdentity id{"11111111111141118111111111111111", 1, "試験-user", 1, guid};
    if (op == "side-inspect") {
        std::ifstream f(root / (outbox_digest(id) + ".lifecycle"), std::ios::binary);
        std::string data(std::istreambuf_iterator<char>(f), {});
        auto s = inspect_authority(data, id);
        auto status = s.status == AuthorityLoad::valid     ? "Valid"
                      : s.status == AuthorityLoad::corrupt ? "HardCorruption"
                                                           : "RecoveryRequired";
        std::cout << status << " " << (s.current ? s.current->generation : 0) << "\n";
        return 0;
    }
    AuthoritySidecar side(
        root, id, [&] { return LeaseProof{id, LeaseMode::active, "test", "test", 1, 0}; }, op == "side-create");
    const int kill_at = argc == 4 ? std::stoi(argv[3]) : -1;
    int step = 0;
    auto save = [&](int generation) {
        AuthorityRecord v;
        v.original_c2 = {2, "session", id.user, guid,   1, 1,    guid,      "gateway",
                         1, guid,      id.zone, "zone", 1, guid, "Initial", ""};
        v.original_lease.identity = v.outbox.identity = lifecycle_placement_identity(v.original_c2);
        v.generation = generation;
        v.original_lease.fencing_token = 1;
        v.outbox.final_sequence = -1;
        v.role = ZoneLifecycleAuthorityRole::main;
        v.phase = static_cast<ZoneLifecycleAuthorityPhase>(generation);
        v.permit_phase = ZoneLifecyclePermitPhase::none;
        v.operation_intent = ZoneLifecycleOperationIntent::none;
        v.recovery_action = ZoneLifecycleRecoveryAction::none;
        v.original_lease.mode = ZoneLifecycleLeaseMode::active;
        v.outbox.seal_state = static_cast<ZoneLifecycleOutboxSealState>(generation == 1 ? 1 : 2);
        side.persist(encode_authority(v, id), [&](int, bool) {
            if (++step == kill_at)
                _exit(70);
        });
    };
    if (op == "side-create") {
        save(1);
        save(2);
    } else if (op == "side-next")
        save(3);
    else
        return 2;
    return 0;
} catch (const std::exception &e) {
    std::cerr << e.what() << '\n';
    return 1;
}
