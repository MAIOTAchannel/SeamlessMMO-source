# SEP-21 カタログ配布と有効化と緊急停止

作成日: 2026年10月11日。版: 第8回レビュー指摘反映版。状態: **計画初版。実装・ゲーム検証・配備は未実施。**
優先度: **P1**。依存段階: **W2**。[全体索引](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/README.md) / [優先順位と依存関係](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)。

catalog配布、正本での有効化、緊急停止を分ける。Gateway/Progress/Zone/Clientの部分配布を安全に扱う。

## 1 現状と対象

**P1・具体化不足。** 制作pipeline、版・廃止ルール、事前配信と有効化の分離は計画済み。Gateway、Progress、Zone、Clientへ異なる版が届いた場合の整合点と、誰が有効化を許可するかが残る。

[元の24項目調査](P:/UnityProjects/SeamlessMMO/outputs/service-separation-audit-20261011/report.md)の同番号に対応する。現状はその調査の基準であり、着手時に関連ソース・稼働設定・並行変更を再確認する。調査の「検討記録なし」は対象範囲内の判定である。

根拠: [制作の版管理](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/29-content-pipeline.md:32)、[事前配信と有効化](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/32-seasons-live-content.md:33)、[カタログの起動検証](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:44)。

## 2 前提と既存計画との関係

下記は**最小成果物の引渡し**を条件とする。前提計画全体の完了待ちではない。各前提の契約を対象経路で使える状態へ固定してから、挙動変更・統合を進める。棚卸し・採用比較・試験設計は先行できる。

受理は後続の設計担当が対象経路と未実証箇所を確認し、レビュー担当が整合を確認する。契約ID/版、対象経路、未実証箇所、受理者、証跡を記録する。上流改版は利用先を列挙し、影響する後続の再確認が済むまで該当経路の統合を保留する。詳細はロードマップの引渡し規則に従う。

| 前提 | 受け取る成果物 |
|---|---|
| [SEP-01 管理操作とゲーム通信の実行経路](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/01-admin-execution.md) | 有限管理workerの要求・完了契約、保存版の固定規則、管理負荷と中継の比較結果。 |
| [SEP-06 サービスごとの呼出権限](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/06-service-authorization.md) | サービスIDとAPI許可表、対象・世代の検証責務、失効とrotation契約。 |
| [SEP-07 独立配備と契約の互換性](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/07-deployment-compatibility.md) | API・イベント・schema・catalogの版契約、互換表、隔離deployと切戻し手順。 |
| [SEP-08 分離を決める計測と障害範囲](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/08-measurement-and-boundaries.md) | 第1段階: 計測辞書、基準線fixtureとばらつき、実証前に設計担当が固定しレビュー担当が受理した相対許容・有限資源・不変条件。第2段階: ユーザーが決定した正式SLOと再判定対象。P0の最小実証は第1段階で進める。 ACごとの評価kind、干渉成立の対照trace、改善指標の方向・正の最小幅・信頼下限と回帰上限。 |

条件付き前提:

条件付きの追加前提はない。採用範囲を広げる場合は依存契約を再評価する。

関連する既存計画:

- [AAA-27既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/27-release-operations.md)
- [AAA-29既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/29-content-pipeline.md)
- [AAA-32既存計画](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/32-seasons-live-content.md)

AAA番号とSEP番号は別体系。既存計画がゲーム仕様・運営方針を担当し、本計画は処理境界・資源・権限・停止時契約を担当する。共通の正本・API・試験を二重実装しない。関連一覧は全体完了を要求する依存辺ではない。

## 3 境界設計と変更範囲

manifest hash、catalog版、適用版、承認権限、互換性、旧Zoneイベントの評価版、受付停止、既存資産/進行中操作の扱いを定める。 適用版・許可Client版・新規受付停止状態はSEP-21だけが正本を持つ。既存SEP-07の互換表に基づいて有効化する。共通release manifest schemaとhashを定義し、配送位置等のtransport metadataは正本から参照するだけとする。 実行fenceのscope keyはcatalog ID/期間版/操作カテゴリとし、SEP-21が支配する期間報酬・catalog依存付与だけを対象にする。採用時に対象command allowlistとconsumerの担当scopeを固定し、commandのscopeを正本で検証する。支配対象をscopeなしの通常操作へ偽装することは拒否する。通常の進行保存・取引・SEP-21非支配の戦闘報酬は従来の正本契約を維持し、このfence/leaseを要求せず、SEP-21の停止・分断・未採用で停止させない。明示的にcatalog支配へ追加した戦闘報酬だけは対象となり、採用前にSEP-05へ影響を記録する。対象scopeのfence更新と対象commandは同一TXの直列化点で検証するが、無関係なscopeや全資産TXを一本の共通lockにしない。停止revisionと実行世代はscopeごとに切戻しでも単調増加し、検証用fenceはSEP-21 policyを写したもので独立に許可を決定しない。停止はrequest受付→stopping→そのscopeの全対象正本のfence耐久確定ACK→stoppedとする。停止完了前に旧fenceで確定した結果は保持し、完了後の対象scopeの新規確定は拒否する。実証用暫定停止反映上限は耐久request受付から全対象fence確定まで1秒。対象scopeだけの許可leaseは時計差込み1秒以内に失効するよう予算を事前固定する。SEP-21到達不能時は停止要求の有無にかかわらず、最後に耐久受理したrunning fenceをlease有効期間内だけ使い、有効期限後は対象scopeの新規付与を拒否する。自動の無期限保留queueを作らず、有限jobはその期間版のexpire/catch-up期限で再試行する。既知の停止fenceはleaseが残っていても即拒否する。停止要求なしでlease失効した対象scopeはunavailable_closedと表示し、停止完了とは扱わない。停止要求ありでACKが欠け、lease失効で閉じた場合はstopping_unconfirmed（対象の閉鎖確認済み/未確認を台帳に記録）とし、stoppedと区別する。1秒超過は暫定試験不合格で、未確認のconsumerを閉鎖済みと推測しない。復旧時は最新scope fenceと新leaseの耐久受理後だけ再開し、旧leaseを再利用しない。consumer追加・復元・再起動時も対象scopeの最新fence受理前に対象付与を遮断する。consumer永久除外はdecommissioningとして新規対象受付を止め、未完了jobのdrain/取消/移管とreceipt保持を照合し、consumer incarnationを単調失効させる。旧consumerから対象付与を確定できないことを正本の耐久fence ACK、またはlease失効の時計差込み証跡と確定権限の剥奪で確認してから台帳版を進め除外する。heartbeat欠落だけでは除外せず、確認できない限り停止ACKの対象に残す。 deny-by-referenceとして、正本が解決したcommand入力・報酬定義・参照IDにgovernedなcatalog ID/期間版が含まれる場合、commandがallowlistに漏れていてもscopeなし・scope不一致なら拒否し、監査に分類漏れを記録する。governed/非支配の分類集合とcommandの参照契約は正本ローカルの版付き耐久キャッシュに保存し、起動時に版・hash・契約整合を検証する。要求ごとの分類はこの検証済みローカル集合だけで行い、SEP-21のライブ応答やleaseの有効性を分類情報の取得条件にしない。参照の有無はローカルのcommand契約と正本の報酬定義から導出し、呼出側の自己申告や必須参照の省略を信頼しない。分類不能はcatalog ID/期間版の参照を持つが、その参照または分類定義が検証済みローカル集合に存在しない要求に限定し、その要求だけを拒否する。参照契約の不備・必須参照省略は入力不正として拒否する。catalog/期間版参照を一切持たない通常要求は常に非支配として従来の正本検証を続け、SEP-21停止/分断や分類キャッシュの更新不可を理由に拒否しない。起動時にキャッシュを検証できない場合も対象参照要求だけを閉じ、参照なし通常要求を巻き込まない。新catalog/期間版と既存参照のgoverned追加は全対象正本が対応する分類版と最低版guardを耐久ACKしてから有効化し、旧分類版にない参照を非支配と推測しない。分類後にgovernedと判定した対象だけは、別途scopeの停止fence/leaseを検証する。 参照なし通常要求の判定は正本に組み込まれた通常command契約から行い、catalog分類キャッシュの検証成功を前提にしない。分類キャッシュを検証できない場合も、通常command契約で参照なしと確認した要求は従来の入力・権限・資産検証を継続する。 分類版の変更は既存参照の非支配→governed追加も対象とする。変更対象の参照と全対象正本/consumer incarnationの台帳を凍結し、新分類版とhashを配布する。各正本は新分類集合に加えて参照ごとの単調なminClassificationVersionを耐久保存し、対象参照の付与TXと同じ直列化点で更新する。guardは分類分岐より先に照合し、旧キャッシュが既知の非支配と判定しても最低版未満・分類版省略・hash不一致のcommandを拒否する。参照ありcommandにはclassificationVersion/hashを載せ、正本が受理済みのその版で再解決して判定する。呼出側が新しい版だけを名乗って旧参照契約を使う要求も拒否する。準備中の変更対象参照は新規付与を保留/拒否し、無関係な参照や参照なし操作は閉じない。耐久ACKは分類集合・最低版guard・pending閉鎖が付与経路へ実際に適用され、先行する旧TXの完了/排他が照合された後だけ返す。全対象正本の耐久ACKが揃うまで新分類版と非支配→governed変更を有効化しない。未ACKの旧consumerをheartbeat欠落だけで対象から外さず、旧契約だけを理解するconsumerは有効化前に更新または既存decommission契約で確定権限を失効させる。ACK待ちでは変更pendingを表示し、新分類による停止完了を表示しない。全ACK後の有効化もdurable activation revisionとして受理し、governed対象の停止fenceを照合してからpending閉鎖を解除する。切戻しでも最低分類版とguard世代を下げず、保存結果の同一入力再送を先に照合する。cache復元/再起動でguard最新性を証明できなければ該当参照の新規付与を閉じ、旧非支配へのfallbackを禁止する。分類版切替直後の停止でも全対象に最低版guardと新分類が入っていることが停止成立の前提になる。 分類情報源の優先順は、正本に組み込まれた通常command契約で参照有無/必須入力を判定し、参照ありは耐久最低版guardを照合してから検証済み分類キャッシュで解決する。通常command契約だけから参照ありを非支配と推測するfallbackはしない。分類cacheを検証できないローカル障害時は、既存の非支配reward/quest catalog参照を持つ通常要求も含め、全ての参照あり新規要求をclassification_cache_unavailableとして閉鎖する採用前ユーザー判断待ちの暫定安全側案を記す。参照なし通常要求は従来の入力/権限/資産検証を継続する。SEP-21到達不能でもローカルcacheが検証済みなら既知非支配参照は継続できるため、ネットワーク分断とローカルcache破損を同じ状態として扱わない。未採用SEP-21の既存経路にはこの新しいcache要件を追加しない。復旧は分類cacheの版/hash/guard整合を再検証し、governed対象のfenceも受理してから対象経路を再開する。既存catalogの起動時検証でgovernance分類も代替できるという推定は採用しない。 判定順は「同一操作ID・入力hashの保存済み結果 → 通常command契約 → 最低版guard → 分類キャッシュ → scopeのfence/lease」の一本の列とする。最初の保存結果照合は従来の認証・操作所有者照合後に行い、一致した確定済み操作は分類版が旧版でも元のreceiptだけを返し、再付与しない。操作IDが同じで入力hashが異なる要求は拒否する。保存結果がない新規操作だけを後続の判定へ進め、参照なし要求は通常command契約による従来検証を続け、参照用guard/cacheとscopeのfence/leaseを適用しない。参照ありの既知非支配要求にはguard/cacheまでを適用し、governed対象だけscopeのfence/leaseを要求する。各資料の「guardは分類分岐より先」は保存済み結果照合より先という意味ではない。再送の入力hashは初回と同じ正本の入力正規化契約を使い、古いclassificationVersionを理由に保存結果照合を飛ばさない。 分類変更pendingには耐久開始時刻・deadline・中止責任者・変更IDを持たせ、最大待機時間とdeadline算出時計/許容差を実証前に凍結する。数値未決なら切替実証/採用を開始しない。期限超過で新分類の有効化を中止し、対象の新規付与を閉じたまま、旧分類の意味を再現するより高い新しい分類版を発行する。元の旧版へ戻さず、minClassificationVersionとguard世代は単調に進め、中止版の集合/hash/guard/pendingを同じ全対象台帳で耐久ACKし、有効化revisionを受理してから閉鎖を解除する。未ACK正本は復帰/更新または既存decommission契約による確定権限失効を待ち、中止版の全ACK前には自動再開しない。deadlineは中止開始の上限であり、分断中の安全な再開時刻を保証するものではない。期限超過後は担当者へエスカレーションし、閉鎖継続・未ACK対象・次の復旧手順を記録する。独立の緊急停止が重なった場合は中止版を用いて停止を迂回せず、停止対象の閉鎖とscope fenceを維持し、停止解除を別の受理済み操作として確認する。保存済み結果の再送と無関係な参照/参照なし操作はpending/中止中も継続する。 classificationVersion/hash（分類版番号と分類集合hash）は認可用メタデータであり、冪等性の入力hashの対象外とする。正本が同じ入力正規化契約で算出する業務入力hashと分類集合hashを別の値として扱い、呼出側の申告hashだけで同一入力と認定しない。業務入力（対象主体・command種別・報酬/資産/数量・catalog ID・期間版など確定結果を変える値）の変更は入力hashへ反映し、分類メタデータの除外を業務入力の除外へ広げない。確定済み同一操作ID・同一業務入力なら、旧版でも新版でもclassificationVersion/hashだけが変わった再送には元のreceiptを返し、新規付与しない。保存結果がない新規要求では分類メタデータを最低版guard/cache/fenceの認可判定に使い続ける。

変更候補は上記根拠の実行入口、対応するcontract/store/worker、直接検証するfixtureと運用設定に限定する。正式な新API・型・保存先は設計で確定する。同じプロセス内のモジュール・枠・接続分離を第一比較案とし、別プロセス・別DB・別ホストは必要性と整合性を測って選ぶ。

## 4 実施段階と成果物

1. **設計** — 現行経路と正本を再確認し、上記の境界契約、採否、適用範囲、必要なSLOと停止条件を固定する。成果物は決定記録、入出力・失効・保持の契約、検証仕様。
2. **最小実証** — 一catalogの候補検証→事前配布→有効化→新規受付停止を実証し、既存結果の再送を同じ版で処理する。 成果物は限定差分、設定、最小対向経路と直接試験。
3. **統合評価** — 部分配布、破損、参照欠落、旧Zone、活性化中の再送、緊急停止、切戻しを確認する。 SEP-20と正本の統合で停止request/fence反映/資産TXの競合順を変え、通信分断・ACK喪失・時計差・再起動と切戻しを試す。停止完了後の対象scopeの新規commitがなく、停止前commitの同一操作再送が元receiptを返すこと、1秒以内の反映/lease失効を測る。 停止要求を一度も出さずSEP-21だけを停止/分断し、対象scopeはlease期間後にunavailable_closed、非支配の保存・取引・戦闘報酬は継続することを確認する。scope A停止中のscope B、scope偽装拒否、更新lock競合の範囲、ACK欠落のstopping_unconfirmed、旧incarnationによるdecommission後の遅着commandを試す。 allowlistから意図的に経路を漏らし、governed参照を持つscopeなしcommandとscope不一致command、未知の参照を正本が拒否することを確認する。正しく非支配と判定した通常操作は継続する。 必須統合ケースとしてSEP-21停止/分断中にcatalog/期間版参照なしの通常保存・取引・戦闘報酬を実行し、分類にライブ照会せず拒否されないことを確認する。参照ありの既知非支配、既知governed、未知参照とキャッシュ検証不可を分け、未知/未検証は対象参照要求だけを拒否し、governedはlease失効時に閉じる。参照必須のcommandが参照を省略して通常要求へ偽装する場合も拒否する。 必須ケースとして二正本A/Bで既存非支配参照をgovernedへ変更し、Bの分類更新/ACKを遅らせる。全ACK前の有効化拒否、旧consumerの最低版未満/分類版省略command拒否、分類版切替直後の緊急停止、旧TXとの競合、cache/guard復元、ローリング更新/decommissionを確認する。旧版で既知非支配だった参照から停止後の新規付与がないことを照合する。ローカルcache破損中は既存非支配catalog参照の通常報酬/クエスト要求もclassification_cache_unavailableで拒否し、参照なし通常操作は継続する。SEP-21分断だけでcacheが正常な場合は既知非支配参照も継続することを対照確認する。 第7回N1の必須ケースは分類切替前に付与確定して応答を失い、切替/停止/cache破損後に旧classificationVersionと同じ操作ID・入力hashで再送して元receiptが返り再付与ゼロとなること。同一IDの異なるhashは拒否し、保存結果なしの旧版新規要求はguardで拒否する。pending期限超過では未ACKのBを残し、高い旧分類再現版で中止を開始するが全ACK前は閉鎖継続、B復帰または適正decommission後の全ACKで再開する。deadline/中止処理の再起動、最低版非減少、同時緊急停止で解除されないことも確認する。 第8回P1の必須ケースは確定後の応答喪失とGateway更新を挟み、同一操作ID・同一業務入力で旧classificationVersion/hashと新classificationVersion/hashの双方から再送する。分類メタデータだけの変更では正本算出の入力hashが同一で元receiptが返り、付与回数は1のままとする。報酬/数量/対象/catalog ID/期間版など業務入力を変更した同一IDは拒否し、保存結果なしの最低版未満新規要求も拒否する。 成果物は版と入力を固定した検証証跡、測定結果、差分レビュー。
4. **移行判断** — 実証結果から現在の配置継続・枠分離・独立配備を選ぶ。移行する場合は非公開環境で旧新版・未完了操作・復元と切戻しを確認し、公開操作は別途ユーザー確認を得る。

後続へ引き渡す最小成果物: **manifest/適用版、catalog ID/期間版/操作カテゴリのscopeと対象command allowlist、非支配操作の継続表、scope別fence/ACKと最大1秒の実証用lease・時計差予算、stopped/unavailable_closed/stopping_unconfirmedの区別、consumer追加・decommission契約、切戻し時の期間版許可表。 正本ローカルの版付き耐久分類集合と起動時検証、分類不能の対象限定、分類版受理と有効化の順序、参照なし通常要求の非支配継続。 非支配→governed切替の全対象耐久ACKとpending閉鎖、commandのclassificationVersion/hash、参照別minClassificationVersionと単調guard、情報源の優先順、ローカルcache破損時の既存非支配参照も含む閉鎖方針。 保存結果優先の一本の判定順、pending deadline/中止責任者・高い旧分類再現版の全ACKと単調guard、ACK待ち/中止待ちの専用表示、cache破損時の通常報酬閉鎖に関するユーザー判断記録。 冪等性業務入力hashと分類認可メタデータの分離、旧版/新版再送のreceipt一致、cache障害方針の決定記録と未決AC、長期閉鎖許容時間/超過時判断者。**

未採用の任意機能は、理由と再評価条件を持つ採否記録までで計画段階を完了できる。その場合、機能実装済みや受入合格とは記録しない。開発期間・人月・CCU・上限数値は未確定で、最小実証後に見積もる。

## 5 受け入れ条件

- [ ] AC-SEP-21-1: 検証済み版だけが有効化され、不一致のconsumerは受付前に停止または互換経路へ限定される。 既存非支配参照のgoverned追加を含め、全対象正本が新分類版・参照別minClassificationVersion guard・pending閉鎖を付与TXと同じ直列化点で耐久ACKした後だけ有効化する。全ACK前は変更対象の新規付与を閉じ、旧版consumer・最低版未満/分類版省略/hash不一致の新規commandを拒否する。
- [ ] AC-SEP-21-2: 対象scopeの停止は全対象正本のfence耐久確定ACKで完了し、その後の対象新規付与を拒否する。暫定上限1秒、lease失効、ACK欠落と到達不能時の区分を守り、停止未確認をstoppedと表示しない。非支配の通常保存・取引・報酬はSEP-21停止/分断でも従来どおり継続する。 SEP-21分断のみで検証済みローカルcacheが正常なら既知非支配catalog参照も継続する。ローカルcache破損/検証不可で既存非支配reward/quest参照を含む参照あり新規要求を閉鎖するか継続するかは、ユーザーが決定した方針を〔決定記録〕へ記載し、その記録どおりに実装・検証する。決定までは当該受入条件を未決と表示し、合格/採用開始にしない。参照なし操作は継続する。
- [ ] AC-SEP-21-3: 旧event・進行中操作・切戻しでも既存資産を失わず、同じ報酬を再付与しない。 旧classificationVersionでの同一操作ID・入力hash再送にも、guard/cache/fence判定より先に元のreceiptを返し再付与しない。入力hash不一致は拒否する。pending期限超過時の中止も最低版/guard世代を下げず、より高い旧分類再現版の全対象耐久ACK後だけ再開する。未ACK対象や停止fenceを迂回して再開しない。 classificationVersion/hashは冪等性の入力hashから除外した認可用メタデータとし、旧版/新版それぞれで同一操作ID・同一業務入力を再送しても元receiptを返し再付与ゼロとなる。業務入力変更はhash不一致として拒否する。
- [ ] 共通: [共通受入と検証境界](P:/UnityProjects/SeamlessMMO/docs/service-separation-plans_20261011/00-roadmap.md)の権威・互換性・有限資源・秘密管理・差分レビュー・復元条件を満たす。

機能を採用しなかった場合は理由付きの適用外、未実行はnot_runとして残し、チェック欄を合格にしない。

性能の判定はSEP-08第1段階の基準線と事前固定した相対許容で暫定合格にできる。正式SLOが未決の間は正式合格・本番容量合格にしない。正式値の確定時に影響する性能条件を再判定する。暫定許容自体が未固定なら測定結果のみとし、合格にしない。

## 6 検証と証跡

部分配布、破損、参照欠落、旧Zone、活性化中の再送、緊急停止、切戻しを確認する。 SEP-20と正本の統合で停止request/fence反映/資産TXの競合順を変え、通信分断・ACK喪失・時計差・再起動と切戻しを試す。停止完了後の対象scopeの新規commitがなく、停止前commitの同一操作再送が元receiptを返すこと、1秒以内の反映/lease失効を測る。 停止要求を一度も出さずSEP-21だけを停止/分断し、対象scopeはlease期間後にunavailable_closed、非支配の保存・取引・戦闘報酬は継続することを確認する。scope A停止中のscope B、scope偽装拒否、更新lock競合の範囲、ACK欠落のstopping_unconfirmed、旧incarnationによるdecommission後の遅着commandを試す。 allowlistから意図的に経路を漏らし、governed参照を持つscopeなしcommandとscope不一致command、未知の参照を正本が拒否することを確認する。正しく非支配と判定した通常操作は継続する。 必須統合ケースとしてSEP-21停止/分断中にcatalog/期間版参照なしの通常保存・取引・戦闘報酬を実行し、分類にライブ照会せず拒否されないことを確認する。参照ありの既知非支配、既知governed、未知参照とキャッシュ検証不可を分け、未知/未検証は対象参照要求だけを拒否し、governedはlease失効時に閉じる。参照必須のcommandが参照を省略して通常要求へ偽装する場合も拒否する。 必須ケースとして二正本A/Bで既存非支配参照をgovernedへ変更し、Bの分類更新/ACKを遅らせる。全ACK前の有効化拒否、旧consumerの最低版未満/分類版省略command拒否、分類版切替直後の緊急停止、旧TXとの競合、cache/guard復元、ローリング更新/decommissionを確認する。旧版で既知非支配だった参照から停止後の新規付与がないことを照合する。ローカルcache破損中は既存非支配catalog参照の通常報酬/クエスト要求もclassification_cache_unavailableで拒否し、参照なし通常操作は継続する。SEP-21分断だけでcacheが正常な場合は既知非支配参照も継続することを対照確認する。 第7回N1の必須ケースは分類切替前に付与確定して応答を失い、切替/停止/cache破損後に旧classificationVersionと同じ操作ID・入力hashで再送して元receiptが返り再付与ゼロとなること。同一IDの異なるhashは拒否し、保存結果なしの旧版新規要求はguardで拒否する。pending期限超過では未ACKのBを残し、高い旧分類再現版で中止を開始するが全ACK前は閉鎖継続、B復帰または適正decommission後の全ACKで再開する。deadline/中止処理の再起動、最低版非減少、同時緊急停止で解除されないことも確認する。 第8回P1の必須ケースは確定後の応答喪失とGateway更新を挟み、同一操作ID・同一業務入力で旧classificationVersion/hashと新classificationVersion/hashの双方から再送する。分類メタデータだけの変更では正本算出の入力hashが同一で元receiptが返り、付与回数は1のままとする。報酬/数量/対象/catalog ID/期間版など業務入力を変更した同一IDは拒否し、保存結果なしの最低版未満新規要求も拒否する。

専用の非公開fixtureから始め、必要な実DB・実Redis・実Gateway/Zone対向・実Clientを段階的に使う。模擬API・Editor・Botだけの成功を実ゲームや本番の成功と混同しない。機能の利用者表示が変わる場合は実Client、資産・所属を変える場合は正本DB、跨Gatewayの場合は別Gatewayを含む対向確認を追加する。

証跡の計画先: `outputs/service-separation/SEP-21/<run-id>/`。READMEと結果JSONにsource/build hash、構成、実行時刻、入力、期待/実測、合否、欠測・not_run、停止条件を残す。この計画作成ではその実証先を作らない。

## 7 移行と復元

catalogを消して所有品やreceiptを捨てない。旧版定義を保持し、切戻しは新規受付と適用版を制御する。

既存のdirty変更とユーザーartifactを保持し、変更対象と設定の復元点を先に確保する。復元した保存状態と現在の世代・未完了操作を照合するまで受付を再開しない。対象機能の新規受付停止と、確定済み操作の結果再送を区別する。

## 8 未決事項と開始条件

catalog単位、旧版保持、live変更範囲、承認者、正式停止反映期限（実証用暫定上限は1秒）、lease方式と時計差予算、期間版許可表。 ユーザー判断事項: ローカル分類cache破損時に既存非支配reward/quest参照の通常報酬まで閉じる安全側の暫定案を製品方針として採用するか、別の検証済み情報源を設計して可用性を確保するか。影響範囲・復旧所要・代替案を提示して開始前にユーザー判断を得る。現行文書は閉鎖案の受入条件を記すが製品承認済みとはしない。pending最大待機時間・時計予算・中止責任者・復旧時の利用者表示も開始前に固定する。 〔決定記録〕は現時点で未決。ユーザー判断後に記録ID/版・判断者・日時・対象経路・cache破損時の閉鎖/継続・継続なら検証済み代替情報源/guard整合・復旧条件を記載し、設計/試験/SEP-05採用時改版の暫定閉鎖案を決定内容へ揃えて再受理する。長期閉鎖時の最大許容時間と超過時の判断者も未決で、採用前に閉鎖開始時点/時計・対象経路・通知先・判断期限を固定する。超過だけでguardや全ACKを省略して再開せず、判断者は閉鎖継続/復旧/既存decommission手順など安全条件を守る対応を決める。

最初の作業は対象経路の棚卸しと上記前提成果物の有無確認。具体的な設計・環境・数値を決定記録へ固定してから実装する。本書の作成はコード変更、DB更新、本番停止、サービス購入、公開配備の実行を含まない。
