# SEP-22 ランキング表示と締切と報酬確定

作成日: 2026年10月11日。版: 第8回レビュー指摘反映版。状態: **計画初版。実装・ゲーム検証・配備は未実施。**
優先度: **P2**。依存段階: **W3**。[全体索引](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/README.md) / [優先順位と依存関係](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)。

表示用順位と、競争の締切snapshot・不正確認・報酬確定を区別する。ランキング競争の採用時だけ実装する。

## 1 現状と対象

**P2・具体化不足。** 読取ランキングは経済設計にあるが、競争の採用、順位の正本、締切snapshot、不正判定の扱い、報酬確定担当を具体化する必要がある。シーズン初回はランキング競争が対象外と明記されている。

[元の24項目調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-audit-20261011/report.md)の同番号に対応する。現状はその調査の基準であり、着手時に関連ソース・稼働設定・並行変更を再確認する。調査の「検討記録なし」は対象範囲内の判定である。

根拠: [読取ランキング](P:/UnityProjects/SeamlessMMO/docs/economy-partitioning-design_20260910.md:49)、[初回シーズンの対象外](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/32-seasons-live-content.md:22)。

## 2 前提と既存計画との関係

下記は**最小成果物の引渡し**を条件とする。前提計画全体の完了待ちではない。各前提の契約を対象経路で使える状態へ固定してから、挙動変更・統合を進める。棚卸し・採用比較・試験設計は先行できる。

受理は後続の設計担当が対象経路と未実証箇所を確認し、レビュー担当が整合を確認する。契約ID/版、対象経路、未実証箇所、受理者、証跡を記録する。上流改版は利用先を列挙し、影響する後続の再確認が済むまで該当経路の統合を保留する。詳細はロードマップの引渡し規則に従う。

| 前提 | 受け取る成果物 |
|---|---|
| [SEP-06 サービスごとの呼出権限](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/06-service-authorization.md) | サービスIDとAPI許可表、対象・世代の検証責務、失効とrotation契約。 |
| [SEP-07 独立配備と契約の互換性](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/07-deployment-compatibility.md) | API・イベント・schema・catalogの版契約、互換表、隔離deployと切戻し手順。 |
| [SEP-18 市場検索と資産確定と履歴保守](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/18-market-projection-history.md) | 投影eventと位置契約、rebuild/清掃worker、Primaryへの負荷上限。 |
| [SEP-19 分析と監査証拠と不正検知と処分](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/19-analytics-audit-sanctions.md) | 分析/監査の配送保証、event辞書、検知から案件・処分への権限契約。 |

条件付き前提:

- [SEP-20 期間イベントと耐久した時間処理](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/20-durable-scheduling.md) (trigger_id=seasonal_ranking_adoption): シーズンランキングを採用する場合、期間版と締切jobを受け取る。

関連する既存計画:

- [AAA-09既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/09-economy-market.md)
- [AAA-32既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/32-seasons-live-content.md)

AAA番号とSEP番号は別体系。既存計画がゲーム仕様・運営方針を担当し、本計画は処理境界・資源・権限・停止時契約を担当する。共通の正本・API・試験を二重実装しない。関連一覧は全体完了を要求する依存辺ではない。

## 3 境界設計と変更範囲

順位の正本event、集計版、同点規則、遅着期限、締切snapshot、調査中の保留、報酬操作IDを定める。

変更候補は上記根拠の実行入口、対応するcontract/store/worker、直接検証するfixtureと運用設定に限定する。正式な新API・型・保存先は設計で確定する。同じプロセス内のモジュール・枠・接続分離を第一比較案とし、別プロセス・別DB・別ホストは必要性と整合性を測って選ぶ。

## 4 実施段階と成果物

1. **設計** — 現行経路と正本を再確認し、上記の境界契約、採否、適用範囲、必要なSLOと停止条件を固定する。成果物は決定記録、入出力・失効・保持の契約、検証仕様。
2. **最小実証** — 一ランキングを読取投影で表示し、固定期間または確定回のsnapshotから一度だけ報酬claimする。 成果物は限定差分、設定、最小対向経路と直接試験。
3. **統合評価** — 締切付近の遅延・同点・重複event、rebuild、不正調査、担当停止、再claimを確認する。 成果物は版と入力を固定した検証証跡、測定結果、差分レビュー。
4. **移行判断** — 実証結果から現在の配置継続・枠分離・独立配備を選ぶ。移行する場合は非公開環境で旧新版・未完了操作・復元と切戻しを確認し、公開操作は別途ユーザー確認を得る。

後続へ引き渡す最小成果物: **順位とsettlement snapshotの契約、報酬ID、遅着/同点/調査規則。**

未採用の任意機能は、理由と再評価条件を持つ採否記録までで計画段階を完了できる。その場合、機能実装済みや受入合格とは記録しない。開発期間・人月・CCU・上限数値は未確定で、最小実証後に見積もる。

## 5 受け入れ条件

- [ ] AC-SEP-22-1: 表示cacheを報酬正本にせず、同じ集計版・snapshotから同じ順位が得られる。
- [ ] AC-SEP-22-2: 締切と遅着・同点・調査中保留が契約どおりで、再計算の理由と版を追跡できる。
- [ ] AC-SEP-22-3: 再計算・担当停止・claim再送でも報酬を二重付与せず、確定済み資産を巻き戻さない。
- [ ] 共通: [共通受入と検証境界](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)の権威・互換性・有限資源・秘密管理・差分レビュー・復元条件を満たす。

機能を採用しなかった場合は理由付きの適用外、未実行はnot_runとして残し、チェック欄を合格にしない。

性能の判定はSEP-08第1段階の基準線と事前固定した相対許容で暫定合格にできる。正式SLOが未決の間は正式合格・本番容量合格にしない。正式値の確定時に影響する性能条件を再判定する。暫定許容自体が未固定なら測定結果のみとし、合格にしない。

## 6 検証と証跡

締切付近の遅延・同点・重複event、rebuild、不正調査、担当停止、再claimを確認する。

専用の非公開fixtureから始め、必要な実DB・実Redis・実Gateway/Zone対向・実Clientを段階的に使う。模擬API・Editor・Botだけの成功を実ゲームや本番の成功と混同しない。機能の利用者表示が変わる場合は実Client、資産・所属を変える場合は正本DB、跨Gatewayの場合は別Gatewayを含む対向確認を追加する。

証跡の計画先: `outputs/service-separation/SEP-22/<run-id>/`。READMEと結果JSONにsource/build hash、構成、実行時刻、入力、期待/実測、合否、欠測・not_run、停止条件を残す。この計画作成ではその実証先を作らない。

## 7 移行と復元

未確定表示へ戻すことと資産取消を混同しない。順位訂正は新しい版と明示した運営操作で扱う。

既存のdirty変更とユーザーartifactを保持し、変更対象と設定の復元点を先に確保する。復元した保存状態と現在の世代・未完了操作を照合するまで受付を再開しない。対象機能の新規受付停止と、確定済み操作の結果再送を区別する。

## 8 未決事項と開始条件

競争の採否、順位対象、同点、締切猶予、調査と報酬公開の順。

最初の作業は対象経路の棚卸しと上記前提成果物の有無確認。具体的な設計・環境・数値を決定記録へ固定してから実装する。本書の作成はコード変更、DB更新、本番停止、サービス購入、公開配備の実行を含まない。
