# 公開型と分類

後続の再接続修正で StoreRedisConnectionError と StoreRedisTimeout が追加された。以下はその修正前の検証記録。[停止・再起動での比較と現在の分類](stores_outage_report.md)

**StoreRedisServerError** は std::runtime_error 派生で、アプリケーションコマンドに対する Redis のエラー返信を表す。code() は先頭トークン（LOADING、WRONGTYPE、ERR など）を返す。接続時の AUTH・PING・SELECT の失敗や、切断・期限切れで返信を受けなかった場合は std::runtime_error として伝播する。両者を区別する必要がある実運転の分岐は 2 箇所。StoreRedisTimeout / StoreRedisTransientConnection は公開しなかった。

| C# の分岐 | 実運転での呼び出し元 | C++ |
|---|---|---|
| RedisGuildInviteStore.cs:78–79 の catch (RedisServerException) | GatewayExecutableRun.cs:148 → GatewayComposition.cs:189、GatewayServer.cs:3932 → RemoteGuildGatewayBridge.cs:732 の TryIssue | stores_redis.cpp の TryIssue は StoreRedisServerError を false に変換する。ソケット障害・タイムアウトはこの catch を通過する。 |
| TargetedForwarding.cs:448–451 の catch (RedisServerException) when 本文に BUSYGROUP を含む | GatewayComposition.cs:191 → TargetedForwarding.cs:157–158 の reliable / movement group の作成 | RedisSocket::ensure_group はエラー返信本文の BUSYGROUP を大文字小文字を区別して調べる。他のサーバーエラーは StoreRedisServerError を投げる。 |
| InviteSweepMaintenance.cs:20–24 の RedisTimeoutException と FailureType フィルター | 本番 GatewayServer 内に呼び出し元は 0。GatewayServer.Tests/InviteSweepMaintenanceTests.cs:4 は別名で参照し、16・18・20・29・30・38・49・57・64 行でヘルパーを呼ぶ | 対象外。5 種は UnableToResolvePhysicalConnection、SocketFailure、SocketClosed、UnableToConnect、Loading。 |
| GatewayServer.cs:8590–8605 の catch (Exception) | 711 → 8568–8588 の本番 sweep が party → guild の順で各々を呼ぶ | social は例外の種類によらず各失敗を計測して続行する契約。 |

C# 本番ソースを Redis の例外型名、FailureType、catch / when で調査した。GatewayComposition.cs:177 は接続・PING を含む起動時の全例外をラップする。LifecycleRecoveryProgressClient.cs:655 はタスクの WaitAsync が対象で、Redis 例外の分岐に該当しない。C++ の session.cpp:75、92、topology_targeted.cpp:66、85 などの既存 catch (const std::exception &) は両種を捕捉する。利用側の catch に変更はない。

LOADING は応答の文脈を区別する。StackExchange.Redis 2.10.1 の通常コマンドの ResultProcessor はサーバー例外を作り、接続確認の TracerProcessor は Loading を接続障害として記録する。C++ も接続確立時のコマンドと、それ以後のコマンドで応答の判定を分けた。[StackExchange.Redis 2.10.1 の実装](https://github.com/StackExchange/StackExchange.Redis/blob/2.10.1/src/StackExchange.Redis/ResultProcessor.cs)

## 実行した検証

開発コンテナの専用コピー /build/gw-stores/work/server-cpp で先に検証した。変更元 4 ファイルの sha256sum -c が全件 OK で、新規スクリプトは共有側に存在しないことを確認して反映した。共有ツリーの検証も同じスクリプトを使う。

```sh
cmake --build /build/gw-stores/work/build --target seamless_gateway_stores_tests -j2
GW_STORES_REDIS_ROOT=/build/gw-stores/work/redis-root bash /build/gw-stores/work/server-cpp/gateway/tests/compare/stores/errors.sh /build/gw-stores/work/build/gateway/seamless_gateway_stores_tests
cmake --build /build/gw-stores --target seamless-gateway seamless_gateway_stores_tests -j2
GW_STORES_REDIS_ROOT=/build/gw-stores/work/redis-root bash /src/server-cpp/gateway/tests/compare/stores/errors.sh /build/gw-stores/gateway/seamless_gateway_stores_tests
```

- Redis を実際に SHUTDOWN NOSAVE し、既存 socket の切断と次の操作での再接続拒否を確認した。
- Lua がカウンタを更新した後の応答を遅らせ、同期タイムアウトをサーバー返信として捕捉しないこと、および再送が発生せず更新回数が 1 回であることを確認した。
- Redis 7 の RDB を 4,096 キーから作り、key-load-delay を付けて再起動した。hiredis の生の PING が実際に LOADING を受け取った直後、RedisSocket の接続確認がアプリケーションのサーバーエラーと区別されることを確認した。
- 接続確立後の実 Redis の EVAL エラー返信で LOADING / WRONGTYPE / ERR のコードを照合した。既存ストリームの XGROUP CREATE は成功として継続し、文字列キーの XGROUP CREATE はサーバーエラーを伝播した。

専用コピーの実行末尾は `[==========] 16 tests from 1 test suite ran. (1064 ms total)`、`[  PASSED  ] 16 tests.`。

共有ツリーでは `[131/133] Linking CXX executable seamless-gateway` と `[133/133] Linking CXX executable gateway/seamless_gateway_stores_tests` を確認した。試験末尾は `[==========] 16 tests from 1 test suite ran. (1301 ms total)`、`[  PASSED  ] 16 tests.`。
