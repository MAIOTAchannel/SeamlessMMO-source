using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;

/// <summary>Fixed aggregate observations only; events count attempts, never players or delivery acknowledgements.</summary>
public enum ZoneSourceRetirementEvent
{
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
}

/// <summary>Bounded source-retirement observations independent of Unity, transport and persistence.</summary>
public static class ZoneSourceRetirementDiagnostics
{
    public const int StageCount = 16;
    public const int MaximumSeries = (int)ZoneSourceRetirementEvent.Count + StageCount + 6;
    private static readonly long[] Events = new long[(int)ZoneSourceRetirementEvent.Count];
    private static readonly string[] EventLabels = { "RequestObserved", "NormalCloseProofAbsent", "ActiveSessionPeerMismatch", "ConnectorUnavailable", "OutboxPeerNotCurrent", "TrustedContextAbsent", "SwitchGateRejected", "PacketInvalid", "TrustedNotAuthenticated", "CoordinatorDisposed", "ExistingRequestRejected", "ActiveLifecycleAbsent", "ActiveLifecycleTupleMismatch", "CapacityBlocked", "GatherBlocked", "RuntimePlacementAbsent", "RuntimeNotAdmitting", "ShutdownRequested", "WorkerUnavailable", "RetirementAlreadyReserved", "RecoveryBlocked", "LeaseMismatch", "AuthorityGateRejected", "SealOrFinalMismatch", "ControlCapacityBlocked", "OutstandingTicket", "PendingPersist", "RequestAcceptedNew", "RequestAcceptedExisting", "RequestAcceptedConfirmed", "PhysicalCompleted", "CleanupBlocked", "CurrentAuthorityLost", "LeaveClaimIssued", "LocalLeaveException", "ReceiptReady", "ReceiptQueueBlocked", "ReceiptQueued", "ReceiptPeerUnavailable", "ReceiptSendAccepted", "ReceiptSendRejected", "PersistRejected" };
    private static readonly string[] StageLabels = { "Legacy", "LifecycleRecordedDeferred", "LifecycleRecordedPending", "LifecycleRecordedDurable", "RetirementAcceptedDeferred", "RetirementAcceptedPending", "RetirementAcceptedDurable", "PhysicalPending", "PhysicalDurable", "ReceiptReadyDeferred", "ReceiptReadyPending", "ReceiptReadyDurable", "ConfirmedDeferred", "ConfirmedPending", "ConfirmedDurable", "RecoveryRequired" };
    private sealed class Snapshot
    {
        internal readonly int[] Stages;
        internal readonly int LocalLeaves, ReceiptRetries;
        internal readonly long Sequence, Timestamp;
        internal Snapshot(int[] stages, int localLeaves, int receiptRetries, long sequence)
        { Stages = (int[])stages.Clone(); LocalLeaves = localLeaves; ReceiptRetries = receiptRetries;
          Sequence = sequence; Timestamp = Stopwatch.GetTimestamp(); }
    }
    private static Snapshot _snapshot;
    private static long _sequence;

    public static void Record(ZoneSourceRetirementEvent value)
    {
        int index = (int)value;
        if ((uint)index < (uint)Events.Length) Interlocked.Increment(ref Events[index]);
    }
    public static bool Reject(ZoneSourceRetirementEvent value) { Record(value); return false; }
    public static long Read(ZoneSourceRetirementEvent value)
    { int index = (int)value; return (uint)index < (uint)Events.Length ? Interlocked.Read(ref Events[index]) : 0; }

    /// <summary>Main-loop publication only. Missing/disposed coordinators invalidate gauges; HTTP never reads runtime state.</summary>
    public static void Publish(int[] stages, int localLeaves, int receiptRetries)
    {
        long sequence = Interlocked.Increment(ref _sequence);
        Volatile.Write(ref _snapshot, stages == null || stages.Length != StageCount ? null :
            new Snapshot(stages, localLeaves, receiptRetries, sequence));
    }

    /// <summary>Stale values retain their age. Absent gauges are omitted, never filled with successful zeros.
    /// Counter reset/process identity must be established externally; sequence alone is not a boot identifier.</summary>
    public static void AppendPrometheus(StringBuilder text)
    {
        for (int i = 0; i < Events.Length; i++)
            text.Append("zoneserver_source_retire_events_total{event=\"").Append(EventLabels[i]).Append("\"} ")
                .Append(Interlocked.Read(ref Events[i]).ToString(CultureInfo.InvariantCulture)).AppendLine();
        Snapshot snapshot = Volatile.Read(ref _snapshot);
        text.AppendLine("zoneserver_source_retire_schema 1");
        text.Append("zoneserver_source_retire_snapshot_available ").Append(snapshot == null ? "0" : "1").AppendLine();
        if (snapshot == null) return;
        text.Append("zoneserver_source_retire_snapshot_sequence ").Append(snapshot.Sequence.ToString(CultureInfo.InvariantCulture)).AppendLine();
        text.Append("zoneserver_source_retire_snapshot_age_seconds ").Append(
            ((Stopwatch.GetTimestamp() - snapshot.Timestamp) / (double)Stopwatch.Frequency).ToString("G9", CultureInfo.InvariantCulture)).AppendLine();
        for (int i = 0; i < StageCount; i++)
            text.Append("zoneserver_source_retire_obligations{stage=\"").Append(StageLabels[i]).Append("\"} ")
                .Append(snapshot.Stages[i].ToString(CultureInfo.InvariantCulture)).AppendLine();
        text.Append("zoneserver_source_retire_local_leaves ").Append(snapshot.LocalLeaves.ToString(CultureInfo.InvariantCulture)).AppendLine();
        text.Append("zoneserver_source_retire_receipt_retries ").Append(snapshot.ReceiptRetries.ToString(CultureInfo.InvariantCulture)).AppendLine();
    }
}
