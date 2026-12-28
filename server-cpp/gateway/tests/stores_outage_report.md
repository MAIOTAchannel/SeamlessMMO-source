# Redis 再起動時の同期ストアの比較

## 再現条件

開発コンテナから、専用の redis:7-alpine コンテナの固定ポートに接続した。正常時に ownership を取得して renew、RemoveInvite、存在しないキーの GET を1回ずつ実行。その後 Redis を停止し、同じストアと接続オブジェクトで各操作を順に実行した。3操作の失敗を確認して次の renew を開始し、2秒後に同じ Redis コンテナを再起動した。各試験は逐次実行。空の invite の削除結果 false と、通信できなかった場合の例外を区別した。

C# はプロジェクトが使用する StackExchange.Redis 2.10.1 と実際の RedisSessionOwnershipStore / RedisPartyStore を使用。接続設定は E2E と同じ単一 endpoint で、SyncTimeout=5000、ConnectTimeout=5000、QueueWhileDisconnected=true。C++ は make_redis_stores の ownership と party store を使用。GET の比較には修正前に RedisSocket、修正後にストアの共有接続層 Connection を使用した。Redis 再起動後の INFO commandstats で Lua のキャッシュが空の状態から復旧したことも確認した。

## 観測値

| 操作 | C# | C++ 修正前 | C++ 修正後 |
|---|---|---|---|
| 停止中の renew | RedisConnectionException / SocketClosed、5003 ms | runtime_error、0 ms | StoreRedisConnectionError、5000 ms |
| 停止中の RemoveInvite | 同、5000 ms | runtime_error、1 ms | 同、5000 ms |
| 停止中の GET | 同、5000 ms | runtime_error、0 ms | 同、5000 ms |
| 再起動をまたぐ操作 | renew が5000 msで接続例外、続く削除が1563 msで false | 3操作とも再起動前に1 msで失敗 | renew が3476 msで true、続く削除が2 msで false |
| 接続復旧後の renew / 削除 / GET（キー無し） | true / false / true | true / false / true | true / false / true |
| 再起動直後の SCRIPT LOAD / EVAL / EVALSHA | 2 / 2 / 1 | 2 / 0 / 4、うち2件 NOSCRIPT | 2 / 0 / 4、失敗0 |

再接続を検出する時刻は一致しない。C# はバックグラウンドで接続状態を監視する。C++ はスレッド専用の hiredis 接続を同期コマンドの送信前に調べる。再接続の間隔には ConnectTimeout の半分を基準とする乱数を含むため、Redis の再起動をまたぐ特定の1コマンドに成功を保証できない。接続待ちの上限、再起動後の返り値、Lua を再評価できることを比較した。[StackExchange.Redis 2.10.1 の設定](https://github.com/StackExchange/StackExchange.Redis/blob/2.10.1/src/StackExchange.Redis/ConfigurationOptions.cs)・[再接続間隔の実装](https://github.com/StackExchange/StackExchange.Redis/blob/2.10.1/src/StackExchange.Redis/ExponentialRetry.cs)

## 修正

- ストアの Connection が同期コマンドの送信前に切断を検出した場合、SyncTimeout の期限まで物理接続の再確立を試す。未送信のまま期限を過ぎれば StoreRedisConnectionError を返す。待機中に共有のスロット表の mutex を保持しない。
- 送信後に応答を失った場合は通信例外、応答タイムアウトは StoreRedisTimeout、Redis が返したコマンドエラーは StoreRedisServerError。更新が実行済みか不明なコマンドは再送しない。RemoveInvite と renew の呼び出し側の例外処理には変更なし。
- 再接続が成立したとき、当該 socket の script hash を破棄する。実行には既存の SCRIPT LOAD / EVALSHA と、接続中の SCRIPT FLUSH に対する NOSCRIPT 処理を使う。
- 既存の実 Redis の停止試験に、稼働中に作ったストア接続が設定した150 msの期限を待ち、接続例外を返す検査を追加した。低レベルで送信した操作の結果が不明な場合に、その更新を重複実行しない試験も通った。

## 実行の証拠

比較プローブ、実行スクリプトと生ログは開発コンテナの /build/gw-transfer/outage/ に置いた。cs.log、cpp-before.log、cpp-after.log は比較表の元データ。Redis は試験後に削除した。開発コンテナでの主要なコマンドは以下。

~~~sh
cd /build/gw-transfer/outage
bash runner.sh cs "$owned_container_id" host.docker.internal:62086
bash runner.sh cpp-before "$owned_container_id" host.docker.internal:62086
bash runner.sh cpp-after "$owned_container_id" host.docker.internal:62086

cd /build/gw-transfer
cmake --build native --target seamless-gateway seamless_gateway_stores_tests -j2
GW_STORES_REDIS_ROOT=/build/gw-stores/work/redis-root bash work/server-cpp/gateway/tests/compare/stores/errors.sh native/gateway/seamless_gateway_stores_tests
~~~

通常の Redis、停止させる Redis、LOADING を発生させる Redis を1組だけ起動する既存試験。写しでの末尾は以下。

~~~text
[==========] 16 tests from 1 test suite ran. (1097 ms total)
[  PASSED  ] 16 tests.
~~~

PowerShell から単独で起動した E2E。Gateway 2台だけが同じ C++ 実行ファイルを使う。Phase6FailureE2ETests.cs で、最初の配送、停止中の非配送、両 Gateway の生存、同一 Redis endpoint での再接続と両 Zone への join、復旧後の ghost entity 71003 の配送を確認した。

~~~powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-transfer/native/seamless-gateway -ArtifactsName e2e-gw-transfer -Filter 'FullyQualifiedName~Phase6FailureE2ETests.RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart'
~~~

~~~text
Results File: /build/e2e-gw-transfer/results/_e2d05ea8bfed_2026-11-22_22_58_31_net10.0.trx
Passed!  - Failed: 0, Passed: 1, Skipped: 0, Total: 1, Duration: 15 s - Seamless.E2ETests.dll (net10.0)
~~~

## メインループが生き残る経路

### 対象 E2E で実際に発生した例外

C# 版の Gateway 2台に診断用 CLR StartupHook を付け、Redis 例外が投げられた時点のアプリケーション側のスタックを記録した。両プロセスとも RedisConnectionException の呼び出し元は TargetedForwarding.cs:205 の StreamPendingMessages → 187 → 175 → GatewayServer.cs:8474 の DrainTargetedForwarding → 796 の tick だった。GatewayServer.cs:8478–8482 の既存 catch が drain/failed を計上し、ログを出して制御を返す。この実行で RemoveInvite または ownership renew から投げられた Redis 例外の記録はなかった。

C++ 側も、共有ツリーの実行ファイルでメインスレッドの StoreRedis 例外の送出位置を記録し、addr2line で照合した。両台とも stores_connection.hpp の接続前 PING での失敗があり、これは未送信コマンドの接続待ちで再試行された。うち1台はアプリケーションコマンド自身の応答喪失も記録した。stores_connection.hpp:74 → 同289 の raw → stores_stream.cpp:277 の pending 処理 → topology_targeted.cpp:163 の drain → host tick。後者は送信済みのため再送せず、topology_targeted.cpp:182–184 の既存 catch が drain/failed を計上して戻る。処理を継続できたことは、その後の再接続、join、配送まで含む E2E で確認した。投げた全例外を追跡した C# と、メインスレッドの StoreRedis 例外を追跡した C++ では記録対象が異なる。

### 長い停止と ownership renew の処理

接続を350 msの同期期限より長く停止した別試験では、実際の RedisSessionOwnershipStore.TryRenew は接続例外を投げた。同じ store を GatewayServer.cs:6850–6877 の本番 TryRenewSessionOwnership から呼ぶと、既存の catch が owner を default に戻して false を返し、ownership_renew/exception を1増やした。C++ の本番 try_renew_session_ownership（session.cpp:125–134）も、同じ配置で false、owner の初期化、同じ計数の +1 を確認した。

~~~text
C#  down-guard: ok=False default=True metricDelta=1 350ms
C++ down-guard: false 350ms
    owner-default=1 gateway_realtime_effect_failures_total{effect="ownership_renew",reason="exception"} 1
~~~

C# の ownership 喪失時は GatewayServer.cs:6809、6960–6967 の切断へ進む。presence 削除の例外には 6451 に既存の catch があり、party 切断（6458 → PartyService.cs:461）の RemoveInvite にはない。C++ の recovery_disconnect.cpp:122–125、133、social_party.hpp:55–57 も同じ境界を持つ。旧 C++ では停止中の各 Redis 操作が即座に失敗し、切断処理が再起動前にこの無保護の RemoveInvite まで到達した。修正後の短時間停止では接続待ちの後に処理が再開でき、そこでの例外は観測されていない。長期停止中に直接 RemoveInvite を呼べば、現在も両実装とも接続例外を呼び出し元に返す。任意の長さの停止でこの切断経路が必ず生き残る保証はない。

同じ比較で presence、guild invite、party、chat rate limit、ghost の各ストアの代表操作も実行した。停止中は C# が350–353 ms、C++ が350 msで接続例外。復旧後は両方とも presence / guild invite / party の未登録検索が false、chat の許可が true、ghost の履歴参照が false だった。各メソッドの全引数・全失敗分類の網羅試験は行っていない。

## 共有ツリーと追加トレースの結果

~~~sh
cmake --build /build/gw-transfer/shared --target seamless-gateway seamless_gateway_stores_tests -j2
GW_STORES_REDIS_ROOT=/build/gw-stores/work/redis-root bash /src/server-cpp/gateway/tests/compare/stores/errors.sh /build/gw-transfer/shared/gateway/seamless_gateway_stores_tests
~~~

~~~text
[115/117] Linking CXX executable seamless-gateway
[117/117] Linking CXX executable gateway/seamless_gateway_stores_tests
[==========] 16 tests from 1 test suite ran. (1060 ms total)
[  PASSED  ] 16 tests.
~~~

共有ビルドの警告は0件。呼び出し側の session / social / recovery / topology および C# ソースの変更は0件。比較に使ったコード・ログは /build/gw-transfer/outage/matrix/ と /build/gw-transfer/outage/trace/ に保存した。追加トレース用の一時コードはストアの製品ビルドには含まれない。

~~~powershell
./server-cpp/tools/dev.ps1 --docker-socket bash /build/gw-transfer/outage/trace/run.sh
~~~

~~~text
C#  Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1, Duration: 25 s   _8b8d69262920_2026-11-22_23_12_41_net10.0.trx
C++ Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1, Duration: 12 s   _8b8d69262920_2026-11-22_23_12_56_net10.0.trx
~~~

## 初回 Lua の SyncTimeout と複数応答（追加レビュー）

専用 Redis の前に RESP プロキシを置き、SCRIPT、EVAL、EVALSHA の各送信だけを 700 ms 遅らせた。C# はプロジェクトと同じ StackExchange.Redis 2.10.1、C++ は Gateway の store_detail::Connection。更新には `return redis.call('INCR',KEYS[1])` を使い、呼出元の成否と、プロキシを通さない別接続から読んだ最終カウンターを別々に記録した。

|条件（SyncTimeout 1000 ms）|実 C#|修正後 C++|最終カウンター（C# / C++）|
|---|---|---|---|
|初回の同期 Lua|1005 ms で RedisTimeoutException|1005 ms で StoreRedisTimeout|1 / 1|
|warm 状態で SCRIPT FLUSH 後の同期 Lua|1701 ms で RedisTimeoutException|1707 ms で StoreRedisTimeout|2 / 2（warm-up が 1）|
|warm 非同期バッチ 4 件|受理フラグ 1100|1100|5 / 5（warm-up が 1）|
|cold 非同期バッチ 4 件|1000|1000|4 / 4|
|SCRIPT FLUSH 後の非同期バッチ 4 件|0000|0000|3 / 3（warm-up が 1）|
|正常な 256 バイト GET 応答を 64 バイトずつ 350 ms 間隔で転送|1000 ms で RedisTimeoutException|StoreRedisTimeout。続く明示的な GET が同じ値を返す|読み取りのみ|

修正前の初回 Lua は同じプロキシで 1400 ms 後に成功した。修正後、初回の SCRIPT LOAD とスクリプト本文付き EVAL は C# と同じ順で一括送信され、両応答の待ち時間に一つの単調時計の期限を適用する。タイムアウト後にカウンターが 1 になるのは、既に送った更新が Redis で一度だけ実行されたため。未知の結果の再送は行わない。EVALSHA が NOSCRIPT を明示的に返した場合だけ、安全に本文で再試行できる。C# の実測ではこの再試行自体には新しい SyncTimeout があり、元の EVALSHA の 700 ms と再試行の約 1000 ms の合計になった。再試行の中の LOAD と EVAL では期限を取り直さない。

点検・修正した待ちの一覧は以下のとおり。

- 接続待ちは再接続前からの絶対期限を connect・AUTH・PING・SELECT と後続送信に引き継ぐ。送信できないまま期限切れなら StoreRedisConnectionError。送信後の I/O タイムアウトは StoreRedisTimeout、接続喪失は StoreRedisConnectionError。アプリケーションに対する Redis のエラー応答は StoreRedisServerError として区別する。
- 同期 Lua の初回 LOAD と EVAL、ハッシュが使える EVALSHA、明示的な NOSCRIPT 後の再読み込みを確認。再接続の握手が成功した時点で socket の SHA キャッシュを消し、新しい接続へ読み込む。
- raw コマンドの書き込み、複数回に分かれる受信、パイプラインの複数応答は、各 socket I/O の直前に同じ期限までの残り時間を設定する。読み残した応答や未送信のバッファーを次の操作で流用しないよう、期限切れ・I/O エラー時は接続を破棄する。
- RedisGhostTopology.PublishBatch は C# で ScriptEvaluateAsync を全件発行してから結果を読む。AsyncTimeout（既定は SyncTimeout）を過ぎたタスクを既定 1 秒の heartbeat で期限切れにするため、同期呼び出しと同じ 1000 ms で全バッチを打ち切る挙動にはならない。各項目に発行時の期限を持たせ、先行応答や NOSCRIPT の処理で後続項目の期限が延びないようにした。失敗項目は false のまま、期限内に受け取った項目の結果は保持する。カウンターが示すとおり、false でも送信した変更が Redis に達している場合がある。
- heartbeat のちょうど境界で発行した cold バッチは C# 実測でも時刻の揺れで先頭が成功・失敗の両方になった。固定試験では接続後に 150 ms 待ち、境界から離して比較した。タイマーの位相や OS のスケジューリングによるミリ秒単位の一致は保証しない。

元の C# の確認は tests/compare/stores/DeadlineComparison.cs と、C++ と共通の delay_proxy.pl で再実行できる。専用 Redis を用意し、`perl delay_proxy.pl 16382 <Redisのアドレス> <遅延フラグファイル>` を起動して、`dotnet GatewayServer.Tests.dll deadlines 127.0.0.1:16382 <Redisのアドレス> <同じフラグファイル>` を実行する（GatewayServer.Tests.dll は StoresReference.csproj の成果物）。実行ログは /build/gw-recovery/redis-deadline/oracle-final.log。C++ の比較詳細は同ディレクトリの after.log。

最終の共有ツリーで次を実行した。

```sh
cmake --build /build/gw-recovery --target seamless-gateway seamless_gateway_stores_tests -j2
GW_STORES_REDIS_ROOT=/build/gw-stores/work/redis-root bash /src/server-cpp/gateway/tests/compare/stores/errors.sh /build/gw-recovery/gateway/seamless_gateway_stores_tests
```

出力末尾は `[  PASSED  ] 18 tests.`（20.382 秒）。既存 16 件と追加の Lua・分割応答の 2 件を、停止用・LOADING 用・通常用を分けた実 Redis で実行し、スキップはなかった。ログは /build/gw-recovery/redis-deadline/shared-checked-build.log と shared-checked-tests.log。

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-recovery/seamless-gateway -ArtifactsName e2e-gw-redis-deadline -Filter 'FullyQualifiedName~Phase6FailureE2ETests.RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart'
```

Gateway のみ C++ にして Redis 障害 E2E を実行した。最終ビルドでは `Failed: 0, Passed: 1, Skipped: 0, Total: 1, Duration: 11 s`。TRX は /build/e2e-gw-redis-deadline/results/_874677a84f9c_2026-11-23_05_04_49_net10.0.trx。
