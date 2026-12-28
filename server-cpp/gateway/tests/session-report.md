# Gateway session 移植・試験記録

## C# 対応

| C# | C++ | 内容 |
|---|---|---|
| GatewaySessionLease.cs:13–35 | config.cpp / config.hpp（host 実装）、session_lease_test.cpp | 環境値と派生周期。session は host の lease_renewal を使う |
| GatewaySecurityOptions.cs:231–283 | session_auth.hpp、session.cpp | 通常トークンと Remote v3 の検証、宣言 user と署名 subject の Ordinal 照合。公開構成の Remote 必須検査は host の config.cpp |
| GatewayEntityIdGenerator.cs:32–152 | session_entity_id.hpp | gateway・起動秒 base36・種別・共有連番。既存 ID の観測 |
| GatewayServer.cs:414–428 | Ports の lease 間隔、session.cpp、social の境界 | リース時刻はメインスレッドで扱う。party reconcile の周期管理は social に依存 |
| GatewayServer.cs:3385–3652 | register_session、begin_hello、try_start_normal_replacement_admission | Remote 公開構成の各 Hello、拒否、再認証、置換、fresh-auth、pending の取消 → 登録 |
| GatewayServer.cs:6308–6401 | terminate_session、pending_normal_replacement | 同一参照の除去、所有権と presence の解除、リンク先への退場通知。保持元と staged の同一性を shared_ptr で照合 |
| GatewayServer.cs:6612–7027 | session.cpp の ownership / presence API、Stage::lease_renewal | 所有取得・更新・解放、fence の照合、deferred presence、通常／保持元／staged／回復対象の sweep |
| GatewayServer.cs:9542–9725 | remove_peer、remove_zone_peer、terminate_session | 切断、Zone 索引と再照会、ClientLeave の重複排除、切断時の party・guild・chat 順序。transport が最後に冪等な unlink を行う |

| 受信登録 | ソケット・channel | 実装 |
|---|---|---|
| 902 SessionHelloPacket | client / zone、1 | Remote は ProtocolMismatch、zone 側は先に disconnect |
| 903 SessionHello2Packet | client / zone、1 | protocol_version 2 と署名済み v3 を検証してメインスレッドで入場を処理 |
| 904 SessionHelloTradePacket | client / zone、1 | ProtocolMismatch: trade proof mode is not enabled. |

## 単位間の契約

| ファイル | 呼び出し口 | C# の箇所・仮実装・試験への影響 |
|---|---|---|
| progress.hpp / progress.cpp | try_begin_hello、cancel_peer、cancel_auth_session、cancel_session、disconnect_session | GatewayServer.cs:3501–3651, 6320–6385。最初の未実装戻り値は progress 担当の実装へ交代した。有効 Hello の E2E で使用 |
| gameshared.hpp / gameshared.cpp | current_progress_catalog、resolve_vitals | 3637,3647,6968。カタログ未ロードの nullopt と既定 vitals は gameshared 担当へ引き継ぎ済み。C# のファイル読込失敗は Empty で fingerprint を計算する |
| placement.hpp | begin_recovery、schedule_recovery_retry、clear_pending_transfer | 8752,8864,8920。placement 担当の実装。Zone 切断後の復旧・再入場で使用 |
| social.hpp / social.cpp | remove_guild_progress_session、remove_last_guild_invite_revision、remove_party_reconcile_session、handle_party_disconnect、broadcast_party_state、handle_guild_disconnect、broadcast_guild_state、forget_chat、publish_party_presence_changed | 6349–6375, 6998–7019。単位未初期化時の仮実装は no-op、グループ変化は false。グループへの online/offline 配信は social 統合待ち |
| recovery.hpp / recovery.cpp | is_normal_disconnect_user_pending、is_normal_disconnect_ownership_lost、is_normal_disconnect_handed_to_recovery、has_active_replacement、has_active_admission_by_user、is_normal_disconnect_pending | 3509–3521, 3546–3560, 6692。空の coordinator では false。置換・保持・回復 E2E が実装待ち。is_deferred_remote_exhausted_disconnect の実装は progress 担当 |
| recovery.hpp / recovery.cpp | try_reauthenticate、has_active、try_get_unique_active_admission_by_user、try_get_frozen_active_admission、try_resolve_normal_replacement_source_session、try_begin の2種、try_reauthenticate_incoming、needs_successor_register、fail_replacement | 3524–3609, 9643。照会は false または空、開始は rejected または false、fail は no-op。通常置換と fresh-auth の統合待ち |
| recovery.hpp / recovery.cpp | retained_normal_replacement_sources、pending_remote_zone_admissions、pending_remote_zone_admission、gather_recovery_target_sessions、remove_gather_recovery_target、fail_remote_zone_admission、record_normal_disconnect_ownership_loss、remove_retained_normal_replacement_source、try_retain_normal_replacement_source | 6324, 6690–6809。空の台帳は空 snapshot、false、no-op。回復・staged lease の統合待ち |
| transfer.hpp / transfer.cpp | on_remote_transfer_peer_lost、has_dedicated_remote_transfer_obligation | 9544,9652。no-op、false。転送中の切断に必要 |
| topology.hpp / topology.cpp | remove_zone | 9617–9618。未初期化の ghost topology に対する no-op。切断時に、同じ routing ID の後継 Zone を消さないために使用 |

隔離単体試験の session_dependencies.cpp は Progress、カタログ、placement の一部を試験用に差し替える。session、符号化、UDP transport、所有権の InMemory ストアは実コードを使う。通常の seamless-gateway にはこの試験用ファイルをリンクしない。外部呼び出しの worker は session 自体では起動しない。

## 比較の基準

開発コンテナで実行した C# の参照試験は、次のコマンドで 58 件すべて成功した。

```powershell
./server-cpp/tools/dev.ps1 dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --artifacts-path /build/gw-session-ref --filter 'FullyQualifiedName~GatewaySessionLeaseTests|FullyQualifiedName~GatewaySecurityOptionsTests|FullyQualifiedName~GatewayEntityIdGeneratorTests|FullyQualifiedName~SessionOwnershipTests'
```

```text
Passed!  - Failed: 0, Passed: 58, Skipped: 0, Total: 58
```

.NET 10 で Ordinal の Dictionary に a, b を登録し、a を消して c を追加した際の Keys は c, b。比較プログラムの実行先は /build/gw-session-ref/dictionary-order。C++ の SessionTable に同じ操作を行う SessionDirectory.ReusesRemovedEntryBeforeLaterLiveSessions にこの実測値を固定した。session の正常置換台帳も DotnetDictionary を使い、参照値の書換えと列挙順を分けている。

## 再ビルドと切断時の照合

GatewayServer.cs:3561,3585 の置換開始時に、Zone 登録の各索引、登録世代、参照と併せて Ports::peer_is_connected を照合する。SessionPackets.ReplacementRequiresConnectedPeerIncarnation は未登録、現行 peer の接続、同じ peer ID の別 incarnation の順に false、true、false を検査する。GatewayServer.cs:6341 の handoff 削除も参照同一性で照合する。UDP 切断試験では同じ session ID の二つの handoff のうち、後継セッションのものが残ることを検査する。

GatewayServer.cs:6357–6362 相当の gameshared 台帳破棄は、GuildProgress の削除に続いて forget_gameshared_session を呼ぶ。gameshared が permit と skill の破棄を一つの関数にまとめているため、C# でその間に入る social の削除は呼び出しから戻った後に行う。5059–5060 の初期同期後の permit は SOURCE-MAP.md:166 の placement 担当。

再現コマンド（PowerShell、開発コンテナ）。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/gw-session -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway'
./server-cpp/tools/dev.ps1 cmake --build /build/gw-session --target seamless-gateway seamless_session_tests seamless_session_packet_tests
./server-cpp/tools/dev.ps1 ctest --test-dir /build/gw-session -R '^Session(Auth|Packets|EntityId|Lease|Ownership|Directory)\.' --output-on-failure
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/gw-session/asan -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway' -DSEAMLESS_SANITIZE=ON
./server-cpp/tools/dev.ps1 cmake --build /build/gw-session/asan --target seamless_session_tests seamless_session_packet_tests
./server-cpp/tools/dev.ps1 ctest --test-dir /build/gw-session/asan -R '^Session(Auth|Packets|EntityId|Lease|Ownership|Directory)\.' --output-on-failure
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-session/seamless-gateway -ArtifactsName e2e-gw-session -Filter 'FullyQualifiedName~TamperedAndExpiredTokensAreRejected|FullyQualifiedName~ValidTokenAndRegisteredZoneEstablishASession'
```

## 残る対応

切断時の remote command 中止、pending admission と gameplay binding の削除、zone progress controls の削除、fresh-auth drain の peer 単位の破棄、回復中の client 切断、guild presence snapshot の再利用は C# と同じ順序で全サービスをまたぐ検証が残る。一部の台帳は対応する他単位の実装または呼び出し口が未接続。回復と通常置換の仮実装を通した単体試験は、本番での再接続、置換、Redis 失効の E2E 証拠には含めていない。例外時のログ本文と全 metrics の一致も未確認。

## 最終実測

通常構成の全体ビルドで [87/106] Linking CXX executable seamless-gateway、[106/106] Linking CXX executable gateway/seamless_session_packet_tests。/build/gw-session/session-retry.log に warning: は 0 件。通常の ctest は「100% tests passed, 0 tests failed out of 10」（0.26 秒）、ASan / UBSan の ctest は同じく 10/10（1.24 秒）。後者のビルドは gameshared 終了処理と同一参照の handoff 試験を含む。並行して変更された全単位について通常版とサニタイザー版のソース時点が厳密に一致することは保証していない。

E2E の実行時に CMake の configure_file 追加と再構成が前後したため、次のコマンドで配備した。

    ./server-cpp/tools/dev.ps1 cmake -E copy_if_different backend/gateway/GatewayServer/items.json backend/gateway/GatewayServer/quests.json backend/gateway/GatewayServer/skills.json /build/gw-session/

Gateway だけを /build/gw-session/seamless-gateway に置き換えた結果は「Failed: 1, Passed: 1, Skipped: 0, Total: 2」。TRX は /build/e2e-gw-session/results/_3348223f43e7_2026-11-22_16_14_32_net10.0.trx。TamperedAndExpiredTokensAreRejected は成功。ValidTokenAndRegisteredZoneEstablishASession は ProgressServer の normal/session と ZoneManager の Register・GetZone がいずれも HTTP 200 まで進み、初期 handoff で「Rejected: Zone connection failed.」となった。以前のカタログ未配備時の「Remote admission is unavailable.」から先へ進んでいる。

この E2E で実際に使ったバイナリでは topology の verify_zone_registration は常に false を返す。objdump -d --start-address=0xabd70 --stop-address=0xabd77 /build/gw-session/seamless-gateway の出力末尾は xor %eax,%eax / ret。placement がこの判定で登録を拒否すると、Zone の切断時に session が待機中の初期 join へ上記の拒否を返す。recovery の dispatch_remote_initial_placement もこのビルドでは空の関数。並行開発中の共有ツリーでは topology の実装がすでに更新されており、その版と recovery の配置確定処理を統合した E2E 成功は今後の受入条件となる。

## 追試（置換台帳と終了処理、2026-11-23）

**正常ログインの E2E が成功した。** 上の「Zone connection failed.」は以前のビルドの結果。今回は topology と recovery を含む写しで Gateway だけを差し替え、ValidTokenAndRegisteredZoneEstablishASession を 1 回実行した。TRX は /build/e2e-gw-session/results/_fe57a80426cf_2026-11-22_17_28_55_net10.0.trx。

| C# | 今回の実装・確認 |
|---|---|
| GatewayServer.cs:4787,6776 | pending_normal_replacements(Ports&) は DotnetDictionary の生存枠順で shared_ptr をコピーした vector を返す。列挙中に登録が外れてもその時点の列挙対象と個体を保持する。lease sweep もこの写しを使用する。 |
| 4819 | for_each_pending_normal_replacement(Ports&, visitor) は同じ辞書の Values を直接列挙する。visitor が借りるのは各個体で、診断フィールドの更新も当該個体に反映される。recovery は診断にこちら、successor の処理に上の vector を使う。 |
| 3534,3643–3649,4735,6328,9591 | admission_started を staged と別に保持する。開始済みなら同じ個体を返し、再開が失敗しても旧 staged を保持する。成功時に新しい staged と true を設定する。再認証での stale stage 取消、終了、切断時は C# と同じ分岐で false に戻す。4735 の更新は recovery 側。 |
| 6331–6354 | lifecycle.CancelSession の後で cancel_progress_commands を呼ぶ。guild/friend consumer を解放した後で admission_ledger の pending から session ID を取り除く。directory の同一参照解除後に gameplay_bindings を ID で解除する。旧個体の終了で後継の directory 登録は残ることを試験した。 |
| 6357–6362 | revoke_adventure_permit_session → forget_remote_adventure_operations → guild invite と party reconcile の削除 → remove_skill_execution_session。包括関数の呼び出しを置換した。6361 の PendingZoneProgressControls には session が呼べる削除口が見つからず未接続。 |
| 9544–9691 | transfer の通知後に Zone event capability を無効化し、Zone の索引削除には利用可能な現行 endpoint を渡す。未取得なら最後の登録アドレスで削除する。gather の pending control zone を handoff の処理前に解除する。gameshared の Zone entity は gameshared の peer callback が担当する。 |
| 制御送信 | session の ClientLeave と SessionRejected は全て Ports::send_control をその場で呼ぶ。独自の直列化、送信の bool による分岐、送信箇所を囲む独自 catch はない。共通実装の直列化例外は受信 transaction へ伝播し、トランザクションの presence と通知は従来どおり effect に積む。 |

今回の実行コマンド（写しを配置した /build/gw-session/replacement-work を使用）。

    ./server-cpp/tools/dev.ps1 cmake -S /build/gw-session/replacement-work/server-cpp -B /build/gw-session/replacement-work/build -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway'
    ./server-cpp/tools/dev.ps1 cmake --build /build/gw-session/replacement-work/build --target seamless-gateway seamless_session_tests seamless_session_packet_tests -j2
    ./server-cpp/tools/dev.ps1 ctest --test-dir /build/gw-session/replacement-work/build -R '^Session(Auth|Packets|EntityId|Lease|Ownership|Directory)\.' --output-on-failure
    ./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-session/replacement-work/build/seamless-gateway -ArtifactsName e2e-gw-session -Filter 'FullyQualifiedName~ValidTokenAndRegisteredZoneEstablishASession'

    [52/66] Linking CXX executable seamless-gateway
    [66/66] Linking CXX executable gateway/seamless_session_packet_tests
    100% tests passed, 0 tests failed out of 12 (0.13 sec)
    Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1, Duration: 10 s

final-build.log の warning: は 0 件。リンク・単体確認後、開始時点から変更がないことを照合した共有ツリーの session.hpp、session.cpp、session_packets_test.cpp、session_dependencies.cpp に反映した。この追試の対象は通常構成。ASan / UBSan は前回の 10 件の結果で、今回追加した 2 件は通常構成の結果。

単位間で残るのは、recovery の 4735 と 4787 / 4819 の利用側接続、fresh-auth drain の peer ごとの解放、normal replacement successor lease の終了時の除去、回復中の client 切断、exhausted disconnect の peer ごとの除去、zone progress controls の削除、guild presence snapshot の再利用。social の既存削除 API と gather control zone の削除 API は今回の写しで仮実装。これらの状態を伴う切断・再接続や置換 E2E は今回の正常ログイン 1 件では検証されない。
