# Gateway 受付の移植・試験記録（担当07）

C++ の `GatewaySession` を待受中の `lnl::NetManager` に接続し、Update で `update(unscaledTime)`、FixedUpdate の admission 処理位置で `pump_admission(DateTime.UtcNow.Ticks)` を呼ぶ。署名検査には gameshared を使う。移動担当には位置、速度、入力、初回 import の単調時計時刻と cooldown のコピーを渡す。転送の catch-up は unscaled の受信時刻を基準に最大 0.5 秒を 1/60 秒以下に分ける。実 Gateway と DurableAdmissionCoordinator で初回 Active とクライアントの Accepted を確認した。実ゲームの host と cold recovery は未確認。

## C# との対応

パスは Unity の `Assets/` からの相対。行範囲は SOURCE_MAP に従う。

|移植元|C++ と到達範囲|
|---|---|
|_Server/Scripts/GatewayConnector.cs 1–565|gateway_session・transfer_control の peer、session、pending、prepared、early handoff、negative・cleanup 再送状態。停止指示と非同期完了の照会は begin_outbox_shutdown と pump_outbox_shutdown。計画退避の波と全プロセスの終了は host の結合範囲。|
|同 728–1819|gateway_session の接続・登録・切断、control_dispatch の購読、transfer_control の join・取消・commit、event_channel。Guardian ACK、drain、gather、retirement、starter town、NPC、戦闘は型付きの受信口。後段のゲーム処理・永続処理は別途接続が必要。|
|同 1820–3406|transfer_control の Ready 前後の照合、Ready・負結果再送、handoff-first と join-first、activation と catch-up。gateway_session の cleanup proof、ターゲット生成要求。gather、source retirement、normal applied、transfer drain の再送と所有 peer の交代を実装。退役処理は1フレーム1 claim で、entity または参加世代が交代すると abort する。環境設定一式と実 durable coordinator を使った退役は未確認。冒険地点は session、転送世代、zone、node、alive、ローカル平面距離の順に照合する。NormalCloseCoordinator の begin と dequeue_ready は担当09を呼び、実 PlacementNormalCloseCoordinator との結合と Ready 注入による再送時刻の試験がある。NormalClose は exact Begin/Ready と同一 peer 再送間隔を再現した。guardian は 09 の GuardianOutbox で先に retry state を保存して現在の owner に送る。|
|同 3826–3860（05・06 への契約）|GatewayEntities の sessions、npcs、ghosts は共通 DotnetDictionary の Unity Mono モード。active は prewarm を除外、attackable はその後に Entity/Player の ghost を追加する。npc・ghost の登録は生成・破棄を行う呼出側が担当。|
|同 5275–5660|gateway_session の targeted payload、spawn 中の 32 packet / 1 MiB 制限、sequenced snapshot、登録 lineage と recovery 送受信。Admin scene は選択済みの scene 名を呼出側から受け取る。remote binding は正引き・逆引き・ユーザー・durable tuple を照合する。各種 gameplay packet の組立は担当08と接続が必要。|
|_Server/Scripts/Server.cs 1–213|lnl の接続受付・共有キー、既定 peer 上限 9999、切断イベント。待受の生成例は tests/gateway_session_peer.cpp。プロセス起動と CLI 設定は担当11。|
|_Shared/Scripts/NetworkManagerBase.cs 1–307|gateway_session の poll、control dispatch、チャンネル1の ReliableOrdered、2の Sequenced、3の ReliableOrdered。通常チャネル上の単独イベント型を配信しない。|
|_Shared/Scripts/Networking/BoundedEventChannelPolicy.cs 1–255|gameshared の具象 policy と event_channel の lnl adapter。実効 MTU 一致、prepare、activate、publish、失効と purge。受信は Terminal2、送信は Request2。|
|_Server/Scripts/Packets/GatewayControlPackets.cs 1–934|netpacket/generated/packets.hpp の C# 名と型 hash を使う。control_dispatch と transfer_control はパケットの値を渡す。|
|_Shared/Scripts/Packets/AdminWorldSceneBindingPacket.cs 1–14|send_admin_scene で ClientScene、ZoneName、ZoneId、BootLifecycleId を送信。現 scene の選択は host が供給する。|
|同 CombatPackets.cs 1–200|生成済み型。所有 peer の確認後、戦闘ステータス更新は host の control、スキルは cooldown 判定を経て execute_skill へ渡し、Zone から ExecuteSkillResultPacket を返信する。|
|同 EntityPackets.cs 1–31|生成済み型。legacy entity binding と interest settings の入口。durable lifecycle の exact tuple と現在の owner が一致したときに remote binding を送る。transfer の duplicate Activated 受理後にも同じ placement の binding を再送する。|
|同 MovementPackets.cs 1–37|対象別 snapshot sequence と channel 2。内側の移動パケット作成は担当04・08。|
|同 StarterTownServicePackets.cs 1–58|生成済み request の所有 peer、durable lifecycle、zone generation、boot、entity、共有 StarterTown カタログと距離を検査し、Verified / Unavailable と要求の BindingNonce を返す。|
|同 TradePackets.cs 1–101|生成済み型。内側の gameplay payload を targeted 送信できる。専用の trade handler は C# 受付の購読対象外。|
|同 ZoneTransferPackets.cs 1–34|prewarm、cancel、transfer ready、任意の直前 vitals、対象別転送シーケンス。|
|_Shared の ZoneTransferSkillHandoffProtocol.cs 279–328|gameshared の ZoneTransferSkillHandoffImportLedger を使用。再生 ACK、activation 用 import 時刻、exact abort / release の入口。|
|Progress/ZoneOutboxAdmissionCoordinator.cs 90–303、lifecycle recovery transport coordinator|担当09への admission.hpp、recovery.hpp。durable 結果・activation・proof、commit と接続 incarnation、recovery の bind / unbind / registration / inbound / outbound を宣言。試験では TestAdmission が完了順序を与える。|

C# の GatewayConnector は Register4 を送る。GatewayHello と ZoneRegisterAck に nonce 欄はなく、StarterTown の BindingNonce は検証結果で要求値を返す。secret には common の固定時間比較を使った。旧 Register 型の送信を追加する版交渉は行っていない。legacy spawn の joinVersion はセッション単位の 32-bit 符号付き値で、加算は C# の unchecked と同じビット幅で折り返す。古い接続の非同期完了は per-incarnation capability でも照合する。

## 検証条件と再現コマンド

開発コンテナの Linux x86-64。PowerShell をリポジトリ直下で実行する。

```powershell
$modules='-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;zone'
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-07 -G Ninja $modules
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-07/asan -G Ninja $modules -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug
foreach ($build in '/build/zone-07','/build/zone-07/asan') {
    ./server-cpp/tools/dev.ps1 cmake --build $build --target zone_event_channel_test zone_gateway_session_test zone_gateway_session_peer -j2
    ./server-cpp/tools/dev.ps1 ctest --test-dir $build -R 'GatewayPeer|GatewayEntities|GatewayAdmission|ZoneEvent' --output-on-failure
}
./server-cpp/tools/dev.ps1 --docker-socket dotnet test backend/gateway/E2ETests/E2ETests.csproj --artifacts-path /build/zone-07-ref/artifacts -p:CustomAfterMicrosoftCommonTargets=/src/server-cpp/zone/tests/gateway_session_reference.targets --filter 'FullyQualifiedName~NativeZoneSessionTests' --verbosity quiet
./server-cpp/tools/dev.ps1 --docker-socket dotnet test /build/zone-07-ref/artifacts/bin/E2ETests/debug/Seamless.E2ETests.dll --filter 'FullyQualifiedName~NativeZoneSessionTests'
```

E2E は実 GatewayServer、ZoneManager、認証、TestGameClient、C++ の待受を使う。ZoneManager 登録、GatewayHello と Register4 / ACK 後、登録ユーザーと同じ user ID の join を native peer が観測したときだけ通る。durable=true では ZoneManager の実リースを取得し、sidecar・journal のある実 DurableAdmissionCoordinator で初回 Active を永続化する。C++ が receipt を返し、TestGameClient の StartSession が Accepted になったことまで照合する。生成物はテスト用の entity ID 42。実ゲームの生成と cold recovery は未確認。

## Unity での確認待ち

Unity は起動していない。コーディネーターは元の Unity プロジェクトで Test Runner の EditMode から BoundedEventNetworkUnityTests と GatewayConnectorRemoteOutboxPathTests を順に選び Run Selected。cold recovery は Docker を利用できる Windows のホストで、SEAMLESS_NATIVE_LIFECYCLE_RECOVERY_RUN=1、SEAMLESS_NATIVE_RECOVERY_UNITY_EDITOR に対象の Unity.exe の絶対パス、SEAMLESS_NATIVE_RECOVERY_UNITY_PROJECT にこの Unity プロジェクトの絶対パスを設定し、`dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj --filter FullyQualifiedName~NativeUnityLifecycleRecoveryAcceptanceTests` を実行する。専用ホストが PostgreSQL、Redis、実 Gateway、Progress、ZoneManager を起動し、NativeGatewayLifecycleRecoveryPairTests を指定して Unity を複数回起動する。追加の Unity 記録ツールはない。

BoundedEventNetworkUnityTests の容量・環境値の境界は ZoneEventCapacity に集約した。GatewayConnectorRemoteOutboxPathTests の Ready 前の不可視性、誤取消、owner 喪失、queue 上限、flush 失敗は独立 C++ ケースで部分確認。各 fixture との対応は末尾の表に示す。normal close の cadence は解析的な tick で確認した。source retirement の中断と gather claim rebind は公開 coordinator の試験用実装で確認。NativeGatewayLifecycleRecoveryPairTests の cold DB 復旧試験は C++ 版では未実行。

## 担当間の引き渡し

- 09 は admission.hpp の予約、commit、activation、abandon、完了と proof、recovery.hpp の登録、peer bind/unbind、送受信を担当する。受信時に生成した OutboxConnection を fsync 後にも照合する。authority の codec / validator は共有 gameshared の領域で、07 に複製していない。
- 05・06・08 は GatewayEntities を介して候補を列挙する。非同期生成の local 完了は bind_spawn、remote 完了は complete_spawn へ entity ID を返す。遅延結果が失効したら生成担当が実体を解放する。
- 11 は guardian 再送を FixedUpdate の vitals 報告後に UTC ミリ秒で呼ぶ。11 はチャンネル3の policy を NetManager 構築時に設定し、同じインスタンスを hooks に渡す。09 の OutboxRuntimeHost を attach_runtime_host で渡すと GatewaySession が FixedUpdate で一度 drain_completions を呼ぶ。sender は attach_event_sender で同じ実体を渡す。破棄するプレイヤーの実体は destroy_player の LeaveRequest に凍結した entity ID を含める。

## 実行出力（接続 incarnation 更新後）

通常の対象テストには担当09の durable fsync 後の capability 再検査4ケースを含む。二つの実 UDP 接続の交代と遅延生成、別 capability による detach の拒否と fresh capability への rebind を含む。

~~~~text
100% tests passed, 0 tests failed out of 19
Total Test time (real) = 0.28 sec

Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2, Duration: 42 s - Seamless.E2ETests.dll (net10.0)
~~~~

.NET の E2ETests プロジェクトを再ビルドした出力は 61 Warning(s), 0 Error(s)。参照元の C# nullable 警告を含む。

## 担当09の第2段との接続

07 内の暫定 ProgressControlPorts は削除した。GatewayHooks に渡す GatherPermitRegistry、SourceRetirementCoordinator、TransferDrainCoordinator と、NormalCloseCoordinator、RecoveryCoordinator の実体の寿命は host が管理する。担当09 の公開ヘッダに今回 07 が加えた宣言はない。以前に追加した admission.hpp と recovery.hpp の暫定の口は、現在は担当09の管理下にある。

| C# GatewayConnector.cs | GatewaySession の呼び出し |
|---|---|
| 1028–1038 | ack で recovery を bind し、Transfer Applied、Normal Applied の順に rebind、gather offer を要求 |
| 1422–1431、1675–1757 | retirement_control が source owner、known exact、normal Ready と Switch の gate を検査して各 coordinator に渡す |
| 1482–1523、1649–1673 | gather_control が request、claim、通常 owner release と recovery release を選ぶ。切断時は元の claim を unbind |
| 1820–1928、2241–2290 | pump_admission、pump_gather、flush_gather が開始時の pending_outbound_count_for_drain 件まで dequeue。実際の retained を callback へ返し false で打切り |
| 1995–2060、2419–2458、2854–3031 | execute_retirement、pump_retirement、rebind_retirement が frozen owner、receipt、Applied の再送と rebind を受け持つ |

通常ビルドの警告数は 0。キュー試験では試験用 registry が deque の実件数を返し、callback で追加したパケットが同じフレームに処理されないこと、retained=false で後続を止めることを確かめた。退役試験では complete が false を返した後、他 peer が同じ session へ join すると、2回目の leave が発生せず同じ claim を abort する。

~~~~text
cmake --build /build/zone-07 --target zone_event_channel_test zone_gateway_session_test zone_gateway_session_peer zone_progress_lifecycle_test -j2
ctest --test-dir /build/zone-07 -R "GatewayPeer|GatewayEntities|GatewayAdmission|ZoneEvent|DurableAdmissionConnection" --output-on-failure
100% tests passed, 0 tests failed out of 22
Total Test time (real) = 0.27 sec
~~~~

暫定ヘッダ差し替え前は20件中4件で SEGFAULT。再ビルド後の通常試験では4件とも通過。失敗した実行の LastTestsFailed.log にケース名が残る。開発コンテナは core サイズ上限 0 で、当時の core とバックトレースは残っていない。アクセス箇所、型不一致の有無、担当09への帰属は未特定。

### 元の試験で確認する条件

| GatewayConnectorRemoteOutboxPathTests のケース | C++ 側の証拠と残り |
|---|---|
| LoopbackReadyIsObservedBeforeExactlyOneOwnerSpawn | ReadyThenCommitSpawnsExactlyOnceAndLateCompletionCannotPublish と実 Gateway の durable E2E |
| LoopbackWrongCancelKeepsConnectorPendingUntilLegalReadySpawnsOwner | ReadyThenCommitSpawnsExactlyOnceAndLateCompletionCannotPublish の誤った attempt と正規 commit |
| LoopbackJoin2RequiresAuthenticatedGatewayHello | Join2RequiresAuthenticatedHelloAndCurrentRegistrarGeneration で事前の register ACK、誤った secret、registrar 世代違いを検査。C# は有効な Hello と ZoneManager 登録情報を使い、正しい Hello の後は ACK 前の join も受け取る。 |
| LoopbackCancelBeforeCommitCreatesNoPlayerAndRetainsDurableRecoveryAuthority | CancelledDurableReadyHoldsRecoveryAndSendsNeitherGatewayAnEmptyProof。実ファイルの runtime が Ready を返した後に cancel し、予約が1件残り、生成数が0であることを確認。 |
| AuthorizedCancelRetainsRecoveryAndNeverPublishesLegacyEmptyCleanupProof | 同じ実 runtime の試験で cleanup_proof が空であることを確認。 |
| CleanupControlQueueGateRejectsSaturatedAndDisconnectedPeerBeforeEnqueue | CanQueueInitialAdmissionCleanupControl、LiveTransportRevokesSessionBeforeDisconnectPoll |
| AuthorizedCancelDoesNotExposeCleanupProofToAnotherAuthenticatedGateway | 同じ試験で2本の実 UDP を登録し、両 peer の cleanup proof 受信数が0であることを確認。 |
| LoopbackOwnerFlushFailureAfterReadyCleansLocalStateAndDisconnectsGateway | OwnerFlushFailureAbandonsWithoutSendingReceipt で失敗、abandon、receipt 不送。07 の flush 失敗時は manager.disconnect を呼ぶ |
| LoopbackSecondJoinStaysInvisibleToActiveObserverUntilReady | StagedPlayerRemainsInvisibleToActiveObserverUntilPublished。実 UDP の接続上で、08 の GatewayInterest と InterestGrid の対象別パケットを復号。2人目の生成完了を保留すると observer の spawn・health は0、session entity は1。完了後に owner spawn、observer spawn、observer health が各1。 |
| LoopbackCanceledDurableReadyBlocksNewerSameSessionWithoutStartingGameplay | 同じ試験で cancel 後に同じ session の新 placement・新 attempt を送信。後続の ordered marker 受信後に Ready が1件、生成数が0であることを確認。 |
| LoopbackOwnerLossDuringPostActiveSpawnRetainsLifecycleAndRejectsLateGameplay | PostActiveCancelRetainsLifecycleAndRejectsLateSpawn。実 Active 後の cancel と同一 session の新 admission を2つの順序付き制御に続く marker まで受信。保留 admission は0、gameplay activation と lifecycle は各1。遅延完了後も生成要求1、session entity と buffer は0。 |
| DurableActiveNormalCloseReadyKeepsCadenceAcrossSamePeerDuplicates | DurableNormalCloseReadyKeepsCadenceOnSamePeerDuplicate |
| LiveFormerSessionOwnerCannotRebindReadyOrSubmitInitialCloseAfterExactOwnerReplay | OnlyCurrentOwnerCanConsumeNormalCloseReadyAndSwitchRequiresDrainProof で退役 request の owner を照合。DurableCloseRebindsReadyAndRenewsOnlyTheExactReplacementLease は2本の UDP と実 FS で、元 peer が live の間は別 peer に Ready が送られず、切断と同一 Begin 後に新 peer が受け取ることを確認。 |
| DurableActiveClosePublishesReadyAndExposesOnlyExactSourceTupleWhileStandaloneSwitchStaysFenced | 実 FS で Close の lifecycle_intent と Ready の FinalEventSequence=0 を確認し、誤った final sequence を拒否した。standalone Switch ゲートは coordinator 境界で確認。後続の SourceRetireConfirm と AppliedReceipt の durable 完結は未確認 |
| RecoveryReleaseRequiresTheExactlyBoundGatewayPeerUntilAnExactClaimRebindsIt | RecoveryReleaseRequiresBoundPeerAndAnAcceptedReplacementClaim。失効後も旧 claim が残り、新 owner は claim 成功後にだけ release できる |

NativeGatewayLifecycleRecoveryPairTests の ProductionZone_AdmitsThenRecoversAColdPlacementThroughTheRealProgressDatabase については、現行の C++ E2E は初回入場と Active 永続化まで。cold restart 後の recovery coordinator、DB の obligations 完了、全 peer の再照合は合格証拠に含めていない。

## 固定したソースでの再検証

担当09の更新中に、実装追加前の静的ライブラリと追加後の呼び出しが同居し、lifecycle_snapshot と request_stop の未定義参照でリンクが失敗した。検証用に CMakeLists.txt と必要なモジュールを /build/zone-07/verified-src へコピーし、通常とサニタイザが同じソースを使うようにした。これは過去の SEGFAULT の原因を示すものではない。

~~~~sh
cd /build/zone-07
mkdir -p verified-src
cp -a /src/server-cpp/{CMakeLists.txt,zone,common,lnl,netpacket,gameshared,progress} verified-src/
cmake -S verified-src -B verified -G Ninja "-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;zone"
cmake --build verified --target zone_event_channel_test zone_gateway_session_test zone_gateway_session_peer zone_progress_lifecycle_test -j2
ctest --test-dir verified -j1 -R "GatewayPeer|GatewayEntities|GatewayAdmission|ZoneEvent|DurableAdmissionConnection" --output-on-failure
100% tests passed, 0 tests failed out of 26
Total Test time (real) = 0.77 sec
~~~~

警告は0件。署名済み commit の再送試験では、最初の ZoneVisited が受付不可となったあと、別 peer の再送が何もしないこと、元 peer の完全一致する再送でイベントと activation が1度成立すること、生成回数が1回のままであることを確認。E2E 用 native peer は担当09の OutboxRuntimeHost と OutboxEventSender を実際に組み立て、初回 commit を受ける際に sender へ attach 済みの接続を照合する。

担当11は FixedUpdate の先頭で bounded event の計測を行い、次に pump_admission、respawn、vitals、guardian 再送、計画退避、unscaledTime の interest 更新の順に呼ぶ。07 の runtime_host を設定した場合、host の drain_completions を別途呼ぶと同一フレームに2回 drain される。E2E の gateway_session_peer.cpp に実体の所有順と接続例がある。

担当08は移動・戦闘・可視性の適用を担当する。transfer の spawn に渡す時刻は float の unscaledTime、gather／retirement／Ready の間隔は .NET UTC ticks、import cooldown は単調時計のミリ秒、guardian は UTC Unix ミリ秒。legacy prewarm と ready を送る API は zone 間の移動世代と movement fence を別々に受け取る。

同一の固定ソースについて、前回 SEGFAULT になった4件を ASan と UBSan の両方を有効にして個別実行した。TwoLoopbackGatewaysCanPublishOnlyTheLatestJoin は 0.26 秒、LiveTransportRevokesSessionBeforeDisconnectPoll は 0.12 秒、RecoveryReleaseRequiresBoundPeerAndAnAcceptedReplacementClaim は 0.09 秒、ReplacementOwnerRejectsFormerPeerControlsAndLateSpawn は 0.10 秒で各1/1通過。アクセス違反や UBSan の診断は出なかった。元の失敗を再現できず、不正アクセスの命令・対象オブジェクトは未特定。

~~~~sh
cmake -S verified-src -B verified-asan -G Ninja "-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;zone" -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug
cmake --build verified-asan --target zone_event_channel_test zone_gateway_session_test zone_progress_lifecycle_test -j2
export ASAN_OPTIONS=halt_on_error=1 UBSAN_OPTIONS=halt_on_error=1:print_stacktrace=1
for case in TwoLoopbackGatewaysCanPublishOnlyTheLatestJoin LiveTransportRevokesSessionBeforeDisconnectPoll RecoveryReleaseRequiresBoundPeerAndAnAcceptedReplacementClaim ReplacementOwnerRejectsFormerPeerControlsAndLateSpawn; do
  ctest --test-dir verified-asan -j1 -R "^GatewayPeer[.]$case$" --output-on-failure
done
ctest --test-dir verified-asan -j1 -R "GatewayPeer|GatewayEntities|GatewayAdmission|ZoneEvent|DurableAdmissionConnection" --output-on-failure
100% tests passed, 0 tests failed out of 26
Total Test time (real) = 2.69 sec

install -m755 verified/zone/zone_gateway_session_peer /build/zone-07/zone/zone_gateway_session_peer
cd /src
dotnet test /build/zone-07-ref/artifacts/bin/E2ETests/debug/Seamless.E2ETests.dll --filter FullyQualifiedName~NativeZoneSessionTests
Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2, Duration: 48 s - Seamless.E2ETests.dll (net10.0)
~~~~

C++ サニタイザビルドの警告は0件。E2E は Docker socket を有効にした dev.ps1 で実行した。

### SEGFAULT 発生時のビルドとヘッダ変更の照合

自セッション内の編集記録と Ninja のログを突き合わせた。UTC 16:37:50.826 に通常ビルドを開始した。ビルドを実行したまま、16:38:48.811–16:38:51.703 に GatewaySession のデータメンバーを追加していた。gateway_session.cpp.o の完了は 16:39:13.018、gateway_session_test.cpp.o の完了は 16:39:53.233、リンクの完了は 16:39:54.265。16:39:49.856 に実装側の cpp も編集していた。

当時の読み取り記録とヘッダの編集差分から、メンバー追加の直前・直後の定義を復元した。開発コンテナの g++-14 でクラスのサイズとメンバーのバイト位置を個別に測定した。診断用コピーのみ private メンバーの配置を参照できるようにした。

| ヘッダ | sizeof(GatewaySession) | manager_ | hooks_ | incarnations_ | entity_sessions_ |
|---|---:|---:|---:|---:|---:|
| 追加前 | 2264 | 248 | 488 | 1520 | 2192 |
| 追加後 | 2728 | 712 | 952 | 1984 | 2656 |

両定義の間で ABI が変わったこと、変更が同じビルドの最中だったことは確認できた。古いコンストラクターと新しい呼び出し側が混在すれば、例えばデストラクターは古いコンストラクターが構築した領域を越えた +2656 を entity_sessions_ として参照する。失敗した4件はすべて GatewaySession をスタックに構築する。同じソースを固定した再ビルドでは4件とも通常とサニタイザで成功した。失敗時の実行ファイルと core が残っていないため、これを実際の faulting instruction と断定できない。担当09の仮実装にアクセス違反を帰属できる証拠はない。

## 実物の通常 close とリース更新

2本の実 UDP 接続、実 DurableAdmissionCoordinator、OutboxRuntimeHost、OutboxEventSender、PlacementNormalCloseCoordinator とファイル上の journal／sidecar を使用した。リースの capture は有効期限付き証明を返す試験用実装、5秒の境界は注入した単調時計で進めた。元 peer が Ready を受け取った後、session を引き継いだ別 peer が同じ Begin を送っても、元 peer が接続中は新 peer に Ready を送らなかった。元 peer の切断後は同じ retirement ID に対して新 peer が Ready を受け取った。再接続後の 4,999 ms は更新回数が増えず、5,000 ms で1回増え、dispose 後は次の期限でも増えなかった。event sender が空 journal を読む際も11秒の証明を1回取得するため、Ready 後の件数を基準に差分を測定した。

~~~~sh
cmake --build verified --target zone_gateway_session_test zone_progress_lifecycle_test -j2
ctest --test-dir verified -j1 -R "GatewayPeer|GatewayEntities|GatewayAdmission|ZoneEvent|DurableAdmissionConnection" --output-on-failure
100% tests passed, 0 tests failed out of 34
Total Test time (real) = 1.11 sec
cmake --build verified-asan --target zone_gateway_session_test -j2
ASAN_OPTIONS=halt_on_error=1 UBSAN_OPTIONS=halt_on_error=1:print_stacktrace=1 ctest --test-dir verified-asan -j1 -R "GatewayAdmission.(DurableCloseRebindsReady|CancelledDurableReady)" --output-on-failure
100% tests passed, 0 tests failed out of 2
Total Test time (real) = 0.78 sec
~~~~

上記2つのビルドの警告は0件。最終の通常34件は追加された09の maintenance 各条件を含む。サニタイザはこの変更で追加・更新した2件を再実行した。変更前の26件全件の結果は前節に記載した。


## 停止と破棄、実 gateway interest を使った検証

GatewayConnector.cs:545–558 に合わせ、begin_outbox_shutdown は冪等に admission.dispose、保留 remote join の中止、host.request_shutdown の順で実行する。pump_outbox_shutdown は完了を読むだけで、FixedUpdate に相当する pump_admission が host の完了を回収する。09 の DurableAdmissionCoordinator::dispose が、所有者が生存していても pending、results、activations、gameplay を消して host から detach する。host は coordinator と sender が生存している間に on_destroy を呼ぶ。OnDestroy の経路は bounded event の失効、未完了入場と prepared transfer の取消、再送状態の破棄、admission と runtime host の停止の順。各 FixedUpdate で現在の registrar lineage を recovery に渡してから worker の完了処理を呼ぶ。

停止経路を追加する直前の固定ソースを新しいディレクトリにコピーし、空の Ninja ビルドから再構築した。次の GatewayPeer 9件には旧 SEGFAULT の4件が含まれる。ビルドの混在が原因と推定。作り直した版では再現しない。失敗時の core はなく、命令とアクセス先の特定には至っていない。

~~~~sh
cmake -S clean07-before-stop -B clean07-build -G Ninja "-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;zone"
cmake --build clean07-build --target zone_gateway_session_test -j2
ctest --test-dir clean07-build -j1 -R "GatewayPeer" --output-on-failure
100% tests passed, 0 tests failed out of 9
Total Test time (real) = 0.15 sec
~~~~

NativeGatewayLifecycleRecoveryPairTests.cs:118–212 では、admit 側で Active を確認したプロセスを終了させ、同じストレージを recover 側で開き直す。実DBからの claim / checkpoint の往復、owner 再接続後の再送、Closed と sidecar・outbox・lock 各0件が最終判定になる。現時点の 09 の discover_outboxes はディスク走査を担当する。LifecycleRecoveryTransportCoordinator の bind と update_registration は空、dequeue_outbound は空の値、各 on_* は ignored のため、この具象処理が利用できるまでは後半の合格を判定できない。07 の初回入場 E2E と、元の Unity ホストの実行手順は上の節を参照。

通常ビルドは、旧クラッシュ確認後に変更ファイルだけを固定ソースへ上書きし、Ninja の依存関係を再構築した。ヘッダに依存する gateway_session、control_dispatch、transfer_control、send_queue_gateway、単体試験と E2E peer をビルドしてから試験を実行した。

~~~~sh
cmake --build clean07-build --target zone_gateway_session_test zone_gateway_session_peer -j2
ctest --test-dir clean07-build -j1 -R "GatewayPeer|GatewayEntities|GatewayAdmission|ZoneEvent|DurableAdmissionConnection" --output-on-failure
100% tests passed, 0 tests failed out of 38
Total Test time (real) = 2.06 sec
~~~~

ビルド警告は0件。ShutdownDuringSpawnClearsReservationAndWaitsForRuntime は実 UDP と実ファイルで、commit 後の生成待ちから begin を二度呼び、予約0、遅延生成の拒否、停止完了を照会するたびに副作用がなく、host の完了回収後にだけ停止が成立することを確認した。DestroyCancelsPendingBeforeDisposingAndRevokesConnection は保留 join の取消と dispose 各1回、切断 capability の失効を確認した。

~~~~sh
cmake --build verified-asan --target zone_event_channel_test zone_gateway_session_test zone_progress_lifecycle_test -j2
ASAN_OPTIONS=halt_on_error=1 UBSAN_OPTIONS=halt_on_error=1:print_stacktrace=1 ctest --test-dir verified-asan -j1 -R "GatewayPeer|GatewayEntities|GatewayAdmission|ZoneEvent|DurableAdmissionConnection" --output-on-failure
100% tests passed, 0 tests failed out of 38
Total Test time (real) = 4.77 sec
~~~~

同じ固定ソースの ASan / UBSan ビルドの警告は0件。UBSan または ASan の診断は出なかった。

~~~~sh
install -m755 clean07-build/zone/zone_gateway_session_peer /build/zone-07/zone/zone_gateway_session_peer
dotnet test /build/zone-07-ref/artifacts/bin/E2ETests/debug/Seamless.E2ETests.dll --filter FullyQualifiedName~NativeZoneSessionTests
Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2, Duration: 40 s - Seamless.E2ETests.dll (net10.0)
~~~~

実 Gateway E2E は Docker socket 付きの dev.ps1 から最後に単独で実行した。実行直前のコンテナで利用可能なメモリは15 GiB。2件とも登録と ClientJoin2 の受信を確認し、durable のケースでは実 ZoneManager リースと Active の永続化から client Accepted までを再確認した。

## 担当07の引き渡し時点の対応表

| GatewayConnector.cs の行範囲 | 担当07の実装と検証 | 担当09の具象実装待ち |
|---|---|---|
| 1–565、特に545–558 | admission.dispose、保留 join の中止、host.request_shutdown の順で停止。実 UDP の生成待ちで停止を2回呼び、遅延した生成完了を拒否した。 | 停止入口は検証済み。 |
| 728–1819 | 接続、登録、認証、切断、チャネル3の有効化・失効、制御受信を実装。実 Gateway の登録と ClientJoin2 の受信を確認した。 | 登録 ACK 後の recovery.bind、送信元退役の retirement.request、転送前ドレインの transfer.begin を実物で通す試験。 |
| 1820–3406 | admission、proof、取消、handoff、Ready、再送と所有者照合を実装。実 Active 後の取消では lifecycle を保持し、遅延生成を拒否した。通常 close は実 coordinator で確認した。 | source retirement の永続化から AppliedReceipt まで、および transfer drain 完結の検証。 |
| 3826–3860 | session、npc、ghost の列挙順と prewarm の除外を実装。08 の実物と接続し、生成待ちの observer には spawn と health が各0件、生成完了後は各1件だった。 | この経路は検証済み。 |
| 5275–5660 | 対象別送信、登録情報の照合、recovery の型付き受信と送信を実装。毎フレーム update_registration の後に host の完了を処理する。 | 実物の update_registration と bind、再起動後の claim・checkpoint・再送を実DBで通し、Closed と sidecar・journal・lock の削除まで確認する cold recovery。 |

上の待機項目は今回の合格件数に含めていない。その他の移植元ファイル、C# との差異、Unity での確認手順、実行コマンドと出力は各節に記載した。

## 担当11との接続と通常退役の実物による確認

ServerMovementSystem.cs:274–277 は Server の通常チャネルの NetPacketProcessor に MoveInputPacket を購読する。host は任意の GatewayHooks::register_gameplay で同じ processor に購読を追加する。handle_control は購読を済ませてから受信データを一度だけ順に読む。InterleavedMovementAndJoinFollowWireOrder では1つのデータに input、join、input を連結し、この順にコールバックを受け取った。未設定時は従来の購読を使う。

RealSourceRetirementFinishesOnMatchingAppliedReceipt は実 UDP、実 journal と sidecar、PlacementNormalCloseCoordinator、PlacementGatherPermitRegistry、PlacementSourceRetirementCoordinator を使用した。Ready 後に Gateway が Close の retirement.request を送り、entity が退役して receipt を受信した。confirm の初回は永続化を開始し、同じ confirm の再送で Applied を受信した。対応する AppliedReceipt を送ると obligation が1から0になった。Switch と cold recovery はこの試験の対象外。

~~~~sh
cd /build/zone-host
cmake --build normal --target zone_gateway_session_test zone_visibility_test zone_visibility_replay -j2
ctest --test-dir normal -j1 -R "^(GatewayPeer|ZoneVisibility)[.]" --output-on-failure
100% tests passed, 0 tests failed out of 26
Total Test time (real) = 0.22 sec

cmake --build normal --target zone_gateway_session_test zone_visibility_test -j2
ctest --test-dir normal -j1 -R "^(GatewayPeer|ZoneVisibility)[.]|RealSourceRetirementFinishes" --output-on-failure
100% tests passed, 0 tests failed out of 28
Total Test time (real) = 0.55 sec
~~~~

### 担当11のメトリクス用に追加した取得口と退役イベント

`GatewaySession::metrics_snapshot` は所有スレッド上で送信パケット数、送信ペイロードのバイト数、保留中のローカル退役の数、receipt のある再送項目数を値で返す。`ZoneEventChannel::statistics` は共有ポリシーが集計した現在値・最大値、拒否・期限切れの件数を返す。HTTP の処理から接続中の peer や session 辞書を参照しない。

| GatewayConnector.cs | gateway_session.cpp の対応 |
|---|---|
| 1677, 1694, 1696 | retirement_control の受信、初回 Close の session 所有者不一致、Close proof 不在 |
| 1699, 1700, 1701, 1702, 1703 | Switch gate、host 不在、current peer 不一致、trusted capability 不在、retirement coordinator 不在 |
| 1939 | send_source_receipt の信頼送信キューによる受理または拒否。確定済みの再要求と再送タイマーの双方で計数 |
| 2009, 2013, 2023, 2027 | bind_retire の新規・既存の容量 / tuple 不一致。C++ では bind と receipt 登録で判定を共有し、失敗につき一回計数 |
| 2030, 2051 | receipt 登録成功、送信期限到達時の receipt または current peer 不在 |
| 2285 | execute_retirement の例外から abort_local_retirement を呼ぶ直前 |

イベントの記録先は担当09の SourceRetirementDiagnostics。HTTP は同じクラスの snapshot と source_retirement_event_labels を使う。既存の GatewayPeer、ZoneVisibility、実 coordinator の通常退役を含む28件を再実行し、28件通過（0.51秒）。

### 旧 entity ID と vitals の配信順

GatewayConnector.cs:378,3580–3581,3760–3770,4332–4333 に合わせて、bind_spawn で同じ session の ID が変わった場合に old→new を記録し、remove_player で退出する ID がキーまたは値の対応を破棄する。host の入力、攻撃、回避は実体を先に検索し、不在時だけ一段解決する（ServerMovementSystem.cs:324、ServerCombatSystem.cs:417,534）。TwoLoopbackGatewaysCanPublishOnlyTheLatestJoin は実 UDP で新所有者が entity 20 を 30 に交換した直後と退出後を確認する。

GatewayConnector.cs:861–897 の vitals は entity→session 辞書の列挙順を送信順とする。内部の逆引きを Unity Mono の DotnetDictionary に合わせ、vitals_routes が prewarm を除いた owner・session・transfer sequence を値で渡す。通常構成で GatewayPeer と ZoneVisibility は28/28、実記録 v1 は境界5フレーム・9パケット、v2 は9フレーム・42パケットが一致した。

- EnemyKilled の予約と完了照合用に exact_player_session(entity) を追加した（GatewayConnector.cs:4200–4246）。逆引きだけが古い ID は拒否する。TwoLoopbackGatewaysCanPublishOnlyTheLatestJoin は実 UDP の交代前後・退出後に確認した。player_user は既存 session→user を値で読む。通常の対象80件、v1/v2 の再生、実 C# Gateway からの移動・攻撃・回避・East の敵死亡の2件が通った。

## 転送後のスキルと GatewayConnector の呼び出し口の照合

GatewayConnector.cs:1454 の TryGetForActivation が最初の import 時刻を取得し、:2681–2727 は転送時の最初の import 時刻からスキル別に期限を作り、生成した session に登録する。:3031–3047 は負の時刻・残量、空・重複 ID を拒否し、加算時に long.MaxValue で飽和する。:4844–4876 は peer の所有、prewarm、entity、転送期限の順に判定する。now が期限に達するとその skill を削除し、最後の skill なら session の辞書も削除する。定期掃除はなく、途中の取り消しと退出では :2781,3704 が session 分を消す。

以前は TransferControl の spawn 引数の先で期限が失われ、main.cpp は SkillCombat::execute の戻り値も破棄していた。現在は TransferControl::complete_spawn が gameplay の有効化時に期限を保持し、失敗・退出時に破棄する。署名済みの commit の再送は同じ actor の期限を作り直さない。gameshared の import ledger が catalog の skill 別上限を検査し最初の import 時刻を返す。期限を構築する側で上限の再適用・丸めをしない。実行結果は GatewaySession::control が ExecuteSkillResultPacket で channel 1 に返信する。理由は成功時に空、拒否時は prewarm、entity 不在、TransferredCooldown、戦闘の判定理由など C# の綴りに合わせる。

表の採取元は Unity Editor・Development・Server・Tests の define を有効にして Roslyn で解析した GatewayConnector 直下のメソッド。public 50、internal 16 はオーバーロードを個別に含む。加えて Unity の lifecycle、他クラスやテストから名前で呼ばれる private メソッド、ネットワークの登録先を確認した。呼び出し欄には代表箇所を挙げる。実装済みのラベルは製品の静的な到達経路を示す。全行の Unity との E2E 照合を意味しない。

|GatewayConnector.cs の行・メソッド|代表的な呼び出し|状態|C++ の対応・根拠|
|---|---|---|---|
|48 IsRegisteredGatewayPeer|AdminWorldRuntime:165|実装済み|AdminCommand は Hello 済み peer を判定する。非同期の返信は同じ incarnation に限定する。|
|77 ApplyCoordinateOrigin|ServerZoneCoordinateOrigin:74|実装済み|world_pack.cpp:85–96 の local_fields が authored origin を除いた playerRespawnPosition を作る。main.cpp は実行時 origin の差だけを足して初回 join と復帰に渡す。|
|320 HasGatherPermitControlRetryForTests|GatewayZoneEventTransportAdapterDirectTests:787|対象外|Unity 試験専用の辞書観測。gateway_session.cpp の gather_retries_、retire_retries_、applied の再送キューを pump し wire 出力で試験。時刻・exponent を直接読む製品 API は持たない。|
|323 SourceRetireNextSendUtcForTests|GatewayConnectorRemoteOutboxPathTests:474|対象外|Unity 試験専用の辞書観測。gateway_session.cpp の gather_retries_、retire_retries_、applied の再送キューを pump し wire 出力で試験。時刻・exponent を直接読む製品 API は持たない。|
|324 SourceRetireRetryExponentForTests|GatewayZoneEventTransportAdapterDirectTests:574|対象外|Unity 試験専用の辞書観測。gateway_session.cpp の gather_retries_、retire_retries_、applied の再送キューを pump し wire 出力で試験。時刻・exponent を直接読む製品 API は持たない。|
|326 NormalRetirementAppliedNextSendUtcForTests|GatewayZoneEventTransportAdapterDirectTests:432|対象外|Unity 試験専用の辞書観測。gateway_session.cpp の gather_retries_、retire_retries_、applied の再送キューを pump し wire 出力で試験。時刻・exponent を直接読む製品 API は持たない。|
|327 NormalRetirementAppliedRetryExponentForTests|GatewayZoneEventTransportAdapterDirectTests:433|対象外|Unity 試験専用の辞書観測。gateway_session.cpp の gather_retries_、retire_retries_、applied の再送キューを pump し wire 出力で試験。時刻・exponent を直接読む製品 API は持たない。|
|488 ConfigureAdventureWorldForEditor|AdventureTrailWorldConfigurator:373|対象外|Editor の scene authoring。ネイティブ host は world pack を読む。実行時は保存された参照を読む。|
|505 TryGetGhostSource|GhostEntitySystem:139|実装済み|main.cpp の ghost_source_instance、GhostEpoch の組み立てと GhostPresentation::publish。|
|546 BeginOutboxShutdown|ZoneDrainController:77|実装済み|GatewaySession::begin_outbox_shutdown / pump_outbox_shutdown を main.cpp の Drain::update の終了コールバックに接続。|
|556 PumpOutboxShutdown|ZoneDrainController:106|実装済み|GatewaySession::begin_outbox_shutdown / pump_outbox_shutdown を main.cpp の Drain::update の終了コールバックに接続。|
|566 BeginDrain|ZoneDrainController:155|実装済み|main.cpp の waves.begin/end、systems.drain_wave と drain.update。|
|580 EndDrain|ZoneDrainController:170|実装済み|main.cpp の waves.begin/end、systems.drain_wave と drain.update。|
|663 TryConfigureBoundedEventNetwork|Server:40|実装済み|main.cpp で ZoneEventChannel を構成。GatewaySession::hello で activate、切断 / on_destroy で invalidate。|
|718 InvalidateAllBoundedEventPeers|Server:101|実装済み|main.cpp で ZoneEventChannel を構成。GatewaySession::hello で activate、切断 / on_destroy で invalidate。|
|728 Awake|Unity PlayerLoop|実装済み|Unity のライフサイクル。main.cpp の組み立て、zone_loop.cpp、GatewaySession::on_destroy。|
|774 BuildGuardianOutboxPath|GatewayConnector 内／Unity callback|実装済み|guardian_outbox.hpp の guardian_outbox_path を main.cpp の GuardianOutbox 構築時に使用。|
|797 Start|Unity PlayerLoop|実装済み|Unity のライフサイクル。main.cpp の組み立て、zone_loop.cpp、GatewaySession::on_destroy。|
|816 FixedUpdate|Unity PlayerLoop|実装済み|Unity のライフサイクル。main.cpp の組み立て、zone_loop.cpp、GatewaySession::on_destroy。|
|861 ReportPlayerVitals|GatewayConnector.FixedUpdate|実装済み|main.cpp の systems.vitals と GatewaySession::vitals_routes。|
|903 OnDestroy|Unity PlayerLoop|実装済み|Unity のライフサイクル。main.cpp の組み立て、zone_loop.cpp、GatewaySession::on_destroy。|
|937 RegisterPacketHandlers|NetworkManagerBase:306|実装済み|NetworkManagerBase.cs:306 のインターフェース呼出に対応。control_dispatch.cpp の handle_control と main.cpp の register_gameplay。NPC の受信後は別途未接続。|
|1028 OnZoneRegisterAck|GatewayZoneEventTransportAdapterDirectTests:434|実装済み|control_dispatch.cpp の受信 → GatewaySession の ack / on_peer_event / leave / cancel / commit。|
|1087 OnGatewayDisconnected|NativeGatewayZoneEventPairTests:298|実装済み|control_dispatch.cpp の受信 → GatewaySession の ack / on_peer_event / leave / cancel / commit。|
|1162 OnClientLeavePacket|ZoneTransferSkillHandoffUdpTests:466|実装済み|control_dispatch.cpp の受信 → GatewaySession の ack / on_peer_event / leave / cancel / commit。|
|1265 OnInitialAdmissionCancel2|ZoneTransferSkillHandoffUdpTests:176|実装済み|control_dispatch.cpp の受信 → GatewaySession の ack / on_peer_event / leave / cancel / commit。|
|1341 ConfigureTransferSkillHandoffForRemoteV2|ZoneTransferSkillHandoffUdpTests:136|実装済み|main.cpp の outbox 構築、load_transfer_skill_catalog、TransferControl の catalog_ と import ledger。|
|1422 OnTransferDrainBegin2|GatewayZoneEventTransportAdapterDirectTests:1417|実装済み|GatewaySession::retirement_control、normal close の bind / pump、担当09の具体 coordinator へ。|
|1434 OnTransferCommit2|ZoneTransferSkillHandoffUdpTests:645|実装済み|control_dispatch.cpp の受信 → GatewaySession の ack / on_peer_event / leave / cancel / commit。|
|1482 OnZoneGatherPermitRequest2|GatewayZoneEventTransportAdapterDirectTests:175|実装済み|GatewaySession::gather_control → GatherPermitRegistry、pump_gather / flush_gather。|
|1528 TryGetCurrentStarterTownInteractionContext|GatewayConnector 内／Unity callback|実装済み|GatewaySession::at_starter_point。control の service / gather 分岐が現在の session・placement と距離を照合。|
|1555 IsInStarterTownInteractionRange|GatewayConnector 内／Unity callback|実装済み|GatewaySession::at_starter_point。control の service / gather 分岐が現在の session・placement と距離を照合。|
|1649 OnZoneGatherPermitRelease2|GatewayZoneEventTransportAdapterDirectTests:190|実装済み|GatewaySession::gather_control → GatherPermitRegistry、pump_gather / flush_gather。|
|1662 OnZoneGatherPermitRecoveryClaim2|GatewayZoneEventTransportAdapterDirectTests:849|実装済み|GatewaySession::gather_control → GatherPermitRegistry、pump_gather / flush_gather。|
|1675 OnZoneSourceRetire2|GatewayConnectorRemoteOutboxPathTests:442|実装済み|GatewaySession::retirement_control、normal close の bind / pump、担当09の具体 coordinator へ。|
|1715 OnZoneNormalCloseBegin2|GatewayConnectorRemoteOutboxPathTests:441|実装済み|GatewaySession::retirement_control、normal close の bind / pump、担当09の具体 coordinator へ。|
|1725 OnZoneSourceRetireConfirm2|GatewayZoneEventTransportAdapterDirectTests:606|実装済み|GatewaySession::retirement_control、normal close の bind / pump、担当09の具体 coordinator へ。|
|1744 OnNormalRetirementAppliedReceipt2|GatewayZoneEventTransportAdapterDirectTests:444|実装済み|GatewaySession::retirement_control、normal close の bind / pump、担当09の具体 coordinator へ。|
|1758 OnZoneProgressTerminal2|GatewayZoneEventTransportAdapterDirectTests:57|実装済み|GatewaySession::on_peer_event → receive_zone_event → sender_->receive。host が attach_event_sender で sender を結合。|
|1785 IsCurrentOutboxPeer|GatewayZoneEventTransportAdapterDirectTests:1313|実装済み|GatewaySession::current_outbox_peer と can_queue_cleanup を retry・受信で使用。|
|2241 DrainRemoteOutboxAdmission|GatewayConnectorRemoteOutboxPathTests:364|実装済み|GatewaySession::pump_admission、TransferControl::pump の negative、retirement の frozen leave と release_retired_destination。|
|2370 HandleNegativeRemoteInitialAdmissionResult|ZoneTransferSkillHandoffUdpTests:160|実装済み|GatewaySession::pump_admission、TransferControl::pump の negative、retirement の frozen leave と release_retired_destination。|
|2423 ExecuteSourceRetirementLocalLeave|ZoneTransferSkillHandoffUdpTests:870|実装済み|GatewaySession::pump_admission、TransferControl::pump の negative、retirement の frozen leave と release_retired_destination。|
|2450 RevokeExactRetiredPreparedTransfer|ZoneTransferSkillHandoffUdpTests:883|実装済み|GatewaySession::pump_admission、TransferControl::pump の negative、retirement の frozen leave と release_retired_destination。|
|2458 CanQueueInitialAdmissionCleanupControl|GatewayConnectorRemoteOutboxPathTests:164|実装済み|GatewaySession::cleanup_queue_available を can_queue_cleanup が実際の peer の queue 件数で呼ぶ。|
|2461 CanQueueInitialAdmissionCleanupControl|GatewayConnectorRemoteOutboxPathTests:164|実装済み|GatewaySession::current_outbox_peer と can_queue_cleanup を retry・受信で使用。|
|3031 TryBuildTransferredCooldownDeadlines|ZoneTransferDrainCoordinatorTests:272|実装済み|TransferControl::build_deadlines / cooldown_elapsed。GatewaySession::control → main.cpp の execute_skill → SkillCombat::execute へ接続。|
|3041 IsTransferredSkillCooldownElapsed|ZoneTransferDrainCoordinatorTests:274|実装済み|TransferControl::build_deadlines / cooldown_elapsed。GatewaySession::control → main.cpp の execute_skill → SkillCombat::execute へ接続。|
|3047 IsTransferredSkillCooldownElapsed|GatewayConnector.OnExecuteSkill|実装済み|TransferControl::cooldown_elapsed が ledger と同じ定義の monotonic_ms_ で比較。|
|3219 TryCreateOutboxAdmission|GatewayZoneEventTransportAdapterDirectTests:1120|実装済み|main.cpp の outbox 構築で runtime/admission を生成し GatewayHooks に渡す。|
|3292 ResolveJoinSpawnPosition|GatewayConnectorTests:12|実装済み|GatewaySession::join の is_zone_transfer による spawn 座標選択。基準の respawn 入力については :77。|
|3358 ValidateAdventureZoneInteraction|AdventureWorldLayoutTests:80|実装済み|GatewaySession::control → validate_adventure_interaction。GatewayPeer の AdventureLayoutChecksOwnershipTransferLifeAndPlanarRadius が原点ゼロ、非ゼロと各拒否を検査する。|
|3373 ValidateAdventureZoneInteraction|AdventureWorldLayoutTests:80|実装済み|main.cpp はシーンの GatewayConnector または active marker が参照する layout の node と zone を供給する。validator が生存、転送世代、平面距離を検査する。|
|3696 OnClientLeave|GatewayConnector 内／Unity callback|実装済み|GatewaySession::leave、remove_player、main.cpp の destroy_player。退役時には frozen entity の経路も使用。|
|3795 RegisterNpcEntity|AdminWorldRuntime:406|実装済み|main.cpp が NPC の生成・死亡・管理配置削除時に GatewayEntities::npcs、grid、entities を更新。|
|3801 RegisterAdminObjectState|AdminWorldRuntime:415|実装済み|main.cpp の admin 配置登録・変更と InterestActor の管理状態を interest の初回配信に供給。|
|3819 TryGetNpcEntityType|GhostEntitySystem:157|実装済み|GatewayEntities::npcs / npc_ids を GhostPresentation::publish、main.cpp の戦闘・境界へ供給。|
|3826 CopyNpcEntityIdsTo|ZoneBoundaryTrigger:234|実装済み|GatewayEntities::npcs / npc_ids を GhostPresentation::publish、main.cpp の戦闘・境界へ供給。|
|3837 CopyActivePlayerEntityIdsTo|GhostEntitySystem:145|実装済み|GatewayEntities::active_players / attackable_players。main.cpp の enemy AI、movement、GhostPresentation が各フィルタを使用。|
|3852 CopyAttackablePlayerEntityIdsTo|EnemyBase:683|実装済み|GatewayEntities::active_players / attackable_players。main.cpp の enemy AI、movement、GhostPresentation が各フィルタを使用。|
|3867 UnregisterNpcEntity|ZoneBoundaryTrigger:468|実装済み|main.cpp が NPC の生成・死亡・管理配置削除時に GatewayEntities::npcs、grid、entities を更新。|
|3887 RegisterGhostEntity|GhostEntitySystem:407|実装済み|send_queue_gateway.cpp の GhostPresentation::receive/erase、entities.sessions と prewarmed による本人除外。|
|3897 UnregisterGhostEntity|GhostEntitySystem:486|実装済み|send_queue_gateway.cpp の GhostPresentation::receive/erase、entities.sessions と prewarmed による本人除外。|
|3937 HasActiveSession|GhostEntitySystem:259|実装済み|send_queue_gateway.cpp の GhostPresentation::receive/erase、entities.sessions と prewarmed による本人除外。|
|3945 CopyActiveSessionIdsTo|ZoneManagerRegistrar:176|実装済み|Registration::update が prewarm 除外後のコピーを UTF-16 ordinal 順で UpdateStatus に渡す。|
|3965 IsGatewayPeer|GhostEntitySystem:245|実装済み|GhostPresentation の receive と send_ghost_controls、GatewaySession::visibility_gateway_peers / send_visibility_payload。|
|3972 SendControlToGateways|GhostEntitySystem:171|実装済み|GhostPresentation の receive と send_ghost_controls、GatewaySession::visibility_gateway_peers / send_visibility_payload。|
|4004 RequestZonePrewarm|StarterTownZoneRouter:135|実装済み|dispatch_route → GatewaySession::request_transfer または cancel_prewarm、main.cpp の router・boundary・drain waves。|
|4016 RequestZoneTransfer|StarterTownZoneRouter:113|実装済み|dispatch_route → GatewaySession::request_transfer または cancel_prewarm、main.cpp の router・boundary・drain waves。|
|4025 TryRequestAdminPlayerTransfer|AdminWorldRuntime:254|実装済み|main.cpp の admin_hooks.transfer は prewarm を含む実体と user を照合し移動と vitals を所有 peer へ送る。register_user により同じ非空 user の対応は最大1件。|
|4046 TrySetAdminObservation|AdminWorldRuntime:454|実装済み|main.cpp の admin_hooks.observe は prewarm を含む実体を user から探し、空白の user と非有限座標を拒否する。|
|4074 RequestNpcTransfer|ZoneBoundaryTrigger:449|実装済み|送信は dispatch_route。main.cpp の境界処理が送信成功時に spawner.left と recycle=false の破棄を行い、受信側の spawn_transferred が所有と可視性に登録する。|
|4133 CancelZonePrewarm|StarterTownZoneRouter:155|実装済み|dispatch_route → GatewaySession::request_transfer または cancel_prewarm、main.cpp の router・boundary・drain waves。|
|4194 TryGetSessionId|StarterTownZoneRouter:72|実装済み|GatewaySession::exact_player_session、player_user、GatewayEntities::sessions。main.cpp の reserve_enemy、移動、戦闘。|
|4200 TryReserveEnemyKilledAdmission|EnemyBase:614|実装済み|main.cpp の reserve_enemy、PlacementOutboxRuntime::try_reserve_event、death の commit / cancel と世代照合。|
|4261 TryGetUserId|ServerCombatSystem:363|実装済み|GatewaySession::exact_player_session、player_user、GatewayEntities::sessions。main.cpp の reserve_enemy、移動、戦闘。|
|4267 TryGetEntityId|ServerSkillCombatSystem:67|実装済み|GatewaySession::exact_player_session、player_user、GatewayEntities::sessions。main.cpp の reserve_enemy、移動、戦闘。|
|4275 TryResolveDevelopmentScenarioCommand|ServerCombatSystem:209|対象外|Unity の UNITY_EDITOR || DEVELOPMENT_BUILD 専用の scenario command。製品には購読・開発コマンド実行を持ち込まない。|
|4303 IsDevelopmentCommandBoundToAuthenticatedCurrentEntity|Vs00TestCommandGateTests:44|対象外|Unity の UNITY_EDITOR || DEVELOPMENT_BUILD 専用の scenario command。製品には購読・開発コマンド実行を持ち込まない。|
|4309 IsPlayerRespawnPending|ServerCombatSystem:199|対象外|Development/Test の復帰待機の照会。main.cpp の respawns は製品で pump するが開発向けの公開照会はない。|
|4325 IsSessionPrewarmed|ServerSkillCombatSystem:73|実装済み|GatewayEntities::prewarmed、GatewaySession::previous_entity、main.cpp の boundary_actor / live_local_position。|
|4332 TryResolvePreviousEntityId|ServerCombatSystem:417|実装済み|GatewayEntities::prewarmed、GatewaySession::previous_entity、main.cpp の boundary_actor / live_local_position。|
|4341 TryGetEntityPosition|ZoneBoundaryTrigger:105|実装済み|GatewayEntities::prewarmed、GatewaySession::previous_entity、main.cpp の boundary_actor / live_local_position。|
|4366 ReportEnemyDefeated|EnemyBase:580|実装済み|main.cpp の report_enemy_reward と guardian retry / legacy 向けの通知、remote 経路は EnemyTicket と durable completion。|
|4612 ResolveRespawnMaxHealth|GatewayConnectorTests:36|実装済み|main.cpp の systems.respawn は現在の maximum が正なら維持し、他は max(1, player_max_health) で初期化する。|
|4621 SendToViewersOf|ServerCombatSystem:316|実装済み|main.cpp の health_packet、grid.to_viewers、send_targeted と interest の enter 時の health 配信。|
|4645 SendHealthSnapshot|ServerSkillCombatSystem:330|実装済み|main.cpp の health_packet、grid.to_viewers、send_targeted と interest の enter 時の health 配信。|
|4662 BroadcastHealthSnapshot|AdminWorldRuntime:536|実装済み|main.cpp の health_packet、grid.to_viewers、send_targeted と interest の enter 時の health 配信。|
|4686 PublishMovementUpdate|AdminWorldRuntime:422|実装済み|main.cpp の systems.movement_publish → InterestGrid::publish。GhostPresentation::publish が interest_.sequence(id) を採取。|
|4730 GetMovementSnapshotSequence|GhostEntitySystem:206|実装済み|main.cpp の systems.movement_publish → InterestGrid::publish。GhostPresentation::publish が interest_.sequence(id) を採取。|
|4783 OnPlayerInterestSettings|VisibilityRecordingTests:105|実装済み|GatewayInterest::set_settings / refresh_interest、InterestGrid の可視集合と逆引きの更新。|
|4926 AddVisibleEntity|GatewayConnectorPendingDeathAdmissionTests:377|実装済み|GatewayInterest::set_settings / refresh_interest、InterestGrid の可視集合と逆引きの更新。|
|4993 RefreshAllInterests|FixedUpdate / VisibilityRecordingTests|実装済み|GatewayInterest::set_settings / refresh_interest、InterestGrid の可視集合と逆引きの更新。|
|5298 SendTargetedPacket|ServerCombatSystem:184|実装済み|GatewaySession::send_targeted、encode_gameplay、TransferControl::buffer_payload。受け手別の送信と admission 待機中の保留。|
|5312 SendTargetedPacket|ServerCombatSystem:184|実装済み|GatewaySession::send_targeted、encode_gameplay、TransferControl::buffer_payload。受け手別の送信と admission 待機中の保留。|
|5330 SerializeGameplayPacket|EnemyBehaviorRecordingTests:76|実装済み|GatewaySession::send_targeted、encode_gameplay、TransferControl::buffer_payload。受け手別の送信と admission 待機中の保留。|
|5540 FindCoordinateOriginForThisScene|ServerZoneCoordinateOriginTests:36|実装済み|main.cpp は選択した scene の origin を読む。Unity オブジェクトの探索を pack の scene 選択に置換。|

public / internal のプロパティ・フィールドはメソッド数に含めていない。ActivePlayerCount / IsDraining / HasGatewayConnection、LogicalZoneName / ZoneIntId / ZoneIncarnationId / BootLifecycleId は host、registration、drain、GatewaySession の値に対応する。RequiresEnemyKilledAdmission は main.cpp の requires_admission、ZONE_OUTBOX_* の定数は起動時の設定、Editor のテスト注入 Action・Func と件数は製品対象外。ネストした二つの値型のコンストラクタ :289,650 は respawn のエントリと interest settings の値構築に対応する。

### 受信後の本番経路

:939–979 の SubscribeReusable 群を control_dispatch.cpp、RecoveryInbound、ZoneControlRequest と main.cpp の hooks に突き合わせた。Hello・登録・join・leave・admission・cleanup・handoff/commit は GatewaySession / TransferControl、gather・transfer drain・retirement・normal close は該当 coordinator、recovery の各 typed ACK・command は PlacementRecoveryTransportCoordinator に届く。guardian ACK、StarterTown の service、interest settings、combat stats、ghost、skill はそれぞれ対応する handler または host の処理に入る。Terminal2 は bounded event channel の別の processor が受ける。

前回の引き渡し時点の残件は、(1) :3303,3438 の NPC 転送受信で空の型だけを拒否したあと host が NPC・投射物を生成しない、(2) :3330–3413 の Adventure interaction で host が adventure_node を供給せず、正しいノードの成功経路が無い、の2件。さらに登録 ACK 前の admin、座標の基準、在席 session ID 配列の ordinal 順、管理対象選択、respawn 最大値の fallback は表中の部分実装。これらは今回のクールダウンの修正とは独立した既存差分として残した。

### クールダウンの再検証

EditMode の ZoneTransferDrainCoordinatorTests.cs:267–275 の前半（同じ Ready を新しい trusted capability で承認できない）は、担当09の outbox_runtime_host_test.cpp の TransferOriginal.ReadyWaitsForOwnerDeliveryAfterEveryDurablePhaseAndSeal が実 coordinator で保持済み Ready を dequeue し、従来の peer のみを承認する。後半は GatewayAdmission.BuildsSaturatingOrdinalCooldownDeadlines に数値と削除を移した。skill-a=500、skill-b=0、import=1000 から deadline 1500 と 1000 を作り、a を 1499 で拒否、1500 で消し、b を 1000 で消すと session キーも消える。int64 の飽和、空・重複・負数、大小文字を区別するキーも検証した。

GatewayAdmission.SignedHandoffReplayUsesFirstImportAndRejectsOtherPeer は署名済み handoff を再送し、最初の import 時刻を保った transfer を 1 度だけ生成する。実 loopback UDP で信頼済み Gateway から ExecuteSkillPacket を送り、GatewaySession の受信から実 SkillCombat の Heal までを呼び、応答の execution ID、skill ID、session、success、reason を decode する。1499 の拒否では回復量 0、1500 では 25。期限 0 の別 skill と消去済みの最初の skill を含む成功 3 回の回復量は合計 75。時刻は境界を固定するため ledger と共用の試験クロック、永続化は TestAdmission、戦闘対象は試験用 actor。host プロセスを二つ立てる試験はこの追加変更では実施していない。

実プロセスの確認には zone_loop_reference.cs の StarterTown のケースで skill_power_strike を追加した。C# Gateway が実 C++ Zone から成功を受信し、クライアントの SkillStates に残り秒数が正の同じスキルが届くことを検査する。StarterTownEast の既存の移動・戦闘も同じフィルタで実行する。これは実 host の通常スキル応答を確認する試験で、署名済み転送の期限境界は上の実 UDP 試験が担う。

期限処理は transfer_control.cpp:365,377,545,558。実行の拒否と結果返信は gateway_session.cpp:397,400、退出は :1116、実戦闘の hook は main.cpp:990。GCC 14 で指摘された Early の optional<NetPeer> のコピー後 reset は、同じ tuple と packet を持ち peer を空にした値を直接再格納するようにした（transfer_control.cpp:260）。再送先の探索は const 参照で回す（:469）。従来と同じ世代つき peer の同一性、列挙順、旧接続の失効を保つ。両構成の transfer_control.cpp のコンパイルログで -Wmaybe-uninitialized と -Wrange-loop-construct の消失を確認した。担当09の recovery テスト側には別の -Wdangling-else の警告があった。

```sh
cmake --build /build/zone-host/normal -j2 --target seamless-zone zone_gateway_session_test zone_progress_lifecycle_test
cmake --build /build/zone-host/asan -j2 --target seamless-zone zone_gateway_session_test zone_progress_lifecycle_test
UBSAN_OPTIONS=halt_on_error=1 ctest --timeout 20 --test-dir "$b" -R '^(GatewayPeer|GatewayAdmission|TransferOriginal|PreparedImport)[.]|RecheckAfterActiveFlush' --output-on-failure -j1
dotnet test backend/gateway/E2ETests/E2ETests.csproj --no-restore --artifacts-path /build/zone-host/ref -m:1 -p:CustomAfterMicrosoftCommonTargets=/src/server-cpp/zone/tests/zone_loop_reference.targets --filter FullyQualifiedName~NativeZoneHostTests
```

永続化の依存を更新する前の ASan 試験では RecheckAfterActiveFlush/3 と /14 に失敗した。更新後の通常試験で /9 (shutdown_refresh) が runtime.pump() を呼ばずに停止を待ち続ける問題を担当09に報告し、担当09側で所有スレッドの pump と3秒の期限が追加された。以下の結果は修正後の同じ試験ファイルでの測定。

担当07と Ready・PreparedImport の31件は通常 31/31（2.16 秒）、ASan/UBSan 31/31（4.34 秒）。/9 修正後に RecheckAfterActiveFlush の20件を含めると、通常は 51/51（2.87 秒）、ASan/UBSan は 49/51（6.29 秒）。後者の /3 と /10 は durable_admission_test.cpp:292 の試験用 runtime.post が false になり後続 assertion が失敗した。2件を単独で3回反復すると2周目で両方失敗し、3周目で両方成功した。サニタイザによるメモリアクセス違反の出力は無い。担当09にコマンドとログ /build/zone-host/skill-recheck-asan.log を連絡した。
実 host 最終版の末尾は Test Run Successful、Total tests: 2、Passed: 2、44.9436 Seconds。StarterTown の skill_power_strike の cooldown 確定を含む。ログは /build/zone-host/skill-managed-host.log。

### NPC 転送・Adventure 採集と公開メソッド表の再確認

GatewayConnector.cs:3303–3320,3438–3493 の受け口は main.cpp の hooks.control と spawn_transferred。受信状態をコピーし、生成時に元の Hello 済み peer が残っていることを照合する。元の受信位置を境界の再進入抑止に渡す。敵のアンカーは生成位置で、元のスポナーへの所属を持たない。転送元は ZoneBoundaryTrigger.cs:449–472 の送信成功後だけ spawner.left、所有・可視性・物理・AI 登録の解除、採番を再利用しない破棄を行う。受信側は NpcDirector.cs:181–188 の所有と LateUpdate の移動配信を使う。ProjectileMovement.cs:106–114 に合わせ残寿命と速度方向を継ぎ、ダメージと陣営を設定し、発射者 ID は -1 とする。

GatewayConnector.cs:3326–3350,3358–3413,5552–5561 の layout 解決、登録、個別ノードの照会は main.cpp と gateway_session.cpp。登録の Adventure フラグと照会は同じ scene binding を参照する。ノードの authored world position から現在の原点を一度引き、水平距離の二乗を半径の二乗と比較する。実際の Grassland の原点は (110,0,-30.25)。初回 join の spawn とシーン衝突行列は load_pack 内ですでに既定の原点を引いている。二度引いた版では spawn X が 42.960022 から -67.039978 へずれ、採集が OutOfRange になった。host は pack の原点と実行時指定値の差だけを適用する。

97メソッドの表で「対象外」とした全9行の参照先を Unity の C# ツリー全体で再検索した。以下は呼び出し元の C# ファイルと行番号。

| GatewayConnector.cs の宣言 | 呼び出し範囲と根拠 |
|---|---|
|320 HasGatherPermitControlRetryForTests|GatewayZoneEventTransportAdapterDirectTests.cs:787,791 のみ。試験が再送辞書を観測する。|
|323 SourceRetireNextSendUtcForTests|GatewayConnectorRemoteOutboxPathTests.cs:474 と GatewayZoneEventTransportAdapterDirectTests.cs:573,576,580,583,595,600,603。試験時計で予定時刻を読む。|
|324 SourceRetireRetryExponentForTests|GatewayZoneEventTransportAdapterDirectTests.cs:574,577,582,596,601,604 のみ。|
|326 NormalRetirementAppliedNextSendUtcForTests|GatewayZoneEventTransportAdapterDirectTests.cs:432,435 のみ。|
|327 NormalRetirementAppliedRetryExponentForTests|GatewayZoneEventTransportAdapterDirectTests.cs:433,436 のみ。|
|488 ConfigureAdventureWorldForEditor|GatewayConnector.cs:482–496 の UNITY_EDITOR 内。AdventureTrailWorldConfigurator.cs:373 がシーン構築時に使い、host はその書き出し結果を読む。|
|4275 TryResolveDevelopmentScenarioCommand|GatewayConnector.cs:4270–4306 の UNITY_EDITOR または DEVELOPMENT_BUILD 内。購読側は ServerCombatSystem.cs:82–85,143–145,148–241、呼び出しは :209。|
|4303 IsDevelopmentCommandBoundToAuthenticatedCurrentEntity|同じ条件付き領域内の TryResolveDevelopmentScenarioCommand と Vs00TestCommandGateTests.cs:44,48,57,61,65 で使う。|
|4309 IsPlayerRespawnPending|宣言は条件終了後で通常ビルドにも存在する。唯一の外部参照は ServerCombatSystem.cs:199 で、:148–241 の開発専用状態通知に含まれる。製品の復帰キューは host の systems.respawn が処理する。|

通常・ASan/UBSan とも zone の 440/440 が成功（10.11 秒・36.88 秒）。両構成で behavior-v2 の20記録、visibility v1 の5フレーム9パケットと v2 の9フレーム42パケットが一致した。初回の ASan で legacy の2件が失敗した際、試験ファイルの SHA を比較した。共有に入った担当09の完了待ち修正より古い写しだった。durable_admission_test.cpp と outbox_legacy_retirement_test.cpp を更新して再リンクした結果が上の440件。元の /3・/10 の原因は試験が本番の control permit を消費したことで、担当09が同一 placement FIFO を観測する方法へ修正した。

`zone_adventure_reference.cs` の実プロセス検査は、C# Gateway + C++ host で1/1（14秒）、C++ Gateway + C++ host で1/1（9秒）。登録 RPC を本物の ZoneManager へ通す直前に目的地 host だけを一時停止し、移動元 fixture の実クライアントが参加した状態で prewarm と NPC の各要求後に async GetZone 回数が増えることを検査した。再開時に登録が完了し、後着の観測クライアントに待機中だった個体が見え、元のプレイヤーは元の zone への binding を維持した。さらに登録済みの経路で Entity/Enemy01 の新しい目的地 ID と HP 17、Entity/Arrow の出現と残寿命後の消滅を受信した。採集では対象ノードに少し歩いて GatheringPoint の permit を使用し、鉄鉱石が1増加して Gathered が返り、同じ sequence の再送でも Gathered が再生された。

```sh
cmake --build /build/zone-host/normal --target zone/all -j2
cmake --build /build/zone-host/asan --target zone/all -j2
ZONE_ADMIN_TEST_PACK=/admin UBSAN_OPTIONS=halt_on_error=1 ctest --test-dir "$b/zone" -j1 --timeout 60 --output-on-failure
dotnet test backend/gateway/E2ETests/E2ETests.csproj --no-restore --artifacts-path /build/zone-host/ref -m:1 -p:CustomAfterMicrosoftCommonTargets=/stage/zone_adventure_reference.targets --filter FullyQualifiedName~NativeAdventureHostTests
```

実行時は実 Adventure pack を /adventure、DebugScene_PP の拡張 pack を /admin、テストの cs と targets を /stage に置いた。C++ Gateway 構成では SEAMLESS_E2E_GATEWAY_EXE=/build/e2e-bin5/seamless-gateway を設定した。ログは /build/zone-host/adventure-{normal,asan}-settled.log、adventure-cold-{managed,native}.log。

### 独立レビューに伴う Gateway の接続変更

通常退出の Despawn は session→peer を取り除く前に送る。転送退出では元 ID の再利用を禁止する（GatewayConnector.cs:3708–3715,3776）。legacy の先行参加、初回参加、昇格は現在の movement snapshot fence を Ready に載せ、参加時の scene binding は本人の spawn・HP と interest の後に送る（:3580–3617,3663–3687,3994）。実プロセスで binding・HP・Ready と退出者の Despawn を確認した。元のクールダウンと攻撃入力の試験は以前の節に記載した。

v6 の NativeZoneCombatTests では、通常退出の ID 再利用、転送退出の ID 非回収、死亡→通常退出→同じ ID で別 session が参加したときに旧期限でその HP が全快しないことを実 UDP で確認した（20 秒）。NativeAdventureHostTests は adventure-v6-a と C# Gateway が 1/1（14 秒）、同じ pack と C++ Gateway が 1/1（9 秒）。cold NPC の late observer への Spawn、転送後の arrow の Despawn、Gathered の再送・報酬の個数を照合した。ログは /build/zone-host/adventure-final-v6-managed.log と adventure-final-v6-native.log。
