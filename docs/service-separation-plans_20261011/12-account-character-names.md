# SEP-12 アカウントとキャラクターと名前の分離

作成日: 2026年10月11日。版: 第8回レビュー指摘反映版。状態: **計画初版。実装・ゲーム検証・配備は未実施。**
優先度: **P2**。依存段階: **W3**。[全体索引](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/README.md) / [優先順位と依存関係](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)。

複数character採用時にaccount主体、プレイ主体、公開名、共有資産、character所属を分ける。採用しない場合は現行userIdの責務を文書化して終了できる。

## 1 現状と対象

**P2・具体化不足。** 複数キャラクターと共有資産の必要性は経済設計に言及されている。さらにログイン主体、プレイ主体、公開名、account共有倉庫、character単位の所属・進行の責務を決める必要がある。専用CharacterServerの採用は未確定。

[元の24項目調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-audit-20261011/report.md)の同番号に対応する。現状はその調査の基準であり、着手時に関連ソース・稼働設定・並行変更を再確認する。調査の「検討記録なし」は対象範囲内の判定である。

根拠: [account集約の未決事項](P:/UnityProjects/SeamlessMMO/docs/economy-partitioning-design_20260910.md:39)、[現行Auth API](P:/UnityProjects/SeamlessMMO/backend/Protos/Auth/auth.proto:8)。

## 2 前提と既存計画との関係

下記は**最小成果物の引渡し**を条件とする。前提計画全体の完了待ちではない。各前提の契約を対象経路で使える状態へ固定してから、挙動変更・統合を進める。棚卸し・採用比較・試験設計は先行できる。

受理は後続の設計担当が対象経路と未実証箇所を確認し、レビュー担当が整合を確認する。契約ID/版、対象経路、未実証箇所、受理者、証跡を記録する。上流改版は利用先を列挙し、影響する後続の再確認が済むまで該当経路の統合を保留する。詳細はロードマップの引渡し規則に従う。

| 前提 | 受け取る成果物 |
|---|---|
| [SEP-06 サービスごとの呼出権限](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/06-service-authorization.md) | サービスIDとAPI許可表、対象・世代の検証責務、失効とrotation契約。 |
| [SEP-07 独立配備と契約の互換性](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/07-deployment-compatibility.md) | API・イベント・schema・catalogの版契約、互換表、隔離deployと切戻し手順。 |
| [SEP-09 永続所属とオンライン情報の所有者](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/09-social-ownership.md) | Socialデータ所有者表、membership/権限revision、presence TTLと再同期契約。 |

条件付き前提:

- [SEP-11#2 アカウント削除と失効の横断処理](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/11-account-deletion-revocation.md) (trigger_id=character_deletion_integration): character削除を提供する場合、退会状態機械とID失効を拡張して引き継ぐ。

関連する既存計画:

- [AAA-03既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/03-builds-equipment.md)
- [AAA-12既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/12-character-expression.md)
- [AAA-26既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/26-account-recovery.md)

AAA番号とSEP番号は別体系。既存計画がゲーム仕様・運営方針を担当し、本計画は処理境界・資源・権限・停止時契約を担当する。共通の正本・API・試験を二重実装しない。関連一覧は全体完了を要求する依存辺ではない。

## 3 境界設計と変更範囲

共有/個別データ表、安定ID、名前の一意範囲・正規化・予約・改名・削除、現行userIdからの移行を定める。

変更候補は上記根拠の実行入口、対応するcontract/store/worker、直接検証するfixtureと運用設定に限定する。正式な新API・型・保存先は設計で確定する。同じプロセス内のモジュール・枠・接続分離を第一比較案とし、別プロセス・別DB・別ホストは必要性と整合性を測って選ぶ。

## 4 実施段階と成果物

1. **設計** — 現行経路と正本を再確認し、上記の境界契約、採否、適用範囲、必要なSLOと停止条件を固定する。成果物は決定記録、入出力・失効・保持の契約、検証仕様。
2. **最小実証** — 採用時のみ隔離データで一account二characterの選択と共有/個別保存を実装し、一意な名前予約を確定する。 成果物は限定差分、設定、最小対向経路と直接試験。
3. **統合評価** — 同時作成・改名、選択中切断、character変更、削除との取引競合、旧データ移行を確認する。 成果物は版と入力を固定した検証証跡、測定結果、差分レビュー。
4. **移行判断** — 実証結果から現在の配置継続・枠分離・独立配備を選ぶ。移行する場合は非公開環境で旧新版・未完了操作・復元と切戻しを確認し、公開操作は別途ユーザー確認を得る。

後続へ引き渡す最小成果物: **主体と保存キーの対応、名前契約、共有資産表、採否と移行判断。**

未採用の任意機能は、理由と再評価条件を持つ採否記録までで計画段階を完了できる。その場合、機能実装済みや受入合格とは記録しない。開発期間・人月・CCU・上限数値は未確定で、最小実証後に見積もる。

## 5 受け入れ条件

- [ ] AC-SEP-12-1: account/character/表示名の権威と共有資産の単位が一意で、表示名を保存キーにしない。
- [ ] AC-SEP-12-2: 同時作成と改名でも名前の一意規則を守り、予約期限とID再利用を制御できる。
- [ ] AC-SEP-12-3: character切替・再送・移行で共有資産を二重付与せず、旧データを照合して復元できる。
- [ ] 共通: [共通受入と検証境界](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)の権威・互換性・有限資源・秘密管理・差分レビュー・復元条件を満たす。

機能を採用しなかった場合は理由付きの適用外、未実行はnot_runとして残し、チェック欄を合格にしない。

性能の判定はSEP-08第1段階の基準線と事前固定した相対許容で暫定合格にできる。正式SLOが未決の間は正式合格・本番容量合格にしない。正式値の確定時に影響する性能条件を再判定する。暫定許容自体が未固定なら測定結果のみとし、合格にしない。

## 6 検証と証跡

同時作成・改名、選択中切断、character変更、削除との取引競合、旧データ移行を確認する。

専用の非公開fixtureから始め、必要な実DB・実Redis・実Gateway/Zone対向・実Clientを段階的に使う。模擬API・Editor・Botだけの成功を実ゲームや本番の成功と混同しない。機能の利用者表示が変わる場合は実Client、資産・所属を変える場合は正本DB、跨Gatewayの場合は別Gatewayを含む対向確認を追加する。

証跡の計画先: `outputs/service-separation/SEP-12/<run-id>/`。READMEと結果JSONにsource/build hash、構成、実行時刻、入力、期待/実測、合否、欠測・not_run、停止条件を残す。この計画作成ではその実証先を作らない。

## 7 移行と復元

本番の保存キーを一括変更しない。移行対応表を永続保持し、切戻し時の新characterデータを読める条件を確認する。

既存のdirty変更とユーザーartifactを保持し、変更対象と設定の復元点を先に確保する。復元した保存状態と現在の世代・未完了操作を照合するまで受付を再開しない。対象機能の新規受付停止と、確定済み操作の結果再送を区別する。

## 8 未決事項と開始条件

複数characterの採否、共有倉庫/通貨、ワールド移転、名前の範囲と変更規則。

最初の作業は対象経路の棚卸しと上記前提成果物の有無確認。具体的な設計・環境・数値を決定記録へ固定してから実装する。本書の作成はコード変更、DB更新、本番停止、サービス購入、公開配備の実行を含まない。
