#include <seamless/zone/outbox_lifecycle_registry.hpp>
#include <stdexcept>

namespace seamless::zone {
TrustedOutboxConnection::TrustedOutboxConnection(Check check) : check_(std::move(check)) {
    if (!check_)
        throw std::invalid_argument("missing connection authority");
}
OutboxLifecycleRegistry::OutboxLifecycleRegistry(std::size_t maximum) : maximum_(maximum) {
    if (!maximum_)
        throw std::invalid_argument("invalid lifecycle capacity");
}
LifecycleAdoption OutboxLifecycleRegistry::adopt(const ActiveLifecycle &entry,
                                                 const OutboxConnection &connection) {
    std::lock_guard lock(gate_);
    if (disposed_ || !connection)
        return LifecycleAdoption::rejected;
    ActiveLifecycle old;
    if (active_.try_get_value(entry.join.admission_attempt_id, old))
        return old.join == entry.join && old.identity == entry.identity && connection->current(&old.join)
                   ? LifecycleAdoption::duplicate_exact
                   : LifecycleAdoption::rejected;
    if (active_.count() >= maximum_)
        return LifecycleAdoption::full;
    if (!connection->current(&entry.join))
        return LifecycleAdoption::rejected;
    active_.add(entry.join.admission_attempt_id, entry);
    ++revision_;
    return LifecycleAdoption::adopted;
}
std::optional<ActiveLifecycle> OutboxLifecycleRegistry::active(const PlacementTuple &join) const {
    std::lock_guard lock(gate_);
    ActiveLifecycle entry;
    if (!disposed_ && active_.try_get_value(join.admission_attempt_id, entry) && entry.join == join)
        return entry;
    return {};
}
std::optional<PlacementTuple> OutboxLifecycleRegistry::session(std::string_view id) const {
    std::lock_guard lock(gate_);
    if (disposed_ || id.empty())
        return {};
    std::optional<PlacementTuple> match;
    for (const auto &e : active_.values()) {
        if (e.join.session_id != id)
            continue;
        if (match)
            return {};
        match = e.join;
        match->placement_id = e.identity.placement_id;
        match->zone_id = e.identity.zone_id;
        match->zone_generation = e.identity.zone_generation;
    }
    return match;
}
bool OutboxLifecycleRegistry::has_session(std::string_view id) const {
    std::lock_guard lock(gate_);
    if (disposed_ || id.empty())
        return false;
    for (const auto &e : active_.values())
        if (e.join.session_id == id)
            return true;
    return false;
}
bool OutboxLifecycleRegistry::retire(const PlacementTuple &join) {
    std::lock_guard lock(gate_);
    ActiveLifecycle entry;
    if (disposed_ || !active_.try_get_value(join.admission_attempt_id, entry) || entry.join != join)
        return false;
    active_.remove(join.admission_attempt_id);
    ++revision_;
    return true;
}
std::vector<ActiveLifecycle> OutboxLifecycleRegistry::snapshot() const {
    std::lock_guard lock(gate_);
    return copy_active_locked();
}
std::optional<OutboxLifecycleRegistry::VersionedSnapshot>
OutboxLifecycleRegistry::snapshot_if_changed(std::optional<std::uint64_t> known) const {
    std::lock_guard lock(gate_);
    if (known == revision_)
        return {};
    return VersionedSnapshot{revision_, copy_active_locked()};
}
std::vector<ActiveLifecycle> OutboxLifecycleRegistry::copy_active_locked() const {
    std::vector<ActiveLifecycle> entries;
    entries.reserve(active_.count());
    for (const auto &entry : active_.values())
        entries.push_back(entry);
    return entries;
}
std::size_t OutboxLifecycleRegistry::count() const {
    std::lock_guard lock(gate_);
    return active_.count();
}
void OutboxLifecycleRegistry::dispose() {
    std::lock_guard lock(gate_);
    disposed_ = true;
    active_.clear();
    ++revision_;
}
} // namespace seamless::zone
