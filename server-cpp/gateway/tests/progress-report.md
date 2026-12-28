# Gateway progress 移植と受入記録

## SOURCE-MAP の対応

| C# の担当範囲 | C++ の実装 | 照合範囲 |
|---|---|---|
| DevelopmentProgressProbe.cs 1–96 | progress_probe.cpp | snapshot と catalog から probe を作成。Inventory と Quest の代表例を試験 |
| DevelopmentScenarioCommandGate.cs 1–13 | progress_scenario_gate.hpp | 有効化・認証・現行 Zone・command・entity ID の条件を試験 |
| GatewayRemoteArtifactHooks.cs 1–84 | host の起動検証、Remote の処理経路 | 公開対象は Remote。LegacyProofServer は別成果物。各フックの外部挙動の個別対照は未完 |
| NormalProgressClient.cs 1–544 | progress_http.cpp、progress_snapshot.cpp、progress_command.cpp、progress_read.cpp、progress_recorded.cpp | Normal セッション、コマンド、照会、invalidation、recorded / recovered gather。HTTP 待ちと送信後の期限は独立。2xx で DTO が不正な場合のメトリクスの完全一致は未確認 |
| RemoteGatewayAdmissionBridge.cs 1–1404 | progress.cpp、progress_refresh.hpp | 世代、HTTP 結果 FIFO、所有権、再試行、refresh と projection、生成・破棄順。完了前の切断と replacement の全組合せの対照は未完 |
| RemotePlayerIntentGate.cs 1–53 | progress.cpp の record_zone_join_event | Ready の後の Zone.Join を recovery_ready.cpp が呼ぶ |
| RemoteProgressCommandBridge.cs 1–125 | progress.cpp の try_begin_verified_adventure_command、pump_commands、drain_commands | 同じセッションの重複、32 枠、完了までの保持、世代照合。C# の Cancel は pending を残して返る |
| RemoteProgressCoordinator.cs 1–1121 | progress.cpp、progress_user_lane.hpp、progress_gather.hpp、progress_read.cpp | ユーザー単位の直列化、Unknown の再試行、refresh、gather と drain のリース。内部試験の不変条件と公開経路の検証は末尾の対応表を参照 |
| RemoteZonePlacementAdmissionBridge.cs 1–534 | progress_placement.cpp、progress_placement.hpp | attempt、generation、permit、Ready・Close・retire と証明。C# 全ケースとの対照は未完 |
| GatewayServer.cs 519–522、3653–3715 | progress.cpp のランタイムと Stage::remote_progress | admission、Ready 期限、placement、gather projection 2 種、refresh、command、guild、friend の順 |
| GatewayServer.cs 4210–4710 | progress.cpp、progress_projection.cpp | コマンド受付、terminal、batch、HP、遅延切断。診断ログと境界条件の全対照は未完 |

## 受信登録と単位間の呼び出し

SOURCE-MAP の受信登録表で progress に直接割り当てられた UDP ハンドラは 0 件。呼び出し側の主な登録は以下のとおり。

| C# 登録 | 登録側 | Progress 側の入口 |
|---|---|---|
| GatewayServer.cs 903、SessionHello2Packet | session | try_begin_hello、cancel_peer、cancel_auth_session、cancel_session、disconnect_session |
| GatewayServer.cs 914、ZoneProgressEventRequest2Packet | recovery | progress の refresh、コマンド照会、projection に値で連携 |
| GatewayServer.cs 964–965、開発シナリオと probe | gameshared | progress_scenario_gate.hpp、progress_probe.hpp |

placement は open_progress_placement_bridge と close_progress_placement_bridge を呼び、bridge のエントリを progress が所有する。recovery の acquire_progress_gather_fence は RAII リースを返す。prepare_admission_projection は batch sequence、HP、パケット送信関数を返す。準備を破棄したとき session と送信数が変化しないことを試験する。NormalProgressClient の pool は host に登録する。LifecycleRecovery と Event のクライアントは recovery、Guild と Friend は social が所有する。

## 実行記録

- 作業用の写しで seamless-gateway と seamless_gateway_tests をリンクし、対象の先行版を確認した。gtest フィルタは `Progress*:*ProgressProbe*:*ScenarioGate*`。出力末尾は `[  PASSED  ] 20 tests.`。
- 最初の統合実行は `./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-progress/seamless-gateway -ArtifactsName e2e-gw-progress -Filter 'FullyQualifiedName~GatewayProgressTimeoutE2ETests|FullyQualifiedName~AdventureTrailRemoteE2ETests'`。C# Progress と C++ Gateway の timeout 3 件が通過。AdventureTrail は FakeZoneServer の登録待ちで SessionHello の前に失敗した。全体は 3 合格・1 失敗。TRX は `/build/e2e-gw-progress/results/_8677ab3b262a_2026-11-22_15_55_59_net10.0.trx`。

- HTTP ヘッダ先読みを使う版で cmake --build /build/gw-progress/work-build --target seamless-gateway seamless_gateway_tests progress_json_compare -j2 を実行。対象 23 件合格。C# の Program.cs と C++ の progress_json_compare の出力を diff -u で比較し、全 8 行一致。両方の SHA-256 は 65270d8d423826659451a3c4425f08820c387b060c8b89ed0f9485dc0bfde55d。

- replacement drain と cancel_progress_commands 反映後、共有ツリーで `cmake -S server-cpp -B /build/gw-progress`、`cmake --build /build/gw-progress --target seamless-gateway seamless_gateway_tests progress_json_compare -j2` がリンクまで成功。`/build/gw-progress/gateway/seamless_gateway_tests --gtest_filter="Progress*:*ProgressProbe*:*ScenarioGate*"` の末尾は `[==========] 24 tests from 12 test suites ran. (77 ms total)`、`[  PASSED  ] 24 tests.`。
- AdventureTrail の単独再試験は `./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-progress/seamless-gateway -ArtifactsName e2e-gw-progress -Filter 'FullyQualifiedName~AdventureTrailRemoteE2ETests'`。末尾は `Failed: 1, Passed: 0, Skipped: 0, Total: 1, Duration: 46 s`。両 Gateway の Zone UDP listener は起動し、C# ZoneManager の Register は 200、AdventureTrail の登録ログもある。FakeZoneServer が Gateway との登録完了を待つ AdventureTrailRemoteE2ETests.cs:31 で失敗し、進行コマンドには到達しなかった。TRX は `/build/e2e-gw-progress/results/_52ab31bd3790_2026-11-22_17_33_31_net10.0.trx`。

## 単位間の引き継ぎ

| 入口 | 対応する C# と使い方 |
|---|---|
| cancel_progress_commands | RemoteProgressCommandBridge.cs:46–51。完了までは同じ session object の pending を保持し、凍結したコマンドが一致する重複を受理する。admission の取り消しは cancel_session |
| acquire_progress_replacement_drain / has_progress_replacement_drain | RemoteProgressCoordinator.cs:840–862。recovery が強参照を持ち、退役済み候補は ProgressRefreshContext.replacement_drain を弱参照で借りる |
| has_progress_gather_fence | RemoteProgressCoordinator.cs:825–829。現在インストールされた consumer の値と、その user の active な lease の同一性を確認。旧 consumer は後継の admission が入ると、元の lease を保持していても false |
| retire_progress_consumer | RemoteProgressCoordinator.cs:699–715。consumer の全項目、UnknownAdmissionClaim、UnknownCommandKey、GatherFence、ReplacementDrainToken を検査。切断後の拒否は完了扱いにせず、drain 解放後に同じ consumer で再試行できる。旧 consumer の遅延 refresh も公開しない |
| begin_progress_projection_refresh / replay_recorded_progress | RemoteGatewayAdmissionBridge.cs:487–517、1149–1177 と NormalProgressClient.cs:116–142。gather の通常投影と recorded query が呼ぶ |
| prepare_gather_projection | GatewayServer.cs:3672、3674、4427–4447。通常と回復の gather が同じ入口を使用する。等しい revision と DTO は terminal のみ。新しい revision では invalidation の End の後に terminal を送り、成功時だけ HP を反映する |
| try_begin_verified_adventure_command / try_queue_remote_command | ゲーム操作から正規のコマンド受付に接続。gather の新規要求は current_active_admission と begin_gather_permit が必要 |
| NormalHttpResult::reject_invalid_response | NormalProgressClient.cs:409–423。placement が 2xx の不正な DTO から Unavailable を合成したときに呼ぶ。正当な DTO が返した Unavailable は HTTP ルートの成功 |
| drain_remote_guild_completions / drain_remote_friend_completions | progress の drain 末尾から呼ぶ。共有版の実処理は social_guild_reads.cpp:172 と social_friend.cpp:227 |
| create_progress_transfer_placements / dispose_progress_transfer_placements | 生成と破棄は RemoteProgressRuntime の順で呼ぶ。transfer 側の factory は実装済み。Progress の単体試験で起動するときも 32 バイトの正規 Base64 handoff key が必要 |

共有修正に合わせて projection 内の個々の packet は型付きの送信関数として準備し、publish 時に Ports::send_control へ渡す。共通の直列化エラーと送信失敗の区別、送信メトリクスを適用する。C# の ProjectRemoteSnapshot は即時 projection の失敗を捕捉し、PreparedRemoteProjection.Publish は準備後の送信例外を呼び出し側に返す。ProgressLifecycle.PreparedPacketsSerializeAtSendAndPreservePartialDelivery で Begin のあとに直列化が失敗する順序を確認した。

C# Gateway を使った AdventureTrail の対照実行は 1/1 合格した（_47612d63136d_2026-11-22_18_01_29_net10.0.trx）。placement 担当の調査では、GatewayServer.cs 5956、5970–5997 の lifecycle recovery による接続開始が C++ で未接続だった。recovery_connections.cpp に ensure_recovery_connection の定義があり、再開時点の共有ソースでは呼び出し 0 件。その後 recovery_lifecycle.cpp:1033 で接続され、末尾の E2E 再実行では合格した。

C# GatewayServer.Tests の担当関連 10 クラスを一括実行した。出力末尾は Passed! - Failed: 0, Passed: 286, Skipped: 0, Total: 286, Duration: 4 s。ログは /build/gw-progress-ref/unit-tests.log。この件数は C# 側の対照結果。

内部 API の `RemoteProgressCoordinator.TrimIdle(olderThan)` は C# の GatewayServer 本体からの呼び出しが 0 件で、GatewayServer.Tests 内の呼び出しが 3 箇所ある。C++ ではこのテスト用呼び出しの挙動を検証していない。プロセス起動・E2E の合格と、内部 API の全ケースの移植完了は別々に判定する。

## 再開後の検証

- C++ Gateway と C# Progress のタイムアウトを単独で再実行した。`./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-progress/seamless-gateway -ArtifactsName e2e-gw-progress -Filter 'FullyQualifiedName~GatewayProgressTimeoutE2ETests'` の末尾は `Failed: 0, Passed: 3, Skipped: 0, Total: 3, Duration: 14 s`。TRX は `/build/e2e-gw-progress/results/_b37cb51983cd_2026-11-22_21_46_55_net10.0.trx`。
- `cmake --build /build/gw-progress/work-build --target seamless-gateway seamless_gateway_tests -j2` で写しの実行ファイルと試験をリンク。`/build/gw-progress/work-build/gateway/seamless_gateway_tests --gtest_filter='Progress*:*ProgressProbe*:*ScenarioGate*'` の末尾は `37 tests from 15 test suites ran. (204 ms total)`、`[  PASSED  ] 37 tests.`。共有側の対象 7 ファイルすべての SHA-256 を写しの作成時点と照合して反映した。
- 回帰試験では recovered gather の予約、replacement drain、保留中の refresh commit、切断後の枠解放、送信結果が不明な admission の再送順序、command の不明結果と refresh の owner 失効を確認した。Equip の正常応答には C# の順で Equipment と Inventory を含めた。HTTP 検証通過後に coordinator が検出する不正 snapshot には Inventory の Slot 24 を使った（RemoteProgressCoordinator.cs 1107–1116）。
- recovery_lifecycle.cpp で 2 秒ごとにゾーンへの回復用接続を確保する変更を取り込んだ後、`./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-progress/seamless-gateway -ArtifactsName e2e-gw-progress -Filter 'FullyQualifiedName~AdventureTrailRemoteE2ETests'` を単独実行。末尾は `Failed: 0, Passed: 1, Skipped: 0, Total: 1, Duration: 18 s`。TRX は `/build/e2e-gw-progress/results/_f2b2ea252a3f_2026-11-22_21_58_09_net10.0.trx`。以前の登録待ちによる失敗は解消した。
- 共有ツリーで `cmake -S server-cpp -B /build/gw-progress`、`cmake --build /build/gw-progress --target seamless-gateway seamless_gateway_tests progress_json_compare -j2` を実行。末尾は `[85/85] Linking CXX executable gateway/seamless_gateway_tests`。ログの `warning:` は 0 件。上記と同じフィルタで共有ビルドの結果は `37 tests from 15 test suites ran. (202 ms total)`、`[  PASSED  ] 37 tests.`。
- `dotnet run --artifacts-path /build/gw-progress-ref/compare --project server-cpp/gateway/tests/compare/progress/ProgressReference.csproj` と `/build/gw-progress/gateway/progress_json_compare` の出力について、`diff -u /build/gw-progress-ref/expected.jsonl /build/gw-progress-ref/actual.jsonl` は終了 0、差分なし。8 行の SHA-256 は双方とも `65270d8d423826659451a3c4425f08820c387b060c8b89ed0f9485dc0bfde55d`。
- 最初の ASan 実行は `ProgressLifecycle.UnknownCommandBlocksDifferentKeyAndRefreshSupersededStopsConsumer` で `heap-use-after-free` を検出した。refresh を map から消した後の owner 失効処理で要素内の consumer を読んでいたため、削除前に consumer の強参照を取得するよう修正した。
- `prepare_gather_projection` を追加した写しで上記の単体試験は `38 tests from 15 test suites ran. (205 ms total)`、`[  PASSED  ] 38 tests.`。追加試験では terminal の実バイト列を比較し、投影の準備、二重 publish、古い baseline、送信中の失敗での batch と HP を確認した。
- 共有ビルドでも同じ 38 件が合格した（208 ms）。recovery 担当には公開した関数のシグネチャを連絡した。

## handoff の起動時検査

公開 Gateway の環境設定検査は config.cpp の handoff 分岐で gameshared の `valid_remote_handoff_secret` を使用する。C# のセキュリティ設定例外に対応する `GatewaySecurityConfigurationError`（progress_security.hpp）を main.cpp が受け取り、stderr に C# と同じ行を書き、78 で終了する。進行ランタイムを直接生成する場合の検査はこれより後の段階にある（RemoteGatewayAdmissionBridge.cs 1389–1392）。

progress.cpp では gather permit の生成直後、placement transport の生成前に `gameshared::decode_handoff_secret` を呼ぶ。失敗時は C# と同じ `Remote progress requires the transfer handoff credential.` を送出し、成功時は復号した 32 バイトを transfer 担当の 3 引数 factory に渡す。ランタイムだけを直接起動する検査で空・不正 Base64・全ゼロを確認した。旧 consumer と元の gather lease を保持したまま後継を実際に admission する回帰試験を加え、写しの `Progress*:*ProgressProbe*:*ScenarioGate*` は `40 tests from 15 test suites ran. (222 ms total)`、`[  PASSED  ] 40 tests.`。

retire_progress_consumer 反映時の写しでも `40 tests from 15 test suites ran. (225 ms total)`、`[  PASSED  ] 40 tests.`。旧 consumer、gather lease、切断後の replacement drain の各拒否、drain 解放後の成功、二重退役の拒否を含む。

同じ変更を共有へ反映後、`cmake --build /build/gw-progress --target seamless-gateway seamless_gateway_tests -j2` の末尾は `[141/141] Linking CXX executable gateway/seamless_gateway_tests`、警告 0 件。host と progress を合わせたフィルタで `74 tests from 17 test suites ran. (2574 ms total)`、`[  PASSED  ] 74 tests.`（host 34、progress 40）。

作業用ビルドで `seamless_gateway_tests --gtest_filter='Gateway.*:GatewayDeathTest.*'` は `34 tests from 2 test suites ran. (2361 ms total)`、`[  PASSED  ] 34 tests.`。同一の環境を使い、C# の `dotnet /build/e2e-gw-progress/publish/GatewayServer/release/GatewayServer.dll` と C++ Gateway の終了コードを検査し、`diff -u` で stderr を照合した。未設定、不正 Base64、Auth・Gateway server・connection key・Progress service・lease validator の各 credential を流用する 5 ケースの計 7 ケースで、両方とも 78、stderr 完全一致。メッセージは `[FATAL] Gateway security configuration rejected: remote progress には他 credential と異なる 32-byte ZONE_TRANSFER_HANDOFF_SECRET が必要です。`。

共有ビルドの末尾は `[123/123] Linking CXX executable gateway/seamless_gateway_tests`、警告は 0 件。上記 7 ケースの比較を共有の実行ファイルで再実行して全件一致した（`/build/gw-progress/startup-output-comparison.log`）。`/build/gw-progress/gateway/seamless_gateway_tests --gtest_filter='Gateway.*:GatewayDeathTest.*:Progress*:*ProgressProbe*:*ScenarioGate*'` は `72 tests from 17 test suites ran. (2560 ms total)`、`[  PASSED  ] 72 tests.`。

`./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-progress/seamless-gateway -ArtifactsName e2e-gw-progress -Filter 'FullyQualifiedName~GatewayRemoteArtifactStartupE2ETests|FullyQualifiedName~GatewayProgressStartupE2ETests|FullyQualifiedName~AdventureTrailRemoteE2ETests|FullyQualifiedName~GatewayProgressTimeoutE2ETests'` は `Failed: 0, Passed: 20, Skipped: 0, Total: 20, Duration: 29 s`。内訳は RemoteArtifactStartup 6、ProgressStartup 10、AdventureTrail 1、ProgressTimeout 3。`/build/e2e-gw-progress/results/_119647fec23a_2026-11-22_22_46_29_net10.0.trx`。

上記の 4 クラスを consumer 退役と handoff の 3 引数 factory の共有ビルドでも再実行した。末尾は `Failed: 0, Passed: 20, Skipped: 0, Total: 20, Duration: 1 m 5 s`。TRX は `/build/e2e-gw-progress/results/_5b71f9e7d7e9_2026-11-22_23_39_49_net10.0.trx`。

## 最終サニタイザ検証

共有ツリーの ASan ライブラリを構築後、他単位の `register_lifecycle_recovery` のテストと定義がビルド中に変わり、全単位のテストをまとめるリンクが失敗した。直接共有ソースを読むビルドでは GCC 14 の `atomic_base.h` に Boost.JSON 経由の警告も出た。

固定した写しでは progress の全ソース・ヘッダ・C++ テスト、config.cpp、main.cpp を共有版と `cmp` で照合して全件一致を確認した。`cmake -S /build/gw-progress/work/server-cpp -B /build/gw-progress/work-asan -G Ninja -DCMAKE_BUILD_TYPE=Debug '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway' -DSEAMLESS_BUILD_TESTS=ON -DSEAMLESS_SANITIZE=ON`、`cmake --build /build/gw-progress/work-asan --target seamless_gateway_tests -j2` でリンクし、警告は 0 件。生成されたビルド規則に `-fsanitize=address,undefined -fno-omit-frame-pointer` が入っている。`/build/gw-progress/work-asan/gateway/seamless_gateway_tests --gtest_filter='Progress*:*ProgressProbe*:*ScenarioGate*'` の末尾は `40 tests from 15 test suites ran. (322 ms total)`、`[  PASSED  ] 40 tests.`。refresh の解放後参照を検出した回帰試験も通った。ログは `/build/gw-progress/fixed-asan-{build,tests}.log`。

## RemoteProgressCoordinatorTests の内部試験と公開経路の対応

対象は backend/gateway/GatewayServer.Tests/RemoteProgressCoordinatorTests.cs の全 22 メソッド。行番号は各メソッドの開始行。表中の progress.cpp は server-cpp/gateway/src/progress.cpp、Lifecycle・Read・Lane はそれぞれ tests/progress_lifecycle_test.cpp・progress_read_test.cpp・progress_user_lane_test.cpp を指す。「実装照合」は該当分岐を読んだ証拠であり、参照テストの各入力を C++ で走らせた件数には含めていない。

| C# の試験 | 保護する条件 | C++ の経路と確認方法 |
|---|---|---|
| 12 EventReservationForcesEmptyReadQueryAckAndRechecksSource | event 予約では空の invalidation でも query し、公開前に発行元を再確認する | progress.cpp:319–384 の context 分岐と stage・publish 前後の照合。Lifecycle:144 が context を渡す |
| 31 RetiredGatherRefreshRejectsWhenItsDrainExpiresBeforeTheNextDrainCanBegin | 旧 drain から次の drain へ予約が移らない | progress.cpp:253–258, 278–291 が借りた lease と現在の drain、source を照合。Lifecycle:144,284 |
| 59 AdmissionSendsOnlyFrozenCanonicalMetadataAndStoresCompleteSnapshot | admission 中に入力が変化しても正規の値を送り、検証済み snapshot を保存する | progress.cpp:970–994 で本文を所有し、:842–867 で世代と所有権を調べて格納。progress_session_json_test.cpp:6、Lifecycle:459 |
| 76 AdmissionPreservesOnlyTheValidatedRecoveryDiscoveryHint | 不正な recovery hint を session に持ち込まない | Read:136 がセッション ID と Active 条件を検証。progress.cpp:866 で decode 済みの hint を渡す |
| 92 UnknownCommandBlocksDifferentKeyUntilTheSameKeyIsReplayed | 不明結果のあと別キーを送らず同じキーだけ再試行する | progress.cpp:453–467,550–554。Lifecycle:542 |
| 106 SharedCommandValidatorAllowsSmallerSequenceOutOfOrderAndRejectsUnrecordedState | 正当な小さい sequence の応答を受理し、未記録応答に状態変更を許さない | progress_command.cpp:97–129 の応答検証。Read:91,106 が sequence と未記録応答を検証 |
| 133 CoordinatorRejectsDeepSnapshotViolationsWithoutUpdatingOrUnfencingAnotherKey | 深い snapshot 検証に失敗しても状態と別キーの fence を維持する | Read:118 が HTTP 受理後の深い検証を確認。progress.cpp:453–467,497–554 がキー単位で送信と完了を判定 |
| 172 RefreshQueriesButDoesNotApplyOrCacheAnInvalidDeepSnapshot | 不正な query 応答を公開・保存しない | progress_read.cpp:89–96 が不正な query を拒否し、progress.cpp:329–343,359–384 が有効な player のみに公開を準備し、成功後に格納。Read:118 は deep validator の試験 |
| 190 UnknownAdmissionAllowsOnlyTheSameClaimToRetry | 送信後の不確定な admission は元の claim を確定してから後継へ進む | Lifecycle:98,459 の実 HTTP。progress.cpp:798–804,825–838 が送信結果と後継を処理 |
| 205 RefreshQueriesAppliesThenAcknowledgesAndApplyFailureDoesNotAck | 投影の準備に失敗した query へ ACK を送らない | progress.cpp:343–374。stage 失敗を ApplyFailed とし、Ok の場合のみ ACK、完了後に publish。Lifecycle:257 は送信途中の例外を確認 |
| 220 RefreshNeverAppliesARevisionOlderThanTheCachedSnapshotAndDoesNotCacheCallbackMutation | 古い revision の拒否、callback から独立した query 結果の保存 | progress.cpp:335–343,359–384 の下限照合と target 所有。stage の入力は const PlayerSnapshot&。Lifecycle:672 で revision と baseline を照合 |
| 236 CancellationAfterAdmissionTransportStartsFencesDifferentClaimButAllowsSameClaim | 送信済みの取消しは、結果不明の claim と本文を残す | progress.cpp:798–820 が transmitted のある取消しを保存。Lifecycle:19,98,459 で取消し・凍結本文の再送を検証 |
| 252 CancellationAfterCommandTransportStartsFencesDifferentKeyButAllowsTheSameKey | 実行済みか不明なコマンドの別キーを通さない | progress.cpp:453–467,550–554、Lifecycle:542。公開 bridge の Cancel は C# RemoteProgressCommandBridge.cs:46–51 と同じく pending を保持する（progress.cpp:1007）。内部 ExecuteAsync に個別 token を渡す試験の割り込み位置は非公開 |
| 270 QueuedCommandFreezesItsKeyAndPayloadBeforeAwaitingTheUserLane | 呼び出し側が queue 後に値を変更しても wire の payload は不変 | progress.cpp:1051 からの登録で command と直列化済み文字列を値所有。:466 が同じ frozen_request を使用。参照を共有して mutation を注入する構成はない |
| 296 SuccessfulCommandRefreshesIdleTimeBeforeTrim | 成功直後の consumer を掃除して次の user に枠を渡さない | progress.cpp:497–554 の成功では identity を維持。:806–820,1098–1112 の明示退役が境界。手動 TrimIdle の比較時刻は公開から指定できない |
| 308 PerUserPendingBoundRejectsNinthQueuedWorkAndCancellationReleasesIt | active と待機を区別して同一 user の 9 番目を Busy とし、取り消した待機の容量を返す | progress.cpp:133–155 に waiting・commands・refreshes の合算と FIFO。Lane:5 と下記の実 HTTP による待機中の切断試験 |
| 324 TrackedUserLimitFailsClosedUntilIdleStateIsTrimmed | 枠がないときに要求を拒否し、未使用状態の退役後に受理する | progress.cpp:953–966 で admission identity の上限を検査。Lifecycle:365 で上限 1、切断・確定失敗のあと別の user を受理。C# coordinator の user 単位内部表への時刻指定の trim は比較対象外 |
| 342 PreCanceledNewAdmissionDoesNotConsumeTheTrackedUserSlot | 送信前の取消しが未使用の枠を永久に保持しない | 公開 try_begin_hello の引数に呼び出し元 token はない。progress.cpp:927–994 が同期で予約し、:615–627,806–820 が送信前に取り消した予約を回収。下記の公開試験で別の要求が同じ枠を利用 |
| 354 QueuedAdmissionCancellationDoesNotTransmitOrFenceAndTheLaneContinues | 待機中の取消しは HTTP も Unknown も発生させず、後続を妨げない | progress.cpp:615–627,798–820 で未送信と送信後を区別。下記の実 HTTP 試験で送信した auth ID の列まで検証 |
| 378 QueuedExecuteAndRefreshCancellationDoNotTransmitOrFence | 送信前に中止した仕事から新規の Unknown を作らない | 公開 command の Cancel は pending を保持（progress.cpp:1007）。refresh は :243–269 で cancel と期限を lane 獲得より先に判定。終了時は pool の取り消し、Lifecycle:19 と progress_http_gate_test.cpp:6,45 で検証。内部 API の呼出元 token を二つ同時に操作する手順は非公開 |
| 408 ActiveLeasesKeepAStateReferencedUntilTheOtherAdmissionAndCommandComplete | 一方の取消しや掃除が他方の admission とそれに続く command の状態を消さない | progress.cpp:971–994 の claim・世代設定と queue 挿入はメインスレッドの一呼び出し。:806–820 は最新世代・installed・unknown・lease を検査して退役。command は :426–452,497–516 で consumer と session を保持。公開試験は待機中の取消しと先行 admission の完了を実測。内部 hook で二つの lease を同時停止する区間はない |
| 448 FinalPreSendCancellationLeaseReleaseRemovesThePristineState | 最後の未送信予約が取り消された未使用状態を解放し、次の admission を通す | progress.cpp:615–627 で未送信完了、:806–820 で現世代かつ未使用の identity を削除。下記の公開試験で active の HTTP を保持したまま、取り消された要求の枠だけを再利用 |

C# 本体を対象に `Get-ChildItem backend/gateway/GatewayServer -Recurse -Filter *.cs | Select-String '\.TrimIdle\s*\(|\.BeforeEnterAsync\s*='` を実行し、該当 0 件を確認した。TrimIdle の定義は RemoteProgressCoordinator.cs:750、呼ぶのは上表のテストファイルの 303、337、434 行。BeforeEnterAsync の定義は同 coordinator の 313 行、呼び出しは 327、416、538 行、未設定なら 1077 行で完了済み Task を返す。代入するのはテストの 417、457 行。公開経路の受入では、実 HTTP の到着と応答・取消しの間に観測点を置いた。テスト専用 lease、時刻指定の掃除、独立した coordinator 状態は追加していない。

Lifecycle:815 の CancelQueuedAdmissionBeforeSendRetainsActiveUserAndFreesOnlyItsSlot は同じ user の三つの auth session を使う。実 HTTP で先行 admission の送信を観測して応答を保留し、2 件目を待機させる。上限 2 で 3 件目の予約が失敗すること、2 件目の cancel_peer と drain 後には先行要求が所有権を保持したまま 3 件目を予約できることを確認する。その後に先行応答を解放し、1・3 件目だけが consumer を得て、HTTP が受けた auth ID の列もこの 2 件であることを確認する。この試験で上限を指定する対象は admission の auth session identity 表である。C# 内部 coordinator の user 表の件数や idle timestamp は測っていない。

最終版では試験の peer 引数を lnl::NetPeer に合わせた。共有ツリーで `cmake --build /build/gw-progress --target seamless-gateway seamless_gateway_tests -j2` の末尾は `[158/158] Linking CXX executable gateway/seamless_gateway_tests`、警告 0 件。`/build/gw-progress/gateway/seamless_gateway_tests --gtest_filter='Gateway.*:GatewayDeathTest.*:Progress*:*ProgressProbe*:*ScenarioGate*'` は `75 tests from 17 test suites ran. (2578 ms total)`、`[  PASSED  ] 75 tests.`（host 34、progress 41）。

同じ追加試験を含む固定した写しで `cmake --build /build/gw-progress/work-asan --target seamless_gateway_tests -j2`、`UBSAN_OPTIONS=halt_on_error=1 /build/gw-progress/work-asan/gateway/seamless_gateway_tests --gtest_filter='Progress*:*ProgressProbe*:*ScenarioGate*'` を実行した。末尾は `41 tests from 15 test suites ran. (396 ms total)`、`[  PASSED  ] 41 tests.`。ビルド警告と ASan / UBSan の診断は 0 件。ログは `/build/gw-progress/public-audit-{shared,asan}-{build,tests}.log`。最後の追加は C++ の試験と報告書のみで、前掲の E2E 20 件、C# 比較 286 件、JSON 8 行の実行記録を引き継いだ。
