# 2人取引のAPI・保存・実証契約

作成日: 2026-09-10（Asia/Tokyo）

状態: **詳細設計・独立した取引実証を実装**。[経済分割設計](economy-partitioning-design_20260910.md)第4節の最初の実証を具体化する。上位の[容量設計](persistence-capacity-design_20260910.md)の保存保証を継承する。数値は作品の実証用提案で、ゲーム全体の確定バランスではない。実装範囲・検証結果・残る設計との差は[実装記録](trade-proof-implementation_20260910.md)にまとめる。本文の試験項目は受入設計であり、すべて実施済みを意味しない。

## 1. 実証の範囲

Gateway 2プロセス、Progress Service 1プロセス、PostgreSQL 1台、クライアント2人を基本にする。Progress内部ではユーザー別の有限キューと並列実行を行う。Zoneの所属やGatewayが異なっても同じDB正本へ到達させる。全体共有経済の採否が未回答でも、この技術実証を特定ワールド内で実施できる。

Progress複数インスタンスの所有権切替、同期Standby、物理DB間取引は後続の実証。単一Progressの結果を高可用性や30,000 CCUの実績にしない。取引所、共有倉庫、模擬決済も本実証の必須実装には含めない。

最初の取引対象は、通貨と取引可能なスタック品。個体装備・装備中の品・課金品・クエスト専用品は初版で拒否し、個体IDと属性移行後に対象を拡張する。全ての資産が取引可能とはしない。

| 項目 | 実証用の初期案 |
|---|---|
| 同時取引 | 1ユーザー1件。Create時に双方のactive枠を確保 |
| 明細 | 片側最大8件。1つの所持スタックを重複指定不可 |
| 通貨 | C# long / DB bigintの最小単位整数。残高・片側提示額は0〜1,000,000,000 |
| 数量 | C# long / DB bigint。1明細1〜カタログmaxStack、既存数量を超えない |
| インベントリ | 現行24枠を維持。最終状態でstack上限・空き枠を検証 |
| 手数料 | 実証では0。全体通貨の保存則を直接検証する |
| 有効期限 | 作成から120秒。更新・承諾で延長しない。DB時刻で判定 |
| 受付制限 | 1ユーザー毎秒2変更、burst 4、待機8件・実行中1件。Createは10秒に1回、拒否可能 |
| 1要求の最大長 | シリアライズ後4 KiB。入口で長さ・明細数・文字列長を検証 |

満杯の双方が品を交換するケースは、双方の減算後の仮状態へ加算して評価し、入るなら成功とする。片側だけ部分移転しない。

## 2. 状態と明細の版

永続したtrade状態は`Open / Completed / Cancelled / Expired / Rejected`。Openには双方の承諾済み版を保持する。`Processing / Unknown / Unavailable`は通信・実行状況であり、別の確定trade状態へ勝手に変換しない。

```mermaid
stateDiagram-v2
    [*] --> Open
    Open --> Open: 自分の提示変更 / 片側承諾
    Open --> Completed: 双方同じ版へ承諾し資産TX確定
    Open --> Cancelled: 参加者が取消
    Open --> Expired: 期限到達
    Open --> Rejected: 最終資産検証の不成立
```

- `offerVersion`は明細変更時だけ増える。変更後は双方の承諾を消す。明細hashは正規化した双方の金額・スタックID・数量・定義版からサーバーが算出する。
- `tradeRevision`は承諾・状態変更も含めて増える。表示更新の順序制御に使い、offerVersionとは分ける。
- Acceptは自分が見たofferVersionと明細hashの一致を要求する。相手が既に承諾しているだけでは成立しない。
- terminal状態は変更しない。結果不明時に新しいtradeIdで自動やり直ししない。
- 明細変更時点では資産を予約しない。通常使用・合成などによって残高や所持品が変わり得るため、最後の承諾TXで必ず再検証する。
- 切断を取消と同一視しない。未確定なら期限まで待機し、再接続で正本を取得する。確定後の切断で取消しない。

承諾は認証ユーザーと明細版に結び付け、再接続・Progress再起動だけでは失効させない。元の明細・期限を維持する。新規の変更・取消要求は現行sessionEpochからのみ受け付け、古い接続からの新規mutationを拒否する。確定済みの旧コマンド結果は現在の本人認証で照会できる。

## 3. API契約

Client→Gatewayは既存の認証済み制御経路を使用する設計とし、Gateway→Progressは非同期RPCで中継する。以下は操作名・内容の契約であり、既存packet IDや実装済み.protoではない。RPC方式・packet登録は実装時に既存規約へ合わせる。

### 3.1 共通ヘッダーと重複防止

Gatewayは検証済みuserId、sessionEpoch、protocolVersionを付与する。クライアントが他人のuserIdを指定しても権限にならない。tradeIdはProgressが発行し、操作キーは`actorUserId + commandEpoch + sequence`とする。tradeIdは取引全体、操作キーはCreate/Update/Accept等の各要求を識別する。

sessionEpochの更新は認証済み再接続の確立時にProgressがplayer_rootへ保存し、userの共通ゲートとDB行ロックを通す。Gatewayから任意の世代値を渡すだけでは更新権限にならない。全mutationはDBの現行sessionEpochと照合する。取引の相手には保存済み承諾を用い、相手の接続が生存していることを保存条件にはしない。

commandEpochはProgressがDBへ登録して本人に発行する期限付き世代。sequenceはその世代内の正整数で、クライアントが要求ごとに単調増加させ、再送では同じ値を使う。受付は永続した最終受付番号と照合し、次の番号だけ新規受付する。飛び番や過去番号の別入力を拒否する。Gatewayが再試行のたびに新しい操作キーを生成してはならない。

mutationに利用可能なepochは1ユーザーにつき1つとし、player_root.current_command_epochの単一参照で制約する。新規受付はこの参照と一致するepochのみ許可する。GetOrOpenはuser rootロック下の同一TXで既存有効epochを返すか、旧epochを閉じて新epochと参照を作成する。同時発行要求でも2つの有効epochを返さない。期限切れでも未解決番号がある間は切替を保留する。

操作キーと入力hash・操作名・tradeIdを一意に保存する。同じキーと同じ入力には元の結果を返し、別入力には`IdempotencyConflict`。再接続後も旧操作の結果照会は可能だが、失効したcommandEpochで新規実行しない。DBに接続できない場合は結果不明として待機し、結果行がないことだけで未実行と断定しない。

入力hashは操作種別と業務入力を順序・整数表記の固定された形式へ正規化して算出する。sessionEpochや通信の試行回数は含めない。旧操作の結果を復元した場合も、古いtradeRevisionを現在の画面へ上書きしない。元コマンドの結果と取引の最新状態は別に照会する。

DBで処理した業務拒否も受付番号と結果を保存し、次番号へ進める。DB到達前のBusy/Unavailableは新規受付していないので、同じキーで再送する。COMMIT不明の場合はその番号が解決するまで次番号を送らない。RPCの再試行で期限を延長しない。

### 3.2 操作一覧

| 操作 | 入力 | 確定結果・権限 |
|---|---|---|
| GetOrOpenCommandEpoch | なし | 本人の有効な世代・期限・次番号を返す。再接続でむやみに新規発行しない。切替はuser行で直列化し旧世代の不明結果を解決後に行う |
| CreateTrade | peerUserId | 本人と相手のactive枠が空き、同一人物でなく、相手が存在する場合にOpenを作成。相手の意思を承諾済みにしない |
| UpdateOffer | tradeId、expectedOfferVersion、自分の金額と明細 | 参加者だけが自分側を更新。古い版なら拒否し最新表示を返す。双方の承諾を無効化 |
| AcceptOffer | tradeId、offerVersion、offerHash | 片側のみならAcceptedAwaitingPeer。両側揃えば資産の一括確定を実行 |
| CancelTrade | tradeId | 参加者だけ。OpenならCancelled。Completedなら確定結果を返し取消を実行しない |
| GetTrade | tradeId | 参加者だけ。Primaryの状態・版・自分向け資産revisionを返す |
| GetCommandResult | commandEpoch、sequence | 本人だけ。元の操作結果を取得。照会で新規取引を作らない |
| GetActiveTrade | なし | 本人のactive取引を再接続時に復元。進行復元と整合した値を返す |

Createの無断送付による占有は、相手によるCancel、Createのレート制限、120秒の絶対期限で制限する。ブロック設定等の製品仕様は後続で追加できるが、実証でも受信側に拒否手段を設ける。

応答は`commandOutcome`と`tradeState`を別に持つ。前者が「承諾保存済み」でも後者がOpenなら取引成功表示をしない。Cancelled/Expired/Rejectedも資産移転成功ではない。Completedは双方の確定revisionと取引結果IDを持つ。

拒否理由は`NotParticipant / InvalidInput / Busy / OfferChanged / InsufficientFunds / AssetChanged / CapacityExceeded / Expired / ProtocolMismatch / IdempotencyConflict`等の固定分類とし、DB例外や他ユーザーの非公開情報を露出しない。金額や相手の全所持品をログへそのまま残さない。

## 4. 保存モデル

以下は実装時にDDLへ落とす必須列・制約。型とキーを固定するためのモデルで、適用済みマイグレーションではない。状態値の列はCHECK等で許容集合を制限する。

| テーブル案 | 主な列・制約 |
|---|---|
| player_root | user_id PK、progress_revision bigint非負、owner_generation、placement_epoch、session_epoch、last_issued_command_epoch bigint非負、current_command_epoch nullable（user_idとの組でcommand_epochへFK）、active_trade_id nullable FK |
| wallet | user_id PK/FK、balance bigint CHECK 0〜1,000,000,000 |
| inventory_stack | stack_id UUID PK、user_id FK、slot_no、item_definition_id、definition_version、quantity bigint正、UNIQUE(user_id, slot_no)、slot_no 0〜23 |
| trade | trade_id UUID PK、user_a FK、user_b FK、両者不一致、state、offer_version、trade_revision、offer_hash、expires_at、accepted_a_version nullable、accepted_b_version nullable、completed_at |
| trade_offer | trade_id FK、side、line_no、source_stack_id、quantity bigint正、PK(trade_id, side, line_no)、UNIQUE(trade_id, side, source_stack_id)。片側通貨はtradeにbigint非負で保存 |
| command_epoch | (user_id, epoch) PK、expires_at、closed、last_sequence。本人・期限・受付順をDBで検証 |
| command_result | (user_id, epoch, sequence) PK、(user_id, epoch)はcommand_epochへのFK、sequenceは正、input_hash、operation、trade_id nullable、outcome、結果payload、created_at |
| trade_result | trade_id PK/FK、両ユーザーの確定revision、確定明細、通貨差分、確定時刻 |
| asset_ledger | (trade_id, entry_no) PK/FK、user_id、資産種別、定義ID、増減量、生成/消滅stack ID。履歴から収支を照合可能 |
| progress_outbox | event_id UUID PK、trade_id、recipient_user_id、event_kind、trade_revision、progress_revision nullable、payload、配送状態、UNIQUE(trade_id, recipient_user_id, trade_revision, event_kind) |

active_trade_idはDBの各user行に持つため、2つのtradeが同じユーザーを並行に取得できない。Createは両user行をロックし、tradeと両active参照を同じTXで作成する。terminal化は両active参照の解除まで同じTX。user行削除は関連資産・未解決取引のある状態で許可しない。

Open中の表示更新通知もtradeRevisionごとに保存する。通知の一意キーをtradeIdと通知種別だけにすると2回目の提示変更を保存できないため、tradeRevisionを含める。資産revisionが存在しないOpen通知と、Completedの資産更新通知を区別する。

スタックIDは位置と区別する。slotだけで明細を識別すると、提示後に入れ替えた別アイテムが対象になるため、確定時にstack ID・所有者・定義版・数量を確認する。移転でスタックを分割/統合する場合の新IDと数量変化も同じTXに保存する。trade_offerのsource_stack_idは履歴用UUID値とし、live inventory_stackへのFKを設けない。定義ID・定義版も提示時の履歴列として保存する。通常消費でスタック行が消滅しても履歴を保持し、最終検証はAssetChangedとして拒否する。作成・変更時の所有検証はサービス内で必須とする。

最大stackはカタログ定義版で検証し、サービスを通らないDB書込権限を与えない。初期資産付与も一意操作で行う。既存int残高の移行は非負・上限を検証して拡張し、未知品や上限超過を黙って破棄・補正しない。

## 5. 最後の承諾と原子性

最初の実証の全進行更新は同じProgressへ集約する。GatewayのDictionaryを更新して後でDBへ反映する経路を、取引対象ユーザーに併存させない。取引だけDBを更新しても、古いGatewayスナップショットで上書きされるためである。

切替前に旧保存キューを収束させ、旧保存担当の書込を停止してから新正本を有効にする。進行の通常操作・Zoneイベント・ログイン復元は同じuserゲートを通す。TX後はProgressの双方キャッシュを確定状態へ置換してからゲートを解除する。Gateway側の表示用キャッシュは遅延し得るが、後続の業務判定やDB保存に使用しない。

処理順を次で固定する。

1. 認証・長さ・レート・操作キーを確認し、変更しない結果照会で既知の重複を解決する。
2. immutableな参加者IDを読み、両userの実行枠をuserId順で取得する。取得中はネットワークループを止めず、待機に期限を設ける。
3. DB TXを開始し、両player_rootをuserId順→trade→command_epoch/command_result→資産行の順でロックする。全操作・期限回収も同じ順に従う。存在しない資産行の追加もrootロックで競合させる。
4. Progressの起動世代・配置世代と両userのrevision、コマンドの期限・受付順、参加権限、tradeの状態・期限・明細版を再検証する。
5. 自分の承諾を記録する。相手が未承諾なら受付番号・結果・表示更新outboxとともにCOMMITする。この段階は移転なし。
6. 双方が同じ版へ承諾済みなら、現在の両資産を読み、checked演算で最終状態を計算する。双方の減算→加算で容量を判定。条件不成立なら資産は変えずtradeをRejectedへ終端化し、結果・active解除・通知を同じTXで保存する。
7. 成立するなら両資産・progress revision・trade Completed・trade_result・台帳・command_result・受付番号・両active解除・outboxを**同じTX**で保存してCOMMITする。
8. COMMIT後だけ確定状態をキャッシュと応答へ反映する。DB確定と画面反映の間の停止は結果照会/outboxで回復する。

最初の実証ではProgressの唯一の現行起動世代をDBに登録し、再起動時に更新する。全mutationはその世代を同じTXの保護下で検証する。世代更新と旧実行のCOMMITが競合しないよう、世代行の共有ロックを通常TXで保持し、切替は排他更新する（世代行→user行の順を全経路へ適用）。キャッシュを初期化してから新世代で復元する。複数Progress所有者の調整をこの単一担当試験で証明したとはしない。

Cancel/Expire/最後のAcceptは同じroot・trade行を通るので、一方しか終端化できない。期限は最終TX内のDB時刻で判定し、ロック待ち前の時刻を使い回さない。COMMIT直前に時間が経過しても、TX内の判定と競合順序に従う。成立後の取消は資産の逆移転を行わず確定結果を返す。

## 6. 結果不明・期限・再接続

COMMITの応答喪失はUnknownとする。Primaryへ同じ操作キーで照会し、行がまだ見えない場合は元TXと同じroot/受付行のロックを取得して解決を待つ。既に確定なら元の結果を返し、未確定が確実なら同じキーで再実行する。照会やロックを取得できない間は対象の後続操作を止める。新しいキーに付け替えて再送しない。

Openの期限回収は再起動可能な処理でDBのexpires_atから行い、Cancelと同じTXで終端化する。回収処理が止まっていても、新規操作やGetActiveTradeで期限を確認し、期限切れ取引を成功させない。状態読取と期限回収は権限と共通ロック順を守る。

結果照会期限は作品初期案で7日、commandEpochの新規実行期限は24時間。終了した世代は以後再開しない。結果を整理するときは世代の失効・未解決なしを確認し、古いキーが新規扱いにならない失効記録を残す。実運用の履歴容量・整理方式は容量設計の別評価に従う。

commandEpochはuserごとの永続発行上限を増分して発行し、再利用しない。過去のepoch行を整理しても発行上限はplayer_rootに残す。current参照を外し、結果・未解決操作がなくなった旧epochだけ整理する。新規要求は「現存する有効epoch行とcurrent参照の一致」を必須とし、存在しない/失効したepochを要求から自動作成しない。整理済み結果の照会はResultExpiredを返し、再実行に切り替えない。

成功表示はCompletedにだけ行い、台帳・資産revisionと照合できる結果IDを持つ。相手側への通知遅延を理由に資産を巻き戻さない。outboxの再送はevent IDで重複排除し、tradeRevisionは取引画面へ単調適用、progressRevisionは資産状態へ単調適用する。Completed等の終端状態を古いOpenで戻さない。連続性が不明なら正本スナップショットを取得する。古い通知を現在の所持品に差分加算しない。

## 7. 既存コード・プロトコルとの接続条件

- 現行[InventoryService](../backend/gateway/GatewayServer/InventoryService.cs)のGetGold、DTO、カタログ価格計算、[GatewayControlPackets](../backend/gateway/GatewayServer/GatewayControlPackets.cs)のGoldはintを使用する。long化はサーバー内だけで済ませず、Unityの対応packet・表示・serializer・境界値テストを同時に変更する。
- 数量もInventorySlotSnapshot.Count、InventorySlotDto.Count、Inventory内部の個数・加減算・戻り値、Gateway/Unity双方のInventorySlotStatePacket.Count、ClientInventorySystem、ItemCatalog.MaxStackをlongへ揃える。要求数量、合計、分割・統合・価格積算もchecked演算とする。旧intデータの検証付き拡張、long往復serializer試験、int境界を超える値の拒否/許可がカタログ上限と一致することを確認し、暗黙の切詰め変換を残さない。
- 既存通信との混在を避けるため経済プロトコル版を明示し、非対応版の入場を拒否する。long値をintへ切り詰めて旧クライアントへ返さない。適用前の旧データバックアップと移行検証を行う。
- NPC売買、使用、破棄、合成、装備変更、討伐報酬、クエスト等、同じ資産/進行を触る全経路を新正本に揃える。作品で未移行の経路は取引実証モードで明示的に無効化し、二重ライターを残さない。
- 既存の単一ユーザーSavePlayerを2回呼んで取引を実装しない。新しい単一TXの経済操作用ストア契約が必要。移行後に古い全体JSONが新しいwallet/inventoryを上書きしないよう保存の所有範囲を限定する。
- Gatewayはユーザーの接続先情報と表示用キャッシュを持てるが、金額・権限・取引の正本にしない。Zone移動は資産移送を起こさず、進行復元もProgress経由に揃える。

## 8. 受入試験

基本シナリオは、Aの薬草5個・100 Gold、Bの薬草0個・100 Goldから、Aが薬草2個、Bが30 Goldを提示する。最終状態はAが薬草3個・130 Gold、Bが薬草2個・70 Gold。総数量5・総額200を維持し、両revisionが一度だけ増え、trade_resultと台帳が1取引分だけ残る。

実装版の自動付与はアカウント間で対称にし、両者ともpotion_small 5個・100 Goldから開始する。同じ交換後はAが3個・130 Gold、Bが7個・70 Gold、総数量10・総額200を検証する。薬草の旧定義を流用せず、実証カタログのアイテムを使用する。

| 試験 | 合否条件 |
|---|---|
| 別Gatewayの双方が承諾 | 上記最終状態・Completedが成立。片側成功なし |
| 片側承諾後に提示変更 | 両承諾解除。古い版のAcceptは拒否。差し替えた内容で勝手に成立しない |
| 同時Accept・同じ要求の再送 | 移転・台帳・取引結果は1回。再送に元のコマンド結果を返す |
| 同じキーの入力改変・他人の結果照会 | 拒否し、資産・元結果を変更せず非参加者へ明細を漏らさない |
| Cancel/Expire対最後のAccept | 終端状態は1つ。Completedか移転なしの終了のどちらか |
| 提示資産を使用/合成・並行取引 | 最新資産で再検証し、二重消費・負値なし。active枠は1件 |
| 満杯交換・受入上限・通貨上限・積算境界 | 入る交換だけ全体成功。超過は双方変更なし。数値wrapなし |
| TXの各更新直後・COMMIT前に停止 | 再起動後は未確定状態。片側の変更や片側台帳が残らない |
| COMMIT直後に応答を遮断 | 再送・再接続で元の成功を復元。二重付与なし |
| Progress再起動後に旧世代要求が到着 | 古いmutation拒否。既に確定した結果は本人が照会可能 |
| 再接続後の旧session要求・先行保存・キャッシュ再同期前の後続操作 | 古い保存で取引結果を上書きせず、後続処理は確定revisionで判定。承諾は元の版・期限のまま |
| 通知重複・逆順・Gateway停止 | 旧状態を上書きせず、正本から同じ資産とCompletedを復元 |
| Open中の切断・期限回収再起動 | 期限後にactive枠が解除される。確定済み取引は取消されない |
| DB遅延/停止・キュー飽和 | 成功表示なし、有限に保留/拒否。DB復旧後の収束時間を記録 |

API単位試験だけでなく、実PostgreSQLのTX試験と2Gateway E2E、Unity表示の確認を組み合わせる。強制停止位置を固定して再現可能にし、総資産・結果数・revisionをDBから独立検証する。ここに示した試験は今回未実行。

## 9. 実装へ渡す順序と成果物

1. long/stack ID/プロトコル版とデータ移行の契約を実装し、境界値・旧版拒否を確認する。
2. 新正本への進行ルーティングと単一経済TX、操作受付・outboxを実装する。未移行経路を遮断して二重ライターを防ぐ。
3. trade操作・UIのOpen/承諾待ち/処理中/Completedを接続する。
4. 第8節の障害・競合試験を実行し、実測範囲と再現方法を報告する。

実装の担当ファイル・新規プロジェクト構成は実装着手時の作業ツリーで確定する。現在並行して変更されているGatewayやUnityの作業へ、この文書作成でコードを上書きしない。

レビュー対象は操作キー、承諾版、終端競合、TX範囲、世代切替、既存経路の遮断、表示境界、試験の検出力。文書承認は実装済み・性能達成を意味しない。

文書検証（2026-09-10）: 相対リンク、行末空白、競合マーカー、例示の資産収支を確認。GPT5.6 Solの独立レビューで操作世代の一意性、通知キー、スタック履歴参照、数量移行を修正し、協議用詳細設計として再レビュー承認済み。コード・DB・通信の変更と受入試験は未実施。
