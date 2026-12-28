# W0 / SEP-08 第1段階 計測契約案

契約ID: `W0-SEP-08-MEASUREMENT`、版: `0.1.0-draft`。2026年10月11日。状態: **静的棚卸しと試験設計案。基準線未取得・引渡し未受理**。

対象は管理I/O、Progress一機能、Redis一用途の分離を評価する第1段階。人数・環境・絶対SLOを決める第2段階は含まない。[承認済み計画](../service-separation-plans_20261011/08-measurement-and-boundaries.md)と[ロードマップ](../service-separation-plans_20261011/00-roadmap.md)を変更しない。

## 1 現行計測の確認

以下はローカルdirty checkoutの静的事実。計測定義の存在と稼働時の観測成功は別で、今回後者を確認していない。

| 経路 | 既存計測と根拠 | W0での利用と不足 |
|---|---|---|
| Auth | [AuthMetrics.cs](../../backend/gateway/AuthServer/AuthMetrics.cs:14)のoperation/outcome別件数・所要時間、PBKDF2/SQLite時間 | ログインの補助指標。ゲーム参加完了時間の代用にしない |
| Gateway中継・管理 | [GatewayMetrics.cs](../../backend/gateway/GatewayServer/GatewayMetrics.cs:47)のloop work/interval、[同103](../../backend/gateway/GatewayServer/GatewayMetrics.cs:103)のcontrol handler/gameplay relay時間 | 同じゲームprobeを管理遅延あり/なしで観測。control handler全体を管理I/O単体時間と読み替えない |
| Gateway旧ローカル保存 | [GatewayMetrics.cs](../../backend/gateway/GatewayServer/GatewayMetrics.cs:96)のSQLite commit時間、[同161](../../backend/gateway/GatewayServer/GatewayMetrics.cs:161)のpending件数 | remote Progress HTTPの業務完了時間とは別。対象保存modeを固定する |
| Progress PostgreSQL | [ProgressTrafficMetrics.cs](../../backend/gateway/ProgressServer/ProgressTrafficMetrics.cs:34)のDB件数/bytes/時間、[同96](../../backend/gateway/ProgressServer/ProgressTrafficMetrics.cs:96)のpool絞込み | outcome=observedだけで成功/失敗を分類しない。機能別受付数、Busy、queue/lock/pool待機、業務receipt完了時間を別に要する |
| ZoneManager | [ZoneManagerMetrics.cs](../../backend/gateway/ZoneManagerServer/ZoneManagerMetrics.cs:6)の割当時間/global lock待機、登録数/heartbeat/expiry | 割当経路の補助指標。Redis全用途の遅延に読み替えない |
| Unity Zone | [ZoneServerMetrics.cs](../../unity/Assets/_Shared/Scripts/Metrics/ZoneServerMetrics.cs:279)のframe interval、poll-only tick時間、phase累計 | frameとPollEventsを区別。last/max gaugeからp95/p99は作れない。frame別サンプルまたは適切なhistogramを要する |
| 既存LoadTest | [LoadTestRunner.cs](../../backend/gateway/LoadTest/LoadTestRunner.cs:13)の閾値、[LoadTestMeasurement.cs](../../backend/gateway/LoadTest/LoadTestMeasurement.cs:194)の欠測判定、[SampleSet.cs](../../backend/gateway/LoadTest/SampleSet.cs:55)の標本集計 | 既存閾値を今回の正式SLO/相対許容に自動採用しない。零標本のゼロ値を成功にしない |
| 容量microbenchmark | [CapacityProof/Program.cs](../../backend/gateway/CapacityProof/Program.cs:37)はisolated trade HTTP/PostgreSQL scopeを明記 | 起動時に環境を作成するので今回は実行しない。normal経路、混合負荷、ゲームprobe、本番CCUの証明ではない |

[LoadTest/README.md](../../backend/gateway/LoadTest/README.md:149)にはZone代役・Bot・単一ホストの測定限界がある。既存のprobeを再利用する場合も対象経路と測定modeを固定する。Redis機能別計測の全呼出箇所は今回棚卸し未完了で、用途inventoryをSEP-04の実証前に追加する。

## 2 計測辞書（新規計測は提案）

単位は時間=seconds、容量=bytes、件数=count、率=0〜1。秒はStopwatch等の単調時計によるelapsed、UTC/JSTはrun照合用。次の論理項目はPrometheus metric実装済みを意味しない。

| 論理項目 | 境界と計算 | 必須条件 |
|---|---|---|
| offered_attempts | 認証・形式を満たすfixture要求を送信側が実際にdispatchした試行数。接続失敗/到達前timeoutも含む | retryを試行ごとに計上。予定したが未dispatchの要求は別計数し、到着率を下げて合格にしない |
| arrival_requests | 対象入口へ到着した要求数。送信側attemptと匿名試行キーで照合する | Busy・応答timeoutの到着分を除かない。未到達/到達未確認のtransport errorを到着済みと捏造しない |
| accepted_requests | 対象の受付契約で処理責任を引き受けた要求。受付時点を対象経路で明示 | 入口受付率=accepted/arrival、E2E確認済み受付率=送信側が受付を確認した件数/offeredを併記。資産確定成功率とは別 |
| terminal_outcomes | committed/replayed/rejected/busy/unknown/canceled等の排他的終端 | receipt再送を新規付与件数に含めない。timeoutを未commit扱いにしない |
| request_latency | 入口到着→応答または有限deadlineの終端まで。E2Eは送信dispatch→応答/deadlineを別系列で測る | 成功だけのp95/p99でBusy/timeoutを隠さず、全終端と成功subsetを併記 |
| queue_wait / execution / lock_wait / pool_wait | enqueue→worker開始、開始→終端、lock/pool獲得の前後 | spanの包含/重複を記録。DB command時間からpool待機を推測しない |
| retry_count / unknown_pending | 試行数・未確定操作数と最古年齢 | 論理操作ID別再送回数は集計だけ。IDをmetricラベルにしない |
| outbox_oldest_age | 未処理の最古outboxの耐久作成時刻との差 | 時計誤差予算を記録。outbox空と取得不能を区別 |
| resource_use | queue件数/bytes、inflight、pool使用/待機、RSS/CPU/GC、disk、network | scope/process/workerと採取間隔を記録。資源上限はrun前に凍結 |
| affected_users | failure/閉鎖/遅延条件に該当したfixture主体の重複除外数 | 生user/session IDを公開metric/ログへ入れない |
| probe_latency / probe_acceptance | 同一sourceと経路の重要処理・ゲームprobe。E2Eはdispatch開始、入口時間はarrival開始 | offered到着traceと率を固定、入口arrival実測と照合。機能負荷だけを対照で変更。mode変更時は別scenario |
| measurement_overhead | 同じ負荷で計測on/offのCPU/RSS/network/重要処理差 | run pairで比較、欠測と系列上限を確認 |

ラベル候補は固定列挙のservice、feature、operation_category、outcome、modeまで。対象ID、operation ID、catalog ID、URL全文、秘密、生入力をラベルへ追加しない。必要な詳細は非公開fixtureの匿名対応表とhashに分離する。列挙値と最大系列数は事前に設計受理する。

送信側と入口の件数は同一観測窓のdispatch・drain・deadline条件で照合し、未到達と到達未確認を別記する。入口受付100%でも100試行中90件が未到達ならE2E確認済み受付率は10%であり、入口値だけで合格にしない。応答喪失でcommitの有無が不明な要求はunknownとしてreceipt照合するまで成功/失敗を断定しない。入口計測自体の欠測では入口受付率は判定不能。到達未確認を分母から削らず、E2Eの不利な未確認分として併記し、事前の欠測許容を超えれば性能合格にしない。

## 3 最小fixtureと対照

| ID | 経路・対照 | 必要な根拠と合格の種類 |
|---|---|---|
| M01 | SEP-01同一管理要求/ゲーム入力trace、管理I/O遅延なし/ありで現行の干渉確認。改善前後は同じ遅延ありtrace | 実admin経路と保存modeを特定し、ゲームprobe遅延/受付率の改善。isolation_improvement |
| M02 | SEP-02重要保存の到着率を固定し、ソーシャル読取burstなし/あり。改善前後は同じburstありtrace | 通常資産正本と同じ保存経路で順序/冪等/fencingを検証。旧legacy保存fixtureでnormal経路を代替しない。isolation_improvement |
| M04 | SEP-04正しさに必要なRedis用途と大量配信用途のinventoryから各一用途。重要処理到着率固定で競合burstなし/あり | 同一Redis構成・データ・key形状・接続条件を固定。owner/TTL/epochを含むscopeに限定。isolation_improvement |
| M17（後続） | SEP-17同じisolated instance集中traceの予算なし診断run/予算ありrun | 診断差分のsource hashを記録。本番予算を解除しない。W0で実行しない |

共通probeはM01/M02/M04で同一版・同一経路・同一入力率を使う。経路が成立しないmodeでは無理に共通化せず別scenarioとし、比較対象を承認してから基準線を取り直す。相対評価の基準線は変更前の混合負荷で取得する。無負荷値は参考に限定する。

試験開始前にmanifestへsource/build/config/seed/data snapshot/trace hash、DB/Redis版、保存mode、fixture/process/host、時計・タイマー・CPU/power設定、probe版、warmup/観測窓/採取周期、反復数と順序、対象人数/要求率/競合率、deadline、停止条件を凍結する。checkout HEADだけではdirty入力を特定できないため、消費したソースと設定のhashを必須とする。

繰返しはrunを独立単位にし、同じseed/traceの対照と改善前後をpair化して順序を交互にする。各runのp95/p99は同じquantile法を使い、run間の改善量から信頼区間を計算する。個々のpacketを独立標本扱いして信頼幅を縮めない。反復数、信頼水準、bootstrap等の算出法/seed、外れ値・欠測の処理は未確定であり、試験前に設計担当が根拠付きで固定しレビュー担当が受理する。

## 4 有限資源と停止条件

現行[RemoteProgressCoordinator.cs](../../backend/gateway/GatewayServer/RemoteProgressCoordinator.cs:29)はtracked user、pending数/bytes、queue deadlineを持つ。しかし[ProgressWriteQueue.cs](../../backend/gateway/GatewayServer/Persistence/ProgressWriteQueue.cs:43)の旧保存channelはunboundedであり、全経路が有限とは言えない。[ProgressOptions.cs](../../backend/gateway/ProgressServer/ProgressOptions.cs:15)のQueueCapacity=8も定数の存在だけで全機能の制限と認定しない。[SampleSet.cs](../../backend/gateway/LoadTest/SampleSet.cs:31)の標本Listにもrun全体の件数/bytes上限を置く。

fixture manifestの要求数/同時実行/queue/bytes/retry/保持/deadline/CPU/RSS/disk/network/系列数/最大経過時間上限をすべて有限値で固定する。未入力なら実行しない。資産二重付与、旧ownerによるcommit、保存結果不明で異なる次command実行、対象外環境接続、秘密出力、上限超過または必須計測欠測でrunを停止し証跡を保存する。停止は「受付停止→既存処理の有限drain→未確定receipt照合」で、新しい操作IDによるやり直しを禁止する。

実対象のキュー自体が無制限の場合、負荷生成側の有限上限だけで対象実装の有限性を合格にしない。設計差分または対象経路の実上限を確認してからAC評価する。

## 5 判定・引渡しと未決事項

| 状態 | 条件 |
|---|---|
| not_run | 実行なし、必要な観測未実施。今回の基準線・性能・実対向はすべてこれ |
| fail | 事前固定した不変条件/資源上限/性能条件の違反 |
| provisional_pass | 凍結済み相対許容・有限資源・不変条件を満たし、隔離試験は干渉成立と改善量の信頼下限が正の最小幅を超える。回帰ガードは事前上限内 |
| pass | 第2段階のユーザー決定済み人数/環境/正式SLOで再判定済み。今回付与しない |

欠測・零標本・比較不能・干渉なしは合格にせずreason付きで判定不能/fixture不成立として記録し、未検証のACはnot_runのままにする。同等/ノイズ内は改善未実証。性能評価kindは01-1/02-2/04-1/17-1=隔離改善、19-1/23-1/24-2=回帰ガードを維持する。

引渡し先はSEP-01/02/04/17/19/23/24等の対象性能AC。提供者=本設計担当、受理者=後続設計担当と独立レビュー担当（氏名・時刻・証跡は受理時記入）。今回の受理状態はpending。未実証=基準線、欠測/集計漏れ、on/off overhead、実DB/Redis/Gateway/Zone/Client、すべての性能AC。

開始gateは(1)専用fixtureと消費入力版固定、(2)05/06の対象経路の契約受理、(3)論理計測項目の実装対応確認、(4)相対許容/正の改善幅/統計法/有限上限/停止条件の根拠付き事前受理。正式SLOの未決は第1段階を止めないが、上記四つの未充足は性能合格を止める。SEP-21の未決cache方針をW0のgateに追加しない。

次の最小作業はM01/M02/M04の対象経路・孤立環境・計測追加箇所を設計して、有限な基準線取得用fixtureを作ること。基準線未取得の現時点で改善幅を実測値として発明せず、正式人数/SLO、停止1秒、lease、時計差を製品値へ固定しない。
