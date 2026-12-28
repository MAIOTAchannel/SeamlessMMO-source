using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Seamless.ZoneProgress
{
    public sealed class ZoneOutboxIdentity
    {
        public ZoneOutboxIdentity(string zoneId, long runtimeGeneration, string userId, long sessionEpoch, string placementId)
        {
            ZoneProgressEventCodec.ValidateText(zoneId, 128, "Zone id");
            ZoneProgressEventCodec.ValidateText(userId, 128, "User id");
            if (runtimeGeneration <= 0 || sessionEpoch <= 0) throw new ArgumentOutOfRangeException("Generation and epoch must be positive.");
            ZoneId = zoneId; RuntimeGeneration = runtimeGeneration; UserId = userId; SessionEpoch = sessionEpoch;
            PlacementId = ZoneProgressEventCodec.CanonicalUuid(placementId);
        }
        public string ZoneId { get; private set; }
        public long RuntimeGeneration { get; private set; }
        public string UserId { get; private set; }
        public long SessionEpoch { get; private set; }
        public string PlacementId { get; private set; }
    }

    public sealed class ZoneOutboxLimits
    {
        public ZoneOutboxLimits(int maxPendingEvents, long maxPendingPayloadBytes, TimeSpan maxOldestAge, long maxJournalBytes)
        {
            if (maxPendingEvents <= 0 || maxPendingPayloadBytes <= 0 || maxOldestAge <= TimeSpan.Zero || maxJournalBytes <= 0) throw new ArgumentOutOfRangeException("All outbox limits must be positive.");
            MaxPendingEvents = maxPendingEvents; MaxPendingPayloadBytes = maxPendingPayloadBytes; MaxOldestAge = maxOldestAge; MaxJournalBytes = maxJournalBytes;
        }
        public int MaxPendingEvents { get; private set; }
        public long MaxPendingPayloadBytes { get; private set; }
        public TimeSpan MaxOldestAge { get; private set; }
        public long MaxJournalBytes { get; private set; }
    }

    public enum ZoneOutboxInspectionStatus { Complete, PartialTail, Invalid, UnavailableOrChanged, InspectionLimitExceeded }

    /// <summary>診断用の上限。単一の同期Read停止は外側のowned deadlineで制限する。</summary>
    public sealed class ZoneOutboxInspectionBounds
    {
        public ZoneOutboxInspectionBounds(long maxInputBytes, int maxFrames, TimeSpan maxDuration)
        {
            if (maxInputBytes <= 0 || maxFrames <= 0 || maxDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException("Inspection bounds must be positive.");
            MaxInputBytes = maxInputBytes; MaxFrames = maxFrames; MaxDuration = maxDuration;
        }
        public long MaxInputBytes { get; }
        public int MaxFrames { get; }
        public TimeSpan MaxDuration { get; }
    }

    /// <summary>不変の診断snapshot。所有権、修復、保存成功や復旧許可を発行しない。</summary>
    public sealed class ZoneOutboxInspectionResult
    {
        internal ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus status, long physicalLength)
        { Status = status; PhysicalLength = physicalLength; }
        internal ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus status, long physicalLength, ZoneOutboxIdentity identity, ZoneOutboxLimits limits,
            long lastGoodOffset, long frameSequence, long eventSequence, long utcTicks, int pendingCount, long payloadBytes, long reservedBytes, bool isSealed, byte[] hash)
            : this(status, physicalLength)
        {
            Identity = new ZoneOutboxIdentity(identity.ZoneId, identity.RuntimeGeneration, identity.UserId, identity.SessionEpoch, identity.PlacementId);
            Limits = new ZoneOutboxLimits(limits.MaxPendingEvents, limits.MaxPendingPayloadBytes, limits.MaxOldestAge, limits.MaxJournalBytes);
            LastGoodOffset = lastGoodOffset; LastFrameSequence = frameSequence; LastIssuedEventSequence = eventSequence; LastPersistedUtcTicks = utcTicks;
            PendingCount = pendingCount; PendingPayloadBytes = payloadBytes; ReservedFutureBytes = reservedBytes; IsSealed = isSealed;
            _lastHash = (byte[])hash.Clone();
        }
        private readonly byte[] _lastHash;
        public ZoneOutboxInspectionStatus Status { get; }
        public long PhysicalLength { get; }
        public bool HasValidatedState { get { return Identity != null; } }
        public bool RecoveryRequired { get { return Status == ZoneOutboxInspectionStatus.PartialTail; } }
        public ZoneOutboxIdentity Identity { get; }
        public ZoneOutboxLimits Limits { get; }
        public long? LastGoodOffset { get; }
        public long? LastFrameSequence { get; }
        public long? LastIssuedEventSequence { get; }
        public long? LastPersistedUtcTicks { get; }
        public int? PendingCount { get; }
        public long? PendingPayloadBytes { get; }
        public long? ReservedFutureBytes { get; }
        public bool? IsSealed { get; }
        public byte[] LastFrameHash { get { return _lastHash == null ? null : (byte[])_lastHash.Clone(); } }
    }

    public enum ZoneOutboxOwnershipMode { Active, Recovery }
    public interface IZoneOutboxOwnershipLease : IDisposable
    {
        ZoneOutboxIdentity Identity { get; }
        ZoneOutboxOwnershipMode Mode { get; }
        long FencingToken { get; }
        bool IsCurrent { get; }
    }

    /// <summary>Worker-only authority boundary. Implementations must never be reached from frame admission APIs.</summary>
    public interface IZoneOutboxAuthoritativeLease : IZoneOutboxOwnershipLease
    {
        bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof);
    }

    /// <summary>Immutable, exact authority snapshot attached to a transport read.</summary>
    public sealed class ZoneOutboxLeaseProof
    {
        internal ZoneOutboxLeaseProof(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, long fencingToken, string holderId, string requestId, DateTime expiresUtc)
        {
            Identity = new ZoneOutboxIdentity(identity.ZoneId, identity.RuntimeGeneration, identity.UserId, identity.SessionEpoch, identity.PlacementId);
            Mode = mode; FencingToken = fencingToken; HolderId = holderId; RequestId = requestId; ExpiresUtc = expiresUtc;
        }
        public ZoneOutboxIdentity Identity { get; private set; }
        public ZoneOutboxOwnershipMode Mode { get; private set; }
        public long FencingToken { get; private set; }
        public string HolderId { get; private set; }
        public string RequestId { get; private set; }
        public DateTime ExpiresUtc { get; private set; }
    }

    public interface IZoneOutboxWriteFaultInjector
    {
        void BeforeWrite();
        void BeforeFlush();
        void AfterFlush();
    }

    /// <summary>One-shot result of admission. It contains no mutable event data and is valid only for its issuing outbox.</summary>
    public sealed class ZoneOutboxReservation
    {
        internal ZoneOutboxReservation(ZoneDurableOutbox owner, long token, ZoneEventDraft draft, int payloadBytes, long enqueueBytes, long ackBytes)
        { Owner = owner; Token = token; Draft = draft; PayloadBytes = payloadBytes; EnqueueBytes = enqueueBytes; AckBytes = ackBytes; }
        internal ZoneDurableOutbox Owner { get; private set; }
        internal long Token { get; private set; }
        internal ZoneEventDraft Draft { get; private set; }
        internal int PayloadBytes { get; private set; }
        internal long EnqueueBytes { get; private set; }
        internal long AckBytes { get; private set; }
        internal bool Used { get; set; }
    }

    /// <summary>Opaque capacity claim for a future Gather request. It never receives an event id or journal sequence.</summary>
    internal sealed class ZoneOutboxOperationPermitReservation
    {
        internal ZoneOutboxOperationPermitReservation(ZoneDurableOutbox owner, long token, int payloadBytes, long enqueueBytes, long ackBytes)
        { Owner = owner; Token = token; PayloadBytes = payloadBytes; EnqueueBytes = enqueueBytes; AckBytes = ackBytes; }
        internal ZoneDurableOutbox Owner { get; }
        internal long Token { get; }
        internal int PayloadBytes { get; }
        internal long EnqueueBytes { get; }
        internal long AckBytes { get; }
        internal bool Used { get; set; }
    }

    public sealed class ZoneOutboxPendingEvent
    {
        internal ZoneOutboxPendingEvent(ZoneProgressEvent progressEvent, byte[] bytes)
        { Event = progressEvent; _transportBytes = Copy(bytes); }
        private readonly byte[] _transportBytes;
        public ZoneProgressEvent Event { get; private set; }
        public byte[] TransportBytes { get { return Copy(_transportBytes); } }
        private static byte[] Copy(byte[] source) { byte[] result = new byte[source.Length]; Buffer.BlockCopy(source, 0, result, 0, source.Length); return result; }
    }

    /// <summary>Only proves that an Enqueue Flush(true) completed before ownership fencing was observed.</summary>
    public sealed class ZoneOutboxPersistedButFencedException : InvalidOperationException
    {
        internal ZoneOutboxPersistedButFencedException(ZoneProgressEvent value, byte[] bytes)
            : base("The enqueue was durably flushed but ownership was fenced before success could be admitted.")
        { Event = value; _transportBytes = Copy(bytes); }
        public ZoneProgressEvent Event { get; private set; }
        public byte[] TransportBytes { get { return Copy(_transportBytes); } }
        private readonly byte[] _transportBytes;
        private static byte[] Copy(byte[] source) { byte[] copy = new byte[source.Length]; Buffer.BlockCopy(source, 0, copy, 0, source.Length); return copy; }
    }

    /// <summary>Opaque acknowledgement token. Gateway validation is the only intended factory boundary.</summary>
    public sealed class ZoneOutboxTerminalAck
    {
        private ZoneOutboxTerminalAck(string eventId, long eventSequence, ZoneProgressEventKind eventKind, bool recorded, string disposition)
        { EventId = eventId; EventSequence = eventSequence; EventKind = eventKind; Recorded = recorded; Disposition = disposition; }
        internal string EventId { get; private set; }
        internal long EventSequence { get; private set; }
        internal ZoneProgressEventKind EventKind { get; private set; }
        private bool Recorded { get; set; }
        internal string Disposition { get; private set; }
        internal static ZoneOutboxTerminalAck CreateForValidatedTerminalResponse(ZoneProgressEvent value, bool recorded, string outcome, string responseEventId)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            if (!recorded || !string.Equals(value.EventId, responseEventId, StringComparison.Ordinal) || !IsKnownTerminalOutcome(value.EventKind, outcome)) throw new ArgumentException("Response is not a known recorded terminal outcome.");
            return new ZoneOutboxTerminalAck(value.EventId, value.EventSequence, value.EventKind, true, outcome);
        }

        internal static bool IsKnownTerminalOutcome(ZoneProgressEventKind kind, string outcome)
        {
            if (kind == ZoneProgressEventKind.EnemyKilled) return outcome == "Ok" || outcome == "UnknownEnemy" || outcome == "LimitReached" || outcome == "PlacementNotRegistered" || outcome == "PlacementMismatch" || outcome == "PlacementInactive";
            return kind == ZoneProgressEventKind.ZoneVisited && (outcome == "Ok" || outcome == "NoChange" || outcome == "LimitReached" || outcome == "PlacementNotRegistered" || outcome == "PlacementMismatch" || outcome == "PlacementInactive");
        }

        internal bool MatchesTerminalEvent(ZoneProgressEvent value)
        {
            return Recorded && value != null && EventId == value.EventId && EventSequence == value.EventSequence && EventKind == value.EventKind && IsKnownTerminalOutcome(value.EventKind, Disposition);
        }
    }

    /// <summary>
    /// Placement-scoped append-only journal. All mutation is serialized by this instance and flushed before reporting success.
    /// CommitReserved is a persistence-worker API; this primitive never schedules or blocks Unity's frame thread itself.
    /// </summary>
    public sealed class ZoneDurableOutbox : IDisposable
    {
        private const byte Header = 0, Enqueue = 1, Ack = 2, SealFrame = 3;
        private const byte FrameVersion = 1;
        private const int HashBytes = 32;
        // The authenticated prefix prevents a corrupted middle length from being mistaken for a torn final frame.
        private const int FrameCoreBytes = 1 + 1 + 8 + 4 + HashBytes;
        private const int FramePrefixBytes = FrameCoreBytes + HashBytes;
        private const int FrameOverhead = FramePrefixBytes + HashBytes;
        private const int MaxFramePayloadBytes = ZoneProgressEventCodec.MaxEncodedBytes + 512;
        private static readonly byte[] ZeroHash = new byte[HashBytes];

        private readonly object _gate = new object();
        private readonly string _path;
        private readonly IZoneOutboxOwnershipLease _lease;
        private readonly ZoneOutboxIdentity _leaseIdentity;
        private readonly ZoneOutboxOwnershipMode _leaseMode;
        private readonly long _fencingToken;
        private readonly IZoneOutboxUuidSource _uuidSource;
        private readonly IZoneOutboxWriteFaultInjector _faults;
        private readonly FileStream _lockStream;
        private readonly FileStream _stream;
        private readonly List<Entry> _pending = new List<Entry>();
        private readonly HashSet<string> _issuedEventIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<long, ZoneOutboxReservation> _reservations = new Dictionary<long, ZoneOutboxReservation>();
        private readonly Dictionary<long, ZoneOutboxOperationPermitReservation> _operationPermitReservations = new Dictionary<long, ZoneOutboxOperationPermitReservation>();
        private byte[] _lastHash = Copy(ZeroHash);
        private long _lastFrameSequence;
        private long _lastIssuedEventSequence;
        private long _lastPersistedUtcTicks;
        private long _reservedPayloadBytes;
        private int _reservedCount;
        private long _reservedFutureBytes;
        private long _reservationToken;
        private bool _sealed;
        private bool _faulted;
        private bool _disposed;
        private bool _leaseDetachedForRetirement;

        public ZoneOutboxIdentity Identity { get; private set; }
        public ZoneOutboxLimits Limits { get; private set; }

        private ZoneDurableOutbox(string path, ZoneOutboxIdentity identity, ZoneOutboxLimits limits, IZoneOutboxOwnershipLease lease,
            IZoneOutboxUuidSource uuidSource, IZoneOutboxWriteFaultInjector faults, FileStream lockStream, FileStream stream, LeaseSnapshot leaseSnapshot)
        {
            _path = path; Identity = identity; Limits = limits; _lease = lease; _leaseIdentity = CopyIdentity(leaseSnapshot.Identity); _leaseMode = leaseSnapshot.Mode; _fencingToken = leaseSnapshot.FencingToken; _uuidSource = uuidSource ?? new SystemZoneOutboxUuidSource(); _faults = faults;
            _lockStream = lockStream; _stream = stream;
        }

        public static ZoneDurableOutbox CreateNew(string path, ZoneOutboxIdentity identity, ZoneOutboxLimits limits, IZoneOutboxOwnershipLease lease,
            IZoneOutboxUuidSource uuidSource = null, IZoneOutboxWriteFaultInjector faults = null)
        {
            LeaseSnapshot leaseSnapshot = ValidateOpenArguments(path, identity, limits, lease); RequireAuthoritative(lease, TimeSpan.FromSeconds(5));
            FileStream lockStream = null; FileStream stream = null;
            try
            {
                if (leaseSnapshot.Mode != ZoneOutboxOwnershipMode.Active) throw new InvalidOperationException("A recovery lease cannot create a new outbox.");
                lockStream = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                ZoneDurableOutbox result = new ZoneDurableOutbox(path, identity, limits, lease, uuidSource, faults, lockStream, stream, leaseSnapshot);
                byte[] header = result.EncodeHeader();
                if (result.FrameSize(header.Length) + result.SealReservationBytes() > limits.MaxJournalBytes) throw new InvalidOperationException("Journal limit cannot contain its required header and seal.");
                result.AppendFrame(Header, header);
                result._reservedFutureBytes = result.SealReservationBytes();
                if (!result.LeaseCurrent() || !result.AuthorityCurrent(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Outbox ownership was lost before create completed.");
                return result;
            }
            catch
            {
                if (stream != null) stream.Dispose(); if (lockStream != null) lockStream.Dispose(); lease.Dispose(); throw;
            }
        }

        public static ZoneDurableOutbox OpenExisting(string path, ZoneOutboxIdentity identity, ZoneOutboxLimits limits, IZoneOutboxOwnershipLease lease,
            IZoneOutboxUuidSource uuidSource = null, IZoneOutboxWriteFaultInjector faults = null)
        {
            LeaseSnapshot leaseSnapshot = ValidateOpenArguments(path, identity, limits, lease); RequireAuthoritative(lease, TimeSpan.FromSeconds(5));
            FileStream lockStream = null; FileStream stream = null;
            try
            {
                lockStream = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                ZoneDurableOutbox result = new ZoneDurableOutbox(path, identity, limits, lease, uuidSource, faults, lockStream, stream, leaseSnapshot);
                result.Recover();
                if (!result.LeaseCurrent() || !result.AuthorityCurrent(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Outbox ownership was lost before recovery completed.");
                return result;
            }
            catch
            {
                if (stream != null) stream.Dispose(); if (lockStream != null) lockStream.Dispose(); lease.Dispose(); throw;
            }
        }

        /// <summary>sealed copy用。lease、writer、lock、修復を作らず、入力streamの所有権はcallerに残す。</summary>
        public static ZoneOutboxInspectionResult InspectReadOnly(Stream stream, ZoneOutboxIdentity expectedIdentity, ZoneOutboxLimits expectedLimits,
            ZoneOutboxInspectionBounds bounds, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (stream == null || expectedIdentity == null || expectedLimits == null || bounds == null) throw new ArgumentNullException("Inspection inputs are required.");
            long length = 0;
            try
            {
                if (!stream.CanRead || !stream.CanSeek || stream.CanWrite || stream.Position != 0) throw new ArgumentException("A seekable read-only stream at position zero is required.");
                length = stream.Length;
                if (length > expectedLimits.MaxJournalBytes) return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.Invalid, length);
                if (length > bounds.MaxInputBytes) return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.InspectionLimitExceeded, length);
                var state = new RecoveryState(expectedIdentity, expectedLimits); var watch = Stopwatch.StartNew();
                long lastGood = 0; int count = 0; bool sawHeader = false; bool partial = false;
                while (stream.Position < length)
                {
                    if (stream.Length != length) return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.UnavailableOrChanged, length);
                    if (cancellationToken.IsCancellationRequested || watch.Elapsed >= bounds.MaxDuration || count >= bounds.MaxFrames)
                        return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.InspectionLimitExceeded, length);
                    long frameStart = stream.Position; Frame frame;
                    try { frame = ReadFrame(stream); }
                    catch (EndOfStreamException)
                    {
                        if (!sawHeader || frameStart == 0) throw new InvalidDataException("Header is incomplete.");
                        partial = true; break;
                    }
                    ApplyRecoveredFrame(state, frame, sawHeader); sawHeader = true; lastGood = stream.Position; count++;
                }
                if (stream.Length != length) return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.UnavailableOrChanged, length);
                if (cancellationToken.IsCancellationRequested || watch.Elapsed >= bounds.MaxDuration)
                    return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.InspectionLimitExceeded, length);
                if (!sawHeader) throw new InvalidDataException("Journal has no header.");
                long reserved = RecoveryReservedBytes(state, partial ? lastGood : length);
                return new ZoneOutboxInspectionResult(partial ? ZoneOutboxInspectionStatus.PartialTail : ZoneOutboxInspectionStatus.Complete, length,
                    state.Identity, state.Limits, lastGood, state.LastFrameSequence, state.LastIssuedEventSequence, state.LastPersistedUtcTicks,
                    state.Pending.Count, RecoveredPayloadBytes(state), reserved, state.Sealed, state.LastHash);
            }
            catch (InvalidDataException) { return InspectionInvalidOrChanged(stream, length); }
            catch (OverflowException) { return InspectionInvalidOrChanged(stream, length); }
            catch (IOException) { return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.UnavailableOrChanged, length); }
            catch (ObjectDisposedException) { return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.UnavailableOrChanged, length); }
            catch (UnauthorizedAccessException) { return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.UnavailableOrChanged, length); }
        }

        private static ZoneOutboxInspectionResult InspectionInvalidOrChanged(Stream stream, long initialLength)
        {
            try
            {
                return new ZoneOutboxInspectionResult(stream.Length == initialLength ? ZoneOutboxInspectionStatus.Invalid : ZoneOutboxInspectionStatus.UnavailableOrChanged, initialLength);
            }
            catch (IOException) { return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.UnavailableOrChanged, initialLength); }
            catch (ObjectDisposedException) { return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.UnavailableOrChanged, initialLength); }
            catch (UnauthorizedAccessException) { return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.UnavailableOrChanged, initialLength); }
        }

        /// <summary>既存sealed copyをRead専用で開く。path/inventory/ACL/SHAは呼出側のprotected planで検証する。</summary>
        public static ZoneOutboxInspectionResult InspectExistingReadOnly(string path, ZoneOutboxIdentity expectedIdentity, ZoneOutboxLimits expectedLimits,
            ZoneOutboxInspectionBounds bounds, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    return InspectReadOnly(stream, expectedIdentity, expectedLimits, bounds, cancellationToken);
            }
            catch (IOException) { return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.UnavailableOrChanged, 0); }
            catch (UnauthorizedAccessException) { return new ZoneOutboxInspectionResult(ZoneOutboxInspectionStatus.UnavailableOrChanged, 0); }
        }

        public bool TryReserve(ZoneEventDraft draft, DateTime utcNow, out ZoneOutboxReservation reservation)
        {
            reservation = null;
            // This method is called by the Unity-side admission gate. A worker's Flush(true) must never stall it.
            if (!Monitor.TryEnter(_gate)) return false;
            try { return TryReserveLocked(draft, utcNow, out reservation); }
            finally { Monitor.Exit(_gate); }
        }

        private bool TryReserveLocked(ZoneEventDraft draft, DateTime utcNow, out ZoneOutboxReservation reservation)
        {
            reservation = null; ThrowIfDisposed();
            if (_faulted || draft == null || _sealed || _leaseMode != ZoneOutboxOwnershipMode.Active || !LeaseCurrent() || !AdmissionClockValid(utcNow)) return false;
            if (_pending.Count > 0 && utcNow.Ticks - _pending[0].UtcTicks >= Limits.MaxOldestAge.Ticks) return false;
            ZoneProgressEvent sample; byte[] bytes;
            try { sample = ZoneProgressEventCodec.Create(Identity, draft, draft.EventKind == ZoneProgressEventKind.ZoneVisited ? draft.TransferId : "00000000-0000-0000-0000-000000000000", 1); bytes = ZoneProgressEventCodec.Encode(sample); }
            catch (ArgumentException) { return false; }
            long enqueueBytes = FrameSize(EnqueuePayloadLength(bytes.Length)); long ackBytes = FrameSize(AckPayloadLength());
            if (_pending.Count + _reservedCount >= Limits.MaxPendingEvents || SafeAdd(_PendingPayloadBytes(), _reservedPayloadBytes, bytes.Length) > Limits.MaxPendingPayloadBytes || WouldExceedJournal(SafeAdd(enqueueBytes, ackBytes))) return false;
            long token = _reservationToken = CheckedIncrement(_reservationToken); reservation = new ZoneOutboxReservation(this, token, draft, bytes.Length, enqueueBytes, ackBytes);
            if (!LeaseCurrent()) return false;
            _reservations.Add(token, reservation); _reservedCount++; _reservedPayloadBytes = SafeAdd(_reservedPayloadBytes, bytes.Length); _reservedFutureBytes = SafeAdd(_reservedFutureBytes, SafeAdd(enqueueBytes, ackBytes));
            if (!LeaseCurrent()) { ReleaseReservation(reservation); reservation = null; return false; }
            return true;
        }

        /// <summary>Reserves only shared capacity for an opaque Gather permit; it never appends a journal frame or issues an event id.</summary>
        internal bool TryReserveOperationPermit(int frozenRequestByteCount, out ZoneOutboxOperationPermitReservation reservation)
        {
            reservation = null;
            if (frozenRequestByteCount < 1 || frozenRequestByteCount > 32 * 1024 || !Monitor.TryEnter(_gate)) return false;
            try
            {
                ThrowIfDisposed();
                if (_faulted || _sealed || _leaseMode != ZoneOutboxOwnershipMode.Active || !LeaseCurrent()) return false;
                long enqueueBytes = FrameSize(EnqueuePayloadLength(frozenRequestByteCount));
                long ackBytes = FrameSize(AckPayloadLength());
                if (_pending.Count + _reservedCount >= Limits.MaxPendingEvents || SafeAdd(_PendingPayloadBytes(), _reservedPayloadBytes, frozenRequestByteCount) > Limits.MaxPendingPayloadBytes || WouldExceedJournal(SafeAdd(enqueueBytes, ackBytes))) return false;
                long token = _reservationToken = CheckedIncrement(_reservationToken);
                reservation = new ZoneOutboxOperationPermitReservation(this, token, frozenRequestByteCount, enqueueBytes, ackBytes);
                _operationPermitReservations.Add(token, reservation); _reservedCount++; _reservedPayloadBytes = SafeAdd(_reservedPayloadBytes, frozenRequestByteCount); _reservedFutureBytes = SafeAdd(_reservedFutureBytes, SafeAdd(enqueueBytes, ackBytes));
                if (!LeaseCurrent()) { ReleaseOperationPermitReservation(reservation); reservation = null; return false; }
                return true;
            }
            finally { Monitor.Exit(_gate); }
        }

        /// <summary>Worker-only release for an opaque permit. No journal mutation is performed.</summary>
        internal void CancelOperationPermitReservation(ZoneOutboxOperationPermitReservation reservation)
        {
            lock (_gate)
            {
                EnsureMutable();
                if (!LeaseCurrent()) { Fault(); throw new InvalidOperationException("Outbox ownership was lost."); }
                EnsureOperationPermitReservation(reservation);
                ReleaseOperationPermitReservation(reservation); reservation.Used = true;
            }
        }

        /// <summary>Frame-thread admission primitive. The callback may only reserve runtime accounting and enqueue worker work.</summary>
        internal bool TryReserveAndEnqueue(ZoneEventDraft draft, DateTime utcNow, Func<ZoneOutboxReservation, bool> enqueue)
        {
            if (enqueue == null || !Monitor.TryEnter(_gate)) return false;
            try
            {
                ZoneOutboxReservation reservation;
                if (!TryReserveLocked(draft, utcNow, out reservation)) return false;
                try
                {
                    if (enqueue(reservation)) return true;
                }
                catch
                {
                    ReleaseReservation(reservation); reservation.Used = true; throw;
                }
                ReleaseReservation(reservation); reservation.Used = true;
                return false;
            }
            finally { Monitor.Exit(_gate); }
        }

        public void CancelReservation(ZoneOutboxReservation reservation)
        {
            // Cancellation has the same main-thread nonblocking boundary as admission.
            if (!Monitor.TryEnter(_gate)) throw new InvalidOperationException("Outbox persistence is busy; retry cancellation on the persistence worker.");
            try
            {
                EnsureMutable();
                if (!LeaseCurrent()) { Fault(); throw new InvalidOperationException("Outbox ownership was lost."); }
                EnsureReservation(reservation);
                if (!LeaseCurrent()) { Fault(); throw new InvalidOperationException("Outbox ownership was lost."); }
                ReleaseReservation(reservation); reservation.Used = true;
            }
            finally { Monitor.Exit(_gate); }
        }

        /// <summary>Call only on the bounded dedicated persistence worker after TryReserve returned true.</summary>
        public ZoneProgressEvent CommitReserved(ZoneOutboxReservation reservation, DateTime utcNow)
        {
            lock (_gate)
            {
                EnsureMutable(); EnsureReservation(reservation);
                if (_sealed || _leaseMode != ZoneOutboxOwnershipMode.Active || !LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5)) || !AdmissionClockValid(utcNow)) throw new InvalidOperationException("Outbox is sealed or its ownership, mode, or clock is no longer valid.");
                if (_pending.Count > 0 && utcNow.Ticks - _pending[0].UtcTicks >= Limits.MaxOldestAge.Ticks) throw new InvalidOperationException("The oldest pending event has reached its admission age limit.");
                if (_lastIssuedEventSequence == long.MaxValue) throw new OverflowException("Event sequence exhausted.");
                long sequence = _lastIssuedEventSequence + 1;
                string eventId = reservation.Draft.EventKind == ZoneProgressEventKind.ZoneVisited ? reservation.Draft.TransferId : _uuidSource.NewCanonicalUuid();
                ZoneProgressEvent value = ZoneProgressEventCodec.Create(Identity, reservation.Draft, eventId, sequence);
                if (_issuedEventIds.Contains(value.EventId)) throw new InvalidOperationException("Event id was already issued for this outbox.");
                byte[] bytes = ZoneProgressEventCodec.Encode(value);
                if (bytes.Length != reservation.PayloadBytes) { Fault(); throw new InvalidOperationException("Reservation payload size changed unexpectedly."); }
                byte[] payload = EncodeEnqueue(utcNow.Ticks, bytes);
                if (FrameSize(payload.Length) != reservation.EnqueueBytes) { Fault(); throw new InvalidOperationException("Reservation frame size changed unexpectedly."); }
                try { AppendFrame(Enqueue, payload); }
                catch { Fault(); throw; }
                if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) { Fault(); throw new ZoneOutboxPersistedButFencedException(value, bytes); }
                _lastIssuedEventSequence = sequence; _lastPersistedUtcTicks = utcNow.Ticks;
                _issuedEventIds.Add(value.EventId);
                ReleaseReservation(reservation); reservation.Used = true;
                _reservedFutureBytes = SafeAdd(_reservedFutureBytes, reservation.AckBytes);
                _pending.Add(new Entry(value, bytes, utcNow.Ticks, reservation.AckBytes));
                return value;
            }
        }

        public ZoneOutboxPendingEvent ReadOldestPending()
        {
            lock (_gate)
            {
                EnsureMutable();
                if (_pending.Count == 0) return null;
                Entry entry = _pending[0]; return new ZoneOutboxPendingEvent(entry.Event, entry.Bytes);
            }
        }

        /// <summary>Worker-only transport read. A remote lease must supply one frozen, exact authority proof.</summary>
        public ZoneOutboxPendingEvent TryReadOldestPendingForTransport(out ZoneOutboxLeaseProof proof)
        {
            lock (_gate)
            {
                EnsureMutable(); proof = null;
                IZoneOutboxAuthoritativeLease authority = _lease as IZoneOutboxAuthoritativeLease;
                if (authority == null) throw new InvalidOperationException("Transport reads require an authoritative lease capability.");
                if (!authority.TryRefreshAndCapture(TimeSpan.FromSeconds(11), out ZoneOutboxLeaseProof captured) || captured == null || !LeaseCurrent()) throw new InvalidOperationException("Outbox ownership was lost before transport read.");
                if (_pending.Count == 0) return null;
                Entry entry = _pending[0]; ZoneOutboxPendingEvent pending = new ZoneOutboxPendingEvent(entry.Event, entry.Bytes);
                if (!authority.TryRefreshAndCapture(TimeSpan.FromSeconds(11), out ZoneOutboxLeaseProof finalProof) || finalProof == null || !SameProof(captured, finalProof) || !LeaseCurrent()) throw new InvalidOperationException("Outbox ownership was lost during transport read.");
                proof = finalProof; return pending;
            }
        }

        public void AcknowledgeTerminal(ZoneOutboxTerminalAck acknowledgement)
        {
            lock (_gate)
            {
                EnsureMutable(); if (acknowledgement == null) throw new ArgumentNullException(nameof(acknowledgement));
                if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) { Fault(); throw new InvalidOperationException("Outbox ownership was lost."); }
                if (_pending.Count == 0) throw new InvalidOperationException("There is no pending event to acknowledge.");
                Entry oldest = _pending[0];
                if (!acknowledgement.MatchesTerminalEvent(oldest.Event))
                    throw new InvalidOperationException("Only the exact oldest event can be acknowledged.");
                try { AppendFrame(Ack, EncodeAck(acknowledgement)); }
                catch { Fault(); throw; }
                if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) { Fault(); throw new InvalidOperationException("Outbox ownership was lost after acknowledgement flush."); }
                _pending.RemoveAt(0); _reservedFutureBytes -= oldest.AckBytes;
            }
        }

        public void Seal()
        {
            lock (_gate)
            {
                EnsureMutable(); if (_sealed) throw new InvalidOperationException("Outbox is already sealed.");
                if (_reservations.Count != 0 || _operationPermitReservations.Count != 0) throw new InvalidOperationException("All reservations must be committed or canceled before sealing.");
                if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) { Fault(); throw new InvalidOperationException("Outbox ownership was lost."); }
                byte[] payload = new byte[8]; using (MemoryStream s = new MemoryStream(payload, true)) ZoneProgressEventCodec.WriteInt64(s, _lastIssuedEventSequence);
                if (FrameSize(payload.Length) > _reservedFutureBytes || SafeAdd(_stream.Length, _reservedFutureBytes) > Limits.MaxJournalBytes) { Fault(); throw new InvalidOperationException("Seal was not physically reserved."); }
                try { AppendFrame(SealFrame, payload); }
                catch { Fault(); throw; }
                if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) { Fault(); throw new InvalidOperationException("Outbox ownership was lost after seal flush."); }
                _reservedFutureBytes -= FrameSize(payload.Length); _sealed = true;
            }
        }

        public bool IsSealed { get { lock (_gate) return _sealed; } }
        public bool CloseEligible { get { lock (_gate) return _sealed && _pending.Count == 0 && !_faulted; } }
        /// <summary>Sealed journal の close 記録に渡せる最後の event sequence。空 journal は 0 です。</summary>
        internal long FinalEventSequence { get { lock (_gate) return _lastIssuedEventSequence; } }
        internal ZoneLifecycleOutboxSnapshot CaptureLifecycleSnapshot()
        {
            lock (_gate)
            {
                if (_disposed || _faulted) throw new InvalidOperationException("A live outbox is required.");
                long acknowledged = _pending.Count == 0 ? _lastIssuedEventSequence : _pending[0].Event.EventSequence - 1;
                var identity = new ZoneLifecyclePlacementIdentity(Identity.ZoneId, Identity.RuntimeGeneration,
                    Identity.UserId, Identity.SessionEpoch, Identity.PlacementId);
                return new ZoneLifecycleOutboxSnapshot(identity,
                    _sealed ? ZoneLifecycleOutboxSealState.Sealed : ZoneLifecycleOutboxSealState.Open,
                    _lastIssuedEventSequence, acknowledged, _sealed ? _lastIssuedEventSequence : -1);
            }
        }
        public int PendingCount { get { lock (_gate) return _pending.Count; } }
        public long PendingPayloadBytes { get { lock (_gate) return _PendingPayloadBytes(); } }

        /// <summary>
        /// Closes only the retired journal and its journal lock, then transfers the still-current
        /// placement lease to the lifecycle metadata obligation. This is a one-shot source-retirement
        /// operation; ordinary Dispose continues to own and dispose the lease.
        /// </summary>
        /// <summary>Journal path; the caller deletes it only after this outbox released its stream and lock.</summary>
        internal string JournalPath => _path;

        /// <summary>
        /// Releases the journal stream and lock of a recovered outbox whose Gateway recorded completion, keeping
        /// the placement lease for the caller to release after the files are gone. Unlike the retirement detach
        /// the outbox need not be sealed: a prepared placement completes over a journal it never opened.
        /// </summary>
        internal IZoneOutboxOwnershipLease DetachLeaseForRecoveryCompletion()
        {
            lock (_gate)
            {
                if (_disposed || _leaseDetachedForRetirement || _pending.Count != 0 || _faulted || !LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5)))
                    throw new InvalidOperationException("A current idle outbox is required for recovery completion.");
                _stream.Dispose();
                _lockStream.Dispose();
                if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Outbox ownership was lost while completing its recovery.");
                _leaseDetachedForRetirement = true;
                _disposed = true;
                return _lease;
            }
        }

        internal IZoneOutboxOwnershipLease DetachLeaseForLifecycleRetirement()
        {
            lock (_gate)
            {
                if (_disposed || _leaseDetachedForRetirement || !_sealed || _pending.Count != 0 || _faulted || !LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5)))
                    throw new InvalidOperationException("A current close-eligible outbox is required for lifecycle retirement.");
                _stream.Dispose();
                _lockStream.Dispose();
                if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Outbox ownership was lost while retiring its journal.");
                _leaseDetachedForRetirement = true;
                _disposed = true;
                return _lease;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return; _disposed = true;
                try { _stream.Dispose(); } finally { try { _lockStream.Dispose(); } finally { if (!_leaseDetachedForRetirement) _lease.Dispose(); } }
            }
        }

        private void Recover()
        {
            if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Outbox ownership was lost before recovery.");
            if (_stream.Length > Limits.MaxJournalBytes) throw new InvalidDataException("Journal exceeds its declared bound.");
            _stream.Position = 0; long lastGood = 0; bool sawHeader = false; var state = new RecoveryState(Identity, Limits);
            while (_stream.Position < _stream.Length)
            {
                long frameStart = _stream.Position; Frame frame;
                try { frame = ReadFrame(_stream); }
                catch (EndOfStreamException)
                {
                    if (!sawHeader || frameStart == 0) throw new InvalidDataException("Header is incomplete.");
                    if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Outbox ownership was lost before tail repair.");
                    _stream.SetLength(lastGood); _stream.Flush(true);
                    if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Outbox ownership was lost during tail repair.");
                    break;
                }
                ApplyRecoveredFrame(state, frame, sawHeader);
                sawHeader = true; lastGood = _stream.Position;
            }
            if (!sawHeader) throw new InvalidDataException("Journal has no header.");
            long reserved = RecoveryReservedBytes(state, _stream.Length);
            if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Outbox ownership was lost during recovery.");
            _pending.AddRange(state.Pending); _issuedEventIds.UnionWith(state.IssuedEventIds);
            _lastHash = state.LastHash; _lastFrameSequence = state.LastFrameSequence; _lastIssuedEventSequence = state.LastIssuedEventSequence;
            _lastPersistedUtcTicks = state.LastPersistedUtcTicks; _sealed = state.Sealed; _reservedFutureBytes = reserved;
        }

        private static void ApplyRecoveredFrame(RecoveryState state, Frame frame, bool sawHeader)
        {
            if (!sawHeader)
            {
                if (frame.Kind != Header || frame.Sequence != 0 || !ZoneProgressEventCodec.ByteEquals(frame.PreviousHash, ZeroHash)) throw new InvalidDataException("Invalid journal header.");
                DecodeAndValidateHeader(frame.Payload, state.Identity, state.Limits); state.LastHash = frame.Hash; state.LastFrameSequence = 0; return;
            }
            if (frame.Kind == Header || frame.Sequence != CheckedIncrement(state.LastFrameSequence) || !ZoneProgressEventCodec.ByteEquals(frame.PreviousHash, state.LastHash)) throw new InvalidDataException("Invalid journal sequence or chain.");
            if (frame.Kind == Enqueue)
            {
                if (state.Sealed) throw new InvalidDataException("Enqueue after seal.");
                long ticks; byte[] bytes; DecodeEnqueue(frame.Payload, out ticks, out bytes);
                ZoneProgressEvent value = ZoneProgressEventCodec.Decode(bytes);
                if (ticks < 0 || ticks > DateTime.MaxValue.Ticks || ticks < state.LastPersistedUtcTicks || state.Pending.Count >= state.Limits.MaxPendingEvents || SafeAdd(RecoveredPayloadBytes(state), bytes.Length) > state.Limits.MaxPendingPayloadBytes || value.EventSequence != CheckedIncrement(state.LastIssuedEventSequence) || !IdentityMatches(value, state.Identity) || state.IssuedEventIds.Contains(value.EventId)) throw new InvalidDataException("Invalid enqueue event.");
                state.LastIssuedEventSequence = value.EventSequence; state.LastPersistedUtcTicks = ticks;
                state.IssuedEventIds.Add(value.EventId);
                state.Pending.Add(new Entry(value, bytes, ticks, FrameOverhead + AckPayloadLength()));
            }
            else if (frame.Kind == Ack)
            {
                RecoveredAck ack = DecodeAck(frame.Payload);
                if (state.Pending.Count == 0 || state.Pending[0].Event.EventSequence != ack.EventSequence || !string.Equals(state.Pending[0].Event.EventId, ack.EventId, StringComparison.Ordinal) || !ZoneOutboxTerminalAck.IsKnownTerminalOutcome(state.Pending[0].Event.EventKind, ack.Disposition)) throw new InvalidDataException("Invalid acknowledgement.");
                state.Pending.RemoveAt(0);
            }
            else if (frame.Kind == SealFrame)
            {
                if (state.Sealed) throw new InvalidDataException("Duplicate seal.");
                if (frame.Payload.Length != 8) throw new InvalidDataException("Invalid seal.");
                long last = ReadInt64(frame.Payload, 0); if (last != state.LastIssuedEventSequence) throw new InvalidDataException("Seal sequence mismatch."); state.Sealed = true;
            }
            else throw new InvalidDataException("Unknown journal frame kind.");
            state.LastHash = frame.Hash; state.LastFrameSequence = frame.Sequence;
        }

        private void AppendFrame(byte kind, byte[] payload)
        {
            if (payload == null || payload.Length > MaxFramePayloadBytes) throw new InvalidDataException("Invalid frame payload.");
            if (!LeaseCurrent() || !AuthorityCurrent(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Outbox ownership was lost.");
            if (kind == Header && _stream.Length != 0) throw new InvalidOperationException("Journal header can only be first.");
            long sequence = kind == Header ? 0 : CheckedIncrement(_lastFrameSequence); byte[] prefix = new byte[FramePrefixBytes + payload.Length];
            prefix[0] = kind; prefix[1] = FrameVersion; WriteInt64(prefix, 2, sequence); WriteInt32(prefix, 10, payload.Length); Buffer.BlockCopy(_lastHash, 0, prefix, 14, HashBytes); Buffer.BlockCopy(HashPrefix(prefix), 0, prefix, FrameCoreBytes, HashBytes); Buffer.BlockCopy(payload, 0, prefix, FramePrefixBytes, payload.Length);
            byte[] hash = Sha256(prefix); byte[] complete = new byte[prefix.Length + HashBytes]; Buffer.BlockCopy(prefix, 0, complete, 0, prefix.Length); Buffer.BlockCopy(hash, 0, complete, prefix.Length, HashBytes);
            if (SafeAdd(_stream.Length, complete.Length) > Limits.MaxJournalBytes) throw new InvalidOperationException("Journal limit exceeded.");
            if (_faults != null) _faults.BeforeWrite(); _stream.Write(complete, 0, complete.Length); if (_faults != null) _faults.BeforeFlush(); _stream.Flush(true); if (_faults != null) _faults.AfterFlush();
            _lastHash = hash; _lastFrameSequence = sequence;
        }

        private static Frame ReadFrame(Stream stream)
        {
            byte[] prefix = new byte[FramePrefixBytes]; ZoneProgressEventCodec.ReadExactly(stream, prefix, 0, prefix.Length);
            if (prefix[1] != FrameVersion || !ZoneProgressEventCodec.ByteEquals(HashPrefix(prefix), Slice(prefix, FrameCoreBytes, HashBytes))) throw new InvalidDataException("Invalid journal frame prefix.");
            int length = ReadInt32(prefix, 10); if (length < 0 || length > MaxFramePayloadBytes) throw new InvalidDataException("Invalid journal frame length.");
            if (length > stream.Length - stream.Position - HashBytes) throw new EndOfStreamException();
            byte[] payload = new byte[length]; ZoneProgressEventCodec.ReadExactly(stream, payload, 0, length); byte[] hash = new byte[HashBytes]; ZoneProgressEventCodec.ReadExactly(stream, hash, 0, hash.Length);
            byte[] total = new byte[prefix.Length + payload.Length]; Buffer.BlockCopy(prefix, 0, total, 0, prefix.Length); Buffer.BlockCopy(payload, 0, total, prefix.Length, payload.Length);
            if (!ZoneProgressEventCodec.ByteEquals(hash, Sha256(total))) throw new InvalidDataException("Journal frame hash mismatch.");
            byte[] previous = new byte[HashBytes]; Buffer.BlockCopy(prefix, 14, previous, 0, HashBytes); return new Frame(prefix[0], ReadInt64(prefix, 2), previous, payload, hash);
        }

        private byte[] EncodeHeader()
        {
            using (MemoryStream stream = new MemoryStream())
            {
                ZoneProgressEventCodec.WriteInt32(stream, 1); ZoneProgressEventCodec.WriteString(stream, Identity.ZoneId); ZoneProgressEventCodec.WriteInt64(stream, Identity.RuntimeGeneration); ZoneProgressEventCodec.WriteString(stream, Identity.UserId); ZoneProgressEventCodec.WriteInt64(stream, Identity.SessionEpoch); ZoneProgressEventCodec.WriteString(stream, Identity.PlacementId);
                ZoneProgressEventCodec.WriteInt32(stream, Limits.MaxPendingEvents); ZoneProgressEventCodec.WriteInt64(stream, Limits.MaxPendingPayloadBytes); ZoneProgressEventCodec.WriteInt64(stream, Limits.MaxOldestAge.Ticks); ZoneProgressEventCodec.WriteInt64(stream, Limits.MaxJournalBytes); return stream.ToArray();
            }
        }
        private static void DecodeAndValidateHeader(byte[] payload, ZoneOutboxIdentity identity, ZoneOutboxLimits limits)
        {
            try
            {
                using (MemoryStream stream = new MemoryStream(payload, false))
                {
                    if (ZoneProgressEventCodec.ReadInt32(stream) != 1) throw new InvalidDataException("Unsupported journal protocol.");
                    ZoneOutboxIdentity found = new ZoneOutboxIdentity(ZoneProgressEventCodec.ReadString(stream, 128), ZoneProgressEventCodec.ReadInt64(stream), ZoneProgressEventCodec.ReadString(stream, 128), ZoneProgressEventCodec.ReadInt64(stream), ZoneProgressEventCodec.ReadString(stream, 36));
                    ZoneOutboxLimits foundLimits = new ZoneOutboxLimits(ZoneProgressEventCodec.ReadInt32(stream), ZoneProgressEventCodec.ReadInt64(stream), new TimeSpan(ZoneProgressEventCodec.ReadInt64(stream)), ZoneProgressEventCodec.ReadInt64(stream));
                    if (stream.Position != stream.Length || !SameIdentity(found, identity) || !SameLimits(foundLimits, limits)) throw new InvalidDataException("Journal header does not match its requested contract.");
                }
            }
            catch (ArgumentException exception) { throw new InvalidDataException("Invalid journal header.", exception); }
            catch (EndOfStreamException exception) { throw new InvalidDataException("Invalid journal header.", exception); }
        }
        private static byte[] EncodeEnqueue(long ticks, byte[] bytes) { using (MemoryStream s = new MemoryStream()) { ZoneProgressEventCodec.WriteInt64(s, ticks); ZoneProgressEventCodec.WriteInt32(s, bytes.Length); s.Write(bytes, 0, bytes.Length); s.Write(Sha256(bytes), 0, HashBytes); return s.ToArray(); } }
        private static void DecodeEnqueue(byte[] payload, out long ticks, out byte[] bytes) { using (MemoryStream s = new MemoryStream(payload, false)) { ticks = ZoneProgressEventCodec.ReadInt64(s); int length = ZoneProgressEventCodec.ReadInt32(s); if (length < 1 || length > ZoneProgressEventCodec.MaxEncodedBytes || length > s.Length - s.Position - HashBytes) throw new InvalidDataException("Invalid enqueue payload."); bytes = new byte[length]; ZoneProgressEventCodec.ReadExactly(s, bytes, 0, length); byte[] hash = new byte[HashBytes]; ZoneProgressEventCodec.ReadExactly(s, hash, 0, hash.Length); if (s.Position != s.Length || !ZoneProgressEventCodec.ByteEquals(hash, Sha256(bytes))) throw new InvalidDataException("Invalid enqueue event hash."); } }
        private static byte[] EncodeAck(ZoneOutboxTerminalAck ack) { using (MemoryStream s = new MemoryStream()) { ZoneProgressEventCodec.WriteString(s, ZoneProgressEventCodec.CanonicalUuid(ack.EventId)); ZoneProgressEventCodec.WriteInt64(s, ack.EventSequence); ZoneProgressEventCodec.WriteString(s, ack.Disposition); return s.ToArray(); } }
        private static RecoveredAck DecodeAck(byte[] payload) { using (MemoryStream s = new MemoryStream(payload, false)) { RecoveredAck ack = new RecoveredAck(ZoneProgressEventCodec.ReadString(s, 36), ZoneProgressEventCodec.ReadInt64(s), ZoneProgressEventCodec.ReadString(s, 128)); if (ack.EventSequence <= 0 || string.IsNullOrWhiteSpace(ack.Disposition) || s.Position != s.Length) throw new InvalidDataException("Invalid acknowledgement frame."); ZoneProgressEventCodec.CanonicalUuid(ack.EventId); return ack; } }
        private int EnqueuePayloadLength(int eventBytes) { return 8 + 4 + eventBytes + HashBytes; }
        private static int AckPayloadLength() { return 4 + 36 + 8 + 4 + 128; }
        private long SealReservationBytes() { return FrameSize(8); }
        private long FrameSize(int payloadLength) { return FrameOverhead + payloadLength; }
        private bool WouldExceedJournal(long extra) { return SafeAdd(SafeAdd(_stream.Length, _reservedFutureBytes), extra) > Limits.MaxJournalBytes; }
        private long _PendingPayloadBytes() { long total = 0; for (int i = 0; i < _pending.Count; i++) total = SafeAdd(total, _pending[i].Bytes.Length); return total; }
        private bool AdmissionClockValid(DateTime utcNow) { return utcNow.Kind == DateTimeKind.Utc && (_lastPersistedUtcTicks == 0 || utcNow.Ticks >= _lastPersistedUtcTicks); }
        private bool IdentityMatches(ZoneProgressEvent value) { return value.UserId == Identity.UserId && value.SessionEpoch == Identity.SessionEpoch && value.PlacementId == Identity.PlacementId && value.ZoneId == Identity.ZoneId; }
        private bool EventAlreadyExists(string id) { for (int i = 0; i < _pending.Count; i++) if (_pending[i].Event.EventId == id) return true; return false; }
        private void EnsureReservation(ZoneOutboxReservation reservation) { if (reservation == null || reservation.Owner != this || reservation.Used || !_reservations.ContainsKey(reservation.Token)) throw new InvalidOperationException("Reservation is stale, foreign, or already consumed."); }
        private void EnsureOperationPermitReservation(ZoneOutboxOperationPermitReservation reservation) { if (reservation == null || reservation.Owner != this || reservation.Used || !_operationPermitReservations.ContainsKey(reservation.Token)) throw new InvalidOperationException("Operation permit reservation is stale, foreign, or already consumed."); }
        private void ReleaseReservation(ZoneOutboxReservation reservation) { _reservations.Remove(reservation.Token); _reservedCount--; _reservedPayloadBytes -= reservation.PayloadBytes; _reservedFutureBytes -= reservation.EnqueueBytes + reservation.AckBytes; }
        private void ReleaseOperationPermitReservation(ZoneOutboxOperationPermitReservation reservation) { _operationPermitReservations.Remove(reservation.Token); _reservedCount--; _reservedPayloadBytes -= reservation.PayloadBytes; _reservedFutureBytes -= reservation.EnqueueBytes + reservation.AckBytes; }
        private bool LeaseCurrent() { return _lease != null && _fencingToken > 0 && _lease.IsCurrent && _lease.FencingToken == _fencingToken && _lease.Mode == _leaseMode && SameIdentity(_lease.Identity, _leaseIdentity); }
        private bool AuthorityCurrent(TimeSpan minimumRemaining)
        {
            IZoneOutboxAuthoritativeLease authority = _lease as IZoneOutboxAuthoritativeLease;
            if (authority == null) return true;
            return authority.TryRefreshAndCapture(minimumRemaining, out ZoneOutboxLeaseProof proof) && proof != null;
        }
        private static void RequireAuthoritative(IZoneOutboxOwnershipLease lease, TimeSpan minimumRemaining)
        {
            IZoneOutboxAuthoritativeLease authority = lease as IZoneOutboxAuthoritativeLease;
            if (authority != null && (!authority.TryRefreshAndCapture(minimumRemaining, out ZoneOutboxLeaseProof proof) || proof == null)) throw new InvalidOperationException("Outbox ownership was rejected by its authority.");
        }
        private static bool SameProof(ZoneOutboxLeaseProof a, ZoneOutboxLeaseProof b)
        {
            return a != null && b != null && a.Mode == b.Mode && a.FencingToken == b.FencingToken && a.HolderId == b.HolderId && a.RequestId == b.RequestId && a.ExpiresUtc == b.ExpiresUtc && SameIdentity(a.Identity, b.Identity);
        }
        private void EnsureMutable() { ThrowIfDisposed(); if (_faulted) throw new InvalidOperationException("Outbox is faulted; reopen it under exclusive ownership."); }
        private void ThrowIfDisposed() { if (_disposed) throw new ObjectDisposedException(nameof(ZoneDurableOutbox)); }
        private void Fault() { _faulted = true; }
        private static LeaseSnapshot ValidateOpenArguments(string path, ZoneOutboxIdentity identity, ZoneOutboxLimits limits, IZoneOutboxOwnershipLease lease) { if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is required.", nameof(path)); if (identity == null || limits == null || lease == null) throw new ArgumentNullException(identity == null ? nameof(identity) : limits == null ? nameof(limits) : nameof(lease)); ZoneOutboxOwnershipMode mode = lease.Mode; long token = lease.FencingToken; if (!Enum.IsDefined(typeof(ZoneOutboxOwnershipMode), mode) || !lease.IsCurrent || token <= 0 || !SameIdentity(identity, lease.Identity)) throw new InvalidOperationException("Lease identity, mode, token, or current state is invalid."); return new LeaseSnapshot(CopyIdentity(identity), mode, token); }
        private static bool SameIdentity(ZoneOutboxIdentity a, ZoneOutboxIdentity b) { return a != null && b != null && a.ZoneId == b.ZoneId && a.RuntimeGeneration == b.RuntimeGeneration && a.UserId == b.UserId && a.SessionEpoch == b.SessionEpoch && a.PlacementId == b.PlacementId; }
        private static ZoneOutboxIdentity CopyIdentity(ZoneOutboxIdentity identity) { return new ZoneOutboxIdentity(identity.ZoneId, identity.RuntimeGeneration, identity.UserId, identity.SessionEpoch, identity.PlacementId); }
        private static bool SameLimits(ZoneOutboxLimits a, ZoneOutboxLimits b) { return a != null && b != null && a.MaxPendingEvents == b.MaxPendingEvents && a.MaxPendingPayloadBytes == b.MaxPendingPayloadBytes && a.MaxOldestAge == b.MaxOldestAge && a.MaxJournalBytes == b.MaxJournalBytes; }
        private static long CheckedIncrement(long value) { if (value == long.MaxValue) throw new OverflowException(); return value + 1; }
        private static long SafeAdd(long a, long b) { if (b > 0 && a > long.MaxValue - b) throw new OverflowException(); if (b < 0 && a < long.MinValue - b) throw new OverflowException(); return a + b; }
        private static long SafeAdd(long a, long b, long c) { return SafeAdd(SafeAdd(a, b), c); }
        private static byte[] Sha256(byte[] value) { using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(value); }
        private static byte[] HashPrefix(byte[] prefix) { byte[] core = Slice(prefix, 0, FrameCoreBytes); return Sha256(core); }
        private static byte[] Slice(byte[] source, int offset, int length) { byte[] copy = new byte[length]; Buffer.BlockCopy(source, offset, copy, 0, length); return copy; }
        private static byte[] Copy(byte[] source) { byte[] copy = new byte[source.Length]; Buffer.BlockCopy(source, 0, copy, 0, source.Length); return copy; }
        private static void WriteInt32(byte[] target, int offset, int value) { for (int i = 3; i >= 0; i--) target[offset + 3 - i] = (byte)(value >> (i * 8)); }
        private static void WriteInt64(byte[] target, int offset, long value) { unchecked { for (int i = 7; i >= 0; i--) target[offset + 7 - i] = (byte)(value >> (i * 8)); } }
        private static int ReadInt32(byte[] source, int offset) { return (source[offset] << 24) | (source[offset + 1] << 16) | (source[offset + 2] << 8) | source[offset + 3]; }
        private static long ReadInt64(byte[] source, int offset) { long value = 0; for (int i = 0; i < 8; i++) value = (value << 8) | source[offset + i]; return value; }
        private static long RecoveredPayloadBytes(RecoveryState state) { long total = 0; for (int i = 0; i < state.Pending.Count; i++) total = SafeAdd(total, state.Pending[i].Bytes.Length); return total; }
        private static bool IdentityMatches(ZoneProgressEvent value, ZoneOutboxIdentity identity) { return value.UserId == identity.UserId && value.SessionEpoch == identity.SessionEpoch && value.PlacementId == identity.PlacementId && value.ZoneId == identity.ZoneId; }
        private static long RecoveryReservedBytes(RecoveryState state, long logicalLength)
        {
            long reserved = state.Sealed ? 0 : FrameOverhead + 8;
            for (int i = 0; i < state.Pending.Count; i++) reserved = SafeAdd(reserved, state.Pending[i].AckBytes);
            if (SafeAdd(logicalLength, reserved) > state.Limits.MaxJournalBytes) throw new InvalidDataException("Journal leaves no room for a required seal.");
            return reserved;
        }
        private sealed class RecoveryState
        {
            internal RecoveryState(ZoneOutboxIdentity identity, ZoneOutboxLimits limits) { Identity = CopyIdentity(identity); Limits = limits; }
            internal readonly ZoneOutboxIdentity Identity;
            internal readonly ZoneOutboxLimits Limits;
            internal readonly List<Entry> Pending = new List<Entry>();
            internal readonly HashSet<string> IssuedEventIds = new HashSet<string>(StringComparer.Ordinal);
            internal byte[] LastHash = Copy(ZeroHash);
            internal long LastFrameSequence, LastIssuedEventSequence, LastPersistedUtcTicks;
            internal bool Sealed;
        }
        private sealed class LeaseSnapshot { internal LeaseSnapshot(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, long fencingToken) { Identity = identity; Mode = mode; FencingToken = fencingToken; } internal ZoneOutboxIdentity Identity; internal ZoneOutboxOwnershipMode Mode; internal long FencingToken; }
        private sealed class RecoveredAck { internal RecoveredAck(string eventId, long eventSequence, string disposition) { EventId = eventId; EventSequence = eventSequence; Disposition = disposition; } internal string EventId; internal long EventSequence; internal string Disposition; }
        private sealed class Entry { internal Entry(ZoneProgressEvent value, byte[] bytes, long ticks, long ackBytes) { Event = value; Bytes = Copy(bytes); UtcTicks = ticks; AckBytes = ackBytes; } internal ZoneProgressEvent Event; internal byte[] Bytes; internal long UtcTicks; internal long AckBytes; }
        private sealed class Frame { internal Frame(byte kind, long sequence, byte[] previousHash, byte[] payload, byte[] hash) { Kind = kind; Sequence = sequence; PreviousHash = previousHash; Payload = payload; Hash = hash; } internal byte Kind; internal long Sequence; internal byte[] PreviousHash; internal byte[] Payload; internal byte[] Hash; }
    }
}
