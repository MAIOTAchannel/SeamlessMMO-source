# SEP-03 Housingの専用DBと実際の依存範囲

作成日: 2026年10月11日。版: 第8回レビュー指摘反映版。状態: **計画初版。実装・ゲーム検証・配備は未実施。**
優先度: **P1**。依存段階: **W2**。[全体索引](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/README.md) / [優先順位と依存関係](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)。

住宅専用DBとProgressの依存を可視化し、遅い住宅が共有枠・lockを長く占有しない構成を検討する。住宅サービスの別プロセス化は比較後に決める。

## 1 現状と対象

**P1・具体化不足。** HousingServiceは専用接続先を持つが、共通dispatcherを通り、Progressの接続・TX・世代・ユーザー検証を経てHousingの接続とTXを開く。住宅用DBが別であることと、住宅障害がProgressから隔離されることは別である。本番で住宅用接続先が有効かは今回確認していない。

[元の24項目調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-audit-20261011/report.md)の同番号に対応する。現状はその調査の基準であり、着手時に関連ソース・稼働設定・並行変更を再確認する。調査の「検討記録なし」は対象範囲内の判定である。

根拠: [共通受付](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/HousingService.cs:27)、[ProgressからHousingへの依存](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/HousingService.cs:39)。

## 2 前提と既存計画との関係

下記は**最小成果物の引渡し**を条件とする。前提計画全体の完了待ちではない。各前提の契約を対象経路で使える状態へ固定してから、挙動変更・統合を進める。棚卸し・採用比較・試験設計は先行できる。

受理は後続の設計担当が対象経路と未実証箇所を確認し、レビュー担当が整合を確認する。契約ID/版、対象経路、未実証箇所、受理者、証跡を記録する。上流改版は利用先を列挙し、影響する後続の再確認が済むまで該当経路の統合を保留する。詳細はロードマップの引渡し規則に従う。

| 前提 | 受け取る成果物 |
|---|---|
| [SEP-02 Progressの機能別負荷隔離](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/02-progress-workload-isolation.md) | 機能別資源予算、dispatcherの順序契約、混合負荷fixtureと測定結果。 |
| [SEP-05 機能停止時のゲーム継続範囲](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/05-failure-behavior.md) | 版付き障害時挙動表、正本一覧、実装入口の対応、障害fixture仕様。 対象は現行機能と採用済み機能。未採用機能の追加は後続採用時の改版として扱う。 W0受理は現行/採用済み機能の対象経路だけとし、未採用SEP-21や未登録の削除ハンドラの行完成を待たない。 |
| [SEP-11#1 アカウント削除と失効の横断処理](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/11-account-deletion-revocation.md) | 第1段階: 退会状態機械、削除ハンドラ登録契約、共通fixture仕様とテストベクタ、tombstoneの耐久保存先と復元ゲート方式の決定・受理位置/保存先復元位置の意味、候補担当/保存先と対象・適用外の台帳。03・13・14・15・18・19・24は削除ベクタ検証の前にこの版を必須で受け取り、本来の最小実証は止めない。第2段階の実統合はこの必須前提に含めない。必須受理は削除ベクタ検証だけを止め、本来の最小実証は止めない。 |

条件付き前提:

- [SEP-10 ブロックと公開範囲の横断契約](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/10-block-and-visibility.md) (trigger_id=housing_block_policy_adoption): 住宅訪問にブロックを適用する場合、その対象と失効契約を受け取る。
- [SEP-11#2 アカウント削除と失効の横断処理](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/11-account-deletion-revocation.md) (trigger_id=sep_03_real_account_deletion_integration): SEP-11#2は実退会統合を提供する前に、登録済み実ハンドラ・全保存先復元ゲート・完了報告の契約を必須受理する。SEP-11#1は削除ベクタ検証前だけ必須で、本来の最小実証は止めない。fixtureを実退会合格にしない。 この利用計画の実退会統合採用で個別に発動し、他計画の同時採用は要求しない。ただし退会完了に必要な登録済み全ハンドラの処理を免除しない。
- [SEP-07 独立配備と契約の互換性](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/07-deployment-compatibility.md) (trigger_id=housing_external_contract_or_storage_change): 住宅を別プロセス化、共有保存先へ移行、またはAPI/保存形式を変更する工程だけ互換表を受け取る。同一プロセスの資源隔離は先行できる。

関連する既存計画:

- [AAA-11既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/11-guild-activities.md)
- [AAA-23既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/23-backup-recovery.md)

AAA番号とSEP番号は別体系。既存計画がゲーム仕様・運営方針を担当し、本計画は処理境界・資源・権限・停止時契約を担当する。共通の正本・API・試験を二重実装しない。関連一覧は全体完了を要求する依存辺ではない。

## 3 境界設計と変更範囲

Progress検証と住宅TXの順序、lock・接続の寿命、中断、訪問資格の再検証点を定義する。専用DB未設定時の契約も残す。 削除統合はSEP-11のハンドラ登録契約を利用する。対象データ、保持/削除/匿名化、未完了処理、完了報告を宣言し、独自に削除主体への付与・参加を再開しない。 SEP-11#1の必須受理が止めるのは削除ベクタ検証だけで、本計画本来の資源隔離/投影/配送等の最小実証は止めない。先行した本体実証を削除検証済みとは表示せず、削除ACと実退会統合の受入は別に残す。

変更候補は上記根拠の実行入口、対応するcontract/store/worker、直接検証するfixtureと運用設定に限定する。正式な新API・型・保存先は設計で確定する。同じプロセス内のモジュール・枠・接続分離を第一比較案とし、別プロセス・別DB・別ホストは必要性と整合性を測って選ぶ。

## 4 実施段階と成果物

1. **設計** — 現行経路と正本を再確認し、上記の境界契約、採否、適用範囲、必要なSLOと停止条件を固定する。成果物は決定記録、入出力・失効・保持の契約、検証仕様。
2. **最小実証** — 現行の住宅経路に専用資源予算と中断・完了の契約を適用し、既存のユーザー世代・訪問制限を維持する。 成果物は限定差分、設定、最小対向経路と直接試験。
3. **統合評価** — 住宅DB停止、schema不一致、遅いTX、同時訪問、所有者変更、Progress失効を組み合わせ、別ユーザーの通常保存も確認する。 SEP-11の実連携前は合成tombstone fixtureで拒否と保持・完了報告を検証し、接続後に実際の削除途中の同じシナリオを再実行する。 SEP-11第1段階の共通ベクタを使用し、担当保存先の単独復元、tombstone後の遅着event・再送・rebuild、完了報告再適用を確認する。削除対象の再生成と付与/参加を拒否し、法定等の監査保持は宣言済み範囲だけに限定する。 成果物は版と入力を固定した検証証跡、測定結果、差分レビュー。
4. **移行判断** — 実証結果から現在の配置継続・枠分離・独立配備を選ぶ。移行する場合は非公開環境で旧新版・未完了操作・復元と切戻しを確認し、公開操作は別途ユーザー確認を得る。

後続へ引き渡す最小成果物: **住宅とProgressの依存図、TX・lock寿命表、住宅停止時の継続範囲。**

未採用の任意機能は、理由と再評価条件を持つ採否記録までで計画段階を完了できる。その場合、機能実装済みや受入合格とは記録しない。開発期間・人月・CCU・上限数値は未確定で、最小実証後に見積もる。

## 5 受け入れ条件

- [ ] AC-SEP-03-1: 住宅DB障害で通常保存の資源予算が破られず、住宅要求だけが定義した停止状態になる。
- [ ] AC-SEP-03-2: 処理途中の世代変更・訪問権限失効で古い操作を拒否し、部分結果を成功表示しない。
- [ ] AC-SEP-03-3: 中断後に接続・lock・実行枠が回収され、同じ操作IDで結果を照合できる。
- [ ] 共通: [共通受入と検証境界](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)の権威・互換性・有限資源・秘密管理・差分レビュー・復元条件を満たす。

機能を採用しなかった場合は理由付きの適用外、未実行はnot_runとして残し、チェック欄を合格にしない。

性能の判定はSEP-08第1段階の基準線と事前固定した相対許容で暫定合格にできる。正式SLOが未決の間は正式合格・本番容量合格にしない。正式値の確定時に影響する性能条件を再判定する。暫定許容自体が未固定なら測定結果のみとし、合格にしない。

## 6 検証と証跡

住宅DB停止、schema不一致、遅いTX、同時訪問、所有者変更、Progress失効を組み合わせ、別ユーザーの通常保存も確認する。 SEP-11の実連携前は合成tombstone fixtureで拒否と保持・完了報告を検証し、接続後に実際の削除途中の同じシナリオを再実行する。 SEP-11第1段階の共通ベクタを使用し、担当保存先の単独復元、tombstone後の遅着event・再送・rebuild、完了報告再適用を確認する。削除対象の再生成と付与/参加を拒否し、法定等の監査保持は宣言済み範囲だけに限定する。

専用の非公開fixtureから始め、必要な実DB・実Redis・実Gateway/Zone対向・実Clientを段階的に使う。模擬API・Editor・Botだけの成功を実ゲームや本番の成功と混同しない。機能の利用者表示が変わる場合は実Client、資産・所属を変える場合は正本DB、跨Gatewayの場合は別Gatewayを含む対向確認を追加する。

証跡の計画先: `outputs/service-separation/SEP-03/<run-id>/`。READMEと結果JSONにsource/build hash、構成、実行時刻、入力、期待/実測、合否、欠測・not_run、停止条件を残す。この計画作成ではその実証先を作らない。

## 7 移行と復元

住宅データとcanonical進行の復元時点を照合する。家具を資産化する場合は別の確定契約が必要で、住宅の表示rollbackで資産を戻さない。

既存のdirty変更とユーザーartifactを保持し、変更対象と設定の復元点を先に確保する。復元した保存状態と現在の世代・未完了操作を照合するまで受付を再開しない。対象機能の新規受付停止と、確定済み操作の結果再送を区別する。

## 8 未決事項と開始条件

本番住宅DBの有効状態、住宅の独立配備条件、家具資産化、訪問権限の正本。

最初の作業は対象経路の棚卸しと上記前提成果物の有無確認。具体的な設計・環境・数値を決定記録へ固定してから実装する。本書の作成はコード変更、DB更新、本番停止、サービス購入、公開配備の実行を含まない。
