# Gateway topology 移植と検証

## 実装・所有権

| C# 正本 | C++ の対応 |
| --- | --- |
| GatewayGhostTopologyCoordinator.cs 7–69 | stores_ghost.cpp の Redis epoch store。topology.cpp の verify_zone_registration が manager、zone 名、runtime ID、期待 generation を照合する。 |
| 同 70–343 | topology.cpp の登録、2 種類の lease、global snapshot の検証と一括更新、照合、削除。snapshot_global は ID 順の所有コピーを返す。resolve_global は Ordinal の一意一致を返す。 |
| 同 344–499 | topology.cpp の正規化、位置の coalescing、16,384 組の上限、32 件ずつ・10 ms の flush、remove 時の保留解除。C# のテスト用の同期 PublishUpdate は、C++ では実プロセスと同じ受信・flush 経路を通して検証した。 |
| 同 500–937 | topology.cpp の 250 ms tick、relay と delivery の更新・失効、読み直し上限、cursor と履歴を用いる回復、256 件分割の snapshot。topology_codec.hpp が内部 payload と stream identity を処理する。 |
| GhostRelayRouter.cs 1–130 | topology_router.cpp / .hpp。UInt64 の半範囲比較、重複排除、remove の watermark、snapshot の一括適用・retry、未同期経路の回復。 |
| RedisGhostTopology.cs 1–261 | stores 担当の stores_ghost.cpp にある同一 Redis hash slot の epoch・fence・lease、data / control stream を利用。router で期限・authority を再照合する。 |
| TargetedForwarding.cs 1–537 | stores 担当の stores_stream.cpp の publisher、consumer group、pending reclaim、重複排除、movement の watermark、XACK を利用。reliable の retry は後続を止める。movement は preflight 後に候補を選び、受理時だけ watermark を進める。 |
| 同 538–566、GatewayServer.cs 8313–8567 | topology_targeted.cpp の所有者・fence・zone・transfer・接続の preflight、送信直前の再照合、宛先選択と指標。pending の信頼配送は共通 buffer_pending_zone_binding_payload を使う。 |
| ZoneAdjacency.cs 1–93、GatewayServer.cs 7528–7717 | topology.cpp の登録済み隣接辺・隔離・StarterTown 判定、ZoneTable の ID 索引の .NET 列挙順、登録時の原点による座標変換、ZoneManager discovery。 |

Ports が topology の可変状態を所有する。RPC ワーカーに渡す情報はアドレス値と cancellation token。結果をメインループで取得して検証し、成功時に snapshot を入れ替える。host の順序は targeted → ghost_refresh → admin_refresh → ghost_drain → lease_renewal。housekeeping に追加処理はない。停止時は relay → delivery の順で lease を解放する。

## 受信登録

| GatewayServer.cs の登録行 | パケット | C++ |
| --- | --- | --- |
| 932 | EntityGhostUpdatePacket | topology.cpp 658 行、register_topology → direct / pending |
| 933 | EntityGhostRemovePacket | topology.cpp 678 行、register_topology → direct / removal |
| 937 | TargetedPacket | topology_targeted.cpp 141 行、register_targeted_forwarding → receive → ローカル送信、pending のバッファ、または remote publish |
| 938 | TargetedMovementSnapshotPacket | topology_targeted.cpp 143 行、register_targeted_forwarding → receive → Sequenced または remote publish |

4 件とも共通 control processor に対応する client 1、zone 1、zone 2 に登録し、入口で登録済み zone peer を照合する。remote movement の client 送信は channel 2 Sequenced、reliable は channel 0 ReliableOrdered。ghost は zone の control で送る。

## 検証

### C++ 通常ビルドと単体試験

開発用コンテナの隔離コピーで次を実行した。実 Redis 7.4.11 はこの試験のコンテナ内、127.0.0.1:6399 でのみ起動し、PING が PONG になってから試験を開始した。各テストが専用 prefix を使用する。

```sh
cmake -S /build/gw-topology/work/server-cpp -B /build/gw-topology/check -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway'
cmake --build /build/gw-topology/check --target seamless-gateway seamless_topology_tests seamless_topology_targeted_tests -j2
export GW_STORES_TEST_REDIS=127.0.0.1:6399
cd /build/gw-topology/check/gateway
./seamless_topology_tests
./seamless_topology_targeted_tests
```

```text
[==========] 39 tests from 4 test suites ran. (3979 ms total)
[  PASSED  ] 39 tests.
[==========] 12 tests from 2 test suites ran. (107 ms total)
[  PASSED  ] 12 tests.
```

TargetedForwardingTests の 13 メソッドのうち、route validator のケースは TopologyGhost.RouteValidatorRequiresCurrentOwnerFenceZoneAndTransferBeforeAck で検査した。残り 12 件は targeted 専用バイナリにある。ghost 系には relay / delivery の競合取得・失効、古い fence の拒否、pending 容量、更新の同一キー置換、bus 読み込み間の所有者交代、lease 照会回数の上限、欠番・snapshot 中断からの回復、retry 後の一括適用、削除・再追加後の ID 辞書順を含む。Redis の実時刻が必要な lease 失効試験と、Gateway tick の期限を fixture の時計で進める試験を分けた。

共有ツリーでは、共通部分の送信 API の反映後と引き継ぎのテスト追加後に以下を実行した。共有の `seamless-gateway` までリンクし、`/build/gw-topology/resume-link.log` の `warning:` は 0 件。専用出力での初回 51 件に、直列化失敗と引き継ぎの 4 ケースを加えた。

```sh
cmake --build /build/gw-topology --target seamless-gateway seamless_topology_tests seamless_topology_targeted_tests -j2
GW_STORES_TEST_REDIS=127.0.0.1:6399 ctest --test-dir /build/gw-topology -R '^(isolated.Topology|TopologyTargeted)' --output-on-failure -j1
```

```text
[51/55] Linking CXX executable seamless-gateway
[55/55] Linking CXX executable gateway/seamless_topology_tests
100% tests passed, 0 tests failed out of 56
Total Test time (real) =   3.69 sec
```

`FrameSerializationFailurePropagatesLocallyAndRetriesStreamDelivery` は、正常な ASCII で wire の長さ上限を超える nonce を fixture に設定する。ローカル movement は PacketSerializationError を伝播し、Stream の信頼配送は XACK をせずに残る。nonce を直すと同じ配送が次の poll で成功する。引き継いだ 4 ケースは非ゼロ原点の変換、受信登録と偽の転送通知の拒否、20 ms のポーリング抑制と満杯時の再開、global snapshot の期限と一意解決を確認する。

### C# 参照試験

次のコマンドを開発用コンテナで実行した。Docker socket を使って実際の Redis と通信した。

```powershell
./server-cpp/tools/dev.ps1 --docker-socket dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --artifacts-path /build/gw-topology-ref --filter 'FullyQualifiedName~TargetedForwardingTests|FullyQualifiedName~GatewayGhostTopology|FullyQualifiedName~RedisGhostTopologyTests' --logger 'console;verbosity=minimal'
```

```text
Failed!  - Failed:     2, Passed:    51, Skipped:     0, Total:    53
```

同じ成果物で失敗メソッドごとに `--no-build --filter FullyQualifiedName~<メソッド名>` で再実行した。

- `LargeSnapshotIsSplitIntoBatchesAndStopsAtTheFirstFailedBatch` は単独でも 1 件失敗。C# テスト 342 行で 600 entity を登録した後の PublishUpdate が false になった。C++ の対応試験は短い同期的な受付と実 Redis の分割送信を分けて確認する。
- `InterruptedSnapshotRequestsRecovery` は単独で 1 件成功、1 件失敗。timeout=true で 100 ms の期限を与えた BEGIN を 331 行で発行する時点で RedisGhostTopology.cs 152 行が `Invalid ghost gameplay envelope` を返した。C++ の対応試験では fixture の時計を進めて期限の前後を指定する。
- `tests/compare/topology/Program.cs` は C# Gateway の実パケット型の System.Text.Json 出力を生成する。update と remove の全文を C++ が出力した byte 列と照合する。対象には Unicode と HTML 文字、符号付きゼロ、float と double で異なる指数表記の境界、最小 subnormal、整数上限を含めた。
- C# と C++ で比較した項目には単体テストの assert と上記 2 payload の全文を使用した。時刻・GUID・Redis が発番する stream ID を含む全通信の byte 列を採取し比較する試験は行っていない。

### ASan / UBSan

```sh
cmake -S /build/gw-topology/work/server-cpp -B /build/gw-topology/san -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway' -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug -DCMAKE_CXX_FLAGS_DEBUG=-O0 -DCMAKE_CXX_SCAN_FOR_MODULES=OFF
cmake --build /build/gw-topology/san --target seamless_topology_tests seamless_topology_targeted_tests -j2
export GW_STORES_TEST_REDIS=127.0.0.1:6399 ASAN_OPTIONS=halt_on_error=1 UBSAN_OPTIONS=halt_on_error=1:print_stacktrace=1
cd /build/gw-topology/san/gateway
./seamless_topology_tests
./seamless_topology_targeted_tests
```

```text
[83/83] Linking CXX executable gateway/seamless_topology_tests
[==========] 44 tests from 4 test suites ran. (4282 ms total)
[  PASSED  ] 44 tests.
[==========] 12 tests from 2 test suites ran. (92 ms total)
[  PASSED  ] 12 tests.
```

コンパイラ警告、ASan / UBSan の診断はいずれも 0 件。テスト本体には共有ツリーと同じ topology ソースと、引き継いだ 2 テストファイルを使用した。

### E2E

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-topology/seamless-gateway -ArtifactsName e2e-gw-topology -Filter 'FullyQualifiedName~MultiGatewayE2ETests'
```

```text
Failed!  - Failed:     2, Passed:     3, Skipped:     0, Total:     5, Duration: 2 m
```

初回 TRX は `/build/e2e-gw-topology/results/_23d1070dc958_2026-11-22_16_58_58_net10.0.trx`。複数 Gateway / ZoneManager の起動、UDP 分散と各 session の入場、個別プロセス再起動は成功した。

- ghost ケースでは source / target の入場・登録と ZoneManager の GetRuntimeZoneTopology RPC が成功した。MultiGatewayE2ETests.cs 110 行の recovery 接続待ちで `source=1 target=1` のまま期限切れ。ghost 発行の手前で止まった。C# の GatewayServer.cs 5952–5995 は PumpLifecycleRecovery から 2 秒周期で snapshot を列挙して全ゾーンへ接続する。共有 C++ に snapshot_global と ensure_recovery_connection は存在し、実行時点の recovery には両者を呼ぶ Stage::lifecycle_recovery の登録がない。
- adventure ケースは同一アカウントの二重入場の拒否、採集コマンド、リプレイの同一結果、鉄鉱石 1 個の確認まで成功した。元 peer 切断後、別 Gateway の StartSession が Accepted にならず、MultiGatewayE2ETests.cs 207 行で null になった。この assert は session の再入場までの結果だけを返す。session/progress/recovery のどの内部条件が最後に拒否したかは、この TRX からは確定できない。

更新後の共有バイナリで失敗ケースだけを別々に再実行した。

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-topology/seamless-gateway -ArtifactsName e2e-gw-topology -Filter 'FullyQualifiedName~ConcurrentSameUserAdventureRequestAcrossGateways'
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-topology/seamless-gateway -ArtifactsName e2e-gw-topology -Filter 'FullyQualifiedName~GhostUpdateAndRemoveCrossGateways'
```

| ケース | 結果・出力末尾 |
| --- | --- |
| adventure のみ | `Failed: 1, Passed: 0, Skipped: 0, Total: 1, Duration: 38 s`。再び 207 行。TRX は `_5eb7ab90836f_2026-11-22_21_44_28_net10.0.trx`。 |
| ghost のみ | `Failed: 1, Passed: 0, Skipped: 0, Total: 1, Duration: 38 s`。再び 110 行、`source=1 target=1`。TRX は `_acf63a8a11e9_2026-11-22_21_45_16_net10.0.trx`。 |

adventure 単独実行では、自分の E2E コンテナ内の loopback に限定して SessionRejectedPacket の理由を観測した。`RecoveryRequired` 101 個、`Remote admission is unavailable.` 1 個を観測した。UDP の再送を含み得るため、この数は session 数ではない。元利用者の切断後、別 Gateway が再入場の recovery を完了する経路が残る。実行時点では recovery.cpp の is_normal_disconnect_handed_to_recovery と retained_normal_replacement_sources は仮実装である。個々の拒否を返した内部分岐はパケットからは特定できない。

## 判定と残作業

topology の受信登録は 4/4。共有バイナリの通常試験、および隔離コピーの ASan / UBSan 試験はそれぞれ 56/56。設計書の E2E 行に挙がる ghost ケースは、C# テスト自身が recovery の全ゾーン接続を先に要求する。この依存を含め、topology だけで同ケースが通ることは確認できない。recovery の接続列挙実装後に ghost の実プロセス間配送を再確認し、session/progress/recovery の別 Gateway への再入場が実装された段階で adventure を再確認する。C# 参照側の時間依存 2 ケースの未達は上記の通り。今回の検査で他の設計書と C# の矛盾は確認していない。

### 他の担当への引き継ぎ

- placement は登録時に verify_zone_registration を呼ぶ。Redis 運用では registry に一致する epoch があることが前提。memory 運用では direct relay を使う。
- recovery の全ゾーンへの接続には snapshot_global と ensure_recovery_connection を使う。manager/name の照合には resolve_global が使える。
- targeted の送信計上は共通 transport に任せている。共有 transport の ZoneFramePayload 計上を使い、topology では内部 payload を二重計上しない。frame の write_packet_or_throw は direct movement の受信経路では伝播し、Stream 配送の try では retry になる。
- 外部向けの意図的な仕様変更はない。エラー出力で C++ の Redis 接続・送信例外を記録するときの詳細は C# の例外型名と異なる。C++ の時刻は UTC 専用の型で、C# の DateTimeKind.Local / Unspecified を入力する内部 API はない。リレーの状態はメインループ専有である。
