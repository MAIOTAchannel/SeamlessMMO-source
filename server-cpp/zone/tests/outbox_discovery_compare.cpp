#include <iostream>
#include <seamless/zone/outbox_discovery.hpp>
int main(int argc, char **argv) {
    if (argc != 7)
        return 2;
    auto r = seamless::zone::discover_outboxes(argv[1], argv[1], argv[2], argv[3], std::stoll(argv[4]),
                                               std::stoull(argv[5]), std::stoull(argv[6]));
    std::cout << static_cast<int>(r.status) << " " << r.charged << " " << r.read_bytes << "\n";
    for (auto &c : r.candidates)
        std::cout << "candidate " << c.terminal_cleanup << " " << c.original_key << " " << c.storage_digest
                  << " " << c.checkpoint.current->generation << "\n";
    for (auto &[issue, name] : r.diagnostics)
        std::cout << "issue " << static_cast<int>(issue) << " " << name << "\n";
}
