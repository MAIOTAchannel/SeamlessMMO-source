#pragma once
#include "placement_progress.hpp"
#include <map>
#include <optional>
#include <packets.hpp>
namespace seamless::gateway {
enum class RemotePlacementState {
  prepare,
  activate,
  await_ready,
  active,
  cancel,
  close_zero,
  close_normal,
  await_receipt,
  recovery
};
struct RemotePlacementAttempt {
  ProgressPlacement placement;
  std::int64_t zone_generation{}, attempt_generation{}, final_sequence{-1};
  bool prepare_only{};
  RemotePlacementState operation{};
};
struct PlacementCleanupProof {
  bool created{}, never_opened{}, sealed{}, storage_unknown{},
      existing_journal{}, cleanup_unknown{};
  bool clean() const {
    return created && never_opened && sealed && !storage_unknown &&
           !existing_journal && !cleanup_unknown;
  }
};
class RetiredPlacementProof {
  friend class ProgressPlacementBridge;
  using Tokens = std::map<std::string, std::string>;
  std::weak_ptr<Tokens> tokens_;
  const std::string token_;
  RetiredPlacementProof(const std::shared_ptr<Tokens> &, std::string token,
                        RemotePlacementAttempt, std::int64_t sequence,
                        std::string receipt);

public:
  const RemotePlacementAttempt close_attempt;
  const std::int64_t final_sequence;
  const std::string receipt_id;
  RetiredPlacementProof(const RetiredPlacementProof &) = delete;
  ~RetiredPlacementProof() { dispose(); }
  bool current() const;
  void dispose();
};
class ProgressPlacementBridge {
  struct Entry {
    RemotePlacementAttempt identity;
    RemotePlacementState state{RemotePlacementState::prepare};
    std::int64_t active_generation{};
    bool inflight{}, queued{}, cleanup{};
  };
  std::map<std::string, Entry> entries_;
  std::shared_ptr<RetiredPlacementProof::Tokens> receipts_ =
      std::make_shared<RetiredPlacementProof::Tokens>();
  unsigned limit_, pending_{}, inflight_{};
  std::function<std::string()> guid_;
  static bool charged(RemotePlacementState);
  bool transition(Entry &, RemotePlacementState);
  Entry *match(const RemotePlacementAttempt &);
  void erase(Entry &);

public:
  static constexpr unsigned default_limit = 32, maximum_limit = 32768;
  explicit ProgressPlacementBridge(std::function<std::string()> guid,
                                   unsigned limit = default_limit);
  std::optional<RemotePlacementAttempt>
  attempt(const RemoteProgressConsumer &, std::string zone,
          std::int64_t generation, std::string name, bool prepare_only = false);
  bool begin(const RemotePlacementAttempt &);
  std::optional<PlacementRequest> request(const RemotePlacementAttempt &) const;
  bool complete(const RemotePlacementAttempt &, std::string_view outcome);
  bool accept(const RemotePlacementAttempt &);
  void release(const RemotePlacementAttempt &);
  bool ready(const RemotePlacementAttempt &);
  bool adopt_transferred_active(
      const RemoteProgressConsumer &,
      const netpacket::packets::ZoneAdmissionCommitted2Packet &source,
      const netpacket::packets::ZoneAdmissionCommitted2Packet &destination);
  std::optional<RemotePlacementAttempt>
  close_zero(const RemotePlacementAttempt &, const PlacementCleanupProof &);
  std::optional<RemotePlacementAttempt>
  close_normal(const RemotePlacementAttempt &, std::int64_t sequence);
  bool retire_zero(const RemotePlacementAttempt &);
  // Drops an entry whose placement is proven closed elsewhere. Returns false
  // while a request for it is outstanding.
  bool forget(std::string_view auth, std::string_view placement);
  std::shared_ptr<RetiredPlacementProof>
  retire_normal(const RemotePlacementAttempt &, std::int64_t sequence,
                std::string receipt);
  std::optional<RemotePlacementState> state(std::string_view auth) const;
  unsigned outstanding() const { return inflight_; }
  unsigned pending_entries() const { return pending_; }
};
class Ports;
ProgressPlacementBridge &progress_placements(Ports &);
using PlacementCompletionHandler = std::function<void(
    const RemotePlacementAttempt &, std::string_view, bool, bool)>;
bool begin_progress_placement(Ports &, const RemotePlacementAttempt &,
                              PlacementCompletionHandler);
} // namespace seamless::gateway
