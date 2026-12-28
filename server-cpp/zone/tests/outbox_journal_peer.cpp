#include <cerrno>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <iterator>
#include <seamless/common/crypto.hpp>
#include <seamless/zone/outbox_journal.hpp>
#include <set>
#include <unistd.h>

using namespace seamless::zone;
namespace {
enum class Fault { none, short_write, short_then_error, write_error, sync_error };
Fault fault = Fault::none;
} // namespace
extern "C" ssize_t __real_pwrite(int, const void *, size_t, off_t);
extern "C" int __real_fsync(int);
extern "C" ssize_t __wrap_pwrite(int fd, const void *bytes, size_t size, off_t offset) {
    if (fault == Fault::write_error) {
        errno = EIO;
        return -1;
    }
    if (fault == Fault::short_write || fault == Fault::short_then_error) {
        size /= 2;
        fault = fault == Fault::short_then_error ? Fault::write_error : Fault::none;
    }
    return __real_pwrite(fd, bytes, size, offset);
}
extern "C" int __wrap_fsync(int fd) {
    if (fault == Fault::sync_error) {
        errno = EIO;
        return -1;
    }
    return __real_fsync(fd);
}
int main(int argc, char **argv) try {
    if (argc < 3)
        return 2;
    const std::filesystem::path root(argv[1]);
    const std::string op(argv[2]);
    const OutboxIdentity id{"試験-zone", 1, "試験-user", 1, "11111111-1111-4111-8111-111111111111"};
    const JournalLimits limits{1, 32768, 36000000000, 65536};

    if (op == "inspect") {
        auto bytes = read_outbox_snapshot(root, outbox_digest(id), false, limits.journal_bytes);
        try {
            auto s = inspect_journal(bytes, id, limits);
            std::cout << (s.partial ? "PartialTail" : "Complete") << " frame=" << s.sequence
                      << " event=" << s.last_event << " pending=" << s.pending.size()
                      << " sealed=" << (s.sealed ? "True" : "False") << " reserved=" << s.reserved
                      << " offset=" << s.length << '\n';
        } catch (const std::invalid_argument &) {
            std::cout << "Invalid frame= event= pending= sealed= reserved= offset=\n";
        }
        return 0;
    }
    int boundary = 0;
    int kill_at = argc >= 4 ? std::stoi(argv[3]) : -1;
    JournalAuthority authority{[] { return true; },
                               [&](JournalBoundary) {
                                   if (++boundary != kill_at)
                                       return;
                                   if (argc == 4)
                                       _exit(70);
                                   const std::string mode(argv[4]);
                                   if (mode == "short")
                                       fault = Fault::short_write;
                                   else if (mode == "short-eio")
                                       fault = Fault::short_then_error;
                                   else if (mode == "sync-eio")
                                       fault = Fault::sync_error;
                                   else
                                       throw std::invalid_argument("unknown fault");
                               },
                               LeaseMode::active,
                               {},
                               {}};
    OutboxJournal journal(root, id, limits, authority, op == "create" || op == "long");
    if (op == "recover")
        return 0;
    if (op == "finish" || op == "dump") {
        auto state = journal.state();
        if (op == "dump") {
            for (const auto &issued : std::set<std::string>(state.issued.begin(), state.issued.end()))
                std::cout << "issued " << issued << "\n";
        }
        for (const auto &p : state.pending) {
            if (op == "dump")
                std::cout << "pending " << seamless::common::base64_encode(p.bytes) << "\n";
            journal.acknowledge(TerminalAck::validated(p.event, true, "Ok", p.event.event_id));
        }
        if (op == "finish")
            journal.seal();
        return 0;
    }
    if (op != "create" && op != "long")
        return 2;
    const std::string event_id = "22222222-2222-4222-8222-222222222222";
    seamless::gameshared::ZoneProgressEvent value{seamless::gameshared::ZoneProgressEventKind::zone_visited,
                                                  event_id,
                                                  id.user,
                                                  id.epoch,
                                                  id.placement,
                                                  1,
                                                  id.zone,
                                                  event_id,
                                                  ""};
    if (op == "long") {
        value.kind = seamless::gameshared::ZoneProgressEventKind::enemy_killed;
        value.transfer_id.clear();
        value.enemy_id = std::string(125, 'a') + "敵";
    }
    auto bytes = seamless::gameshared::encode_zone_progress_event(value).value();
    constexpr std::int64_t ticks = 621355968000000000LL;
    auto reservation = journal.reserve(value, ticks);
    if (!reservation || journal.commit(*reservation, ticks) != bytes || journal.reserve(value, ticks))
        throw std::runtime_error("reservation or commit parity failure");
    if (op == "long")
        return 0;
    auto ack = TerminalAck::validated(value, true, "Ok", event_id);
    journal.acknowledge(ack);
    try {
        journal.acknowledge(ack);
        throw std::runtime_error("duplicate acknowledgement accepted");
    } catch (const std::invalid_argument &) {
    }
    journal.seal();
    return 0;
} catch (const std::exception &e) {
    std::cerr << e.what() << '\n';
    return 1;
}
