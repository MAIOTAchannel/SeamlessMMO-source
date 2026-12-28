#include <iostream>
#include <seamless/zone/guardian_outbox.hpp>
int main(int argc, char **argv) try {
    if (argc != 2)
        return 2;
    seamless::zone::GuardianOutbox box(std::filesystem::path(argv[1]) / "guardian-kill-outbox.json");
    auto seq = box.append({"試験<蘭>", "島+", "producer", "zone", "u😺", 2, 1, 0}, 0);
    box.mark_attempt(seq, 0);
    return 0;
} catch (const std::exception &e) {
    std::cerr << e.what() << '\n';
    return 1;
}
