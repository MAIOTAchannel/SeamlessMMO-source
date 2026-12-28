# ダンジョンシステム設計

更新日: 2026-09-09

## 1. 目的とスコープ

地上フィールドから洞窟入口を通じてダンジョンへシームレスに移動し、複数のゾーンサーバーを同一ダンジョンのチャンネルとして運用する。各チャンネルは最大 20 プレイヤーを収容し、4 人パーティを最大およそ 5 組まで受け入れる。

本設計は、最初のダンジョンを 1 チャンネルで疎通させる段階から、定員ルーティング、パーティ合流、将来のチャンネル自動増設までの実装方針を定める。パーティ専用のインスタンスダンジョンは本スコープ外とし、複数パーティが共存するパブリックダンジョンを対象とする。

## 2. 確定事項と未決事項

### 2.1 確定事項

- 1 チャンネルの上限は **20 プレイヤー**とする。パーティ人数の最大値は現実装で 4 人であるため、フルパーティ換算で最大およそ 5 組となる（[PartyService.cs](../backend/gateway/GatewayServer/PartyService.cs#L52)）。ただし制限の正本はプレイヤー数であり、パーティ組数そのものを制限しない。
- ダンジョンはパブリックチャンネル方式とし、同一チャンネル内では他パーティと共存する。
- パーティメンバーがすでに同じ論理ダンジョンにいる場合、そのメンバーがいるチャンネルへの合流を優先する。
- 初期実装では、満員になった時点で動的にサーバーを新規起動しない。複数チャンネルをあらかじめ起動しておき、全チャンネル満員時は入場不可または待機として扱う。
- 地下・上空などの別 Y 座標への配置は可能であるが、現在のハンドオフは XYZ と速度 XYZ をそのまま引き継ぐ。そのため、座標変換を導入するまで、境界付近の移動元・移動先の通路、床、コライダーは同一のワールド座標に整合させる。

### 2.2 未決事項

- 最初に実装する論理ダンジョンの `DungeonId`、表示名、入口座標、復路出口座標。
- 満員時に表示する UI、待機列を作るかどうか、再試行の契機。
- パーティが途中で結成・脱退・解散した場合のアフィニティ更新方針。
- `AdmissionAllocationToken` の発行条件（パーティ全員の準備完了をどう検出するか）、TTL、明示解放、離脱・ログアウト時の未 claim 席の扱い。
- 死亡・ログアウト・回線復旧・スタックからの復帰先。フェーズ 1 で明文化して実装する。
- チャンネルを自動増設するための Agones 等の Allocator/Controller 連携方式と、起動待ちを隠すプレウォーム閾値。

## 3. 用語と識別子

| 用語 | 意味 | 現実装/推奨 |
| --- | --- | --- |
| `DungeonId` | クエスト、入口、報酬で参照する論理ダンジョン識別子。例: `AncientCave`。 | 推奨。現行のゾーン選択 API には未導入。 |
| `ZoneName` | ZoneServer 登録時の論理ゾーン名。ダンジョンの全チャンネルで同一名を使う。例: `Dungeon_AncientCave`。 | 現実装で使用。 |
| `ZoneManagerId` | ZoneManager が返す、起動中のゾーン実体を表す一意な ID。ダンジョンチャンネルの実体識別子として使用する。 | 現実装で使用。 |
| チャンネル | 同一 `ZoneName` で登録された 1 台の ZoneServer と、そのサーバー上のダンジョン空間。 | 設計上の呼称。 |
| `PreferredZoneManagerId` | パーティ合流先として指定するチャンネル実体 ID。 | 推奨する API 拡張。現行 `GetZoneRequest` には未導入。 |
| `AdmissionSubjectKey` | 同じ入場主体の同時・再要求を同じ allocation へ収束させる冪等キー。パーティは `party:{partyId}:{DungeonId}`、ソロは `session:{sessionId}:{DungeonId}` とする。 | 推奨する設計。現行は未導入。 |
| `AdmissionAllocationToken` | 入場主体と席をチャンネルに結び付ける割当トークン。主体種別は `party` または `solo`。パーティは初回に全対象メンバー分、ソロは初回に 1 席を確保し、どちらも同じ状態機械で claim、commit、release する。 | 推奨する設計。現行は未導入。 |
| allocation 予約 | `AdmissionAllocationToken` ごとに確保した未占有席。 | 推奨する設計。 |
| セッション予約 | ZoneManager が候補選択直後に加える短時間の予約。 | 現実装で 1 セッション単位。 |
| `zoneIntId` | ZoneServer の 0〜255 の整数 ID。合成エンティティ ID の上位 8 bit および Gateway の整数ゾーン ID に使う。 | 現実装で使用。チャンネルごとに一意必須。 |

`Dungeon_01`、`Dungeon_02`を別々の `ZoneName` として扱う方法は採用しない。入口が `Dungeon_01` を要求すると、現行の完全一致フィルタでは `Dungeon_02` を候補にできないためである（[IZoneRegistryStore.cs](../backend/gateway/ZoneManagerServer/IZoneRegistryStore.cs#L99)）。チャンネルの区別は `ZoneManagerId` で行い、全チャンネルを同じ `ZoneName` に登録する。

```text
DungeonId: AncientCave                 （論理 ID。将来導入）
ZoneName: Dungeon_AncientCave          （全チャンネル共通）
  ├─ ZoneManagerId: 8d…  = channel 1
  ├─ ZoneManagerId: 21…  = channel 2
  └─ ZoneManagerId: 9a…  = channel 3
```

## 4. 現在のゾーン遷移と「自動選択」

### 4.1 現在の遷移フロー

1. `ZoneBoundaryTrigger` の Inspector に設定した `targetZoneName` を遷移先として使う。
2. プレイヤーが境界へ入ると、同じ `targetZoneName` でプレウォームを要求する（[ZoneBoundaryTrigger.cs](../unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L215)）。
3. 指定方向へ境界を抜けると、出口位置と現在速度を添えて本転送を要求する（[ZoneBoundaryTrigger.cs](../unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L361)）。
4. Gateway は `TargetZoneName` を `PreferredZoneName` として `GetZone` に渡す（[GatewayServer.cs](../backend/gateway/GatewayServer/GatewayServer.cs#L3399)、[GatewayServer.cs](../backend/gateway/GatewayServer/GatewayServer.cs#L3660)）。
5. ZoneManager は稼働中・drain 外・除外外・同名の候補から、`PlayerCount + reservation` が最少の 1 台を選び、セッション単位の予約を登録する（[IZoneRegistryStore.cs](../backend/gateway/ZoneManagerServer/IZoneRegistryStore.cs#L75)）。
6. Gateway は選ばれたゾーンへ、受け取ったスポーン位置と速度を渡してハンドオフする（[GatewayServer.cs](../backend/gateway/GatewayServer/GatewayServer.cs#L3846)）。

同名のチャンネルを複数起動する場合も、各 ZoneServer の `zoneIntId` は **0〜255 の範囲でチャンネルごとに一意**でなければならない。`GatewayConnector` は `-zoneIntId`、`ZONE_INT_ID`、シリアライズ値の順に解決してこの値を使用する（[GatewayConnector.cs](../unity/Assets/_Server/Scripts/GatewayConnector.cs#L371)）。重複すると合成エンティティ ID と Gateway の整数ゾーン ID 辞書が衝突する。起動設定では各チャンネルに一意な `-zoneIntId` または `ZONE_INT_ID` を与える。

### 4.2 「自動選択」の 3 分類

| 分類 | 現在 | 内容 |
| --- | --- | --- |
| 空間ベースの自動ゾーン選択 | なし | XYZ、地形、Y 高度から所属ゾーンを計算する仕組みはない。境界が持つ `targetZoneName` が移動先を決める。 |
| 同名ゾーン間の負荷分散 | あり | `PreferredZoneName` に完全一致する稼働中ゾーンから、実効人数最少の 1 台を選ぶ。 |
| パーティ合流・定員・自動チャンネル増設 | なし | パーティ ID、合流先の `ZoneManagerId`、定員、起動制御は選択要求に含まれない。 |

現行の `GetZoneRequest` は `preferred_zone_name` と `excluded_zone_name` だけを持つ（[gateway.proto](../backend/Protos/ZoneManager/gateway.proto#L27)）。したがって、同名のチャンネルを複数登録すれば既存の負荷分散は利用できる一方、パーティ合流や定員判定には API と選択ロジックの拡張が必要である。

## 5. 空間配置と Y 座標

### 5.1 現実装の座標仕様

2026-09-21 に [ゾーンごとのローカル座標](zone-local-coordinates_20260921.md) を追加した。原点を設定したゾーンでは、転送時の位置 XYZ は移動先のローカル座標へ変換し、速度 XYZ は保持する。既存の Dungeon_AncientCave と Grassland のシーンは原点 0 の設定を維持する。以下の通路配置は編集時の共通座標を指す。

- `ZoneBoundaryTrigger` は X/Y/Z を含む 3 次元の Box として境界内を判定する（[ZoneBoundaryTrigger.cs](../unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L280)）。
- Gateway は遷移要求の位置 XYZ に送信元と移動先の原点差を適用し、速度 XYZ はそのまま渡す（[GatewayServer.cs](../backend/gateway/GatewayServer/GatewayServer.cs#L3846)）。移動先の `GatewayConnector` は XYZ と速度 XYZ を復元する（[GatewayConnector.cs](../unity/Assets/_Server/Scripts/GatewayConnector.cs#L591)）。
- サーバー同期とクライアント補間も Y を含む位置・速度を扱う（[ServerMovementSystem.cs](../unity/Assets/_Server/Scripts/System/ServerMovementSystem.cs#L298)、[ClientMovementSystem.cs](../unity/Assets/_Client/Scripts/System/ClientMovementSystem.cs#L104)）。
- `PlayerMovement` はジャンプ・重力と、上下方向の衝突時の速度補正で Y を使用する（[PlayerMovement.cs](../unity/Assets/_Shared/Scripts/Player/PlayerMovement.cs#L372)、[PlayerMovement.cs](../unity/Assets/_Shared/Scripts/Player/PlayerMovement.cs#L393)、[PlayerMovement.cs](../unity/Assets/_Shared/Scripts/Player/PlayerMovement.cs#L451)）。
- 落下復帰の既定閾値は `fallThresholdY = -20` であり、下回るとゾーンのスポーン地点へ復帰する（[PlayerFallRecovery.cs](../unity/Assets/_Shared/Scripts/Player/PlayerFallRecovery.cs#L8)、[ServerMovementSystem.cs](../unity/Assets/_Server/Scripts/System/ServerMovementSystem.cs#L327)）。`PlayerSpawnPoint` の位置と `FallThresholdY` は、Editor 実行時には `Awake` で `ServerMovementSystem` へ焼き込まれ（[ServerMovementSystem.cs](../unity/Assets/_Server/Scripts/System/ServerMovementSystem.cs#L76)）、ビルド時には `SpawnPointBuildProcessor` が `BakeSpawnPointForBuild` を呼び出して焼き込む（[SpawnPointBuildProcessor.cs](../unity/Assets/Editor/Build/SpawnPointBuildProcessor.cs#L22)、[ServerMovementSystem.cs](../unity/Assets/_Server/Scripts/System/ServerMovementSystem.cs#L154)）。

### 5.2 配置の推奨

ダンジョンサーバーは別プロセスでシミュレーションされるため、地上と同じ XZ、別 Y にコンテンツを置いても、サーバー間の物理・戦闘干渉は発生しない。プレイヤーが境界の前後で到達できる通路・床・コライダーは、編集時の共通座標で整合させる。非ゼロ原点を設定した場合、実行時にはそれぞれのゾーン原点を引いた位置になる。プレイヤー転送そのものに、境界前後で一致する NavMesh は必要ない。NPC または `NavMeshAgent` を境界越しに転送する将来仕様では NavMesh の連続性も必要になるが、当面は NPC 越境を禁止する。

最初は、洞窟入口から短い遷移通路を設け、地上ゾーンとダンジョンゾーンの両方に境界周辺の通路を同じ座標で配置する。遠い地下や上空に本体を配置する場合は、次のいずれかを選ぶ。

- 同一 XYZ に到達通路をつなぎ、ダンジョン本体へ連続した通路を伸ばす。
- 将来のポータル座標変換を実装し、`targetZoneName` に加えて移動先スポーン座標を明示する。

地下に配置する場合は、ダンジョンシーンの `fallThresholdY` とスポーン位置を必ず確認する。例えば本体が Y=-100 なら、既定値 -20 のままでは到達前に復帰するため、スポーン地点より低い適切な閾値に調整する。

### 5.3 Y に関する性能・ゲーム性の注意

- `SpatialGrid` のセル分割は XZ のみであり、上下階を同じ XZ に重ねると候補抽出数が増える（[SpatialGrid.cs](../unity/Assets/_Server/Scripts/System/SpatialGrid.cs#L33)）。ただしプレイヤー可視の最終距離判定は XYZ の二乗距離で行う（[GatewayConnector.cs](../unity/Assets/_Server/Scripts/GatewayConnector.cs#L1900)）。
- 近接攻撃の範囲判定はオフセットの Y を 0 にして水平距離で判定する（[ServerCombatSystem.cs](../unity/Assets/_Server/Scripts/System/ServerCombatSystem.cs#L305)）。同一ゾーン内で複数階を真上に重ねる場合、床越しの反応・攻撃を防ぐため、Y 差または遮蔽を考慮した戦闘・AI 判定を追加する。

## 6. 段階的な実装方針

### フェーズ 1: 空間と遷移の疎通

目的は、単一の `Dungeon_AncientCave` チャンネルへ画面停止なく往復できることを確認することである。

- 地上の山肌に洞窟入口と通路を配置し、通路に `ZoneBoundaryTrigger` を置く。
- ダンジョン側に同名 `ZoneName` の ZoneServer と、境界付近で整合する通路、床、コライダーを置く。ダンジョン内 NPC 用の NavMesh はコンテンツ内部で構築するが、当面、境界をまたぐ NavMesh 連続性は要求しない。
- 洞窟へ向かう方向と地上へ戻る方向に、往復用トリガーを配置する。
- 転送失敗時は移動元に留まり、死亡・ログアウト・スタック時の帰還地点を明示して確認する。
- NPC は当面ゾーン境界を越えない。`ZoneBoundaryTrigger` に NPC 転送を無効化する設定を追加するか、NPC が境界へ到達しない配置・NavMesh・レイヤー/経路制御を行う。ゴースト中継もダンジョンと他ゾーンを**完全隔離**する。

#### フェーズ 1 実装（2026-09-10）

初期チャンネルは `Dungeon_AncientCave`、`zoneIntId = 6`、待受ポート `10006` とする。`zoneIntId` はこの初期チャンネルの予約値であり、同時起動する将来のチャンネルには重複しない 0〜255 の値を割り当てる。

入口座標はクライアント Grassland の `Terrain` を Unity API で測定して決める。Terrain の左下から X を 75%、Z を 25% 進めた地点を入口にしており、現在の Terrain では次の座標になる。地形または Terrain サイズを変更した場合も、再生成時に同じ比率で測定し直すため、数値を手編集しない。

| 用途 | ワールド座標 / 寸法 |
| --- | --- |
| 洞窟入口床の基準点 | `(62.50, 24.60, -62.50)` |
| 往路・復路境界中心 | `(62.50, 26.60, -58.50)`、`BoxCollider.size = (8, 4, 2)` |
| 通路床中心 | `(62.50, 24.85, -44.50)` |
| 部屋床中心 | `(62.50, 24.85, -20.50)` |
| ダンジョン安全スポーン | `(62.50, 25.85, -23.50)` |
| 落下復帰閾値 | `Y = 4.60`（入口地面 Y - 20） |

クライアント Grassland には `DungeonPhaseOneClient` 配下に入口・通路・部屋のプレースホルダーと物理コライダーを常駐させる。Grassland サーバーには `DungeonPhaseOneGrasslandBoundary/ToDungeonAncientCave` を、ダンジョンサーバーには同一座標・同一寸法の `DungeonPhaseOneDungeonBoundary/ToGrassland` を生成する。両方の `ZoneBoundaryTrigger.allowNpcTransfer` は `false` とし、NPC は収集、既存追跡、転送、再試行のすべてを行わない。既存の `Zone_2` 境界は生成対象外であり、保持する。

`DungeonPhaseOneClient` の 10 個の `BoxCollider`（`EntranceFloor`、`EntranceHeader`、`EntranceLeft`、`EntranceRight`、`CorridorFloor`、`CorridorLeftWall`、`CorridorRightWall`、`RoomFloor`、`RoomLeftWall`、`RoomRightWall`）は、Grassland サーバーの `DungeonPhaseOneGrasslandPhysics` とダンジョン出力の `DungeonPhaseOneClient` に複製する。3 シーン間で各形状の名前・ワールド座標・`bounds.size` は完全一致させる。第1部屋の奥はフェーズ3の接続路へ開放し、非 trigger の背面壁を置かない。クライアント側だけが Renderer を持ち、サーバー側は床・壁の物理として保持するため、転送失敗時にも地上側で進行可能な床を失わない。プレイヤーには NavMesh の境界連続性を要求しない。当面は NPC 越境を禁止し、ダンジョン内部の NPC/NavMeshAgent だけを個別に構築する。

復帰仕様は次のとおりとする。

- ハンドオフが完了しない場合は、移動元ゾーンのプレイヤー状態を維持し、移動先へは出現しない。
- ダンジョン内の死亡時は Gateway の `playerRespawnPosition` に設定した安全スポーンへ復帰する。
- `Y < 4.60` の落下時は `PlayerSpawnPoint` から焼き込んだ安全スポーンへ復帰する。
- 汎用的なスタック解除とログアウト後の強制地上復帰はフェーズ 1 では追加しない。現行の接続・永続化復帰に従い、物理的な落下だけを自動復帰対象とする。

再生成は Unity のメニュー **Tools > Scenes > Configure Dungeon Phase 1**、または次のバッチ入口で行う。

```powershell
& 'C:\Program Files\Unity\Hub\Editor\6000.3.16f1\Editor\Unity.exe' `
  -batchmode -quit -projectPath 'P:\UnityProjects\SeamlessMMO\unity' `
  -executeMethod Seamless.EditorTools.DungeonPhaseOneConfigurator.ConfigureFromBatch `
  -allowDungeonPhaseOneOverwrite
```

初回生成は確認なしで実行できる。既存の `Dungeon_AncientCave` シーンをバッチで上書きするには、上記の `-allowDungeonPhaseOneOverwrite` が必須である。メニュー実行では確認ダイアログを表示する。この処理はクライアント Grassland、Grassland サーバー、`Dungeon_AncientCave` サーバーシーンを再生成し、ローカルの `SeamlessBuildSettings.json` の server list にダンジョンを有効状態で追加する。JSON が存在しない、または client/server scene list が空の場合は既存 BuildScript と同様に各 Scenes 配下を列挙してから追加するため、ダンジョンだけのビルド設定にはならない。既存の選択がある場合はそれを保ち、ダンジョンだけを追加・有効化する。同 JSON はローカル生成設定として ignore されているため、新しい環境ではビルド前に configurator を実行する。検証では Grassland (`Zone_Default`, port 10000) とダンジョン (`Dungeon_AncientCave`, port 10006, `-zoneIntId 6` または `ZONE_INT_ID=6`) を同時起動し、往復通過、落下復帰、NPC 非転送、`Zone_2` 境界の存続を確認する。Unity 実クライアントの画面継続表示は、この手順での手動受入確認とする。

`ZoneAdjacency` は、隣接関係が未登録のゾーンについて互換性のため全ゾーンへのゴースト中継を許可する（[ZoneAdjacency.cs](../backend/gateway/GatewayServer/ZoneAdjacency.cs#L71)）。したがって既存の `RegisterPair` だけでは「隣接先なし」のダンジョンを登録できず、完全隔離には不十分である。フェーズ1では空の隣接集合を明示登録する [RegisterIsolatedZone](../backend/gateway/GatewayServer/ZoneAdjacency.cs#L35) を追加し、`Dungeon_AncientCave` が送信元・送信先のどちらでも中継を拒否する（[ZoneAdjacency.cs](../backend/gateway/GatewayServer/ZoneAdjacency.cs#L63)）。当面は NPC 越境も禁止するため、入口シームだけを共有する設計にはせず、完全隔離を採用する。

### フェーズ 2: 定員ルーティングとパーティ合流

目的は、同一ダンジョンの複数チャンネルに新規入場者を分散しつつ、パーティを同じチャンネルに集めることである。

#### 実装済み（2026-09-10）

`DungeonId = AncientCave` / `ZoneName = Dungeon_AncientCave` に限り、通常の `GetZone` とは別の `AcquireDungeonAdmission`、`ClaimDungeonAdmission`、`CommitDungeonAdmission`、`ReleaseDungeonAdmission`、`ReleaseDungeonAdmissionMember` RPC を使う。admission RPC は Gateway と ZoneManager が共有する環境変数トークンを固定時間比較し、未設定・不一致では fail-closed とする。legacy `GetZone` がダンジョン実体を選んだ場合は応答を `Found = false` にし、作成済みの通常予約も解放するため、token を迂回した入場はできない。

Gateway は入場時の `PartyService` と presence から、ソロなら `session:{sessionId}:AncientCave`、パーティなら `party:{partyId}:AncientCave` を構成する。online snapshot の各 `userId` と `sessionId` の組を最初の seat list として凍結し、claim/commit/release はその組と owner fence/sequence の両方が一致した member に限る。すでに同ダンジョンにいるメンバーの `ZoneManagerId` を preferred 実体として渡す。preferred が 20 席に収まらなければ別チャンネルへ分裂させず `Found = false` とし、移動元ゾーンを維持する。

Admission は Redis Lua または InMemory の単一原子境界で、`Reserved → Claimed → Committed → Absorbed → Released/Expired` を管理する。初回だけパーティ全席またはソロ1席を確保し、同じ subject の再要求は token・`ZoneManagerId`・owner/sequence を返す。claim は追加席を作らず、claim/commit は 30 秒の admission lease を更新する。選択式は `PlayerCount + 他 token の HeldSeats + 今回席数 <= 20` とする。commit 済み席は transfer-ready 後にだけ commit し、ZoneServer が単調 heartbeat snapshot に本参加中の session ID を含めた時点で、その session の席だけを `Absorbed` にして HeldSeats から除く。人数差分を allocation ごとに帰属させないため、別パーティの参加を誤って複数の予約へ充当しない。同じ heartbeat に複数のパーティメンバーが含まれる場合は各 member を一度だけ吸収する。Released/Absorbed member は吸収計算でも席へ戻さず、Absorbed member の退出が別 member の未使用席を減らすこともない。session ID 集合を送れない旧 heartbeat は安全側で席を保持する。明示 release、TTL、zone generation 失効のいずれでも subject に 30 秒の tombstone を残すため、遅延した旧 acquire/transition は復活できない。ソロは allocation 全体を、パーティは本人 member をキャンセル・切断・退場・late response・転送失敗時に解放し、全 member が Released になれば party allocation も削除する。Gateway は遅延応答の subject と最新 dungeon query の subject が同じ場合だけ共有 token を保護し、party/solo の主体が変わった旧応答は解放する。

プレウォームも最初の acquire を通る。本転送は同じ subject の token を claim し、同じ `ZoneManagerId` を返すため、同名チャンネル間で prewarm と handoff が分離しない。自動プロセス増設は対象外であり、候補が全満員なら入場を拒否する。

#### 旧通常 `GetZone`（非ダンジョン）の挙動

これはダンジョン専用 admission ではなく、通常ゾーン用の legacy `GetZone` 経路の挙動である。同一 `ZoneName` の ZoneServer を複数登録すると、選択は `PlayerCount + reservation` が最少のチャンネルを選ぶ。予約はセッション単位であり、通常経路には上限値がない（[IZoneRegistryStore.cs](../backend/gateway/ZoneManagerServer/IZoneRegistryStore.cs#L97)）。ダンジョンはこの経路から除外されるため、すべてのダンジョン候補が 20 人以上でも最少候補を返すことはない。

プレイヤーの `GetZone` 経路は、ZoneManager が返す実体の ID・IP・ポートで接続するため、同名の複数チャンネルを正しく選択できる。一方、Gateway の `ZonesByName` は名前から 1 件だけを保持する辞書である（[GatewayServer.cs](../backend/gateway/GatewayServer/GatewayServer.cs#L194)）。NPC の名前指定転送はこの単値辞書を使うため、同名チャンネルでは任意の 1 チャンネルを選び得る（[GatewayServer.cs](../backend/gateway/GatewayServer/GatewayServer.cs#L3435)）。当面の NPC 越境禁止はこの制約も理由であり、将来 NPC 越境を導入する場合は送信先 `ZoneManagerId` を明示する実体指定経路が必要である。

#### 推奨する拡張

1. Gateway が遷移要求のユーザーについて主体種別（`party` / `solo`）を解決し、`AdmissionSubjectKey` を構成する。パーティでは、同じ `DungeonId` にいるメンバーの `ZoneManagerId` と入場対象メンバーも解決する。
2. Redis 等の共有ストアで `AdmissionSubjectKey` を原子的に get-or-create する。未作成ならパーティ・ソロ共通の `AdmissionAllocationToken` を発行する。作成済みなら、同じ主体からの同時要求・再要求には既存の `AdmissionAllocationToken` と結び付いた `ZoneManagerId` を返す。これにより入場要求を冪等にし、同一主体が別チャンネルへ分裂することを防ぐ。
3. 新規 token の初回 allocation では、パーティは対象メンバー数ぶん、ソロは 1 席をチャンネルへ一括確保する。この原子操作の上限式は **現在占有 + 他 `AdmissionAllocationToken` の allocation 予約 + 今回追加席 <= 20** とする。
4. パーティですでにチャンネルにいるメンバーがいれば、その `ZoneManagerId` を `PreferredZoneManagerId` として最優先候補にする。初回割当では、同じ `ZoneName` の候補から上限内かつ実効人数最少のチャンネルを選ぶ。
5. パーティの後続メンバーとソロの入場者は、新しい席を追加予約せず、それぞれの `AdmissionAllocationToken` の未 claim 席を 1 席だけ claim して、トークンに結び付いた `ZoneManagerId` へ遷移する。
6. 本転送がコミットされたら、claim 済みの予約席をそのセッションの占有へ変換する。失敗、キャンセル、TTL 到達、または入場主体の離脱時は未 claim 席と未コミット claim を解放する。
7. ZoneServer は 5 秒間隔の heartbeat で、プレウォーム中を除く `PlayerCount` と同一 snapshot の session ID 集合を報告する（[ZoneManagerRegistrar.cs](../unity/Assets/_Server/Scripts/ZoneManagerRegistrar.cs)、[GatewayConnector.cs](../unity/Assets/_Server/Scripts/GatewayConnector.cs)）。コミット済み席は対象 session ID が heartbeat に現れるまで保持し、現れた member だけを占有へ変換する。旧クライアントが session ID 集合を送らない場合は席を保持する。TTL と release はこのコミット状態を区別して実装する。
8. 候補がない場合は満員として返し、初期段階では入場不可または待機 UI を表示する。

この設計では、各遷移で座席数を加算する方式を採用しない。パーティの全員分またはソロの 1 席は最初の `AdmissionAllocationToken` に一度だけ属するため、後続メンバーやソロの転送順にかかわらず二重加算を防げる。

#### プレウォーム再利用の留意点

現在のプレウォーム再利用は、`targetZoneName` と `PrewarmZoneName` が一致すると `PrewarmZonePeer` に保持済みの peer へ本転送する（[GatewayServer.cs](../backend/gateway/GatewayServer/GatewayServer.cs#L3376)）。`CompletePrewarm` は選択済みの peer、整数ゾーン ID、ゾーン名をセッションへ保存するため（[GatewayServer.cs](../backend/gateway/GatewayServer/GatewayServer.cs#L3973)）、同一 `ZoneName` の複数チャンネルでも現状の再利用は同じ実体 peer を保証する。

必要な拡張は、`PreferredZoneManagerId` を**最初のプレウォーム選択**に反映して、パーティ合流先を選べるようにすることである。任意の強化として `ZoneManagerId` をセッションに明示保持し、再利用時に peer と実体 ID の一致を検証する。`AdmissionAllocationToken` の claim、成功、キャンセル、タイムアウトの全経路で、席の状態遷移と release を確認する。

### フェーズ 3: ダンジョン内コンテンツ

チャンネル共有型のダンジョンとして、次の構成を基本案とする。

- 入口の安全地帯
- 狭い通路と、複数パーティが部屋単位で棲み分けやすい広い戦闘部屋
- 部屋ごとの敵グループと、戦闘後の短い回復・移動区間
- 合流部を経た最奥ボス
- 地上へ戻る脱出ゲート

最奥ボスはパーティ専有ではなくチャンネル共有とする。他パーティを含め、ボス最大 HP の 1% 以上の実ダメージを与え、撃破時に生存し、同じ zone incarnation のボス部屋にいるプレイヤーだけが個人チェスト資格を得る。要求ダメージではなく残 HP で丸めた実ダメージを `userId + sessionId` 単位で集計し、スポーン世代が変わるたびに寄与を初期化する。共有ボスは既存の killer-only 撃破報酬を抑止し、資格者全員の個人報酬と二重付与しない。

#### フェーズ 3 実装（2026-09-10）

- 単層の XZ 配置で、入口安全地帯、狭い接続路、広い敵部屋 2 室、最奥ボス部屋を生成する。上下階を同じ XZ に重ねないため、現行の XZ 空間分割や水平近接攻撃による床越し干渉を発生させない。
- 通常部屋は既存 `EnemySpawner` を各 3 体、ボス部屋は Guardian を 1 体配置する。ボスも既存のスポーナーによる再出現を使い、`EnemySpawned` の単調世代で encounter を区別する。初回 spawn が早くても ZoneManager 登録 ID が確定するまで encounter を開始せず、ローカル整数 ID へのフォールバックは使わない。
- クライアントは操作対象（個人宝箱／脱出ゲート）だけを Gateway へ送る。Gateway が認証済み `sessionId` を付け、現在の権威 Zone にだけ中継する。Zone は session から user/entity/権威位置を逆引きし、クライアント指定の EntityId や報酬内容を信頼しない。
- 個人宝箱は同一 zone incarnation、同一ボス部屋、3D 距離、現在の user/session 組の寄与資格を Zone で再検証する。再接続後の session は旧 session の寄与を継承しない。Zone から Gateway へは固定 `rewardId = ancient_cave_boss_chest` と encounter ID だけを通知し、Gateway の固定カタログが `guardian_core x1` と経験値 125 を決める。
- チェスト資格と受取レシートは `PlayerProgressSnapshot.DungeonRewards` に含め、既存の CAS 保存と同じトランザクションでインベントリ・経験値と保存する。receipt はユーザー単位で最大 128 件とし、同一 encounter/reward の並行・再要求は 1 回しか付与しない。満杯時は資格を消費しない。撃破時の資格通知が一時的な保存失敗で rollback されても、資格を満たす本人が宝箱を再操作した際に Zone が entitlement を冪等に再提示してから claim するため回復できる。
- 脱出ゲートはボス撃破後、同一 zone incarnation・生存・3D 距離を Zone で検証し、既存 `RequestZoneTransfer(..., "Zone_Default")` で地上へ戻す。フェーズ 1 の緊急復路境界も残す。
- クライアント表示用の部屋・宝箱・ゲートと、サーバー用の物理・room volume・spawner/controller は `DungeonPhaseOneConfigurator` が再現可能に生成する。

## 7. 満員時と将来の自動増設

フェーズ 2 の初期運用では、ダンジョンチャンネルを 2～3 台事前起動する。各 ZoneServer には 0〜255 内で重複しない `zoneIntId` を、`-zoneIntId` または `ZONE_INT_ID` で設定する。20 人未満のチャンネルを選択し、全チャンネルが満員なら新規入場を受け付けない。満員時に初めてサーバーを起動すると、起動待ちがシームレス遷移を損なうためである。

将来は、20 人到達より前に次チャンネルをプレウォームし、Allocator/Controller が新しい ZoneServer を起動・登録した後に選択候補へ加える。自動増設は ZoneManager 単体の責務ではなく、オーケストレーション基盤と連携して実装する。

## 8. 受け入れ条件

### フェーズ 1

- 地上から洞窟境界を正方向に通過すると、指定ダンジョンへプレウォーム後にハンドオフできる。
- ダンジョンから地上へ同様に戻れる。
- 遷移先の位置、Y、速度、通路・床・コライダーが有効であり、転送直後に落下・即時逆転送・スタックしない。NPC 越境を将来許可する場合に限り、境界前後の NavMesh/`NavMeshAgent` 連続性も検証する。
- 転送失敗、死亡、ログアウト、スタック時の復帰が定義どおりに動く。
- ダンジョンのゴーストと NPC が他ゾーンへ中継されず、明示された完全隔離トポロジーに従う。
- 各チャンネルの `zoneIntId` が 0〜255 内で一意であり、`-zoneIntId` / `ZONE_INT_ID` の設定値が起動後に反映される。

### フェーズ 2

- 同一 `ZoneName` で登録された複数チャンネルから、20 人の上限内に収まる候補だけが選ばれる。
- 初回の `AdmissionAllocationToken` 発行では、現在占有 + 他 allocation 予約 + 今回追加席が 20 を超えない。パーティとソロのどちらも同じ上限式を通る。
- パーティ後続メンバーとソロが同じ `AdmissionAllocationToken` の席を claim しても、追加の allocation 予約が作られない。
- 同じ `AdmissionSubjectKey` の同時要求・再要求は、原子的 get-or-create により同じ `AdmissionAllocationToken` と `ZoneManagerId` を返し、別チャンネルへ分裂しない。
- 転送コミットと heartbeat の反映の間に、予約解放による過少計上窓が生じない。TTL、キャンセル、失敗、離脱で未使用席だけが解放される。
- 同じ論理ダンジョンにいるパーティメンバーの `ZoneManagerId` が優先される。
- 合流先が満員なら、仕様で定めた代替チャンネル、待機、または失敗のいずれかを一貫して返す。
- プレウォームと本転送で同じ `ZoneManagerId` を利用し、キャンセル・タイムアウト・失敗後の予約が残らない。

### フェーズ 3

- 敵集団、ボス、宝箱、脱出ゲートが各チャンネルで独立して動作する。
- 個人報酬・宝箱取得状態が他プレイヤーによって消費されない。
- 同一ゾーン内の上下階で戦闘・AI が床越しに不正反応しない。

## 9. テスト観点

| 区分 | 確認内容 |
| --- | --- |
| 遷移 | 正逆両方向、低速通過、境界内で引き返し、プレウォーム中断、接続失敗、再接続。 |
| 座標 | X/Y/Z と速度 XYZ の継承、地下配置時の落下復帰閾値、プレイヤー用の通路・床・コライダーの整合。NPC 越境を将来許可する場合だけ境界前後の NavMesh 連続性。 |
| ルーティング | 空き候補、1 台のみ、同数候補、drain、除外 ID、20 人到達、全満員。 |
| 競合 | 同時ソロ入場、同時フルパーティ入場、同じ `AdmissionSubjectKey` の同時・再要求が同一 token / チャンネルへ収束すること、`AdmissionAllocationToken` の二重 claim、TTL、キャンセル、転送タイムアウト。 |
| 入場主体 | パーティの初回一括席確保・後続 claim・既存メンバー合流と、ソロ 1 席の allocation/claim/commit/release が同じ状態機械で動くこと。 |
| heartbeat 整合 | プレウォーム除外、コミット直後、heartbeat 前後、TTL/release による過少計上・二重計上がないこと。 |
| チャンネル ID | `zoneIntId` の 0〜255 境界、Gateway のゾーン登録時における重複拒否と明確なエラー、`-zoneIntId` と `ZONE_INT_ID` の優先順、同名複数チャンネルでのエンティティ ID 衝突がないこと。 |
| ゴーストと戦闘 | ダンジョンと地上の完全隔離トポロジー、NPC 越境禁止、上下階の Interest Management、水平距離のみの近接判定。 |
| コンテンツ | 敵部屋の独立性、共有ボスの参加・報酬、個人宝箱、脱出後の状態。 |

## 10. 実装対象候補

| 対象 | 変更内容 |
| --- | --- |
| [ZoneBoundaryTrigger.cs](../unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L18) | 洞窟入口・出口で使うトリガー設定。`allowNpcTransfer = false` 時は NPC の収集・追跡・転送・再試行を抑止する。配置・NavMesh・レイヤー/経路制御でも NPC を境界へ到達させない。 |
| [GatewayConnector.cs](../unity/Assets/_Server/Scripts/GatewayConnector.cs) | 転送要求への論理ダンジョン・`AdmissionAllocationToken` 情報の受け渡し、チャンネル固有 `zoneIntId` の設定。 |
| [GatewayServer.cs](../backend/gateway/GatewayServer/GatewayServer.cs) | パーティ presence の解決、合流先 ID の指定、プレウォーム実体 ID の検証、`AdmissionSubjectKey` の原子的 get-or-create と `AdmissionAllocationToken` の claim/commit/release、`zoneIntId` 重複登録の拒否と明確なエラー。 |
| [gateway.proto](../backend/Protos/ZoneManager/gateway.proto) | `GetZoneRequest` へ `DungeonId`、`PreferredZoneManagerId`、`AdmissionAllocationToken` 等を追加。 |
| [IZoneRegistryStore.cs](../backend/gateway/ZoneManagerServer/IZoneRegistryStore.cs) | 上限 20、`AdmissionAllocationToken` ごとの一括 allocation、claim、commit、TTL/release、実体 ID 優先を原子的に実装。 |
| [PartyService.cs](../backend/gateway/GatewayServer/PartyService.cs) | 既存のパーティ人数・所属情報を、入場人数と合流先解決に利用。 |
| [ZoneAdjacency.cs](../backend/gateway/GatewayServer/ZoneAdjacency.cs#L35) | `RegisterIsolatedZone` で `Dungeon_AncientCave` を双方向に完全隔離する。既存の unknown fallback はダンジョン以外に維持する。 |
| [DungeonPhaseOneConfigurator.cs](../unity/Assets/Editor/Scenes/DungeonPhaseOneConfigurator.cs#L14) | Terrain API の測定値から、クライアント用プレースホルダー、往復境界、安全スポーン、ダンジョンサーバーシーン、ローカルビルド設定を再現可能に生成する。 |
| ZoneServer シーンと設定 | 地上・ダンジョンの通路、床、コライダー、ダンジョン内 NPC 用 NavMesh、SpawnPoint、`fallThresholdY`、敵・ボス・宝箱を配置する。NPC が境界へ到達しない経路・レイヤーを設定する。 |

## 11. 実装順

1. 単一チャンネルで地上・ダンジョン間の往復ハンドオフを完成させる。
2. プレイヤーの座標、通路・床・コライダー、落下復帰、失敗時復帰、ゴースト隣接、NPC 越境禁止を検証する。
3. `DungeonId` と `ZoneManagerId` を使うルーティング情報を API と Gateway に追加する。
4. 20 人の上限、`AdmissionAllocationToken` の一括 allocation、claim、commit、TTL/release をパーティ・ソロ共通で原子的に実装する。
5. パーティ合流と、最初のプレウォーム選択への実体 ID 指定を実装する。
6. 事前起動した複数チャンネルで、満員時を含む負荷分散試験を行う。
7. 敵部屋、共有ボス、個人宝箱、脱出ゲートを実装する。
8. 計測値に基づき、チャンネルの事前増設と自動スケールを設計・導入する。
