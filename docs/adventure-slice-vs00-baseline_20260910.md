# Adventure Slice VS-00 静的ベースライン

作成日: 2026-09-10（Asia/Tokyo）

状態: **VS-00/G0通過**。静的調査、Unity Editor検査、同一版の実Client/Gateway/2 Zoneによる往復転送および死亡復帰の実機再現まで完了した。以降の機能範囲はVS-04以後で扱う。

## 1. 調査範囲と非干渉

- 冒険作業は `develop` の `438abdea9e37c0661e1229ce30be179778e55574` を基点とする専用worktree `P:\\UnityProjects\\SeamlessMMO-adventure-slice`、ブランチ `codex/adventure-slice-vs00` へ分離した。
- `AGENTS_20260909-1633.md`、`unity/CLAUDE.md`、adventure sliceの設計・実装・検証3文書を確認した。
- `Assets/Hivemind/`、既存scene/code/assetsは編集していない。Hivemind原本シーンのSHA-256は `6A5672828D6B6294E1F44E2C674E5DAAFAF6193684B5FDF8B49A578B4EFE1325` で、既存テストの固定値と一致した。
- 元worktreeでの初期調査時に `docs/progress-persistence-spec.md` が変更済み、`docs/persistence-capacity-design_20260910.md` が未追跡だった。その後、他作業による `backend/gateway/GatewayServer/ZoneAdjacency.cs`、`unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs`、`unity/Assets/Tests/EditMode/ZoneBoundaryTriggerTests.cs` の変更を検出した。当担当の変更ではなく、内容を変更・復元していない。

## 2. 確定した現行事実

### シーン、起動設定、Terrain

| 項目 | HauntedVillage | Grassland |
| --- | --- | --- |
| Client scene | `Assets/_Client/Scenes/HauntedVillage.unity` | `Assets/_Client/Scenes/Grassland.unity` |
| Server scene | `Assets/_Server/Scenes/HauntedVillage.unity` | `Assets/_Server/Scenes/Grassland.unity` |
| Build設定 | Client/Serverとも有効 | Client/Serverとも有効 |
| Client初期Zone | `HauntedVillage` | sceneに明示値なし（`Client`の既定値確認が必要） |
| Server登録Zone | `HauntedVillage` | `Zone_Default` |
| `zoneIntId` | 1 | 1 |
| 初期/復帰位置 | `(62.96, 4.47, -159.491)` がClient spawn、Server spawn、`playerRespawnPosition`で一致 | Server `playerRespawnPosition=(0, 1.5, 0)`。Clientに`PlayerSpawnPoint`は見つからず、Client/Server spawn整合は未確定 |
| 地面 | Hivemind由来Terrain/多数Collider。ServerはTerrain描画を除去しTerrainColliderを保持 | Client/Server双方に中心`(-125,0,-125)`の250m Terrain。Serverには中心`(0,0,0)`、scale 5の50m検証Planeもある |

- `ClientToServerSceneConverter`はClient/表示コンポーネントを除去しColliderを保持し、ServerテンプレートのServerコンポーネントを持つrootをコピーする。`PlayerSpawnPoint`を`ServerMovementSystem`へ割り当てる。既定入出力はTestSceneであり、専用シーンは明示パスで生成する必要がある。
- `ClientEntitySystem.OnZoneTransferred`は現在Zone IDの更新だけを行い、Client sceneをロードしない。このため、村と草原を別々のClient sceneとして作るだけでは一続きの冒険にならない。G0でworld topologyを先に決める必要がある。
- HauntedVillageの既存scene testsは、原本ハッシュ、Client/Serverのspawn一致、Server登録Zone、Collider/Terrain参照、表示コンポーネント除去を検査する。
- ground layerは現行配置・`EnemySpawner.groundMask`ともDefault layer（bit 0）。`TagManager.asset`で独自Ground layerは定義されていない。
- GrasslandにはClient側だけにCube collider（位置`(5,1,0)`、scale`(1,2,10)`）があり、Client側検証Planeは中心`(0,0,0)`と`(10,0,0)`、各scale 1.25である。一方Server側の検証Planeはscale 5であり、Terrain以外の補助ColliderはClient/Serverで同形ではない。

### 境界、敵、死亡復帰

- 原本の両Server sceneの既存境界は中心`(20,2,0)`、scale`(4,4,50)`、遷移先`Zone_2`、退出方向`+X`である。これは50m検証平面用の`VerificationAreaLayout`と一致するが、専用AdventureTrail sceneへは継承しない。
- `EnemyFieldDirector`はServerを持つ全sceneへ自動追加され、同じ`zoneIntId`の共有`EnemyFieldLayout`を読む。HauntedVillageとGrasslandはいずれも`zoneIntId=1`なので、両方へ原点周辺のZ1検証配置（slime、archer、guardian等）が適用される。さらに両Server sceneには原点を親とする手配置のSlime/Archer/Guardianスポナーも存在するため、実行時の二重配置リスクがある。
- 共有`EnemyFieldLayout.asset`は50m検証平面と境界を前提にした資産であり、adventure専用配置として直接変更してはならない。
- `enemy01`はHP 20、通常攻撃4、索敵10m、攻撃距離1.8m、respawn 10秒である。
- 現行`enemy03`は索敵12m、攻撃距離2.6mである。Grasslandの復帰位置 `(0,1.5,0)` は手配置guardianスポナーの中心と重なるため、安全anchorとは判定できない。
- `GatewayConnector`は死亡時に `Time.unscaledTime + playerRespawnDelaySec` を登録する。scene値は3秒で、期限後に`playerRespawnPosition`へteleportし、`health.Initialize(playerMaxHealth)`（現行scene値100）で全快してHPを配信する。
- 一時効果は`ServerSkillCombatSystem`が死亡検出時に`ResetEffects()`して解除する経路があるが、`ProcessPendingPlayerRespawns`自身は`ResetEffects()`を呼ばない。実機で死亡から復帰までの一連の動作確認が必要である。
- `ServerMovementSystem.OnMoveInputReceived`と`ZoneBoundaryTrigger.TryGetSession`には死亡拒否が見当たらない。死亡後の復帰待機中に移動・境界転送できる可能性、および転送先でHP 0のまま復帰予約を失う可能性を、VS-00の実機再現対象に含める。

## 3. 候補IDと未確定座標

world topologyは、現行のZone転送がworld座標と速度を維持し、Client sceneを切り替えないことに合わせ、**単一Client world scene＋2 Server Zone**を採用する。1 Client/1 Serverでは実Zone転送の受入条件を満たさず、Client scene切替の新規実装はMVPを超えるため採用しない。

| 用途 | Scene | Zone設定 |
| --- | --- | --- |
| Client全景 | `Assets/_Client/Scenes/AdventureTrailWorld.unity` | 初期接続先 `AdventureTrailVillage` |
| 村Server | `Assets/_Server/Scenes/AdventureTrailVillage.unity` | `zoneName=AdventureTrailVillage`、`zoneIntId=11` |
| 草原Server | `Assets/_Server/Scenes/AdventureTrailGrassland.unity` | `zoneName=AdventureTrailGrassland`、`zoneIntId=12` |

11と12は基点で確認した既存の1〜4と重複しない。確定した専用境界は`z=-110.49097`の面で、中心は`(110,2.15008,-110.49097)`、sizeは`(150.1,40,2)`とする。村を境界の`-Z`側、草原を`+Z`側とし、walkable seam の X 範囲を覆う。村側の退出方向は`+Z`、遷移先は草原、草原側は`-Z`、遷移先は村とする。Requester/Crafting を含む複数 X 点で両方向をEditor検査する。

| 対象 | 候補NodeId / ID | Zone案 | 座標・半径 |
| --- | --- | --- | --- |
| 同一依頼人 | `trail_village_requester` | AdventureTrailVillage | `(62.96005,3.43249,-159.49103)`、半径2m。`q_trail_preparation`と`q_trail_guardian`の同一依頼人 |
| 合成台 | `trail_village_crafting_station` | AdventureTrailVillage | `(57.96005,3.06657,-158.49103)`、半径2m |
| 標識 | NodeIdなし（表示物） | AdventureTrailVillage | requesterから+X 2m、操作 component なし |
| 鉄鉱石 | `trail_grassland_iron_ore_01` | AdventureTrailGrassland | `(152.96002,2.15008,-104.49097)`、半径2m |
| 繊維 | `trail_grassland_fiber_01` | AdventureTrailGrassland | `(152.96002,2.15008,-98.49097)`、半径2m |
| 練習スライム | `enemy01`（NodeIdではない） | AdventureTrailGrassland | `(152.96002,2.15008,-82.49097)` と `(152.96002,2.15008,-72.49097)`、各maxAlive=1/radius=0 |
| 守護者予約 | `enemy_trail_guardian`（NodeIdではない） | AdventureTrailGrassland | `(152.96002,2.15008,-60.49097)`。VS-00では配置しない |
| village respawn | NodeIdなし | AdventureTrailVillage | `(152.96002,2.15008,-116.49097)`、境界外かつguardian予約点から55m（索敵12m・攻撃2.6m外） |
| grassland respawn | NodeIdなし | AdventureTrailGrassland | `(152.96002,2.15008,-106.49097)`、境界外かつguardian予約点から45m（索敵12m・攻撃2.6m外） |

各 anchor / Node / enemy候補は対象sceneの上向き support、runtime capsule/mask overlap、slope と scene collider をEditor検査した。client/server の座標一致、zone bounds、境界非overlap、guardian安全距離、legacy boundary/spawner非混入、専用layoutのVillage空配置・Grassland enemy01×2も検査済み。

## 4. G0 実機E2E実測

2026-09-11 JSTの最終実測は `outputs/adventure-vs00/results/vs00-e2e-active-final-r6.json` に保存する。Development buildの `MmoClient.exe`、Gateway、Village Zone 11、Grassland Zone 12を同一worktreeから起動し、`Passed=true`、`DeathsPassed=2` を確認する。`tools/run-adventure-vs00-e2e.ps1` は毎回未使用TCP/UDP port、run固有directory、一時ランダム認証情報を使用し、Unity rootをCreateProcessW suspendedで作成してjob assign後だけresumeする。failure/timeout/assign/resume失敗ではjob close、root handleのterminate fallback、wait、全handle closeを行い、cleanup失敗を主例外と集約して失わない。資格情報、server secret、tokenは結果JSONへ出力しない。

- 通常のnetwork/movement経路で Village (11) → Grassland (12) → Village (11) を往復した。
- 両Zoneで、認証済みsessionかつ明示flagを伴うDevelopment/Test限定の自己死亡commandにより、実combatの damage/effect/death/respawn 経路を通した。通常起動・Release buildではpacket handler自体を登録せず、gateの4 EditMode case（Release、flag無し、未認証、全条件）も合格している。
- Grassland と Village の各死亡後、3秒未満のdead/pending観測からactiveへの実遷移を各1回だけ記録し、遷移時間が2.8〜3.6秒であること、HP=100/100、Guard/Barrier/Counterの解除、server/client位置一致、専用respawn anchorへの復帰を確認する。通常の短いMoveInputを死亡中に境界へ向けて送った結果、zoneは各々 `12→12`、`11→11` のままで、復帰待機中の転送は拒否される。死亡中の入力は `ServerMovementSystem` が拒否し、`ZoneBoundaryTrigger` もdead entityを拒否するため、復帰責務は元Zoneに残る。
- layoutのanchorは地面support座標（foot）である。Grassland expected `(152.96002,2.15008,-106.49097)`、Village expected `(152.96002,2.15008,-116.49097)` に対し、server transform centerは各Y=`3.18008`、CapsuleCollider footはY=`2.18008`、anchor距離は各`0.0299985m`だった。判定はcenterではなくfootとanchorを比較し、centerとfootの双方を結果JSONへ記録する。
- 最終のUnity batch EditModeは476件すべて合格（従来475件にrespawn edge回帰1件を追加、failed=0、skipped=0）。結果XMLは `outputs/adventure-vs00/validation/editmode-final-r3.xml` である。GatewayServer.Testsは555件すべて合格した。

進行状態は `initial` → `grassland-after-transfer` → `grassland-after-death` → `village-after-roundtrip` → `village-before-death` → `village-after-death` の6 checkpointを順に通過し、全時点でGateway/Clientの非空inventory、quest progress、digest一致を記録する。各successful run rootはcleanupし、failure run rootは診断のため保持する。Unity build stampはbuild前後のHEAD/content hash一致時だけ作成する。

未実測の disconnect / transfer generation変更時の予約再設定、および進行状態を実際に変更した上でのinventory/quest保持はVS-07/VS-08の責務として残す。

## 5. 後続範囲の設計残件

- VS-04着手前の設計残件として、通常packetのdeserialize前に版不一致を拒否するframingと、permitの検証主体・鍵または照合状態・epoch・有効期限・最大長・無効要求rate limitを確定する。

Unity 6000.3.16f1で、`AdventureWorldLayout|AdventureTrailSceneSurvey|AdventureTrailGroundSurvey|AdventureTrailRouteSurvey|AdventureTrailWorldScene|ZoneBoundaryTrigger`の統合EditModeは41件合格（失敗0、スキップ0）し、Configuratorの2回実行で追跡asset byte hash・generated scene semantic fingerprint・原本3scene hashが一致した。実Client/Gateway/Zoneの起動、往復転送、死亡復帰は dedicated build/run harness で上記のとおり実測済みである。

現行sceneを変更せずに再計測できるEditor CLI `AdventureTrailSceneSurvey.Run` を追加した。`outputs/adventure-vs00/scene-survey.json` の再計測では、Client/Serverのspawn一致、Serverのzone設定とrespawn、TerrainCollider、境界、手配置EnemySpawner、実効`Assets/_Shared/Resources/Enemy/EnemyFieldLayout.asset`参照を取得できた。専用EditMode testは2件合格（失敗0、スキップ0）し、CLIは終了コード0だった。このJSONは検証生成物であり正本データではない。

座標選定用のEditor CLI `AdventureTrailGroundSurvey.Run` も追加し、HauntedVillageのspawnを起点に+Xへ15m刻み7列、Zへ10m刻み7行の49点をTerrainCollider限定で計測した。49点すべてでTerrain hitし、立ち位置の非Terrain障害物がない点は38点だった。東端`x=152.96`付近は7点とも`y=2.15`、傾斜0度、立ち位置障害物なしだった一方、spawnから東端までの途中には最大50度超の急傾斜と岩・風車・樹木Colliderがある。したがって東端を安全な配置候補にはできるが、連続歩行経路とseam座標は追加の細粒度計測まで未確定とする。専用EditMode testは3件合格（失敗0、スキップ0）し、別sceneのCollider 160件が同じ物理空間にある場合も対象sceneの障害物を取りこぼさないこと、JSON決定性、scene hash/setup不変を確認した。

## 6. 次の安全な操作

1. 既存の未コミット変更の所有者を確定し、変更中の`ZoneBoundaryTrigger`と同時編集しない。
2. 採用した単一Client world＋2 Server Zoneを決定的に生成するEditor builderと検査を先に実装する。Hivemind原本と現行HauntedVillage/Grasslandは直接編集しない。
3. 変換を採用する場合は、最小Server templateと`preserveAllTemplateRoots=false`を検討し、生成後に旧boundary/spawnerが混入していないこと、必要なServer systemが揃うことを検査する。
4. 共有`EnemyFieldLayout.asset`を変更せず、Adventure専用layoutを新規作成し、専用Zoneだけが明示参照する方式を先に設計する。固定Nodeも単一の共有layoutデータを正とし、Client/Serverが同じNodeId・kind・position・radiusを参照する。
5. Editor検査で座標を確定した後、NodeId/zone/position/radius、enemy spawn範囲、respawn anchorをClient/Server比較テストへ追加する。
6. 上記軽量EditModeを専用結果・ログパスで維持し、VS-07/VS-08でdisconnect、transfer generation、実進行状態の保持を実機再現する。

## 7. 調査で実行したコマンド（要約）

`git status --short --branch`、`rg --files`、対象限定の`rg -n`、`Get-Content`、`Get-Item`、`Get-FileHash -Algorithm SHA256`、`Test-Path`、対象を絞った`dotnet test`、Unity EditMode test、Editor CLI surveyを使用した。Unity Development Client/Server build、実Client/Gateway/Village/Grassland起動、およびE2E harnessを実行した。共有world layout基盤はcommit `36f712bfe1b72a6814bddad8325170a70212a92c`、scene baseline surveyはcommit `76161888b3a1d364ef97e067bed9b88640162687`として記録した。
