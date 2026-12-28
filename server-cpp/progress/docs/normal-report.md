# ProgressServer C++ normal 群 検証記録

作業ツリーは CSToCPP。対象は normal_api.cpp が登録する以下の 9 経路。/api/progress/session と /api/progress/command は trade 担当。

| POST 経路（/api/progress/ 以下） | 状態 | 主な一致条件 |
|---|---|---|
| normal/session | 実装・比較一致 | 新規、再登録、所有者交代、セッション・consumer fencing、Proof |
| normal/query | 実装・比較一致 | 正本の snapshot、型破損、修復・再起動、Unicode 順序 |
| normal/command | 実装・比較一致 | アイテム・装備・採集・製作・進行、revision、順序、再送、outbox |
| normal/recorded-command | 実装・比較一致 | 所有者交代後の Gather 照会、未記録、競合 |
| normal/recovered-gather | 実装・比較一致 | 確定済み Gather、配置の一致・不一致、hash |
| events | 実装・比較一致 | 戦闘、訪問、配置状態、EventId 競合、DB 障害からの再送 |
| rewards/kill | 実装・比較一致 | Canonical 保存済み再送、IsolatedProof 新規付与・上限・型 |
| invalidations/read | 実装・比較一致 | 64 件境界、所有者、並行読み出し、cutover |
| invalidations/ack | 実装・比較一致 | 256 件境界、700 行、期限切れ削除、旧 fence、再送 |

## 証跡と再実行

以下は PowerShell で実行。ログ名は実行時に保存した標準出力の識別子。以下の /build は開発コンテナのビルド用ボリュームを指す。比較は毎回独立した試験用 PostgreSQL を使う。通常ビルドと ASan/UBSan は別の出力先を使う。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/progress-normal -G Ninja '-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress'
./server-cpp/tools/dev.ps1 cmake --build /build/progress-normal --target seamless-progress seamless_progress_tests -j2
./server-cpp/tools/dev.ps1 /build/progress-normal/progress/seamless_progress_tests
./server-cpp/tools/dev.ps1 ctest --test-dir /build/progress-normal -R '^Progress' --output-on-failure -j1
./server-cpp/tools/dev.ps1 dotnet test backend/gateway/ProgressServer.Tests/ProgressServer.Tests.csproj --artifacts-path /build/progress-normal-ref --filter 'FullyQualifiedName~PlayerProgressAggregateTests' -v:q
./server-cpp/tools/dev.ps1 dotnet test backend/gateway/ProgressServer.Tests/ProgressServer.Tests.csproj --artifacts-path /build/progress-normal-ref --filter 'FullyQualifiedName~StarterTownGatherOwnershipTests|FullyQualifiedName~NormalProgressCommandHashTests' -v:q
```

列型検査を反映した private・共有ツリーで各20件成功。共有側のログ progress-normal-oid-build.log の末尾は `100% tests passed, 0 tests failed out of 20`、`Total Test time (real) = 0.16 sec`。C# 純粋テストはそれぞれ 5 件・8 件成功。

```powershell
$env:PROGRESS_COMPARE_PREBUILT='1'
$env:PROGRESS_COMPARE_CPP_BUILD='/build/progress-normal'
$env:PROGRESS_COMPARE_REF_BUILD='/build/progress-normal-ref'
$env:PROGRESS_COMPARE_GENERATED_COLUMNS='cases/normal-generated-columns.json'
# 名前は試験の都度 normal 専用の値にする。公開アプリポートは自動割り当て。
$env:PROGRESS_COMPARE_REF_DB_NAME='progress-normal-finalcanonical-ref'
$env:PROGRESS_COMPARE_CPP_DB_NAME='progress-normal-finalcanonical-cpp'
python -u server-cpp/progress/tests/compare/run.py foundation normal-envelope normal-existing normal-replay normal-events normal-flow normal-identities
python -u server-cpp/progress/tests/compare/run.py foundation normal-outbox normal-kill
python -u server-cpp/progress/tests/compare/run.py normal-flow normal-operations normal-identities
python -u server-cpp/progress/tests/compare/run.py normal-flow normal-items normal-identities
python -u server-cpp/progress/tests/compare/run.py normal-existing normal-owners normal-identities
python -u server-cpp/progress/tests/compare/run.py normal-flow normal-capacity normal-identities
python -u server-cpp/progress/tests/compare/run.py normal-flow normal-quest normal-identities
python -u server-cpp/progress/tests/compare/run.py normal-existing normal-replay normal-events normal-event-states normal-identities
python -u server-cpp/progress/tests/compare/run.py normal-media
python -u server-cpp/progress/tests/compare/run.py normal-existing normal-replay normal-events normal-flow normal-corruption normal-identities
```

| ログ progress-normal-*.log | MATCH 行数（SQL と HTTP）| 終了時の表比較 |
|---|---:|---|
| latest |102|43 表一致|
| outbox-latest |43|43 表一致|
| ops |48|43 表一致|
| items |36|43 表一致|
| owners |39|43 表一致|
| cap |32|43 表一致|
| quest |33|43 表一致|
| event-states |56|43 表一致|
| media |36|43 表一致|
| corruption |81|43 表一致|
| p1（IsolatedProof の normal-proof-session）|18|26 表一致|

いずれも末尾は `SIGTERM exit 0` が両実装、続いて `Compared 43 tables` または `Compared 26 tables`。生成 ID・時刻はレスポンスと SQL で対応づけ、格納された JSONB 内の参照値も照合した。

## 整合性

- 購入の outbox 挿入失敗で残高100・revision 0・sequence 0・結果0件。続く購入と4並行再送後は残高90・revision 1・sequence 1・結果1件。
- イベント結果・outbox・進行を同一トランザクションに配置。5並行の再送と別ユーザーからの同一 ID 競合を照合。報酬は8並行の初回付与で結果1件・revision 1・経験値10。別ユーザーでも同じ EventId の advisory lock を待つことを両実装の pg_blocking_pids で確認した。
- assets 24枠満杯時には余分なドロップを作らない。通常コマンドは未配送1024件に達すると資産と sequence を保ち、256件 ACK 後に同じ要求が成功する。順序違い・上限・保存済み拒否の再送も照合した。
- normal-operations は C++→C#→C++ と全 C# を比較し、18個の結果、revision 9、残高93、数量1。normal-outbox の切り替えでは部分 ACK の後から異なる実装で配送を継続した。
- 個々の結果は記載ケースでの観測。クラッシュ・任意スケジュールに対する一般的な保証ではない。

## 共通部分と引き継ぎ

Pool::has_catalog_failure / mark_catalog_invalid は schema failure と別のラッチ。起動・runtime gate と DB 層の型検査・typed_field、player_store の bigint scalar、catalogs と起動時の generation 判定に追加した。normal 各経路の GetInt64 相当は OID 20/21/23 を許容し、scalar long は20、kill_count の scalar int は23を要求する。共有の ensure_current_generation、read_json_body、svc.catalogs.item_catalog を使用。normal command hash は C# 固定値・gameshared 比較を確認した後、gameshared への委譲に置換した。Progress の CMake に gameshared 依存と構成エラーの案内を加え、構成例を更新した。

lifecycle 用の公開関数は normal_recovery.hpp の normal_read_lifecycle_gather と、normal_events.hpp の normal_execute_recovered_event。前者は呼び出し側の transaction とユーザー・permit ロックを要求する。後者は dispatcher 内から呼び、自分で transaction と識別子ロックを取得する。権限を確認するタイミングはヘッダのコメントに記載した。

## 列型・保存結果・相互運用の追加照合

通常の構成・PREBUILT の設定は前掲と同じ。Canonical の追加比較を次で実行した。

```powershell
python -u server-cpp/progress/tests/compare/run.py foundation normal-envelope normal-media normal-existing normal-replay normal-events normal-event-retained normal-flow normal-corruption normal-retained normal-handoff normal-identities
```

progress-normal-finalcanonical.log は 210 MATCH、DIFFER 0、最後に `Compared 43 tables`。保存結果の Player 欠落、他ユーザー、ChangedDomains 逆順、Int32 外の slot、世代の欠落と別の正しい bigint、期限切れ epoch を追加確認した。旧所有者が DB のロックを保持したまま書いた結果を、照会が COMMIT まで待って読んだ。C# で購入→C++ で再送・次の購入→C# で再送し、結果2件・残高80・数量5・revision 2 を両側の SQL で確認した。満杯の装備交換では24枠を維持し、元の剣と弓の StackId を交換先で確認した。

```powershell
$env:PROGRESS_COMPARE_MODE='IsolatedProof'
$env:PROGRESS_COMPARE_REWARD_PROOF='true'
$env:PROGRESS_COMPARE_REF_DB_NAME='progress-normal-finalproof-ref'
$env:PROGRESS_COMPARE_CPP_DB_NAME='progress-normal-finalproof-cpp'
Remove-Item Env:PROGRESS_COMPARE_GENERATED_COLUMNS
python -u server-cpp/progress/tests/compare/run.py normal-proof-kill
```

progress-normal-proof-oid.log は 54 MATCH、DIFFER 0、`SIGTERM exit 0` が両実装、`Compared 26 tables`。この fixture の UUID と作成時刻は固定して生値を比較する。先に Canonical の生成値対応表を使った実行では HTTP は一致し、対応表への未登録が2件出た。生値比較で26表の一致を再確認した。root.session_epoch の smallint/int4 を許容し、数値を格納した text は拒否すること、修復しても異常が残ること、kill_count scalar の異常を照合した。保存結果破損、他ユーザーへの差し替え、status 行欠落、非既定クラス、波括弧つき大文字 GUID 再送も両側で一致した。

購入の監査は試験コンテナの docker logs を採取した。両側とも4並行再送と挿入失敗を含む購入に Inventory.ItemAcquired は1件。playerId=normal-flow、operationId=1:1、trigger=normal_command、progressRevision=1、potion_small の definitionVersion=1・quantity=1 が一致した。イベント固有 ID、時刻、サーバーインスタンス ID は各実装の実値。比較基盤は Postgres commands/bytes/duration と save_failures の存在を検査する。通信量や処理時間の数値の一致は判定対象外。

撃破で実際にドロップが出る要求でも、各実装の監査ログに Inventory.ItemAcquired が1件残った。再送時の追加は0件。trigger=server_event、operationId=c74c5b5b-28dd-48a8-8bc2-bea827c075ea、sequence=99、revision=2、slime_jelly、definitionVersion=1、quantity=1 が一致した。証跡は progress-normal-event-audit-{cpp,ref}.log。

## 報酬境界の独立比較

IsolatedProof の設定のまま `python -u server-cpp/progress/tests/compare/run.py normal-proof-width` を実行。progress-normal-width-compare.log は5件一致、末尾は `Compared 26 tables`。bigint で読めても Int32 を超えるレベルでは報酬・結果を保存せず、修復後の同じ要求で経験値12を一度だけ付与した。

Canonical の経験値0の試験は、両側が同じ専用カタログを読む。リポジトリの reward-catalog.json は変更していない。次の PowerShell で出力先に準備できる。

```powershell
$reward = Get-Content backend/gateway/ProgressServer/reward-catalog.json -Raw | ConvertFrom-Json
($reward.rewards | Where-Object enemyId -eq enemy01).experience = 0
$data = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($reward | ConvertTo-Json -Depth 6 -Compress)))
./server-cpp/tools/dev.ps1 bash -c "echo $data | base64 -d > /build/progress-normal/normal-zero-reward.json"
python -u server-cpp/progress/tests/compare/run.py normal-zero-reward normal-identities
```

Canonical の環境変数は前掲と同じ。試験ファイルの SHA-256 は a31f74b928c412d1892667c4f4db2f2f7d13d2cf5372b2665f2037727ba2537d。progress-normal-zero.log は13件一致、末尾は `Compared 43 tables`。経験値0・撃破1・アイテム1・revision 1 で、再送による二重付与はなかった。

## HTTP と DB の符号化

9経路が DTO の読取りに共通バインダー、本文付き応答に aspnet_json_reply を使用する。イベントの識別用ハッシュだけは C# の手動シリアライズと同じ既存の符号化を使用する。normal-binding の55件は、重複プロパティの先の不正値・大小文字・引用符つき数値・符号・入れ子を照合した。normal-media の36件は Content-Type 無し、text/plain、+json、不正 charset を各経路で照合した。

normal-unicode は「月の旅人🌙」で登録、採集、交代、保存結果の再送、回復、報酬イベント、通知の読み取り・ACKまでを実行した。通知種別「採集🌙」と不正な報酬イベント ID「月🌙」を含む応答もバイト比較に一致した。採集結果の INSERT 失敗では、revision・sequence・採集 cooldown・図鑑・結果表・所持合計を SQL で確認し、同じ要求を修復後に適用した。

共有ツリーの最終通常ビルドは `cmake --build /build/progress-normal --target seamless-progress seamless_progress_tests -j2`、`ctest --test-dir /build/progress-normal -R "^Progress" --output-on-failure -j1`。progress-normal-encoding-shared.log にコンパイラ警告・エラーはなく、末尾は `100% tests passed, 0 tests failed out of 27`、`Total Test time (real) = 0.26 sec`。

一度、生成値の対応付けを使う総合比較に旧形式の保存済み報酬（normal-kill）を含めた。progress-normal-encoding-compare.log の305件の HTTP・SQL ステップは一致したが、43表目までの正規化で `DIFFER unmapped trade_proof.reward_event_result 'Player'` が1件出た。旧形式の行には Player キーが存在せず、イベント形式の `payload.Player.Inventory.*.StackId` を辿れない。旧形式の生値の一致は、前掲 outbox-latest の43表で確認している。

最終の Canonical 比較は次の要求列で再実行した。基盤8件・normal の全9経路・二種類のイベント INSERT 障害を含む。progress-normal-unified.log は301 MATCH、DIFFER 0、末尾の検査結果は両側とも `SIGTERM exit 0`、`Compared 43 tables`。ASan/UBSan の最終ビルド・試験も成功した。

```powershell
python -u server-cpp/progress/tests/compare/run.py foundation normal-envelope normal-binding normal-media normal-existing normal-replay normal-events normal-event-retained normal-event-drop normal-flow normal-corruption normal-retained normal-handoff normal-unicode normal-identities
./server-cpp/tools/dev.ps1 bash -c 'set -e; cmake -S server-cpp -B /build/progress-normal/asan -G Ninja "-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress" -DSEAMLESS_SANITIZE=ON; cmake --build /build/progress-normal/asan --target seamless_progress_tests -j2; ctest --test-dir /build/progress-normal/asan -R "^Progress" --output-on-failure -j1'
```

progress-normal-sanitizers.log の末尾は `100% tests passed, 0 tests failed out of 27`、`Total Test time (real) = 1.79 sec`。両サニタイザからの診断はなかった。再開時の HEAD は c186195a。担当パスの git status と git diff は空だった。

AdventureTrailCanonicalPostgresTests の2例も移植した。normal-trail は受注してから採集・製作・装備するユーザーと、装備を終えてから受注するユーザーの両方で、四つの目標値 [3,2,1,1] と進行を照合した。前者は報酬確定前の INSERT 失敗で XP と quest が巻き戻ること、再送後に50 XP を得て後続の守護者クエストを受注できることも照合した。比較用 quest ファイルは C# テスト内の Quests() の raw string をそのまま使う。

```powershell
$s = Get-Content backend/gateway/ProgressServer.Tests/AdventureTrailCanonicalPostgresTests.cs -Raw -Encoding UTF8
$q = [regex]::Match($s,'(?s)private static QuestCatalog Quests\(\).*?const string json = """\s*(\{.*?\})\s*""";').Groups[1].Value
$data = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($q))
./server-cpp/tools/dev.ps1 bash -c "echo $data | base64 -d > /build/progress-normal/normal-trail-quests.json"
python -u server-cpp/progress/tests/compare/run.py normal-trail normal-identities
```

progress-normal-trail.log は50 MATCH、DIFFER 0、末尾は両側が `SIGTERM exit 0`、`Compared 43 tables`。最後に docker ps で normal 用アプリと PostgreSQL が終了していることを確認した。

検証範囲の境界として、C# のサービスを直接呼んでキュー待機中の引数 DTO を呼び出し元が書き換える QueuedRequestsUseFrozenValidatedInput は HTTP 要求列で同じ操作ができない。正常な固定入力と同時要求は比較済み。C# の全 DB xUnit メソッド個別との対応、SQL テキストと監査・metrics 全出力の逐語一致を機械的に認定していない。SQL バッチ・パラメータは libpq 形式で実行しており、表とトランザクションの観測は前掲のケースによる。

## DB テストクラス別の対応

件数の単位は C# のテストメソッド。Theory の入力行、並行リクエストの本数、InitializeAsync・DisposeAsync は数えない。「要求列」は、該当メソッドの主要な業務条件を HTTP と試験用 SQL で照合した数。全アサーションや障害注入手順の一致を意味しない。複数のクラスに同じ条件がある場合は同じ要求列を参照する。「対象外」には直接呼出し専用、他群の責務、固有の条件を個別に比較していない事例を含む。

| C# DB テストクラス | 要求列 | 対象外 | 主な要求列と対象外の理由 |
|---|---:|---:|---|
| NormalProgressServicePostgresTests | 14 | 1 | items、retained、corruption、handoff、replay、unicode。runtime gate 障害時に RecordedGather の NotRecorded を返さない専用の組合せは個別比較外。 |
| NormalProgressCorrectionsPostgresTests | 11 | 6 | operations、items、unicode、trail、owners、retained、handoff、corruption。専用 dispatcher の待ち行列占有、独立した2個の dispatcher での Gather、起動時の catalog mismatch の各入力、報酬前の既存資産破損の各入力、trade 完了時の過剰スタック、報酬→normal→trade メタデータの一連の確認を除く。 |
| NormalProgressStage3PostgresTests | 4 | 1 | operations、quest、trail。正規インポート失敗時の session/query の組合せはインポーター・起動判定の条件。 |
| AdventureTrailCanonicalPostgresTests | 2 | 0 | trail。受注前後の双方で採集・製作・装備後の目標値を SQL で照合。 |
| StarterTownStage4PostgresTests | 2 | 3 | replay、unicode、events で採集結果の再送・入力競合、撃破経験値の一回付与を照合。町固有の herb 目標、別所有者の同一ノード cooldown、町固有の所有者判定を DB で個別には比較していない。所有者判定は C# と C++ の単体テストでも実行。 |
| ServerEventPostgresTests | 15 | 5 | events、event-retained、event-states、event-drop、unicode、zero-reward。イベント専用の満杯在庫で図鑑が増えないこと、旧 proof から Canonical への転用、cutover 中の新規と保存済み再送の組合せ、インポーターの未確定ロックとの競合、待機中の DTO 書換えを除く。 |
| KillRewardServicePostgresTests | 11 | 4 | kill、proof-kill、proof-width。改行を組み合わせた旧ハッシュ衝突入力、superseded worker の readiness と破棄済みデータソースの readiness、trade から報酬行を観測する統合を除く。別ユーザーで同じ EventId、旧 session、破損後の拒否は比較済み。 |
| ProgressInvalidationPostgresTests | 6 | 1 | flow、outbox、capacity、owners。stale generation による read と ack の両方の専用ケースは個別比較外。旧 consumer による read と ack、normal/query の stale generation は比較済み。 |
| ProgressConsumerV2PostgresTests | 5 | 9 | owners、replay、existing。所有 tuple、read/ack、保存結果、epoch overflow、high-water を照合。対象外は placement の cancel・orphan-close が4件、trade 登録が1件、新 auth/open placement、recovery hint、legacy null auth 衝突、同 token 拒否と新 auth rollback を組み合わせたケースが各1件。 |
| ItemAcquisitionAuditTests | 1 | 1 | flow と購入時の両実装の stdout。失敗する stdout sink の注入を除く。DB を使わない PositiveChanges のテストは母数外。 |
| ServerEventItemAuditTests | 3 | 1 | event-drop、events のログ・SQL で付与と再送、revision 上限、commit 失敗を照合。満杯・拒否・訪問の全パターンの監査出力を個別には採取していない。DB を使わない CommittedDropAcquisition の直接試験は母数外。 |
| StackIdentityPostgresTests | 1 | 2 | items、handoff の装備移動で同じ StackId の保存を確認。生 SQL の重複 INSERT と独立した2接続による同じ StackId の COMMIT は DB 制約の直接試験。 |

横断する基盤クラスも別計上した。他群の経路だけを呼ぶクラス、schema migration のプロセス試験、純粋な hash・カタログ試験は上記の DB テスト母数には含まない。

| 横断クラス | 要求列 | 対象外 | 境界 |
|---|---:|---:|---|
| ProgressRuntimeHttpTests | 1 | 0 | Canonical と IsolatedProof のイベント・報酬経路の外部挙動。起動条件は比較基盤の preflight でも確認。 |
| ProgressCutoverReadinessTests | 1 | 6 | outbox で未完了操作中の拒否を比較。欠落表・行、proof v2 全フィールド拒否、importer ロックと batch、cutover/replay の3種はこの群で個別照合していない。 |
| ProgressCanonicalStartupTests | 1 | 5 | 比較基盤の missing schema 起動試験。世代を進めない無修復、exclusive cutover、reserved target、定義修復後の latch、DB の一時停止は起動基盤の専用試験。 |

### インプロセス専用の操作と代替確認

- `ServerEventPostgresTests.QueuedRequestsUseFrozenValidatedInput` は、dispatcher を保持し、呼び出し済みの reward または event DTO のプロパティを呼び出し元が書き換える。HTTP では送信済み本文のサーバー内オブジェクトへの参照を持てない。normal_event.cpp と normal_kill.cpp で、ハンドラが受信済み本文を自身の DTO に変換し、同期の UserCommandDispatcher::run が完了するまで値を所有することを確認した。events と proof-kill では取得済み本文を並行投入し、保存された ID・付与回数・revision を照合した。
- `NormalProgressCorrectionsPostgresTests.QueriesAndRegistrationShareTheBoundedUserQueue` は、テストコールバックを dispatcher に直接入れて内部キューを占有する。existing と owners で同じユーザーの並行照会と登録による fencing を確認し、各ハンドラの dispatcher 呼出しを確認した。占有した内部キューの長さは HTTP に露出しない。
- `NormalProgressCorrectionsPostgresTests.ConcurrentGatherReplayCommitsOneDropAndCooldown` は同じ DB に対して異なる dispatcher のサービスを2個生成する。比較基盤では各 DB の稼働サーバーは1個。replay の別 DB 接続が保持したユーザーロックを読取りが待つケース、unicode の採集 rollback・再送、flow の4並行再送で、各トランザクションの確定結果を照合した。
- `KillRewardServicePostgresTests.ReadinessReturns503WhenItsDataSourceIsUnavailable` は破棄済みの ProgressDatabase を readiness 関数に渡す。HTTP にはその参照を渡せない。基盤の startup failure と normal の世代・schema 異常後の拒否を確認した。
- `ItemAcquisitionAuditTests.StdoutSinkFailureDoesNotFailCommittedTransaction` は IOException を送出するテスト用 sink をコンストラクタに渡す。サービス起動時にこの sink を注入する HTTP 操作はない。購入・イベントの正常 commit と再送時の実 stdout、および INSERT 失敗時の transaction rollback を確認した。sink 自体の例外は注入していない。

## 独立レビュー指摘2 — 訪問目標の必要回数

**直した。** GatewayServer/QuestCatalog.cs は VisitZone の必要回数を読み込み時に1に固定し、Kill・Gather・Craft・Equip は指定された正の Int32 を保持する。修正前の Progress C++ は指紋にだけ1を書き、クエストの受注・イベントによる進行・保存状態の検査にはカタログの生値を渡していた。付属の訪問目標は必要回数1のため、付属カタログの指紋試験だけでは検出できなかった。

カタログ読み込み時に gameshared の QuestCatalog パーサーの確定済み目標定義を取り込み、進行・保存状態の検査・指紋が同じ kind、targetId、requiredCount、description を参照するようにした。他の4種でも入力の大小文字を吸収して小文字の種別を進行処理へ渡す。説明が空白の場合の targetId へのフォールバックも共有パーサーの値を使う。単体試験では訪問目標の -1・0・1・2 がすべて1となり、他4種は2を保持して0を拒否すること、既存の C# 指紋が維持されることを確認した。

比較ケース `normal-visit-count` は、必要回数2の訪問クエストを両実装で個別に登録・受注し、対象ゾーンへの初回訪問後に SQL で各ユーザーの保存行が1件、status=2、objective_count=1 であることを検査する。C# が書いた DB を C++ が再読込・報酬確定する方向と、その逆で status=3・経験値10を確認した。全 C# の基準側と比較側は26ステップ一致、末尾は両側とも `SIGTERM exit 0`、`Compared 43 tables`。比較は反映前の写しの実行ファイルで行った。

```powershell
./server-cpp/tools/dev.ps1 cp server-cpp/progress/tests/compare/fixtures/normal-visit-catalog.json /build/progress-normal/normal-visit-catalog.json
$env:PROGRESS_COMPARE_PREBUILT='1'
$env:PROGRESS_COMPARE_CPP_BUILD='/build/progress-normal/work/build'
$env:PROGRESS_COMPARE_REF_BUILD='/build/progress-normal-ref'
$env:PROGRESS_COMPARE_GENERATED_COLUMNS='cases/normal-generated-columns.json'
$env:PROGRESS_COMPARE_REF_DB_NAME='progress-normal-review2-ref'
$env:PROGRESS_COMPARE_CPP_DB_NAME='progress-normal-review2-cpp'
python -u server-cpp/progress/tests/compare/run.py normal-visit-count normal-identities
```

共有ツリーで `cmake --build /build/progress-normal --target seamless-progress seamless_progress_tests -j2` が警告なくリンクまで成功した。`ctest --test-dir /build/progress-normal -R "^Progress" --output-on-failure -j1` は30件中29件成功、専用DBの接続設定が必要な ProgressTrafficMetrics の1件が skip。その1件だけを使い捨て PostgreSQL 16 で再実行した。最初は libpq 形式の接続文字列を渡して接続に失敗し、Pool が受け付ける Npgsql 形式に直すと `100% tests passed, 0 tests failed out of 1`。全30件の成功を確認し、試験用DBを終了した。

