#pragma once
#include "wire.hpp"
#include <memory>

namespace seamless::lnl {
enum class ReleaseReason {
    completed,
    rejected,
    metadata_mismatch,
    expired,
    peer_invalidated,
    peer_disconnected,
    manager_stopped,
    policy_fault
};
struct Reservation {
    virtual ~Reservation() = default;
};
using Token = std::unique_ptr<Reservation>;
// Called under the manager lock. Policies must not call back into NetManager.
// Release hooks receive ownership after held packet storage has been purged.
class IChannelThreeFragmentPolicy {
  public:
    virtual ~IChannelThreeFragmentPolicy() = default;
    virtual bool can_receive(std::uint32_t peer) = 0;
    virtual Token try_reserve_reorder_window(std::uint32_t peer) = 0;
    virtual Token try_begin(std::uint32_t peer, unsigned id, unsigned count, View first) = 0;
    virtual bool try_retain(Reservation &, unsigned part, std::size_t bytes) = 0;
    virtual bool try_allocate_completed(Reservation &, std::size_t bytes) = 0;
    virtual bool is_expired(Reservation &) = 0;
    virtual void release(Token, ReleaseReason) = 0;
    virtual void release_reorder_window(Token, ReleaseReason) = 0;
};
} // namespace seamless::lnl
