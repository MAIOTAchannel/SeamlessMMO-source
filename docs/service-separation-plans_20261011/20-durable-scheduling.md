# SEP-20 期間イベントと耐久した時間処理

作成日: 2026年10月11日。版: 第8回レビュー指摘反映版。状態: **計画初版。実装・ゲーム検証・配備は未実施。**
優先度: **P2**。依存段階: **W3**。[全体索引](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/README.md) / [優先順位と依存関係](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)。

採用する期間イベントの切替・期限・補填等を、再起動後も再開できる業務jobとして扱う。OS schedulerやbackup cronで業務確定を代替しない。

## 1 現状と対象

**P2・具体化不足。** 期間境界、時刻差、報酬、停止はシーズン計画済み。追加で、Gatewayが再起動しても実行される開催切替・期限処理・補填配送の担当と、重複実行を拒否する契約を決める。

[元の24項目調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-audit-20261011/report.md)の同番号に対応する。現状はその調査の基準であり、着手時に関連ソース・稼働設定・並行変更を再確認する。調査の「検討記録なし」は対象範囲内の判定である。

根拠: [シーズン段階](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/32-seasons-live-content.md:32)。

## 2 前提と既存計画との関係

下記は**最小成果物の引渡し**を条件とする。前提計画全体の完了待ちではない。各前提の契約を対象経路で使える状態へ固定してから、挙動変更・統合を進める。棚卸し・採用比較・試験設計は先行できる。

受理は後続の設計担当が対象経路と未実証箇所を確認し、レビュー担当が整合を確認する。契約ID/版、対象経路、未実証箇所、受理者、証跡を記録する。上流改版は利用先を列挙し、影響する後続の再確認が済むまで該当経路の統合を保留する。詳細はロードマップの引渡し規則に従う。

| 前提 | 受け取る成果物 |
|---|---|
| [SEP-05 機能停止時のゲーム継続範囲](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/05-failure-behavior.md) | 版付き障害時挙動表、正本一覧、実装入口の対応、障害fixture仕様。 対象は現行機能と採用済み機能。未採用機能の追加は後続採用時の改版として扱う。 W0受理は現行/採用済み機能の対象経路だけとし、未採用SEP-21や未登録の削除ハンドラの行完成を待たない。 |
| [SEP-06 サービスごとの呼出権限](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/06-service-authorization.md) | サービスIDとAPI許可表、対象・世代の検証責務、失効とrotation契約。 |
| [SEP-07 独立配備と契約の互換性](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/07-deployment-compatibility.md) | API・イベント・schema・catalogの版契約、互換表、隔離deployと切戻し手順。 |
| [SEP-21 カタログ配布と有効化と緊急停止](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/21-catalog-activation.md) | manifest/適用版、catalog ID/期間版/操作カテゴリのscopeと対象command allowlist、非支配操作の継続表、scope別fence/ACKと最大1秒の実証用lease・時計差予算、stopped/unavailable_closed/stopping_unconfirmedの区別、consumer追加・decommission契約、切戻し時の期間版許可表。 正本ローカルの版付き耐久分類集合と起動時検証、分類不能の対象限定、分類版受理と有効化の順序、参照なし通常要求の非支配継続。 非支配→governed切替の全対象耐久ACKとpending閉鎖、commandのclassificationVersion/hash、参照別minClassificationVersionと単調guard、情報源の優先順、ローカルcache破損時の既存非支配参照も含む閉鎖方針。 保存結果優先の一本の判定順、pending deadline/中止責任者・高い旧分類再現版の全ACKと単調guard、ACK待ち/中止待ちの専用表示、cache破損時の通常報酬閉鎖に関するユーザー判断記録。 冪等性業務入力hashと分類認可メタデータの分離、旧版/新版再送のreceipt一致、cache障害方針の決定記録と未決AC、長期閉鎖許容時間/超過時判断者。 |

条件付き前提:

条件付きの追加前提はない。採用範囲を広げる場合は依存契約を再評価する。

関連する既存計画:

- [AAA-32既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/32-seasons-live-content.md)

AAA番号とSEP番号は別体系。既存計画がゲーム仕様・運営方針を担当し、本計画は処理境界・資源・権限・停止時契約を担当する。共通の正本・API・試験を二重実装しない。関連一覧は全体完了を要求する依存辺ではない。

## 3 境界設計と変更範囲

job ID、操作IDと入力hash、実行世代、期間版、適用版、停止revision、予定時刻と期限をcommandへ載せる。SEP-21の事前確認だけで確定を許さない。対象scopeの資産/期間変更を受ける正本（Progress等）は同一TX内で同一操作IDの保存済み結果を先に照合し、同一入力の再送なら停止中・適用版変更後も元receiptを返す。入力不一致は拒否する。対象scopeの未確定の新規操作だけは、耐久した実行fenceの停止revision・実行世代・適用版・期間資格・期限を同じTXで検証して資産更新とreceiptを確定する。fence更新と資産commandを同じ直列化点へ置き、停止fence確定後の旧commandを拒否する。SEP-21の停止完了は全対象正本のfence耐久確定ACK後であり、pubsub受信だけでは成立しない。期間版に遅延方針expire（初期既定）または期限付きcatch-upと終了期限を固定する。停止解除で窓を過ぎたjobはその方針に従い、時計を戻して再開催せず、期間版・操作IDを変えて同じ報酬を再付与しない。catalog切戻し時は停止revisionと実行世代を進め、切戻し前の適用版を参照する未確定jobを保留する。再開は新適用版が当該期間版を明示許可し、新fenceを受理した場合だけとする。許可されなければ期限切れ/取消に収束する。 このfence検証はcatalog/期間版/操作カテゴリで指定した支配対象jobだけに適用し、通常の保存・取引・非支配報酬に横断適用しない。commandにscope keyも載せ、正本がallowlistとの対応を検証する。SEP-21到達不能時は対象scopeの既知running fenceをlease内だけ使い、失効後の新規対象操作を拒否する。scopeごとのunavailable_closed/stopping_unconfirmed、decommissionと再開の契約はSEP-21から受け取る。 governedなcatalog/期間版参照を持つcommandはallowlist漏れでもscopeなし/不一致を拒否するdeny-by-referenceを正本で適用する。 governed集合と参照契約は正本ローカルの版付き・起動時検証済み耐久キャッシュから解決し、分類のためにSEP-21へライブ照会しない。分類不能の拒否は実際にcatalog/期間版参照がありローカル集合で解決できない要求だけに限定する。参照なしの通常要求は非支配として継続し、governedなjobだけは分類後にscope fence/leaseを照合する。 分類版変更は既存非支配参照のgoverned追加も含めSEP-21の全対象耐久ACK後に有効化する。参照ありcommandへclassificationVersion/hashを載せ、正本は分類分岐前の参照別minClassificationVersion guardを付与TXと同じ直列化点で検証し、旧非支配版による新規付与を許さない。pending対象は閉じ、最低版未満/省略/不一致を拒否し、確定済み同一操作の再送は先に保存結果を返す。分類cache破損時は既存非支配参照の通常要求も閉じ、参照なし操作は継続する。ネットワーク分断のみで正常cacheを使える既知非支配参照は継続する。 判定順は「同一操作ID・入力hashの保存済み結果 → 通常command契約 → 最低版guard → 分類キャッシュ → scopeのfence/lease」の一本の列とする。最初の保存結果照合は従来の認証・操作所有者照合後に行い、一致した確定済み操作は分類版が旧版でも元のreceiptだけを返し、再付与しない。操作IDが同じで入力hashが異なる要求は拒否する。保存結果がない新規操作だけを後続の判定へ進め、参照なし要求は通常command契約による従来検証を続け、参照用guard/cacheとscopeのfence/leaseを適用しない。参照ありの既知非支配要求にはguard/cacheまでを適用し、governed対象だけscopeのfence/leaseを要求する。各資料の「guardは分類分岐より先」は保存済み結果照合より先という意味ではない。再送の入力hashは初回と同じ正本の入力正規化契約を使い、古いclassificationVersionを理由に保存結果照合を飛ばさない。 分類変更pendingのdeadline・中止版・全対象ACK・単調guard・停止との排他はSEP-21の契約を使い、期限超過だけで旧版へ戻したりjobを新規確定しない。中止版受理まで対象新規jobを拒否し、既存の有限期間/expire契約を維持する。 classificationVersion/hash（分類版番号と分類集合hash）は認可用メタデータであり、冪等性の入力hashの対象外とする。正本が同じ入力正規化契約で算出する業務入力hashと分類集合hashを別の値として扱い、呼出側の申告hashだけで同一入力と認定しない。業務入力（対象主体・command種別・報酬/資産/数量・catalog ID・期間版など確定結果を変える値）の変更は入力hashへ反映し、分類メタデータの除外を業務入力の除外へ広げない。確定済み同一操作ID・同一業務入力なら、旧版でも新版でもclassificationVersion/hashだけが変わった再送には元のreceiptを返し、新規付与しない。保存結果がない新規要求では分類メタデータを最低版guard/cache/fenceの認可判定に使い続ける。

変更候補は上記根拠の実行入口、対応するcontract/store/worker、直接検証するfixtureと運用設定に限定する。正式な新API・型・保存先は設計で確定する。同じプロセス内のモジュール・枠・接続分離を第一比較案とし、別プロセス・別DB・別ホストは必要性と整合性を測って選ぶ。

## 4 実施段階と成果物

1. **設計** — 現行経路と正本を再確認し、上記の境界契約、採否、適用範囲、必要なSLOと停止条件を固定する。成果物は決定記録、入出力・失効・保持の契約、検証仕様。
2. **最小実証** — 無料イベント一回の開始/終了jobを実証し、影響する要求で期間版も検証する。全ユーザーの一斉書換えを初期既定にしない。 成果物は限定差分、設定、最小対向経路と直接試験。
3. **統合評価** — 担当停止、二重起動、時計差、延期、開始前後の再送、未受取報酬、緊急停止を確認する。 SEP-21の停止を実行直前・途中へ入れ、古いjobが新規付与を再開せず、確定済み操作は同じ結果へ収束することを確認する。 事前確認通過後→command到着前、正本TX直前/競合中、commit後応答喪失に停止を挿入する。fence確定後の新規拒否、保存済み同一操作の停止中再送、窓外expire/catch-up、catalog切戻し、旧世代job、fence伝播欠落を必須統合ケースとして確認する。 成果物は版と入力を固定した検証証跡、測定結果、差分レビュー。
4. **移行判断** — 実証結果から現在の配置継続・枠分離・独立配備を選ぶ。移行する場合は非公開環境で旧新版・未完了操作・復元と切戻しを確認し、公開操作は別途ユーザー確認を得る。

後続へ引き渡す最小成果物: **commandのjob ID/操作ID/入力hash/実行世代/期間版/適用版/停止revision、正本TXのfence検証と保存済みreceipt再送契約、期間版ごとのexpire/catch-up期限、切戻し時の保留/再開条件、停止統合試験結果。 支配scope keyとallowlist、到達不能時の有限再試行/期限と非支配操作継続、scope別閉鎖区分。**

未採用の任意機能は、理由と再評価条件を持つ採否記録までで計画段階を完了できる。その場合、機能実装済みや受入合格とは記録しない。開発期間・人月・CCU・上限数値は未確定で、最小実証後に見積もる。

## 5 受け入れ条件

- [ ] AC-SEP-20-1: 重複jobでも正本TXの操作IDとfence検証で一度だけ確定する。停止中の同一入力再送は保存済みreceiptを返し、対象scopeの新規操作と旧実行世代は拒否し、非支配の通常資産更新にはfenceを要求しない。
- [ ] AC-SEP-20-2: 停止解除後の窓外jobは期間版のexpire/catch-up期限に従い、catalog切戻しで未許可の期間版を実行しない。延期・再起動・応答喪失でも同じ報酬を再付与しない。
- [ ] AC-SEP-20-3: job量・再試行・保持が有限で、緊急停止後も確定済み報酬と恒久進行を保持する。
- [ ] 共通: [共通受入と検証境界](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)の権威・互換性・有限資源・秘密管理・差分レビュー・復元条件を満たす。

機能を採用しなかった場合は理由付きの適用外、未実行はnot_runとして残し、チェック欄を合格にしない。

性能の判定はSEP-08第1段階の基準線と事前固定した相対許容で暫定合格にできる。正式SLOが未決の間は正式合格・本番容量合格にしない。正式値の確定時に影響する性能条件を再判定する。暫定許容自体が未固定なら測定結果のみとし、合格にしない。

## 6 検証と証跡

担当停止、二重起動、時計差、延期、開始前後の再送、未受取報酬、緊急停止を確認する。 SEP-21の停止を実行直前・途中へ入れ、古いjobが新規付与を再開せず、確定済み操作は同じ結果へ収束することを確認する。 事前確認通過後→command到着前、正本TX直前/競合中、commit後応答喪失に停止を挿入する。fence確定後の新規拒否、保存済み同一操作の停止中再送、窓外expire/catch-up、catalog切戻し、旧世代job、fence伝播欠落を必須統合ケースとして確認する。

専用の非公開fixtureから始め、必要な実DB・実Redis・実Gateway/Zone対向・実Clientを段階的に使う。模擬API・Editor・Botだけの成功を実ゲームや本番の成功と混同しない。機能の利用者表示が変わる場合は実Client、資産・所属を変える場合は正本DB、跨Gatewayの場合は別Gatewayを含む対向確認を追加する。

証跡の計画先: `outputs/service-separation/SEP-20/<run-id>/`。READMEと結果JSONにsource/build hash、構成、実行時刻、入力、期待/実測、合否、欠測・not_run、停止条件を残す。この計画作成ではその実証先を作らない。

## 7 移行と復元

時刻を戻してイベントを再開催しない。取消は未確定jobに限定し、確定済み資産は同じ操作結果で照合する。

既存のdirty変更とユーザーartifactを保持し、変更対象と設定の復元点を先に確保する。復元した保存状態と現在の世代・未完了操作を照合するまで受付を再開しない。対象機能の新規受付停止と、確定済み操作の結果再送を区別する。

## 8 未決事項と開始条件

期間イベントの採否、遅延job期限、猶予、clock源、補填承認。 遅延方針は期間版に事前固定し、未指定はexpire。停止反映の暫定上限とACK・leaseはSEP-21契約を受け取り、未実装ならfixtureに限定する。

最初の作業は対象経路の棚卸しと上記前提成果物の有無確認。具体的な設計・環境・数値を決定記録へ固定してから実装する。本書の作成はコード変更、DB更新、本番停止、サービス購入、公開配備の実行を含まない。
