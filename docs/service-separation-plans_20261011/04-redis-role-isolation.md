# SEP-04 Redisの正しさを守る状態と大量配信の隔離

作成日: 2026年10月11日。版: 第8回レビュー指摘反映版。状態: **計画初版。実装・ゲーム検証・配備は未実施。**
優先度: **P0**。依存段階: **W1**。[全体索引](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/README.md) / [優先順位と依存関係](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)。

ownership・registry・lease・回復配送と、Party・chat等の変動する配信負荷を用途別に扱う。論理prefix分離と物理資源隔離を区別する。

## 1 現状と対象

**P0・具体化不足。** Gatewayのownership、presence、Party、chat配信、targeted forward等は同じmultiplexerを使う。ZoneManagerにもRedis registryとoutbox leaseがある。現行マニフェストのRedisは1台、maxmemory 256mb、noevictionである。noevictionは勝手なキー退去を避けるが、上限時の書込失敗やCPU・接続の競合まで除くものではない。

[元の24項目調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-audit-20261011/report.md)の同番号に対応する。現状はその調査の基準であり、着手時に関連ソース・稼働設定・並行変更を再確認する。調査の「検討記録なし」は対象範囲内の判定である。

根拠: [共通Redis構築](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayComposition.cs:183)、[ZoneManager](P:/UnityProjects/SeamlessMMO/backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:35)、[Redis設定](P:/UnityProjects/SeamlessMMO/deploy/k8s/redis.yaml:39)。

## 2 前提と既存計画との関係

下記は**最小成果物の引渡し**を条件とする。前提計画全体の完了待ちではない。各前提の契約を対象経路で使える状態へ固定してから、挙動変更・統合を進める。棚卸し・採用比較・試験設計は先行できる。

受理は後続の設計担当が対象経路と未実証箇所を確認し、レビュー担当が整合を確認する。契約ID/版、対象経路、未実証箇所、受理者、証跡を記録する。上流改版は利用先を列挙し、影響する後続の再確認が済むまで該当経路の統合を保留する。詳細はロードマップの引渡し規則に従う。

| 前提 | 受け取る成果物 |
|---|---|
| [SEP-05 機能停止時のゲーム継続範囲](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/05-failure-behavior.md) | 版付き障害時挙動表、正本一覧、実装入口の対応、障害fixture仕様。 対象は現行機能と採用済み機能。未採用機能の追加は後続採用時の改版として扱う。 W0受理は現行/採用済み機能の対象経路だけとし、未採用SEP-21や未登録の削除ハンドラの行完成を待たない。 |
| [SEP-08 分離を決める計測と障害範囲](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/08-measurement-and-boundaries.md) | 第1段階: 計測辞書、基準線fixtureとばらつき、実証前に設計担当が固定しレビュー担当が受理した相対許容・有限資源・不変条件。第2段階: ユーザーが決定した正式SLOと再判定対象。P0の最小実証は第1段階で進める。 ACごとの評価kind、干渉成立の対照trace、改善指標の方向・正の最小幅・信頼下限と回帰上限。 |

条件付き前提:

- [SEP-09 永続所属とオンライン情報の所有者](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/09-social-ownership.md) (trigger_id=party_presence_migration): Party/presenceのキー・正本・配置を移す工程だけ、配置に依存しない所有者・TTL契約を受け取る。用途inventory・計測・上限の第一工程は05・08の契約だけで進める。

関連する既存計画:

- [AAA-20既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/20-load-capacity.md)
- [AAA-23既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/23-backup-recovery.md)

AAA番号とSEP番号は別体系。既存計画がゲーム仕様・運営方針を担当し、本計画は処理境界・資源・権限・停止時契約を担当する。共通の正本・API・試験を二重実装しない。関連一覧は全体完了を要求する依存辺ではない。

## 3 境界設計と変更範囲

キー・stream・pubsubごとの正本性、保持量、TTL、再構築、整合が必要な同時更新、接続とメモリ予算を一覧化する。共通Redis継続と用途別インスタンスを比較する。 第一工程は現行配置のままinventory・計測・予算を作る。Redis全喪失から空起動する場合は、ownership世代の下限を失われない永続側から復元するか、旧世代全体を無効化する新incarnationを耐久確定する方式を選ぶ。下限や失効を証明できなければ入場を停止し、空storeのゼロ世代へ戻さない。

変更候補は上記根拠の実行入口、対応するcontract/store/worker、直接検証するfixtureと運用設定に限定する。正式な新API・型・保存先は設計で確定する。同じプロセス内のモジュール・枠・接続分離を第一比較案とし、別プロセス・別DB・別ホストは必要性と整合性を測って選ぶ。

## 4 実施段階と成果物

1. **設計** — 現行経路と正本を再確認し、上記の境界契約、採否、適用範囲、必要なSLOと停止条件を固定する。成果物は決定記録、入出力・失効・保持の契約、検証仕様。
2. **最小実証** — 用途別計測と上限を先に導入し、隔離が必要な一用途を選ぶ。移行対象と正本の切替時点を固定し、独立ストア間の更新・通知差を再読込で収束させる。 成果物は限定差分、設定、最小対向経路と直接試験。
3. **統合評価** — 配信集中、maxmemory到達、Redis断、再起動、旧owner、新旧store移行中の再送でleaseとParty整合を確認する。 Redis全喪失→空起動→古いtokenと遅着packet再送を直接試し、世代逆転と旧owner復活を拒否する。 競合burstあり/なしで変更前の干渉を確認し、変更後の同一burstありtraceで事前固定した正の改善幅を判定する。変更なしの対照が同じ値を返すケースを暫定合格としない。 成果物は版と入力を固定した検証証跡、測定結果、差分レビュー。
4. **移行判断** — 実証結果から現在の配置継続・枠分離・独立配備を選ぶ。移行する場合は非公開環境で旧新版・未完了操作・復元と切戻しを確認し、公開操作は別途ユーザー確認を得る。

後続へ引き渡す最小成果物: **第1工程: Redis用途・耐久性・容量と上限の一覧。移行工程: 09の論理契約を固定した切替境界、全喪失時の世代下限/新incarnationと復元結果。**

未採用の任意機能は、理由と再評価条件を持つ採否記録までで計画段階を完了できる。その場合、機能実装済みや受入合格とは記録しない。開発期間・人月・CCU・上限数値は未確定で、最小実証後に見積もる。

## 5 受け入れ条件

- [ ] AC-SEP-04-1: 大量配信時もownership更新が定めたSLOを守り、満杯・切断時は古い権限を使わない。 性能はSEP-08第1段階の変更前同一混合負荷基準線と事前固定した相対許容で暫定判定し、正式SLO未決時に正式合格とせず、確定後に再判定する。 評価kindはisolation_improvement。変更前に干渉がばらつきを超えて実在し、変更後に事前固定した方向の改善量の信頼下限が正の最小改善幅を超えることを要求する。同等/ノイズ内または干渉なしでは暫定合格にしない。他の重要指標の回帰上限も守る。
- [ ] AC-SEP-04-2: 分離前後で二重owner・世代逆転・Partyの複数所属が発生しない。
- [ ] AC-SEP-04-3: ストア切替・通知喪失・再起動後に正本から再同期でき、無制限streamやキー増加を残さない。
- [ ] 共通: [共通受入と検証境界](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)の権威・互換性・有限資源・秘密管理・差分レビュー・復元条件を満たす。

機能を採用しなかった場合は理由付きの適用外、未実行はnot_runとして残し、チェック欄を合格にしない。

性能の判定はSEP-08第1段階の基準線と事前固定した相対許容で暫定合格にできる。正式SLOが未決の間は正式合格・本番容量合格にしない。正式値の確定時に影響する性能条件を再判定する。暫定許容自体が未固定なら測定結果のみとし、合格にしない。

## 6 検証と証跡

配信集中、maxmemory到達、Redis断、再起動、旧owner、新旧store移行中の再送でleaseとParty整合を確認する。 Redis全喪失→空起動→古いtokenと遅着packet再送を直接試し、世代逆転と旧owner復活を拒否する。 競合burstあり/なしで変更前の干渉を確認し、変更後の同一burstありtraceで事前固定した正の改善幅を判定する。変更なしの対照が同じ値を返すケースを暫定合格としない。

専用の非公開fixtureから始め、必要な実DB・実Redis・実Gateway/Zone対向・実Clientを段階的に使う。模擬API・Editor・Botだけの成功を実ゲームや本番の成功と混同しない。機能の利用者表示が変わる場合は実Client、資産・所属を変える場合は正本DB、跨Gatewayの場合は別Gatewayを含む対向確認を追加する。

証跡の計画先: `outputs/service-separation/SEP-04/<run-id>/`。READMEと結果JSONにsource/build hash、構成、実行時刻、入力、期待/実測、合否、欠測・not_run、停止条件を残す。この計画作成ではその実証先を作らない。

## 7 移行と復元

旧新Redisへの無条件dual-writeを避ける。leaseの世代を戻さず、切戻しでも現在ownerを再取得する。別インスタンス化だけで原子性が残ると仮定しない。

既存のdirty変更とユーザーartifactを保持し、変更対象と設定の復元点を先に確保する。復元した保存状態と現在の世代・未完了操作を照合するまで受付を再開しない。対象機能の新規受付停止と、確定済み操作の結果再送を区別する。

## 8 未決事項と開始条件

隔離対象、AOFと復元、各用途の上限、物理ホスト、必要費用。

最初の作業は対象経路の棚卸しと上記前提成果物の有無確認。具体的な設計・環境・数値を決定記録へ固定してから実装する。本書の作成はコード変更、DB更新、本番停止、サービス購入、公開配備の実行を含まない。
