# ZoneManager C++ 実装と検証

`seamless-zonemanager` は HTTP/1.1 の gRPC-Web 2 サービス 5 RPC、ルート、Prometheus、ドレイン API、Redis 構成での lease API を提供する。既存の proto を protoc でビルド時に生成し、接続元アドレスと gRPC-Web の処理は `common` を使う。レジストリは InMemory と hiredis 実装を持つ。Redis の時刻、ハッシュタグ、キー、Lua の引数順、fencing token の十進文字列表現を維持した。15 本の Lua スクリプト本文は C# 定数を連結した結果とバイト比較し、全件一致を確認した。

## 開発コンテナでの検証

PowerShell から実行した。Redis はこの担当が作成した一時コンテナ。`docker port` が返した動的ポートは今回 `60351`。

```powershell
docker run --rm -d --name seamless-zm-worker-e5f05c-redis -p 127.0.0.1::6379 redis:7-alpine
docker port seamless-zm-worker-e5f05c-redis 6379
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zonemanager -G Ninja
./server-cpp/tools/dev.ps1 --docker-socket bash -lc 'set -o pipefail; { set -e; cmake --build /build/zonemanager --target seamless-zonemanager seamless_zonemanager_tests -j 2; ZM_TEST_REDIS=host.docker.internal:60351 ctest --test-dir /build/zonemanager -R "^zonemanager[.]" --output-on-failure; } 2>&1 | tee /build/zonemanager/ctest.log'
./server-cpp/tools/dev.ps1 --docker-socket bash -lc 'set -o pipefail; bash server-cpp/zonemanager/tests/compare/run.sh /build/zonemanager/zonemanager/seamless-zonemanager host.docker.internal:60351 2>&1 | tee /build/zonemanager-ref/compare.log'
./server-cpp/tools/dev.ps1 --docker-socket bash -lc 'set -o pipefail; bash server-cpp/zonemanager/tests/compare/redis_outage.sh /build/zonemanager/zonemanager/seamless-zonemanager host.docker.internal:60351 seamless-zm-worker-e5f05c-redis 2>&1 | tee /build/zonemanager/redis-outage.log'
```

CMake の直接構成は終了コード 0。C++ の両ターゲットは警告なしでビルド。GoogleTest は実 Redis を含め 29 件合格。C# の参照サーバーと比較クライアントも警告 0 件、エラー 0 件でビルドした。

```text
100% tests passed, 0 tests failed out of 29

Total Test time (real) =   1.27 sec
```

### C# 版との比較

同一ポート・同一環境変数・同一操作列を用いて順次起動。各 Redis 比較の前に比較専用 prefix を初期化した。日時、実行ごとに生成される GUID、GUID に由来する Redis identity field を正規化した。生成された GUID が登録、割り当て、トポロジ、再登録で一致することは各実行内で検査した。

| 項目 | InMemory | Redis |
| --- | --- | --- |
| `/`、登録、重複 runtime ID、不正 advertise host | 一致 | 一致 |
| 状態更新と同一 snapshot の再送 | 一致 | 一致 |
| GetZone、不正 fence、予約の解放と再送、トポロジ | 一致 | 一致 |
| drain、状態参照、対象除外、undrain と再割り当て、ゾーン一覧 | 一致 | 一致 |
| TTL 切れ、トポロジ・一覧からの除去、同じ ID で世代を上げて再登録 | 一致 | 一致 |
| gRPC-Web の不完全フレーム、余分なデータ、圧縮 encoding 不足、不正フラグ、不正 protobuf の HTTP ステータス・gRPC ステータス・メッセージ | 一致 | 一致 |
| リース取得、再送、更新、検証、check、解放、解放後検証、誤った秘密 | acquire が 404 で一致 | 一致 |
| Redis キー一覧、型、値、TTL 切れと再登録後の状態 | 該当なし | 一致 |
| 既存ゾーン、予約、リースを使った heartbeat・解放・検証 | 該当なし | C# → C++、C++ → C# の両方向で合格 |

InMemory 24 項目、Redis 34 項目、Redis の双方向引継ぎ 2 件。比較コマンドは終了コード 0。

```text
PASS Redis handoff C# to C++
PASS Redis handoff C++ to C#
```

Redis コンテナを一時停止した状態で、lease が `Unavailable` を返し、期限掃除で警告が出ても本体が稼働を継続することを確認した。Redis を再開後、同じプロセスでゾーン一覧と lease が再び応答した。SIGINT と SIGTERM の終了コードはともに 0。

```text
PASS Redis outage, expiry timer and reconnect
PASS SIGINT exits cleanly
PASS SIGTERM exits cleanly
```

試験用 Redis は `docker stop seamless-zm-worker-e5f05c-redis` で終了・自動削除を確認した。

別途、Redis 接続文字列なし、範囲外ポート、無効な private runtime control 設定、lease secret 不足の各ケースで設定エラーの終了コード 78 を確認した。

## 統合時の仕様

- 標準出力の待ち受け開始は `Now listening on: http://[::]:<port>`。既定 7060。ポートは `ZONEMANAGER_GRPC_PORT`。`GET /` は `ZoneManagerServer gRPC is running.`。Redis の疎通確認には Redis を読む `GET /api/zones` が使える。
- 既定は InMemory。Redis 構成では `ZONE_REGISTRY_STORE=redis`、`ZONE_REGISTRY_REDIS_CONNECTION`、別々の `ZONE_OUTBOX_LEASE_ACTIVE_SECRET`、`ZONE_OUTBOX_LEASE_RECOVERY_SECRET`、`ZONE_OUTBOX_LEASE_VALIDATOR_SECRET` を設定する。`ZONE_REGISTRY_PREFIX` の既定は `seamlessmmo`。リース HTTP API は Redis 構成で有効。
- Gateway は HTTP/1.1 固定の gRPC-Web を使う。GetZone の予約には `session-id`、明示的な世代管理には `ownership-fencing-token` と `zone-query-version` を両方送る。ReleaseZone は request の session ID と対象予約の fence を渡す。lease validate は validator 専用ヘッダーと文字列の `FencingToken` を使う。
- ZoneServer は `Register` の `zone_id` を `zone-id` ヘッダーに入れ、runtime ID を登録した場合は毎回 `zone_generation` を返す。再登録で generation は進む。snapshot sequence は世代内で単調増加。申告 IP を使う場合は `advertise_host` に IP リテラルを渡す。`ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID=true` で旧形式の登録を拒否する。
- `common` の実接続元アドレスと ASP.NET 互換の unary エラー応答を使用。どちらも共有側の追加を取り込んで再検証済み。ZoneManager からの追加変更依頼は残っていない。

## C# 版との差と確認範囲

- 独立レビュー後の変更で、Redis 構成は接続と PING が成功してから待ち受けを開始する。起動後の接続障害からは同じプロセスで復旧する。Redis 操作のカウンタは hiredis に発行したコマンドを数えるため、StackExchange.Redis の内部操作数とは異なる。10 個の ZoneManager 固有メトリクスを実装した。
- Redis 接続は単一の非 TLS エンドポイントと AUTH、DB 番号、タイムアウトを扱う。StackExchange.Redis のクラスタ発見や複数エンドポイント、TLS は今回の対応範囲外。本番の Secret 内容とネットワークへのデプロイは確認していない。
- Linux 実行ファイルで Windows の private runtime control named pipe は起動できない。該当環境変数が設定された場合は、形を検証し、OS 非対応ならその旨を表示して 78 で終了する。
- 標準ログは `common` のレベル接頭辞を使用する。ASP.NET ホスト固有のログや .NET ランタイム既定メトリクス、`/api/zones` の Unicode 名のカルチャ依存の並び順は比較対象外。独立レビューはコーディネーター側の受入工程。既存 E2E の結果は次節に記載。

## ZoneManager だけを C++ に差し替えた既存 E2E

Linux 開発コンテナで実行。起動中のプロセス一覧で C++ の ZoneManager と他サービスの .NET プロセスを確認した。multi-Gateway 構成では同時に C++ の ZoneManager 2 プロセスを確認した。対象バイナリの SHA-256 は `49e8746116f54b68078f91c1eec38754d6befb32576b44b263de3adcd6573ab4`。

```powershell
./server-cpp/tools/run-e2e.ps1 -ArtifactsName e2e-zm -ZoneManagerExe /build/zonemanager/zonemanager/seamless-zonemanager -Filter 'Hosting!=ManagedArtifact&(FullyQualifiedName~MultiGatewayE2ETests|FullyQualifiedName~Phase6FailureE2ETests)'
./server-cpp/tools/run-e2e.ps1 -ArtifactsName e2e-zm -ZoneManagerExe /build/zonemanager/zonemanager/seamless-zonemanager -Filter 'Hosting!=ManagedArtifact'
```

| 実行 | 成功 | 失敗 | スキップ | 所要時間 |
| --- | ---: | ---: | ---: | ---: |
| 絞り込み | 7 | 0 | 0 | 2 分 7 秒 |
| 全体 | 80 | 0 | 3 | 14 分 20 秒 |
| 全 C# 基準の同等フィルタ | 80 | 0 | 3 | — |

いずれも終了コード 0。全 C# 基準の元の TRX は 81 成功、0 失敗、3 スキップで、成功した `ReleaseRemoteGateway_HasNoLegacyDatabaseAssemblyOrTypeReference` は指定の `Hosting!=ManagedArtifact` で除外する 1 件。両 TRX のテスト名と結果を並べて差分を取ったところ、除外後の **83 件すべてで一致**した。全体実行の `MultiGatewayE2ETests` 5 件と `Phase6FailureE2ETests` 2 件はすべて合格。ZoneManager 2 台での起動と再起動、Redis 停止中の fail-closed 動作と再開後の配送復旧を含む。失敗に伴う ZoneManager のコード修正は発生しなかった。

スキップ 3 件は Windows の TCP ポート所有者を検査する 2 件と、Unity Server の実行成果物未指定による 1 件。並行実行のビルド、NuGet キャッシュ、TRX は `-ArtifactsName e2e-zm` で分離した。観測した Testcontainers の Redis／PostgreSQL 公開ポートは動的に割り当てられ、衝突は観測されなかった。

```text
Results File: /build/e2e-zm/results/_e9df392a0805_2026-11-22_14_15_41_net10.0.trx
Passed!  - Failed:     0, Passed:     7, Skipped:     0, Total:     7, Duration: 2 m 7 s

Results File: /build/e2e-zm/results/_5b3a1e609540_2026-11-22_14_17_58_net10.0.trx
Passed!  - Failed:     0, Passed:    80, Skipped:     3, Total:    83, Duration: 14 m 20 s
```

## 独立レビュー後の変更と再検証

- Redis は TCP 接続と認証・DB 選択の後、PING に応答してから待ち受けを開始する。接続不能なら `connectRetry` の設定に従って試行し、`abortConnect=false` の場合は同期 PING の待機時間まで接続機会を待つ。接続不能時の終了コードは Linux C# 版と同じ 134。C# 版は SIGABRT、C++ 版は 134 を返して終了する。診断は例外型と主メッセージを合わせた。C# 版の個々の TCP 接続数、再接続間隔、スタックトレースと実行時統計は比較対象外。
- `connectTimeout` は接続確立に、`syncTimeout` は接続後の同期コマンドに適用する。Kubernetes では ZoneManager と Gateway が同じ `REDIS_CONNECTION_STRING` の Secret キーを読む。配備例は単一の `redis:6379`。Compose は両サービスに同じ `GATEWAY_REDIS_CONNECTION_STRING` を渡す。バージョン管理された定義と入力例に TLS や複数エンドポイントの指定は見つからなかった。実環境の Secret 値は確認していない。TLS と複数エンドポイントは未対応で、設定に指定すると明示的なエラーを出して起動せず 78 で終了する。
- HTTP/gRPC 4 ワーカーとタイマー用に、独立した hiredis 接続を最大 5 本使う。Redis への書き込みの原子性は既存 Lua スクリプトで維持する。Redis 構成のゾーン系メトリクスは初回と約 5 秒間隔で背景更新し、スクレイプ時に Redis を呼ばない。正常時も直近の登録・プレイヤー数が反映されるまで通常 1 更新周期分の遅れがあり、Redis 障害中は最後に取得したスナップショットを表示する。オンライン件数からは期限経過分を除く。

### 共通 API の反映前に行った検証

```powershell
docker run --rm -d --name seamless-zm-worker-a014f7-redis -p 127.0.0.1::6379 redis:7-alpine
docker port seamless-zm-worker-a014f7-redis 6379
./server-cpp/tools/dev.ps1 --docker-socket bash -lc 'set -e; cmake --build /build/zonemanager --target seamless-zonemanager seamless_zonemanager_tests -j 2; ZM_TEST_REDIS=host.docker.internal:60290 ctest --test-dir /build/zonemanager -R "^zonemanager[.]" --output-on-failure'
./server-cpp/tools/dev.ps1 --docker-socket bash server-cpp/zonemanager/tests/compare/run.sh /build/zonemanager/zonemanager/seamless-zonemanager host.docker.internal:60290
./server-cpp/tools/dev.ps1 --docker-socket bash server-cpp/zonemanager/tests/compare/redis_outage.sh /build/zonemanager/zonemanager/seamless-zonemanager host.docker.internal:60290 seamless-zm-worker-a014f7-redis
```

C++ の両ターゲットは警告なしでビルドし、実 Redis を含む GoogleTest 29 件を実行した。TLS と複数エンドポイントを本体への起動オプションに渡す個別試験は、明示的なエラーを出し、各ケースとも終了コード 78。

```text
100% tests passed, 0 tests failed out of 29
Total Test time (real) =   1.57 sec
[FATAL] TLS Redis endpoints require hiredis SSL support.
exit=78
[FATAL] Multiple Redis endpoints are unsupported.
exit=78
```

C#／C++ 比較の終了コードは 0。InMemory 24 項目、Redis の操作・状態 35 項目、双方向引継ぎ 2 件、独立プロセスの同時登録 2 件、コールドスタート 4 項目の計 67 件。C++ 2 台と C#／C++ 混在のどちらも、登録成功は片方だけで、両方のトポロジが勝者の ID と世代 1 を返した。接続拒否時は既定設定と `abortConnect=false` の両方で、待ち受けを始めず終了コード 134。Redis プロトコルに応答しない TCP 接続先では、`connectRetry=1`／`3` で、観測した接続本数が C# で 2／6、C++ で 1／3 になった。いずれも `syncTimeout=5000` より短い 4 秒以内に終了した。

Redis 一時停止試験は終了コード 0。`connectTimeout=350`、`syncTimeout=2500` の状態で、独立した 3 リクエストが 600 ミリ秒後も Redis コマンド待ちにあり、`/` と `/metrics` はそれぞれ 750 ミリ秒の上限内に応答した。期限掃除のエラー後もプロセスは稼働し、Redis 再開後に同じプロセスで一覧と lease が復旧した。試験後は担当の Redis コンテナだけを停止し、自動削除を確認した。

```text
PASS Redis simultaneous registration two C++ processes
PASS Redis simultaneous registration C# and C++
67
PASS / and /metrics respond with 3 Redis request workers blocked
PASS Redis outage, expiry timer and reconnect
PASS SIGINT exits cleanly
PASS SIGTERM exits cleanly
```

ログは `/build/zonemanager/review-ctest.log`、`/build/zonemanager-ref/review-compare.log`、`/build/zonemanager/review-outage.log`。この検証時点の C++ バイナリの SHA-256 は `4e1bce6bd14c70fd94ad3d8234724079a67e14540aa26617006e459eb49fc0b7`。

### 共通 API の反映後

独立レビューは `/build/review-svc/report.md`、共通実装と試験は [common のレビュー対応](../common/docs/review-fixes.md) を参照。

| 指摘 | ZoneManager の対応 |
| --- | --- |
| 1. 接続期限・要求ヘッダ上限 | 共通の Kestrel 互換既定値を適用。要求ヘッダ 30 秒、keep-alive 130 秒、本文と返信の最低速度 240 バイト／秒・猶予 5 秒、要求行 8192 バイト、要求ヘッダ 32768 バイト・100 件。 |
| 2. 停止中の書き込みと状態の寿命 | 共通のネットワーク停止期限 30 秒を適用。タイマーに停止を要求してから `stop()`、`wait_for_handlers()`、タイマーの合流を行い、参照先の ZoneManager と Redis を破棄する。同期 Redis 呼び出しの完了待ちはネットワーク停止期限を超える場合がある。 |
| 3. I/O ワーカーのブロック | HTTP のネットワーク I/O を通常ハンドラ 4 枠と分離し、`/` と `/metrics` を専用ヘルス枠 2 実行・16 待機で処理する。Redis の同期処理は最大 5 本の独立接続を使う。 |
| 6. Redis 不通時の readiness | 待ち受け前に Redis へ接続して PING を確認する。接続不能時の終了コード 134、再試行、待ち受けが始まらないことを比較する。 |
| 7. lease の経路照合と本文上限 | `current_http_route()` の登録パターンをヘッダ段階で使用し、各 lease 経路に `route_with_limit()` で 4096 バイトを設定する。C# と同様に、超過する Content-Length に本文受信前の 403 を返す。 |
| 8. gRPC の受信上限 | 全 unary 経路に復号後の 4 MiB 上限を設定。バイナリ・テキストともに 4194304 バイトを受理し、4194305 バイトには HTTP 200、gRPC 8 と C# と同じメッセージを返す。 |
| 9. Redis 接続設定 | 接続と同期コマンドに別タイムアウトを使用。TLS と複数エンドポイントの制約は上記の配備調査と実測を参照。 |

独立プロセスの同時登録は C++ 2 台と C#／C++ 混在を比較試験に含めた。指摘 4・5 は Auth が対象。

```powershell
docker run --rm -d --name seamless-zm-worker-11033b-redis -p 127.0.0.1::6379 redis:7-alpine
docker port seamless-zm-worker-11033b-redis 6379
./server-cpp/tools/dev.ps1 cmake --build /build/zonemanager --target seamless-zonemanager seamless_zonemanager_tests -j 2
./server-cpp/tools/dev.ps1 --docker-socket bash -lc 'ZM_TEST_REDIS=host.docker.internal:59984 ctest --test-dir /build/zonemanager -R "^zonemanager[.]" --output-on-failure'
./server-cpp/tools/dev.ps1 --docker-socket bash server-cpp/zonemanager/tests/compare/run.sh /build/zonemanager/zonemanager/seamless-zonemanager host.docker.internal:59984
./server-cpp/tools/dev.ps1 --docker-socket bash server-cpp/zonemanager/tests/compare/redis_outage.sh /build/zonemanager/zonemanager/seamless-zonemanager host.docker.internal:59984 seamless-zm-worker-11033b-redis
./server-cpp/tools/run-e2e.ps1 -ArtifactsName e2e-zm -ZoneManagerExe /build/zonemanager/zonemanager/seamless-zonemanager -Filter 'Hosting!=ManagedArtifact'
```

ビルドは警告なし。実 Redis を含む単体 29 件が合格し、C# 比較は従来の 67 項目に gRPC の境界 8 項目、lease の経路表記 2 項目を追加した計 77 項目が通過した。lease は通常表記、大文字・末尾スラッシュ、パーセント符号化の 3 種類で、4097 バイトを宣言したヘッダだけを送り、いずれも本文を送る前に 403 を受け取った。通常表記で正しい 4096 バイトの JSON は両実装が受理した。

実サービスの HTTP 比較でも、要求行 8192／8193 バイトで 404／414、ヘッダ 32768／32769 バイトとヘッダ数 100／101 で 200／431 になった。未完了の HTTP ヘッダは C++ で 30.0 秒、C# で 31.6 秒後に 408 を返した。ほかの接続・本文・返信・停止期限の単独試験は common の報告を参照。

Redis を一時停止すると、通常ハンドラ専用の 4 枠がすべて同期 Redis コマンド待ちになった。両プローブは各 750 ミリ秒の制限内に応答し、その時点で 4 リクエストは引き続き待機していた。再開後は同じ ZoneManager プロセスで処理が復旧し、SIGINT と SIGTERM で終了コード 0。試験用 Redis は停止して自動削除を確認した。

```text
100% tests passed, 0 tests failed out of 29
Total Test time (real) =   4.77 sec
PASS Redis simultaneous registration two C++ processes
PASS Redis simultaneous registration C# and C++
77
PASS / and /metrics respond with 4 Redis request workers blocked
PASS Redis outage, expiry timer and reconnect
PASS SIGINT exits cleanly
PASS SIGTERM exits cleanly
```

C++ バイナリの SHA-256 は `8793f45b3d799f953b1456c19c21154cdee5c71ad31aa605848f009d49f9a5b7`。ログは `/build/zonemanager/review-final-{build,ctest,outage,http}.log` と `/build/zonemanager-ref/review-final-compare.log`。

#### 全 E2E の初回実行

同じフィルタでの全 C# 基準 83 件とテスト名・結果を比較した。初回は 77 成功・3 失敗・3 スキップ、33 分 5 秒、終了コード 1。基準との差は以下の 3 件。実行中の `docker top` で C++ ZoneManager の起動を確認し、マルチ構成では 2 プロセスを観測した。

| ケース | 初回の失敗箇所 |
| --- | --- |
| `Phase6FailureE2ETests.RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart` | Redis 再開後、送受信双方の再参加に成功してからゴースト配送の待機でタイムアウト（57 行）。 |
| `AdventureTrailRemoteE2ETests.FullAdventureJourney_Permit_Gather_Craft_Equip_QuestReport_GuardianKill_30EXP` | ゾーンが Guardian kill の Terminal ACK を受信しなかった（279 行）。 |
| `AdminTopologyTransferE2ETests.AuthorizedAdminDiscoversAndTransfersToUnconnectedRuntimeTopologyZone` | 管理者操作前に転送先ゾーンがすでに登録済みだった（23 行）。 |

```text
Results File: /build/e2e-zm/results/_7c5b02509a2a_2026-11-22_15_39_11_net10.0.trx
Failed!  - Failed:     3, Passed:    77, Skipped:     3, Total:    83, Duration: 33 m 5 s
```

#### 失敗箇所の切り分け

初回と同じ E2E アセンブリで、対象クラス・メソッドを絞り `dotnet test --no-build --no-restore --artifacts-path /build/e2e-zm` を実行した。全 C# では差し替え環境変数を空にし、比較用 C++ には独立レビュー時の `/build/review-svc/zonemanager/seamless-zonemanager`、反映後の C++ には上記 SHA-256 のバイナリを使用した。

| ケース | 全 C# | 独立レビュー時の C++ | 反映後の C++ |
| --- | --- | --- | --- |
| Redis 復旧後のゴースト配送 | 単独では成功 | 初回と同じ Redis 再開後の 57 行で失敗 | 単独で Redis 停止前の 26 行に失敗。2 ケースに絞った再試験で成功 |
| AdventureTrail | 単独では成功 | 2 ケースに絞った試験で成功 | 単独で採取結果待ちに失敗。2 ケースに絞った再試験で成功 |
| 管理者の topology 転送 | 単独でも 23 行の前提条件に失敗 | 未実行 | 初回の全 E2E と単独の再試験で 23 行に失敗 |

Redis 復旧失敗は API 反映前の C++ でも同じ箇所で再現し、管理者転送の前提条件の失敗は全 C# でも再現した。AdventureTrail は反映後の同一バイナリで失敗と成功の双方を観測した。実行時は開発イメージのコンテナが複数並行稼働していたが、負荷との因果は未確認。切り分け結果は `/build/e2e-zm/results/11033b-*.trx`。

全 E2E の基準 80 成功・3 スキップ・失敗 0 は未達。管理者転送は C++ の差し替えなしでも再現するため、Gateway が前提確認より先に転送先へ接続する条件と E2E 側の前提を別途調べる必要がある。Redis 復旧と AdventureTrail は最終バイナリで個別の再試験を通過したが、全体実行での安定性は確認できていない。


### 全 E2E で失敗した 3 件の単独反復（2026-11-23 JST）

開発コンテナでテスト用ビルドを `/build/e2e-zm-triage-48dec-r1` に分離し、MSBuild の並列数を 2 に制限した。同じビルドから `dotnet test -c Release --no-build --no-restore --artifacts-path /build/e2e-zm-triage-48dec-r1 --filter 'FullyQualifiedName~<対象メソッド>'` で 1 ケースずつ直列実行した。全 C# と C++ ZoneManager の順序は偶数回で反転した。Auth、Progress、Gateway の差し替え変数はすべて空。ZoneManager の差し替え先は初回の全 E2E と同じ SHA-256 `8793f45b3d799f953b1456c19c21154cdee5c71ad31aa605848f009d49f9a5b7`。試行中のプロセス一覧で両起動経路を確認した。実行前後で E2E 入力と C++ バイナリのチェックサムは一致した。

| ケース | 全 C# 成功 / 失敗 | C++ ZoneManager 成功 / 失敗 | TRX 所要時間 全 C# / C++ |
| --- | --- | --- | --- |
| `Phase6FailureE2ETests.RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart` | 5 / 0 | 5 / 0 | 28.9–33.9 秒 / 27.1–32.2 秒 |
| `AdventureTrailRemoteE2ETests.FullAdventureJourney_Permit_Gather_Craft_Equip_QuestReport_GuardianKill_30EXP` | 5 / 0 | 5 / 0 | 34.8–38.9 秒 / 32.3–66.4 秒 |
| `AdminTopologyTransferE2ETests.AuthorizedAdminDiscoversAndTransfersToUnconnectedRuntimeTopologyZone` | 5 / 0 | 5 / 0 | 22.5–25.5 秒 / 22.7–25.1 秒 |

30 反復すべて終了コード 0、スキップ 0。UTC 2026-11-22 16:25:49–16:43:12。実行スクリプト、試行順、各試行の TRX、ログ、負荷と Docker のサンプルは同じ出力先の `driver.sh`、`runs.tsv`、`results/{phase6,adventure,admin}-{cs,cpp}-{1..5}.trx`、`*.log`、`*.load`、`*.docker-{before,after}` に保存した。

- **基準実行との差**は README の全 C# 基準（81 成功・3 スキップ、13 分 22 秒）と、前回失敗した全 E2E（77 成功・3 失敗・3 スキップ、33 分 5 秒）で確認した。両方で成功した 77 ケースも前回は所要時間の中央値が基準の 2.74 倍で、56 ケースが 2 倍以上だった。当初基準と今回の portable PDB のソースパスとチェックサムは E2E 47 件、Auth 16 件、ZoneManager 9 件、Progress 46 件、Gateway 113 件がすべて一致。復元済み NuGet のパッケージとバージョン、`xunit.runner.json` も一致した。基準実行には CPU、メモリ、同時稼働コンテナ数の記録がなく、当時の Docker の負荷と状態は復元できなかった。
- **負荷と競合**について、今回の直列試験中の Docker VM は 32 論理 CPU、`free -h` の観測点で利用可能メモリ 14–17 GiB。5 秒間隔 220 点で 1 分 load average 15.21–68.10、CPU PSI `some avg10` 最大 5.02%、メモリ PSI 最大 1.04%。試行前後の稼働コンテナは 9–24 個だった。Testcontainers の PostgreSQL 公開ポートは動的割り当て。Redis は実行ごとに空きポートを選び、Docker のポート確保競合時は別のポートで起動を最大 5 回まで試みる実装で、再起動時はそのポートを再利用する。固定コンテナ名の指定はない。前回 TRX の 3 失敗にポート競合のエラーはなく、今回も起動・接続失敗は発生しなかった。基準時や前回失敗時の一時的な競合までは除外できない。
- **Redis 障害**は前回の全 E2E で復旧・両クライアント再参加後のゴースト配送が 35 秒以内に届かなかった（57 行、ケース全体 89.8 秒。全 C# 基準は 21.1 秒）。前回の単独 C++ では中断前の配送でも同じ 35 秒の待ちが尽きた（26 行）。今回の単独反復では同じ C++ バイナリで停止前と復旧後の失敗を再現できず、C++ 固有の原因は特定できなかった。
- **AdventureTrail**は前回の全 E2E で Guardian kill の Terminal ACK が未着（279 行、最大 4 回の送信で各 10 秒待機、ケース全体 92.0 秒。全 C# 基準は 24.8 秒）。前回の単独 C++ では採取結果待ち（85 行）も失敗した。この操作の待ち枠は 35 秒。テストソースに lease 検証の HTTP 往復が 3 秒を超えると Terminal ACK が失われ得る旨の記載があるが、前回ログからその発生は確認できなかった。
- **管理者の topology 転送**は前回の単独試験で全 C# 版も同じ 23 行、同じ `Assert.False(destination.IsRegistered)` に失敗した。転送先は `FakeZoneServer.cs:278` で ZoneManager に自己登録する。C# Gateway は topology を定期更新し、`GatewayServer.cs:5952–5995` のライフサイクル復旧処理で管理者要求を待たず未接続ゾーンに UDP 接続できる。ゾーンが先に Gateway の登録 ACK を受けると `IsRegistered` が真になり、テストの前提と競合する。これは待機時間切れとは異なり、今回の 10 試行ではどちらの版でも先行登録による失敗は再現しなかった。

C++ 固有と判断できる失敗がなく、実装とテストコードは変更していない。広範な実行時間の伸び、負荷が下がった後の同一バイナリでの成功、過去の待ち時間切れは負荷の影響と整合する。単独実行への変更と当時の資源計測の欠如があるため、負荷を唯一の原因とは確定できない。負荷の低い状態で全 E2E（`Hosting!=ManagedArtifact`、ZoneManager のみ C++）の再実行が必要。今回の 30 試行は単独再現の結果で、全 E2E の受入結果は前回のまま。
