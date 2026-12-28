#pragma once
#include <array>
#include <atomic>
#include <cstdint>
#include <string_view>

namespace seamless::zone {
// Index and spelling match ZoneSourceRetirementDiagnostics.cs EventLabels.
enum class SourceRetirementEvent : std::size_t {
    RequestObserved,
    NormalCloseProofAbsent,
    ActiveSessionPeerMismatch,
    ConnectorUnavailable,
    OutboxPeerNotCurrent,
    TrustedContextAbsent,
    SwitchGateRejected,
    PacketInvalid,
    TrustedNotAuthenticated,
    CoordinatorDisposed,
    ExistingRequestRejected,
    ActiveLifecycleAbsent,
    ActiveLifecycleTupleMismatch,
    CapacityBlocked,
    GatherBlocked,
    RuntimePlacementAbsent,
    RuntimeNotAdmitting,
    ShutdownRequested,
    WorkerUnavailable,
    RetirementAlreadyReserved,
    RecoveryBlocked,
    LeaseMismatch,
    AuthorityGateRejected,
    SealOrFinalMismatch,
    ControlCapacityBlocked,
    OutstandingTicket,
    PendingPersist,
    RequestAcceptedNew,
    RequestAcceptedExisting,
    RequestAcceptedConfirmed,
    PhysicalCompleted,
    CleanupBlocked,
    CurrentAuthorityLost,
    LeaveClaimIssued,
    LocalLeaveException,
    ReceiptReady,
    ReceiptQueueBlocked,
    ReceiptQueued,
    ReceiptPeerUnavailable,
    ReceiptSendAccepted,
    ReceiptSendRejected,
    PersistRejected,
    Count
};
inline constexpr std::size_t source_retirement_event_count =
    static_cast<std::size_t>(SourceRetirementEvent::Count);
inline constexpr std::array<std::string_view, source_retirement_event_count> source_retirement_event_labels{
    "RequestObserved",
    "NormalCloseProofAbsent",
    "ActiveSessionPeerMismatch",
    "ConnectorUnavailable",
    "OutboxPeerNotCurrent",
    "TrustedContextAbsent",
    "SwitchGateRejected",
    "PacketInvalid",
    "TrustedNotAuthenticated",
    "CoordinatorDisposed",
    "ExistingRequestRejected",
    "ActiveLifecycleAbsent",
    "ActiveLifecycleTupleMismatch",
    "CapacityBlocked",
    "GatherBlocked",
    "RuntimePlacementAbsent",
    "RuntimeNotAdmitting",
    "ShutdownRequested",
    "WorkerUnavailable",
    "RetirementAlreadyReserved",
    "RecoveryBlocked",
    "LeaseMismatch",
    "AuthorityGateRejected",
    "SealOrFinalMismatch",
    "ControlCapacityBlocked",
    "OutstandingTicket",
    "PendingPersist",
    "RequestAcceptedNew",
    "RequestAcceptedExisting",
    "RequestAcceptedConfirmed",
    "PhysicalCompleted",
    "CleanupBlocked",
    "CurrentAuthorityLost",
    "LeaveClaimIssued",
    "LocalLeaveException",
    "ReceiptReady",
    "ReceiptQueueBlocked",
    "ReceiptQueued",
    "ReceiptPeerUnavailable",
    "ReceiptSendAccepted",
    "ReceiptSendRejected",
    "PersistRejected",
};
using SourceRetirementEventSnapshot = std::array<std::int64_t, source_retirement_event_count>;
// The C# events are process-wide. Individual reads are atomic; concurrent events may
// arrive between reads, as in AppendPrometheus. A snapshot never references owner-thread state.
class SourceRetirementDiagnostics {
  public:
    static void record(SourceRetirementEvent event) noexcept {
        auto i = static_cast<std::size_t>(event);
        if (i < counts_.size())
            counts_[i].fetch_add(1, std::memory_order_relaxed);
    }
    static bool reject(SourceRetirementEvent event) noexcept {
        record(event);
        return false;
    }
    static SourceRetirementEventSnapshot snapshot() noexcept {
        SourceRetirementEventSnapshot result{};
        for (std::size_t i = 0; i < counts_.size(); ++i)
            result[i] = counts_[i].load(std::memory_order_relaxed);
        return result;
    }

  private:
    inline static std::array<std::atomic<std::int64_t>, source_retirement_event_count> counts_{};
};
} // namespace seamless::zone
