# SEP-23 コンテンツ配信とゲーム中継

作成日: 2026年10月11日。版: 第8回レビュー指摘反映版。状態: **計画初版。実装・ゲーム検証・配備は未実施。**
優先度: **P2**。依存段階: **W3**。[全体索引](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/README.md) / [優先順位と依存関係](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)。

Client patchと大きなasset配信を、ゲーム中継・内部保存・管理jobから隔離する。配信方式は更新量と保守費用から選ぶ。

## 1 現状と対象

**P2・具体化不足。** ビルドworkerと制作計画は存在する。さらにClientのpatch・大きなアセット配信をゲームUDP・管理ジョブ・内部保存から隔離する配信経路を決める必要がある。CDNやobject storageを使うかは費用・対象端末・更新量次第。

[元の24項目調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-audit-20261011/report.md)の同番号に対応する。現状はその調査の基準であり、着手時に関連ソース・稼働設定・並行変更を再確認する。調査の「検討記録なし」は対象範囲内の判定である。

根拠: [既存artifact経路](P:/UnityProjects/SeamlessMMO/docs/admin-client-implementation_20260921.md:40)、[制作pipeline](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/29-content-pipeline.md)。

## 2 前提と既存計画との関係

下記は**最小成果物の引渡し**を条件とする。前提計画全体の完了待ちではない。各前提の契約を対象経路で使える状態へ固定してから、挙動変更・統合を進める。棚卸し・採用比較・試験設計は先行できる。

受理は後続の設計担当が対象経路と未実証箇所を確認し、レビュー担当が整合を確認する。契約ID/版、対象経路、未実証箇所、受理者、証跡を記録する。上流改版は利用先を列挙し、影響する後続の再確認が済むまで該当経路の統合を保留する。詳細はロードマップの引渡し規則に従う。

| 前提 | 受け取る成果物 |
|---|---|
| [SEP-07 独立配備と契約の互換性](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/07-deployment-compatibility.md) | API・イベント・schema・catalogの版契約、互換表、隔離deployと切戻し手順。 |
| [SEP-21 カタログ配布と有効化と緊急停止](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/21-catalog-activation.md) | manifest/適用版、catalog ID/期間版/操作カテゴリのscopeと対象command allowlist、非支配操作の継続表、scope別fence/ACKと最大1秒の実証用lease・時計差予算、stopped/unavailable_closed/stopping_unconfirmedの区別、consumer追加・decommission契約、切戻し時の期間版許可表。 正本ローカルの版付き耐久分類集合と起動時検証、分類不能の対象限定、分類版受理と有効化の順序、参照なし通常要求の非支配継続。 非支配→governed切替の全対象耐久ACKとpending閉鎖、commandのclassificationVersion/hash、参照別minClassificationVersionと単調guard、情報源の優先順、ローカルcache破損時の既存非支配参照も含む閉鎖方針。 保存結果優先の一本の判定順、pending deadline/中止責任者・高い旧分類再現版の全ACKと単調guard、ACK待ち/中止待ちの専用表示、cache破損時の通常報酬閉鎖に関するユーザー判断記録。 冪等性業務入力hashと分類認可メタデータの分離、旧版/新版再送のreceipt一致、cache障害方針の決定記録と未決AC、長期閉鎖許容時間/超過時判断者。 |

条件付き前提:

条件付きの追加前提はない。採用範囲を広げる場合は依存契約を再評価する。

関連する既存計画:

- [AAA-22既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/22-client-performance.md)
- [AAA-27既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/27-release-operations.md)
- [AAA-29既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/29-content-pipeline.md)
- [AAA-33既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/33-platform-expansion.md)

AAA番号とSEP番号は別体系。既存計画がゲーム仕様・運営方針を担当し、本計画は処理境界・資源・権限・停止時契約を担当する。共通の正本・API・試験を二重実装しない。関連一覧は全体完了を要求する依存辺ではない。

## 3 境界設計と変更範囲

配信manifest、公開allowlist、hash/署名の検証、版の固定、旧版保持、cache、破損・部分更新時のログイン契約を定める。 manifest schema・hash・適用版・許可Client版・停止状態はSEP-21を再利用し、別の許可リストや有効化正本を作らない。SEP-23はbundle配送とClient検証だけを担当する。古いbundleがcacheから配られても参加判定は最新SEP-21状態を照合し、禁止版を許可しない。

変更候補は上記根拠の実行入口、対応するcontract/store/worker、直接検証するfixtureと運用設定に限定する。正式な新API・型・保存先は設計で確定する。同じプロセス内のモジュール・枠・接続分離を第一比較案とし、別プロセス・別DB・別ホストは必要性と整合性を測って選ぶ。

## 4 実施段階と成果物

1. **設計** — 現行経路と正本を再確認し、上記の境界契約、採否、適用範囲、必要なSLOと停止条件を固定する。成果物は決定記録、入出力・失効・保持の契約、検証仕様。
2. **最小実証** — 一Client候補bundleを非公開の配信経路へ置き、取得→検証→有効化を実証する。CDNや新規契約は比較結果を受けて決める。 成果物は限定差分、設定、最小対向経路と直接試験。
3. **統合評価** — 配信集中、破損、途中切断、古いcache、非公開ファイル混入、半端なClient更新とゲーム同時通信を確認する。 cacheに禁止Client版が残る状態でSEP-21を停止・改版し、配送成功でも参加を許可しないことを確認する。 成果物は版と入力を固定した検証証跡、測定結果、差分レビュー。
4. **移行判断** — 実証結果から現在の配置継続・枠分離・独立配備を選ぶ。移行する場合は非公開環境で旧新版・未完了操作・復元と切戻しを確認し、公開操作は別途ユーザー確認を得る。

後続へ引き渡す最小成果物: **配信manifestとallowlist、Client検証、配信停止と版切替の契約。**

未採用の任意機能は、理由と再評価条件を持つ採否記録までで計画段階を完了できる。その場合、機能実装済みや受入合格とは記録しない。開発期間・人月・CCU・上限数値は未確定で、最小実証後に見積もる。

## 5 受け入れ条件

- [ ] AC-SEP-23-1: 配信負荷がゲーム中継SLOを破らず、公開物に秘密・内部artifactが混入しない。 性能はSEP-08第1段階の変更前同一混合負荷基準線と事前固定した相対許容で暫定判定し、正式SLO未決時に正式合格とせず、確定後に再判定する。 評価kindはregression_guardであり、受付率低下・遅延増加等の事前固定した回帰上限を超えないことを要求し、改善必須のACとは区別する。
- [ ] AC-SEP-23-2: 不一致hash・不完全bundleを有効化せず、許可したClient版だけが参加できる。
- [ ] AC-SEP-23-3: 旧版保持とcache invalidationと切戻しで、利用者の進行を失わず配信を再開できる。
- [ ] 共通: [共通受入と検証境界](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)の権威・互換性・有限資源・秘密管理・差分レビュー・復元条件を満たす。

機能を採用しなかった場合は理由付きの適用外、未実行はnot_runとして残し、チェック欄を合格にしない。

性能の判定はSEP-08第1段階の基準線と事前固定した相対許容で暫定合格にできる。正式SLOが未決の間は正式合格・本番容量合格にしない。正式値の確定時に影響する性能条件を再判定する。暫定許容自体が未固定なら測定結果のみとし、合格にしない。

## 6 検証と証跡

配信集中、破損、途中切断、古いcache、非公開ファイル混入、半端なClient更新とゲーム同時通信を確認する。 cacheに禁止Client版が残る状態でSEP-21を停止・改版し、配送成功でも参加を許可しないことを確認する。

専用の非公開fixtureから始め、必要な実DB・実Redis・実Gateway/Zone対向・実Clientを段階的に使う。模擬API・Editor・Botだけの成功を実ゲームや本番の成功と混同しない。機能の利用者表示が変わる場合は実Client、資産・所属を変える場合は正本DB、跨Gatewayの場合は別Gatewayを含む対向確認を追加する。

証跡の計画先: `outputs/service-separation/SEP-23/<run-id>/`。READMEと結果JSONにsource/build hash、構成、実行時刻、入力、期待/実測、合否、欠測・not_run、停止条件を残す。この計画作成ではその実証先を作らない。

## 7 移行と復元

公開済みartifactの上書きを避け版付きで配布する。配信停止とゲーム保存の停止を分け、旧版参加の可否はSEP-07の互換表をSEP-21が適用して決める。

既存のdirty変更とユーザーartifactを保持し、変更対象と設定の復元点を先に確保する。復元した保存状態と現在の世代・未完了操作を照合するまで受付を再開しない。対象機能の新規受付停止と、確定済み操作の結果再送を区別する。

## 8 未決事項と開始条件

配信方式、更新サイズ/頻度、保持期間、対象端末、帯域/費用上限。

最初の作業は対象経路の棚卸しと上記前提成果物の有無確認。具体的な設計・環境・数値を決定記録へ固定してから実装する。本書の作成はコード変更、DB更新、本番停止、サービス購入、公開配備の実行を含まない。
