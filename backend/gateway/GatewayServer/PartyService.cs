namespace GatewayServer
{
    /// <summary>パーティ操作の結果。</summary>
    internal enum PartyCommandResult
    {
        /// <summary>編成が変化した。</summary>
        Changed = 0,
        /// <summary>対象ユーザーが見つからない、または対象が不正。</summary>
        InvalidTarget = 1,
        /// <summary>現在の状態では実行できない操作。</summary>
        InvalidState = 2,
        /// <summary>リーダーでないと実行できない操作。</summary>
        NotLeader = 3,
        /// <summary>定員に達している。</summary>
        PartyFull = 4,
        /// <summary>招待が存在しないか期限切れ。</summary>
        InviteExpired = 5,
    }

    /// <summary>クライアントへ配信するメンバー 1 名分の状態。</summary>
    internal readonly record struct PartyMemberSnapshot(
        int Index,
        string UserId,
        string ZoneName,
        bool IsLeader,
        bool IsOnline,
        int CurrentHealth,
        int MaxHealth,
        int CurrentMana,
        int MaxMana,
        CharacterClass Class);

    /// <summary>クライアントへ配信するパーティ 1 件分の状態。メンバー 0 件は解散を表す。</summary>
    internal sealed record PartySnapshot(
        string PartyId,
        string LeaderUserId,
        IReadOnlyList<PartyMemberSnapshot> Members);

    /// <summary>
    /// パーティの編成と招待を管理するサービス（ガント 51 番）。
    ///
    /// パーティはゾーンをまたぐ関係なのでゾーンサーバーには置けない。Gateway は全セッションの
    /// UserId と現在ゾーンを把握しているため、追加の問い合わせなしで編成と表示を成立させられる。
    ///
    /// 時刻は呼び出し側から渡す（招待の期限切れをテストで決定的に再現できるようにするため）。
    /// ネットワークには一切触れないので、そのまま単体テストできる。
    /// 仕様は docs/party-system-spec.md に対応する。
    /// </summary>
    internal sealed class PartyService
    {
        /// <summary>パーティの最大人数（仕様 3 章）。</summary>
        public const int MaxMembers = 4;

        /// <summary>
        /// メンバーがこの人数以下になったら解散する（仕様 3 章「1 人のパーティは維持しない」）。
        /// ストアの単位操作へ渡す（解散判定を「取り除く」と別の書き込みに分けると、
        /// その隙に他 Gateway が加入させたパーティを畳んでしまう）。
        /// </summary>
        private const int DisbandWhenAtMost = 1;

        /// <summary>招待の有効期限。</summary>
        public static readonly TimeSpan InviteLifetime = TimeSpan.FromSeconds(60);

        /// <summary>1 回の配信で返す招待候補の上限。接続数が多い環境で配信量が膨らむのを防ぐ。</summary>
        public const int MaxInviteCandidates = 8;

        private readonly IPartyStore _store;

        /// <summary>
        /// パーティ ID の採番器（#29-2）。プロセス連番をやめた理由は
        /// <see cref="GatewayEntityIdGenerator"/> を参照。
        /// </summary>
        private readonly GatewayEntityIdGenerator _ids;

        /// <param name="store">編成と招待の保存先。省略するとプロセス内のインメモリ実装を使う。</param>
        /// <param name="ids">ID 採番器。省略すると環境変数から Gateway ID を決めて作る。</param>
        public PartyService(IPartyStore? store = null, GatewayEntityIdGenerator? ids = null)
        {
            _store = store ?? new InMemoryPartyStore();
            _ids = ids ?? GatewayEntityIdGenerator.CreateDefault();
        }

        /// <summary>指定ユーザーが所属するパーティ ID。未所属なら null。</summary>
        public string? GetPartyId(string userId)
            => _store.TryGetPartyIdByUser(userId, out string? partyId) ? partyId : null;

        public bool TryGetInvite(string userId, out PartyInviteData invite)
            => _store.TryGetInvite(userId, out invite);

        public long GetRevision(string partyId)
            => _store.TryGetParty(partyId, out PartyData? party) ? party.Revision : 0;

        public bool TryGetParty(string partyId, out PartyData? party)
            => _store.TryGetParty(partyId, out party);

        public PartySnapshot CreateSnapshot(
            PartyData party,
            Func<string, string> zoneNameResolver,
            Func<string, bool> onlineResolver,
            Func<string, (VitalsSnapshot Vitals, CharacterClass Class)> vitalsResolver)
        {
            ArgumentNullException.ThrowIfNull(party);
            var members = new List<PartyMemberSnapshot>(party.Members.Count);
            for (int i = 0; i < party.Members.Count; i++)
            {
                string userId = party.Members[i];
                (VitalsSnapshot vitals, CharacterClass characterClass) = vitalsResolver(userId);
                members.Add(new PartyMemberSnapshot(
                    i,
                    userId,
                    zoneNameResolver(userId),
                    string.Equals(userId, party.LeaderUserId, StringComparison.Ordinal),
                    onlineResolver(userId),
                    vitals.CurrentHealth,
                    vitals.MaxHealth,
                    vitals.CurrentMana,
                    vitals.MaxMana,
                    characterClass));
            }

            return new PartySnapshot(party.PartyId, party.LeaderUserId, members);
        }

        /// <summary>
        /// パーティ 1 件の状態を、表示用の情報つきで返します。
        /// </summary>
        /// <param name="partyId">パーティ ID。</param>
        /// <param name="zoneNameResolver">UserId から現在ゾーン名を引く関数。</param>
        /// <param name="onlineResolver">UserId が接続中かを判定する関数。</param>
        /// <returns>パーティの状態。存在しない場合は null。</returns>
        public PartySnapshot? GetSnapshot(
            string partyId,
            Func<string, string> zoneNameResolver,
            Func<string, bool> onlineResolver,
            Func<string, (VitalsSnapshot Vitals, CharacterClass Class)> vitalsResolver)
        {
            if (!_store.TryGetParty(partyId, out PartyData? party))
                return null;

            return CreateSnapshot(party, zoneNameResolver, onlineResolver, vitalsResolver);
        }

        /// <summary>
        /// 解散を伝えるための、メンバーが空のスナップショットを作ります。
        /// </summary>
        /// <param name="partyId">解散したパーティ ID。</param>
        /// <returns>メンバー 0 件のスナップショット。</returns>
        public static PartySnapshot CreateDisbandedSnapshot(string partyId)
            => new(partyId, string.Empty, Array.Empty<PartyMemberSnapshot>());

        /// <summary>指定パーティの現在のメンバー（配信先の決定に使う）。</summary>
        public IReadOnlyList<string> GetMemberUserIds(string partyId)
            => _store.TryGetParty(partyId, out PartyData? party)
                ? party.Members.ToArray()
                : Array.Empty<string>();

        /// <summary>
        /// 招待候補（接続中・自分以外・どのパーティにも未所属）を返します。
        ///
        /// Bot スウォーム検証では接続数が数百になるため、件数は
        /// <see cref="MaxInviteCandidates"/> で頭打ちにする。HUD が扱えるのは先頭 4 件で、
        /// 全員分を配信しても帯域を使うだけになる。
        /// </summary>
        /// <param name="requesterUserId">要求したユーザー。</param>
        /// <param name="onlineUserIds">現在接続中の全ユーザー。</param>
        /// <returns>招待できるユーザーの一覧（最大 <see cref="MaxInviteCandidates"/> 件）。</returns>
        public IReadOnlyList<string> GetInviteCandidates(string requesterUserId, IEnumerable<string> onlineUserIds)
        {
            var candidates = new List<string>(MaxInviteCandidates);
            foreach (string userId in onlineUserIds)
            {
                if (candidates.Count >= MaxInviteCandidates)
                    break;
                if (string.Equals(userId, requesterUserId, StringComparison.Ordinal))
                    continue;
                if (_store.TryGetPartyIdByUser(userId, out _))
                    continue;

                candidates.Add(userId);
            }

            return candidates;
        }

        /// <summary>
        /// 招待を送ります。招待者が未所属の場合は、その人をリーダーとする新パーティを暗黙に作ります。
        /// </summary>
        /// <param name="inviterUserId">招待するユーザー。</param>
        /// <param name="targetUserId">招待される相手。</param>
        /// <param name="nowUtc">現在時刻。</param>
        /// <param name="partyId">招待に紐づくパーティ ID。</param>
        /// <param name="createdParty">新しくパーティを作った場合は <c>true</c>。</param>
        /// <returns>処理結果。</returns>
        public PartyCommandResult Invite(
            string inviterUserId,
            string targetUserId,
            DateTime nowUtc,
            out string partyId,
            out bool createdParty)
        {
            partyId = string.Empty;
            createdParty = false;

            if (string.IsNullOrEmpty(inviterUserId) ||
                string.IsNullOrEmpty(targetUserId) ||
                string.Equals(inviterUserId, targetUserId, StringComparison.Ordinal))
            {
                return PartyCommandResult.InvalidTarget;
            }

            if (_store.TryGetPartyIdByUser(targetUserId, out _))
                return PartyCommandResult.InvalidState;

            PartyData inviteParty;
            if (_store.TryGetPartyIdByUser(inviterUserId, out string? existingPartyId))
            {
                if (!_store.TryGetParty(existingPartyId, out PartyData? party))
                    return PartyCommandResult.InvalidState;
                if (!string.Equals(party.LeaderUserId, inviterUserId, StringComparison.Ordinal))
                    return PartyCommandResult.NotLeader;

                // ここでの定員判定は「無駄な招待を出さない」ための早期判定でしかない。
                // 実際に枠を確保するのは承諾時の TryAddMember（＝定員は 1 往復の中で守られる）。
                if (party.Members.Count >= MaxMembers)
                    return PartyCommandResult.PartyFull;

                partyId = existingPartyId;
                inviteParty = party;
            }
            else
            {
                if (!TryCreateParty(inviterUserId, out string createdPartyId))
                    return PartyCommandResult.InvalidState;

                partyId = createdPartyId;
                createdParty = true;
                if (!_store.TryGetParty(partyId, out PartyData? createdPartyData)) return PartyCommandResult.InvalidState;
                inviteParty = createdPartyData;
            }

            if (!_store.TrySaveInvite(targetUserId, new PartyInviteData(partyId, inviterUserId, nowUtc + InviteLifetime), inviteParty.Revision, nowUtc, out PartyInviteData? replacedInvite))
            {
                if (createdParty) _store.TryDisbandAbandonedParty(partyId, inviteParty.Revision, nowUtc);
                return PartyCommandResult.InvalidState;
            }
            if (replacedInvite is PartyInviteData replaced && !string.Equals(replaced.PartyId, partyId, StringComparison.Ordinal))
                _store.TryDisbandAbandonedParty(replaced.PartyId, replaced.PartyRevision, nowUtc);
            return PartyCommandResult.Changed;
        }

        /// <summary>
        /// 届いている招待へ応答します。辞退の場合は招待を破棄するだけです。
        /// </summary>
        /// <param name="userId">応答するユーザー。</param>
        /// <param name="partyId">応答対象のパーティ ID。</param>
        /// <param name="accept">承諾する場合は <c>true</c>。</param>
        /// <param name="nowUtc">現在時刻。</param>
        /// <param name="inviterUserId">招待を出したユーザー。招待が見つからない場合は空。</param>
        /// <param name="partyDisbanded">辞退の結果パーティが畳まれた場合は <c>true</c>。</param>
        /// <returns>処理結果。</returns>
        public PartyCommandResult RespondToInvite(
            string userId,
            string partyId,
            bool accept,
            DateTime nowUtc,
            out string inviterUserId,
            out bool partyDisbanded)
        {
            inviterUserId = string.Empty;
            partyDisbanded = false;

            if (!_store.TryGetInvite(userId, out PartyInviteData invite) ||
                !string.Equals(invite.PartyId, partyId, StringComparison.Ordinal))
            {
                return PartyCommandResult.InviteExpired;
            }

            // 読み出した直後に別 Gateway が再招待しても、ここで提示する revision が違うため
            // 新しい招待は消えない。消費に勝てた 1 人だけが承諾/辞退へ進む。
            if (!_store.TryConsumeInvite(userId, partyId, invite.Revision, nowUtc, out PartyInviteData consumed))
                return PartyCommandResult.InviteExpired;

            inviterUserId = consumed.FromUserId;

            if (nowUtc > consumed.ExpiresUtc)
            {
                partyDisbanded = CleanUpAbandonedParty(consumed, nowUtc);
                return PartyCommandResult.InviteExpired;
            }

            if (!accept)
            {
                // 辞退で「リーダー 1 人だけ」が残るなら、その場で畳んで招待可能な状態へ戻す。
                partyDisbanded = CleanUpAbandonedParty(consumed, nowUtc);
                return PartyCommandResult.Changed;
            }

            if (_store.TryGetPartyIdByUser(userId, out _))
                return PartyCommandResult.InvalidState;

            // 「読んで、定員を見て、加える」を 1 往復に閉じる。分けたままだと、2 台が同時に
            // 「3 人目のパーティ」を読んで両方が 4 人目を通し、後書きが先の 1 人を静かに消す。
            for (int attempt = 0; attempt < StoreRetry.MaxAttempts; attempt++)
            {
                // 招待の間にリーダーが抜けるなどしてパーティが消えている場合がある。
                if (!_store.TryGetParty(partyId, out PartyData? party))
                    return PartyCommandResult.InviteExpired;

                PartyWriteResult result = _store.TryAddMember(partyId, party.Revision, userId, MaxMembers);
                if (result.Committed)
                    return PartyCommandResult.Changed;

                // 版が食い違った＝別 Gateway が先に書いた。読み直して同じ判断からやり直す。
                // やり直した結果が PartyFull になることもある（それが正しい答え）。
                if (result.ShouldReloadAndRetry)
                    continue;

                return MapRejection(result.Rejection);
            }

            // 読み直しを使い切った。加入させずにユーザーへ返す（黙って通すより落ちるほうが安全）。
            return PartyCommandResult.InvalidState;
        }

        /// <summary>
        /// ストアが返した拒否理由を、クライアントへ返す結果へ写します。
        /// 握り潰して InvalidState 一本にすると「満員」と「既に所属」の区別が表示から消える。
        /// </summary>
        private static PartyCommandResult MapRejection(PartyWriteRejection rejection) => rejection switch
        {
            PartyWriteRejection.PartyFull => PartyCommandResult.PartyFull,
            PartyWriteRejection.PartyNotFound => PartyCommandResult.InviteExpired,
            PartyWriteRejection.UserAlreadyInParty => PartyCommandResult.InvalidState,
            _ => PartyCommandResult.InvalidState,
        };

        /// <summary>
        /// パーティから抜けます。リーダーが抜けた場合はオンラインの最古参へ委譲します。
        /// </summary>
        /// <param name="userId">抜けるユーザー。</param>
        /// <param name="onlineResolver">UserId が接続中かを判定する関数。</param>
        /// <param name="partyId">抜けたパーティ ID。</param>
        /// <param name="disbanded">解散した場合は <c>true</c>。</param>
        /// <param name="affectedUserIds">
        /// 操作前にそのパーティへ属していた全員。解散時は索引が空になり配信先を引けなくなるため、
        /// 呼び出し側が通知先を決められるよう変更前の顔ぶれを返します。
        /// </param>
        /// <returns>処理結果。</returns>
        public PartyCommandResult Leave(
            string userId,
            Func<string, bool> onlineResolver,
            out string partyId,
            out bool disbanded,
            out IReadOnlyList<string> affectedUserIds)
        {
            partyId = string.Empty;
            disbanded = false;
            affectedUserIds = Array.Empty<string>();

            for (int attempt = 0; attempt < StoreRetry.MaxAttempts; attempt++)
            {
                if (!_store.TryGetPartyIdByUser(userId, out string? foundPartyId))
                    return PartyCommandResult.InvalidState;
                if (!_store.TryGetParty(foundPartyId, out PartyData? party))
                    return PartyCommandResult.InvalidState;

                partyId = foundPartyId;

                // 通知先は「操作前の顔ぶれ」。読み直すたびに取り直さないと、他 Gateway の
                // 変更を挟んだあとで古い顔ぶれへ配信してしまう。
                affectedUserIds = party.Members.ToArray();

                PartyWriteResult result = RemoveMember(party, userId, onlineResolver);
                if (result.Committed)
                {
                    disbanded = result.Disbanded;
                    _store.RemoveInvite(userId);
                    return PartyCommandResult.Changed;
                }

                if (result.ShouldReloadAndRetry)
                    continue;

                return PartyCommandResult.InvalidState;
            }

            return PartyCommandResult.InvalidState;
        }

        /// <summary>
        /// メンバーを追放します。リーダーだけが実行でき、自分自身は追放できません。
        /// </summary>
        /// <param name="leaderUserId">追放するリーダー。</param>
        /// <param name="targetUserId">追放される相手。</param>
        /// <param name="onlineResolver">UserId が接続中かを判定する関数。</param>
        /// <param name="partyId">対象のパーティ ID。</param>
        /// <param name="disbanded">解散した場合は <c>true</c>。</param>
        /// <param name="affectedUserIds">操作前にそのパーティへ属していた全員。</param>
        /// <returns>処理結果。</returns>
        public PartyCommandResult Kick(
            string leaderUserId,
            string targetUserId,
            Func<string, bool> onlineResolver,
            out string partyId,
            out bool disbanded,
            out IReadOnlyList<string> affectedUserIds)
        {
            partyId = string.Empty;
            disbanded = false;
            affectedUserIds = Array.Empty<string>();

            for (int attempt = 0; attempt < StoreRetry.MaxAttempts; attempt++)
            {
                if (!_store.TryGetPartyIdByUser(leaderUserId, out string? foundPartyId))
                    return PartyCommandResult.InvalidState;
                if (!_store.TryGetParty(foundPartyId, out PartyData? party))
                    return PartyCommandResult.InvalidState;

                // 権限と対象の判定は読み直すたびにやり直す。前回の読みで通った判断が、
                // 他 Gateway の書き込みのあとでも通るとは限らない（リーダーが移っている等）。
                if (!string.Equals(party.LeaderUserId, leaderUserId, StringComparison.Ordinal))
                    return PartyCommandResult.NotLeader;

                if (string.Equals(leaderUserId, targetUserId, StringComparison.Ordinal))
                    return PartyCommandResult.InvalidTarget;

                if (!party.Members.Contains(targetUserId))
                    return PartyCommandResult.InvalidTarget;

                partyId = foundPartyId;
                affectedUserIds = party.Members.ToArray();

                PartyWriteResult result = RemoveMember(party, targetUserId, onlineResolver);
                if (result.Committed)
                {
                    disbanded = result.Disbanded;
                    _store.RemoveInvite(targetUserId);
                    return PartyCommandResult.Changed;
                }

                if (result.ShouldReloadAndRetry)
                    continue;

                return PartyCommandResult.InvalidState;
            }

            return PartyCommandResult.InvalidState;
        }

        /// <summary>
        /// 切断したユーザーの扱いを決めます。仕様どおりメンバーからは外さず、
        /// リーダーだった場合だけオンラインの誰かへ委譲します。
        /// </summary>
        /// <param name="userId">切断したユーザー。</param>
        /// <param name="onlineResolver">UserId が接続中かを判定する関数。</param>
        /// <param name="partyId">対象のパーティ ID。所属していなければ空。</param>
        /// <returns>リーダーが移るなど、配信し直すべき変化があった場合は <c>true</c>。</returns>
        public bool HandleDisconnect(string userId, Func<string, bool> onlineResolver, out string partyId)
        {
            partyId = string.Empty;
            _store.RemoveInvite(userId);

            if (!_store.TryGetPartyIdByUser(userId, out string? foundPartyId))
                return false;

            partyId = foundPartyId;

            for (int attempt = 0; attempt < StoreRetry.MaxAttempts; attempt++)
            {
                if (!_store.TryGetParty(foundPartyId, out PartyData? party))
                    return true;

                // 切断してもメンバーからは外さない（IsOnline が false になるだけ）。
                if (!string.Equals(party.LeaderUserId, userId, StringComparison.Ordinal))
                    return true;

                string? successor = FindSuccessor(party, userId, onlineResolver);
                if (successor == null)
                    return true;

                PartyWriteResult result = _store.TrySetLeader(foundPartyId, party.Revision, successor);
                if (result.Committed || !result.ShouldReloadAndRetry)
                    return true;

                // 版が食い違った。委譲先を選び直す（先に選んだ相手が抜けている可能性がある）。
            }

            return true;
        }

        /// <summary>
        /// 期限切れの招待を取り除き、破棄した招待の宛先を返します。
        /// </summary>
        /// <param name="nowUtc">現在時刻。</param>
        /// <returns>招待が期限切れになったユーザーの一覧。</returns>
        public IReadOnlyList<string> SweepExpiredInvites(DateTime nowUtc)
        {
            List<KeyValuePair<string, PartyInviteData>>? expired = null;
            foreach ((string userId, PartyInviteData invite) in _store.GetAllInvites())
            {
                if (nowUtc > invite.ExpiresUtc)
                    (expired ??= new List<KeyValuePair<string, PartyInviteData>>()).Add(new(userId, invite));
            }

            if (expired == null)
                return Array.Empty<string>();

            List<string>? consumedUserIds = null;
            foreach ((string userId, PartyInviteData invite) in expired)
            {
                if (_store.TryConsumeInvite(userId, invite.PartyId, invite.Revision, nowUtc, out PartyInviteData consumed))
                {
                    (consumedUserIds ??= new List<string>()).Add(userId);
                    CleanUpAbandonedParty(consumed, nowUtc);
                }
            }

            return consumedUserIds ?? (IReadOnlyList<string>)Array.Empty<string>();
        }

        /// <summary>
        /// 招待が辞退・期限切れになった結果「リーダー 1 人だけで、宛先の残っていないパーティ」に
        /// なったものを解散します。招待した本人が未所属状態へ戻り、他の人から招待できるようになります。
        /// </summary>
        /// <param name="partyId">確認するパーティ ID。</param>
        /// <returns>解散した場合は <c>true</c>。</returns>
        public bool CleanUpAbandonedParty(string partyId, DateTime nowUtc)
        {
            return _store.TryGetParty(partyId, out PartyData? party) &&
                   _store.TryDisbandAbandonedParty(partyId, party.Revision, nowUtc);
        }

        private bool CleanUpAbandonedParty(PartyInviteData invite, DateTime nowUtc)
            => _store.TryDisbandAbandonedParty(invite.PartyId, invite.PartyRevision, nowUtc);

        private bool TryCreateParty(string leaderUserId, out string partyId)
        {
            // 採番元の Gateway と起動が ID に入るので、ログとテストで追いやすいまま
            // 2 台以上でも衝突しない。プロセス連番のままだと、共有ストアを差した瞬間に
            // 両 Gateway の party-1 が同じキーへ上書き保存され、片方が静かに消える。
            partyId = _ids.Next(GatewayEntityIdGenerator.PartyKind);
            PartyWriteResult result = _store.TryCreateParty(partyId, leaderUserId);
            if (result.Committed)
                return true;

            partyId = string.Empty;
            return false;
        }

        /// <summary>
        /// メンバーを 1 名取り除く単位操作を 1 回だけ試みます。
        /// 委譲先の方針（オンラインの最古参）はここで決め、実際に外す・畳む・移すは
        /// ストア側が 1 往復で行う。**分けて書くと、抜けた瞬間の「リーダー不在のパーティ」や
        /// 「解散したのに所属索引が残った人」が他 Gateway から見えてしまう。**
        /// </summary>
        /// <param name="party">直前に読んだスナップショット（版の出どころ）。</param>
        /// <param name="userId">取り除く相手。</param>
        /// <param name="onlineResolver">UserId が接続中かを判定する関数。</param>
        private PartyWriteResult RemoveMember(PartyData party, string userId, Func<string, bool> onlineResolver)
        {
            string? successor = string.Equals(party.LeaderUserId, userId, StringComparison.Ordinal)
                ? FindSuccessor(party, userId, onlineResolver)
                : null;

            return _store.TryRemoveMember(party.PartyId, party.Revision, userId, successor, DisbandWhenAtMost);
        }

        /// <summary>
        /// 次のリーダーを選びます。オンラインの最古参を優先し、居なければ委譲しません。
        /// </summary>
        private static string? FindSuccessor(PartyData party, string leavingUserId, Func<string, bool> onlineResolver)
        {
            foreach (string candidate in party.Members)
            {
                if (string.Equals(candidate, leavingUserId, StringComparison.Ordinal))
                    continue;
                if (onlineResolver(candidate))
                    return candidate;
            }

            return null;
        }
    }
}
