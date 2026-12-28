# remote 成果物の adventure permit epoch 整理

作成日: 2026-09-16
対象: `docs/adventure-remote-integration-plan_20260915.md` §2 の「remote の permit epoch は Gateway プロセス内カウンタ」の再評価（多 Gateway での permit 再発行フロー）。

## 結論

**remote では permit epoch を永続化・共有する必要はない。** 多 Gateway で問題になる経路は無く、追加実装は不要。
根拠は「epoch が何の権威にも使われていない」ことにある。

| 用途 | Legacy | remote |
|---|---|---|
| 永続的な一回限り実行 | `AdventureOperationRequest(permit.Epoch, OperationSequence, fingerprint)` を `PlayerProgressCoordinator.TryCommitAdventureOperation` の ledger に記録 | canonical command の `(CommandEpoch, Sequence, CommandInputHash)` を ProgressServer が `trade_proof.command_result` に記録（`NormalProgressService`: 既知 sequence は保存済み結果を replay、入力差異は `IdempotencyConflict`） |
| epoch の発番 | `_progress.GetNextAdventurePermitEpoch(userId)`（DB、user ごとに単調） | `Interlocked.Increment(ref _remoteAdventurePermitEpoch)`（プロセス内） |
| `OperationSequence` の検証 | ledger の watermark（`AdventureOperationStateMachine`） | `> 0` のみ。`PendingRemoteAdventureOperations` が session ごとに 1 件を直列化 |
| permit そのものの照合 | `AdventureOperationPermitAuthority`（Gateway ローカル、ランダム GUID、gatewayId / ownership fencing token / zone instance / transfer generation を検査） | 同左 |
| Client 側の意味 | `AdventureOperationClientState.ApplyPermit`: `(epoch, SessionId, ZoneInstanceId, TransferGeneration)` が同じなら同じ操作列（sequence 継続・in-flight 維持）、違えば sequence=1 から | 同左 |

remote の epoch は Gateway 側では **どこにも書き込まれず**、`AdventureOperationPermitPacket.AdventurePermitEpoch` として Client に渡り、Client が「同じ操作列か」を判定するタグとしてだけ使われる。

## 多 Gateway で起こり得ること

1. **Gateway A の permit を Gateway B に提示する** — B の `AdventureOperationPermitAuthority` は A の permit を知らないので `UnknownOrSuperseded`。仮に値を知っていても `found.GatewayId != gatewayId` と ownership の `GatewayId` / `FencingToken` 不一致で `OwnershipLost`（`AdventureOperationProtocolTests.PermitAuthority_RenewsBeyondFifteenMinutes_AndRejectsOldGatewayFence`）。
2. **B のカウンタが A と同じ epoch 値を出す** — Client の binding は SessionId を含み、SessionId は `SessionHello2` ごとに新規 GUID（`GatewayServer.cs` の `SessionId = Guid.NewGuid()`）なので、別 Gateway の session は必ず別 binding になる。sequence は 1 に戻り、旧 in-flight は捨てられる（`AdventureOperationProtocolTests.ClientState_NewSessionWithCoincidingEpoch_StartsANewOperationSeries`、2026-09-16 追加）。
3. **Zone 転送** — 転送は同じ Gateway 内で完結し `TransferGeneration` が進むので、epoch が同じでも binding が変わる。
4. **Gateway 再起動でカウンタが 0 に戻る** — permit 台帳も session も一緒に消えるので衝突相手が存在しない。効果の重複は ProgressServer の `(CommandEpoch, Sequence)` で防がれる。
5. **同じ Gateway 内での epoch 再利用** — refresh は `existingEpoch` を渡して同じ epoch を維持する設計（`SendAdventureOperationPermit(session, permit.Epoch)`）。新規発行は単調なので再利用は起きない。

## 残る注意点（実装は不要、設計として把握しておく）

- remote の replay 防御は **ProgressServer の command idempotency だけ** に依存する。Gateway 側の `OperationSequence` は診断情報であり権威ではない。Legacy の watermark を remote に移植する動機は無いが、「Gateway だけで replay を弾く」要件が将来出た場合は epoch の永続化とセットで検討する。
- `AdventurePermitEpoch = 0` は「permit 無し（通常 Zone）」の意味で使う（`SendAdventureOperationDisabled`）。remote カウンタは 1 から始まるので衝突しない。
- Gateway プロセス内カウンタは `long` で、1 プロセスの寿命内に枯渇しない。
