# Gateway gameshared の移植・検証

## 配備

Gateway 実行ファイルの隣に C# の GatewayServer.csproj と同じ items.json、quests.json、skills.json を置く。CMake が configure_file(COPYONLY) で配置する。コンテナの作業ディレクトリをその親ディレクトリにするか、ITEM_CATALOG_PATH、QUEST_CATALOG_PATH、SKILL_CATALOG_PATH に絶対パスを渡す。

## 所有と C# 対応

| C# 原本 | C++ または公開 Remote の移管先 |
|---|---|
| GatewayServer.cs 130–158, 844–899 | gameshared.cpp の Start::catalogs で共有のカタログを読み込み、Stop::transient_state で破棄。current_progress_catalog は session admission、progress_catalogs は Progress 射影向け。|
| QuestCatalog, ItemCatalog, SkillCatalog | server-cpp/gameshared の公開ローダーと fingerprint を使用。空バンドルと同梱バンドルを C# 実行値と比較。|
| GatewayServer.cs 2405–3384、PlayerVitalsService、StatusService、QuestService、InventoryService、SkillService | Remote の受信、HP 補正、クールダウン、ロードアウト初期値、permit 失効時の状態送信を gameshared.cpp と gameshared_skills.hpp が担当。共有状態は Gateway のメインスレッドが所有。|
| SkillExecutionCoordinator | use_skill、skill_result、begin_skill_drain、end_skill_drain、export_skill_cooldowns。transfer の呼出位置は transfer 担当。|
| AdventureOperationPermitAuthority、AdventureRecoveryCoordinator | permit 発行、所有権・binding 検証、期限、ローテーション、旧 permit の再送、失効時の再同期。|
| GatewayAdventureOperations、GatewayAdventureRemoteOperations、AdventureRemoteCommandMapper | ゾーン側照合、remote command の生成、progress の完了通知と結果返信、開発用受信。|
| GatewayServer.StarterTownServiceEntry | town_enter / town_validate / expire_town_entries。保留中は元の登録を保持して現在の登録と同一かを確認。|
| GatherService、CompendiumService、Persistence/AdventureOperationBusinessContext、AdventureOperationContracts、AdventureOperationStateMachine、PlayerProgressSnapshot | ローカルの更新・トランザクション・保存経路は Legacy 専用。公開 Remote は GatewayAdventureOperations.cs:356–360 から Remote に分岐。GatewayRemoteArtifactHooks.cs:58–73 がローカル台帳と旧保存を無効化。Remote の progress snapshot と command の輸送・適用は Gateway progress 単位。|

### Gateway で移植対象外とした Legacy 更新の検証引継ぎ

公開用モード条件は GatewaySecurityOptions.cs:319、GatewayRemoteArtifactHooks.cs:25。GatewayServer.cs:4221 以降の TryQueueRemoteCommand が Remote の要求を引き受ける。Remote で到達する失効時のローカル初期射影（GatewayAdventureOperations.cs:570–575）と Skill 実行は Gateway が持つ。

| C# テスト・処理 | Remote 分岐の根拠（GatewayServer.cs） | Progress 側の所有者と経路 |
|---|---|---|
| InventoryServiceTests の Buy/Sell、Use/Discard、Craft、Equip/Unequip、失敗時の原子性、初期所有状態 | 2708, 2721, 2737, 2820, 2847, 2870, 2891 | normal 群 POST /api/progress/normal/command、初期状態は /api/progress/normal/session |
| QuestServiceTests の Accept/Abandon/Claim、報酬、前提・上限、ユーザー分離 | 2536, 2557, 2575 | normal 群 POST /api/progress/normal/command |
| QuestServiceTests の ApplyKill、Visit、冒険イベントによる更新 | 2405–2408、GatewayAdventureOperations.cs:356–360 | normal 群 POST /api/progress/events、冒険の操作は /api/progress/normal/command |
| SkillServiceTests の AssignSlot、移動・解除、解放とレベル変化による永続ロードアウトの変更 | 3259, 3279, 2494 | normal 群 POST /api/progress/normal/command |
| Legacy FinalizeJoin の初回 permit | 5007–5060, 7728–7729 | 対象外。Remote は 5619–5621 の ready/full-sync → binding → 9134–9139 の ack で permit。|
| カタログ自体の不正 JSON、重複・参照整合性 | 844–899 | 共有 gameshared のカタログローダー。|

上記の引き継ぎは担当経路を示す。Progress 側の個別の同等試験の網羅性はこの作業では未確認。

## 実パケット受信対応表

下記は SOURCE-MAP の gameshared 全行。C++ の入口は gameshared.cpp の register_gameshared。各行を client/zone 両ソケットの channel 1 に登録し、EveryAssignedControlPacketIsRegisteredOnBothSockets で確認する。Binding2 は transport の on_player_entity_binding2 に委譲する。

| 登録行 | 型 | C# の処理 | 原本の位置 |
|---|---|---|---|
|939|QuestKillEventPacket|OnQuestKillEvent|GatewayServer.cs:2405|
|940|PlayerVitalsReportPacket|OnPlayerVitalsReport|GatewayServer.cs:2455|
|941|CharacterClassChangeRequestPacket|OnCharacterClassChangeRequest|GatewayServer.cs:2491|
|942|QuestAcceptRequestPacket|OnQuestAcceptRequest|GatewayServer.cs:2534|
|943|QuestAbandonRequestPacket|OnQuestAbandonRequest|GatewayServer.cs:2555|
|944|QuestClaimRequestPacket|OnQuestClaimRequest|GatewayServer.cs:2573|
|951|InventoryUseRequestPacket|OnInventoryUseRequest|GatewayServer.cs:2706|
|952|InventoryDiscardRequestPacket|OnInventoryDiscardRequest|GatewayServer.cs:2719|
|953|CraftRequestPacket|OnCraftRequest|GatewayServer.cs:2735|
|954|GatherRequestPacket|OnGatherRequest|GatewayServer.cs:2760|
|955|NetworkPackets.StarterTown.StarterTownServiceEnterRequestPacket|OnStarterTownServiceEnterRequest|GatewayServer.StarterTownServiceEntry.cs:24|
|956|NetworkPackets.StarterTown.StarterTownServiceValidateResultPacket|OnStarterTownServiceValidateResult|GatewayServer.StarterTownServiceEntry.cs:76|
|957|EquipmentEquipRequestPacket|OnEquipmentEquipRequest|GatewayServer.cs:2811|
|958|EquipmentUnequipRequestPacket|OnEquipmentUnequipRequest|GatewayServer.cs:2840|
|959|AdventureInteractionRequestPacket|OnAdventureInteractionRequest|GatewayAdventureOperations.cs:274|
|960|AdventureZoneInteractionResultPacket|OnAdventureZoneInteractionResult|GatewayAdventureOperations.cs:330|
|961|AdventureOperationPermitRefreshRequestPacket|OnAdventureOperationPermitRefreshRequest|GatewayAdventureOperations.cs:496|
|962|PlayerEntityBindingPacket|OnPlayerEntityBinding|GatewayAdventureOperations.cs:38|
|963|PlayerEntityBinding2Packet|OnPlayerEntityBinding2|GatewayGameplayBinding.cs:16|
|964|DevelopmentScenarioCommandRequestPacket|OnDevelopmentScenarioCommand|GatewayAdventureOperations.cs:228|
|965|DevelopmentProgressProbeRequestPacket|OnDevelopmentProgressProbe|GatewayAdventureOperations.cs:250|
|969|ShopBuyRequestPacket|OnShopBuyRequest|GatewayServer.cs:2868|
|970|ShopSellRequestPacket|OnShopSellRequest|GatewayServer.cs:2889|
|971|SkillUseRequestPacket|OnSkillUseRequest|GatewayServer.cs:3163|
|972|ExecuteSkillResultPacket|OnExecuteSkillResult|GatewayServer.cs:3212|
|973|SkillLoadoutAssignRequestPacket|OnSkillLoadoutAssignRequest|GatewayServer.cs:3257|
|974|SkillUnlockRequestPacket|OnSkillUnlockRequest|GatewayServer.cs:3277|

## 比較と実行証跡

C# 参照器は tests/compare/gameshared/CatalogReference.csproj。開発コンテナで dotnet build に --artifacts-path /build/gw-gameshared-ref を指定し、原本の backend/gateway/GatewayServer を入力した。末尾は 0 Warning(s), 0 Error(s)。同梱・空バンドルの順に以下の値を得た。

```text
1 89186AF147139ED156611347E25F10FA9709D07995727CD78E1D1F0ABCA48C9B
0 A87CF82E5FE6E90E020500F954375F564AE4D321A5F14587A83A935A07A8F670
```

CMake 登録前の実受信試験は、通常構成のライブラリに tests/gameshared_routes.cpp をリンクして確認した。

```sh
cd /build/gw-gameshared
STARTERTOWN_GAMEPLAY_ENABLED=true ./gameshared_routes
# [==========] 6 tests from 2 test suites ran. (13 ms total)
# [  PASSED  ] 6 tests.
```

旧実行ファイルでの最初の E2E は 3 件ともゲーム操作前に失敗。FullAdventureJourney のゾーン登録タイムアウト、SkillUse のセッション確立前失敗を確認した。当時は topology の初回 discovery が未実装だった。この結果からゲーム操作の合否は判断できない。

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-gameshared/seamless-gateway -ArtifactsName e2e-gw-gameshared -Filter 'FullyQualifiedName~FullAdventureJourney|FullyQualifiedName~SkillUse_ZoneSuccess|FullyQualifiedName~ZoneQuestKillEvent'
```

### 実装・検証上の留意事項

- 初回・再束縛の permit 発行は ACK 受信で判定する。Remote 側から Legacy FinalizeJoin を呼び戻すと余分なパケットが出る。
- C# の permit 辞書と期限キューに対し、この実装はセッション別の current と上限2件の alias を保持して検索する。期限での受理判定を行うが、検索・掃除の計算量は異なる。4096 セッション時のコストは未測定。
- カタログの全 JSON 入力に対する比較は共有 gameshared の範囲。Gateway の手元で比較したのは同梱・空バンドルと fingerprint の正規化・変更ケース。
- 初期の表示射影は Gateway で保持するデフォルトから生成する。全項目の wire 列の C# 逐次比較は未実施。
- 失効時再同期について C# のコメント（GatewayAdventureOperations.cs:565–567）と本体に差がある。570–575 の四つの表示送信は個々の SendControl の戻り値を捨て、585–597 で切断または射影が投げた例外を検出する。最後の permit 送信は成否を検査する。C++ はこの実装に合わせた。

### 共有ツリーの通常構成

```powershell
./server-cpp/tools/dev.ps1 cmake --build /build/gw-gameshared --target seamless-gateway seamless_gateway_gameshared_routes seamless_gateway_gameshared_tests -j2
./server-cpp/tools/dev.ps1 ctest --test-dir /build/gw-gameshared -j1 --output-on-failure -R '^(GameRoutes|GatewayEmptyCatalogs|GatewaySkillService|GatewayItemCatalogFingerprint)\.'
```

```text
[116/118] Linking CXX executable seamless-gateway
[117/118] Building CXX object gateway/CMakeFiles/seamless_gateway_gameshared_routes.dir/tests/gameshared_routes.cpp.o
[118/118] Linking CXX executable gateway/seamless_gateway_gameshared_routes
100% tests passed, 0 tests failed out of 10
Total Test time (real) =   0.08 sec
```

実受信6件には、失効時の再同期・permit の置換、最後の送信が失敗したときの拒否と切断も含む。

### 最新実行ファイルの E2E（Gateway だけ C++）

下記を各名前で個別実行した。実行前のコンテナ内 available は順に 14、12、14 GiB。全件で同じ実行ファイルを使用した。

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-gameshared/seamless-gateway -ArtifactsName e2e-gw-gameshared -Filter 'FullyQualifiedName~FullAdventureJourney'
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-gameshared/seamless-gateway -ArtifactsName e2e-gw-gameshared -Filter 'FullyQualifiedName~SkillUse_ZoneSuccess'
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-gameshared/seamless-gateway -ArtifactsName e2e-gw-gameshared -Filter 'FullyQualifiedName~ZoneQuestKillEvent'
```

| シナリオ | 出力の末尾・確認した境界 |
|---|---|
| FullAdventureJourney | Failed: 1, Passed: 0, Duration: 50 s。Zone registration timed out。AdventureTrail が ZoneManager に登録され、GetRuntimeZoneTopology が 200 を返した。両 Gateway とも Quest 6、Item 18、Skill 10 件をロードした。ログイン前の FakeZone.WaitForRegistration に必要な Gateway から Zone への接続・登録 ACK が成立していない。topology.cpp の refresh/replace は一覧を更新するが新規 endpoint への接続を開始しない。topology / placement の初回接続経路を引き継ぐ。|
| SkillUse_ZoneSuccess_ConfirmsCooldownBackToClient | Passed: 1, Failed: 0, Duration: 11 s。実 Gateway がスキルを Zone に送り、Zone 成功後の cooldown がクライアントまで到達。|
| ZoneQuestKillEvent_ReachesTheProductionProgressTransaction | Failed: 1, Passed: 0, Duration: 23 s。AuthToGatewayE2ETests.cs:898–899 のクエスト受注・表示更新は成功。904 で FakeZoneServer.GatewayPeerFor（1462–1467）が「Gateway 接続がありません」と例外を投げ、この送信試行が停止した。FakeZoneServer.cs:573–580 は terminal を待って最大4回再送するので、初回試行で例外が出たかはこの出力では不明。PeerDisconnected または ClientLeave で消した場合と接続状態の不一致を、この出力からは区別できない。placement / transport / recovery の zone peer 寿命の調査が残る。|
- ZoneQuestKillEvent の引継ぎ先を SOURCE-MAP で確認した。durable 撃破は gameshared の QuestKillEventPacket と別の channel 3 の ZoneProgressEventRequest2Packet。登録行914 / GatewayServer.cs:6115 は recovery 担当。検証した共有ツリーでこの型は event_policy.cpp:35 と transport.cpp:233 の識別にのみ現れ、recovery の受信登録から Progress 呼び出し・terminal ACK までを起動する経路が無い。返信の送信関数 send_zone_event は recovery_event.cpp にある。FakeZoneServer.cs:573–580 は ACK なしなら再送する。この欠落の修正後に個別 E2E を再実行する。

### 状態の片付け

公開した関数ごとの C# 呼び出し位置と担当を gameshared.hpp に記載した。revoke_adventure_permit_session は current と旧 token の alias、forget_remote_adventure_operations はセッション実体に結び付いた operations と staged、remove_skill_execution_session はセッション ID の pending と draining、end_skill_drain は draining のみを消す。forget_gameshared_zone_entity_bindings は切断したゾーン peer の entity 対応だけを消し、transport が同時に自分の gameplay bindings を破棄する。ユーザー単位の確定済み skill cooldown は session ID の片付けをまたいで残る。

セッション終了の統合順は GatewayServer.cs:6357–6362 に従う。各入口と既存の包括関数を重ねて呼ぶ必要はない。transfer は GatewayTransferOrchestrationHostBinding.cs:469 で forget_remote_adventure_operations、recovery は GatewayServer.cs:5870 / 6456 で remove_skill_execution_session を呼ぶ。
- 全制御送信を共通の Ports::send_control に統合した。GatewayServer.cs:9053 の通り直列化エラーは呼び出し側へ投げ、送信失敗は false。失効同期の4組だけは GatewayAdventureOperations.cs:585–597 に合わせて射影例外を捕捉する。最終 permit の直列化例外を AdventureRecoveryCoordinator.Execute は捕捉しない。
片付け API と共通 send_control 統合後も上記の通常コマンドで [107/109] Linking CXX executable seamless-gateway、[109/109] Linking CXX executable gateway/seamless_gateway_gameshared_routes、100% tests passed, 0 tests failed out of 10 (0.14 sec)。スキル試験では session cleanup 後も確定済みクールダウンは残り、古い実行結果が破棄され、新たに実行開始できることを確認した。

### ASan / UBSan

構成は /build/gw-gameshared/sanitized の SEAMLESS_SANITIZE=ON（g++-14、-fsanitize=address,undefined）。リンク済みのライブラリに対して共通の ports.hpp より古い試験オブジェクトが残っていた初回では、6件の fixture 起動時に register_gameshared で異常終了した。時刻を照合すると試験 .o が 1795368328、ports.hpp が 1795369247、gameshared.cpp.o が 1795369503 だった。共通コードやチェック条件を変更せず、該当オブジェクトを当該構成の Ninja のコンパイル・リンク行で再生成した。

```sh
cd /build/gw-gameshared/sanitized
obj=gateway/CMakeFiles/seamless_gateway_gameshared_routes.dir/tests/gameshared_routes.cpp.o
ninja -t commands "$obj" | tail -1 | sh
ninja -t commands gateway/seamless_gateway_gameshared_routes | tail -1 | sh
ctest -j1 --output-on-failure -R '^(GameRoutes|GatewayEmptyCatalogs|GatewaySkillService|GatewayItemCatalogFingerprint)\.'
```

```text
10/10 Test #19: GatewayEmptyCatalogs.MissingFilesInstallEmptyBundleUntilStop ..............   Passed    0.10 sec
100% tests passed, 0 tests failed out of 10
Total Test time (real) =   0.80 sec
```

通常ビルドの最終ログは warning: 0 件。サニタイザの -O2 では、受信試験のコンパイル時に Boost.JSON の storage_ptr::release() のインライン展開先 /usr/include/c++/14/bits/atomic_base.h:641 から GCC の -Wstringop-overflow が1件出る。共有ライブラリ側の他の翻訳単位からも同じ診断が出る。診断の抑制はしていない。

C# 参照器の実行位置は以下。

```powershell
./server-cpp/tools/dev.ps1 dotnet build server-cpp/gateway/tests/compare/gameshared/CatalogReference.csproj -c Release --artifacts-path /build/gw-gameshared-ref
./server-cpp/tools/dev.ps1 dotnet /build/gw-gameshared-ref/bin/CatalogReference/release/CatalogReference.dll backend/gateway/GatewayServer
```
共通 send_control と片付け API を入れた通常実行ファイルでも SkillUse_ZoneSuccess を単独再実行した。末尾は Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1, Duration: 8 s。TRX は /build/e2e-gw-gameshared/results/_4b2fba6276c1_2026-11-22_21_43_06_net10.0.trx。
