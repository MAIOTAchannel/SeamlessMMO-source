# SeamlessMMOの機能分離に関する24項目の計画

2026年10月11日。全24計画は**計画初版**で、実装・配備・新しいゲーム検証は未実施。

[機能分離調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-audit-20261011/report.md)の24項目を番号対応で計画化した。優先度は調査のP0〜P3を維持し、依存関係は今回の技術的提案である。24の独立サーバー導入を意味しない。モジュール・実行枠・接続・権限を整理した上で独立配備を選ぶ。

[ロードマップ](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)には優先順位、最小成果物による依存関係、条件付き前提、共通受入を記載した。SEP番号は既存AAA計画の番号と区別する。Wは依存階層であり、納期・同時実装の指示ではない。

## 計画一覧

| 計画 | 優先度 | 依存段階 | 前提の最小成果物 | 条件付き前提 |
|---|---|---|---|---|
| [SEP-01 管理操作とゲーム通信の実行経路](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/01-admin-execution.md) | P0 | W1 | SEP-05, SEP-06, SEP-08 | SEP-07 (trigger_id=admin_external_contract_or_storage_change) 別プロセス化、共有保存先への移行、または外部契約・保存形式を変える工程だけ互換表を受け取る。同一プロセスのworker化は先行できる。 |
| [SEP-02 Progressの機能別負荷隔離](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/02-progress-workload-isolation.md) | P0 | W1 | SEP-05, SEP-08 | なし |
| [SEP-03 Housingの専用DBと実際の依存範囲](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/03-housing-dependencies.md) | P1 | W2 | SEP-02, SEP-05, SEP-11#1 | SEP-10 (trigger_id=housing_block_policy_adoption) 住宅訪問にブロックを適用する場合、その対象と失効契約を受け取る。; SEP-11#2 (trigger_id=sep_03_real_account_deletion_integration) SEP-11#2は実退会統合を提供する前に、登録済み実ハンドラ・全保存先復元ゲート・完了報告の契約を必須受理する。SEP-11#1は削除ベクタ検証前だけ必須で、本来の最小実証は止めない。fixtureを実退会合格にしない。 この利用計画の実退会統合採用で個別に発動し、他計画の同時採用は要求しない。ただし退会完了に必要な登録済み全ハンドラの処理を免除しない。; SEP-07 (trigger_id=housing_external_contract_or_storage_change) 住宅を別プロセス化、共有保存先へ移行、またはAPI/保存形式を変更する工程だけ互換表を受け取る。同一プロセスの資源隔離は先行できる。 |
| [SEP-04 Redisの正しさを守る状態と大量配信の隔離](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/04-redis-role-isolation.md) | P0 | W1 | SEP-05, SEP-08 | SEP-09 (trigger_id=party_presence_migration) Party/presenceのキー・正本・配置を移す工程だけ、配置に依存しない所有者・TTL契約を受け取る。用途inventory・計測・上限の第一工程は05・08の契約だけで進める。 |
| [SEP-05 機能停止時のゲーム継続範囲](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/05-failure-behavior.md) | P0 | W0 | なし | なし |
| [SEP-06 サービスごとの呼出権限](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/06-service-authorization.md) | P0 | W0 | なし | なし |
| [SEP-07 独立配備と契約の互換性](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/07-deployment-compatibility.md) | P1 | W1 | SEP-05, SEP-06 | なし |
| [SEP-08 分離を決める計測と障害範囲](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/08-measurement-and-boundaries.md) | P1 | W0 | なし | なし |
| [SEP-09 永続所属とオンライン情報の所有者](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/09-social-ownership.md) | P1 | W2 | SEP-06, SEP-07 | なし |
| [SEP-10 ブロックと公開範囲の横断契約](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/10-block-and-visibility.md) | P1 | W3 | SEP-06, SEP-09 | なし |
| [SEP-11 アカウント削除と失効の横断処理](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/11-account-deletion-revocation.md) | P1 | W1 | SEP-05, SEP-06 | SEP-07 (trigger_id=deletion_external_contract_or_storage_change) 第2段階の独立配備・API/保存形式の変更時に互換契約を受け取る。第1段階の状態機械と共通fixtureは待たない。; SEP-09 (trigger_id=deletion_membership_presence_integration) 第2段階で所属/presenceの実削除と失効を統合する前に所有者契約を受け取る。; SEP-10 (trigger_id=deletion_policy_revocation_integration) 第2段階でpolicyの実失効を統合する前に現在revision契約を受け取る。 |
| [SEP-12 アカウントとキャラクターと名前の分離](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/12-account-character-names.md) | P2 | W3 | SEP-06, SEP-07, SEP-09 | SEP-11#2 (trigger_id=character_deletion_integration) character削除を提供する場合、退会状態機械とID失効を拡張して引き継ぐ。 |
| [SEP-13 オフライン通知と配送](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/13-offline-notifications.md) | P2 | W4 | SEP-05, SEP-06, SEP-07, SEP-09, SEP-10, SEP-11#1 | SEP-11#2 (trigger_id=sep_13_real_account_deletion_integration) SEP-11#2は実退会統合を提供する前に、登録済み実ハンドラ・全保存先復元ゲート・完了報告の契約を必須受理する。SEP-11#1は削除ベクタ検証前だけ必須で、本来の最小実証は止めない。fixtureを実退会合格にしない。 この利用計画の実退会統合採用で個別に発動し、他計画の同時採用は要求しない。ただし退会完了に必要な登録済み全ハンドラの処理を免除しない。 |
| [SEP-14 ゲーム内郵便と添付資産](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/14-mail-and-attached-assets.md) | P2 | W2 | SEP-02, SEP-06, SEP-07, SEP-11#1 | SEP-11#2 (trigger_id=sep_14_real_account_deletion_integration) SEP-11#2は実退会統合を提供する前に、登録済み実ハンドラ・全保存先復元ゲート・完了報告の契約を必須受理する。SEP-11#1は削除ベクタ検証前だけ必須で、本来の最小実証は止めない。fixtureを実退会合格にしない。 この利用計画の実退会統合採用で個別に発動し、他計画の同時採用は要求しない。ただし退会完了に必要な登録済み全ハンドラの処理を免除しない。; SEP-13 (trigger_id=mail_notification_adoption) 新着郵便の通知連携を採用する工程だけ通知IDと配送契約を受け取る。; SEP-10 (trigger_id=user_mail_block_adoption) ユーザー間郵便または受取公開方針にblockを適用する工程だけ現在policy契約を受け取る。 |
| [SEP-15 自動パーティ募集とマッチメイク](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/15-party-finder-matchmaking.md) | P2 | W4 | SEP-09, SEP-10, SEP-17, SEP-11#1 | SEP-11#2 (trigger_id=sep_15_real_account_deletion_integration) SEP-11#2は実退会統合を提供する前に、登録済み実ハンドラ・全保存先復元ゲート・完了報告の契約を必須受理する。SEP-11#1は削除ベクタ検証前だけ必須で、本来の最小実証は止めない。fixtureを実退会合格にしない。 この利用計画の実退会統合採用で個別に発動し、他計画の同時採用は要求しない。ただし退会完了に必要な登録済み全ハンドラの処理を免除しない。 |
| [SEP-16 ログイン待機列と全体の入場制御](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/16-login-queue-admission.md) | P2 | W3 | SEP-05, SEP-06, SEP-08, SEP-17 | SEP-04 (trigger_id=shared_redis_admission_storage) 待機券・入場予約を共有Redisへ保存する工程、またはRedis配置を変える工程だけ用途/容量/失効契約を受け取る。 |
| [SEP-17 常設世界と一時インスタンスの実行資源](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/17-world-instance-resources.md) | P1 | W2 | SEP-05, SEP-07, SEP-08 | SEP-09 (trigger_id=instance_membership_eligibility) Party/Guild membershipをinstance資格・再入場判断へ追加する工程だけ現在権限revision契約を受け取る。 |
| [SEP-18 市場検索と資産確定と履歴保守](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/18-market-projection-history.md) | P1 | W2 | SEP-02, SEP-06, SEP-07, SEP-08, SEP-11#1 | SEP-11#2 (trigger_id=sep_18_real_account_deletion_integration) SEP-11#2は実退会統合を提供する前に、登録済み実ハンドラ・全保存先復元ゲート・完了報告の契約を必須受理する。SEP-11#1は削除ベクタ検証前だけ必須で、本来の最小実証は止めない。fixtureを実退会合格にしない。 この利用計画の実退会統合採用で個別に発動し、他計画の同時採用は要求しない。ただし退会完了に必要な登録済み全ハンドラの処理を免除しない。 |
| [SEP-19 分析と監査証拠と不正検知と処分](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/19-analytics-audit-sanctions.md) | P1 | W2 | SEP-05, SEP-06, SEP-07, SEP-08, SEP-11#1 | SEP-11#2 (trigger_id=sep_19_real_account_deletion_integration) SEP-11#2は実退会統合を提供する前に、登録済み実ハンドラ・全保存先復元ゲート・完了報告の契約を必須受理する。SEP-11#1は削除ベクタ検証前だけ必須で、本来の最小実証は止めない。fixtureを実退会合格にしない。 この利用計画の実退会統合採用で個別に発動し、他計画の同時採用は要求しない。ただし退会完了に必要な登録済み全ハンドラの処理を免除しない。 |
| [SEP-20 期間イベントと耐久した時間処理](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/20-durable-scheduling.md) | P2 | W3 | SEP-05, SEP-06, SEP-07, SEP-21 | なし |
| [SEP-21 カタログ配布と有効化と緊急停止](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/21-catalog-activation.md) | P1 | W2 | SEP-01, SEP-06, SEP-07, SEP-08 | なし |
| [SEP-22 ランキング表示と締切と報酬確定](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/22-ranking-settlement.md) | P2 | W3 | SEP-06, SEP-07, SEP-18, SEP-19 | SEP-20 (trigger_id=seasonal_ranking_adoption) シーズンランキングを採用する場合、期間版と締切jobを受け取る。 |
| [SEP-23 コンテンツ配信とゲーム中継](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/23-content-delivery.md) | P2 | W3 | SEP-07, SEP-21 | なし |
| [SEP-24 音声チャットの通信と参加資格](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/24-voice-authorization.md) | P3 | W4 | SEP-06, SEP-09, SEP-10, SEP-11#1 | SEP-11#2 (trigger_id=sep_24_real_account_deletion_integration) SEP-11#2は実退会統合を提供する前に、登録済み実ハンドラ・全保存先復元ゲート・完了報告の契約を必須受理する。SEP-11#1は削除ベクタ検証前だけ必須で、本来の最小実証は止めない。fixtureを実退会合格にしない。 この利用計画の実退会統合採用で個別に発動し、他計画の同時採用は要求しない。ただし退会完了に必要な登録済み全ハンドラの処理を免除しない。 |

## 読む順序

1. ロードマップで先行契約と対象機能の採否を確認する。
2. 対象計画で前提成果物、最小実証、受入・復元条件を確認する。
3. [文書レビュー](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/review.md)と[文書検査結果](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/verification.json)で計画と未実施範囲を確認する。

機械可読の全計画は[plans.json](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/plans.json)、一覧は[plan-index.csv](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/plan-index.csv)に保存する。元調査は5件の検討記録なし候補と19件の具体化不足に分類しており、その区別を各計画に保持した。

依存の正本はJSONのdependency_contractsとCSVのrequired_contracts/conditional_contracts/dependency_contracts。SEP-11#1は削除ベクタ検証前の共通契約、SEP-11#2は実退会統合前の実ハンドラ契約で、provider_stage・required_when・blocks_core_mvpを機械可読で記録する。条件付きは採用した工程内で任意ではなくmandatory_when_triggered=true。従来のdeps/conditionalとCSVのdependencies/conditional_dependenciesは計画単位の互換用射影であり、同一IDの二段階を一つの受理へまとめない。W/依存図も射影で、各計画本体の最早着手を強制するgateではない。11#1は削除検証だけを止め、本来の最小実証は止めない。

各契約のtrigger_idは発動条件の安定した識別子で、conditional_adoptionの12件も個別IDを持つ。意味と採否はconditionの説明で確認し、ID/条件を変更するときは契約改版と利用先再受理を行う。SEP-05のadoption_updatesは未採用の後続機能に対する将来改版であり、W0のhandoffと前提表には含めない。

実退会統合の7件はsep_03_real_account_deletion_integration等の利用計画別trigger_idで個別発動する。required_whenは共通の条件分類を表し、全7計画の同時採用を要求しない。利用計画別の採否は、SEP-11の退会完了に必要な登録済み全ハンドラの処理を免除しない。
