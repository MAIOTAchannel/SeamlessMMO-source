# Gateway transfer 移植の検証記録

## 移植範囲

| C# のファイルと行 | C++ の対応先 | 処理 |
|---|---|---|
| GatewayTransferOrchestrationHostBinding.cs 1–197 | transfer.cpp, transfer_runtime.hpp | 起動、権威・session の照合、転送開始、転送先登録待ちの判定 |
| 同 198–338 | transfer_pump.cpp, transfer_receive.cpp, transfer_stall.hpp | placement 完了の適用、主スレッドの pump、保留した次の転送、同じ phase に10秒留まった場合の診断 |
| 同 339–527 | transfer_receive.cpp, transfer_placement.cpp, transfer_recovery.cpp | Ready、skill ACK、drain、座標と速度、activation、visit、source retire |
| 同 528–735 | transfer_pump.cpp, transfer_receive.cpp, transfer.cpp, transfer_wire.hpp | 制御送信の再試行順、切断、retirement applied とその receipt、tuple 比較 |
| GatewayTransferPlacementCoordinator.cs 1–237 | transfer_placement.cpp, transfer_pump.cpp, transfer.cpp | 容量、署名、固定した switch body、処理世代による完了の照合、切替、再送、訪問確定 |
| GatewayTransferSkillHandoffCoordinator.cs 1–108 | transfer_skill.cpp, transfer.cpp | drain の予約、既存スキルの完了待ち、カタログでの検査、凍結・署名、所有者一致時の解放 |
| RemoteGatewayAdmissionBridge.cs 1385–1402 | transfer.hpp, transfer.cpp、呼び出し側は progress.cpp | 32バイトの復号済み鍵を受け取る factory、旧入口での明示的な設定エラー、停止時のキャンセル |

GatewayServer.cs の共通処理との接続は、受信のほか 329–331 と 6547–6553（切断の判定と保留 intent の取り消し）、7243（再登録）、7345 と 8037（保留と開始）、9544（peer 喪失）。失効する visit の証明は recovery の検証済みコールバック内でのみ消費する。session、zone、receipt の照合と phase の更新は主スレッドで行い、HTTP 完了は世代つきのキューへ渡す。

## 受信と委譲

| GatewayServer.cs | パケットまたは完了 | 実際の入口 |
|---|---|---|
| 926 / HostBinding 366 | ZoneTransferSkillHandoffAck2Packet | transfer_receive.cpp 235 → skill_ack |
| 927 / HostBinding 378 | ZoneTransferDrainReady2Packet | transfer_receive.cpp 236 → drain |
| 928 / HostBinding 444 | ZoneTransferActivated2Packet | transfer_receive.cpp 237 → activated |
| 929 / HostBinding 689 | ZoneTransferRetirementApplied2Packet | transfer_receive.cpp 238 → applied |
| 5533 | ZoneInitialAdmissionResult2Packet | recovery_admission.cpp → try_handle_transfer_ready |
| 5823 | ZoneSourceRetireReceipt2Packet | recovery_fresh.cpp → try_handle_transfer_source_retire_receipt |
| 6141 | ZoneProgressEvent の永続化完了 | recovery_event_bridge.cpp → try_accept_transfer_visit_durable |

最初の4件は client と zone の両ソケットの channel 1 で購読する。後の3件は recovery が受け取り、transfer がその転送を扱ったかを同期で返す。SweepTransferTimeouts は SOURCE-MAP の placement の範囲。GatewayServer.cs 8607–8631 と同様に、専有の remote transfer が残る間は通常の timeout による巻き戻しを見送る。GatewayRemoteArtifactHooks.cs 23–26 が Remote 以外での起動を拒否するため、GatewayServer.cs 8301 以降の Legacy 用 combat 計算はこの経路の対象外。Remote は 8282–8299 に従って recovery の resolve_transfer_combat を借りる。

## 実行した試験

開発用コンテナを使い、C++ の構成は common、lnl、netpacket、gameshared、gateway、ビルドは最大2並列。以下はリポジトリルートからの PowerShell コマンド。

~~~powershell
./server-cpp/tools/dev.ps1 cmake --build /build/gw-transfer/native --target seamless-gateway seamless_transfer_tests -j2
./server-cpp/tools/dev.ps1 /build/gw-transfer/native/gateway/seamless_transfer_tests
./server-cpp/tools/dev.ps1 cmake --build /build/gw-transfer/shared --target seamless-gateway seamless_transfer_tests -j2
./server-cpp/tools/dev.ps1 /build/gw-transfer/shared/gateway/seamless_transfer_tests
~~~

写しと共有ツリーともにリンク成功。resume-private.log と resume-shared.log の警告は0件。共有側の末尾は次のとおり。

~~~text
[==========] 17 tests from 7 test suites ran. (3 ms total)
[  PASSED  ] 17 tests.
~~~

C# の参照試験は GatewayTransferPlacementCoordinatorTests、GatewayTransferStallDiagnosticTests、TransferSkillHandoffTests の3クラス。C++ 側の17件は同じ期待値を使う転送の試験と C++ の接続・起動回帰試験を含む。C# の27件には gameshared が所有する codec や Zone の import ledger の試験も含まれる。

~~~powershell
./server-cpp/tools/dev.ps1 dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --artifacts-path /build/gw-transfer-ref --filter 'FullyQualifiedName~GatewayTransferPlacementCoordinatorTests|FullyQualifiedName~GatewayTransferStallDiagnosticTests|FullyQualifiedName~TransferSkillHandoffTests'
~~~

~~~text
Passed!  - Failed: 0, Passed: 27, Skipped: 0, Total: 27, Duration: 73 ms - GatewayServer.Tests.dll (net10.0)
~~~

~~~powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-transfer/shared/seamless-gateway -ArtifactsName e2e-gw-transfer -Filter 'FullyQualifiedName~ZoneTransfer_RoundTripsWithPositionAndVelocity|FullyQualifiedName~NormalAdventureNormalTransfer'
~~~

~~~text
Results File: /build/e2e-gw-transfer/results/_3ad30e03fd83_2026-11-22_22_39_27_net10.0.trx
Passed!  - Failed: 0, Passed: 2, Skipped: 0, Total: 2, Duration: 12 s - Seamless.E2ETests.dll (net10.0)
~~~

古い共有ビルドでは2件とも配置 switch の HTTP 200 と転送先への join の後でタイムアウトした。更新した依存を含む共有ビルドでは、位置・速度の往復と adventure permit の有効化・解除がともに通った。旧ビルドでの失敗を解消した個別のコミットは特定していない。

## 実装上の違いと引き継ぎ

- C# の visit の mint と consume は同じ呼び出し中に連続する。C++ は recovery が所有する有効期限付き completion を同期で照合・消費し、独立した proof オブジェクトを公開しない。null の proof を渡す操作は C++ の参照引数では表現できない。
- 制御送信には共通 send_control を使う。reliable queue の取得失敗だけを false にし、パケットの直列化例外は C# と同じ呼び出し境界へ伝える。
- progress の生成順は gatherPermits → 鍵の検証 → placementTransport。空の鍵の既定値はない。旧2引数は C# の例外メッセージで失敗する。3引数版の追加を progress 担当に通知済み。成功想定の fixture は実際に復号できる設定を必要とする。
- 共通ヘッダの追加要望はない。C# / Unity、既存の E2E、他単位のコードはこの反映では変更していない。

## ASan / UBSan

~~~powershell
./server-cpp/tools/dev.ps1 cmake -S /build/gw-transfer/work/server-cpp -B /build/gw-transfer/sanitized -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway' -DSEAMLESS_SANITIZE=ON -DCMAKE_CXX_SCAN_FOR_MODULES=OFF -DCMAKE_BUILD_TYPE=Debug -DCMAKE_CXX_FLAGS_DEBUG=-g0
./server-cpp/tools/dev.ps1 cmake --build /build/gw-transfer/sanitized --target seamless_transfer_tests -j2
./server-cpp/tools/dev.ps1 env ASAN_OPTIONS=detect_leaks=1 UBSAN_OPTIONS=halt_on_error=1 /build/gw-transfer/sanitized/gateway/seamless_transfer_tests
~~~

~~~text
[==========] 17 tests from 7 test suites ran. (29 ms total)
[  PASSED  ] 17 tests.
~~~

全17件が完走し、サニタイザの診断は0件。検証時点で共有ツリーの progress.cpp は旧2引数を使用していた。3引数の入口は transfer の単体試験で検証済み。progress 側で生成順を切り替えた後の統合確認は同担当の作業。