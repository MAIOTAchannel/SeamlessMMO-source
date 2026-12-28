# Gateway C++ admin 実装・検証報告

## 実装範囲

| C# | Gateway C++ |
| --- | --- |
| `AdminAuthorization.cs:1–22` | `admin.cpp` の allowlist。接続済みセッションの実際のユーザー ID を照合 |
| `GatewayAdmin.cs:1–436` | `admin.cpp`。zone nonce と UTC 応答期限、管理コマンド、保存・ビルド依頼、物理 zone 一覧、ZoneManager からの topology 取得、管理者転送の開始、オブジェクト状態の転送 |
| `AdminWorldStore.cs:1–315` | `admin_store.cpp` と `admin_store.hpp`。不変の保存版、request ID の重複処理、zone 単位のマージ、旧形式の読み取り、ビルドジョブの生成と状態取得 |
| `GatewayServer.cs:767–822, 7253–7268` | 共通ホストの登録順を使って `admin_refresh` と `admin_timeout` を実行し、placement の公開関数にセッション・世代・owner の fence を渡す |
| `GatewayServer.cs:8031–8044` | Remote の通常の handoff を placement に委譲。`GatewayRemoteArtifactHooks.cs:20–25` が Legacy を拒否し、管理者転送の prewarm と recovery は false のため、通常の handoff の Legacy 分岐は対象外 |

nonce、保留要求および topology キャッシュはメインスレッドで所有する。ZoneManager の HTTP/Protobuf 取得は placement のワーカーへ委譲し、完了はメインスレッドで反映する。

## 受信登録

| `GatewayServer.cs` | `GatewayAdmin.cs` | パケット | 面 | Control チャネル | `admin.cpp` |
| --- | --- | --- | --- | --- | --- |
| 966 | 66 | `AdminRequestPacket` | Client | 1 | `request` |
| 967 | 251 | `ZoneAdminResultPacket` | Zone | 1 | `zone_result` |
| 968 | 376 | `AdminObjectStatePacket` | Zone | 1 | `object_state` |

## 通常ビルドと単体テスト

以下のコマンドは `./server-cpp/tools/dev.ps1 bash -lc` から実行した。通常ビルドのログは `/build/gw-admin/clean-build.log`、テストのログは `/build/gw-admin/clean-tests.log`。コンパイラーの警告は0件。

```sh
cmake -S /build/gw-admin/work/server-cpp -B /build/gw-admin/clean -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway'
cmake --build /build/gw-admin/clean --target seamless-gateway seamless_gateway_tests -j2
ctest --test-dir /build/gw-admin/clean -R AdminWorldStoreTest --output-on-failure
```

```text
[198/201] Linking CXX static library gateway/libseamless_gateway_stores.a
[199/201] Linking CXX static library gateway/libseamless_gateway.a
[200/201] Linking CXX executable seamless-gateway
[201/201] Linking CXX executable gateway/seamless_gateway_tests
10/10 Test #90: AdminWorldStoreTest.AdminPacketAuthorizationNonceAndDeadline ................   Passed    0.02 sec
100% tests passed, 0 tests failed out of 10
Total Test time (real) =   0.19 sec
```

共有ツリーへの反映後は `/src/server-cpp` から構成を作り直し、両ターゲットのリンクと admin の単体テストを再確認した。ログは `/build/gw-admin/shared-build.log` と `/build/gw-admin/shared-tests.log`。

```sh
cmake -S /src/server-cpp -B /build/gw-admin/shared -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway'
cmake --build /build/gw-admin/shared --target seamless-gateway seamless_gateway_tests -j2
ctest --test-dir /build/gw-admin/shared -R AdminWorldStoreTest --output-on-failure
```

```text
[252/253] Linking CXX executable seamless-gateway
[253/253] Linking CXX executable gateway/seamless_gateway_tests
10/10 Test #123: AdminWorldStoreTest.AdminPacketAuthorizationNonceAndDeadline ................   Passed    0.01 sec
100% tests passed, 0 tests failed out of 10
Total Test time (real) =   0.12 sec
```

`GatewayServer.Tests/AdminWorldStoreTests.cs` の期待値を移植し、C# 保存データとの比較、3ハンドラの受信面、allowlist、nonce、応答期限の検証を加えた。比較では `/build/gw-admin-ref/compare` のプロジェクトから既存の `AdminWorldStore.cs` と `AdminContracts.cs` を直接コンパイルした。

```sh
cd /build/gw-admin-ref/compare
dotnet run --artifacts-path /build/gw-admin-ref/artifacts -- /build/gw-admin-ref/worlds /build/gw-admin-ref/jobs
```

参照ログ `/build/gw-admin-ref/reference.log` の数値列。

```text
[1E-05,0.0001,1000000,100000000,1E+09,1234567.8,0.00012345678,-0,0.1]
```

C++ の `ReadsDotnetSaveAndEmbedsIdenticalBuildInput` はこの参照実行の保存データを読み、保存版の `WorldJson` がビルド要求へ同じバイト列で渡ることを検証した。

## ASan／UBSan

中断前の統合スナップショットで、admin の同じソースを使用して実行した。ログは `/build/gw-admin/sanitize-build.log` と `/build/gw-admin/sanitize-tests.log`。

```sh
cmake -S /build/gw-admin/work/server-cpp -B /build/gw-admin/sanitize -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway' -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug '-DCMAKE_CXX_FLAGS_DEBUG=-O0 -g1'
cmake --build /build/gw-admin/sanitize --target seamless-gateway seamless_gateway_tests -j2
UBSAN_OPTIONS=halt_on_error=1 ASAN_OPTIONS=halt_on_error=1 ctest --test-dir /build/gw-admin/sanitize -R AdminWorldStoreTest --output-on-failure
```

```text
[200/201] Linking CXX executable seamless-gateway
[201/201] Linking CXX executable gateway/seamless_gateway_tests
10/10 Test #98: AdminWorldStoreTest.AdminPacketAuthorizationNonceAndDeadline ................   Passed    0.13 sec
100% tests passed, 0 tests failed out of 10
Total Test time (real) =   1.79 sec
```

## E2E

実装反映後、新しい transfer と共通部分を含む共有ツリーの Gateway に差し替えて、admin のテストクラスだけを再実行した。

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-admin/shared/seamless-gateway -ArtifactsName e2e-gw-admin -Filter 'FullyQualifiedName~AdminBuildConfigurationE2ETests|FullyQualifiedName~AdminClientE2ETests|FullyQualifiedName~AdminPersistenceE2ETests|FullyQualifiedName~AdminTopologyTransferE2ETests|FullyQualifiedName~AdminZoneRegister3E2ETests|FullyQualifiedName~AdminUnityArtifactTests'
```

```text
Results File: /build/e2e-gw-admin/results/_ae59743e3c68_2026-11-22_22_50_11_net10.0.trx
Passed!  - Failed:     0, Passed:     8, Skipped:     1, Total:     9, Duration: 42 s - Seamless.E2ETests.dll (net10.0)
```

| クラス | 反映後の結果 |
| --- | --- |
| `AdminBuildConfigurationE2ETests` | 1件成功。キュー未設定で起動し `BuildUnavailable` を返す |
| `AdminClientE2ETests` | 2件成功。allowlist 拒否、物理 zone 一覧と登録済み zone への転送 |
| `AdminPersistenceE2ETests` | 1件成功。偽造 nonce の拒否と不変のビルド入力 |
| `AdminTopologyTransferE2ETests` | 1件成功。未接続 zone の発見、登録、転送先への join と座標・速度 |
| `AdminZoneRegister3E2ETests` | 3件成功。boot fence を含む正常登録と、不正 protocol／boot identity の拒否 |
| `AdminUnityArtifactTests` | 1件 skip。`SEAMLESS_ADMIN_SERVER_ARTIFACT` が指す Unity サーバーのビルド成果物が必要（12–13行） |

以下は transfer が仮実装だった中断前の統合スナップショットでの結果。

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-admin/clean/seamless-gateway -ArtifactsName e2e-gw-admin -Filter 'FullyQualifiedName~AdminBuildConfigurationE2ETests|FullyQualifiedName~AdminClientE2ETests|FullyQualifiedName~AdminPersistenceE2ETests|FullyQualifiedName~AdminTopologyTransferE2ETests|FullyQualifiedName~AdminZoneRegister3E2ETests'
```

```text
Results File: /build/e2e-gw-admin/results/_7c1daaef923b_2026-11-22_17_41_28_net10.0.trx
Failed!  - Failed:     2, Passed:     6, Skipped:     0, Total:     8, Duration: 2 m 27 s - Seamless.E2ETests.dll (net10.0)
```

中断前の2件は成功応答後、移動先の join の待機箇所で失敗した（`AdminClientE2ETests.cs:65`、`AdminTopologyTransferE2ETests.cs:55`）。当時 `placement_queries.cpp:170` が呼ぶ `transfer.cpp:14` の `try_begin_remote_transfer` は `false` を返す仮実装だった。反映後の E2E では両方とも通過した。初回の E2E には古い共通ヘッダでコンパイルされたオブジェクトが混在し、admin の登録前に Gateway が停止した。クリーンビルドでこの問題を解消してから上記8件を再実行した。

## C# との差分と確認範囲

- Remote 受信中の制御送信は C# の `TryDeferArtifactControlSend` に合わせて直送する。旧 DESIGN の記載は共通担当が訂正済み。`AdminObjectStatePacket` の直列化と実送信の失敗も共通 API の型と戻り値で区別する。
- ホストと admin store の両方に起動時のディレクトリ確認がある。空白だけのビルドキューパスでは admin がキューを無効として扱い、既存のホストの事前確認が先にディレクトリを作成し得る。起動例外の接頭辞と OS 由来のパスエラー文言にも差があり、ホストと合わせて整理する場合は共通担当の範囲となる。
- DTO が文字列を値型で保持するため、一部の任意文字列の明示的な `null` は空文字として扱う。不正な配列中の `null` 要素や一部の型不一致のエラー文言、まれな `Single` の丸め境界および `-0` の読込・再保存は全ケースでの一致を未確認。
- 共通ヘッダへの追加要望は現時点でなし。placement の担当は共用の `ensure_zone_connection` と `complete_handoff` を提供済み。即時 handoff は `TryResolveTargetZone` 相当の登録済み zone 解決に成功した場合の分岐で行い、topology フォールバックは接続要求が成功してから admin の保留情報を登録する。

残る検証は Unity 成果物を使用する E2E と、上記のデータ境界条件。共通部分や他の単位の変更は取り込んで検証し、実装ファイルは admin の担当範囲だけを反映した。

