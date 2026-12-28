using System;
using System.Collections.Generic;

/// <summary>
/// Accepted Gateway binding に属する remote guild v2 state の純粋な原子コミッタ。
/// MonoBehaviour と通信 peer を持たず、呼び出し側が accepted identity/generation を明示して入力を束縛する。
/// </summary>
public sealed class ClientGuildState
{
    public const int ProtocolVersion = 2;
    public const int MaximumMembers = 50;

    private ClientGuildIdentity _identity;
    private long _generation;
    private long _nextSequence;
    private bool _hasBinding;
    private bool _recoveryRequired;
    private PendingBatch _pending;
    private ClientGuildSnapshot _snapshot = ClientGuildSnapshot.Unknown;

    /// <summary>有効な accepted binding が存在するか。</summary>
    public bool HasBinding => _hasBinding;
    public ClientGuildIdentity Identity => _identity;
    public long Generation => _generation;
    /// <summary>次に受理できる batch sequence。long.MaxValue の完了後は 0。</summary>
    public long NextSequence => _nextSequence;
    /// <summary>現在世代で malformed batch を検出したため、外部の再同期が必要か。</summary>
    public bool RecoveryRequired => _recoveryRequired;
    public bool HasPendingBatch => _pending != null;
    public ClientGuildSnapshot Snapshot => _snapshot;

    /// <summary>完全な End で live snapshot が入れ替わったとき一度だけ発火する。</summary>
    public event Action Changed;

    /// <summary>
    /// accepted metadata を明示的に束縛します。strictly greater generation だけが live/pending を破棄して
    /// sequence を 1 へ戻します。同じ identity/generation の再通知は state を消去しません。
    /// </summary>
    public int Initialize(ClientGuildIdentity identity, long generation)
    {
        if (!identity.IsValid || generation <= 0)
            return 0;

        if (_hasBinding)
        {
            if (generation < _generation)
                return 0;
            if (generation == _generation)
                return _identity.Equals(identity) ? 1 : 0;
        }

        _identity = identity;
        _generation = generation;
        _hasBinding = true;
        _nextSequence = 1;
        _pending = null;
        _recoveryRequired = false;
        _snapshot = ClientGuildSnapshot.Unknown;
        return 1;
    }

    /// <summary>現在の accepted binding だけを明示的に無効化します。</summary>
    public int Invalidate(ClientGuildIdentity identity, long generation)
    {
        if (!MatchesBinding(identity, generation))
            return 0;

        _identity = default;
        _generation = 0;
        _hasBinding = false;
        _nextSequence = 0;
        _pending = null;
        _recoveryRequired = false;
        _snapshot = ClientGuildSnapshot.Unknown;
        return 1;
    }

    /// <summary>Begin を受理して pending batch を開始します。0 は old generation または拒否です。</summary>
    public int ApplyBegin(ClientGuildIdentity identity, long generation, GuildState2BeginPacket packet)
    {
        if (!MatchesBinding(identity, generation))
            return 0;
        // long.MaxValue の End を正常に受けた世代は exhausted。後続 frame は terminal の処理を
        // 妨げないよう、recovery latch を変更せず常に無作用で捨てる。
        if (_nextSequence == 0)
            return 0;
        if (_recoveryRequired || packet == null || !ValidBegin(packet) || _pending != null ||
            packet.BatchSequence != _nextSequence)
            return FailCurrentBatch();

        // ValidBegin が全ての packet string を scalar/UTF-8 制約まで検証してから初めて allocation する。
        _pending = new PendingBatch(packet);
        return 1;
    }

    /// <summary>Member を pending batch へ追加します。0 は live state を更新せず recovery を要求します。</summary>
    public int ApplyMember(ClientGuildIdentity identity, long generation, GuildState2MemberPacket packet)
    {
        if (!MatchesBinding(identity, generation))
            return 0;
        if (_nextSequence == 0)
            return 0;
        if (_recoveryRequired || packet == null || !ValidMember(packet) || _pending == null || !MatchesHeader(_pending, packet) ||
            packet.MemberIndex != _pending.Members.Count || packet.MemberIndex >= _pending.MemberCount ||
            (packet.MemberIndex == 0 && !string.Equals(packet.UserId, _pending.MasterUserId, StringComparison.Ordinal)) ||
            packet.JoinOrder <= _pending.LastJoinOrder || !_pending.Users.Add(packet.UserId))
            return FailCurrentBatch();

        _pending.LastJoinOrder = packet.JoinOrder;
        _pending.Members.Add(new ClientGuildMemberState(packet.UserId, packet.JoinOrder, packet.ZoneName, packet.IsOnline));
        return 1;
    }

    /// <summary>
    /// End が Begin と全 member に完全一致したときだけ immutable snapshot を一括で差し替えます。
    /// 戻り値 1 はコミット、0 は拒否です。
    /// </summary>
    public int ApplyEnd(ClientGuildIdentity identity, long generation, GuildState2EndPacket packet)
    {
        if (!MatchesBinding(identity, generation))
            return 0;
        if (_nextSequence == 0)
            return 0;
        if (_recoveryRequired || packet == null || !ValidEnd(packet) || _pending == null || !MatchesHeader(_pending, packet) ||
            packet.MemberCount != _pending.MemberCount || _pending.Members.Count != _pending.MemberCount)
            return FailCurrentBatch();

        ClientGuildSnapshot next = new ClientGuildSnapshot(
            _pending.GuildId,
            _pending.Name,
            _pending.MasterUserId,
            _pending.Revision,
            _pending.SourceOperationId,
            _pending.Members);

        // A fully validated, delayed state frame is benign.  It still occupies
        // its transport sequence, so consume it without changing live state or
        // asking for recovery; the following sequence can then be committed.
        if (_snapshot.IsKnown && _snapshot.HasGuild && next.HasGuild &&
            string.Equals(_snapshot.GuildId, next.GuildId, StringComparison.Ordinal) && next.Revision < _snapshot.Revision)
        {
            _pending = null;
            AdvanceSequence();
            return 0;
        }

        if (!CanCommit(next))
        {
            _pending = null;
            return 0;
        }

        _snapshot = next;
        _pending = null;
        AdvanceSequence();
        Changed?.Invoke();
        return 1;
    }

    private bool CanCommit(ClientGuildSnapshot next)
    {
        if (!_snapshot.IsKnown)
            return true;

        if (!next.HasGuild)
            return true;

        if (!_snapshot.HasGuild)
            return true;

        if (!string.Equals(_snapshot.GuildId, next.GuildId, StringComparison.Ordinal))
        {
            FailCurrentBatch();
            return false;
        }

        if (next.Revision < _snapshot.Revision)
            return false;

        if (next.Revision != _snapshot.Revision)
            return true;
        if (_snapshot.HasSameCanonicalGuild(next))
            return true;

        FailCurrentBatch();
        return false;
    }

    private int FailCurrentBatch()
    {
        _pending = null;
        _recoveryRequired = true;
        return 0;
    }

    private void AdvanceSequence() => _nextSequence = _nextSequence == long.MaxValue ? 0 : _nextSequence + 1;

    private bool MatchesBinding(ClientGuildIdentity identity, long generation)
        => _hasBinding && _generation == generation && _identity.Equals(identity);

    private static bool ValidBegin(GuildState2BeginPacket packet)
    {
        if (packet.ProtocolVersion != ProtocolVersion || packet.BatchSequence <= 0 || packet.MemberCount is < 0 or > MaximumMembers ||
            !GuildWireText.IsCanonicalOperationId(packet.SourceOperationId))
            return false;

        if (packet.MemberCount == 0)
            return packet.GuildId == string.Empty && packet.Name == string.Empty && packet.MasterUserId == string.Empty && packet.Revision == 0;

        return packet.Revision > 0 && GuildWireText.IsIdentifier(packet.GuildId) && GuildWireText.IsName(packet.Name) &&
            GuildWireText.IsIdentifier(packet.MasterUserId);
    }

    private static bool ValidMember(GuildState2MemberPacket packet)
        => packet.ProtocolVersion == ProtocolVersion && packet.BatchSequence > 0 && packet.Revision > 0 && packet.MemberIndex >= 0 &&
           packet.JoinOrder > 0 && GuildWireText.IsIdentifier(packet.GuildId) && GuildWireText.IsIdentifier(packet.UserId) &&
           GuildWireText.IsZoneName(packet.ZoneName);

    private static bool ValidEnd(GuildState2EndPacket packet)
        => packet.ProtocolVersion == ProtocolVersion && packet.BatchSequence > 0 && packet.MemberCount is >= 0 and <= MaximumMembers &&
           GuildWireText.IsCanonicalOperationId(packet.SourceOperationId) &&
           (packet.MemberCount == 0
               ? packet.GuildId == string.Empty && packet.Revision == 0
               : packet.Revision > 0 && GuildWireText.IsIdentifier(packet.GuildId));

    private static bool MatchesHeader(PendingBatch pending, GuildState2MemberPacket packet)
        => packet.BatchSequence == pending.Sequence && packet.Revision == pending.Revision &&
           string.Equals(packet.GuildId, pending.GuildId, StringComparison.Ordinal);

    private static bool MatchesHeader(PendingBatch pending, GuildState2EndPacket packet)
        => packet.BatchSequence == pending.Sequence && packet.Revision == pending.Revision &&
           string.Equals(packet.GuildId, pending.GuildId, StringComparison.Ordinal) &&
           string.Equals(packet.SourceOperationId, pending.SourceOperationId, StringComparison.Ordinal);

    private sealed class PendingBatch
    {
        public PendingBatch(GuildState2BeginPacket packet)
        {
            Sequence = packet.BatchSequence;
            GuildId = packet.GuildId;
            Revision = packet.Revision;
            Name = packet.Name;
            MasterUserId = packet.MasterUserId;
            MemberCount = packet.MemberCount;
            SourceOperationId = packet.SourceOperationId;
            Members = new List<ClientGuildMemberState>(packet.MemberCount);
            Users = new HashSet<string>(StringComparer.Ordinal);
        }

        public long Sequence { get; }
        public string GuildId { get; }
        public long Revision { get; }
        public string Name { get; }
        public string MasterUserId { get; }
        public int MemberCount { get; }
        public string SourceOperationId { get; }
        public List<ClientGuildMemberState> Members { get; }
        public HashSet<string> Users { get; }
        public long LastJoinOrder { get; set; }
    }
}

/// <summary>accepted session と対になる、token を含まない guild state input identity。</summary>
public readonly struct ClientGuildIdentity : IEquatable<ClientGuildIdentity>
{
    public ClientGuildIdentity(string userId, string authSessionId)
    {
        UserId = userId ?? string.Empty;
        AuthSessionId = authSessionId ?? string.Empty;
    }

    public string UserId { get; }
    public string AuthSessionId { get; }
    public bool IsValid => GuildWireText.IsIdentifier(UserId) && GuildWireText.IsCanonicalOperationId(AuthSessionId);

    public bool Equals(ClientGuildIdentity other) =>
        string.Equals(UserId, other.UserId, StringComparison.Ordinal) &&
        string.Equals(AuthSessionId, other.AuthSessionId, StringComparison.Ordinal);

    public override bool Equals(object obj) => obj is ClientGuildIdentity other && Equals(other);
    public override int GetHashCode() => ((UserId?.GetHashCode() ?? 0) * 397) ^ (AuthSessionId?.GetHashCode() ?? 0);
}

/// <summary>live guild state。End の成功時だけ新しい immutable instance に置換される。</summary>
public sealed class ClientGuildSnapshot
{
    private readonly IReadOnlyList<ClientGuildMemberState> _members;

    internal static ClientGuildSnapshot Unknown { get; } = new(false, string.Empty, string.Empty, string.Empty, 0, string.Empty,
        Array.Empty<ClientGuildMemberState>());

    internal ClientGuildSnapshot(string guildId, string name, string masterUserId, long revision, string sourceOperationId,
        IReadOnlyList<ClientGuildMemberState> members)
        : this(true, guildId, name, masterUserId, revision, sourceOperationId, Copy(members)) { }

    private ClientGuildSnapshot(bool isKnown, string guildId, string name, string masterUserId, long revision,
        string sourceOperationId, IReadOnlyList<ClientGuildMemberState> members)
    {
        IsKnown = isKnown;
        GuildId = guildId;
        Name = name;
        MasterUserId = masterUserId;
        Revision = revision;
        SourceOperationId = sourceOperationId;
        _members = members;
    }

    public bool IsKnown { get; }
    public bool HasGuild => GuildId.Length != 0;
    public string GuildId { get; }
    public string Name { get; }
    public string MasterUserId { get; }
    public long Revision { get; }
    public string SourceOperationId { get; }
    public IReadOnlyList<ClientGuildMemberState> Members => _members;

    internal bool HasSameCanonicalGuild(ClientGuildSnapshot other)
    {
        if (!string.Equals(GuildId, other.GuildId, StringComparison.Ordinal) || !string.Equals(Name, other.Name, StringComparison.Ordinal) ||
            !string.Equals(MasterUserId, other.MasterUserId, StringComparison.Ordinal) || Members.Count != other.Members.Count)
            return false;
        for (int index = 0; index < Members.Count; index++)
            if (!Members[index].HasSameCanonicalMember(other.Members[index]))
                return false;
        return true;
    }

    private static IReadOnlyList<ClientGuildMemberState> Copy(IReadOnlyList<ClientGuildMemberState> members)
    {
        var copy = new ClientGuildMemberState[members.Count];
        for (int index = 0; index < copy.Length; index++)
            copy[index] = members[index];
        return Array.AsReadOnly(copy);
    }
}

/// <summary>remote guild member の immutable live 値。presence は同 revision の overlay を許可する。</summary>
public sealed class ClientGuildMemberState
{
    public ClientGuildMemberState(string userId, long joinOrder, string zoneName, bool isOnline)
    {
        UserId = userId;
        JoinOrder = joinOrder;
        ZoneName = zoneName;
        IsOnline = isOnline;
    }

    public string UserId { get; }
    public long JoinOrder { get; }
    public string ZoneName { get; }
    public bool IsOnline { get; }

    internal bool HasSameCanonicalMember(ClientGuildMemberState other)
        => other != null && JoinOrder == other.JoinOrder && string.Equals(UserId, other.UserId, StringComparison.Ordinal);
}

internal static class GuildWireText
{
    private const int MaxIdentifierUtf16Length = 128;
    private const int MaxIdentifierUtf8Length = 512;
    private const int MaxNameUtf16Length = 24;
    private const int MaxNameUtf8Length = 96;

    internal static bool IsIdentifier(string value) => IsText(value, allowEmpty: false, MaxIdentifierUtf16Length, MaxIdentifierUtf8Length);
    internal static bool IsName(string value) => IsText(value, allowEmpty: false, MaxNameUtf16Length, MaxNameUtf8Length);
    internal static bool IsZoneName(string value) => IsText(value, allowEmpty: true, MaxIdentifierUtf16Length, MaxIdentifierUtf8Length);

    internal static bool IsCanonicalOperationId(string value)
    {
        if (value == string.Empty)
            return true;
        if (value == null || value.Length != 36)
            return false;

        bool nonZero = false;
        for (int index = 0; index < value.Length; index++)
        {
            if (index is 8 or 13 or 18 or 23)
            {
                if (value[index] != '-')
                    return false;
                continue;
            }

            char current = value[index];
            bool hex = current is >= '0' and <= '9' or >= 'a' and <= 'f';
            if (!hex)
                return false;
            nonZero |= current != '0';
        }

        return nonZero;
    }

    private static bool IsText(string value, bool allowEmpty, int maximumUtf16Length, int maximumUtf8Length)
    {
        if (value == null || value.Length > maximumUtf16Length || (!allowEmpty && value.Length == 0))
            return false;
        if (value.Length == 0)
            return true;
        if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[value.Length - 1]))
            return false;

        int utf8Length = 0;
        bool anyNonWhitespace = false;
        for (int index = 0; index < value.Length; index++)
        {
            char current = value[index];
            if (char.IsControl(current))
                return false;
            if (char.IsHighSurrogate(current))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]))
                    return false;
                utf8Length += 4;
                index++;
            }
            else if (char.IsLowSurrogate(current))
                return false;
            else
                utf8Length += current <= 0x7f ? 1 : current <= 0x7ff ? 2 : 3;

            if (utf8Length > maximumUtf8Length)
                return false;
            if (!char.IsWhiteSpace(current))
                anyNonWhitespace = true;
        }

        return allowEmpty || anyNonWhitespace;
    }
}
