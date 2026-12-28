#pragma once
#include <seamless/zone/outbox_coordinators.hpp>

namespace seamless::zone {
// ZoneNormalCloseCoordinator.cs:49-215. The host calls drain_main_loop after delivering storage completions.
class PlacementNormalCloseCoordinator final : public DurableNormalCloseCoordinator {
  public:
    PlacementNormalCloseCoordinator(PlacementOutboxRuntime &, OutboxLifecycleRegistry &, std::size_t maximum);
    bool begin(const progress_wire::ZoneNormalCloseBegin2Packet &, const OutboxConnection &,
               std::optional<Ready> &) override;
    std::optional<Ready> dequeue_ready() override;
    bool has_placement(std::string_view) const override;
    bool allows_source_retirement(const progress_wire::ZoneSourceRetire2Packet &) const override;
    bool notify_source_retirement_accepted(const progress_wire::ZoneSourceRetire2Packet &) override;
    std::size_t count_for_tests() const override { return entries_.size(); }
    void drain_main_loop() override;
    void dispose() override;

  private:
    using Phase = gameshared::ZoneLifecycleAuthorityPhase;
    struct Entry {
        PlacementTuple tuple;
        std::string retirement;
        OutboxConnection peer;
        Phase expected = Phase::active;
        bool busy{}, fenced{}, sealed{}, ready{}, failed{};
        std::int64_t final{-1};
    };
    using Handle = std::shared_ptr<Entry>;
    bool exact(const Entry &) const;
    bool advance(const Handle &, Phase);
    static Ready packet(const Entry &);
    PlacementOutboxRuntime &runtime_;
    OutboxLifecycleRegistry &registry_;
    std::size_t maximum_;
    std::map<std::string, Handle, std::less<>> entries_;
    std::deque<Handle> results_;
    bool disposed_{};
};
} // namespace seamless::zone
