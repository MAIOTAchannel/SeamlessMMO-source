using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace GatewayServer;

/// <summary>
/// パーティ 1 件のスナップショット（#29 対応 / #29-3 で不変化）。
///
/// **書き換えないこと。** 以前は可変で、呼び出し側がメンバー配列を直接いじってから
/// SaveParty で丸ごと上書きしていた。共有ストアでは読み出しが「コピー」になるため、
/// この形は 2 台が同時に読むと後書きが先書きを黙って消す。
/// 変更は必ず <see cref="IPartyStore"/> の単位操作を通す。
/// </summary>
internal sealed class PartyData
{
    public required string PartyId { get; init; }
    public required string LeaderUserId { get; init; }
    public required IReadOnlyList<string> Members { get; init; }

    /// <summary>
    /// このパーティの版。**採番するのはストアだけ**で、呼び出し側は読んだ値をそのまま
    /// 単位操作へ渡す。ストアはコミットのたびに 1 つ上げる。
    /// </summary>
    public long Revision { get; init; }
}

/// <summary>パーティ招待の永続化・共有データモデル（#29 対応）。</summary>
internal readonly record struct PartyInviteData(
    string PartyId,
    string FromUserId,
    DateTime ExpiresUtc,
    // Save のたびにストアが採番する identity。古い画面が読んだ招待を、新しい招待へ
    // 応答したものとして消さないために使う。既存の 3 引数呼び出しはそのまま使える。
    long Revision = 0,
    long PartyRevision = 0);

/// <summary>
/// 単位操作が前提を満たせなかった理由（#29-3）。
/// <see cref="PartyCommandResult"/> へそのまま写せる粒度にしてある。
/// 「なぜ駄目だったか」を握り潰すと、呼び出し側は定員超過と権限違反を
/// 同じ InvalidState にしてしまい、クライアントの表示が嘘になる。
/// </summary>
internal enum PartyWriteRejection
{
    None = 0,

    /// <summary>そのパーティはもう存在しない。</summary>
    PartyNotFound = 1,

    /// <summary>定員に達している。</summary>
    PartyFull = 2,

    /// <summary>そのユーザーは既にどこかのパーティに所属している。</summary>
    UserAlreadyInParty = 3,

    /// <summary>対象がそのパーティのメンバーではない。</summary>
    NotAMember = 4,

    /// <summary>その ID のパーティが既にある（採番の衝突）。</summary>
    PartyIdInUse = 5,
}

/// <summary>
/// パーティの単位操作 1 回分の結果（#29-3）。
/// </summary>
/// <param name="Outcome">成功したか、読み直すべきか、諦めるべきか。</param>
/// <param name="Rejection"><see cref="StoreWriteOutcome.Rejected"/> のときだけ意味を持つ理由。</param>
/// <param name="Party">コミット後のパーティ。解散した場合と、実体が無い場合は <c>null</c>。</param>
/// <param name="Disbanded">この操作の結果パーティが畳まれた場合は <c>true</c>。</param>
internal readonly record struct PartyWriteResult(
    StoreWriteOutcome Outcome,
    PartyWriteRejection Rejection,
    PartyData? Party,
    bool Disbanded)
{
    /// <summary>書けたか。</summary>
    public bool Committed => Outcome == StoreWriteOutcome.Committed;

    /// <summary>読み直して同じ判断からやり直すべきか。</summary>
    public bool ShouldReloadAndRetry => Outcome == StoreWriteOutcome.Stale;

    public static PartyWriteResult Ok(PartyData? party, bool disbanded = false)
        => new(StoreWriteOutcome.Committed, PartyWriteRejection.None, party, disbanded);

    public static PartyWriteResult Stale()
        => new(StoreWriteOutcome.Stale, PartyWriteRejection.None, null, false);

    public static PartyWriteResult Reject(PartyWriteRejection reason)
        => new(StoreWriteOutcome.Rejected, reason, null, false);
}

/// <summary>
/// パーティ状態を管理するストアインターフェース（#29 対応、#29-3 で単位操作化）。
/// 将来の複数 Gateway 構成（replicas &gt; 1）での外部ストア（Redis 等）への移行を可能にします。
///
/// **「読んで、判断して、書く」を呼び出し側に分割させない。**
/// 以前は可変な <see cref="PartyData"/> を配って SaveParty で丸ごと上書きさせていた。
/// 共有ストアでは読み出しがコピーになるため、2 台が同時に「定員 4 名の 3 人目」を読むと
/// 両方が加入を通し、後書きが先書きを消す。5 人パーティや幽霊メンバーができるのに
/// **例外は出ない**（＝気付けない）。
///
/// そこで状態を変える操作はすべて「読んだときの版（<see cref="PartyData.Revision"/>）を添えて
/// 1 往復で書く」形にした。版が食い違ったらストアが <see cref="StoreWriteOutcome.Stale"/> を返して
/// **書き込みを拒否する**。黙って上書きしない、というのがこの interface の唯一の約束。
///
/// <see cref="IChatRateLimitStore"/> や <see cref="ISessionOwnershipStore"/> と同じ理由で、
/// 判定と書き込みを分けていない。分けると 2 台が同時に「まだ枠がある」と見る。
///
/// 招待には、その招待を発行した時点のパーティ版と、ユーザーごとの招待版を記録する。
/// 承諾・辞退・sweep はこの identity を添えて消費するため、古い画面や古い列挙結果が
/// 置換された新しい招待を消すことはない。
/// </summary>
internal interface IPartyStore
{
    /// <summary>パーティを版つきで読みます。返る <see cref="PartyData"/> は不変です。</summary>
    bool TryGetParty(string partyId, [NotNullWhen(true)] out PartyData? party);

    /// <summary>ユーザーの所属パーティ ID を引きます。</summary>
    bool TryGetPartyIdByUser(string userId, [NotNullWhen(true)] out string? partyId);

    /// <summary>
    /// 新しいパーティを、リーダー 1 名だけの状態で作ります。所属索引もこの操作で張ります。
    /// 既に同じ ID がある場合と、リーダーが既にどこかへ所属している場合は拒否します。
    /// </summary>
    PartyWriteResult TryCreateParty(string partyId, string leaderUserId);

    /// <summary>
    /// メンバーを 1 名加えます。定員判定と所属索引の更新をこの中で済ませます。
    /// </summary>
    /// <param name="partyId">対象パーティ。</param>
    /// <param name="expectedRevision">呼び出し側が判断に使った版。</param>
    /// <param name="userId">加入するユーザー。</param>
    /// <param name="maxMembers">定員。</param>
    PartyWriteResult TryAddMember(string partyId, long expectedRevision, string userId, int maxMembers);

    /// <summary>
    /// メンバーを 1 名取り除きます。人数が減った結果の解散と、リーダーが抜けた場合の委譲までを
    /// この中で行います（＝呼び出し側に 3 回書かせない）。
    /// </summary>
    /// <param name="partyId">対象パーティ。</param>
    /// <param name="expectedRevision">呼び出し側が判断に使った版。</param>
    /// <param name="userId">抜けるユーザー。</param>
    /// <param name="preferredSuccessorUserId">
    /// リーダーが抜ける場合の委譲先。「オンラインの最古参」などの方針は呼び出し側が持つ。
    /// 削除後に残っていなければストアが先頭メンバーへ倒す（方針はここに置かない）。
    /// </param>
    /// <param name="disbandWhenAtMost">
    /// 削除後の人数がこの値以下なら解散する。パーティは 1、ギルドは 0 に当たる。
    /// </param>
    PartyWriteResult TryRemoveMember(
        string partyId,
        long expectedRevision,
        string userId,
        string? preferredSuccessorUserId,
        int disbandWhenAtMost);

    /// <summary>リーダーを移します。対象がメンバーでなければ拒否します。</summary>
    PartyWriteResult TrySetLeader(string partyId, long expectedRevision, string newLeaderUserId);

    /// <summary>
    /// パーティを畳み、所属索引も落とします。
    /// 版が上がっていれば拒否する（＝畳もうとしている間に誰かが加入していた）。
    /// </summary>
    PartyWriteResult TryDisband(string partyId, long expectedRevision);

    bool TryGetInvite(string userId, out PartyInviteData invite);

    /// <summary>
    /// 招待者が指定版のリーダーで、宛先が未所属であることを同じ原子操作で確認して保存する。
    /// 既存招待を置換した場合は、置換前の値を返す。
    /// </summary>
    bool TrySaveInvite(string userId, PartyInviteData invite, long expectedPartyRevision, DateTime nowUtc, out PartyInviteData? replacedInvite);

    /// <summary>
    /// 招待を破棄します。**戻り値が「自分が取った」の証拠**になるので、
    /// 2 台が同じ招待へ同時に応答しても片方しか先へ進めません。
    /// </summary>
    bool RemoveInvite(string userId);

    /// <summary>
    /// 指定した招待 identity だけを取得して削除する。read/delete を別 Gateway 間で
    /// 分けないため、二重応答と read 後の再招待の取り違えを防ぐ。
    /// </summary>
    bool TryConsumeInvite(
        string userId,
        string expectedPartyId,
        long expectedRevision,
        DateTime nowUtc,
        out PartyInviteData invite)
    {
        // 旧来のテスト用ストア互換。実運用の InMemory / Redis は必ず原子的な override を持つ。
        if (TryGetInvite(userId, out invite) &&
            string.Equals(invite.PartyId, expectedPartyId, StringComparison.Ordinal) &&
            invite.Revision == expectedRevision && RemoveInvite(userId))
            return true;
        invite = default;
        return false;
    }

    IEnumerable<KeyValuePair<string, PartyInviteData>> GetAllInvites();

    bool TryDisbandAbandonedParty(string partyId, long expectedRevision, DateTime nowUtc);
}

/// <summary>
/// 単一プロセス内でパーティ情報を保持するインメモリ実装。
///
/// 単一 Gateway では読んだ直後に書くのが常に自分だけなので
/// <see cref="StoreWriteOutcome.Stale"/> は返らず、**従来とまったく同じ挙動**になる。
/// 版の検査を入れてあるのは、共有ストアと同じ契約でテストできるようにするため。
/// </summary>
internal sealed class InMemoryPartyStore : IPartyStore
{
    private readonly Dictionary<string, PartyData> _parties = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _userParties = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PartyInviteData> _invites = new(StringComparer.Ordinal);

    public bool TryGetParty(string partyId, [NotNullWhen(true)] out PartyData? party)
    {
        lock (_gate) return _parties.TryGetValue(partyId, out party);
    }

    public bool TryGetPartyIdByUser(string userId, [NotNullWhen(true)] out string? partyId)
    {
        lock (_gate) return _userParties.TryGetValue(userId, out partyId);
    }

    public PartyWriteResult TryCreateParty(string partyId, string leaderUserId)
    {
        lock (_gate)
        {
        if (_parties.ContainsKey(partyId))
            return PartyWriteResult.Reject(PartyWriteRejection.PartyIdInUse);
        if (_userParties.ContainsKey(leaderUserId))
            return PartyWriteResult.Reject(PartyWriteRejection.UserAlreadyInParty);

        var party = new PartyData
        {
            PartyId = partyId,
            LeaderUserId = leaderUserId,
            Members = new List<string> { leaderUserId },
            Revision = 1,
        };
        _parties[partyId] = party;
        _userParties[leaderUserId] = partyId;
        return PartyWriteResult.Ok(party);
        }
    }

    public PartyWriteResult TryAddMember(string partyId, long expectedRevision, string userId, int maxMembers)
    {
        lock (_gate)
        {
        // 所属済みの判定を先に置くのは、呼び出し側が返す結果の順序を従来から変えないため。
        if (_userParties.ContainsKey(userId))
            return PartyWriteResult.Reject(PartyWriteRejection.UserAlreadyInParty);
        if (!_parties.TryGetValue(partyId, out PartyData? party))
            return PartyWriteResult.Reject(PartyWriteRejection.PartyNotFound);
        if (party.Revision != expectedRevision)
            return PartyWriteResult.Stale();
        if (party.Members.Count >= maxMembers)
            return PartyWriteResult.Reject(PartyWriteRejection.PartyFull);

        var members = new List<string>(party.Members) { userId };
        var updated = new PartyData
        {
            PartyId = party.PartyId,
            LeaderUserId = party.LeaderUserId,
            Members = members,
            Revision = party.Revision + 1,
        };
        _parties[partyId] = updated;
        _userParties[userId] = partyId;
        return PartyWriteResult.Ok(updated);
        }
    }

    public PartyWriteResult TryRemoveMember(
        string partyId,
        long expectedRevision,
        string userId,
        string? preferredSuccessorUserId,
        int disbandWhenAtMost)
    {
        lock (_gate)
        {
        if (!_parties.TryGetValue(partyId, out PartyData? party))
            return PartyWriteResult.Reject(PartyWriteRejection.PartyNotFound);
        if (party.Revision != expectedRevision)
            return PartyWriteResult.Stale();
        if (!party.Members.Contains(userId))
            return PartyWriteResult.Reject(PartyWriteRejection.NotAMember);

        var members = new List<string>(party.Members);
        members.Remove(userId);
        _userParties.Remove(userId);

        if (members.Count <= disbandWhenAtMost)
        {
            foreach (string remaining in members)
                _userParties.Remove(remaining);
            _parties.Remove(partyId);
            return PartyWriteResult.Ok(null, disbanded: true);
        }

        string leader = party.LeaderUserId;
        if (string.Equals(leader, userId, StringComparison.Ordinal))
        {
            // 委譲先の方針は呼び出し側が持つ。ここは「残っていない相手へ倒さない」だけを守る。
            leader = preferredSuccessorUserId != null && members.Contains(preferredSuccessorUserId)
                ? preferredSuccessorUserId
                : members[0];
        }

        var updated = new PartyData
        {
            PartyId = party.PartyId,
            LeaderUserId = leader,
            Members = members,
            Revision = party.Revision + 1,
        };
        _parties[partyId] = updated;
        return PartyWriteResult.Ok(updated);
        }
    }

    public PartyWriteResult TrySetLeader(string partyId, long expectedRevision, string newLeaderUserId)
    {
        lock (_gate)
        {
        if (!_parties.TryGetValue(partyId, out PartyData? party))
            return PartyWriteResult.Reject(PartyWriteRejection.PartyNotFound);
        if (party.Revision != expectedRevision)
            return PartyWriteResult.Stale();
        if (!party.Members.Contains(newLeaderUserId))
            return PartyWriteResult.Reject(PartyWriteRejection.NotAMember);

        var updated = new PartyData
        {
            PartyId = party.PartyId,
            LeaderUserId = newLeaderUserId,
            Members = party.Members,
            Revision = party.Revision + 1,
        };
        _parties[partyId] = updated;
        return PartyWriteResult.Ok(updated);
        }
    }

    public PartyWriteResult TryDisband(string partyId, long expectedRevision)
    {
        lock (_gate)
        {
        if (!_parties.TryGetValue(partyId, out PartyData? party))
            return PartyWriteResult.Reject(PartyWriteRejection.PartyNotFound);
        if (party.Revision != expectedRevision)
            return PartyWriteResult.Stale();

        foreach (string member in party.Members)
            _userParties.Remove(member);
        _parties.Remove(partyId);
        return PartyWriteResult.Ok(null, disbanded: true);
        }
    }

    public bool TryGetInvite(string userId, out PartyInviteData invite)
    {
        lock (_gate) return _invites.TryGetValue(userId, out invite);
    }

    public bool TrySaveInvite(string userId, PartyInviteData invite, long expectedPartyRevision, DateTime nowUtc, out PartyInviteData? replacedInvite)
    {
        lock (_gate)
        {
            replacedInvite = null;
            if (invite.ExpiresUtc <= nowUtc)
                return false;
            if (!_parties.TryGetValue(invite.PartyId, out PartyData? party) || party.Revision != expectedPartyRevision ||
                !string.Equals(party.LeaderUserId, invite.FromUserId, StringComparison.Ordinal) ||
                !party.Members.Contains(invite.FromUserId) || _userParties.ContainsKey(userId))
                return false;
            if (_invites.TryGetValue(userId, out PartyInviteData previous)) replacedInvite = previous;
            long revision = invite.Revision == 0 ? ++_nextInviteRevision : invite.Revision;
            _invites[userId] = invite with { Revision = revision, PartyRevision = expectedPartyRevision };
            return true;
        }
    }

    public bool RemoveInvite(string userId)
    {
        lock (_gate) return _invites.Remove(userId);
    }

    public bool TryConsumeInvite(string userId, string expectedPartyId, long expectedRevision, DateTime nowUtc, out PartyInviteData invite)
    {
        lock (_gate)
        {
            if (!_invites.TryGetValue(userId, out invite) ||
                !string.Equals(invite.PartyId, expectedPartyId, StringComparison.Ordinal) ||
                invite.Revision != expectedRevision)
            {
                invite = default;
                return false;
            }

            _invites.Remove(userId);
            return true;
        }
    }

    // 列挙中に呼び出し側が招待を消しても壊れないよう、複製を返す。
    public IEnumerable<KeyValuePair<string, PartyInviteData>> GetAllInvites()
    {
        lock (_gate) return new List<KeyValuePair<string, PartyInviteData>>(_invites);
    }

    public bool TryDisbandAbandonedParty(string partyId, long expectedRevision, DateTime nowUtc)
    {
        lock (_gate)
        {
            if (!_parties.TryGetValue(partyId, out PartyData? party) || party.Revision != expectedRevision ||
                party.Members.Count != 1 || !string.Equals(party.LeaderUserId, party.Members[0], StringComparison.Ordinal))
                return false;
            if (_invites.Values.Any(invite => string.Equals(invite.PartyId, partyId, StringComparison.Ordinal) && invite.ExpiresUtc >= nowUtc))
                return false;
            if (_userParties.TryGetValue(party.LeaderUserId, out string? indexedParty) && string.Equals(indexedParty, partyId, StringComparison.Ordinal))
                _userParties.Remove(party.LeaderUserId);
            _parties.Remove(partyId);
            return true;
        }
    }

    private long _nextInviteRevision;
    private readonly object _gate = new();
}
