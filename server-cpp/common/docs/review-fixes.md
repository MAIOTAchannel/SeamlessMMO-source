# common の HTTP と gRPC-Web レビュー対応

## API と既定値

- `HttpServerOptions` の TLS ハンドシェイクは 10 秒、要求ヘッダは 30 秒、keep-alive は 130 秒、要求本文と返信はそれぞれ最低 240 バイト/秒・猶予 5 秒。各 `HttpDataRate.bytes_per_second=0` で速度制限を無効化できる。要求行 8192 バイト、ヘッダ全体 32768 バイト、ヘッダ数 100。同時接続は既定で無制限。停止期限は 30 秒。
- 同じ `HttpServerOptions` の `workers` はネットワーク I/O 用で既定 1。通常枠は `handler_workers=4`、`handler_queue_limit=128`、ヘルス枠は `health_workers=2`、`health_queue_limit=16`。各枠の待ち行列が満杯なら 503。従来の `route()` で登録した GET `/`、`/healthz`、`/readyz`、`/health`、`/health/guild` はヘルス枠に入り、任意のパスは `route_with_options(..., {.health_check = true})` で指定できる。ヘッダおよび本文のミドルウェアは一致経路の枠で実行する。`/metrics` は通常枠。
- `current_http_route()` はヘッダ段階とハンドラから一致したメソッド・登録パターン・復号済みパラメータを取得する。戻り値と参照はコールバック内限り。`current_http_connection()` と既存ミドルウェアのシグネチャは従来どおり。`route_with_limit()` または `route_with_options()` で本文上限を登録できる。優先順位はヘッダミドルウェアの個別指定、経路の指定、サーバーの既定値の順。
- `HttpServer::stop()` は期限で残っている接続を閉じて I/O スレッドを合流する。既存の同期コールバックが期限後も走る場合に備え、状態を共有所有するか、既存の参照キャプチャを使うサービスは状態の破棄前に `stop()` 後の `wait_for_handlers()` で合流できる。この明示待機はネットワーク停止期限を超える場合がある。
- `GrpcReceiveOptions.max_message_size` の既定は復号後の 4194304 バイト。`register_grpc_web()` および `register_grpc_unary()` の追加オーバーロードで上書きできる。経路の HTTP ボディ枠は binary/text のオーバーヘッド用に自動設定するため、サービスのヘッダミドルウェアは gRPC 経路を一般の JSON 本文上限で上書きしないようにする。
- `HttpCall.cancellation` は既定で取り消しなし。`HttpCall.send_grpc_timeout` は既定で true。false は提供済みヘッダを含め `grpc-timeout` を送らない。`no_timeout{-1}` は通信タイマーを使わず、0 は即時失効、それ以外の負数は無効な引数。HTTP では `operation_canceled`、gRPC-Web ではステータス 1 を返す。`HttpClientPool(16, 32)` で Gateway の実行 16・待機 32 を明示でき、満杯は `no_buffer_space`。プールは破棄時に待機中・進行中を取り消し、コールバック完了まで待つ。

## C# 実測

- ASP.NET Core 10 の `KestrelServerLimits`、`TlsHandshakeCallbackOptions` と `HostOptions` の既定値をコンテナ上の C# から取得した。要求行 8192 バイトで 404 に到達し 8193 バイトで 414、ヘッダ 32768 バイトで 200、32769 バイトまたは 100 件超で 431。C++ テストで同じ境界と応答を確認した。
- Grpc.AspNetCore 2.80 / Grpc.AspNetCore.Web で binary・text ともに 4194304 バイトは HTTP 200 / grpc-status 0、4194305 バイトは HTTP 200 / grpc-status 8。文言は `Received message exceeds the maximum configured message size.`。Grpc.Net.Client.Web 2.80 の deadline 指定なしで `grpc-timeout` が送られないことも C# で捕捉した。既存の C++ と C# の双方向 binary/text および HTTPS 信頼の相互運用スクリプトも再実行した。
- Kestrel の負荷時のタイマー発火精度、送受信量の計測単位の完全な同一性、実運用ネットワークでの負荷試験は今回の照合範囲外。C++ の実ソケットで低速ヘッダ・本文、読まないクライアント、keep-alive、TLS、停止を試験した。

## 利用側への適用

- Auth、ZoneManager、Progress のヘッダミドルウェアは `current_http_route()` の登録パターンを参照し、一般 API の本文上限を `route_with_limit()` に置ける。メトリクスは通常枠、軽いヘルスチェックはヘルス枠を使う。ZoneManager では gRPC の受信上限が必要なら登録時に指定する。
- Gateway の progress 呼び出しは呼び出し側の stop token と `HttpClientPool(16, 32)` を使い、placement の ReleaseZone は `timeout=no_timeout` と `send_grpc_timeout=false` を併用できる。Gateway の各呼び出し側は取り消し時も完了コールバックで枠を返す。
- 共通して、停止期限までに終わる協調的なハンドラが望ましい。期限後も続き得る処理では参照キャプチャの生存期間を上記の方法で管理する。

```text
defaults 30 130 8192 32768 100 True
rates 240 5 240 5
TLS 10 shutdown 30
Grpc.Net.Client: grpc-timeout absent (deadline omitted)
line boundary 8192 HTTP/1.1 404 Not Found
line boundary 8193 HTTP/1.1 414 URI Too Long
headers boundary 32768 HTTP/1.1 200 OK
headers boundary 32769 HTTP/1.1 431 Request Header Fields Too Large
count HTTP/1.1 431 Request Header Fields Too Large
binary 4194304: HTTP 200 grpc-status 0
binary 4194305: HTTP 200 grpc-status 8 Received message exceeds the maximum configured message size.
text 4194304: HTTP 200 grpc-status 0
text 4194305: HTTP 200 grpc-status 8 Received message exceeds the maximum configured message size.
```

## ビルドと試験の末尾

隔離コピーの最終構成。common の 36 件には今回追加した 14 件と、共有ツリーに並行して追加された .NET 辞書の試験 6 件が含まれる。サービス試験は専用 Redis を使用した。

```text
[9/9] Linking CXX executable common/seamless_common_tests
common      100% tests passed, 0 tests failed out of 36
auth        100% tests passed, 0 tests failed out of 16
zonemanager 100% tests passed, 0 tests failed out of 29
progress    100% tests passed, 0 tests failed out of 10
gateway     100% tests passed, 0 tests failed out of 36
```

```text
ASan + UBSan
100% tests passed, 0 tests failed out of 36
Total Test time (real) = 14.50 sec

TSan
100% tests passed, 0 tests failed out of 36
Total Test time (real) = 17.43 sec
```

TSan は開発コンテナ内で `setarch x86_64 -R` を許可するコンテナ設定で実行した。ホスト設定の変更は不要だった。

利用側の CMake 構成は `-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;auth;zonemanager;progress;gateway`。C# の照合は `dotnet /build/common-ref/limits/bin/Debug/net10.0/interop.dll limits`。最初の共有ツリーは 2026-11-22 23:54:24 JST にレビュー時の `http.cpp` でビルドを復旧し 16 件全通過を確認した。

クライアント側は 2026-11-23 00:24:30 JST に先行反映し、00:26:32 JST に共有ツリーで再確認した。

```text
[32/32] Linking CXX executable common/seamless_common_tests
100% tests passed, 0 tests failed out of 28
Total Test time (real) = 1.40 sec
```

サーバー側は 2026-11-23 00:26:40 JST に共有ツリーへ反映し、タイムスタンプを更新して再コンパイルを確認した。00:29:23 JST に共有ツリーで警告なしのビルドと試験が終了した。

```text
-- Build files have been written to: /build/common
[31/31] Linking CXX executable common/seamless_common_tests
100% tests passed, 0 tests failed out of 36
Total Test time (real) = 4.74 sec
```

共有ツリーの相互運用スクリプトは終了コード 0。C# の最終ビルドで `limits` モードも再実行し、上記の既定値・境界値・ヘッダ結果を再現した。

```text
C++ to C# binary: OK
C++ to C# text: OK
C++ HTTPS: trusted peer accepted and untrusted peer rejected
```
