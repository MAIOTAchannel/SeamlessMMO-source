namespace GatewayServer
{
    /// <summary>ギルド操作の結果。</summary>
    internal enum GuildCommandResult
    {
        /// <summary>状態が変化した。</summary>
        Changed = 0,
        /// <summary>対象ユーザーが見つからない、または対象が不正。</summary>
        InvalidTarget = 1,
        /// <summary>現在の状態では実行できない操作。</summary>
        InvalidState = 2,
        /// <summary>マスターでないと実行できない操作。</summary>
        NotMaster = 3,
        /// <summary>定員に達している。</summary>
        GuildFull = 4,
        /// <summary>勧誘が存在しないか期限切れ。</summary>
        InviteExpired = 5,
        /// <summary>ギルド名が不正。</summary>
        NameInvalid = 6,
    }

    /// <summary>クライアントへ配信するメンバー 1 名分の状態。</summary>
    internal readonly record struct GuildMemberSnapshot(
        int Index,
        string UserId,
        string ZoneName,
        bool IsMaster,
        bool IsOnline);

    /// <summary>クライアントへ配信するギルド 1 件分の状態。メンバー 0 件は未所属／解散を表す。</summary>
    internal sealed record GuildSnapshot(
        string GuildId,
        string Name,
        string MasterUserId,
        IReadOnlyList<GuildMemberSnapshot> Members);

    /// <summary>
    /// ギルドの所属と勧誘を管理するサービス。
    ///
    /// パーティ（<see cref="PartyService"/>）が「一時的な共闘」なのに対し、ギルドは
    /// **居続けること自体が価値**なので、人数が 1 人に減っても切断されても関係を壊さない。
    /// この違いが以下の 2 点に表れている（docs/guild-system-spec.md 第 1・3 章）:
    ///
    /// - 1 人になっても解散しない（最後の 1 人が抜けたときだけ解散する）。
    /// - 切断してもマスターを移譲しない（オフラインでもマスターのまま）。
    ///
    /// 時刻は呼び出し側から渡す（勧誘の期限切れをテストで決定的に再現できるようにするため）。
    /// ネットワークには一切触れないので、そのまま単体テストできる。
    /// </summary>
    internal sealed class GuildService
    {
        /// <summary>ギルドの最大人数（仕様 3 章）。</summary>
        public const int MaxMembers = 50;

        /// <summary>ギルド名の最大文字数。</summary>
        public const int MaxNameLength = 24;

        /// <summary>勧誘の有効期限。</summary>
        public static readonly TimeSpan InviteLifetime = TimeSpan.FromSeconds(60);

        /// <summary>1 回の配信で返す勧誘候補の上限。</summary>
        public const int MaxInviteCandidates = 8;

        /// <summary>
        /// ギルド・所属・勧誘の保存先。ここを差し替えれば外部ストアへ移せるよう、
        /// このクラスは状態へ直接触らない。
        /// </summary>
        private readonly IGuildStore _store;

        /// <summary>
        /// ギルド ID の採番器（#29-2）。プロセス連番をやめた理由は
        /// <see cref="GatewayEntityIdGenerator"/> を参照。
        /// **保存済みの ID には触らない**（形式が違っても読み込んだままの ID を使い続ける）。
        /// </summary>
        private readonly GatewayEntityIdGenerator _ids;
        private readonly IGuildInviteStore _invites;

        /// <param name="store">状態の保存先。省略するとプロセス内のインメモリ実装を使う。</param>
        /// <param name="ids">ID 採番器。省略すると環境変数から Gateway ID を決めて作る。</param>
        public GuildService(
            IGuildStore? store = null,
            GatewayEntityIdGenerator? ids = null,
            IGuildInviteStore? invites = null)
        {
            _store = store ?? new InMemoryGuildStore();
            _ids = ids ?? GatewayEntityIdGenerator.CreateDefault();
            _invites = invites ?? new InMemoryGuildInviteStore();
        }

        /// <summary>指定ユーザーが所属するギルド ID。未所属なら null。</summary>
        public string? GetGuildId(string userId)
            => _store.TryGetGuildIdByUser(userId, out string? guildId) ? guildId : null;

        /// <summary>指定ギルドの現在の実行時版。存在しない場合は 0。</summary>
        public long GetRevision(string guildId)
            => _store.TryGetGuild(guildId, out GuildData? guild) ? guild.Revision : 0;

        /// <summary>
        /// 現在の実行時スナップショットを返します。返る <see cref="GuildData"/> は不変なので、
        /// Gateway 間通知の配信版判定にそのまま使えます。
        /// </summary>
        public bool TryGetGuild(string guildId, out GuildData? guild)
            => _store.TryGetGuild(guildId, out guild);

        /// <summary>
        /// 指定ギルドだけの再読込用スナップショットを返します。実行時版と DB 行版は別物なので、
        /// <see cref="GuildRefreshSnapshot"/> で一緒に運びます。
        /// </summary>
        public GuildRefreshSnapshot ExportGuild(string guildId)
            => _store.ExportGuild(guildId);

        /// <summary>
        /// DB から再読込したギルド 1 件だけを反映します。古い DB 行版はストアが拒否するため、
        /// pub/sub の順不同・重複配送でも新しい状態を巻き戻しません。勧誘は反映対象外です。
        /// </summary>
        public bool ImportGuild(string guildId, GuildRefreshSnapshot snapshot)
            => _store.ReplaceGuild(guildId, snapshot.Guild, snapshot.SourceRevision);

        /// <summary>
        /// 保存失敗時に、対象ギルドだけを保存前の DB 行版へ戻します。
        /// 通常の通知と違って同じ source revision を意図的に受け入れる経路である。
        /// </summary>
        public bool RestoreGuild(string guildId, GuildRefreshSnapshot snapshot)
            => _store.RestoreGuild(guildId, snapshot.Guild, snapshot.SourceRevision);

        /// <summary>
        /// ギルド 1 件の状態を、表示用の情報つきで返します。
        /// </summary>
        /// <param name="guildId">ギルド ID。</param>
        /// <param name="zoneNameResolver">UserId から現在ゾーン名を引く関数。</param>
        /// <param name="onlineResolver">UserId が接続中かを判定する関数。</param>
        /// <returns>ギルドの状態。存在しない場合は null。</returns>
        public GuildSnapshot? GetSnapshot(
            string guildId,
            Func<string, string> zoneNameResolver,
            Func<string, bool> onlineResolver)
        {
            if (!_store.TryGetGuild(guildId, out GuildData? guild))
                return null;

            var members = new List<GuildMemberSnapshot>(guild.Members.Count);
            for (int i = 0; i < guild.Members.Count; i++)
            {
                string userId = guild.Members[i];
                members.Add(new GuildMemberSnapshot(
                    i,
                    userId,
                    zoneNameResolver(userId),
                    string.Equals(userId, guild.MasterUserId, StringComparison.Ordinal),
                    onlineResolver(userId)));
            }

            return new GuildSnapshot(guild.GuildId, guild.Name, guild.MasterUserId, members);
        }

        /// <summary>
        /// 解散・脱退を伝えるための、メンバーが空のスナップショットを作ります。
        /// </summary>
        /// <param name="guildId">対象のギルド ID。</param>
        /// <returns>メンバー 0 件のスナップショット。</returns>
        public static GuildSnapshot CreateEmptySnapshot(string guildId)
            => new(guildId, string.Empty, string.Empty, Array.Empty<GuildMemberSnapshot>());

        /// <summary>指定ギルドの現在のメンバー（配信先の決定に使う）。</summary>
        public IReadOnlyList<string> GetMemberUserIds(string guildId)
            => _store.TryGetGuild(guildId, out GuildData? guild)
                ? guild.Members.ToArray()
                : Array.Empty<string>();

        /// <summary>
        /// 勧誘候補（接続中・自分以外・どのギルドにも未所属）を返します。
        /// </summary>
        /// <param name="requesterUserId">要求したユーザー。</param>
        /// <param name="onlineUserIds">現在接続中の全ユーザー。</param>
        /// <returns>勧誘できるユーザーの一覧（最大 <see cref="MaxInviteCandidates"/> 件）。</returns>
        public IReadOnlyList<string> GetInviteCandidates(string requesterUserId, IEnumerable<string> onlineUserIds)
        {
            var candidates = new List<string>(MaxInviteCandidates);
            foreach (string userId in onlineUserIds)
            {
                if (candidates.Count >= MaxInviteCandidates)
                    break;
                if (string.Equals(userId, requesterUserId, StringComparison.Ordinal))
                    continue;
                if (_store.TryGetGuildIdByUser(userId, out _))
                    continue;

                candidates.Add(userId);
            }

            return candidates;
        }

        /// <summary>
        /// ギルドを設立し、設立者をマスターにします。
        /// パーティと違い、勧誘による暗黙の作成はしない（明示的な設立のみ）。
        /// </summary>
        /// <param name="userId">設立するユーザー。</param>
        /// <param name="name">ギルド名。前後の空白は取り除かれます。</param>
        /// <param name="guildId">作成したギルド ID。</param>
        /// <returns>処理結果。</returns>
        public GuildCommandResult Create(string userId, string name, out string guildId)
        {
            guildId = string.Empty;

            if (string.IsNullOrEmpty(userId))
                return GuildCommandResult.InvalidTarget;

            if (_store.TryGetGuildIdByUser(userId, out _))
                return GuildCommandResult.InvalidState;

            string trimmed = (name ?? string.Empty).Trim();
            if (trimmed.Length == 0 || trimmed.Length > MaxNameLength)
                return GuildCommandResult.NameInvalid;

            // 採番元の Gateway と起動が ID に入るので、ログとテストで追いやすいまま
            // 2 台以上でも衝突しない。**新規採番だけが新形式**で、保存済みの guild-N は
            // そのまま有効（ImportState は読み込んだ ID を書き換えない）。
            guildId = _ids.Next(GatewayEntityIdGenerator.GuildKind);
            GuildWriteResult created = _store.TryCreateGuild(guildId, trimmed, userId);
            if (!created.Committed)
            {
                // 設立と所属索引を 1 往復で張る。分けていた頃は、索引を張る前に
                // 他 Gateway が同じ人を別ギルドへ入れられた（＝二重所属）。
                guildId = string.Empty;
                return GuildCommandResult.InvalidState;
            }

            return GuildCommandResult.Changed;
        }

        /// <summary>
        /// 勧誘を送ります。マスターだけが実行できます。
        /// </summary>
        /// <param name="inviterUserId">勧誘するユーザー。</param>
        /// <param name="targetUserId">勧誘される相手。</param>
        /// <param name="nowUtc">現在時刻。</param>
        /// <param name="guildId">勧誘に紐づくギルド ID。</param>
        /// <param name="guildName">勧誘に紐づくギルド名。</param>
        /// <returns>処理結果。</returns>
        public GuildCommandResult Invite(
            string inviterUserId,
            string targetUserId,
            DateTime nowUtc,
            out string guildId,
            out string guildName)
            => Invite(inviterUserId, targetUserId, nowUtc, out guildId, out guildName, out _);

        public GuildCommandResult Invite(
            string inviterUserId,
            string targetUserId,
            DateTime nowUtc,
            out string guildId,
            out string guildName,
            out long inviteRevision)
        {
            guildId = string.Empty;
            guildName = string.Empty;
            inviteRevision = 0;

            if (string.IsNullOrEmpty(inviterUserId) ||
                string.IsNullOrEmpty(targetUserId) ||
                string.Equals(inviterUserId, targetUserId, StringComparison.Ordinal))
            {
                return GuildCommandResult.InvalidTarget;
            }

            if (_store.TryGetGuildIdByUser(targetUserId, out _))
                return GuildCommandResult.InvalidState;

            if (!_store.TryGetGuildIdByUser(inviterUserId, out string? foundGuildId) ||
                !_store.TryGetGuild(foundGuildId, out GuildData? guild))
            {
                return GuildCommandResult.InvalidState;
            }

            if (!string.Equals(guild.MasterUserId, inviterUserId, StringComparison.Ordinal))
                return GuildCommandResult.NotMaster;

            if (guild.Members.Count >= MaxMembers)
                return GuildCommandResult.GuildFull;

            guildId = foundGuildId;
            guildName = guild.Name;
            if (!_invites.TryIssue(
                    targetUserId,
                    foundGuildId,
                    inviterUserId,
                    nowUtc + InviteLifetime,
                    nowUtc,
                    out GuildInviteRecord issued,
                    out _))
            {
                return GuildCommandResult.InvalidState;
            }
            inviteRevision = issued.Revision;
            return GuildCommandResult.Changed;
        }

        /// <summary>
        /// 届いている勧誘へ応答します。辞退の場合は勧誘を破棄するだけです。
        /// パーティと違い、辞退でギルドが畳まれることはありません（設立者は 1 人でも残る）。
        /// </summary>
        /// <param name="userId">応答するユーザー。</param>
        /// <param name="guildId">応答対象のギルド ID。</param>
        /// <param name="accept">承諾する場合は <c>true</c>。</param>
        /// <param name="nowUtc">現在時刻。</param>
        /// <param name="inviterUserId">勧誘を出したユーザー。勧誘が見つからない場合は空。</param>
        /// <returns>処理結果。</returns>
        public GuildCommandResult RespondToInvite(
            string userId,
            string guildId,
            bool accept,
            DateTime nowUtc,
            out string inviterUserId)
        {
            inviterUserId = string.Empty;

            if (!_invites.TryGet(userId, nowUtc, out GuildInviteRecord invite) ||
                !string.Equals(invite.GuildId, guildId, StringComparison.Ordinal))
            {
                return GuildCommandResult.InviteExpired;
            }

            inviterUserId = invite.FromUserId;

            // 読み出した identity を条件に consume する。別 Gateway が先に応答した場合、
            // 後発は同じ招待を使って加入を二重実行できない。
            if (!_invites.TryConsume(userId, guildId, invite.Revision, nowUtc, out invite))
                return GuildCommandResult.InviteExpired;

            if (!accept)
                return GuildCommandResult.Changed;

            if (_store.TryGetGuildIdByUser(userId, out _))
                return GuildCommandResult.InvalidState;

            // 「読んで、定員を見て、加える」を 1 往復に閉じる。分けたままだと、2 台が同時に
            // 同じ版を読んで両方が加入を通し、後書きが先に入った 1 人を静かに消す。
            for (int attempt = 0; attempt < StoreRetry.MaxAttempts; attempt++)
            {
                // 勧誘の間にギルドが解散している場合がある。
                if (!_store.TryGetGuild(guildId, out GuildData? guild))
                    return GuildCommandResult.InviteExpired;

                GuildWriteResult result = _store.TryAddMember(guildId, guild.Revision, userId, MaxMembers);
                if (result.Committed)
                    return GuildCommandResult.Changed;

                // 版が食い違った＝別 Gateway が先に書いた。読み直して同じ判断からやり直す。
                if (result.ShouldReloadAndRetry)
                    continue;

                return MapRejection(result.Rejection);
            }

            // 読み直しを使い切った。加入させずにユーザーへ返す。
            return GuildCommandResult.InvalidState;
        }

        /// <summary>
        /// ストアが返した拒否理由を、クライアントへ返す結果へ写します。
        /// 握り潰して InvalidState 一本にすると「満員」と「既に所属」の区別が表示から消える。
        /// </summary>
        private static GuildCommandResult MapRejection(GuildWriteRejection rejection) => rejection switch
        {
            GuildWriteRejection.GuildFull => GuildCommandResult.GuildFull,
            GuildWriteRejection.GuildNotFound => GuildCommandResult.InviteExpired,
            GuildWriteRejection.UserAlreadyInGuild => GuildCommandResult.InvalidState,
            _ => GuildCommandResult.InvalidState,
        };

        /// <summary>
        /// ギルドから抜けます。マスターが抜けた場合は残っている最古参へ移譲し、
        /// 最後の 1 人が抜けたときだけ解散します。
        /// </summary>
        /// <param name="userId">抜けるユーザー。</param>
        /// <param name="guildId">抜けたギルド ID。</param>
        /// <param name="disbanded">解散した場合は <c>true</c>。</param>
        /// <param name="affectedUserIds">
        /// 操作前にそのギルドへ属していた全員。解散時は索引が空になり配信先を引けなくなるため、
        /// 呼び出し側が通知先を決められるよう変更前の顔ぶれを返します。
        /// </param>
        /// <returns>処理結果。</returns>
        public GuildCommandResult Leave(
            string userId,
            out string guildId,
            out bool disbanded,
            out IReadOnlyList<string> affectedUserIds)
        {
            guildId = string.Empty;
            disbanded = false;
            affectedUserIds = Array.Empty<string>();

            for (int attempt = 0; attempt < StoreRetry.MaxAttempts; attempt++)
            {
                if (!_store.TryGetGuildIdByUser(userId, out string? foundGuildId) ||
                    !_store.TryGetGuild(foundGuildId, out GuildData? guild))
                {
                    return GuildCommandResult.InvalidState;
                }

                guildId = foundGuildId;

                // 通知先は「操作前の顔ぶれ」。読み直すたびに取り直さないと、他 Gateway の
                // 変更を挟んだあとで古い顔ぶれへ配信してしまう。
                affectedUserIds = guild.Members.ToArray();

                GuildWriteResult result = _store.TryRemoveMember(foundGuildId, guild.Revision, userId);
                if (result.Committed)
                {
                    disbanded = result.Disbanded;
                    RemoveInviteIfPresent(userId, DateTime.UtcNow);
                    return GuildCommandResult.Changed;
                }

                if (result.ShouldReloadAndRetry)
                    continue;

                return GuildCommandResult.InvalidState;
            }

            return GuildCommandResult.InvalidState;
        }

        /// <summary>
        /// メンバーを除名します。マスターだけが実行でき、自分自身は除名できません。
        /// </summary>
        /// <param name="masterUserId">除名するマスター。</param>
        /// <param name="targetUserId">除名される相手。</param>
        /// <param name="guildId">対象のギルド ID。</param>
        /// <param name="disbanded">解散した場合は <c>true</c>。</param>
        /// <param name="affectedUserIds">操作前にそのギルドへ属していた全員。</param>
        /// <returns>処理結果。</returns>
        public GuildCommandResult Kick(
            string masterUserId,
            string targetUserId,
            out string guildId,
            out bool disbanded,
            out IReadOnlyList<string> affectedUserIds)
        {
            guildId = string.Empty;
            disbanded = false;
            affectedUserIds = Array.Empty<string>();

            for (int attempt = 0; attempt < StoreRetry.MaxAttempts; attempt++)
            {
                if (!_store.TryGetGuildIdByUser(masterUserId, out string? foundGuildId) ||
                    !_store.TryGetGuild(foundGuildId, out GuildData? guild))
                {
                    return GuildCommandResult.InvalidState;
                }

                // 権限と対象の判定は読み直すたびにやり直す。前回の読みで通った判断が、
                // 他 Gateway の書き込みのあとでも通るとは限らない（マスターが移っている等）。
                if (!string.Equals(guild.MasterUserId, masterUserId, StringComparison.Ordinal))
                    return GuildCommandResult.NotMaster;

                if (string.Equals(masterUserId, targetUserId, StringComparison.Ordinal))
                    return GuildCommandResult.InvalidTarget;

                if (!guild.Members.Contains(targetUserId))
                    return GuildCommandResult.InvalidTarget;

                guildId = foundGuildId;
                affectedUserIds = guild.Members.ToArray();

                GuildWriteResult result = _store.TryRemoveMember(foundGuildId, guild.Revision, targetUserId);
                if (result.Committed)
                {
                    disbanded = result.Disbanded;
                    RemoveInviteIfPresent(targetUserId, DateTime.UtcNow);
                    return GuildCommandResult.Changed;
                }

                if (result.ShouldReloadAndRetry)
                    continue;

                return GuildCommandResult.InvalidState;
            }

            return GuildCommandResult.InvalidState;
        }

        /// <summary>
        /// 切断したユーザーの扱いを決めます。ギルドは恒久的な所属なので、
        /// メンバーからは外さず、**マスターも移譲しません**（パーティとの違い）。
        /// 保留中の勧誘だけ破棄します。
        /// </summary>
        /// <param name="userId">切断したユーザー。</param>
        /// <param name="guildId">対象のギルド ID。所属していなければ空。</param>
        /// <returns>配信し直すべき変化がある場合は <c>true</c>（オンライン表示の更新）。</returns>
        public bool HandleDisconnect(string userId, out string guildId)
        {
            guildId = string.Empty;
            RemoveInviteIfPresent(userId, DateTime.UtcNow);

            if (!_store.TryGetGuildIdByUser(userId, out string? foundGuildId))
                return false;

            guildId = foundGuildId;
            return true;
        }

        /// <summary>
        /// 期限切れの勧誘を取り除き、破棄した勧誘の宛先を返します。
        /// </summary>
        /// <param name="nowUtc">現在時刻。</param>
        /// <returns>勧誘が期限切れになったユーザーの一覧。</returns>
        public IReadOnlyList<string> SweepExpiredInvites(DateTime nowUtc)
        {
            // Redis は TTL で回収し全件走査を持たない。オンラインユーザーの再送は Gateway の
            // reconciliation が TryGet で行い、単一 Gateway は従来どおり一覧を返す。
            return _invites.SweepExpired(nowUtc);
        }

        public bool TryGetInvite(string userId, DateTime nowUtc, out GuildInviteRecord invite)
            => _invites.TryGet(userId, nowUtc, out invite);

        private void RemoveInviteIfPresent(string userId, DateTime nowUtc)
        {
            if (_invites.TryGet(userId, nowUtc, out GuildInviteRecord invite))
                _invites.TryRemove(userId, invite.Revision);
        }

        /// <summary>
        /// 永続化用にギルドレジストリ全体を書き出します（docs/system-gap-analysis.md 4.5）。
        /// 保留中の勧誘は有効期限つきの一時状態なので保存しません。
        /// </summary>
        /// <returns>保存用スナップショット。</returns>
        public Persistence.GuildRegistrySnapshot ExportState() => new()
        {
            Guilds = _store.GetAllGuilds()
                .OrderBy(guild => guild.GuildId, StringComparer.Ordinal)
                .Select(guild => new Persistence.GuildDto
                {
                    GuildId = guild.GuildId,
                    Name = guild.Name,
                    MasterUserId = guild.MasterUserId,
                    MemberUserIds = guild.Members.ToArray(),
                })
                .ToArray(),
        };

        /// <summary>
        /// 保存済みのギルドレジストリを読み込み、メモリ上の状態を置き換えます。
        ///
        /// **保存済みの ID は形式を問わずそのまま使う。** 旧形式の <c>guild-N</c> を
        /// 新形式へ書き換えると、その ID を握っているクライアント・ログ・他 Gateway から
        /// 同じギルドが別物に見える（＝既存データのギルドが読めなくなる）。
        ///
        /// 読み込んだ ID は採番器へ通す。同じ秒のうちに再起動すると起動スタンプまで一致するため、
        /// 通しておかないと連番 1 から振り直して保存済みギルドを上書きしてしまう。
        /// </summary>
        /// <param name="snapshot">保存されていたスナップショット。</param>
        public void ImportState(Persistence.GuildRegistrySnapshot snapshot)
        {
            var restored = new List<GuildData>(snapshot.Guilds.Count);

            foreach (Persistence.GuildDto stored in snapshot.Guilds)
            {
                if (string.IsNullOrEmpty(stored.GuildId) || stored.MemberUserIds.Count == 0)
                    continue;

                string masterUserId = !string.IsNullOrEmpty(stored.MasterUserId)
                    ? stored.MasterUserId
                    : stored.MemberUserIds[0];

                var members = new List<string>();
                foreach (string memberId in stored.MemberUserIds)
                {
                    if (string.IsNullOrEmpty(memberId) || members.Contains(memberId)) continue;
                    if (members.Count >= MaxMembers) break;
                    members.Add(memberId);
                }

                if (members.Count == 0)
                    continue;

                if (!members.Contains(masterUserId))
                    masterUserId = members[0];

                restored.Add(new GuildData
                {
                    GuildId = stored.GuildId,
                    Name = stored.Name,
                    MasterUserId = masterUserId,
                    Members = members,
                });

                _ids.ObserveExistingId(GatewayEntityIdGenerator.GuildKind, stored.GuildId);
            }

            // Clear と個別保存に分けない。分けると「ギルドが 1 件も無い」一瞬が他 Gateway から
            // 見え、その隙の設立や加入が読み込みで丸ごと消える。
            _store.ReplaceAll(restored);
        }
    }
}
