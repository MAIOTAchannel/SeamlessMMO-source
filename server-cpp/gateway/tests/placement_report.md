# Gateway placement の移植と検証

## C# との対応

行番号の基準は backend/gateway/GatewayServer/GatewayServer.cs。公開版の Remote 構成が対象。

| C# | C++ 実装 | 対応 |
|---|---|---|
| InitialZoneSelection.cs、RecoveryPolicy.cs | placement_selection.cpp | 名前の優先順位、Unicode 空白、既定ゾーン、再試行と単調時計の期限 |
| 429–488 | state.hpp の共有索引、placement_queries.cpp、placement_npc.cpp、placement_releases.cpp | セッション・ゾーンの索引はメインスレッド所有。RPC の完了を世代付きで引き渡す |
| 4711–4783 | placement.cpp | consumer の所有権を検査し、同一認証の再開、正常置換、cleanup tombstone を recovery に渡す。通常経路はセッションを公開して初回照会 |
| 4908–5085 | placement_queries.cpp、placement_npc.cpp | pending handoff・NPC・gather recovery で接続を共有。Remote の FinalizeRemoteJoin は cleanup 枠と二重入場を検査して recovery に渡す |
| 7028–7527 | placement.cpp、placement_queries.cpp、placement_npc.cpp | 登録 V1–V4 の検証、登録 ACK、登録通知、待機中の join と NPC の順。プレイヤー転送要求、NPC 座標変換 |
| 7718–8312 | placement_queries.cpp、placement_fence.cpp、placement_rpc.cpp、placement_releases.cpp | GetZone、所有権・参照・世代・版の検査、接続失敗時の初回限定再試行、ReleaseZone、Remote prewarm、recovery の ClientJoin |
| 8607–8937 | placement_recovery.cpp | retiring peer、期限切れ binding、転送期限の順。再取得の開始、除外、期限、再試行、切断と転送状態の解放 |
| 9726–9817 | placement_queries.cpp、placement_npc.cpp | PendingJoin は元のセッションの弱参照を検査。NPC は共有 ZoneCoordinateFrame で位置だけを変換 |
| GatewayExecutableRun.cs:423–429, 521–535 | placement_rpc.cpp | GetZone、ReleaseZone、GetRuntimeZoneTopology の gRPC-Web。Release は期限・grpc-timeout ともになし。停止時は channel Dispose 相当の取消 |
| RemoteGatewayAdmissionBridge の transport factory | placement_progress.cpp、placement_queries.cpp | Progress の prepare、activate、cancel、close、orphan close、switch。bridge のエントリ、世代と permit は progress 所有 |

## 受信登録

両ソケットの制御チャンネル 1 に登録。C# の登録行と C++ の関数を示す。

| C# 登録行 | packet | C++ |
|---:|---|---|
| 906 | ZoneRegister4Packet | subscribe_registration<4> |
| 907 | ZoneRegister3Packet | subscribe_registration<3> |
| 908 | ZoneRegister2Packet | subscribe_registration<2> |
| 909 | ZoneRegisterPacket | subscribe_registration<1>。Remote の旧版拒否 ACK |
| 930 | ZoneTransferRequestPacket | register_player_zone_queries の transfer |
| 931 | NpcTransferPacket | register_placement_npc |
| 934 | ZonePrewarmCancelPacket | register_placement。現行 peer と転送状態を検査 |
| 935 | TransferReadyPacket | register_placement。C# の Remote ガードと同じく経路変更を行わない |

## 対象外（Legacy 専用）

公開版の起動ガードは GatewayRemoteArtifactHooks.cs:21–35 と config.cpp:87–88。GatewayServer.csproj:21–32 は Legacy の inventory・status・quest・skill・persistence の実装を Compile Remove する。GatewayRemoteArtifactHooks.cs:50,70 は Legacy persistence の存在確認・ロードをともに false に固定する。

| C# の処理 | 到達しない理由 |
|---|---|
| GatewayServer.cs:5008–5070 FinalizeJoin、5059–5060 の full sync 後の permit | 4713–4719 は RemoteProgressConsumer のない初回セッションを拒否。7730–7731 は consumer が存在すれば FinalizeRemoteJoin を選ぶ。Remote の full sync は 5619–5621 の recovery 側で完了する |
| 7058–7060 V1 を generation 1 として再登録 | 7047–7056 は Remote の V1 に拒否を返して終了 |
| 8047 付近の通常 legacy handoff と 8109–8218 の旧 TransferReady 確定 | 通常 transfer は 8035–8043 で Remote transfer へ渡して終了。Remote でも使う recovery handoff は実装。8105–8109 は旧 Ready を無視 |
| 8234–8274 の legacy prewarm と 8300 以降の Legacy vitals | 8228–8233 の Remote 早期 return、8281–8298 の Remote combat projection により到達しない |

指定 E2E はいずれも Remote。ValidTokenAndRegisteredZoneEstablishASession の FakeZoneServer.Start は FakeZoneServer.cs:245 の既定値 true。UnityAuthClient_V2SessionJoinsRemoteZone は UnityAuthSessionE2ETests.cs:18 で true を明示する。

## 他の単位との接続

- topology の verify_zone_registration は Adventure E2E 実行時に暫定拒否。その後、担当が ghost topology の世代・ID・論理名を検証する実装を追加した。named_starter_town_transfer_allowed は既定の辺を実装。ZoneAdjacency.cs の動的な変更は topology が所有。
- recovery の retain_normal_replacement_successor、has_pending_gather_recovery_zone / remove_pending_gather_recovery_zone、release_fresh_auth_drain_session、handle_initial_join_recovery、stage_initial_cleanup_if_needed、remote_initial_cleanup_slots_used、dispatch_remote_initial_placement を recovery の ledger に接続する契約を置いた。recovery 担当が初回 admission の dispatch と cleanup の一部を実装済み。各 ledger の個別の受入は担当側で行う。
- 登録 ACK 後の request_initial_cleanup_ack_retry_for_zone、notify_zone_event_registration、notify_recovery_registration、notify_remote_transfer_authority、notify_gather_recovery_and_pump_cleanup は C# と同じ呼び出し順。recovery と transfer の本体は各担当へ引き継ぐ。
- transfer の try_begin_remote_transfer / try_defer_remote_transfer は暫定 false。admin の accept_pending_admin_topology_transfer / complete_pending_admin_topology_transfer は未設置の admin 要求索引に対する暫定動作。
- progress の open_progress_placement_bridge / close_progress_placement_bridge が bridge と transport のライフサイクルを接続する。session 切断・正常置換でも、ID の再利用と元の参照を区別すること。

## 実測した外部比較と追加 E2E

開発コンテナ内で各サービスを別々に起動し、同じドライバで照会した。起動した当該 PID だけを各実行後に停止した。

~~~sh
ZONEMANAGER_GRPC_PORT=47621 /build/zonemanager/zonemanager/seamless-zonemanager
/build/gw-placement/probe/zm-driver http://127.0.0.1:47621
ZONEMANAGER_GRPC_PORT=47621 dotnet /build/gw-placement-ref/bin/ZoneManagerServer/release/ZoneManagerServer.dll
/build/gw-placement/probe/zm-driver http://127.0.0.1:47621
~~~

両実行の末尾は同一。実際に登録した zone の manager ID、runtime ID、戻りポートをドライバ内でも検査した。ドライバのソースは placement_compare.cpp。

~~~text
topology=1 runtime=27 player=1 npc=1 release(stale,matched,repeated)=0,1,0
topology=1 runtime=27 player=1 npc=1 release(stale,matched,repeated)=0,1,0
~~~

~~~powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-placement/seamless-gateway -ArtifactsName e2e-gw-placement -Filter 'FullyQualifiedName~AdventureTrailRemoteE2ETests'
~~~

~~~text
AdventureTrailRemoteE2ETests.cs:line 31
Results File: /build/e2e-gw-placement/results/_0953a5a8006b_2026-11-22_16_03_52_net10.0.trx
Failed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1, Duration: 58 s
~~~

この実行では ZoneManager の登録を観測したが FakeZone の GatewayHello 受信ログは 0 件。起動バイナリの register_topology は空で、初期 snapshot から ensure_recovery_connection を呼ぶ入口が存在しなかった。verify_zone_registration も暫定 false だった。FakeZoneServer.cs:156,1315–1343 は Remote の既定で V4 を使う。799,1384–1388 は accepted ACK だけで待機を解除する。AdventureTrailRemoteE2ETests.cs の V2 という解説と実装が食い違う。5610 の record_zone_join_event は SOURCE-MAP の 5086–5883 に含まれ、recovery 担当に引き継いだ。

## 指定した初期入場 E2E

~~~powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-placement/seamless-gateway -ArtifactsName e2e-gw-placement -Filter 'FullyQualifiedName~ValidTokenAndRegisteredZoneEstablishASession|FullyQualifiedName~UnityAuthClient_V2SessionJoinsRemoteZone'
~~~

~~~text
Results File: /build/e2e-gw-placement/results/_4499f66e30ab_2026-11-22_16_15_02_net10.0.trx
Failed!  - Failed:     2, Passed:     0, Skipped:     0, Total:     2, Duration: 1 m 25 s
~~~

ValidTokenAndRegisteredZoneEstablishASession は SessionHello 後に FakeZone 側で GatewayHello を観測したが、クライアントは「Zone connection failed.」で拒否された（AuthToGatewayE2ETests.cs:131）。この実行バイナリの topology verifier は登録を拒否して切断する。その切断により session.cpp の pending 初回参加エラーが返る。UnityAuthClient_V2SessionJoinsRemoteZone は SessionHello の前、UnityAuthSessionE2ETests.cs:19 の WaitForRegistration で失敗した。両テストともこの時点では Remote の FinalizeRemoteJoin へ到達していない。

## C# の参照試験

~~~sh
DOTNET_PROCESSOR_COUNT=2 NUGET_PACKAGES=/build/gw-placement-ref/packages dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --artifacts-path /build/gw-placement-ref --disable-build-servers -m:1 -p:RestoreDisableParallel=true --filter 'FullyQualifiedName~ZoneQueryFenceTests|FullyQualifiedName~InitialZoneSelectionTests|FullyQualifiedName~RecoveryPolicyTests|FullyQualifiedName~ZoneCoordinateFrameTests|FullyQualifiedName~ZoneRegistrationWireContractTests'
~~~

~~~text
Passed!  - Failed:     0, Passed:    28, Skipped:     0, Total:    28, Duration: 187 ms - GatewayServer.Tests.dll (net10.0)
~~~

C++ の通常・ASan/UBSan で初回の 24 件が全件合格した。実 UDP 試験は本物の Transport と LNL ソケットでトポロジ 1 行を手動で入力し、固定の登録照合関数で accepted までを確認した。実際の ZoneManager からの discovery と Redis の authority 照合はこの単体試験の対象に含まない。RPC を受けても返信しない相手を使った試験では Release が未完了のまま別の GetZone が完了し、Gateway の停止も完了した。player / NPC / topology の実行中の RPC も個別に停止時の取消を確認した。
共有 gateway_control_validation.hpp の 19 packet 型と、この単位が受け取る 8 型を照合した。共通する型はなく、同ヘッダから置換する検証はない。担当内の NPC の位置変換には gameshared::ZoneCoordinateFrame を使用している。

## 追加した公開契約

admin 用に共有した ensure_zone_connection と complete_handoff は GatewayServer.cs:4908–4936,8031–8044 が原本。GatewayAdmin.cs:180–198 は登録済みの authoritative destination に即時 handoff する。334 の topology fallback は接続を開始または再利用し、登録が終わるまで join を待つ。EnsureZoneConnection 自体には登録先索引による即時 handoff はない。

停止時には player / NPC / topology の問い合わせと Release が host に実行器を登録し、同じ停止期限を使う。前者は submit_zone_query のコールバック引数に渡る世代の stop_token を HTTP まで渡す。進行中の Release は別の実行枠を使う。submit_zone_query の投入時点、reply・例外の扱いと main loop への戻し方は placement.hpp に記載した。session が所有する remove_peer と stop_session_after_ownership_loss も既存処理へ接続した。

初期選択の trim_zone_name は gameshared::trim を使用し、Progress の HTTP 文字列検証は Normal client と同じ progress_nonblank を使う。C# のハッシュ辞書の列挙に順序依存がある activation の再試行と除外 manager の列挙には net10 の DotnetDictionary を使う。

transfer の dispatch_deferred_transfer_request は GatewayTransferOrchestrationHostBinding.cs:280–288 に対応する。保存済み peer・packet を元のハンドラで同期処理する。ネットワーク受信を再現する必要はなく、受信パケット数を増やさない。呼び出し元で intent を確かめた後、元の transfer の検査を同じ順で行う。

## 共有版での E2E 再検証

`./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-placement/seamless-gateway -ArtifactsName e2e-gw-placement -Filter 'FullyQualifiedName~ValidTokenAndRegisteredZoneEstablishASession|FullyQualifiedName~UnityAuthClient_V2SessionJoinsRemoteZone|FullyQualifiedName~AdventureTrailRemoteE2ETests'`

~~~text
Results File: /build/e2e-gw-placement/results/_b960cd3d387b_2026-11-22_17_42_19_net10.0.trx
Failed!  - Failed:     2, Passed:     1, Skipped:     0, Total:     3, Duration: 1 m 48 s
~~~

ValidTokenAndRegisteredZoneEstablishASession が合格した。UnityAuthClient_V2SessionJoinsRemoteZone は UnityAuthSessionE2ETests.cs:19、Adventure は AdventureTrailRemoteE2ETests.cs:31 の登録待機で失敗した。両者ともセッション開始前で、TRX に GetRuntimeZoneTopology の HTTP 200 があり、FakeZone の GatewayHello 受信ログは 0 件。GatewayServer.cs:5956,5970–5997 に対応する、snapshot_global の各行から ensure_recovery_connection を呼ぶ処理がこのビルドの本番側にない。topology / recovery の担当へ引き継いだ。手動 discovery からの UDP 往復と、セッションから最初の照会を起こす E2E は、それぞれ別に合格している。

登録の拒否は GatewayServer.cs:7048–7056,7085–7186 と同じ順序で ACK を直送し、同じ呼び出し内で切断する。RemoteRegisterV1RejectsBeforeDisconnect で、外側のトランザクションを abort する前に ACK と切断が両方起きることを確認した。GatewayHello の送信だけが bool を検査し、false のとき hello_sent から peer を外す。GatewayServer.cs:475–482 と同じく、直列化例外はここで捕捉しない。

## 引き継ぎ差分の照合と最終単体試験

差分 6 ファイルを c186195a と比較し、GatewayServer.cs:7145 の空白名称ガード、8107 の Remote TransferReady のログ、9732 以降の pending join のセッション参照一致を残した。本番の transport が供給するコールバックを未設定として扱う追加分を戻した。試験では初回接続失敗後の manager 除外と予約版 2、recovery の失敗先除外・20 秒の期限・遅延切断、転送パケットの非有限値と NPC の残存時間 -1 を検証する。作業途中の試験にあった HTTP ヘッダのアクセサを修正し、recovery 試験で presence が依存する gameshared を本番と同じ入口で初期化した。初回照会を 2 回受ける試験の受信記録には同期を設け、重複した期待値を取り除いた。

NormalProgressClient.cs:409–423 に合わせ、2xx の placement DTO を検証できなかった場合だけ NormalHttpResult::reject_invalid_response を呼ぶ。実装済みの NormalProgressHttp と GatewayMetrics を使い、正当な Outcome=Unavailable、PlacementId 不一致、壊れた JSON の順に 3 件送った。戻り値は全て Unavailable、gateway_route_operations_total の ok は 1、error は 2。InvalidResponse の診断も 2 回だった。

開発コンテナ内で次を実行。通常と Debug の ASan/UBSan（SEAMLESS_SANITIZE=ON）の両方で実行ファイルまでリンクした。resumed-build.log と両方の accepted-build.log の warning: / error: は 0 件。

~~~sh
for dir in /build/gw-placement /build/gw-placement/asan; do
  cmake --build "$dir" --target seamless-gateway seamless_placement_tests -j2
  (cd "$dir" && ./gateway/seamless_placement_tests)
done
~~~

~~~text
[==========] 29 tests from 10 test suites ran. (89 ms total)
[  PASSED  ] 29 tests.
[==========] 29 tests from 10 test suites ran. (218 ms total)
[  PASSED  ] 29 tests.
~~~

未比較の範囲は多数の同時 RPC が継続する場合の負荷上限と、他単位の ledger を含む restart・recovery の全経路。C++ は世代別 stop token と個々の jthread、C# は独立の Task を使用する。無応答 RPC と停止の挙動は上記試験で確認した。C# と Unity のソースには変更を加えていない。

最終ビルドで同じ 3 件の E2E フィルタを再実行した。ValidToken は合格、Adventure と Unity は同じ登録待機で失敗し、両失敗テストの個別ログで GatewayHello は 0 件。PumpLifecycleRecovery 側の接続を recovery 担当が引き継いだ。

~~~text
Results File: /build/e2e-gw-placement/results/_5d7ac0577df5_2026-11-22_21_40_42_net10.0.trx
Failed!  - Failed:     2, Passed:     1, Skipped:     0, Total:     3, Duration: 1 m 32 s
~~~
