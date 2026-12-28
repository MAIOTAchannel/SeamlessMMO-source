# seamless-zone 実装設計

Unity 6000.3.21f1 の Dedicated Server を Linux C++20 の単一プロセスへ移す。互換の基準はこの checkout の C#、シーンのシリアライズ値、現在の Gateway と実クライアントである。物理と実行順についてはソースで決まる部分と実測で決める部分を区別する。

- [全133ファイル、行数、GatewayConnector の分割](SOURCE_MAP.md)
- [4グラフの遷移と23ファイルの内訳](BEHAVIOR.md)
- [設定・計測名の移植用索引](OPERATIONS.md)

## 1. プロセスと時刻

1. common の設定・ログ・停止通知を初期化。引数、環境、選択されたシーンの既定値を各 resolver の優先順位で合成する。整数ゾーン ID（設定は0–255にクランプ、登録は1–255、entity ID 上位8 bit）、論理名、ZoneManager が返す ZoneId、接続 peer、placement identity を別の型として保持する。
2. 不変のワールド一式を検証してロード。ServerZoneCoordinateOrigin（−10000）相当を先に適用しローカル座標のシーンを生成する。非ゼロ原点と baked NavMesh の組み合わせを検知して登録を止める既存ガードも残す。StarterTownCore の論理名は StarterTown、既定 ID は21、West/East/South は22/23/24。ファイル名から論理名を推定しない。
3. Server.Awake に対応し、通信キー、bounded ポリシー、イベントプロセッサ、キュー上限を構築して UDP を bind。GatewayConnector.Awake/Start に対応する peer ハンドラ、GuardianKillOutbox、remote admission/transfer 設定を初期化し、接続受付イベントの消費前に購読を完了。認証完了前の ch3 を拒否。outbox 利用意思があるのに初期化失敗した場合の remote join 拒否を残す。metrics listener の起動失敗と必須設定エラーを区別する。
4. AfterSceneLoad の生成処理（AgonesBridge、AdminWorldRuntime、ServerSkillCombatSystem、EnemyFieldDirector、NpcDirector、GhostEntitySystem、ServerCombatSystem）を各 bootstrap の既存インスタンス検査・条件付きで一回だけ実行。Addressables の非同期生成完了相当はフレーム境界で commit し、切断済み参加要求や失効済み転送には生成物を公開しない。
5. ZoneManagerRegistrar が zone.proto の Register を送り（登録 deadline 10 秒）、5秒周期を既定として未登録なら再試行、登録後は zone-id メタデータ付き UpdateStatus。再登録条件は返信と transport error を区別する。HTTP/1.1 unary は common::grpc_unary、I/O 完了は世代付きでゲームスレッドへ戻す。Agones は SDK ポートがある時だけ /health を2秒周期、ZoneId 発行後 /ready を成功まで2秒周期で再試行（registrar 不在の既存分岐も維持）。
6. 下表のループを繰り返す。ゲーム状態、peer と session の関連、物理シーン変更は単一所有者。ディスク flush と HTTP をゲームスレッドで待たない。バックグラウンド完了は受理元の lease・peer・世代を再確認して適用する。
7. SIGTERM または ZoneManager の /api/zones/{zoneId}/drain ポーリング（既定3秒）で ZoneDrainController を起動し、BeginDrain を一回だけ適用。固定周期で退避を進め、残人数0または60秒期限で BeginOutboxShutdown、PumpOutboxShutdown を最大5秒継続。承認済み quit で Agones /shutdown を送出、peer を無効化し pending join・transfer の取消、worker・ソケット・metrics を終了。再起動後の未確認イベントはジャーナルで回復する。

|フェーズ|C# 対応と C++ の順序案|
|---|---|
|フレーム開始|steady clock で実経過を測定。目標30 fps（Server.Awake）。TimeManager.asset の fixed 0.02秒、maximum delta 0.33333334秒。固定 accumulator を進め、各描画相当フレームで0回以上 Fixed を先行実行。移動の dt を一律 1/30 に丸めない。|
|Fixed 50 Hz|ZoneFrameSpanBegin → GatewayConnector.FixedUpdate: bounded metrics → remote outbox admission → respawn → vitals → guardian 再送 → drain → interval 到来時 interest → ZoneBoundaryTrigger 接触集合 → StarterTownZoneRouter → StarterTownEnemyOwnershipGuard → ZoneFrameSpanEnd。m_AutoSyncTransforms=0 における transform 同期と境界集合の採取位置は PlayerLoop トレースで固定。|
|Update 前半|span begin → EnemyBase（−100、戦闘登録）→ ServerMovementSystem（−1、保持入力と0.2秒 timeout）。EnemyFieldDirector（−2）は生成時の順序、NpcDirector（−1）は Late の配信に効く。|
|Update 同順位の候補順|Server.Update 内で poll_events → AI の agent tick → PlayerMovement.Update/SimulatePendingInput → EnemySpawner → ServerCombatSystem → ServerSkillCombatSystem → ProjectileMovement → ZoneDrainController → span end。poll で即時配信される入力を別スレッドで事前適用しない。コルーチン、非同期生成、登録完了の再開点も記録対象。|
|LateUpdate|span begin → ServerMovementSystem（落下復帰、全量位置、移動配信）→ NpcDirector（NPC位置）→ GhostEntitySystem（期限切れ、既定0.1秒配信）→ NetworkSendQueue（順に flush）→ span end。先行3者は−1、送信は既定0。|

DefaultExecutionOrder と各 .cs.meta を照合した。表の**同順位の相対順は設計候補**。Unity はソース上でこの全順序を保証していない。担当12が対象ビルドで固定/通常/遅延のフレーム番号、packet 到着/処理/flush、Agent.Tick、transform 可視化時点を採取し、順序により結果が変わる組を台帳化してループを確定する。時間表現は double の単調時計から Unity 相当の float へ各 API 境界で変換する。deltaTime/time は scaled frame delta/積算、fixedDeltaTime は設定ステップ、Fixed 内の time/unscaledTime は固定ステップの時計を使う。Update 内の unscaledTime はフレーム開始の実経過。永続記録の UTC ticks と lease 期限は別の注入時計。フレーム落ち、停止、時刻戻り時の各系列を別々に再生する。

## 2. 物理バックエンドの決定

第一候補は **PhysX SDK 5.8.0 の CPU scene queries**。sweep/overlap、mesh cooking、heightfield tessellation と face index を持ち、Unity が返した一件のヒットをクエリ単位で比較できる。Unity 組み込みの正確なパッチと cooking 実装は未確認。最初の Unity 記録に Physics.GetCurrentIntegrationInfo() の出力も添付し、公開4.1系と照合できるようにする。同系統であることは一致の証明にならない。Jolt は代替の shape cast/heightfield を提供するが、法線・初期接触・稜線選択を合わせる層がより大きい。自前のプリミティブ判定は容易でも、回転・非均一 scale、凹 mesh と terrain 継ぎ目を含む連続カプセル掃引が互換性上の負債になる。選定ゲートは後述の両 CPU のヒット/軌跡再生。合格しない場合は最初の分岐を分類し、Unity 内蔵版に近い SDK の同じケースを比較してから変更する。[NVIDIA の SDK 版対応表](https://github.com/NVIDIA-Omniverse/PhysX)・[5.8 scene queries](https://nvidia-omniverse.github.io/PhysX/physx/5.8.0/docs/SceneQueries.html)

依存追加は実装時の要決定事項。公式配布の5.8.0ソースとライセンス、リビジョン・SHA-256を固定し、dev.Dockerfile の独立 build stage に Python、CMake、make、対応する Linux コンパイラと SDK 生成用依存を入れる。固定候補は公式タグ 110.0-omni-and-physx-5.8.0、commit fc1018a3745664a1db2b95ce03fb5e91eb585f2e。上流の Linux 要件は CMake ≥3.16、Python ≥3.5、curl、glibc ≥2.31。x86 は Ubuntu 24.04/Clang 18、arm64 の記載済み試験環境は Ubuntu 20.04/GCC 9.4。SDK の build と配布先での C++ ABI/link を別に確認する。[固定版 Linux 手順](https://github.com/NVIDIA-Omniverse/PhysX/blob/fc1018a3745664a1db2b95ce03fb5e91eb585f2e/physx/documentation/platformreadme/linux/README_LINUX.md)physx ディレクトリで ./generate_projects.sh linux-clang-cpu-only（arm64 は linux-aarch64-gcc-cpu-only） → 生成された compiler ディレクトリで release build → include、Foundation/Common/Physics/Cooking 等の使用ライブラリと notices を開発イメージへコピー。CUDA/GPU は不要。zone 側は既存 g++14 でリンク。aarch64 は Linux 専用 preset のある系統で、ネイティブ arm64 build を別ジョブにし、固定版のプリセット・ABI・実機 replay の成功を必須とする。現行開発イメージでのビルド可否は未確認。[公式ビルド手順](https://github.com/NVIDIA-Omniverse/PhysX/blob/main/physx/README.md)・[NVIDIA の aarch64 preset の説明](https://github.com/NVIDIA-Omniverse/PhysX/discussions/136)

|Unity の実呼び出し|クエリ契約|
|---|---|
|PlayerMovement:167 Raycast|SnapToGroundCore が選んだ起点、下向き距離（参照床 Y 有無で異なる）。PxScene::raycast 最近傍 block。形状内部からの Unity ray は内部形状を候補から外し奥の有効候補を残す。|
|同:681 CheckCapsule|GetCapsulePoints の2端と半径 → PxCapsuleGeometry(radius, 端点間距離/2)、ローカル X 軸を端点軸へ回転して中点に配置。PxScene::overlap の any touch。軸長0は球として扱い、開始時めり込み検査を保持する。|
|同:703 CapsuleCast|同形状を PxScene::sweep、単位方向と原距離。最近傍の有効 block を採用。開始重なりを報告する SDK のため、hadInitialOverlap の形状を除いて別形状のヒットを探索。距離0を一律除外しない。初期重なりなしを仮定するフラグは使わない。|
|ProjectileMovement:150 SphereCastNonAlloc|球の sweep を複数ヒットで取得、既存バッファ上限と距離ソート、自己・owner 除外、寿命と先着処理を保存。|
|ZoneBoundaryTrigger:188 OverlapBoxNonAlloc|境界 box の中心、回転、半寸法を使用、Ignore trigger。原コードのバッファ拡張、前回との集合差、出口方向と session/entity 重複排除を再現。|

3つの移動クエリは自己 capsule のみ一時 disable に相当する shape prefilter を使う。子や他個体を一括除外しない。QueryTriggerInteraction.Ignore、対象 layer bit と serialized collisionMask（初期値は1/2/4/5を除外）、enabled/active を全呼出しに適用。m_DefaultContactOffset は0.01、m_AutoSyncTransforms=0。query の直前に全エンティティを毎回同期すると、同じフレームの別個体の移動が早く見える。Physics.SyncTransforms 相当の呼出しと固定ステップ境界だけで snapshot を更新する案を動く他個体で照合する。形状別 override を保存。controller skinWidth 0.03 とクエリ inflation、contactOffset は別物で、sweep に接触幅を加算しない。裏面フラグは m_QueriesHitBackfaces=0 に合わせ、負 scale の winding を検証。hit.distance・normal・point・face・shape ID を返す。等距離は SDK の探索順、mesh edge は面法線と掃引法線で分岐し得る。比較用に全候補を記録し、安易に固定 ID 優先に変えない。[SDK の初期重なりと法線](https://nvidia-omniverse.github.io/PhysX/physx/5.8.0/docs/GeometryQueries.html)

MeshCollider は sharedMesh の頂点・submesh の全三角形・convex・cookingOptions と変換を保存。凸は PxConvexMesh、凹は PxTriangleMesh。EnableMeshCleaning/WeldColocatedVertices/CookForFasterSimulation/UseFastMidphase を recipe に保存し、SDK の cleaning/welding/midphase 設定と面再番号表を固定。Unity の weld tolerance、凸包生成、BVH と面番号の完全対応は未確認。負/非均一 scale・shear は変換済み頂点で料理するケースを設け、同一 transform の二重適用を避ける。TerrainCollider は GetHeights の [z,x]、resolution、size、holes、姿勢を保存。格子間隔は size.x/(N−1)、size.z/(N−1)、高さは正規化値×size.y。PxHeightField の行列軸を Unity X/Z に明示的に写し、int16 の heightScale と量子化誤差を記録。各セルの tessFlag と穴材質を指定。非対称4隅を持つセルの両三角形・対角線・境界を ray/sweep で照合し、Unity の対角線規則と法線を確定する。サーバー移動から Terrain 高さ配列を直接サンプリングしない。

## 3. ワールドの配布契約

担当02が将来 unity/Assets/Editor/ZoneWorldExporter.cs を実装する。Editor のメニューと batchmode の -executeMethod ZoneWorldExporter.Export は同じ入口。対象シーンと出力先を明示し、シーンを保存せず隔離コピーにビルドと同じ spawn bake を適用する。PrefabInstance の展開、override、inactive、Addressables と Resources の間接参照まで解決する。取得失敗と空データを区別し、一部だけの pack は公開しない。

|区分|出力仕様 v1|
|---|---|
|manifest.json（UTF-8）|schemaMajor/minor、Editor/出力ツール版、対象シーン GUID、logical zone、座標系と単位、既定 origin (f64)、設定値・GameObject の stable ID (GUID + local file ID + instance path)、依存の GUID/import hash、各 blob の SHA-256・型・サイズ・件数。論理参照は stable ID で結ぶ。|
|形状とエンティティ（JSON）|階層、local TRS と実効行列、active/enabled、レイヤー番号、trigger、contact offset、material、box center/size、sphere 半径、capsule center/radius/height/direction、mesh/terrain 参照。境界 box は転送先、出口方向、NPC 許可と閾値も持つ。実行時に生成されるプレイヤー・全敵・矢も Addressables key から解決し、子 collider と movement の serialized 値、戦闘・寿命などの設定を保存。|
|geometry.bin（little endian）|magic SZWD、u16 major/minor、u32 chunk 数、各 entry は種別u32、offset/byte length u64、element count/stride u32。頂点 float32 XYZ、triangle index u32×3、submesh 範囲、height float32 [z,x]、holes ビット列と分割の参照値。料理前の幾何を正本とし、CPU/PhysX版/recipe 別のキャッシュを再生成可能にする。|
|ゲーム定義|Resources/Enemy/EnemyFieldLayout.asset のフィールド、各配置・制限・参照、EnemyDefinition 全 serialized 値、behavior graph GUID、prefab key、guardian、検証配置と spawn marker/baked 値、StarterTownTopology とサービス・報酬の座標を保持。world.json のシーン binding と編集可能な管理データは AdminWorldRuntime の規則でロード。skills.json は SKILL_CATALOG_PATH で差替可、手書きカタログは gameshared 側の版と digest を比較。|

Terrain の描画コンポーネントだけを落とし、TerrainCollider.terrainData は独立して取得する。ServerEntityStripPolicy はスポーンされた物の MeshFilter/Renderer/Animator/音声/粒子/光源、入力・外見・SpringBone 系を除去する。MeshCollider.sharedMesh は描画用 MeshFilter を消す前に取得。シーン内の通常 Collider を春骨のデバッグ形状と混同しない。非ゼロ origin は読み込み時に scene root と baked vector へ負の平行移動を一回だけ適用（ServerZoneCoordinateOrigin.Awake）。配置座標と Gateway の world/local 変換を往復テストする。

シーン YAML を行単位に集計した結果（順に Box/Sphere/Capsule/Mesh/Terrain、PrefabInstance）。Core 154/12/2/212/1、193。East 90/5/5/167/1、68。South 28/0/5/8/1、4。West 11/4/0/89/1、89。展開前の目安で、実際の count は書出し後の active/disabled 別に比較する。4シーンの terrainData は同じ InfillTerrain.asset（元資産 14,669,308 bytes）。高さ格子単体は 4N² bytes（仮に1025なら4.01 MiB）、mesh は共有形状一個あたり 12V+12T bytes。4シーンで同じ blob は一個にまとめる。容量計画例として、共有 N=1025 に加え全体で V=100万、T=150万と仮定すると約32.6 MiB（未圧縮、manifest/holes/cooked cache を除く）。総量は解決後の V/T/N が未計測。サイズ明細と scene 別ロード量を batch 出力に含める。

pack はリポジトリ外の版付きビルド成果物として CI と zone イメージに配布。ツール・schema・小さい期待値・承認済み manifest digest をリポジトリで管理する。CI は script、importer、ProjectSettings、Addressables 設定、依存 prefab/mesh/terrain/graph/シーン/カタログの依存ハッシュを再計算し、古い manifest を拒否。release は再書き出し2回で同じ digest を確認し、bundle と binary を一組の digest で昇格。loader は未知 major、破損、循環/欠落参照、NaN/Inf、積や offset の overflow、範囲重複、不正 index と穴サイズを検査し登録前に停止する。

## 4. 移動を合わせる試験

移植の正本は PlayerMovement.Simulate とその helper。移動速度6、sprint10、加速40、減速55、重力−25、jump8、ground stick−2、jump buffer 0.12秒、coyote 0.1秒、最大斜度60度、slide 上限3はクラス既定で、実ロード値を優先。速度・法線・接地状態・未消費入力・idle counter を個体に保持する。idle の4フレーム再検査、ground snap、初期重なり、teleport、slope projection の浮動小数演算順と比較演算子まで合わせる。

担当04/12の PlayMode レコーダは prefab、ワールド digest、初期状態、カプセル形状、mask、dt と frame/tick 番号、entity順、入力(X/Z,jump,sprint)、乱数/生成と動く相手の姿勢を記録。同じ Simulate 入口を1回ずつ実行し、座標・速度・grounded・normal・jump 消費とクエリ列（端点/方向/形状ID/距離/面）を毎回保存。平面、斜度限界の前後、角・壁・狭所、天井、重なった開始点、穴、階違い、mesh 継ぎ目、地形対角線、原点移動と境界の両方向、移動中の他個体、4種の敵と player を対象とする。短い境界ケースに加え seed 固定の連続入力、30fps、可変dt、長いフレームを使う。C++ は① Unity の hit を注入して積分だけを検査、② raw クエリを SDK で比較、③実 pack で end-to-end 再生。最初にずれた frame とその入力・hit を保存する。

ClientMovementSystem:11–19,387–404 では localCorrectionDeadZone=0.12m 以下で補正を止め、4m 以上または異階で snap。異階は capsule.bounds.size.y（不正時2m）。目的位置には予測・補外が入るため 0.12m を物理計算の誤差予算に使い切らない。提案ゲートは各フレーム3D最大誤差 0.03m 以下（既定 dead zone の1/4）、接地・jump・異階・所有ゾーン・補正区分の不一致0。実シーンの serialized threshold が小さければその1/4を採用。まず同一 Unity ビルドを反復して自然変動と初回分岐を測る。SDK・CPU 別に最大、p99、累積ドリフト、実クライアントの補正/秒を Unity 対 Unity と比較し、基準超過を平均で相殺しない。smoothingTime 0.08秒、localCorrectionTime 0.12秒、handoff 後の grace 0.18秒/blend 0.8秒を再生時のシーン実効値と突合し、通信遅延による予測差と物理差を切り分ける。

## 5. 敵・戦闘

[BEHAVIOR.md](BEHAVIOR.md) の表をそのまま個体別の scheduler と状態機械の入力とする。AI は PlayerMovement に直接水平入力を渡す。近接命中の範囲と角度は ServerCombatSystem.IsWithinMeleeArc、skill の扇形も同関数へ委譲する。距離の次元、角度境界、判定順と同距離対象を単体ベクタにする。具体的に Y を捨て、距離² > range² なら miss、距離² ≤ 0.0001 なら hit、水平 forward² ≤ 0.0001 なら miss、それ以外は Angle ≤ halfAngleDeg。windup、release、回避無敵、guardian の予告・死亡保留・報酬確定を別の時刻イベントとして記録。遠距離だけは projectile の初期姿勢、owner、sphere sweep と寿命を伴う。

## 6. 永続化と復旧

GatewayConnector は5,660行、Progress/ は23ファイル11,252行で、合わせて _Server 29,218行の約58%。このためセッションと回復をゲーム処理から独立して試験する。Zone の Progress/ は zone 内の storage owner。Gateway や ProgressServer の DB/Redis へ Zone から接続しない。一方で ZoneOutboxLeaseClient の独立した HTTP(S) POST /internal/zone-outbox-leases/{op} 経路があり、active と recovery 資格情報、応答期限、redirect 禁止、fencing は必須。GatewayZoneEventTransportAdapter の ch3 によるイベント送達と区別する。

**既存ファイル互換を採用する。** deploy/agones/fleet-zoneserver.yaml と deploy/docker/docker-compose.yml に lease 用設定がある。実稼働 volume の有無や未送信件数は未確認。切替前に運用者が実マウント・件数・所有状態を読み取り専用で照合し、旧版を停止してスナップショットを取得してから引き渡す。新旧同時 writer、空ファイルへの置換、未送信イベントの破棄を移行条件にしない。ロールバックも新規書込み後の旧版再読試験と排他的引渡しを要する。

- ZoneOutboxStorageLocator は絶対 root と正規 identity の SHA-256 小文字 hex + .outbox。別の .lock と journal の FileShare.None に互換の OS プロセス間ロックを Linux で C# と相互試験する。新規作成は exclusive create。reparse/symlink、ディレクトリ脱出を拒否。lease と OS ロックは両方必要。
- ZoneDurableOutbox.AppendFrame は kind u8 (0 header/1 enqueue/2 ack/3 seal)、version=1、sequence i64、payload length i32、previous SHA-256、prefix hash、payload、全体末尾 SHA-256。整数は big endian（WriteInt32/64）。交換ベクタで固定。容量/lease/authority 検証 → 全フレーム write → fsync → hash/sequence の更新 → 各操作の fence 再確認 → 呼出し元へ完了。flush 後に所有を失った場合を通常の失敗と区別する。短い write、fsync 失敗で部分成功を返さない。
- recovery は read-only inspection と修復権限を持つ open を分離。header/identity/limits、連番、前 hash、両 hash を検証し、pending/issued IDs/last sequence/seal/予約容量を再構成。正常 header 後の末尾 EOF だけ lastGood で truncate+fsync し、前後の lease/authority を再確認。破損 header・中間破損・hash 不一致は fail closed。重複 ack、競合 owner、期限切れ lease、再送時 event ID を C# と比較。
- authority sidecar は固定長2スロット（v1、64-byte header/132-byte footer）。非 active slot の footer をゼロ化して fsync、header+body 領域を書いて fsync、世代/identity/body hash 入り commit footer を書いて fsync。各境界で前後の lease を検査し、確定後に active を切替。ロード時は両 slot の検証、generation/checkpoint proof と前世代の関係を既存 Load 判定表に従わせる。古い状態を無条件採用しない。
- Progress の admission、gather permit、normal close、transfer drain/import、source retirement、discovery/transport coordinator は SOURCE_MAP 09 の各状態機械を保持。非同期完了を placement/lease generation に束縛し、再起動時には read-only discovery → recovery lease・authority の確認 → journal replay → sender 再開 → exact proof/ack で破棄。guardian-kill-outbox.json は別形式、論理ゾーン・instance key の既存パスと JSON 回復規則を保つ。

## 7. Gateway との共通境界

01が両担当との契約を確定し、CMake ターゲット seamless_gameshared を提案する。gameshared へは純粋関数と値型だけを置き、Gateway の peer、Zone のファイルとゲーム状態を持ち込まない。

|形式|共有契約と所有|
|---|---|
|LifecycleRecoveryWireProtocol|手書き recovery 要求・応答、正規化、SHA-256 の小文字 hex、構造・長さ検証。C# の positive/negative fixture を両者で読む。|
|ZoneTransferSkillHandoffProtocol / ZoneTransferOrchestrationProtocol|admission と cooldown の独自 bytes、Base64、正規メッセージと MAC。生成済み8 packet の外側は netpacket、厳密な内側は gameshared。|
|ZoneProgressEventCodec・backend/Shared/ZoneProgressEventSavedBytesCodec|保存済み ZPEV の版・UTF-8・上限・ID の一致、再送時に保存 bytes を保持。ZPEV の実装は09が所有し gameshared 経由で公開、01は共通インターフェースを所有。|
|ZoneCoordinateFrame、StarterTownGameplayCatalog、skill catalog|double origin と float local/world、protocol version、zone 名/境界、サービス・識別子・報酬と cooldown 定義を単一化。catalog digest と境界ベクタを両サービスで確認。|
|BoundedEventChannelPolicy、frame payload|packet_hash と NetPacketProcessor は既存ライブラリ。policy の容量・方向・認証後 reservation は07が LNL の IChannelThreeFragmentPolicy へ接続。ZoneFramePayloadPacket の外側は生成済み。内側 bytes、binding nonce と current peer を受信時に検証する。|

Gameplay=0（元 send の delivery method ごと）、control=1 ReliableOrdered、movement snapshot=2 Sequenced、zone event=3 ReliableOrdered。NetworkManagerBase と Server.Awake は通常3チャネル、bounded 構成時4チャネル・MTU discovery 無効。Unreliable の受信チャネルは0。ch3 は専用 reader と whitelist・長さ制限、認証時 activate、切断/交代時 purge。登録・nonce 不一致・誤配送で通常 gameplay として再解釈しない。netpacket の196型一致はシリアライズ証拠に限り、送信タイミング・既定値・複数 peer 並存は07/12で確認。

## 8. 並行実装の境界

担当番号は [行数付き移植元表](SOURCE_MAP.md) と共通。以下の basename は zone/include/seamless/zone と zone/src の .hpp/.cpp に対応する（01の共通部分だけ gameshared）。各担当が対応する tests/*_test.cpp を所有し、各行の試験と右欄の観測を完了条件にする。01で先に合意する契約は次のとおり（宣言案）。

```cpp
struct Vec3 { float x, y, z; };
struct WorldOrigin { double x, y, z; };
struct EntityId { std::int32_t value; };
struct ShapeId { std::uint64_t value; };
struct FrameTime {
    std::uint64_t frame, fixed_tick;
    float delta, time, unscaled_time, fixed_delta;
};
struct Capsule { Vec3 end_a, end_b; float radius; };
struct QueryFilter { std::uint32_t layer_mask; std::optional<ShapeId> ignore; bool hit_triggers; };
struct Hit { ShapeId shape; Vec3 point, normal; float distance; std::uint32_t face; };
struct PhysicsQueries {
    virtual ~PhysicsQueries() = default;
    virtual std::optional<Hit> ray(Vec3 origin, Vec3 unit_dir, float distance, QueryFilter) const = 0;
    virtual std::optional<Hit> sweep(Capsule, Vec3 unit_dir, float distance, QueryFilter) const = 0;
    virtual bool overlaps(Capsule, QueryFilter) const = 0;
    // sphere_hits と oriented_box_overlaps は呼出側の bounded span に件数を返す。
};
```

位置ベクトルは Unity の軸（+Y up、+Z forward）と m、float を維持。world/local を暗黙加算しない。entity ID の符号・合成・解放は NetworkEntityManager に従う。registry は ID → 位置/姿勢/個体状態と生存世代を保持し、I/O には参照を渡さない。テスト用時計は frame、fixed、実際の UTC を独立に進める。collider の同期点・replay での shape ID 対応・サンプル順を01/02/03/04が合意する。

|担当・依存|成果物と公開入口案|所有状態・完了を示す比較|
|---|---|---|
|01 契約・共有（先行）|types, frame_time, entity_registry, coordinate_frame, recovery_wire, transfer_wire, starter_town_catalog。to_local/to_world、allocate/release、encode/validate|ID と origin、純粋 wire。NetworkEntityManagerTests、ServerZoneCoordinateOriginTests、LifecycleRecoveryWirePacketTests、ZoneTransferSkillHandoffDirectTests の C# ベクタを両方向で一致。|
|02 exporter/loader（01）|world_pack, prefab_catalog、Editor/ZoneWorldExporter。load_pack、lookup_prefab|不変形状、spawn/敵定義、prefab/scene の実効値。EnemyFieldLayoutTests と Unity 再出力 digest、4シーンの個数/寸法/位置、破損拒否が一致。|
|03 物理（01、最終02）|physics_queries, physx_scene, mesh_cooking, heightfield。build_scene、sync_pose、5種の query|SDK scene、shape mapping、cooked cache。手製の坂・初期重なりで02と並行し、最終 pack で第2/4節の記録を照合。|
|04 移動（01、最終03）|player_movement, movement_system, movement_replay。set_input、simulate、publish|速度、jump buffer/coyote、保持入力・timeout・復帰。PlayerMovementGroundRecovery/IdleSimulation/JumpSprint/SlopeTests、ServerMovementSystemTests。hit 注入と実 scene の両方で軌跡ゲート合格。|
|05 AI/スポーン（01/02、最終04/06）|enemy_brain, enemy_field, enemy_spawner, guardian_ai。spawn、tick_agent、interrupt|各個体 blackboard、active枝、再出現時計。EnemyBehaviorGraphAssetTests、EnemyBehaviorRuntimeTests、EnemyFieldDirectorTests。全4種の tick 単位の開始/中断/攻撃通知が一致。|
|06 戦闘（01、最終03/04）|combat_system, skill_combat, projectile。request_action、advance_windup、resolve_hit|HP、陣営、無敵、CD、projectile owner。EnemyCombatTests、CombatSkillSystemTests。角度境界、期限前後、death と projectile の対象・通知順が一致。|
|07 Gateway 受付（01、最終08/09）|gateway_session, control_dispatch, event_channel, transfer_control。on_peer_event、handle_control、pump_admission|peer/session/nonce/placement、未確定 admission、再送 proof と取消。BoundedEventNetworkUnityTests、GatewayConnectorRemoteOutboxPathTests、NativeGatewayLifecycleRecoveryPairTests。2 peer の交代、失効、ch3 不正、join 中切断時も二重生成0。|
|08 可視性・配送（01、最終04/05/07）|interest_grid, zone_router, ghost_system, send_queue。refresh_interest、process_boundary、publish、flush|可視集合、前回境界、退避/転送、ghost期限、キュー。SpatialGridTests、ZoneBoundaryTriggerTests、GhostStreamStateTests。join/exit と静止中の再計算、境界往復の packet 順を比較。|
|09 永続・回復（01、最終07）|outbox_journal, authority_sidecar, lease_client, persistence_worker, admission, recovery, retirement, guardian_outbox。try_reserve、append、ack、recover、pump_shutdown|第6節と SOURCE_MAP の全 Progress coordinator。ZoneDurableOutboxTests、ZoneLifecycleAuthoritySidecarTests、ZoneLifecycleRecoveryDiscoveryTests、ZoneTransferDrainCoordinatorTests、GuardianKillOutboxTests。全 flush 境界で中断、旧→新→旧で同じ回復結果、異なる owner の成功0。|
|10 管理用 world（01/02、最終05/08）|admin_world, admin_objects。load_world、apply_admin_request、snapshot_binding|管理オブジェクト、runtime 設定・scene binding。AdminRuntimeTests。world 作成/読込、編集、無効入力、再接続時の送信内容と動的 collider の追加/削除時点を照合。|
|11 host/運用（01、最終07/09）|main, zone_loop, registration, drain, agones, metrics。start、advance_frame、request_stop|二時計、登録 generation、heartbeat、drain、統計カウンタ。NetworkEndpointConfigTests、ZoneServerMetricsTests と疑似 REST/gRPC-Web。再登録・期限・signal・HTTP応答を現行版と比較。|
|12 実クライアント・統合（契約記録は先行、最終01–11）|tests/zone_gateway_integration_test.cpp、移動記録/replay fixture、LoadTest の実 zone 起動設定|全シーン・両 CPU と lifecycle fixture の digest、frame logs、SLOを保管。第9節の経路ごとの合否を分ける。|

01の型とテストベクタを先に配布し、02/03/04 は仮形状・記録済み hit で、05/06 は疑似 input/attack sink、07/09 は疑似 transport、08/10/11 は疑似 registry と時計で並行する。「最終」の相互参照はリンク依存にしない。07が session の所有者、08が可視性の所有者、09が durable outcome の所有者で、通知/返信を値として渡す。11が composition root で接続し12が結合試験を所有する。複数担当は同じ GatewayConnector 相当ファイルへ追記しない。

## 9. 実ゾーンの受け入れ

|段階|実行方法と判定対象|
|---|---|
|Unity なし・単体|GoogleTest で clock/RNG、C# wire と outbox bytes、4種の graph scheduler、全 state transition、SDK raw query と既採取の軌跡を再生。source fixture の Editor、scene/pack digest、CPU と時刻列が異なる場合は比較結果を別系列にする。|
|既存 E2E|E2ETests の FakeZoneServer は接続の相手役。ServerProcess の SEAMLESS_E2E_GATEWAY_EXE で Gateway を差替えても Zone の移動/AI/永続経路の合格にはならない。C# packet/認証と Gateway 回帰の検査に使用。|
|実 C++ Gateway + 実 C++ Zone、Unity なし|LoadTest を SEAMLESS_E2E_GATEWAY_EXE=<seamless-gateway> で起動し --external-zones 1 --scenario move --external-zone-metrics-port 11000。LoadTestOptions が Zones=0、TestCluster が払い出した ZoneManagerAddress と接続資格情報を使って seamless-zone を別プロセスで起動。初回は runner 指定の Zone_Default、port 10000、ID 1。ZoneManager 登録だけでなく Gateway 認証、join/入力→権威位置→snapshot、実 zone metrics の tick/physics 増加と受信 bot の両端で確認。runner が示す一時資格情報をレポートへ出さない。|
|2実ゾーン/障害|同一 cluster に別 UDP/metrics port と runtime ID を持つ2プロセスを登録。境界配置と転送先論理名を一致させ、source/drain → handoff → destination → source retirement、切断/再接続、重複 ACK、lease 喪失、disk flush 後 kill/restart を観察。fake zone 用 fault や自動移動がこの経路を踏むとは仮定せず、手動入力または dedicated harness で両側の同一 transfer ID を突合。|
|実 Unity クライアント|Unity Zone と C++ Zone を同じ Gateway 設定で交互に使用。4シーンで坂/縁/ジャンプ、敵の追跡・近接・矢・guardian予告、可視性、越境直後の床/補正、切断と再参加を比較。画面上のスナップと correction branch の記録の両方を採る。|

LoadTestRunner は外部 zone の登録数を待ち、metrics 取得失敗が即テスト失敗にならない。受入側で実バイナリ名と pack digest、双方の peer/zone ID、サンプル有無を照合し、実測なしを合格にしない。all-services C++ の確認は Auth/ZoneManager/Progress も対応する SEAMLESS_E2E_*_EXE で差替後の別段階。パケット列は entity/session で対応を取って channel、delivery、nonce、順番、周期を比較し、UDP のデータグラム境界だけの差を動作差と混同しない。

## 10. 運用時の互換

現在は deploy/docker/zoneserver.Dockerfile が SCENE 単位の LinuxServer を /app にコピーし uid 1000、UDP 10000 / TCP 11000、-zoneName/-zonePort/-zoneIntId で起動する。C++ 版も同じ外部指定を受け付け、既存マニフェストから来る -batchmode/-nographics は互換引数として消費する。提案イメージは既存 Dockerfile とは別にまず生成し、CPU ABI が一致する seamless-zone、pack、必要な共有ライブラリ、CA、notices を搭載。読取専用 pack と書込み可能な永続 root を分離する。lease の HTTP path、gRPC-Web、Agones と既存 GET/POST drain（自身の drain 開始の報告を含む）を個別に観測する。非 root で bind・lock・fsync・TLS・SIGTERM を確認してから Fleet の参照を切り替える。

-zoneIntId → ZONE_INT_ID → scene 値の順。Registrar は1–255のみ登録し、有効な zone generation を要する。ZoneManager URL/advertise host は引数が環境値より優先。UpdateStatus は同じ snapshot の active sessions と人数、5秒 deadline、accepted=false で登録を消去し次回再登録、transport 例外では単に失敗を記録する。metrics は -zonePort+1000 → -metricsPort → 有効な ZONESERVER_METRICS_PORT の順、-metricsDisabled または環境 true で無効。同じ listener の /healthz と / は HTTP 200 の OK + LF（text/plain; charset=utf-8）、未知 path は404。/metrics は text/plain; version=0.0.4; charset=utf-8。GET /metrics の [名前索引](OPERATIONS.md) に加え labels、型、bucket、単位と status code を保持する。Unity GC の heap/collection は native で等価計測できない。提案は互換系列で「管理ヒープなし」を0とし、既存 alert と dashboard が許容するか運用者と確認する。CPU負荷・時刻ゆらぎ・SDK の等距離 hit 選択は統計とリプレイを併用する。

## 11. 合意と残る実測

|決定主体|推奨と実装開始・リリースの条件|
|---|---|
|物理/ビルド担当とプロジェクト責任者|CPU PhysX 5.8.0 の依存追加を承認し、固定版・配布条件・x86_64/aarch64 の ABI を検証。SDKなしで01/02/04の fixture と契約作業は進められる。|
|Unity 資産を開ける担当者|対象 Editor 6000.3.21f1 で4シーンを batch 書出しし、実 prefab 数・容量・cook・terrain 対角線と SDK 対応を確定。PlayMode で同順位順序と両端の移動/クエリを記録。Editor 起動と実機接続は今回未実施。|
|Gateway・Zone 担当|shared の所有者と wire fixture の保管先、source map の境界を先に合意。LNL の既定256 peer 上限と Server.RegisterEvents の9999比較、ch3 の予約・キュー・MTU の実効上限を実設定と照合。上限差のある状態で互換を宣言しない。|
|運用者|既存 lease/storage/Guardian の使用状況、実ボリュームと rollback 手順、GC系列の意味を確認。推奨は既存データを双方向互換で引継ぎ、world pack をイメージに pin。切替判断には第9節の実ゾーン経路と Unity 端末での受け入れが必要。|

今回の確認範囲はソース・設定・資産参照・件数と公開 SDK 仕様。ここに挙げた書出し、動作記録、ビルド、障害注入、両 CPU・実 Gateway・実クライアント試験は後続の完了条件である。
