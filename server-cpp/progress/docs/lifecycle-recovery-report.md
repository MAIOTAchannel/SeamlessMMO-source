# ProgressServer ライフサイクル回復の検証記録

対象は server-cpp/progress の lifecycle-recovery 15 経路。比較はローカルの PostgreSQL 16 を要求列ごとに2個作成し、C# と C++ の HTTP ステータス、生の JSON 本文、主要ヘッダーと、処理終了後の43表を照合した。比較基盤の既定の移行・カットオーバー時刻3列を使用した。lifecycle 用の生成値設定は列を除外せず、行に対応づけて照合する。元の consumer、claim、completion、結果行、revision、残高、タイムスタンプの不変条件は SQL fixture でも検査した。

## 実行環境とコマンド

PowerShell から server-cpp/tools/dev.ps1 を使用した。通常ビルドの出力は /build/progress-lifecycle、C# の出力は /build/progress-lifecycle-ref。共有ツリーには、/build/progress-lifecycle/work/server-cpp の写しでリンク・単体検証を終えた差分を、元ファイルのハッシュ照合後に反映した。

~~~powershell
./server-cpp/tools/dev.ps1 cmake --build /build/progress-lifecycle --target seamless-progress seamless_progress_tests -j2
./server-cpp/tools/dev.ps1 ctest --test-dir /build/progress-lifecycle/progress -j2 --output-on-failure
$env:PROGRESS_COMPARE_CPP_BUILD='/build/progress-lifecycle'
$env:PROGRESS_COMPARE_REF_BUILD='/build/progress-lifecycle-ref'
$env:PROGRESS_COMPARE_PREBUILT='1'
$env:PROGRESS_COMPARE_REF_DB_NAME='progress-ref-lifecycle-suite'
$env:PROGRESS_COMPARE_CPP_DB_NAME='progress-cpp-lifecycle-suite'
$env:PROGRESS_COMPARE_GENERATED_COLUMNS='cases/lifecycle_recovery_generated_columns.json'
python server-cpp/progress/tests/compare/run.py lifecycle_recovery_lookup_gate
~~~

DTO 移行後の共有ビルドの末尾は「[85/85] Linking CXX executable progress/seamless-progress」、通常単体テストは「100% tests passed, 0 tests failed out of 23」「Total Test time (real) = 0.15 sec」。専用の2単体テストは UTF-16 のキー長・前後の空白と署名を調べる。署名の期待値は C# が返した署名で固定した。DLL と同じ実装でエンコードした C# 権限レコードを正常系の要求列に含めた。

入力の一括比較では生成列環境変数を空にして次を実行した。結果は179件 MATCH、終了0、末尾「Compared 43 tables」。+2、先行値の型が不正な重複、入れ子の重複、不正な先行バイト列、Content-Type 無指定、text/plain、+json、不正 charset、認証、型、追加キー、80,292 / 80,293 バイトの境界を含む。

~~~powershell
python server-cpp/progress/tests/compare/run.py lifecycle_recovery_binding lifecycle_recovery_size lifecycle_recovery_media lifecycle_recovery_invalid lifecycle_recovery_completion
~~~

## 並行性と相互運用

同一ユーザーの create と takeover を複数要求して claim が1行、epoch/version が1回だけ進むこと、古い通常コマンドと回復中の gather 照会に結果が書き込まれないことを調べた。別ユーザーが同じ event ID を競合させるケースでは、実際に DB の待機を確認した後にロックを解放した。結果は元のユーザーに1行、両者の合計残高は200。正常な討伐の再送でも kill_count=1、revision=1、結果行数1、残高100が一致した。

terminal_ref-first / terminal_cpp-first は claim 作成・検索後に両プロセスを再起動し、同じ DB 上で takeover、署名照合、complete、completion の再送と履歴を比較した。lease_to_ref / lease_to_cpp は切替前に出した event / gather の lease が再起動後に InvalidLease となり、新たに出した lease で処理できることも検査した。いずれも終了0、全43表一致。

lookup_gate では行ロック取得中に別接続で Frozen をコミットし、待機していた lookup の応答が Unavailable かつ UserId が空、consumer が存続し、claim が作られないことを確認した。event_gate と cancel のトリガーケースは変更をまとめてロールバックすることを検査した。

claim と通常コマンド SetCharacterClass を実際に HTTP で競合させた。先着した要求を PostgreSQL の advisory lock で止め、同じユーザーの後着要求が dispatcher で Busy を返すことを確認し、解放後に再送した。order_post は Busy|Ok|Ok で結果行が1、order_claim は Busy|ConsumerSuperseded|Ok で結果行が0となった。通常 consumer は削除、claim は1行で、両方の実装の全43表が一致した。lookup と登録、lookup と create の各先着順も別ケースで送信し、登録前後の epoch または ClaimExists の分類を照合した。lookup_register_first / last は通常進行の生成列設定 cases/normal-generated-columns.json を使用した。

書き込み失敗の試験では prepared-cancel の SQL 更新に例外を発生させた。両サーバーの /metrics を調べ、progress_save_failures_total{operation="lifecycle_recovery"} が create 後0、例外で rollback 後1、例外を外して cancel 成功後も1だったことを確認した。比較とメトリクス取得を同じ使い捨て DB で行うため、ローカルの progress-lifecycle-check-save-metric.py から run.py を使用した。末尾は「Compared 43 tables」。

ASP.NET の共通応答関数への移行後、共有ツリーのビルド末尾は「[57/57] Linking CXX executable progress/seamless_progress_tests」、単体は「100% tests passed, 0 tests failed out of 27」「Total Test time (real) = 0.17 sec」。unicode では月と絵文字を含む gateway 名を返す current-consumer、claim、event lease、gather lease がバイト単位で一致し、全43表が一致した。strict_lookup は UTF-8 BOM を受理し、プロパティ名や GetRawText の不正 UTF-8 は500、既知値の単独サロゲートと quoted protocol は400で一致した。既定の DTO と手で本文を読む current-consumer の規則は各経路で検証した。

## 経路別の状態

| 方法 | 経路 | 担当 | 状態 |
| --- | --- | --- | --- |
| POST | /api/progress/lifecycle-recovery/claims/create | lifecycle_recovery | 実装済み。consumer の比較交換・冪等再送・通常コマンドとの競合を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/claims/current-consumer | lifecycle_recovery | 実装済み。登録と claim 作成の順序、ロック中の gate 再検査を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/claims/checkpoint | lifecycle_recovery | 実装済み。世代更新、再送、失効した event leaseを含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/claims/takeover | lifecycle_recovery | 実装済み。古い fence、同じ所有者の再送、retirement 相関の変更拒否を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/claims/terminal-cleanup-takeover | lifecycle_recovery | 実装済み。再送、version 上限、両方向のプロセス切替を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/claims/complete | lifecycle_recovery | 実装済み。確定、再送、両方向のプロセス切替を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/completions/query | lifecycle_recovery | 実装済み。履歴、型破損、DTO の重複キーと数値表記を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/lifecycle/inspect | lifecycle_recovery | 実装済み。close・switch・cancel の分類と結果行の欠落を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/lifecycle/advance-close | lifecycle_recovery | 実装済み。確定、再送、最終シーケンスの上限を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/lifecycle/advance-switch | lifecycle_recovery | 実装済み。両 placement の原子更新、履歴の再送、receipt 欠落を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/lifecycle/prepared-cancel | lifecycle_recovery | 実装済み。never-opened の確定、再送、gate 変更時の rollbackを含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/recovered-events/lease | lifecycle_recovery | 実装済み。元の transfer との突合、再起動後の lease 再発行を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/recovered-events/submit | lifecycle_recovery | 実装済み。報酬の一度限りの適用、ユーザー間競合、gate 変更時の rollbackを含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/recovered-gather/lease | lifecycle_recovery | 実装済み。transport の差し替え、再起動後の lease 再発行を含む要求列で応答・全43表一致 |
| POST | /api/progress/lifecycle-recovery/recovered-gather/query | lifecycle_recovery | 実装済み。保存済み・未記録の照会、hash 不一致、旧通常コマンドとの競合を含む要求列で応答・全43表一致 |

## 比較ログ

39個の要求列に対応する照合結果。各行のログは検証を実行したワークステーションの %TEMP% にある。全行の末尾は `Compared 43 tables` で、DIFFER は0件。各要求列を単独で再現する際は表の名前に lifecycle_recovery_ を付けて run.py の引数に指定する。corrupt、および transport_group の5入力列には生成列設定を付けない。

| 要求列（共通接頭辞 lifecycle_recovery_ を省略） | ログ |
| --- | --- |
| authority_length | progress-lifecycle-authority_length.log |
| binding, completion, invalid, media, size | progress-lifecycle-final-transport_group.log |
| cancel | progress-lifecycle-cancel.log |
| cancel_transfer | progress-lifecycle-cancel_transfer.log |
| close | progress-lifecycle-close.log |
| close_limit | progress-lifecycle-close_limit.log |
| cold | progress-lifecycle-cold.log |
| concurrency | progress-lifecycle-concurrency.log |
| consumer_cas | progress-lifecycle-consumer_cas.log |
| corrupt | progress-lifecycle-corrupt.log |
| event_gate | progress-lifecycle-event_gate.log |
| event_race | progress-lifecycle-final-event_race.log |
| event_stale | progress-lifecycle-event_stale.log |
| gather_race | progress-lifecycle-gather_race.log |
| ingress | progress-lifecycle-final-ingress.log |
| lease_to_cpp | progress-lifecycle-lease_to_cpp.log |
| lease_to_ref | progress-lifecycle-lease_to_ref.log |
| lookup_create_first | progress-lifecycle-lookup_create_first.log |
| lookup_create_last | progress-lifecycle-lookup_create_last.log |
| lookup_gate | progress-lifecycle-lookup_gate.log |
| lookup_register_first | progress-lifecycle-lookup_register_first.log |
| lookup_register_last | progress-lifecycle-lookup_register_last.log |
| missing_close | progress-lifecycle-missing_close.log |
| order_claim | progress-lifecycle-order_claim.log |
| order_post | progress-lifecycle-order_post.log |
| reward | progress-lifecycle-reward.log |
| reward_drop | progress-lifecycle-final-reward_drop.log |
| strict_lookup | progress-lifecycle-final-strict_lookup.log |
| switch | progress-lifecycle-switch.log |
| terminal_base | progress-lifecycle-terminal-base.log |
| terminal_cpp-first | progress-lifecycle-final-terminal_cpp-first.log |
| terminal_ref-first | progress-lifecycle-final-terminal_ref-first.log |
| unicode | progress-lifecycle-final-unicode.log |
| visit | progress-lifecycle-visit.log |
| write_failure | progress-lifecycle-write_failure.log |

正常なドロップの再送では inventory_stack に slime_jelly が1個だけ残り、両者が Inventory.ItemAcquired を各1件だけ出した。progress-lifecycle-check-audit.py で実際のコンテナの stdout を取得し、eventId の UUID、ts の時刻範囲、serverId と各コンテナの HOSTNAME を確かめ、その他のログフィールドを全件一致で照合した。

## サニタイザ

~~~sh
cmake --build /build/progress-lifecycle/sanitize --target seamless_progress_tests -j2
ASAN_OPTIONS=detect_leaks=1:halt_on_error=1 UBSAN_OPTIONS=halt_on_error=1 ctest --test-dir /build/progress-lifecycle/sanitize/progress -j1 --output-on-failure
~~~

SEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress、SEAMLESS_SANITIZE=ON。ビルドは「[120/120] Linking CXX executable progress/seamless_progress_tests」で成功し、CTest は「100% tests passed, 0 tests failed out of 27」「Total Test time (real) = 1.23 sec」で終了0。通常のビルドログは warning が0件。サニタイザ構成のコンパイルでは GCC 14 が Boost.JSON の storage_ptr::release() をインライン展開した際に -Wstringop-overflow を157件出した。うち lifecycle の翻訳単位は実装13件、単体テスト4件。ビルド・CTest に続けた警告有無の判定は終了1。警告抑制や共通部品の書き換えは行っていない。実行時の ASan / UBSan 診断はなかった。

C# 原本の CurrentConsumerLookupSerializesWithRegistrationAndClaimCreation、ClaimAcquisitionAndOrdinaryPostSerializeOnTheSameUserLock、GatherQueryAndOldPostSerializeOnTheDatabaseUserLock に絞り、dev.ps1 --docker-socket 内から次を実行した。

~~~sh
dotnet test backend/gateway/ProgressServer.Tests/ProgressServer.Tests.csproj --artifacts-path /build/progress-lifecycle-ref --filter 'FullyQualifiedName~CurrentConsumerLookupSerializesWithRegistrationAndClaimCreation|FullyQualifiedName~ClaimAcquisitionAndOrdinaryPostSerializeOnTheSameUserLock|FullyQualifiedName~GatherQueryAndOldPostSerializeOnTheDatabaseUserLock' --nologo -v:q -m:2
~~~

末尾は「Passed! - Failed: 0, Passed: 8, Skipped: 0, Total: 8, Duration: 3 s」。原本のこの8件は別々の dispatcher による DB ロック待機を検査する。公開 HTTP 比較で検査したのは、本番と同じ1つの dispatcher による先着順・Busy・再送、実 DB の advisory lock 待機、確定した状態である。

## 別プロセスの同一ユーザーに対する DB 排他

一時プローブでは、各ケースに専用の PostgreSQL を2個用意した。基準 DB に C# 2プロセス、比較 DB に下表の2プロセスを起動し、各 DB 内では同じユーザーに対する2要求を別のリスナーポートに送った。2台目の起動時にサービス世代が進むため、空の試験 DB で2台目の起動直前だけ service_state の世代を1戻し、起動後に1台目と同じ世代6になることを SQL で確認した。これにより両アプリに書き込み権限がある状態の DB 排他を、アプリの設定・実装を変更せずに観測した。要求は2台の起動確認後に投入した。

外部接続が対象行を FOR UPDATE で保持し、先着要求の PostgreSQL 接続がその接続を待つことを pg_blocking_pids で確認した。そこで別プロセスへ後着要求を送り、後着の直接のブロッカーが先着の PID であること、pg_stat_activity.wait_event が advisory であること、pg_locks で未許可の bigint キーの上位・下位32ビットが hashtextextended('trade-user:user',0) と一致することを検査した。3つの PID はすべて異なり、この時点で HTTP 応答は2件とも未完了だった。行ロックを解放して2件の応答を C# 2プロセスの結果と比較し、業務上の結果を SQL で検査して全43表を照合した。待ち時間だけからロックを推定していない。

C# 原本の8件から、通常コマンドが先に player_root を読む経路、回復中の gather が先に claim を読む経路、consumer 行を通る検索・登録・claim 作成を選んだ。consumer 行を扱う操作でも、先に create が確定した後の検索は ClaimExists、先に検索した後の登録は前の epoch が見えたうえで新しい epoch が確定するため、別ケースにした。混在時の同じ claim 作成と通常コマンドの組を両順で実行し、双方の実装が先着にも後着にもなることを検証した。

一時プローブの実行ファイルは検証機の %TEMP%/progress-lifecycle-replica.py（SHA-256 28875b871fe71ad9838d6379a83bcffc79c26198152a89081ddd71f362601286）。比較基盤の初期化・HTTP 要求・生成値対応・終了時の全表照合を利用した。プローブが確認した待機と応答は %TEMP%/progress-lifecycle-replica-*.log に記録した。共有の run.py に変更はない。

~~~powershell
$env:PROGRESS_COMPARE_CPP_BUILD='/build/progress-lifecycle'
$env:PROGRESS_COMPARE_REF_BUILD='/build/progress-lifecycle-ref'
$env:PROGRESS_COMPARE_PREBUILT='1'
$env:PROGRESS_COMPARE_REF_DB_NAME='progress-ref-lifecycle-replica'
$env:PROGRESS_COMPARE_CPP_DB_NAME='progress-cpp-lifecycle-replica'
$env:PROGRESS_COMPARE_GENERATED_COLUMNS='cases/lifecycle_recovery_generated_columns.json'
python -u "$env:TEMP/progress-lifecycle-replica.py" order_post cpp-cpp player_root
python -u "$env:TEMP/progress-lifecycle-replica.py" gather_race cpp-cpp player_lifecycle_recovery_claim
$env:PROGRESS_COMPARE_GENERATED_COLUMNS='cases/normal-generated-columns.json'
python -u "$env:TEMP/progress-lifecycle-replica.py" lookup_register_last cpp-ref player_progress_consumer
$env:PROGRESS_COMPARE_GENERATED_COLUMNS='cases/lifecycle_recovery_generated_columns.json'
python -u "$env:TEMP/progress-lifecycle-replica.py" order_claim ref-cpp player_progress_consumer
python -u "$env:TEMP/progress-lifecycle-replica.py" lookup_create_first cpp-cpp player_progress_consumer
python -u "$env:TEMP/progress-lifecycle-replica.py" order_post cpp-ref player_root
~~~

| 先着 → 後着の実装 | 先着 → 後着の要求 | PID（外部 → 先着 → 後着） | 応答（先着 → 後着） | 確定状態 |
| --- | --- | --- | --- | --- |
| C++ → C++ | 通常コマンド → claim 作成 | 153 → 103 → 118 | Ok → Ok | 通常結果1件、claim 1件 |
| C++ → C++ | gather 照会 → 旧通常コマンド | 152 → 101 → 117 | NotRecorded → ConsumerSuperseded | 通常結果0件、revision 0 |
| C++ → C# | consumer 検索 → 再登録 | 153 → 103 → 118 | Ok → Ok | 取得 epoch 2、確定 epoch 3 |
| C# → C++ | claim 作成 → 通常コマンド | 152 → 102 → 117 | Ok → ConsumerSuperseded | 通常結果0件、claim 1件 |
| C++ → C++ | claim 作成 → consumer 検索 | 152 → 102 → 117 | Ok → ClaimExists | consumer 0件、claim 1件 |
| C++ → C# | 通常コマンド → claim 作成 | 152 → 102 → 117 | Ok → Ok | 通常結果1件、claim 1件 |

6回とも終了コード0、各回の比較末尾は `Compared 43 tables`。混在で claim 作成を先に確定した回の出力は次のとおり。

~~~text
WAIT 0 player_progress_consumer holder 150 first 101 second 115 on trade-user:user
RESULT 0 create Ok ordinary SetCharacterClass ConsumerSuperseded
WAIT 1 player_progress_consumer holder 152 first 102 second 117 on trade-user:user
RESULT 1 create Ok ordinary SetCharacterClass ConsumerSuperseded
Compared 43 tables
~~~

## 独立レビュー後の修正（指摘 1・3・4・6）

| 指摘 | 判定 | C# との照合と修正 |
| --- | --- | --- |
| 1　取引満了時刻と DateStyle | 修正 | C# の `TradeService` は `DateTimeOffset.ToUnixTimeMilliseconds()` を使う。Progress の DB 読み取りを検索し、固定位置で年月日を切り出す処理は `trade_offer.inc` の1か所だった。取引では PostgreSQL の epoch をミリ秒に切り下げ、SQL に日時を再入力する取引・command_epoch の両方は PostgreSQL の JSON 日時形式でマイクロ秒を保つ。元列の OID 検査を維持した。 |
| 3　停止時のハンドラの寿命 | 修正 | 旧コードの `stop()` は実行中の同期ハンドラを残せる。Progress は業務・メトリクスの各サーバーで、依存オブジェクトの寿命内に `stop()` と `wait_for_handlers()` を呼ぶ。スコープ終了時に実行するため、起動途中に例外が発生しても同じ順序になる。 |
| 4　SQL・プールの待機、キャンセル、実行数 | 修正 | Npgsql の接続取得期限と SQL 読み書きの期限を分けた。libpq の非ブロッキング接続・送受信と、要求の停止トークンを使う。タイムアウトと依頼元切断を区別し、切断で保存失敗を加算しない。dispatcher とプールの待機も打ち切れる。Progress の常駐業務ワーカーは128、ネットワーク I/O は共通既定の1。dispatcher で待つ要求にも期限を開始できるよう、必要時だけ追加のコールバック用スレッドを作る（上限は pending 1024＋1、dispatcher の同時実行上限は128）。common の既存利用者は従来の固定ワーカー数・切断監視なしが既定。 |
| 6　接続文字列の数値 | 修正 | Npgsql 10.0.3 で既定の Timeout=15、Command Timeout=30、Maximum Pool Size=100 を取得。Command Timeout / CommandTimeout、0（無期限）、先頭の `+` を受理し、プール上限の `8junk` を拒否する。Maximum Pool Size=0 は Npgsql が受理し、Timeout=1 のプール取得は1.01秒で枯渇エラーになった。変更対象は上記の設定で、接続文字列全体は引き続き許可リスト方式。 |

専用 PostgreSQL 16 を使い、C# が初期化した DB に SQL fixture で記録した `2099-02-03 04:05:06.789123+09` を両実装で照会した。ロールの `DateStyle='SQL, DMY'`、`TimeZone='Asia/Kathmandu'` で、`GetActiveTrade` は両方とも `Ok`、`ExpiresAtUnixMs=4073742306789` となり、応答の全 JSON 値が一致した。

| 最終共有ビルドの実測 | C# | C++ |
| --- | ---: | ---: |
| プール取得（既定／Timeout=1） | 15.02秒／1.00秒 | 15.00秒／1.00秒 |
| SQL のロック待ち（既定／Command Timeout=3） | 30.03秒／3.00秒 | 30.00秒／3.02秒 |
| 異なる128ユーザーが DB ロック待ちの間の129件目 | 3.02秒で Busy | 3.00秒で Busy |
| Command Timeout=0、登録要求の SQL 待機中に SIGTERM | 30.45秒、終了0 | 30.47秒、終了0 |

各期限切れの HTTP 応答はいずれも `Unavailable`。4ユーザーが別々の advisory lock を待つ間に5人目は `Ok` で完了した。クライアント切断ではブロッカーを解放する前に DB の待機が消え、登録行と `session_registration` の保存失敗増分は両側で0だった。SIGTERM ではロック保持側を生かしたままプロセス終了と待機解消を確認し、登録行と player_root は両側で0件だった。SQL の期限は受信中にも検査した。Npgsql の Command Timeout=1 で0.4秒間隔の16 KiBの5行を2.01秒で受信でき、C++ でも5行を受信し、接続取得を含む単体試験が2.009秒で合格した。

C++ は進行中の SQL を打ち切る際に接続を破棄する。PostgreSQL 16 の `client_connection_check_interval=250` を接続に設定し、サーバー側もロック待ち中に切断を検出する。壊れた接続や確定状態が不明な接続を次の要求に再利用しない。実測範囲は Linux 開発コンテナの HTTP と TCP PostgreSQL。TLS の close_notify のみを送るケース、ネットワーク分断時の名前解決、1025スレッドの上限までの負荷は計測していない。

### 再実行コマンドと出力

共有ツリーで `./server-cpp/tools/dev.ps1 cmake --build /build/progress-lifecycle -j2 --target seamless-progress seamless_common_tests seamless_progress_tests`。単体試験は専用 PostgreSQL とネットワークを共有する開発コンテナで、`PROGRESS_TEST_METRICS_CONNECTION_STRING='Host=127.0.0.1;Username=postgres;Database=postgres'` を設定して順に実行した。

~~~text
ctest --test-dir /build/progress-lifecycle/common -j2 --output-on-failure
100% tests passed, 0 tests failed out of 40
ctest --test-dir /build/progress-lifecycle/progress -j2 --output-on-failure
100% tests passed, 0 tests failed out of 32
~~~

PostgreSQL を起動して準備完了後、リポジトリのルートから [回帰試験](../tests/compare/review_db_waits.py) を実行した。

~~~powershell
$db = 'progress-review-test-lifecycle-waits'
$id = docker run -d --rm --name $db -p 127.0.0.1::5186 -e POSTGRES_HOST_AUTH_METHOD=trust postgres:16-alpine -c max_connections=170
if ($LASTEXITCODE -ne 0) { throw 'DB startup failed' }
try {
    do { docker exec $id pg_isready -U postgres | Out-Null; if ($LASTEXITCODE -eq 0) { break }; Start-Sleep -Milliseconds 400 } while ($true)
    python -X utf8 -u server-cpp/progress/tests/compare/review_db_waits.py $db /build/progress-lifecycle/progress/seamless-progress /build/progress-lifecycle-ref/bin/ProgressServer/debug/ProgressServer.dll
    if ($LASTEXITCODE -ne 0) { throw 'Comparison failed' }
} finally { docker stop $id | Out-Null }
~~~

~~~text
client disconnect: SQL waiter removed; no registration or save failure
four user locks still held while a fifth user completed
128 PostgreSQL waiters; 129th Busy after 3.00s
SIGTERM during SQL wait: exit 0 after 30.47s; DB wait cleared
~~~

Canonical V6 の最終比較では、両ビルドを指定して `PROGRESS_COMPARE_PREBUILT=1`、`PROGRESS_COMPARE_GENERATED_COLUMNS=generated-columns.json`、DB 名を `progress-review-test-lifecycle-compare-ref` と `progress-review-test-lifecycle-compare-cpp` に設定した。HTTP・fixture の MATCH は計78行で、決済・再送後の残高・所持品・台帳を含む全43表が一致した。

~~~text
python -B -u server-cpp/progress/tests/compare/run.py foundation trade-open trade-settlement
MATCH fixture verify balances inventory and ledger ('ok', 'DO\n')
...
SIGTERM exit 0
SIGTERM exit 0
Compared 43 tables
~~~

4件とも修正済み。共有ビルドのコンパイラー警告0件、common・Progress ともスキップ0件。実行ログはビルド用ボリュームの `/build/progress-lifecycle/fix/` に `shared-build.log`、`final-build.log`、`unit-common.log`、`unit-progress.log`、`settings.log`、`final-review-db.log`、`final-compare.log` として保存した。試験用コンテナの残数は0。
