#include <algorithm>
#include <bit>
#include <cerrno>
#include <limits>
#include <seamless/common/crypto.hpp>
#include <seamless/gameshared/gateway_control_validation.hpp>
#include <seamless/zone/outbox_journal.hpp>
#include <stdexcept>
#include <sys/stat.h>
#include <system_error>
#include <unistd.h>

namespace seamless::zone {
namespace {
constexpr std::int64_t ack_reserved = 290;
constexpr std::int64_t max_ticks = 3155378975999999999LL;
void require(bool ok, const char *why) {
    if (!ok)
        throw std::invalid_argument(why);
}
void number(std::string &out, std::uint64_t v, int size) {
    for (int i = size - 1; i >= 0; --i)
        out.push_back(static_cast<char>(v >> (8 * i)));
}
void text(std::string &out, std::string_view s) {
    require(s.size() <= 32768, "string too long");
    number(out, s.size(), 4);
    out.append(s);
}
struct Reader {
    std::string_view bytes;
    std::string_view take(std::size_t size) {
        require(size <= bytes.size(), "short payload");
        auto result = bytes.substr(0, size);
        bytes.remove_prefix(size);
        return result;
    }
    std::int64_t integer(std::size_t size) {
        std::uint64_t v = 0;
        for (unsigned char c : take(size))
            v = (v << 8) | c;
        return std::bit_cast<std::int64_t>(v);
    }
    std::string_view field() { return take(static_cast<std::size_t>(integer(4))); }
};
std::string identity_bytes(const OutboxIdentity &id) {
    require(id.generation > 0 && id.epoch > 0, "invalid identity counters");
    gameshared::ZoneProgressEvent sample{gameshared::ZoneProgressEventKind::zone_visited,
                                         id.placement,
                                         id.user,
                                         id.epoch,
                                         id.placement,
                                         1,
                                         id.zone,
                                         id.placement,
                                         ""};
    require(gameshared::encode_zone_progress_event(sample).has_value(), "invalid identity");
    std::string result;
    text(result, id.zone);
    number(result, id.generation, 8);
    text(result, id.user);
    number(result, id.epoch, 8);
    text(result, id.placement);
    return result;
}
std::string header(const OutboxIdentity &id, const JournalLimits &limits) {
    require(limits.pending_count > 0 && limits.payload_bytes > 0 && limits.age_ticks > 0 &&
                limits.journal_bytes > 0,
            "invalid journal limits");
    std::string result;
    number(result, 1, 4);
    result += identity_bytes(id);
    number(result, limits.pending_count, 4);
    number(result, limits.payload_bytes, 8);
    number(result, limits.age_ticks, 8);
    number(result, limits.journal_bytes, 8);
    return result;
}
bool terminal(gameshared::ZoneProgressEventKind kind, std::string_view outcome) {
    const auto event_kind = kind == gameshared::ZoneProgressEventKind::enemy_killed   ? "EnemyKilled"
                            : kind == gameshared::ZoneProgressEventKind::zone_visited ? "ZoneVisited"
                                                                                      : "";
    return gameshared::known_zone_event_terminal_outcome(event_kind, outcome);
}
void apply(JournalState &s, const JournalFrame &f, const OutboxIdentity &id, const JournalLimits &limits,
           bool validate_only = false) {
    if (s.sequence < 0)
        require(f.kind == JournalKind::header && f.sequence == 0 && f.previous_hash == s.hash,
                "Invalid journal header.");
    else
        require(f.kind != JournalKind::header && s.sequence < INT64_MAX && f.sequence == s.sequence + 1 &&
                    f.previous_hash == s.hash,
                "Invalid journal sequence or chain.");
    Reader r{f.payload};
    if (s.sequence < 0) {
        require(f.payload.size() >= 4, "Invalid journal header.");
        require(r.integer(4) == 1, "Unsupported journal protocol.");
        require(f.payload == header(id, limits), "Journal header does not match its requested contract.");
    } else if (f.kind == JournalKind::enqueue) {
        require(!s.sealed, "Enqueue after seal.");
        auto ticks = r.integer(8);
        auto bytes = r.field();
        auto digest = r.take(32);
        require(r.bytes.empty() && digest == journal_sha256(bytes), "Invalid enqueue event hash.");
        auto event = gameshared::decode_zone_progress_event_for_zone(bytes).value;
        require(event && !s.sealed && ticks >= s.ticks && ticks <= max_ticks && s.last_event < INT64_MAX &&
                    event->event_sequence == s.last_event + 1 && event->placement_id == id.placement &&
                    event->user_id == id.user && event->session_epoch == id.epoch &&
                    event->zone_id == id.zone &&
                    s.pending.size() < static_cast<std::size_t>(limits.pending_count) &&
                    static_cast<std::int64_t>(bytes.size()) <= limits.payload_bytes - s.pending_bytes &&
                    !s.issued.contains(event->event_id),
                "Invalid enqueue event.");
        if (validate_only)
            return;
        s.issued.insert(event->event_id);
        s.pending.push_back({std::move(*event), std::string(bytes), ticks});
        s.pending_bytes += static_cast<std::int64_t>(bytes.size());
        s.reserved += ack_reserved;
        ++s.last_event;
        s.ticks = ticks;
    } else if (f.kind == JournalKind::ack) {
        auto key = r.field();
        auto seq = r.integer(8);
        auto outcome = r.field();
        require(!s.pending.empty() && r.bytes.empty(), "Invalid acknowledgement.");
        const auto &e = s.pending.front();
        require(e.event.event_id == key && e.event.event_sequence == seq && terminal(e.event.kind, outcome),
                "Invalid acknowledgement.");
        if (validate_only)
            return;
        s.pending_bytes -= static_cast<std::int64_t>(e.bytes.size());
        s.pending.pop_front();
        s.reserved -= ack_reserved;
    } else if (f.kind == JournalKind::seal) {
        require(!s.sealed, "Duplicate seal.");
        require(f.payload.size() == 8, "Invalid seal.");
        require(r.integer(8) == s.last_event, "Seal sequence mismatch.");
        if (validate_only)
            return;
        s.sealed = true;
        s.reserved -= 118;
    } else
        throw std::invalid_argument("Unknown journal frame kind.");
    if (validate_only)
        return;
    s.sequence = f.sequence;
    s.hash = f.hash;
    s.length += 110 + static_cast<std::int64_t>(f.payload.size());
}
void io_check(bool ok) {
    if (!ok)
        throw std::system_error(errno, std::generic_category(), "journal I/O");
}
void fence(const JournalAuthority &a) {
    if (!a.verify || !a.verify())
        throw std::runtime_error("outbox fenced");
}
// Asks ZoneManager again instead of using the cached verification. OutboxLease::refresh lists what this refuses.
void fence_flushed(const JournalAuthority &a) {
    if (!a.capture_remote)
        return fence(a);
    if (!a.capture_remote(std::chrono::seconds(5)))
        throw std::runtime_error("outbox fenced");
}
} // namespace
std::string outbox_digest(const OutboxIdentity &identity) {
    constexpr char hex[] = "0123456789abcdef";
    std::string result;
    for (unsigned char c : journal_sha256(identity_bytes(identity))) {
        result.push_back(hex[c >> 4]);
        result.push_back(hex[c & 15]);
    }
    return result;
}
JournalState inspect_journal(std::string_view bytes, const OutboxIdentity &id, const JournalLimits &limits,
                             const JournalInspectionBounds *bounds) {
    require(limits.journal_bytes > 0 && bytes.size() <= static_cast<std::uint64_t>(limits.journal_bytes),
            "journal exceeds limit");
    if (bounds && bytes.size() > bounds->max_input)
        throw JournalInspectionLimit();
    auto check_deadline = [&] {
        if (bounds &&
            (bounds->cancellation.stop_requested() || std::chrono::steady_clock::now() >= bounds->deadline))
            throw JournalInspectionLimit();
    };
    JournalState state;
    while (!bytes.empty()) {
        check_deadline();
        if (bounds && (bounds->max_frames <= 0 || state.sequence >= bounds->max_frames - 1))
            throw JournalInspectionLimit();
        JournalFrame frame;
        auto result = read_journal_frame(bytes, frame);
        if (result == FrameRead::partial && state.sequence >= 0) {
            state.partial = true;
            break;
        }
        require(result != FrameRead::partial, "Header is incomplete.");
        require(result != FrameRead::bad_prefix, "Invalid journal frame prefix.");
        require(result != FrameRead::bad_length, "Invalid journal frame length.");
        require(result != FrameRead::bad_hash, "Journal frame hash mismatch.");
        apply(state, frame, id, limits);
    }
    check_deadline();
    require(state.sequence >= 0, "Journal has no header.");
    require(state.reserved <= limits.journal_bytes - state.length,
            "Journal leaves no room for a required seal.");
    return state;
}
OutboxJournal::OutboxJournal(const std::filesystem::path &root, OutboxIdentity identity, JournalLimits limits,
                             JournalAuthority authority, bool create)
    : identity_(std::move(identity)), limits_(limits), authority_(std::move(authority)) {
    auto initial = header(identity_, limits_);
    require(!create || authority_.mode == LeaseMode::active, "recovery cannot create");
    fence(authority_);
    files_ = std::make_unique<OutboxJournalFiles>(root, outbox_digest(identity_), create);
    if (create) {
        append(JournalKind::header, initial);
        return;
    }
    fence(authority_);
    struct stat st{};
    auto fd = files_->journal_fd();
    io_check(fstat(fd, &st) == 0);
    require(st.st_size >= 0 && st.st_size <= limits_.journal_bytes, "journal exceeds limit");
    std::string data(static_cast<std::size_t>(st.st_size), 0);
    std::size_t offset = 0;
    while (offset < data.size()) {
        auto n = pread(fd, data.data() + offset, data.size() - offset, static_cast<off_t>(offset));
        if (n < 0 && errno == EINTR)
            continue;
        io_check(n > 0);
        offset += static_cast<std::size_t>(n);
    }
    state_ = inspect_journal(data, identity_, limits_);
    if (state_.partial) {
        fence(authority_);
        if (authority_.boundary)
            authority_.boundary(JournalBoundary::before_write);
        io_check(ftruncate(fd, state_.length) == 0);
        if (authority_.boundary)
            authority_.boundary(JournalBoundary::after_write);
        io_check(fsync(fd) == 0);
        if (authority_.boundary)
            authority_.boundary(JournalBoundary::after_sync);
        fence_flushed(authority_);
        state_.partial = false;
    }
    fence(authority_); // Recover completes its state reconstruction.
    fence(authority_); // OpenExisting rechecks before publishing the writer.
}
void OutboxJournal::append(JournalKind kind, const std::string &payload) {
    require(!faulted_ && state_.sequence < INT64_MAX, "faulted journal or exhausted sequence");
    auto data = encode_journal_frame(kind, state_.sequence + 1, state_.hash, payload);
    JournalFrame frame{kind, state_.sequence + 1, state_.hash, payload, data.substr(data.size() - 32)};
    apply(state_, frame, identity_, limits_, true);
    auto reserved = state_.reserved;
    if (kind == JournalKind::enqueue)
        reserved += ack_reserved;
    if (kind == JournalKind::ack)
        reserved -= ack_reserved;
    if (kind == JournalKind::seal)
        reserved -= 118;
    require(static_cast<std::int64_t>(data.size()) <= limits_.journal_bytes - state_.length - reserved,
            "journal capacity");
    try {
        fence(authority_);
        const auto boundary = [&](JournalBoundary b) {
            if (authority_.boundary)
                authority_.boundary(b);
        };
        boundary(JournalBoundary::before_write);
        std::size_t offset = 0;
        while (offset < data.size()) {
            const auto n = pwrite(files_->journal_fd(), data.data() + offset, data.size() - offset,
                                  state_.length + static_cast<off_t>(offset));
            if (n < 0 && errno == EINTR)
                continue;
            io_check(n > 0);
            offset += static_cast<std::size_t>(n);
        }
        boundary(JournalBoundary::after_write);
        io_check(fsync(files_->journal_fd()) == 0);
        boundary(JournalBoundary::after_sync);
        apply(state_, frame, identity_, limits_);
        try {
            fence_flushed(authority_);
        } catch (...) {
            if (kind == JournalKind::enqueue)
                throw PersistedButFenced(state_.pending.back().bytes);
            throw;
        }

    } catch (...) {
        faulted_ = true;
        throw;
    }
}
JournalAuthority journal_authority(std::shared_ptr<OutboxLease> lease, const OutboxIdentity &id) {
    using namespace std::chrono_literals;
    require(bool(lease), "missing outbox lease");
    auto p = lease->refresh(5s);
    require(p && p->identity.zone == id.zone && p->identity.user == id.user &&
                p->identity.placement == id.placement && p->identity.epoch == id.epoch &&
                p->identity.generation == id.generation,
            "lease identity mismatch");
    auto capture = [lease](std::chrono::milliseconds min) { return lease->refresh(min); };
    return {[capture] { return bool(capture(5s)); }, {},      p->mode,
            [lease] { return lease->current(); },    capture, [lease] { lease->release(); }, {},
            [lease](std::chrono::milliseconds min) { return lease->refresh(min, true); }};
}
gameshared::ZoneLifecycleOutboxSnapshot OutboxJournal::lifecycle_snapshot() const {
    std::lock_guard lock(gate_);
    require(!faulted_, "live outbox required");
    using State = gameshared::ZoneLifecycleOutboxSealState;
    const auto ack =
        state_.pending.empty() ? state_.last_event : state_.pending.front().event.event_sequence - 1;
    return {{identity_.zone, identity_.generation, identity_.user, identity_.epoch, identity_.placement},
            state_.sealed ? State::sealed : State::open,
            state_.last_event,
            ack,
            state_.sealed ? state_.last_event : -1};
}
JournalState OutboxJournal::state() const {
    std::lock_guard lock(gate_);
    require(!faulted_, "faulted journal");
    auto copy = state_;
    copy.reserved += reserved_frames_;
    return copy;
}
bool OutboxJournal::can_admit(std::int64_t ticks) const {
    return !faulted_ && !state_.sealed && authority_.mode == LeaseMode::active &&
           (!authority_.current || authority_.current()) && ticks >= state_.ticks && ticks <= max_ticks &&
           (state_.pending.empty() || ticks - state_.pending.front().ticks < limits_.age_ticks);
}
std::optional<JournalReservation>
OutboxJournal::reserve(gameshared::ZoneProgressEvent event, std::int64_t ticks, std::int64_t available_bytes,
                       const std::function<bool(JournalReservation)> &accept) {
    std::unique_lock lock(gate_, std::try_to_lock);
    if (!lock || !can_admit(ticks))
        return {};
    event.event_sequence = 1;
    const bool generate_id =
        event.kind == gameshared::ZoneProgressEventKind::enemy_killed && event.event_id.empty();
    if (generate_id)
        event.event_id = "11111111-1111-4111-8111-111111111111";
    auto bytes = gameshared::encode_zone_progress_event(event);
    if (!bytes || event.user_id != identity_.user || event.zone_id != identity_.zone ||
        event.placement_id != identity_.placement || event.session_epoch != identity_.epoch)
        return {};
    auto size = static_cast<std::int64_t>(bytes->size()), cost = 154 + size + ack_reserved;
    if (size > available_bytes ||
        state_.pending.size() + reservations_.size() + operations_.size() >=
            static_cast<std::size_t>(limits_.pending_count) ||
        size > limits_.payload_bytes - state_.pending_bytes - reserved_payload_ ||
        cost > limits_.journal_bytes - state_.length - state_.reserved - reserved_frames_)
        return {};
    require(next_token_ != UINT64_MAX, "reservation token exhausted");
    auto token = ++next_token_;
    if (generate_id)
        event.event_id.clear();
    reservations_.emplace(token, Reserved{std::move(event), size});
    reserved_payload_ += size;
    reserved_frames_ += cost;
    const JournalReservation reservation{this, token, size};
    if (accept) {
        auto rollback = [&] {
            reservations_.erase(token);
            reserved_payload_ -= size;
            reserved_frames_ -= cost;
        };
        try {
            if (!accept(reservation)) {
                rollback();
                return {};
            }
        } catch (...) {
            rollback();
            throw;
        }
    }
    return reservation;
}
std::optional<OperationReservation> OutboxJournal::reserve_operation(std::int32_t bytes) {
    std::unique_lock lock(gate_, std::try_to_lock);
    if (!lock || bytes < 1 || bytes > 32768 || faulted_ || state_.sealed ||
        authority_.mode != LeaseMode::active || (authority_.current && !authority_.current()))
        return {};
    const std::int64_t frames = 154LL + bytes + ack_reserved;
    if (state_.pending.size() + reservations_.size() + operations_.size() >=
            static_cast<std::size_t>(limits_.pending_count) ||
        bytes > limits_.payload_bytes - state_.pending_bytes - reserved_payload_ ||
        frames > limits_.journal_bytes - state_.length - state_.reserved - reserved_frames_)
        return {};
    require(next_token_ != UINT64_MAX, "reservation token exhausted");
    auto token = ++next_token_;
    operations_.emplace(token, bytes);
    if (authority_.current && !authority_.current()) {
        operations_.erase(token);
        return {};
    }
    reserved_payload_ += bytes;
    reserved_frames_ += frames;
    return OperationReservation{this, token};
}
void OutboxJournal::release_operation(OperationReservation r) {
    std::lock_guard lock(gate_);
    require(!faulted_ && (!authority_.current || authority_.current()), "operation permit fenced");
    auto it = operations_.find(r.token);
    require(r.owner == this && it != operations_.end(), "invalid operation permit");
    reserved_payload_ -= it->second;
    reserved_frames_ -= 154LL + it->second + ack_reserved;
    operations_.erase(it);
}
void OutboxJournal::cancel(JournalReservation r) {
    std::unique_lock lock(gate_, std::try_to_lock);
    require(lock.owns_lock() && !faulted_ && (!authority_.current || authority_.current()),
            "journal busy or fenced");
    auto it = reservations_.find(r.token);
    require(r.owner == this && it != reservations_.end(), "unknown reservation");
    reserved_payload_ -= it->second.size;
    reserved_frames_ -= 154 + it->second.size + ack_reserved;
    reservations_.erase(it);
}
std::string OutboxJournal::commit(JournalReservation r, std::int64_t ticks) {
    std::lock_guard lock(gate_);
    auto it = reservations_.find(r.token);
    require(can_admit(ticks) && r.owner == this && it != reservations_.end() && state_.last_event < INT64_MAX,
            "invalid commit");
    auto event = it->second.event;
    if (event.event_id.empty())
        event.event_id = common::make_guid().value();
    event.event_sequence = state_.last_event + 1;
    auto bytes = gameshared::encode_zone_progress_event(event).value();
    enqueue_locked(bytes, ticks);
    reserved_payload_ -= it->second.size;
    reserved_frames_ -= 154 + it->second.size + ack_reserved;
    reservations_.erase(it);
    return bytes;
}
std::optional<std::pair<JournalEntry, LeaseProof>> OutboxJournal::transport_read() {
    using namespace std::chrono_literals;
    std::lock_guard lock(gate_);
    require(!faulted_ && bool(authority_.capture), "authoritative lease required");
    auto a = authority_.capture(11s);
    // Without a proof right now (ZoneManager briefly without this zone's entry) there is nothing to send
    // yet; the sender polls again. Throwing here failed the placement for good on a transient refusal.
    if (!a)
        return {};
    if (state_.pending.empty())
        return {};
    auto entry = state_.pending.front();
    auto b = authority_.capture(11s);
    require(b && b->token == a->token && b->expiry_ms == a->expiry_ms && b->mode == a->mode &&
                b->holder == a->holder && b->request == a->request &&
                outbox_digest(b->identity) == outbox_digest(a->identity),
            "transport proof changed");
    return std::pair(std::move(entry), std::move(*b));
}
void OutboxJournal::enqueue(std::string_view bytes, std::int64_t ticks) {
    std::lock_guard lock(gate_);
    require(reservations_.empty() && operations_.empty(), "outstanding reservation");
    enqueue_locked(bytes, ticks);
}
void OutboxJournal::enqueue_locked(std::string_view bytes, std::int64_t ticks) {
    require(can_admit(ticks), "cannot admit event");
    fence(authority_);
    std::string payload;
    number(payload, ticks, 8);
    text(payload, bytes);
    payload += journal_sha256(bytes);
    append(JournalKind::enqueue, payload);
}
TerminalAck TerminalAck::validated(const gameshared::ZoneProgressEvent &event, bool recorded,
                                   std::string_view outcome, std::string_view response_id) {
    require(recorded && event.event_id == response_id && terminal(event.kind, outcome),
            "Response is not a known recorded terminal outcome.");
    return TerminalAck(event, outcome);
}
void OutboxJournal::acknowledge(const TerminalAck &ack) {
    std::lock_guard lock(gate_);
    fence(authority_);
    std::string payload;
    require(!state_.pending.empty() && state_.pending.front().event.kind == ack.kind,
            "Only the exact oldest event can be acknowledged.");
    text(payload, ack.id);
    number(payload, ack.sequence, 8);
    text(payload, ack.outcome);
    append(JournalKind::ack, payload);
}
void OutboxJournal::seal() {
    std::lock_guard lock(gate_);
    require(reservations_.empty() && operations_.empty(), "outstanding reservations");
    fence(authority_);
    std::string payload;
    number(payload, state_.last_event, 8);
    append(JournalKind::seal, payload);
}
} // namespace seamless::zone
