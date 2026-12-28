# Gateway stores 移植・検証記録

## 原典と実装

行は SOURCE-MAP に記載された C# 原典の範囲。単位内の受信登録は下表の後に示す。

| C# ファイル | 行 | C++ 側の担当 |
|---|---:|---|
| IChatRateLimitStore.cs | 1–48 | stores.cpp のメモリ内の窓と forget、stores_redis.cpp の Redis sorted set |
| IGuildInviteStore.cs | 1–260 | stores.cpp の発行・期限・置換・承諾の確保と確定、stores_validation.hpp の検査 |
| IGuildStore.cs | 1–458 | stores.cpp の所属・招待・スナップショット・revision |
| IPartyStore.cs | 1–437 | stores.cpp と stores_redis.cpp のメンバー、リーダー、招待、revision 付き書き込み |
| ISessionDirectory.cs | 1–81 | stores.cpp の参照照合、スナップショット、削除スロット再利用 |
| ISessionOwnershipStore.cs | 1–344 | stores.cpp と stores_redis.cpp の取得・更新・zone 保持更新・照会・解除・所有一覧 |
| RedisGuildInviteStore.cs | 1–190 | stores_redis.cpp と stores_scripts.hpp の Lua と正確な revision 文字列 |
| RedisRealtime.cs | 1–854 | stores_redis.cpp、stores_chat.cpp、stores_realtime.hpp、stores_scripts.hpp の ownership、presence、rate limit、realtime chat、party |
| StoreConcurrency.cs | 1–43 | stores_social.hpp の StoreWriteOutcome と stores.hpp の StoreRetry |
| GatewayComposition.cs | 157–240 の store 選択部分 | register_stores、make_in_memory_stores、make_redis_stores |
| PartyRealtime.cs・GuildRealtime.cs | Redis bus 部分 | stores_redis.cpp と stores_realtime.hpp |
| TargetedForwarding.cs・RedisGhostTopology.cs・GatewayGhostTopologyCoordinator.cs | publisher、consumer、Redis adapter、zone epoch の契約 | stores_stream.cpp、stores_ghost.cpp、stores_topology.hpp |

| 受信・起動口 | SOURCE-MAP の割当 | 登録 |
|---|---|---|
| Client / Zone / control の packet handler、GatewayServer.cs の行範囲 | stores は 0 件 | 0 件 |
| Redis Pub/Sub | chat、party、guild | Redis composition がそれぞれ prefix + `:realtime:chat`、`:realtime:party`、`:realtime:guild` を購読 |
| composition の寿命 | stores | register_stores で Start::stores と Stop::stores を登録 |

Redis の通常コマンドは呼出スレッドごとに接続を持つ。購読は専用接続からキューへ積み、drain が呼出元で処理する。Lua は SCRIPT LOAD と EVALSHA を使う。キャッシュ消失の明示応答で再ロードする。所有権を確定する操作は同期で完了する。実 Redis を使う構成でも session directory と guild 本体は C# と同じプロセス内の実装。ghost の調停・packet 転送可否・social のサービス処理は利用側が担当する。

## ビルドと試験

開発用コンテナで通常は /build/gw-stores、ASan/UBSan はその下の asan を使用。CMake キャッシュで構成 `common;lnl;netpacket;gameshared;gateway` を確認した。sanitizer 側の stores.cpp のコンパイルオプションは `-fsanitize=address,undefined -fno-omit-frame-pointer`。

```powershell
./server-cpp/tools/dev.ps1 cmake --build /build/gw-stores --target seamless_gateway_stores_tests seamless_gateway_stores_compare -j3
./server-cpp/tools/dev.ps1 cmake --build /build/gw-stores --target seamless-gateway -j4
./server-cpp/tools/dev.ps1 cmake --build /build/gw-stores/asan --target seamless_gateway_stores_tests -j2
./server-cpp/tools/dev.ps1 dotnet build /src/server-cpp/gateway/tests/compare/stores/StoresReference.csproj --artifacts-path /build/gw-stores-ref --no-restore -v:q
./server-cpp/gateway/tests/compare/stores/compare.ps1
```

.NET 参照コンソールのビルド末尾は `Build succeeded. 0 Warning(s) 0 Error(s)`。上の比較コマンドは専用 Redis 7 を起動し finally で破棄する。DB 0・1 に各言語で初期状態を書いた後、言語を交換して継続する。比較対象はキー名、型、hash/string/zset/stream の内容。ランダムな message GUID と Redis が割り当てた Stream ID を正規化し、Stream の JSON は Redis に保存した文字列をそのまま比較する。zone registry を用意した ghost 配信と、非 ASCII を含む chat・party・guild Pub/Sub は別プロセスで両方向を検証した。

```text
33 compiled C# Lua constants match
cs memory 17 1 1
cpp memory 17 1 1
cs faults 17 1 1
cpp faults 17 1 1
cs acquire 17 1 1
cpp acquire 17 1 1
Initial keys, types, and contents match
cpp continue 17 1 1
cs continue 17 1 1
Cross-language continuation keys, types, and contents match
ghost 1
ghost 1
ghost 1
ghost 1
buses 1 1 1
buses 1 1 1
Raw Redis chat, party, and guild payloads match
```

## 利用側への連絡・確認範囲

- 公開契約は stores.hpp と、そこから取り込む stores_social.hpp、stores_topology.hpp。テストは make_in_memory_stores で取得した Stores の任意のフィールドを交換して install_stores で注入する。session の参照所有者は directory からの登録解除までオブジェクトを生存させる。Redis 構成でだけ targeted publisher / consumer と ghost / zone epoch が入る。
- 初版の公開宣言への追加は Redis factory の gateway ID と任意の GatewayMetrics ポインタ、ghost の Stream entry decoder、stores_chat.hpp の router と dispatch。共通ヘッダへの追加は許可された Ports::stores と前方宣言。host の Start / Stop と transient_state の順序は共通担当が整備した。
- 単独テストターゲットには seamless_gateway_stores をリンクできる。Pub/Sub の drain はメインスレッドで呼ぶ。session directory のポインタ列は作成時のスナップショットで、セッション自体の寿命は延長しない。
- C# の StackExchange.Redis が受理する構成文字列と故障時タイミングの全組合せは揃っていない。実測対象は単一 Redis 7 の直接接続。複数 endpoint・Cluster の redirect・Sentinel の切替に未対応。TLS のクライアント証明書認証、破損した入力・null と空配列の全組合せ、消失応答に対する C# 側の同条件実験は未検証。
- 既存 C# / Unity のファイル変更はない。C# 比較コンソールは tests/compare/stores 以下。C# の全ホスト・認証・UDP ケースはこの単位の単体試験件数に含めていない。

## 単体試験と Redis 障害

使い捨て Redis の IP を ip として、通常と sanitizer の各ビルドのテストを起動した。

```powershell
./server-cpp/tools/dev.ps1 env "GW_STORES_TEST_REDIS=${ip}:6379" "GW_STORES_DEDICATED_REDIS=${ip}:6379" /build/gw-stores/gateway/seamless_gateway_stores_tests
./server-cpp/tools/dev.ps1 env "GW_STORES_TEST_REDIS=${ip}:6379" "GW_STORES_DEDICATED_REDIS=${ip}:6379" /build/gw-stores/asan/gateway/seamless_gateway_stores_tests
```

通常は `[==========] 13 tests from 1 test suite ran. (1201 ms total)`、ASan/UBSan は `[==========] 13 tests from 1 test suite ran. (1087 ms total)`、いずれも末尾は `[  PASSED  ] 13 tests.`。通常・ASan/UBSan・専用の写しの最終ビルドログ（published.log、asan/published.log、work-verify.log）の warning: は各 0 件。

境界値は lease の厳密な失効時刻、古い fence での更新・解除、guild invite の 2^53 超の revision と Int64 上限、directory の参照同一性と列挙順、membership の競合を含む。Redis の SCRIPT FLUSH 後に同じ接続で再評価し、CLIENT KILL 後に別操作で再接続した。応答喪失試験では Lua がカウンタを更新した後に同期応答を遅延させ、クライアントのタイムアウト後に別接続でカウンタが一度しか増えていないことを検査した。

TLS 試験は有効期間 1 日のテスト用サーバー証明書と専用 Redis の tls-port 6380 を使用。`SSL_CERT_FILE` で信頼する証明書を指定し、`ssl=true,sslHost=store-test` の接続で比較 CLI の acquire と continue がともに `17 1 1` を返した。証明書と Redis は実行後に破棄した。

比較コンソールは C# アセンブリの private const string を reflection で取得し、stores_scripts.hpp の raw string 33 本と文字列一致を確認する。キーの照合に加え、両言語が生成した三つの Pub/Sub チャネルの生バイトを C# 購読者が収集して cmp で比較した。Redis 接続を失う前後の lookup と SCRIPT FLUSH 後の renew は C#・C++ ともに同じ zone と fence を返した。

設計書と C# について、今回照合した store 選択、キー生成、チャネル、Lua、受信担当の間で矛盾は検出していない。範囲外の全 Gateway ハンドラと C# テスト群の全行については、この結果から等価性を判定できない。

全体ビルドは共有ツリーの他単位の変更中に progress/placement/admin と EventPolicy のリンク未解決で一度ずつ止まった。定義の反映後に同じビルド先で再実行し、/build/gw-stores/link.log の末尾は `[81/82] Linking CXX static library gateway/libseamless_gateway.a`、`[82/82] Linking CXX executable seamless-gateway` となった。

## E2E

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-stores/seamless-gateway -ArtifactsName e2e-gw-stores -Filter TwoGatewaysAndTwoZoneManagers_StartWithSharedExternalStores
```

```text
Results File: /build/e2e-gw-stores/results/_b12ac16529d2_2026-11-22_16_37_13_net10.0.trx
Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 10 s - Seamless.E2ETests.dll (net10.0)
```

C++ Gateway 2 台と C# ZoneManager 2 台が起動した状態で、Gateway の UDP ポートおよび metrics ポートの分離を検証する既存の E2E。

## Targeted forwarding の追加公開

C# の TargetedForwardingOptions、TargetedForwardEnvelopeValidator.IsValid / ValidateForPublish、RedisTargetedForwardPublisher / Consumer の明示引数コンストラクタに対応した。stores.hpp から TargetedForwardingOptions、TargetedForwardEnvelopeValidator、make_redis_targeted_forward_publisher と make_redis_targeted_forward_consumer を使える。consumer 名を省略する既存の production composition は従来どおり gateway ID と GUID を結合する。

max_stream_length は XADD の正確な上限と movement キャッシュの上限、max_payload_bytes は publish と読み出し時の検証に反映する。max_age、pending_idle、dedupe_ttl の既定は 30 秒、5 秒、10 分。pending_idle は XPENDING / XCLAIM と reliable の head-of-line 判定に共通で使う。独立した consumer の名前が XPENDING に記録され、2 秒設定では引き継がず、0ms 設定で取得できることを試験した。

確認前の編集は /build/gw-stores/work/server-cpp の写しで行った。独立構成 /build/gw-stores/work/build でコンパイルし、専用 Redis の実試験で `[  PASSED  ] 13 tests.` を確認。共有側の stores.hpp、stores_stream.cpp、stores_test.cpp の元ファイルを sha256sum -c で照合して 3 件とも OK を確認後、公開契約、定義、テストの順に反映した。

共有ツリーへの反映直後の確認は `./server-cpp/tools/dev.ps1 cmake --build /build/gw-stores --target seamless-gateway seamless_gateway_stores_tests seamless_gateway_stores_compare -j2`。/build/gw-stores/published.log の末尾に `[98/104] Linking CXX executable seamless-gateway`、`[102/104] Linking CXX executable gateway/seamless_gateway_stores_tests`、`[104/104] Linking CXX executable gateway/seamless_gateway_stores_compare`。

追加公開後に通常単体 → C# 比較 → 指定 E2E → sanitizer ビルドと単体の順に直列で再実行した。各実行直前のコンテナ内 free -h の available は順に 17、16、16、15、14 GiB。上の比較出力、TRX、13 件の結果はいずれもこの最終実行のもの。終了時に docker ps で本担当の作業名・起動コマンドに合致する実行中のコンテナは 0 件だった。
