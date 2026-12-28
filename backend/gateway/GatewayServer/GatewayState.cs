using LiteNetLib;
using Seamless.Networking;
using Seamless.Progression;
using System;

namespace GatewayServer
{
    internal enum RemoteBatchSequenceExhaustionState
    {
        None,
        AwaitingCommandTerminal,
        AwaitingInvalidationAck,
        Retiring,
    }

    internal readonly record struct ZoneQueryFence(long OwnerFencingToken, int QueryVersion)
    {
        public static bool IsValid(long ownerFencingToken, long queryVersion) =>
            ownerFencingToken > 0 && queryVersion > 0;
        public bool Matches(long ownerFencingToken, int queryVersion) =>
            OwnerFencingToken == ownerFencingToken && QueryVersion == queryVersion;
        public bool CanApplyResponse(ZoneQueryFence response, long currentOwnerFencingToken) =>
            this == response && OwnerFencingToken == currentOwnerFencingToken;
    }

    internal static class ZoneQueryOwnershipValidator
    {
        public static bool TryApply(
            Func<SessionOwnershipLookup> lookup,
            string sessionId,
            string gatewayId,
            long fencingToken,
            DateTime nowUtc,
            Action apply)
        {
            SessionOwnershipLookup current;
            try
            {
                current = lookup();
            }
            catch
            {
                return false;
            }

            SessionOwnership ownership = current.Ownership;
            if (current.Status != SessionOwnershipStatus.OwnedBySelf ||
                !string.Equals(ownership.SessionId, sessionId, StringComparison.Ordinal) ||
                !string.Equals(ownership.GatewayId, gatewayId, StringComparison.Ordinal) ||
                ownership.FencingToken != fencingToken ||
                ownership.IsLeaseExpired(nowUtc))
                return false;

            apply();
            return true;
        }
    }

    internal static class AdventurePermitIssueBoundary
    {
        public static bool CanIssueInitialPermit(bool zoneReady, bool fullSyncSent) => zoneReady && fullSyncSent;
    }

    /// <summary>
    /// Zone からの生存値報告が、現在の権威 Zone と転送世代に属するかを判定します。
    /// 転送コミット後に退役 Zone から遅れて届いた報告で、新しい HP snapshot を上書きしないための境界です。
    /// </summary>
    internal static class PlayerVitalsReportRouteValidator
    {
        public static bool IsCurrent(bool isFromCurrentZone, int reportedTransferSequence, int currentTransferSequence)
            => isFromCurrentZone && reportedTransferSequence == currentTransferSequence;
    }

    /// <summary>
    /// Gateway の権威状態から Zone へ送る戦闘派生値です。
    /// 転送完了時にも毎回現在の装備状態から再計算し、プレウォーム時点の古い値を再利用しません。
    /// </summary>
    internal readonly record struct PlayerCombatStatsProjection(int MaxHealth, int Attack, int FlatDefense)
    {
        public static PlayerCombatStatsProjection Resolve(StatusSnapshot status, InventoryService inventories, string userId)
            => new(status.MaxHealth, status.Attack, inventories.GetEquippedBodyFlatDefense(userId));

        /// <summary>保存済み（または再読込済み）進行 snapshot だけから公開戦闘値を導出します。</summary>
        public static PlayerCombatStatsProjection Resolve(
            Persistence.PlayerProgressSnapshot snapshot,
            InventoryService inventories)
        {
            StatusSnapshot status = StatusService.ResolveSnapshot(snapshot.Status);
            return new(status.MaxHealth, status.Attack, inventories.GetBodyFlatDefense(snapshot.Inventory));
        }
    }

    /// <summary>
    /// 非同期保存中に転送先へ出してよい戦闘値と、転送 Ready 前の snapshot fence を判定します。
    /// </summary>
    internal static class PlayerCombatStatsPublication
    {
        public static PlayerCombatStatsProjection ForTransfer(
            PlayerCombatStatsProjection committed,
            PlayerCombatStatsProjection live,
            bool isProgressSavePending)
            => isProgressSavePending ? committed : live;

        public static bool IsSnapshotAfterFence(uint snapshotSequence, uint fence)
            => unchecked(snapshotSequence - fence) > 0u && unchecked(snapshotSequence - fence) < 0x80000000u;
    }

    /// <summary>
    /// 接続中クライアントセッションの実行時ルーティング状態です。
    /// </summary>
    internal sealed class GatewaySession
    {
        public required string SessionId { get; init; }
        public required string UserId { get; init; }
        /// <summary>Auth トークンに署名済みの表示名。クライアント入力は採用しない。</summary>
        public string DisplayName { get; init; } = string.Empty;
        public required NetPeer ClientPeer { get; init; }
        /// <summary>開発用固定 token のセッションは、allowlist にあっても管理権限を得られません。</summary>
        public bool IsDevelopmentTokenSession { get; init; }

        /// <summary>LiteNetLib ルーティング用の整数ゾーン ID。</summary>
        public int CurrentZoneId { get; set; }

        /// <summary>
        /// 所有権ストアから受け取った fencing token（#29）。リース延長・解放のたびに提示する。
        /// 0 は所有権を取れていないことを表す。持ち歩いていないと、引き取られた後に
        /// このプロセスが出す更新を誰も弾けず、新しい所有者の状態を静かに上書きする。
        /// </summary>
        public long OwnershipFencingToken { get; set; }
        /// <summary>現在のセッション所有期間で最後に発行した ZoneManager 問い合わせ順序。</summary>
        public int LastZoneQueryVersion { get; set; }
        /// <summary>ZoneManagerで現在有効な予約を解放する際のCASペア。</summary>
        public long ZoneReservationOwnerFencingToken { get; set; }
        public long ZoneReservationQueryVersion { get; set; }

        /// <summary>現在のゾーンに対応する LiteNetLib peer。ゾーンが切断された場合は null。</summary>
        public NetPeer? ZonePeer { get; set; }
        public string CurrentZoneName { get; set; } = string.Empty;
        /// <summary>Say/presence の共有境界に使う ZoneManager の安定 ID。未確定時は空。</summary>
        public string CurrentZoneManagerId { get; set; } = string.Empty;
        public bool IsTransferPending { get; set; }
        public DateTime LastTransferUtc { get; set; } = DateTime.MinValue;
        public NetPeer? PrewarmZonePeer { get; set; }
        public int PrewarmZoneId { get; set; } = -1;
        public string PrewarmZoneName { get; set; } = string.Empty;

        /// <summary>
        /// TransferReady を待っている移動先。CurrentZone/ZonePeer はコミットまで旧ゾーンを指し続ける。
        /// </summary>
        public NetPeer? PendingTransferZonePeer { get; set; }
        public int PendingTransferZoneId { get; set; } = -1;
        public string PendingTransferZoneName { get; set; } = string.Empty;
        public DateTime PendingTransferStartedUtc { get; set; } = DateTime.MinValue;
        public int NextTransferSequence { get; set; }
        /// <summary>現在の ZonePeer が所有する転送世代。初回参加は 0。</summary>
        public int CurrentTransferSequence { get; set; }
        /// <summary>初回 Zone の spawn 完了と Gateway 側の完全同期送信が揃った後にだけ permit を発行する。</summary>
        public bool IsInitialZoneReady { get; set; }
        public bool IsInitialFullSyncSent { get; set; }
        public bool IsInitialAdventurePermitIssued { get; set; }
        public int PendingTransferSequence { get; set; }

        /// <summary>転送処理の開始時刻（Stopwatch timestamp）。所要時間計測用。</summary>
        public long TransferStartTimeTicks { get; set; }

        /// <summary>再収容処理の開始時刻（Stopwatch timestamp）。所要時間計測用。</summary>
        public long RecoveryStartTimeTicks { get; set; }

        /// <summary>稼働中ゾーンの予告なし切断後、同名の代替ゾーンへの再収容を進めているかを示します。</summary>
        public bool IsRecovering { get; set; }
        public string RecoveryZoneName { get; set; } = string.Empty;
        public DateTime RecoveryNextAttemptUtc { get; set; } = DateTime.MinValue;
        public DateTime RecoveryAttemptStartedUtc { get; set; } = DateTime.MinValue;
        public int RecoveryRetryCount { get; set; }
        public int RecoveryGeneration { get; set; }
        public string RecoveryAttemptZoneManagerId { get; set; } = string.Empty;
        public DateTime RecoveryDisconnectUtc { get; set; } = DateTime.MinValue;

        /// <summary>直近に切断した ZoneManager の割当除外期限です。</summary>
        public Dictionary<string, DateTime> RecoveryExcludedZoneManagerIds { get; } = new(StringComparer.Ordinal);

        /// <summary>コミット直後、旧ゾーンから届くDespawn等の後始末だけを受ける短期経路。</summary>
        public NetPeer? RetiringZonePeer { get; set; }
        public DateTime RetiringZoneUntilUtc { get; set; } = DateTime.MinValue;

        /// <summary>
        /// 移動先がReady前に送ったクライアント宛パケット。
        /// Ownerスポーンを先に届けるとEntityIdだけ新ゾーン用になり、旧ゾーンが入力を失うため保留する。
        /// </summary>
        public List<byte[]> PendingTransferPayloads { get; } = new();

        /// <summary>
        /// Gateway 専用 ZoneTransferred control を Client が適用済みだと確認するまで、
        /// 新 Zone の targeted gameplay を release しないための binding fence です。
        /// </summary>
        public bool IsAwaitingZoneBindingAcknowledgement { get; set; }
        public int PendingZoneBindingZoneId { get; set; } = -1;
        public string PendingZoneBindingBootLifecycleId { get; set; } = string.Empty;
        public string PendingZoneBindingNonce { get; set; } = string.Empty;
        /// <summary>ACK 済みの current frame ID。Zone gameplay envelope にだけ使います。</summary>
        public string CurrentZoneBindingNonce { get; set; } = string.Empty;
        public DateTime PendingZoneBindingDeadlineUtc { get; set; } = DateTime.MinValue;

        /// <summary>進行データのバックグラウンド保存待ち中か。</summary>
        public bool IsPendingProgressSave { get; set; }


        /// <summary>現転送世代で TransferReady より前に発行済みの movement snapshot 連番です。</summary>
        public uint MovementSnapshotFence { get; set; }

        /// <summary>進行保存中に同一セッションから届いた後続制御パケット（順序保証用）。</summary>
        public Queue<byte[]> PendingControlPackets { get; } = new();

        /// <summary>remote-progress で canonical Register 後だけ設置される consumer fence と不変 cache。</summary>
        public long RemoteAttemptGeneration { get; set; }
        public RemoteProgressConsumer? RemoteProgressConsumer { get; set; }
        public RecoveryPlacementHint? RemoteRecoveryPlacementHint { get; set; }
        public PlayerSnapshot? RemoteProgressSnapshot { get; set; }
        public long RemoteCommandEpoch { get; set; }
        public long RemoteNextSequence { get; set; }
        /// <summary>この UDP セッションで完了した progress-state bundle の最後の連番です。0 から始めます。</summary>
        public long RemoteBatchSequence { get; set; }
        /// <summary>long.MaxValue 到達後の terminal/ack/retire 境界を保持します。</summary>
        public RemoteBatchSequenceExhaustionState RemoteBatchSequenceExhaustion { get; set; }
        public bool RemoteBatchSequenceExhausted => RemoteBatchSequenceExhaustion != RemoteBatchSequenceExhaustionState.None;
        public int RemoteCurrentHealth { get; set; } = -1;
        public int RemoteMaximumHealth { get; set; }
        /// <summary>Next due time for the bounded durable-invalidation read/query/apply/ack cycle.</summary>
        public DateTime RemoteNextInvalidationPollUtc { get; set; } = DateTime.MinValue;
        public int RemoteInitialZoneId { get; set; } = -1;
        public string RemoteInitialZoneName { get; set; } = string.Empty;

        /// <summary>Remote guild B1 installs these only after the existing remote admission tuple is authoritative.</summary>
        public RemoteGuildConsumer? RemoteGuildConsumer { get; set; }
        /// <summary>Immutable canonical guild snapshot. Presence is projected only when a packet is emitted.</summary>
        public RemoteGuildSnapshot? RemoteGuildSnapshot { get; set; }
        /// <summary>Recorded mutation awaiting its fenced canonical OwnSnapshot projection and terminal.</summary>
        public RemoteGuildPostCommand? RemoteGuildPostCommand { get; set; }
        /// <summary>Monotonic local read order; a later authoritative read fences earlier completions.</summary>
        public long RemoteGuildReadGeneration { get; set; }
        /// <summary>Last committed v2 guild batch identity for this UDP session; overflow fail-closes the session.</summary>
        public long RemoteGuildBatchSequence { get; set; }

        public RemoteFriendConsumer? RemoteFriendConsumer { get; set; }
        public FriendSnapshot? RemoteFriendSnapshot { get; set; }
        public long RemoteFriendBatchSequence { get; set; }
    }

    /// <summary>
    /// 登録済みゾーンサーバー接続の実行時メタデータです。
    /// </summary>
    internal sealed class ZoneConnection
    {
        /// <summary>LiteNetLib ルーティング用の整数ゾーン ID。</summary>
        public required int ZoneId { get; init; }

        /// <summary>ZoneManager から払い出された GUID。</summary>
        public required string ZoneManagerId { get; init; }
        /// <summary>ZoneManager registration generation. C2 binds each outbox to this exact value.</summary>
        public required long ZoneGeneration { get; init; }
        public required string ZoneName { get; init; }
        /// <summary>Zone 名の推測ではなく、認証済み Zone registration が示す専用 scene 属性。</summary>
        public bool IsAdventureMode { get; init; }
        /// <summary>Zone process 起動時の不透明 identity。Gateway 再起動順序には依存しない。</summary>
        public string BootLifecycleId { get; init; } = string.Empty;
        /// <summary>この登録 tuple に認証済みで束縛した座標原点です。</summary>
        public ZoneCoordinateFrame CoordinateFrame { get; init; }

        public required NetPeer Peer { get; init; }

        /// <summary>Host-local monotonic registration fence. A reconnect never reuses this value.</summary>
        public required long ConnectionAttempt { get; init; }

        /// <summary>Reference fence for the exact registration instance, independent of peer address reuse.</summary>
        public required Guid RegistrationReference { get; init; }

        /// <summary>Host generation that created this immutable registration instance.</summary>
        public required long HostGeneration { get; init; }

        // Workers read only this atomic publication bit and immutable fields; they never touch the zone maps.
        internal int RegistrationIsCurrent = 0;
    }
}
