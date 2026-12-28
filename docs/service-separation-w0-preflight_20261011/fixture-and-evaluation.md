# W0専用fixture・事前評価条件の具体化案

契約ID `W0-FIXTURE-EVAL`、版 `0.2.0`、2026-10-11。state=`design_frozen_only`、execution_gate=`pending`、stage=`calibration_only_then_frozen_evaluation`。機械可読版: [fixture-manifest.json](../../outputs/service-separation-w0-preflight-20261011/fixture-manifest.json)。**専用診断の設計条件を受理・固定、実行は未実施**。実配備の採用確認は別担当の台帳と照合して利用する。本書は新規設計文書のみで、ゲームコード・既存文書・設定を変更せず、build/test・サービス起動停止・外部送信をしていない。

[独立レビュー](review.md)で0.2.0-candidateの条件整合をapproveとし、数値・算式・対象・gateを変えずに0.2.0の設計固定記録へ移した。本文に残る「候補」「案」は製品採用を決めていないことを表し、manifestのローカル診断条件は固定済みである。実行前の消費source/build/trace/環境の照合、限定05/06受理、実行ハーネス、校正結果は別gateとしてpending。製品のSLO・overflow方針・live採用・W0全体の受理ではない。

入力契約は [05](../service-separation-w0_20261011/05-failure-contract.md)、[06](../service-separation-w0_20261011/06-authorization-contract.md)、[08](../service-separation-w0_20261011/08-measurement-contract.md)。現行AGENTS_20260909-1633.mdを読んだ。dirty checkoutの静的確認であり、稼働版・HEADの実装一致は未証明。以下の数値は**専用ローカルfixtureの提案値**で、正式人数/SLO/本番上限ではない。設計・独立レビュー受理、実行許可、環境隔離確認を経てmanifestで凍結するまで実行値としない。

## 1 最小入口と既存ハーネスの利用境界

| fixture | 現行の最小実経路 | 再利用できる部品 | 不足と禁止する読み替え |
|---|---|---|---|
| M01 管理I/O | AdminRequest SaveWorld → ZoneAdminResult → Gateway同期TrySave。ゲームprobeはFakeZoneのTargetedPayload → Gateway → TestGameClient | [AdminPersistenceE2ETests.cs:16](../../backend/gateway/E2ETests/AdminPersistenceE2ETests.cs:16)の認証済admin・nonce・保存版・build入力、[GatewayAdmin.cs:264](../../backend/gateway/GatewayServer/GatewayAdmin.cs:264)の同期保存、[FakeZoneServer.cs:430](../../backend/gateway/E2ETests/FakeZoneServer.cs:430)のpayload送信、[TestGameClient.cs:279](../../backend/gateway/E2ETests/TestGameClient.cs:279)の受信 | [TestCluster.cs:226](../../backend/gateway/E2ETests/TestCluster.cs:226)はGatewayLegacyProofServer起動。normal保存の性能根拠にしない。FakeZoneの送受信は実Unity戦闘/移動ではない。storage遅延注入、管理worker、実loop/relay sampleを取るrunnerは不足 |
| M02 social読取 | Progress `/api/friends/read` → FriendProgressService.ReadAsync → 共通UserCommandDispatcher → PostgreSQL。重要保存は同じcanonical Progressの`/api/progress/normal/command` | [FriendRuntimeHttpTests.cs:19](../../backend/gateway/ProgressServer.Tests/FriendRuntimeHttpTests.cs:19)のcanonical用準備・HTTP・consumer置換、[NormalProgressServicePostgresTests.cs:12](../../backend/gateway/ProgressServer.Tests/NormalProgressServicePostgresTests.cs:12)のDB検証、[CanonicalCutoverFixture.cs:69](../../backend/gateway/ProgressServer.Tests/CanonicalCutoverFixture.cs:69)のschema準備、[FriendProgressService.cs:26](../../backend/gateway/ProgressServer/FriendProgressService.cs:26)の読取dispatch | 既存friendテストは機能/復元試験で、混合負荷測定ではない。service直呼びだけで実HTTP queue/transportを証明しない。normal経路をLegacy TestCluster/isolated trade CapacityProofで代用しない |
| M04 Redis用途 | 権威probeはRedisSessionOwnershipStore.TryAcquire/TryRenew/TryGet/Release。競合は現行大量配信用途候補RedisRealtimeMessageBus.Publish/Drain | [RedisRealtime.cs:403](../../backend/gateway/GatewayServer/RedisRealtime.cs:403)のowner Lua/fence、[同419](../../backend/gateway/GatewayServer/RedisRealtime.cs:419)のAcquire、[同425](../../backend/gateway/GatewayServer/RedisRealtime.cs:425)のRenew、[同205](../../backend/gateway/GatewayServer/RedisRealtime.cs:205)のchat bus、[同229](../../backend/gateway/GatewayServer/RedisRealtime.cs:229)のPublish、[RedisRealtimeIntegrationTests.cs:353](../../backend/gateway/GatewayServer.Tests/RedisRealtimeIntegrationTests.cs:353)の複数multiplexer/prefix隔離 | chat/pubsubが実採用されていることは別台帳で確認。未採用ならghost等採用済み大量配送へfixture版を改版。単純Redis PINGを権威probeにしない。直store試験は実Gateway/Zoneゲーム継続とは別scope |

M01の最小storage injection案は `AdminWorldStore.TrySave`のI/O直前でfixture専用の250ms delay（5秒ごとに1保存、遅延なし対照は同じ保存要求に0ms）。Zone応答待ちだけを遅らせるとGateway同期I/O stallを再現しない。fixture所有のstore interface/decoratorを注入する最小test seamを次工程で追加する案で、環境変数による本番隠しfaultは追加しない。改善案は同じI/Oを有限workerへ渡し、request/save版/期待revision/nonceを固定してloopへ完了を返す。データ量・遅延・管理要求率を前後で変えない。

M02は異なる主体へのsocial読取でglobal running/pool競合を主評価し、同一actorの読取/書込競合は別vectorにする。per-user順序lockの除去を隔離改善としない。[UserCommandDispatcher.cs:7](../../backend/gateway/ProgressServer/UserCommandDispatcher.cs:7)には全体pending=1024/running=128、per-user=ProgressOptions.QueueCapacity(8)、queue timeout=3秒があり、optionsで変更できる。これは有限countの事実で、機能別byte予算/lock/pool待機計測/実行期限の成立証明ではない。特にaction開始後はcaller tokenをそのまま渡す [同66](../../backend/gateway/ProgressServer/UserCommandDispatcher.cs:66)。

M04は同一Redis node/版/ACL/キー形状/接続数で、競合なし/ありをまず測る。初回改善候補は用途別multiplexerと有限送信/受信枠であり、Redis server CPU/command実行の共通競合は残る。干渉がserver側に残り改善未実証なら合格にしない。別Redis process案を試す場合は別構成ID、同じhost予算とデータ/traceを固定して比較し、単一hostの物理HAと呼ばない。

## 2 隔離構成案と起動前の固定

fixture runner専用ディレクトリ・synthetic user・run固有prefix、動的loopback port、runごと生成する資格を使う。接続許可はrunnerが作成し所有を確認したtest container/processだけ。手元の既存DBやRedis接続文字列を環境から自動継承しない。資格生値をmanifest/ログに保存せず非秘密credential IDを記録する。既存outputs/Unity clone/dirty worktreeをfixture領域へ移動しない。

既存 [PostgresClusterFixture.cs:16](../../backend/gateway/ProgressServer.Tests/PostgresClusterFixture.cs:16)はpostgres:16-alpine、[RedisRealtimeIntegrationTests.cs:37](../../backend/gateway/GatewayServer.Tests/RedisRealtimeIntegrationTests.cs:37)はredis:7-alpine。専用fixture候補はpostgres:16-alpineとredis:7.4-alpine。別担当の [runtime-observation.json](../../outputs/service-separation-w0-preflight-20261011/runtime-observation.json)で観測したdaemon image IDをmanifestへ固定し、専用containerへ同じIDを使用する。RepoDigest、platform/loaded variant、現在のcache存在、DB/Redis設定一致は未確認。観測した運用containerをfixtureとして再利用せず、タグを再pullして置換しない。既存7-alpine Redis testと同版の成功とは扱わない。本書作成ではpull/startしない。

**既存Postgres fixtureを運用接続へ向けない。** [PostgresClusterFixture.cs:27](../../backend/gateway/ProgressServer.Tests/PostgresClusterFixture.cs:27)は同クラスの各test前にcontainer内の全非template DBをDROP WITH FORCE/再作成する（`:49`）。専用所有containerをrun単位で用意し、同一containerで対照/改善のparallel runをしない。owner token/container IDを確認するguardなしでは実行不可。cleanup前にreceipt/unknown証跡を確保し、所有pathの絶対範囲を再確認する。単にprefixがあることは共有DBの破壊操作を安全にしない。

**Docker不在を成功にしない。** [RedisRealtimeIntegrationTests.cs:74](../../backend/gateway/GatewayServer.Tests/RedisRealtimeIntegrationTests.cs:74)のMemberDataはDocker不在時にケースがゼロになる。新runnerは予定ケース数をmanifestから取り、case=0なら`not_run/docker_unavailable`と明示する。既存test summaryがgreenでも実Redis試験成功としない。

source/build/config/schema/catalog/probe/trace/data snapshot hash、container digest、DB/Redis設定、process数/接続数、CPU/power/host resource、入口認可の受理版、台帳の対象採用行、warmup/窓/seed/実行順/上限/停止をmanifestへ記録する。buildを既存artifactから使うなら消費source hashとの対応を証明し、一致しなければcode参照だけで実対象を確定しない。

## 3 データ・到着trace・oracleの固定案

| 項目 | ローカルcalibration用固定案 | oracle/限界 |
|---|---|---|
| actor/data | normal 8 synthetic actors、social 8別actors、owner 8 synthetic sessions、admin 1、gameplay 2 clients。friend pair最大16、world snapshot最大64KiB/1world | 実人数/CCUではない。warmupと評価は別operation ID集合。正本query/receiptを用いてinitial/final state一致を取る |
| normal save probe | actorごと1 command/秒（全体8/秒）、予定時刻を固定。seed catalogの単価/slotを確認したBuy/Sell交互、初期資産と期待収支を固定 | mutation上限2/秒・burst4 [ProgressOptions.cs:16](../../backend/gateway/ProgressServer/ProgressOptions.cs:16)の範囲内。業務成功を妨げるcatalog/seedなら開始不可。wallet/inventory/revision/normal_command_resultでreceiptと収支照合 |
| sequence/unknown | 各actorのCommandEpoch/Sequence/ExpectedRevisionを固定、同actor同時未確定最大1。応答不明では同ID/hashの照会・再送のみ、次の異入力を止める | 止めた予定要求は`scheduled_not_dispatched_blocked_by_unknown`として計数し、負荷を減らして合格にしない。状態依存で成立しないtraceはfixture不成立 |
| gameplay relay probe | 128-byte匿名sequence payload、2 clientsに各10/秒。FakeZone送信→Gateway→client受信のStopwatch elapsed、1秒deadline | clientがACKした時刻があれば送受双方向probeを別系列へ。現在のTargetedPayloadは片方向。ゲーム実移動/戦闘のE2Eではない |
| ownership probe | 8 sessions、各1 renew/秒、lease候補10秒、client-side monotonic latency。初期acquire、定期TryGet、終端release | 同一owner/fence更新・TTL・別owner拒否をoracleに。故障vectorでは別owner acquire後旧fence renew拒否。10秒は本番lease変更値ではない |
| M01 fault trace | 5秒ごとにSaveWorld、同じ64KiB snapshot、無干渉0ms。校正delayは50/100/250/500msの4段階 | 成立した最も低いdelayを評価前に固定（初期250ms診断例を含む）。durable save ID/revision/文書hash/build入力とlive revisionを分ける。enqueueは保存完了ではない。管理結果不明を成功にしない |
| M02 interference | 16/32/64/128 reads/秒、1秒burst/5秒、4段階calibration上限。別actor + 同actorvectorを分離 | arrival/Busy/DB pool/dispatcher/lockとnormal probeを併記。calibrationで成立した**最も低い**競合段階を独立評価traceに固定。128でも干渉なしならfixture不成立、無制限増量しない |
| M04 interference | 1KiB chat envelope、32/64/128/256 publish/秒、1秒burst/5秒、2 subscribers、prefix隔離 | message sequence/delivery count/drop/receiver queued bytes + owner probe。subscriber queueは既存 [RedisRealtime.cs:212](../../backend/gateway/GatewayServer/RedisRealtime.cs:212)がConcurrentQueueで上限なし。sender制限だけで受信実装の有限性合格にしない |

normal receiptは [NormalProgressService.cs:421](../../backend/gateway/ProgressServer/NormalProgressService.cs:421)の保存結果読取、`:439`のExpectedProgressRevision、`:535`の保存を基準にする。重複command後receipt件数・資産収支が1回分、入力hash変更は拒否、古いconsumer/ownerを使った更新0を確認する。SQL oracleはfixture所有DBだけへ実行し、業務TXの観測前後を識別する。timeoutをrollback扱いせず、有限drain後同一操作IDの結果照合が不可能ならunknownとして失敗/未判定を残す。

同一source/保存経路で成立した共通normal probeはM02と後続M04 Gateway統合で共有する。M01 Legacy最小calibrationとM04直Redis calibrationは経路が異なるため、同じprobeを満たしたように比較しない。M01のP0正式な最小実証へはnormal Gateway構成を追加し共通probeを使うか、別scenarioの適用範囲を設計/レビューで受理する。構成変更なら基準線を取り直す。

## 4 有限上限の具体案

これらはmanifestに必須入力する**fixture実行の停止予算**で、対象実装の製品上限を保証しない。未入力/host空き不十分なら開始不可。既存defaultsを勝手に本番変更しない。

| scope | 候補値/根拠 | 凍結と停止 |
|---|---|---|
| runner producer/inflight | 全体32 concurrent、各actor未確定1、normal/social/owner lane pending128、request合計512KiB（payload+envelopeで4KiB ×128）、sample最大100,000/run、sample buffer32MiB。admin/Zone snapshot laneは別にsnapshot64KiB+envelope4KiB=68KiB/request、全体256KiBで制限 | 4KiB上限をadmin snapshotへ適用しない。admin laneもrunner全体32 concurrentへ算入し、count/byte両上限の先着側で拒否。request/response/sample/その他保持memoryをaccountし、超過時新規dispatch停止。既存sample Listに無限追記しない |
| M01 worker案 | concurrency1、waiting4、snapshot/request合計256KiB、queue wait1秒、action deadline3秒 | 05最小fixtureのworker1/待機4を具体化。count/byteどちらかでBusy。非cancelableI/Oの強制終了保証は別問題で、deadlineだけでworker解放済みとしない |
| M02校正scope | UserCommandDispatcher options: tracked32/global pending32/running4/per-user8/queue timeout3秒。HTTP clients: normal running4/queue8/queue1秒/request3秒、social running4/queue8 | options/constructorで設定可能な範囲 [NormalProgressClient.cs:44](../../backend/gateway/GatewayServer/NormalProgressClient.cs:44)、[FriendProgressClient.cs:24](../../backend/gateway/GatewayServer/FriendProgressClient.cs:24)。本HTTPアプリへのoptions注入は未追加。原defaults環境は別scenario |
| M02機能予算改善案 | 全体running4を前後共通にし、social最大2・important予約2、queue合計32/bytes128KiB、同actor順序共通 | 4→8へ単純増枠して隔離改善と言わない。DB pool総数/別用途予約も合計一定。exec timeoutとDB command timeoutも固定。Byte accounting/分配実装は不足 |
| M04用途予算改善案 | pub/sub各pending128/bytes128KiB、ローカル診断overflowはreject、owner枠inflight8/queue16/bytes64KiB | payload1KiBだけでなくenvelope/queue overheadを別測定。製品drop policyは別判断を要するため、test-only bounded receiverで校正し製品合格にしない |
| retries/retain | 基準線はretry0。故障vector同一IDのみ追加最大3試行、backoff0.5/1/2秒、operation照合deadline10秒、unknown保持最大128/512KiB/60秒 | retryがofferedに加算される。新IDによるやり直しなし。60秒経過は資産消失/自動再開の根拠ではない |
| runtime wall clock | 評価warmup30秒/観測120秒/drain30秒、run timeout210秒。calibrationもwarmup30秒/観測120秒/drain30秒、run timeout210秒。calibration1fixture最大270分、評価1fixture最大90分 | warmup未安定でも自動延長しない。別版manifestで再計画。deadline時unknown/資源/部分結果を保存 |
| CPU/RSS | 順次process実行、processごとのCPU time/RSSを1秒採取。合計RSS budget=min(4GiB,起動前available memory×25%)、runner単体512MiB | これはhost保護候補で実容量ではない。最低必要RSSは空負荷setup校正で測りbudget内に収まらなければ開始不可。CPUはprocess total CPU seconds/経過秒/割当coreで率化、100%継続10秒をsaturation理由として停止候補 |
| disk/network | owned fixture全体2GiB、artifact128MiB/run、logs16MiB/process、起動時必要free=max(5GiB,予定fixture disk×2)。network dispatch16MiB/秒上限 | snapshot/DB/WAL/container書込が含まれる。run前後disk bytesと最大値を採取、上限超過停止。host共有全域を削除しない |
| series/observability | 固定feature/outcome/mode/category列挙、最大256 metric series、resource sample1秒、queue/dispatch span全要求 | 生user/session/operation ID/秘密をラベルにしない。arrival欠測0、receipt照合欠測0を候補gate。収集不能を0と記録しない |

CPU/RSS/disk値は観測能力と空き資源に合わせてmanifestへ数値を書き込むpreflight手順で、評価途中で緩めない。hostの資源が足りなければ候補予算を受理した別環境へ移す。短時間checkで本番CPU上限や容量を確定しない。

静穏gate候補を固定する: run前30秒の非fixture host-normalized CPUのp95<=20%、各pairの非fixture平均CPU差<=5pp。CPUはlogical core数で正規化し、process/WSL/containerをfixture/非fixtureへ帰属できない場合invalid。全host CPUの減少をfixture改善へ帰属しない。RSS budgetは実行前available memoryの25%と4GiBの小さい方を数値へ凍結、実行開始にはavailable memory>=凍結budget×4、窓内低下がbudget以上またはavailable<budget×3ならinvalid。別担当preflight時点budget1,298,769,920bytesは参考で再測定必須。静穏が取れなければ既存サービス/Editorを無断停止せず専用環境を選ぶ。DB接続総pool4/接続獲得timeout2秒/command timeout3秒、social HTTPのfixture外側deadline3秒、送受payload以外response同時保持32MiBも固定案とする。

## 5 統計法・反復・事前凍結の具体案

ローカル候補として次の方法を**校正開始前に固定**し、評価対象の改善版を測る前に最終manifestを設計/独立レビューが受理する。

1. quantileはnearest-rank `x[ceil(p*n)-1]`、p95をprimary、p99を補助。標本数とtail標本数を出す。p99標本が1,000未満ならp99性能判定はしない。normal 8/sec×120秒=960予定のためこの窓でp99合格を宣言せず、p95/受付/receiptを主指標にする。gameplayは2,400予定で別系列。
2. calibration: unchanged版のsham A/A pairを6組、競合なし/ありpairを各競合段階6組（4段階）。seed42、同trace/dataをpair、順序AB/BA交互。warmup30秒、観測120秒、drain30秒、run timeout210秒。runが独立単位で、packetを独立反復にしない。cold start/schema/data準備は窓外、同一snapshotで復元。12 sham runsの観測結果は最終改善評価へ混ぜない。校正12 sham +48 interference +6 overhead =66runs/fixture、66×210秒=231分、setup/snapshot/集計余裕39分を含めhard cap270分。校正と評価で同じ窓を使用し、6pair/levelでもprecisionを保証せずCI条件が未成立なら不成立。評価20runs×210秒=70分、余裕20分でhard cap90分。
3. 工学的診断目標として**改善最小幅`delta_min=5%`、遅延回帰上限`R_latency=5%`を本案で固定**する。5%は本番SLO・実測改善値ではなく、小さい揺らぎを改善と呼ばないための診断識別幅である。timer粒度をsetupで測り、A/Aのprimary p95相対差絶対値の95percentileを`J`（再現noise）として算出する。**`J>2.5%`、またはtimer_resolution/primary基準値>0.5%ならfixture invalid**とし、noiseに合わせて5%を拡大/縮小しない。改善目標は少なくともnoiseの2倍、timer粒度の10倍で識別する。独立レビューの設計受理後も、この値は改善測定中/測定後に変更しない。精度不足は計測/環境を直して基準線から再取得する。
4. 受付率の回帰上限は候補として1 percentage point、E2E/入口双方に適用。各pairの差を評価し、Busy/timeout/unconfirmedを分母から削らない。副作用/receipt/fencing不変条件は許容0。未dispatch予定要求も別率を併記し、重要probeが予定traceを送れない場合の合格不可を事前固定する。
5. 改善評価は10 paired runs（前後各10）、AB/BAをseedで固定。paired bootstrap 10,000 resamples/seed42で**run pair**を復元抽出。primary `d=(L_before-L_after)/L_before`の片側95%下限が固定`delta_min=5%`より大きいこと、対照競合`d_interference=(L_burst-L_no_burst)/L_no_burst`の下限も固定5%より大きいことを要求する。干渉なし/同等/CIが0跨ぎは隔離成功にしない。重要normal/ownership/gameplayのdispatch不足は予定数の1%を超えたらfixture invalid、arrival照合・receipt照合の必須欠測は1件でもinvalidとする。この無欠測要求は診断oracleの成立条件で、製品の無故障保証ではない。
6. 各scenarioのprimaryは1つに固定する。校正4levelsからの選択はBonferroni片側alpha=0.05/4=0.0125（98.75%下限）で判定し、最も低い成立levelを選ぶ。評価primaryは片側95%下限。回帰はnormal/gameplay/ownershipの適用対象とE2E/入口受付率をrun前に列挙し、全guardの同時上限をBonferroni alpha=0.05/guard_countで算出、遅延5%/受付1pp以内を要求。後から最良metricだけをprimaryに選ばない。比較不能/欠測/停止runを黙って除外せず全runを表に載せ、invalid runは理由付きで性能判定不能。安全不変条件違反はfail。
7. overheadは計測on/offを同traceで3 pair測定。CPU time/sec、peak RSS、primary p95それぞれについて各pairの`(on-off)/off`が5%以内であることを厳格guardに固定する。3pairすべてで判定し、平均で違反pairを隠さない。off基準がゼロ・帰属不能・欠測ならinvalid。これは工学診断上限で統計的な精度保証ではない。超過なら計測を直して別版の基準線から再開する。測定onの結果を測定off対照と直接性能合格比較しない。

10pair/95%bootstrapは精度を保証しない小規模設計候補。CIが広い場合は未実証とし、runを都合よく追加して合格にしない。追加反復は新しい受理manifestと停止予算、必要な多重判定の扱いを固定する。正式値をユーザーが決める第2段階前は`pass`なし。成立しても対象fixture範囲の`provisional_pass`だけ。

bootstrap内統計量を `arithmetic_mean_of_paired_relative_p95_differences` に固定する。改善はpaired差の算術平均分布の5th percentile下限、回帰はrelative latency increaseの95th percentile上限<=0.05、受付はrate lossの95th percentile上限<=0.01（E2E/入口独立の2guard）とする。補正familyはM01/M02/M04最小scopeでlatency1+acceptance2=3を事前固定し、実際の回帰上限は98.333333th percentile（alpha=0.05/3）を用いる。校正4level下限は1.25th percentile。baselineゼロ、p95標本100未満、予定pair数未達はinvalid。未採用metricを後からguardから削らず、normal共通probeを追加する統合scenarioは事前にfamily_countを改版する。

校正順序は4段階×6pairのquiet/burst干渉対照→最低成立level選択→選択済みburst traceのunchanged A/A 6pair→同じtraceの計測on/off 3pair→評価trace凍結とする。A/Aはquiet traceではなく、評価と同じsource/設定/選択負荷/snapshot/窓でnoiseを測る。全level不成立またはnoise無効なら評価へ進めず、より都合のよいlevelへ変更しない。選択levelは校正開始時の必須入力ではなく、改善評価前に必要な校正出力である。

## 6 次の実装で必要な最小差分（今回未実施）

| ID | 担当候補/追加点 | 最小成功条件 |
|---|---|---|
| FX-I01 | 新規専用fixture runner/manifest validator、所有container/path/endpoint guard、expected-case台帳 | 空ケース/not_run、missing upper bound拒否、hash固定、read-only preflightと起動工程を分離 |
| FX-I02 | E2E TestClusterのnormal Gateway/Progress専用構成を新規adapterで組む。現行Legacyハーネスの変更は別diff | consumed source/build/config一致、canonical schema/catalog/session登録、auth/Zone binding、共通probeの対象経路を固定 |
| FX-I03 | AdminWorldStore test seam + workerで入出力版固定。Gateway control/loopの到着/受付/完了spanを追加 | delay injectionが同期I/O境界に効くことを対照で確認、nonce/revision維持、worker数/bytes/deadline観測 |
| FX-I04 | UserCommandDispatcherにfeature分類/queue wait/running count/bytesを観測、Progress HTTP arrival/accept/terminalを計測 | friend vs normalを区別、同actor順序/receipt維持、全体総予算固定の機能予約/Busyを直接検証 |
| FX-I05 | Redis所有probeとchat runner、queue byte accounting/用途別connection、bounded receiver案 | Lua/fence/TTL oracle、送受countと未配送、owner遅延/queue/RSS、case=0不許可 |
| FX-I06 | oracle reader/unknown reconciliation、anonymized span/resource sample、上記統計集計 | 全offered/arrival/accept/terminal照合、receipt/収支/旧世代拒否、固定seedとrun単位CIを再現可能にする |

既存testsは正しさvectorの種として使い、性能runner内で全suiteを起動しない。Fx-I差分の機能検証と独立レビュー後、受理済み05/06の対象経路・採用台帳・08計測辞書へ対応を追記する。DB/Redis grantやサービス資格をfixtureの便宜のため広げない。

## 7 判定・引渡し

`W0-FIXTURE-EVAL@0.2.0`の利用先はSEP-01/M01、SEP-02/M02、SEP-04/M04とSEP-08第1段階。入口・oracle・上限・trace・warmup・統計アルゴリズム・5%改善/5%遅延回帰/1pp受付回帰・noise/欠測invalid条件を**ローカル診断設計として固定**した。設計受理gateは独立レビューでapprove。受理者・時刻・証跡はmanifestのdesign_reviewと[review.md](review.md)に記録した。実行gateは別に、実配備採用行との照合、normal実Gateway adapter、受信/worker/bytes/arrival計測、scope別05/06受理、校正データのinvalid条件充足が必要。設計受理だけでは実行gate成立とはしない。実fixture/DB/Redis/Gateway/Zone/Client、基準線、性能、復旧、本番はすべて`not_run`。実配備canonical+remoteが別担当に確認されても、その本番processへの故障注入/負荷生成は本fixtureの対象にしない。

後続は本案を受理したmanifest ID/版/hash、利用計画/対象経路、採用台帳版、消費source/build、未実証、停止予算とjudgeを記録する。calibration出力は評価条件の決定入力であり、改善版測定後に閾値を追認する証拠ではない。改版でprimary/trace/上限/失効/正本/構成が変われば影響する基準線と受理を取り直し、旧版の測定を新契約の合格へ移し替えない。

実行gateを分ける。setupは所有path/endpoint/image/source/configと安全隔離確認。calibrationはさらにharness/計測/oracle/限定05・06経路受理を要し、校正データは不要。evaluationだけが校正noise/invalid条件充足、成立level選択、評価trace凍結を追加する。各gateは現在pendingであり「校正データ取得が校正の前提」という循環を作らない。fixture DBへの非fixture runtime接続は0を要求し、台帳/接続観測不能もinvalid。live runtime-observationのDB/Redis ports（今回snapshotの37432/37379）・既存運用container ID・既存listener一覧をdeny snapshotとし、実行前に最新照合してdenyを追加、許可fixtureとの重複を拒否する。現在portを永久固定の安全境界とはしない。
