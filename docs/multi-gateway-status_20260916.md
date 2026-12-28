# マルチ Gateway（#29）の現状整理

作成日: 2026-09-16
目的: `docs/handoff_20260906.md` §15 で「2 台にすると壊れる」と記録した項目が、develop `ee844dd5` 時点で
どこまで解消されているかを、コードと E2E の実行結果で再確認する。

## 結論

`docs/handoff_20260906.md` §15 のブロッカー（ID 衝突・revision 競合・Chat 不達・所有権無し packet の破棄）は
**2026-09-07〜09-09 の一連のコミットで解消済み**で、2 Gateway + 2 ZoneManager + 共有 Redis / PostgreSQL の
E2E が develop で通る。残っているのは配備側の設定と実クライアント検証で、Gateway 本体の設計課題は無い。

## 解消済み（コミットと証跡）

| 旧ブロッカー | 解消コミット | 証跡（E2E） |
|---|---|---|
| Party / Guild の ID がプロセス連番で衝突 | `f860e1a3` stop minting party and guild ids from a per-process counter | `Phase6RealtimeE2ETests.ClientsOnTwoGateways_…` の `VerifyPartyLifecycle` / `VerifyGuildLifecycle` |
| Party / Guild 書込みが非原子的 | `019a8e22` make party and guild writes atomic unit operations | 同上 |
| ギルド固定 1 行の revision 競合、再読込・再試行なし | `2f46e5ee` persist guilds per shared identity / `4ffbc1c3` reconcile guilds across gateways | 同上、`GatewayLegacyProgressPersistence.ProcessGuildRefreshResult` の再試行 |
| Chat（Global / Say / Party）が 2 台間で届かない | `6197a0ad` cross-gateway pub/sub and presence via Redis | `VerifyGlobalOrderingAndSayScope`（順序保持と Say の zone スコープ） |
| Party 状態が 2 台間で見えない | `8a16c471` route party state across gateways / `f55f75d4` | `VerifyPartyLifecycle` |
| 所有権の無い session 宛 targeted packet の即破棄 | `TargetedForwarding`（Redis stream + ownership fencing + route 再検証） | `VerifyTargetedReliableForwarding`、`MultiGatewayE2ETests.GhostUpdateAndRemoveCrossGateways…` |
| Ghost の欠落 / 重複 | 共有 Zone registry と ghost topology | `Phase6FailureE2ETests.RestartedZoneManagerRetainsSharedRegistryAndGhostTopologyContinuity` / `RestartedGhostDeliveryGatewayReceivesARecoverySnapshot…` |
| 障害系（Gateway kill、Redis 断、sticky UDP） | Session ownership lease + fencing、StickyUdpProxy | `Phase6FailureE2ETests.KilledGatewayLease…` / `RedisOutageFailsClosed…`、`MultiGatewayE2ETests.StickyUdpFlowsAreDistributed…` |
| 同一ユーザーの同時操作が 2 台で二重実行 | ownership fencing | `MultiGatewayE2ETests.ConcurrentSameUserAdventureRequestAcrossGateways_RejectsSecondOwnerAndResyncsOneCommittedReward` |

2026-09-16 実行: `MultiGatewayE2ETests` + `Phase6RealtimeE2ETests` + `Phase6FailureE2ETests` = 10 件すべて成功（2 分 9 秒、Testcontainers）。

## 残っているもの

| 項目 | 状態 | メモ |
|---|---|---|
| `deploy/k8s/gateway.yaml` の `replicas: 1` | 未変更 | `GATEWAY_ID` 未設定時は Pod 名（HOSTNAME）を使うので replicas を増やすだけで ID は一意。UDP `LoadBalancer` Service に `sessionAffinity: ClientIP` が無く、NAT リバインド時に別 Pod へ流れ得る（E2E の `StickyUdpProxy` はこの前提で通しているが、実クラスタでの確認は未実施） |
| Client の shard 指定 | 無し | Service の振り分けに任せる設計。所有権は Redis lease が握るので、別 Gateway へ流れた場合は lease 期限後に再接続で回復する（`KilledGatewayLease…` と同じ経路） |
| movement snapshot fence（`TargetedForwarding`） | 未移植 | 同一 zone / 同一 transfer 内で Ready より前の `MovementLatest` が Redis stream 経由で遅着する窓。zone / transfer sequence 違いは既存 validator が Reject する。`434033c0` を参考に、実クラスタで旧位置のちらつきが観測されたら入れる（`docs/adventure-legacy-rollback-review_20260916.md` §4） |
| 実クライアント（Unity）2 台を別 Gateway に繋ぐ実機検証 | 未実施 | E2E は `TestGameClient`。gate 2 昇格後の実機検証（`docs/gate2-v2-verification-checklist_20260915.md`）と同時にやるのが効率的 |

## メモリの訂正

`multi-gateway-blockers` メモリ（2026-09-07 作成）の「ブロッカーは外れたは誤り」は、その後のコミットで
事実と合わなくなっていたため 2026-09-16 に書き換えた。以後はこの文書を正とする。
