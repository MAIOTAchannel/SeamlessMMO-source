#pragma once
#include <functional>
#include <memory>
#include <mutex>
#include <seamless/common/dotnet_dictionary.hpp>
#include <seamless/gameshared/lifecycle_authority.hpp>

namespace seamless::zone {
using PlacementTuple = gameshared::ZoneTransferAdmissionTuple;
using LifecycleIdentity = gameshared::ZoneLifecyclePlacementIdentity;

// ZoneOutboxLifecycleRegistry.cs:12-21. The receive adapter creates one object per
// authenticated connection incarnation and invalidates its predicate on disconnect.
class TrustedOutboxConnection {
  public:
    using Check = std::function<bool(const PlacementTuple *)>;
    explicit TrustedOutboxConnection(Check check);
    bool current(const PlacementTuple *placement = nullptr) const { return check_(placement); }

  private:
    Check check_;
};
using OutboxConnection = std::shared_ptr<const TrustedOutboxConnection>;
struct ActiveLifecycle {
    PlacementTuple join;
    LifecycleIdentity identity;
};
enum class LifecycleAdoption { rejected, full, adopted, duplicate_exact };

class OutboxLifecycleRegistry {
  public:
    struct VersionedSnapshot {
        std::uint64_t revision;
        std::vector<ActiveLifecycle> entries;
    };

    explicit OutboxLifecycleRegistry(std::size_t maximum);
    LifecycleAdoption adopt(const ActiveLifecycle &entry, const OutboxConnection &connection);
    std::optional<ActiveLifecycle> active(const PlacementTuple &) const;
    std::optional<PlacementTuple> session(std::string_view session_id) const;
    bool has_session(std::string_view session_id) const;
    bool retire(const PlacementTuple &);
    std::vector<ActiveLifecycle> snapshot() const;
    std::optional<VersionedSnapshot> snapshot_if_changed(std::optional<std::uint64_t> known) const;
    std::size_t count() const;
    void dispose();

  private:
    std::vector<ActiveLifecycle> copy_active_locked() const;

    const std::size_t maximum_;
    mutable std::mutex gate_;
    common::DotnetDictionary<std::string, ActiveLifecycle, common::DotnetRuntime::unity_mono> active_;
    std::uint64_t revision_{};
    bool disposed_{};
};
} // namespace seamless::zone
