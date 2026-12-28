using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace GatewayServer;

/// <summary>
/// ギルド 1 件のスナップショット（#29 対応 / #29-3 で不変化）。Members は加入順を保つ（最古参 = 先頭）。
///
/// **書き換えないこと。** 理由は <see cref="PartyData"/> と同じ。
/// 変更は必ず <see cref="IGuildStore"/> の単位操作を通す。
/// </summary>
internal sealed class GuildData
{
    public required string GuildId { get; init; }
    public required string Name { get; init; }
    public required string MasterUserId { get; init; }
    public required IReadOnlyList<string> Members { get; init; }

    /// <summary>
    /// このギルドの版。**採番するのはストアだけ**。呼び出し側は読んだ値をそのまま単位操作へ渡す。
    /// </summary>
    public long Revision { get; init; }
}

/// <summary>
/// DB から読み直したギルド 1 件と、その行の永続版です。
///
/// <para>
/// <see cref="GuildData.Revision"/> は各 Gateway のメモリ内でだけ意味を持つ実行時版です。
/// 一方の <see cref="SourceRevision"/> は PostgreSQL の行版を基にした再読込世代であり、別 Gateway から届く
/// 再読込通知の新旧を決めるために使います。削除には行が残らないため、削除前に読んだ DB 行版より
/// 1 大きい tombstone 世代を発行元が渡します。両者を混ぜると、再起動した Gateway の版 1 が
/// 稼働中 Gateway の版を巻き戻してしまうため、意図的に別の値として運びます。
/// </para>
/// </summary>
internal readonly record struct GuildRefreshSnapshot(GuildData? Guild, long SourceRevision);

/// <summary>ギルド勧誘の永続化・共有データモデル（#29 対応）。</summary>
internal readonly record struct GuildInviteData(string GuildId, string FromUserId, DateTime ExpiresUtc);

/// <summary>
/// 単位操作が前提を満たせなかった理由（#29-3）。
/// <see cref="GuildCommandResult"/> へそのまま写せる粒度にしてある。
/// </summary>
internal enum GuildWriteRejection
{
    None = 0,

    /// <summary>そのギルドはもう存在しない。</summary>
    GuildNotFound = 1,

    /// <summary>定員に達している。</summary>
    GuildFull = 2,

    /// <summary>そのユーザーは既にどこかのギルドに所属している。</summary>
    UserAlreadyInGuild = 3,

    /// <summary>対象がそのギルドのメンバーではない。</summary>
    NotAMember = 4,

    /// <summary>その ID のギルドが既にある（採番の衝突）。</summary>
    GuildIdInUse = 5,
}

/// <summary>
/// ギルドの単位操作 1 回分の結果（#29-3）。意味は <see cref="PartyWriteResult"/> と同じ。
/// </summary>
/// <param name="Outcome">成功したか、読み直すべきか、諦めるべきか。</param>
/// <param name="Rejection"><see cref="StoreWriteOutcome.Rejected"/> のときだけ意味を持つ理由。</param>
/// <param name="Guild">コミット後のギルド。解散した場合と、実体が無い場合は <c>null</c>。</param>
/// <param name="Disbanded">この操作の結果ギルドが畳まれた場合は <c>true</c>。</param>
internal readonly record struct GuildWriteResult(
    StoreWriteOutcome Outcome,
    GuildWriteRejection Rejection,
    GuildData? Guild,
    bool Disbanded)
{
    /// <summary>書けたか。</summary>
    public bool Committed => Outcome == StoreWriteOutcome.Committed;

    /// <summary>読み直して同じ判断からやり直すべきか。</summary>
    public bool ShouldReloadAndRetry => Outcome == StoreWriteOutcome.Stale;

    public static GuildWriteResult Ok(GuildData? guild, bool disbanded = false)
        => new(StoreWriteOutcome.Committed, GuildWriteRejection.None, guild, disbanded);

    public static GuildWriteResult Stale()
        => new(StoreWriteOutcome.Stale, GuildWriteRejection.None, null, false);

    public static GuildWriteResult Reject(GuildWriteRejection reason)
        => new(StoreWriteOutcome.Rejected, reason, null, false);
}

/// <summary>
/// ギルド状態を管理するストアインターフェース（#29 対応、#29-3 で単位操作化）。
/// 将来の複数 Gateway 構成（replicas &gt; 1）での外部ストア（Redis 等）への移行を可能にします。
///
/// <see cref="IPartyStore"/> と同じく、状態を変える操作は「読んだときの版を添えて 1 往復で書く」
/// 形にしてある。可変な <see cref="GuildData"/> を配って丸ごと上書きさせていた頃は、
/// 2 台が同時に読んで別々の加入・脱退を書き戻すと後書きが先書きを消していた（例外は出ない）。
///
/// <see cref="GuildService"/> がこのインターフェース越しにしか状態へ触らないため、
/// 実装を差し替えるだけで保存先を移せます。逆に、ここに無いメンバーは誰も使っていない
/// ことを意味するので、追加するときは実際の呼び出し側と一緒に入れること。
///
/// 永続化側もギルド 1 件ごとの行へ分割されている。ただし、ここで扱う版は稼働中ストアの版、
/// 永続レコードの版は保存競合を検出する別の版であり、両者を同じ値として扱ってはならない。
/// </summary>
internal interface IGuildStore
{
    /// <summary>ギルドを版つきで読みます。返る <see cref="GuildData"/> は不変です。</summary>
    bool TryGetGuild(string guildId, [NotNullWhen(true)] out GuildData? guild);

    /// <summary>ユーザーの所属ギルド ID を引きます。</summary>
    bool TryGetGuildIdByUser(string userId, [NotNullWhen(true)] out string? guildId);

    /// <summary>
    /// 新しいギルドを、マスター 1 名だけの状態で作ります。所属索引もこの操作で張ります。
    /// </summary>
    GuildWriteResult TryCreateGuild(string guildId, string name, string masterUserId);

    /// <summary>メンバーを 1 名加えます。定員判定と所属索引の更新をこの中で済ませます。</summary>
    /// <param name="guildId">対象ギルド。</param>
    /// <param name="expectedRevision">呼び出し側が判断に使った版。</param>
    /// <param name="userId">加入するユーザー。</param>
    /// <param name="maxMembers">定員。</param>
    GuildWriteResult TryAddMember(string guildId, long expectedRevision, string userId, int maxMembers);

    /// <summary>
    /// メンバーを 1 名取り除きます。誰も居なくなったときの解散と、マスターが抜けたときの
    /// 最古参への移譲までをこの中で行います。
    ///
    /// パーティと違い委譲先を受け取らないのは、ギルドの方針が「残っている最古参」で
    /// 状態だけから決まるため（オフラインでも所属は続くのでオンライン判定を使わない）。
    /// </summary>
    GuildWriteResult TryRemoveMember(string guildId, long expectedRevision, string userId);

    bool TryGetInvite(string userId, out GuildInviteData invite);

    void SaveInvite(string userId, GuildInviteData invite);

    /// <summary>
    /// 勧誘を破棄します。**戻り値が「自分が取った」の証拠**になるので、
    /// 2 台が同じ勧誘へ同時に応答しても片方しか先へ進めません。
    /// </summary>
    bool RemoveInvite(string userId);

    /// <summary>全ギルド。保存用スナップショットの書き出しに使います。</summary>
    IEnumerable<GuildData> GetAllGuilds();

    /// <summary>宛先ユーザー → 勧誘の全件。期限切れの掃除に使います。</summary>
    IEnumerable<KeyValuePair<string, GuildInviteData>> GetAllInvites();

    /// <summary>
    /// 指定ギルドだけを DB の再読込結果で置換します。<paramref name="sourceRevision"/> は
    /// 永続ストアの行版を基にした再読込世代で、前回受け入れた値より大きい場合だけ受け入れます。
    /// <c>null</c> は同じ版の削除済み行を表し、tombstone を残すことで古い通知が
    /// 解散済みギルドを復活させることを防ぎます。勧誘は短命な別状態なので変更しません。
    /// </summary>
    /// <returns>新しい再読込結果を適用した場合は <c>true</c>。</returns>
    bool ReplaceGuild(string guildId, GuildData? snapshot, long sourceRevision)
    {
        // #29-3 の旧テスト用ストアは単一プロセスの read/modify/write 契約だけを検証する。
        // DB 行版を保持できない実装へ再読込を誤適用しないため、明示的な override が無ければ拒否する。
        return false;
    }

    /// <summary>
    /// 保存に失敗したローカル変更を、同じ DB 行版の保存基準へ戻します。
    /// 通常の外部通知は同版を拒否する必要があるため、<see cref="ReplaceGuild"/> とは分ける。
    /// </summary>
    bool RestoreGuild(string guildId, GuildData? snapshot, long sourceRevision) => false;

    /// <summary>指定ギルドの現在値と、最後に適用した永続行版を返します。</summary>
    GuildRefreshSnapshot ExportGuild(string guildId)
        => TryGetGuild(guildId, out GuildData? guild)
            ? new GuildRefreshSnapshot(guild, 0)
            : new GuildRefreshSnapshot(null, 0);

    /// <summary>
    /// 全状態を、保存されていたレジストリで置き換えます（**プロセス起動時のみ**）。
    ///
    /// Clear と個別保存に分けていないのは、途中で他 Gateway に読まれると
    /// 「ギルドが 1 件も無い」という一瞬が見えてしまうため。読み込みは 1 操作で終わらせる。
    /// 版は読み込み直後を 1 として振り直す（保存形式に版を持たせていないので復元できない。
    /// 読み込みは他の書き込みが走らない起動・ロールバック経路でしか呼ばれない）。
    /// </summary>
    void ReplaceAll(IEnumerable<GuildData> guilds);
}

/// <summary>
/// 単一プロセス内でギルド情報を保持するインメモリ実装。
///
/// 単一 Gateway では読んだ直後に書くのが常に自分だけなので
/// <see cref="StoreWriteOutcome.Stale"/> は返らず、**従来とまったく同じ挙動**になる。
/// </summary>
internal sealed class InMemoryGuildStore : IGuildStore
{
    private readonly Dictionary<string, GuildData> _guilds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _userGuilds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GuildInviteData> _invites = new(StringComparer.Ordinal);
    // 既に適用した DB 行版。削除後も残す tombstone なので、古い pub/sub 通知で復活しない。
    private readonly Dictionary<string, long> _sourceRevisions = new(StringComparer.Ordinal);
    // GuildData が消えても実行時版は忘れない。再作成・再読込後にも単調増加を保つ。
    private readonly Dictionary<string, long> _runtimeRevisions = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public bool TryGetGuild(string guildId, [NotNullWhen(true)] out GuildData? guild)
    {
        lock (_gate) return _guilds.TryGetValue(guildId, out guild);
    }

    public bool TryGetGuildIdByUser(string userId, [NotNullWhen(true)] out string? guildId)
    {
        lock (_gate) return _userGuilds.TryGetValue(userId, out guildId);
    }

    public GuildWriteResult TryCreateGuild(string guildId, string name, string masterUserId)
    {
        lock (_gate)
        {
            if (_guilds.ContainsKey(guildId))
                return GuildWriteResult.Reject(GuildWriteRejection.GuildIdInUse);
            if (_userGuilds.ContainsKey(masterUserId))
                return GuildWriteResult.Reject(GuildWriteRejection.UserAlreadyInGuild);

            var guild = new GuildData
            {
                GuildId = guildId,
                Name = name,
                MasterUserId = masterUserId,
                Members = new List<string> { masterUserId },
                Revision = NextRuntimeRevision(guildId),
            };
            _guilds[guildId] = guild;
            // 未保存の新規ギルドも source revision 0 として覚える。保存前の古い再読込結果を
            // 「まだ基準がない」として受け入れ、直後の設立を消してしまわないため。
            _sourceRevisions.TryAdd(guildId, 0);
            _userGuilds[masterUserId] = guildId;
            return GuildWriteResult.Ok(guild);
        }
    }

    public GuildWriteResult TryAddMember(string guildId, long expectedRevision, string userId, int maxMembers)
    {
        lock (_gate)
        {
            // 所属済みの判定を先に置くのは、呼び出し側が返す結果の順序を従来から変えないため。
            if (_userGuilds.ContainsKey(userId))
                return GuildWriteResult.Reject(GuildWriteRejection.UserAlreadyInGuild);
            if (!_guilds.TryGetValue(guildId, out GuildData? guild))
                return GuildWriteResult.Reject(GuildWriteRejection.GuildNotFound);
            if (guild.Revision != expectedRevision)
                return GuildWriteResult.Stale();
            if (guild.Members.Count >= maxMembers)
                return GuildWriteResult.Reject(GuildWriteRejection.GuildFull);

            var members = new List<string>(guild.Members) { userId };
            var updated = new GuildData
            {
                GuildId = guild.GuildId,
                Name = guild.Name,
                MasterUserId = guild.MasterUserId,
                Members = members,
                Revision = NextRuntimeRevision(guildId),
            };
            _guilds[guildId] = updated;
            _userGuilds[userId] = guildId;
            return GuildWriteResult.Ok(updated);
        }
    }

    public GuildWriteResult TryRemoveMember(string guildId, long expectedRevision, string userId)
    {
        lock (_gate)
        {
            if (!_guilds.TryGetValue(guildId, out GuildData? guild))
                return GuildWriteResult.Reject(GuildWriteRejection.GuildNotFound);
            if (guild.Revision != expectedRevision)
                return GuildWriteResult.Stale();
            if (!guild.Members.Contains(userId))
                return GuildWriteResult.Reject(GuildWriteRejection.NotAMember);

            var members = new List<string>(guild.Members);
            members.Remove(userId);
            _userGuilds.Remove(userId);

            // パーティと違い、1 人になっても解散しない。誰も居なくなったときだけ畳む。
            if (members.Count == 0)
            {
                _guilds.Remove(guildId);
                return GuildWriteResult.Ok(null, disbanded: true);
            }

            // 残っている最古参へ移譲する。オフラインでも所属は続くため、オンラインを優先しない。
            string master = string.Equals(guild.MasterUserId, userId, StringComparison.Ordinal)
                ? members[0]
                : guild.MasterUserId;

            var updated = new GuildData
            {
                GuildId = guild.GuildId,
                Name = guild.Name,
                MasterUserId = master,
                Members = members,
                Revision = NextRuntimeRevision(guildId),
            };
            _guilds[guildId] = updated;
            return GuildWriteResult.Ok(updated);
        }
    }

    public bool TryGetInvite(string userId, out GuildInviteData invite)
    {
        lock (_gate) return _invites.TryGetValue(userId, out invite);
    }

    public void SaveInvite(string userId, GuildInviteData invite)
    {
        lock (_gate) _invites[userId] = invite;
    }

    public bool RemoveInvite(string userId)
    {
        lock (_gate) return _invites.Remove(userId);
    }

    // 列挙中に呼び出し側が状態を変えても壊れないよう、複製を返す。
    public IEnumerable<GuildData> GetAllGuilds()
    {
        lock (_gate) return new List<GuildData>(_guilds.Values);
    }

    public IEnumerable<KeyValuePair<string, GuildInviteData>> GetAllInvites()
    {
        lock (_gate) return new List<KeyValuePair<string, GuildInviteData>>(_invites);
    }

    public bool ReplaceGuild(string guildId, GuildData? snapshot, long sourceRevision)
        => ReplaceGuildCore(guildId, snapshot, sourceRevision, requireNewerSourceRevision: true);

    public bool RestoreGuild(string guildId, GuildData? snapshot, long sourceRevision)
        => ReplaceGuildCore(guildId, snapshot, sourceRevision, requireNewerSourceRevision: false);

    private bool ReplaceGuildCore(
        string guildId,
        GuildData? snapshot,
        long sourceRevision,
        bool requireNewerSourceRevision)
    {
        if (string.IsNullOrEmpty(guildId) || sourceRevision < 0 ||
            (snapshot != null && !string.Equals(snapshot.GuildId, guildId, StringComparison.Ordinal)))
        {
            return false;
        }

        lock (_gate)
        {
            // DB の version は一意に進む。同じ通知の再配送も、前の行を読んでから届いた
            // 遅延通知も受け入れない。削除でもここを更新するので復活を防げる。
            if (_sourceRevisions.TryGetValue(guildId, out long acceptedRevision) &&
                (requireNewerSourceRevision
                    ? sourceRevision <= acceptedRevision
                    : sourceRevision < acceptedRevision))
            {
                return false;
            }

            if (_guilds.TryGetValue(guildId, out GuildData? old))
            {
                foreach (string member in old.Members)
                {
                    // 既に別ギルドへ移ったユーザーの索引を、遅延した A の更新で消さない。
                    if (_userGuilds.TryGetValue(member, out string? indexedGuildId) &&
                        string.Equals(indexedGuildId, guildId, StringComparison.Ordinal))
                    {
                        _userGuilds.Remove(member);
                    }
                }
            }

            _sourceRevisions[guildId] = sourceRevision;
            if (snapshot == null)
            {
                _guilds.Remove(guildId);
                NextRuntimeRevision(guildId);
                return true;
            }

            var replaced = new GuildData
            {
                GuildId = snapshot.GuildId,
                Name = snapshot.Name,
                MasterUserId = snapshot.MasterUserId,
                Members = new List<string>(snapshot.Members),
                // 受信側の runtime revision は信用しない。自分の単調な系列で再採番する。
                Revision = NextRuntimeRevision(guildId),
            };
            _guilds[guildId] = replaced;
            foreach (string member in replaced.Members)
                _userGuilds[member] = guildId;

            return true;
        }
    }

    public GuildRefreshSnapshot ExportGuild(string guildId)
    {
        lock (_gate)
        {
            _guilds.TryGetValue(guildId, out GuildData? guild);
            _sourceRevisions.TryGetValue(guildId, out long sourceRevision);
            return new GuildRefreshSnapshot(guild, sourceRevision);
        }
    }

    public void ReplaceAll(IEnumerable<GuildData> guilds)
    {
        lock (_gate)
        {
            _guilds.Clear();
            _userGuilds.Clear();
            _invites.Clear();
            _sourceRevisions.Clear();
            _runtimeRevisions.Clear();

            foreach (GuildData guild in guilds)
            {
                _guilds[guild.GuildId] = new GuildData
                {
                    GuildId = guild.GuildId,
                    Name = guild.Name,
                    MasterUserId = guild.MasterUserId,
                    Members = new List<string>(guild.Members),
                    Revision = NextRuntimeRevision(guild.GuildId),
                };

                // 起動時レジストリは行版を持たない旧形式。次の DB 行版は 1 以上なので、
                // 0 を基準にする。ReplaceAll を稼働中に呼んではいけない理由でもある。
                _sourceRevisions[guild.GuildId] = 0;

                foreach (string member in guild.Members)
                    _userGuilds[member] = guild.GuildId;
            }
        }
    }

    private long NextRuntimeRevision(string guildId)
    {
        long next = _runtimeRevisions.TryGetValue(guildId, out long current)
            ? checked(current + 1)
            : 1;
        _runtimeRevisions[guildId] = next;
        return next;
    }
}
