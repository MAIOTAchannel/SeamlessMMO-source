using System;
using System.Collections.Generic;

/// <summary>Gateway が確定したフレンドまたは申請 1 件の表示状態。</summary>
public sealed class ClientFriendEntry
{
    public ClientFriendEntry(string userId, string state, string requesterUserId, long pairRevision, string zoneName, bool isOnline)
    {
        UserId = userId;
        State = state;
        RequesterUserId = requesterUserId;
        PairRevision = pairRevision;
        ZoneName = zoneName;
        IsOnline = isOnline;
    }

    public string UserId { get; }
    public string State { get; }
    public string RequesterUserId { get; }
    public long PairRevision { get; }
    public string ZoneName { get; }
    public bool IsOnline { get; }
}

/// <summary>Gateway が presence と共に返すフレンド候補。</summary>
public sealed class ClientFriendCandidate
{
    public ClientFriendCandidate(string userId, string zoneName, bool isOnline)
    {
        UserId = userId;
        ZoneName = zoneName;
        IsOnline = isOnline;
    }

    public string UserId { get; }
    public string ZoneName { get; }
    public bool IsOnline { get; }
}

/// <summary>
/// 接続 epoch に束縛したフレンド read model。begin/end が完全一致したときだけ live state を交換する。
/// </summary>
public sealed class ClientFriendState
{
    public const int ProtocolVersion = 1;
    public const int MaximumFriends = 100;
    public const int MaximumRequests = 100;

    private readonly List<ClientFriendEntry> _friends = new();
    private readonly List<ClientFriendEntry> _incoming = new();
    private readonly List<ClientFriendEntry> _outgoing = new();
    private readonly List<ClientFriendCandidate> _candidates = new();
    private PendingSnapshot _pendingSnapshot;
    private PendingCandidates _pendingCandidates;
    private int _epoch;
    private long _nextBatchSequence = 1;
    private long _revision;

    public bool IsAvailable { get; private set; }
    public bool HasCompleteSnapshot { get; private set; }
    public int Epoch => _epoch;
    public long Revision => _revision;
    public IReadOnlyList<ClientFriendEntry> Friends => _friends;
    public IReadOnlyList<ClientFriendEntry> Incoming => _incoming;
    public IReadOnlyList<ClientFriendEntry> Outgoing => _outgoing;
    public IReadOnlyList<ClientFriendCandidate> Candidates => _candidates;
    public event Action Changed;

    public void Activate(int epoch)
    {
        if (epoch <= 0 || _epoch == epoch)
            return;
        _epoch = epoch;
        _nextBatchSequence = 1;
        IsAvailable = true;
        ClearLive();
    }

    public void Invalidate()
    {
        if (_epoch == 0 && !IsAvailable && !HasCompleteSnapshot)
            return;
        _epoch = 0;
        _nextBatchSequence = 1;
        IsAvailable = false;
        ClearLive();
    }

    /// <summary>Gateway が read を返せなかった場合、古い complete state を表示し続けない。</summary>
    public void MarkUnknown()
    {
        if (IsAvailable)
            ClearLive();
    }

    public bool ApplySnapshotBegin(int epoch, FriendSnapshotBeginPacket packet)
    {
        if (!MatchesEpoch(epoch) || !ValidSnapshotBegin(packet) || packet.BatchSequence < _nextBatchSequence)
            return false;
        _pendingSnapshot = new PendingSnapshot(packet);
        _pendingCandidates = null;
        return true;
    }

    public bool ApplySnapshotEntry(int epoch, FriendSnapshotEntryPacket packet)
    {
        if (!MatchesEpoch(epoch) || _pendingSnapshot == null || !ValidSnapshotEntry(packet) ||
            packet.BatchSequence != _pendingSnapshot.Sequence || packet.Revision != _pendingSnapshot.Revision)
            return false;
        return _pendingSnapshot.TryAdd(packet);
    }

    public bool ApplySnapshotEnd(int epoch, FriendSnapshotEndPacket packet)
    {
        if (!MatchesEpoch(epoch) || _pendingSnapshot == null || packet == null ||
            packet.BatchSequence != _pendingSnapshot.Sequence || packet.Revision != _pendingSnapshot.Revision)
            return false;
        if (!ValidSnapshotEnd(packet) || !_pendingSnapshot.MatchesCounts(packet) || !_pendingSnapshot.IsComplete)
        {
            _pendingSnapshot = null;
            return false;
        }

        PendingSnapshot pending = _pendingSnapshot;
        _pendingSnapshot = null;
        AdvanceSequence(pending.Sequence);
        if (HasCompleteSnapshot && pending.Revision < _revision)
            return false;

        Replace(_friends, pending.Friends);
        Replace(_incoming, pending.Incoming);
        Replace(_outgoing, pending.Outgoing);
        _revision = pending.Revision;
        HasCompleteSnapshot = true;
        Changed?.Invoke();
        return true;
    }

    public bool ApplyCandidateBegin(int epoch, FriendCandidateBeginPacket packet)
    {
        if (!MatchesEpoch(epoch) || !ValidCandidateBegin(packet) || packet.BatchSequence < _nextBatchSequence)
            return false;
        _pendingCandidates = new PendingCandidates(packet);
        _pendingSnapshot = null;
        return true;
    }

    public bool ApplyCandidate(int epoch, FriendCandidatePacket packet)
    {
        if (!MatchesEpoch(epoch) || _pendingCandidates == null || !ValidCandidate(packet) ||
            packet.BatchSequence != _pendingCandidates.Sequence)
            return false;
        return _pendingCandidates.TryAdd(packet);
    }

    public bool ApplyCandidateEnd(int epoch, FriendCandidateEndPacket packet)
    {
        if (!MatchesEpoch(epoch) || _pendingCandidates == null || packet == null ||
            packet.BatchSequence != _pendingCandidates.Sequence)
            return false;
        if (!ValidCandidateEnd(packet) || packet.CandidateCount != _pendingCandidates.Count || !_pendingCandidates.IsComplete)
        {
            _pendingCandidates = null;
            return false;
        }

        PendingCandidates pending = _pendingCandidates;
        _pendingCandidates = null;
        AdvanceSequence(pending.Sequence);
        Replace(_candidates, pending.Entries);
        Changed?.Invoke();
        return true;
    }

    private bool MatchesEpoch(int epoch) => IsAvailable && _epoch != 0 && _epoch == epoch;

    private void ClearLive()
    {
        _pendingSnapshot = null;
        _pendingCandidates = null;
        _friends.Clear();
        _incoming.Clear();
        _outgoing.Clear();
        _candidates.Clear();
        _revision = 0;
        HasCompleteSnapshot = false;
        Changed?.Invoke();
    }

    private void AdvanceSequence(long sequence) => _nextBatchSequence = sequence == long.MaxValue ? long.MaxValue : sequence + 1;

    private static void Replace<T>(List<T> target, IReadOnlyList<T> source)
    {
        target.Clear();
        for (int index = 0; index < source.Count; index++)
            target.Add(source[index]);
    }

    private static bool ValidSnapshotBegin(FriendSnapshotBeginPacket packet)
        => packet != null && packet.ProtocolVersion == ProtocolVersion && packet.BatchSequence > 0 && packet.Revision >= 0 &&
           packet.FriendCount is >= 0 and <= MaximumFriends && packet.IncomingCount is >= 0 and <= MaximumRequests &&
           packet.OutgoingCount is >= 0 and <= MaximumRequests;

    private static bool ValidSnapshotEntry(FriendSnapshotEntryPacket packet)
        => packet != null && packet.ProtocolVersion == ProtocolVersion && packet.BatchSequence > 0 && packet.Revision >= 0 &&
           packet.Bucket is >= 0 and <= 2 && packet.EntryIndex >= 0 && packet.PairRevision > 0 &&
           ValidRequiredText(packet.UserId, 128) && ValidRequiredText(packet.State, 48) && ValidText(packet.RequesterUserId, 128) &&
           ValidText(packet.ZoneName, 128);

    private static bool ValidSnapshotEnd(FriendSnapshotEndPacket packet)
        => packet != null && packet.ProtocolVersion == ProtocolVersion && packet.BatchSequence > 0 && packet.Revision >= 0 &&
           packet.FriendCount is >= 0 and <= MaximumFriends && packet.IncomingCount is >= 0 and <= MaximumRequests &&
           packet.OutgoingCount is >= 0 and <= MaximumRequests;

    private static bool ValidCandidateBegin(FriendCandidateBeginPacket packet)
        => packet != null && packet.ProtocolVersion == ProtocolVersion && packet.BatchSequence > 0 &&
           packet.CandidateCount is >= 0 and <= MaximumFriends;

    private static bool ValidCandidate(FriendCandidatePacket packet)
        => packet != null && packet.ProtocolVersion == ProtocolVersion && packet.BatchSequence > 0 && packet.CandidateIndex >= 0 &&
           ValidRequiredText(packet.UserId, 128) && ValidText(packet.ZoneName, 128);

    private static bool ValidCandidateEnd(FriendCandidateEndPacket packet)
        => packet != null && packet.ProtocolVersion == ProtocolVersion && packet.BatchSequence > 0 &&
           packet.CandidateCount is >= 0 and <= MaximumFriends;

    internal static bool ValidText(string value, int maxLength)
    {
        if (value == null || value.Length > maxLength)
            return false;
        for (int index = 0; index < value.Length; index++)
        {
            if (char.IsSurrogate(value[index]) && (index + 1 >= value.Length || !char.IsSurrogatePair(value[index], value[index + 1])))
                return false;
            if (char.IsHighSurrogate(value[index]))
                index++;
        }
        return true;
    }

    private static bool ValidRequiredText(string value, int maxLength) => !string.IsNullOrEmpty(value) && ValidText(value, maxLength);

    private sealed class PendingSnapshot
    {
        private readonly ClientFriendEntry[] _friends;
        private readonly ClientFriendEntry[] _incoming;
        private readonly ClientFriendEntry[] _outgoing;
        private readonly HashSet<string> _users = new(StringComparer.Ordinal);

        public PendingSnapshot(FriendSnapshotBeginPacket packet)
        {
            Sequence = packet.BatchSequence;
            Revision = packet.Revision;
            _friends = new ClientFriendEntry[packet.FriendCount];
            _incoming = new ClientFriendEntry[packet.IncomingCount];
            _outgoing = new ClientFriendEntry[packet.OutgoingCount];
        }

        public long Sequence { get; }
        public long Revision { get; }
        public IReadOnlyList<ClientFriendEntry> Friends => _friends;
        public IReadOnlyList<ClientFriendEntry> Incoming => _incoming;
        public IReadOnlyList<ClientFriendEntry> Outgoing => _outgoing;
        public bool IsComplete => Complete(_friends) && Complete(_incoming) && Complete(_outgoing);

        public bool TryAdd(FriendSnapshotEntryPacket packet)
        {
            ClientFriendEntry[] entries = packet.Bucket == 0 ? _friends : packet.Bucket == 1 ? _incoming : _outgoing;
            if (packet.EntryIndex >= entries.Length || entries[packet.EntryIndex] != null || !_users.Add(packet.UserId))
                return false;
            entries[packet.EntryIndex] = new ClientFriendEntry(packet.UserId, packet.State, packet.RequesterUserId,
                packet.PairRevision, packet.ZoneName, packet.IsOnline);
            return true;
        }

        public bool MatchesCounts(FriendSnapshotEndPacket packet)
            => packet.FriendCount == _friends.Length && packet.IncomingCount == _incoming.Length && packet.OutgoingCount == _outgoing.Length;

        private static bool Complete(ClientFriendEntry[] entries)
        {
            for (int index = 0; index < entries.Length; index++)
                if (entries[index] == null)
                    return false;
            return true;
        }
    }

    private sealed class PendingCandidates
    {
        private readonly ClientFriendCandidate[] _entries;
        private readonly HashSet<string> _users = new(StringComparer.Ordinal);

        public PendingCandidates(FriendCandidateBeginPacket packet)
        {
            Sequence = packet.BatchSequence;
            _entries = new ClientFriendCandidate[packet.CandidateCount];
        }

        public long Sequence { get; }
        public int Count => _entries.Length;
        public IReadOnlyList<ClientFriendCandidate> Entries => _entries;
        public bool IsComplete
        {
            get
            {
                for (int index = 0; index < _entries.Length; index++)
                    if (_entries[index] == null)
                        return false;
                return true;
            }
        }

        public bool TryAdd(FriendCandidatePacket packet)
        {
            if (packet.CandidateIndex >= _entries.Length || _entries[packet.CandidateIndex] != null || !_users.Add(packet.UserId))
                return false;
            _entries[packet.CandidateIndex] = new ClientFriendCandidate(packet.UserId, packet.ZoneName, packet.IsOnline);
            return true;
        }
    }
}
