# Legacy 経路の保存失敗時巻き戻し — 統合で落とした adventure 側基盤の再評価

作成日: 2026-09-16
対象: `docs/adventure-remote-integration-plan_20260915.md` §2 で「develop 基盤を優先して未採用」とした
adventure ブランチの Gateway 基盤（control transaction journal / semantic rebase、committed combat stats の保存境界公開、
movement snapshot fence）を、Legacy 経路を今後も運用する前提で見直した結果。

## 結論

**Legacy 経路の巻き戻しに追加の移植は不要。** adventure ブランチが Gateway 側に持っていた仕組みのうち、
保存失敗時の整合性に必要な部分は develop の `PlayerProgressCoordinator` と control transaction 境界に既に存在する。
未採用のまま残るのは movement snapshot fence だけで、これは多 Gateway の targeted forwarding にしか関係しない。

## 確認した挙動（develop `b5dfc7da` 時点）

### 1. 通常操作（equip / use / shop / gather 等）

- control packet ごとに `TryBeginArtifactControlReceive` が `BeginConservativePlayerDirty` を取り、handler 中の
  `SendControl` は `TryDeferArtifactControlSend` で **client 宛も Zone 宛もすべて** `DeferredControlSends` に溜まる
  （`GatewayLegacyArtifactHooks.cs`）。
- `CompleteArtifactControlTransaction` → `EnqueueProgressSave` が保存ジョブと deferred send を一緒に write queue へ渡す。
- `ProcessCompletedProgressSaves`（`GatewayLegacyProgressPersistence.cs`）
  - Committed: `ApplyCommitSuccess` → deferred realtime effect → deferred send を配信。
  - 失敗: `ApplyCommitFailure` が `_lastSavedByUserId` を DB の再読込値へ合わせ、journal を baseline から replay して
    メモリ状態を巻き戻す（journal が無ければ baseline そのもの）。deferred send は破棄し、client には
    system chat「サーバーの保存に失敗したため、直前の操作は取り消されました。」だけを送る。
- つまり client は **コミット前の状態を一度も見ない** ので、client 側の巻き戻し配信は不要。
  `SyncPlayerCombatStatsToZone` も同じ deferral を通るため、Zone が未確定の攻撃力/防御力を使うことはない
  （adventure ブランチの「committed combat stats」と同じ境界）。

### 2. 冒険操作（permit 付き、`TryCommitAdventureOperation`）

- `PlayerProgressCoordinator.TryCommitAdventureOperationAttempt` が業務 callback → snapshot → `SavePlayer(CAS)` を
  同期で行う。`_dirtyUserIds` に未保存変更があれば `PersistenceFailure` で先に弾く（atomicity 保護）。
- 失敗系はすべて `RollbackUser` でメモリを最終保存値へ戻す:
  callback 例外 / terminal null / `RecordTerminal` 不整合 / 書込み例外 / CAS 競合の再評価上限。
- Gateway 側 `CompleteAdventureEquipmentOperation` / `CompleteAdventureInteraction` は
  Committed / Replayed 以外では `NotReady`（retryable、sequence 未消費）だけを返し、状態は配らない。
  成功時のみ `SendAllInventoryState` / `SendAllQuestStates` / `SyncPlayerCombatStatsToZone`。
- テスト: `AdventureOperationCoordinationTests`
  `SaveFailure_RollsBackServicesAndAdventureStateSoTheSameSequenceCanRetry` /
  `CasReloadFailure_RollsBackWithoutLeakingItsMessageAndTheSameSequenceCanRetry` /
  `CallbackAndInvalidTerminalFailures_RollBackWithoutLeakingExceptionMessagesAndCanRetry` /
  `RepeatedCasConflict_StopsAfterOneBusinessReevaluationAndRollsBackToLatest` /
  `AtomicAdventureCommit_RebasesTheControlTransactionBeforeLaterNormalSave`。
  2026-09-16 に `AdventureOperationCoordinationTests` + `PlayerProgressPersistenceTests` +
  `CombatStatsPublicationTests` + `TargetedForwardingTests` 69 件パスを確認。

### 3. journal / semantic rebase

- coordinator の `BeginTransaction` / `CapturePlayerBefore` / `RebaseTransactionPlayerAfterAdventureCommit` /
  `TakeRebasedSemanticTransactionIds` は develop に存在するが、Gateway 本体は呼んでいない
  （呼ぶのは `BeginConservativePlayerDirty` / `MarkPlayerDirty` / `ApplyCommitFailure` のみ）。
- Gateway 側 journal を持たないことの意味: 保存失敗時は **失敗ジョブに含まれた全操作** が baseline へ戻る
  （semantic rebase で「失敗した packet だけ」を取り除く粒度は無い）。1 control packet = 1 ジョブが基本なので
  実運用上の差は無く、複数 packet が 1 ジョブにまとまる `IsPendingProgressSave` 中の再入も
  `PendingControlPackets` で直列化されている。
- 必要になる条件: 1 ジョブに複数ユーザー / 複数操作を意図的に束ねる設計へ変える場合。現状は無い。

### 4. movement snapshot fence（`TargetedForwarding`）

- adventure ブランチは `TargetedForwardEnvelope.MovementSnapshotSequence` と
  `TargetedForwardLocalState.MovementSnapshotFence` を追加し、転送先が Ready で公表した fence 以下の
  `MovementLatest` を Reject していた（Redis stream が Ready より遅着すると旧位置が出るため）。
- develop には無い。影響するのは **別 Gateway 間の targeted forwarding だけ** で、単一 Gateway の Zone 転送には無関係。
  多 Gateway は ID 衝突 / revision 競合 / Chat 不達が未解消（memory `multi-gateway-blockers`）で運用に乗っていないので、
  多 Gateway を実体化する作業の中で `434033c0` の差分を参考に再導入する。それまでは移植しない。

## 関連

- `docs/adventure-remote-permit-epoch-notes_20260916.md`（remote の permit epoch）
- `docs/progress-persistence-spec.md`
