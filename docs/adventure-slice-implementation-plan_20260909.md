# 15分の冒険スライス 実装計画

作成日: 2026-09-09

状態: 実装計画の初版。ゲームの実装・試験は未実施。数値は[体験設計](adventure-slice-design_20260909.md)の仮案に従う。

対象: `P:\UnityProjects\SeamlessMMO`

関連資料: [設計概要](adventure-slice-design_20260909.md)、[受入試験](adventure-slice-validation_20260909.md)

## 1. 目的と固定するMVP境界

この計画は、初見プレイヤーがおよそ12〜20分で完走することを想定した、次の一人用導線を実装可能な作業単位へ分解する。15分は時間制限ではなく、内容量を測るための仮説である。

1. 村で導入クエストを開始する。
2. 草原で練習用スライムを倒し、鉄鉱石3個と繊維2個を採取する。
3. 村の合成台で胴装備を合成・装着する。
4. 討伐依頼を受注し、草原の守護者を倒す。
5. 村へ戻って報告し、次目的地を示す。

MVPで追加する静的IDは次のとおりとする。

| 種別 | ID | 内容 |
| --- | --- | --- |
| アイテム | `armor_trail` | 表示名「旅人の胴当て」。bodyスロット用、最大スタック1、`FlatDefense: 3` は仮値。ショップ購入対象には含めない。 |
| レシピ | `recipe_trail_armor` | `material_iron_ore` x3 と `material_fiber` x2 から `armor_trail` x1。 |
| 素材 | `material_iron_ore` / `material_fiber` | 既に `items.json` にあるため、定義の重複追加はしない。固定採取ノードとの対応だけを追加する。 |
| クエスト | `q_trail_preparation` | 導入。採取、スライム2体、合成、装着を順不同で達成する。 |
| クエスト | `q_trail_guardian` | preparationの報酬受取後に解放。守護者撃破後、村で報告して受取る。 |
| エネミー | `enemy_trail_guardian` | `enemy03` を変更せず、専用の `EnemyDefinition` と配置を追加する。 |

両クエストの報告報酬は各50expを暫定値とし、守護者本体の撃破expは別に30とする。最終的な敵・回復量・移動時間を実機計測して調整する。初期Lv1の通常攻撃、Guard、Heal、通常Dodgeだけで完走可能にする。Lv3 Counterを必須条件にせず、装備は攻撃力・固有効果・職業差を持たない。共有報酬はPhase 2、協力イベントと共有世界の変化はPhase 3へ分ける。村の変化はプレイヤー個別のNPC会話と標識表示だけに留める。

## 2. 現行実装からの出発点

- Gatewayには `QuestService`、`InventoryService`、`GatherService`、`PlayerVitalsService` があり、クエスト・所持品・装備は `PlayerProgressSnapshot` を通じて保存される。`InventoryService` はbodyスロット、サーバー発の`Grant`、素材消費と結果追加を複製状態で検証する`Craft`をすでに持つ。
- 現在のクエスト目的種別は撃破とゾーン訪問であり、採取・合成・装着・NPC報告・前提クエスト解放を表現しない。既存のsnapshot確定経路を再利用し、新目的・報酬・新台帳を同じ確定単位へ組み入れる必要がある。
- 現在の採取要求は材料IDだけをGatewayへ送り、`GatherService`はユーザーごとのクールダウンを判定し、Gatewayが`Inventories.Grant`で付与する。場所、距離、ゾーン、実行IDを検証しない。
- `WorldInteractionPresenter` は固定名の既存オブジェクトがあれば再利用するが、無いときはローカルプレイヤーのスポーン位置を基準にショップ、合成台、採取物を`GameObject.CreatePrimitive`で生成する暫定UIである。これを冒険モードの正しいワールド配置として使うと、再接続・転送・不正要求を検証できない。
- ゾーン側は`EnemyDefinition`、`EnemyFieldLayout`、`EnemyFieldDirector`、`EnemySpawner`で敵を生成する。敵撃破は`EnemyBase`から`GatewayConnector.ReportEnemyDefeated`を経由し、Gatewayの`QuestKillEventPacket`へ渡る。既存`Enemy03_Guardian.asset`と`q_border_patrol`は検証用の既存内容なので変更しない。
- プレイヤーのHPはゾーン内の`EntityHealth`と`PlayerCombatState`で管理され、Gatewayへ`PlayerVitalsReportPacket`を送る配線がある。装備ステータスをここへ反映する経路、転送・再ログイン時の整合確認、装備変更時のHPスナップショット再適用は本スライスで明示的に結線する。
- `PlayerProgressCoordinator`はスナップショットを楽観的リビジョンで保存し、失敗時に保存済み状態へ戻す。複数Gateway間でユーザー操作を安全に一度だけ反映するための、汎用アドベンチャー操作台帳はまだない。

従って、この作業はコンテンツ追加だけでは完結しない。固定地点をゾーンが権威検証し、Gatewayがユーザー進行と報酬を単一の保存操作として確定する境界を先に作る。

## 3. 実装方針

### 3.1 クエスト状態と導入・復旧規則

`q_trail_preparation`は村の導入NPCとの会話から明示受注する。`q_trail_guardian`を含むこの導入2件の放棄要求はサーバーで拒否する。通常の`QuestService.Abandon`の振る舞いを全クエストで変えず、カタログに`canAbandon: false`または同等の明示属性を加え、対象IDだけを拒否する。受注完了後の成功イベントだけを目的進行へ加算する。

preparationの目的は、鉄鉱石3、繊維2、`enemy01`の撃破2、`recipe_trail_armor`の成功1、`armor_trail`のbody装着1である。採取・撃破・合成・装着は互いに依存せず、全目的を満たすまで`Active`、全達成で`Completed`となる。報酬受取で`Claimed`へ遷移して初めて`q_trail_guardian`を受注可能にする。guardianは守護者を1体倒して`Completed`、村の同一依頼人Nodeでのみ`Claim`できる。準備受注、準備報告、最終報告は同一依頼人Nodeで扱い、標識は次目的地を示す表示物として別に置く。

`QuestStatus`の既存数値は変更しない。`q_trail_guardian`の一覧には、前提未達時も既存の`Available`表現を保ったまま、カタログ由来の`CanAccept: false`と`UnavailableReason`（例: 「準備を報告する」）を配信する案を採用する。Gatewayの`Accept`は前提を再判定して必ず拒否し、依頼人Nodeからの準備報告が保存確定した後だけ`CanAccept: true`へ変える。これによりHUDが理由を表示しても、クライアントだけで受注できない。

再入・更新時の扱いは、保存済みの目的カウントを正とする。同一ユーザーがログアウト、ゾーン転送、死亡復帰しても記録済み進行をインベントリ残数で減らさない。これにより素材を合成で消費した後に採取進行が巻き戻ることを防ぐ。

導入前にも採取・合成・装備操作を不要に禁止しないため、preparationを初めて受注するとき、およびActive/Completed状態を再開同期するときに、次の**単調な復旧補正**を同じ保存操作で実行する。これは現在カウントを`max(保存値, 推論値)`へ上げるだけで、素材や装備を消費・復元せず、完了済み目的を戻さない。

| 再開時に確認できる状態 | 補正する目的 | 理由と順序違いの扱い |
| --- | --- | --- |
| 所持鉄鉱石 | `min(所持数, 3)`まで鉄鉱石目的 | 受注前に採取した分を反映する。受注後の成功採取はこの値に加算して3で停止する。 |
| 所持繊維 | `min(所持数, 2)`まで繊維目的 | 鉱石と同様。素材不足・所持品満杯で失敗した採取は補正対象の所持品を生まないため進まない。 |
| `armor_trail`を所持 | 合成目的1、鉄鉱石3・繊維2 | 先に合成して素材を消費した後の受注を復旧する。bodyに未装備なら装着目的は保存値を保持し、未達なら装着を待つ。 |
| `armor_trail`をbodyへ装備 | 合成・装着目的を各1、鉄鉱石3・繊維2も満たす | 現MVPで旅人の胴当ての入手経路は指定レシピだけであり、装備済みなら必要素材を使った先行合成が証明できる。先に合成・装着して素材を消費したことで詰む状態を避ける。 |

スライム撃破は証明できないため常に保存済みカウントだけを使う。`trailRecoveryVersion`は旧セーブを読み込むときの一回限りの移行印に用いるが、上表の安全な単調補正は受注・再開同期のたびに行ってよい。これは同じ上限値への代入であり、ログインのたびに増えない。通常イベントは、受注後かつサーバーで成功した採取、`InventoryService.Craft`成功、body装備成功、正しい撃破だけを計上する。素材不足、所持品満杯、未知レシピ、無効スロットなどの失敗では、所持品・報酬・目的カウントを変えない。未受注でも正当な採取・合成・装着は成功できるが、イベントによる目的加算は行わず、初回受注時の補正に従う。重複execution IDは確定済み結果を再送するだけで再適用しない。

### 3.2 防御計算と戦闘配線

`armor_trail`の効果はプレイヤーが受けるダメージだけに限定する。ダメージ解決順は、既存のCounter判定、Barrier吸収、`FlatDefense`、Guard軽減、HP減算とする。Counter、通常回避無敵、Barrier全吸収で残余が0以下になれば最終ダメージは0である。Barrier後に正の残余`r`がある場合の式は、`max(1, RoundToInt(max(0, r - FlatDefense) × (1 - Guard軽減率)))`とする。敵の被ダメージ、PvP仕様、攻撃力、スキル固有効果、職差は変更しない。防御0の既存装備では既存Mathf.RoundToIntの丸めを維持する。例として元ダメージ18は未装備18、装備15、Guardのみ9、装備+Guard8、Barrier5+装備+Guard50%では5となる。

装備スロット変更をGatewayが確定したら、現在の接続先ゾーンへ装備スナップショットまたは派生防御値を確実に送る。ゾーンはユーザーIDと現在のプレイヤーエンティティを照合して`PlayerCombatState`へ反映し、`EntityHealth`の現在値を不必要に全快・減少させない。転送準備・転送先生成・ログイン直後も同じ計算済み装備値を再送する。HP更新は既存のhealth snapshot/vitals reportと整合する順序で処理し、古いゾーンから届く遅延報告が新しい装備・HPを上書きしないよう、session ownershipと転送世代を照合する。

守護者専用挙動は、`CombatPackets`、`EnemyBase`、`ClientCombatSystem`または新規`TelegraphPresenter`、形・動作・音のアセットを対象にする。予兆の`start`、`cancel`、`release`と途中可視化用snapshotには、enemy entity ID、spawn generation、attack action ID、開始/解放のserver時刻、固定origin/direction、range、halfAngleを含める。クライアントは同一spawnのaction IDと時刻が新しい通知だけを適用し、途中可視化でも残り時間を再現する。windup後に対象が射程外へ離れても、ロック済み方向の攻撃はreleaseまで続け、当たらなければ空振りとする。死亡、消失、帰還、明示的な攻撃中断だけはcancelを配信する。既存`EnemyBase.TickAttack`の距離離脱時に無言でwindupを外す経路は、通常敵を変えず守護者専用挙動で置き換える。

### 3.3 固定ワールド相互作用

村の同一依頼人Node、村の合成台、草原の鉄鉱石ノード、繊維ノードを、安定した`NodeId`付きの固定データとして定義する。標識はNode操作を持たない表示物とする。クライアントは表示と入力のみを担当し、**地点に結び付く**受注・採取・合成・報告要求には`NodeId`、`InteractionKind`、`InteractionExecutionId`、Gateway発行の操作許可を入れる。通常の装備着脱は固定地点を必要としないのでNodeIdを要求せず、Gatewayが確定した成功だけをpreparationの装着目的へ渡す。Gatewayは認証済みセッションと現在所有Gateway/Zoneを解決してゾーンへ中継する。ゾーンは次を全て満たすときだけ位置検証済みイベントを返す。

- セッションのプレイヤーエンティティと要求ユーザーが一致する。
- ノードが当該ゾーンに属し、要求種別・材料・レシピ・報告対象がノード定義と一致する。
- サーバー上のプレイヤー位置から許容半径以内であり、必要なら地面・遮蔽物判定を通る。
- 死亡中でなく、ノードの種類と必要な地形・遮蔽物条件を満たす。

ノードの個人クールダウン、導入・前提・報告可否、冪等性、素材/報酬/目的更新はGatewayが保持・保存する。守護者は共有の通常エネミーとして草原に常時出現・再出現し、Zoneは生死、spawn世代、攻撃、撃破者だけを権威化する。Gatewayは`q_trail_guardian`がActiveのとどめ撃破者にだけ撃破目的を反映する。本体30 EXPは受注状態に関係なく、同一撃破イベントにつきとどめ撃破者へ一度だけ付与する。別spawnの再討伐では再び30 EXPを付与できるが、報告報酬は各クエスト一度だけである。個人別の守護者解放・消費は行わない。

固定地点を配置する候補は、既存の`HauntedVillage`/`Grassland`から導出する専用のクライアント・サーバー検証シーンである。Hivemindの原本を編集せず、`ClientToServerSceneConverter`の生成規約と既存`HauntedVillage*SceneTests`を尊重する。Terrainと既存の検証用50m平面・ゾーン境界の配置を競合させないため、まずシーン上で安全な座標、ground layer、spawn/teleport境界、Nav/Colliderの有無を検査して固定レイアウトアセットへ記録する。冒険モードでは`WorldInteractionPresenter`のspawn-relative primitive生成を無効化し、専用シーンで管理されるノードのマーカーだけを表示する。

### 3.4 一度だけの進行・保存・複数Gateway

採取付与、素材消費と合成、装備変更、クエスト目的更新、報酬expは、クライアントの再送で二重実行してはならない。Gatewayは冒険モードの開始時に、`UserId`、所有Gateway、接続`SessionEpoch`、現在の`TransferGeneration`、有効期限へ束縛した署名済みまたはサーバー照合可能な`AdventureOperationPermit`を発行する。クライアントは地点操作ごとに、permit、単調増加`OperationSequence`、UUID形式の`InteractionExecutionId`を提示する。

Gatewayはsnapshotにpermit epochごとの確定watermarkと、最近の確定結果（操作種類、NodeId、execution ID、sequence、保存リビジョン）を保存する。新規操作は**現在permitかつ現在の所有/転送世代**で`sequence == watermark + 1`のときだけ受理する。`sequence <= watermark`は、同じ現在permit内に保存済み結果があれば結果を再送し、それ以外は再適用せず失効・再同期として拒否する。欠番、期限切れ、別Gateway/別session/退去済みZoneからの要求と通知は拒否する。これにより、台帳を上限で切り詰めた後に古い接続から届く再送も二重付与できない。

この順序管理は冒険モード中の所持品・進行を変更する操作に適用し、通常の装備着脱にもpermit/sequenceを付ける。NodeIdの有無とは別の規則である。クライアントは同時に1操作だけを送信し、応答まで次のsequenceを進めない。素材不足・満杯などの確定的失敗は、ゲーム状態を変えず終端結果とwatermarkだけを保存して次の操作を許す。保存失敗など確定できない場合は同じsequenceで再試行するか、完全同期と新permitへの切替で破棄する。古いpermitは再利用できない。同じsequenceで内容やexecution IDを変えた要求は再実行せず拒否する。

Zone発の撃破イベントはクライアント用permitとは別に、Zone起動世代と単調な撃破sequenceを持つ。Gatewayは必要な受取記録を永続化し、確定応答前の再送は同一結果へ収束させる。古い結果を削除する場合は連続確定済みwatermarkを保持し、それ以下を再適用しない。欠番のある撃破を高いwatermarkで飛ばさず、順序を復元してから確定する。ゲーム内の撃破そのものと報酬保存を原子的に戻せるとは仮定しない。Zone再起動で未確定通知を失う場合は、実装タスクで永続outboxまたは同等の回復経路を用意して試験する。

成功イベントの適用では、所持品、クエスト、報酬、permit watermark、台帳を同じ`PlayerProgressSnapshot`から組み立て、既存の`TryCommit`/rollbackとcommit後副作用経路の同じ確定単位で保存する。保存成功後だけクライアント/Zoneへ成功を応答する。CAS競合時はDBを再読込し、同じpermit epoch/sequence/execution IDがあれば保存済み結果を再送し、無ければ現在リビジョンから一度だけ再評価して再試行する。保存失敗時は成功通知や個人CD消費通知を出さない。

Gateway間で一人の同時実行を防ぐため、既存のsession ownershipを入口で確認し、非所有Gatewayのクライアント要求・ゾーン成功通知は所有Gatewayへ転送するか拒否して再接続を促す。Zoneからの成功通知はsession IDだけで信頼せず、Gatewayが記録する現在のzone/transfer世代と、NodeIdに対応するゾーンを照合する。守護者撃破は`enemy_trail_guardian`のentity ID、spawn世代、killer entity IDを含むZone発の実行キーで記録する。MVPの撃破帰属はとどめ撃破者だけであり、目的進行はActive時のみ、本体EXPは受注状態に関係なく計上する。パーティ・近接者・複数人の共有撃破報酬は実装しない。

## 4. 変更対象

| 領域 | 主な対象ファイル | 具体的な変更 |
| --- | --- | --- |
| カタログ | `backend/gateway/GatewayServer/items.json`, `quests.json`, `ItemCatalog.cs`, `QuestCatalog.cs` | trail装備・レシピ、目的種別、放棄可否、前提・報告ノード、`FlatDefense`、ショップ販売可否を検証可能なスキーマで追加する。 |
| Gateway進行 | `QuestService.cs`, `InventoryService.cs`, `GatherService.cs`, `GatewayServer.cs`, `GatewayControlPackets.cs`, `GatewayComposition.cs` | 成功イベント、導入/解放、固定ノード操作、実行ID冪等化、近接検証済み操作の適用、状態再配信、導入中のtrail装備売却拒否を追加する。 |
| 保存 | `Persistence/PlayerProgressSnapshot.cs`, `PlayerProgressCoordinator.cs`, `IPlayerProgressStore.cs` と保存実装 | 復旧版、個人CD、permit epoch/sequence watermark、操作結果台帳を後方互換な既定値つきで保存し、比較更新・競合再読込時に復元する。 |
| Gateway/Zone通信 | `backend/gateway/GatewayServer/GatewayControlPackets.cs`, `unity/Assets/_Server/Scripts/Packets/GatewayControlPackets.cs`, `GatewayConnector.cs`, `unity/Assets/_Shared/Scripts/Packets/CombatPackets.cs` | NodeId、permit、execution ID、zone/transfer世代、検証済み成功イベント、装備派生値/health同期、守護者telegraphのパケットを両側で同じ順序・型で追加する。 |
| Shared/Zone | `unity/Assets/_Shared/Scripts/Packets/CombatPackets.cs`, `unity/Assets/_Server/Scripts/System/`, `Npc/EnemyBase.cs`, `Npc/`, `Combat/` | ノード定義、サーバー近接検証システム、守護者専用定義/配置/telegraph送信、防御計算、装備反映、転送再適用を実装する。 |
| Client | `WorldInteractionPresenter.cs`, `InventoryClientPackets.cs`, `QuestClientPackets.cs`, `StatusClientPackets.cs`, `System/ClientInventorySystem.cs`, `System/ClientQuestSystem.cs`, `System/ClientStatusSystem.cs`, `UI/QuestHudPresenter.cs`, `UI/StatusHudPresenter.cs`, `Animation/PlayerActionAnimationPresenter.cs` | 固定ノード表示と要求、素材所持数・性能比較つき合成UI、装備比較、進行/次目的地/報告UI、Guard/Healと斬撃を区別する演出、再接続後の完全状態同期を実装する。 |
| シーン/アセット | `unity/Assets/_Client/Scenes/`, `unity/Assets/_Server/Scenes/`, `unity/Assets/_Shared/Resources/Enemy/`, `Enemy/Definitions/` | 原本を変更せず、専用検証シーン、固定ノード配置、`enemy_trail_guardian`、専用スポナーを追加する。 |
| テスト | `backend/gateway/GatewayServer.Tests/`, `backend/gateway/E2ETests/`, `unity/Assets/Tests/EditMode/`, `unity/Assets/Editor/Tests/` | カタログ、サービス、保存、パケット、複数Gateway、シーン配置、戦闘順序、クライアント表示を検証する。 |

新規C#ファイル名はPascalCase `.cs`、private fieldは`_camelCase`とし、周辺コードの命名・コメント・asmdef配置を優先する。無関係な一括改名はしない。

防御算出の接続先には`backend/gateway/GatewayServer/StatusService.cs`と`unity/Assets/_Server/Scripts/Combat/PlayerCombatState.cs`を含める。冒険モードは専用Zone登録・起動設定からサーバーが決定し、クライアントから旧操作の許可モードへ切り替えられない。VS-00でこの適用範囲を固定し、VS-04で入口の制御を実装する。

## 5. 依存付きタスク

規模は実装・検証の相対量であり、納期ではない。各タスクは前提が完了し、レビューで差分を確認してから次へ進む。

VS-04の通信版照合はClient→GatewayとGateway↔Zoneの両方に追加する。接続開始時に固定形式の版識別ヘッダを交換し、不一致・旧形式はゲーム用パケットのデシリアライズ前に切断する。既存のSessionHello/GatewayHello/ZoneRegister経路は版一致後だけ通す。版番号を既存パケット末尾に足すだけで安全に判別できるとは仮定しない。VS-09で旧形式・不一致版・同一版の接続を直接試験する。

| ID | 規模 | 依存 | 作業内容 | 成果物・受入条件 |
| --- | --- | --- | --- | --- |
| VS-00 | S | なし | 現行のHauntedVillage/Grassland、サーバー変換、Terrain、spawn、境界、既存EnemyFieldLayoutを調査する。ノード候補座標、ground layer、危険な既存コライダー、専用検証シーンの命名を確定し、基準の通し起動と既存死亡復帰を再現する。練習対象には既存`enemy01`スライム（既定通常攻撃4）を反復配置する場所を選定する。 | 同一依頼人Node、合成台、各採取地点、標識、練習スライム、守護者の座標・ゾーン・半径・NodeId一覧、シーン作成方針、基準起動/死亡復帰の結果。専用server sceneのrespawn anchorを決め、守護者のdetection/attack範囲外であることとClient/Server座標整合を検査する。Hivemind原本を変更せず、既存の検証用平面/境界と衝突しないことをエディタ検査で確認。既存の`ProcessPendingPlayerRespawns`が3秒後に`health.Initialize(playerMaxHealth)`する現状を記録する。 |
| VS-01 | M | VS-00 | `items.json`/`quests.json`とカタログ検証を拡張する。`armor_trail`、`recipe_trail_armor`、二つのクエスト、採取/合成/装着/報告/前提、`FlatDefense`、購入可否を追加する。既存IDと`enemy03`の意味を変更しない。 | 不正ID、重複ID、body以外のtrail装備、未定義ノード、循環前提を拒否する単体テスト。`InventoryService.ShopCatalog`と初期同期が全items列挙ではなく購入可アイテムだけを返し、trailを購入できないことを固定する。 |
| VS-02 | M | VS-01 | `QuestService`にイベント目的、導入2件の放棄拒否、同一依頼人Nodeの受注/報告要求、既存enum数値を変えない前提メタデータを追加する。成功イベントのみを計上し、preparation Claimedでguardianを受注可能にする。 | 順不同5目的、受注前イベント無効、採取/合成/装備の失敗時非進行、放棄拒否、Claim二重実行無効、`CanAccept`/理由とサーバーAccept拒否、報告各50exp、同一撃破イベントの30exp一度だけ、既存クエスト回帰をテストで固定。 |
| VS-03 | L | VS-01, VS-02 | Player snapshotにtrail復旧版、個人CD、permit epoch/sequence watermark、操作結果台帳を追加し、Gatewayの進行操作を既存commit後副作用経路に一括適用する。CAS競合時の再読込・同一結果再送・期限切れ旧要求の拒否を作る。 | 旧JSONを既定値で読める。保存失敗で所持品/経験値/進行が部分確定しない。再送、ログイン直後、二Gateway競合、退去済み接続からの古い要求で同一報酬が1回だけ。 |
| VS-04 | L | VS-00, VS-03 | Client→Gateway→Zone→Gatewayの固定相互作用プロトコルと、Zoneの近接・node/zone/session/transfer世代検証を実装する。冒険モードでは旧Gather/Craft/Claim入口を同じ調停経路へルーティングするか、NodeId/permitなしとして拒否し、地点操作の迂回を閉じる。通常のEquipはNodeIdを要求せず、成功イベントだけを進行へ渡す。 | 偽材料ID、別ゾーンNodeId、遠距離、死亡中、古い転送世代、他人のsession、期限切れpermit、重複/欠番sequence、legacy採取/合成/報告の迂回を拒否する。正しい位置の一回の操作だけが保存済み成功を返す。 |
| VS-05 | M | VS-03, VS-04 | NPC明示受注と一度だけの復旧規則を実装する。受注と同じ原子的保存で上表の素材・先行合成・先行装備の単調補正、再接続同期、導入中のtrail売却拒否を結線する。破棄後は再採取・再合成で復旧可能にする。 | 途中ログアウト、素材消費後の再入、装備所持/装備済み、素材だけ、受注前操作済み新規ユーザー、旧セーブ、復旧済みセーブ、導入中売却、破棄後再作成を再現し、進行消失・無限加算・詰みがない。 |
| VS-06 | M | VS-01, VS-04 | 専用`enemy_trail_guardian`を`EnemyDefinition`・`EnemyFieldLayout`・スポナーへ追加する。共有常時出現/初期30秒再出現、HP160、攻撃18、予兆1.2秒、予兆開始時の攻撃方向固定、攻撃後硬直1秒、射程2.6m、半角50度を実装する。既存`EnemyBase.TickAttack`は解放時に`now + AttackCooldownSec`を設定するため、予兆開始から次の予兆開始まで3.5秒にする専用定義は、解放後`attackCooldownSec: 2.3`とし、1.0秒の硬直をこの2.3秒へ含める。cooldown値自体を3.5秒にしない。`CombatPackets`/`EnemyBase`から、entity ID・spawn generation・action ID・開始/解放server時刻・固定origin/direction/range/halfAngleを持つstart/cancel/release/snapshotを配信し、`ClientCombatSystem`または`TelegraphPresenter`、`PlayerActionAnimationPresenter`、形/動作/音アセットで描画する。 | `enemy03`と既存検証クエストは不変。守護者は共有で常時出現し、とどめ撃破者に同一撃破あたり30exp、クエストActive時のみ目的進行を付与する。windup後に射程外となっても固定方向にreleaseし空振り可能、死亡/消失/帰還/明示中断はcancelする。途中可視化snapshotを含め、遅延・再送・順序逆転で古い予兆を描画しない。固定方向予兆をDodgeで回避でき、通常攻撃/Guard/Healで撃破可能。 |
| VS-07 | M | VS-01, VS-03 | body装備の`FlatDefense`を静的定義から派生し、プレイヤー被ダメージのCounter→Barrier→FlatDefense→Guard→HPへ配線する。装備変更時、転送、ログイン、死亡復帰に値を再適用する。`GatewayConnector.ProcessPendingPlayerRespawns`が既定`playerMaxHealth`へ初期化する経路も、派生MaxHealthを失わないよう調査・修正する。 | Counter/Barrier完全吸収は0、正残余は最低1、FlatDefense=3の順序を単体・統合テストで確認。敵/他者の被ダメージや攻撃性能を変えず、health snapshotの世代逆転、装備変更によるHP回復/死亡解除、死亡復帰後の派生MaxHealth消失がない。 |
| VS-08 | M | VS-00, VS-04, VS-05 | 専用検証シーンと固定ノードの表示・UIを実装する。サーバーが専用シーン/Zone登録からAdventureModeを決め、クライアント申告では解除できない。`WorldInteractionPresenter`のspawn-relative primitiveを同モードで停止し、Quest HUD/NPC会話/標識に次目的地を表示する。素材所持数と防御性能を示す合成UI、装備前後比較、Guard/Healと斬撃を区別する表示を追加する。専用server sceneのrespawn anchorを既存`GatewayConnector.playerRespawnPosition`の設定として流用し、全快と`ResetEffects`の既存復帰経路を維持する。 | 新規プレイヤーが村→草原→村を進める。死亡時はClient/Serverで一致する安全anchorへ戻り、守護者のdetection/attack範囲外で、全快・一時効果解除・持ち物/進行保持となる。再接続/転送後も正しいノード、クエスト、装備性能を表示し、クライアントだけでノードを生成して進行できない。 |
| VS-09 | L | VS-03〜VS-08 | 自動試験を追加する。Gatewayサービス/保存/CAS、Zone近接、パケット往復、Unity戦闘、シーン、クライアント表示、二Gateway E2Eを対象にする。専用検証環境はClient/Gateway/Zoneを同一版で起動し、旧プロトコルとの混在要求を拒否する試験を加える。 | [検証計画](adventure-slice-validation_20260909.md)のAC-01〜AC-12を自動化可能な範囲で網羅する。`dotnet test backend/gateway/GatewayServer.Tests`、該当E2E、Unity EditMode、シーンテストが通り、少なくとも再送・保存失敗・転送途中・二Gateway同時要求・プロトコル不一致を自動再現する。 |
| VS-10 | M | VS-09 | 実機の一人完走受入を行い、初見12〜20分仮説、死亡時の安全地点全快・持ち物/進行保持、再ログイン・再転送、守護者の可読性、報告後の次目的地を確認する。値の調整はデータに閉じる。 | 関連受入試験書のAC-01〜AC-12とM-01〜M-08に合格。ログ、差分、カタログ、ビルド対象、秘密情報を最終レビューし、Phase 2項目が混入していない。 |

### 5.1 受入条件対応表

| 受入条件 | 主担当タスク | 完了時に残す証跡 |
| --- | --- | --- |
| AC-01 ソロ完走と目的把握 | VS-02, VS-05, VS-08, VS-10 | NPC受注から最終報告までの実機通し記録。 |
| AC-02 防御とログイン/転送同期 | VS-07, VS-09, VS-10 | 防御算出・health/vitals同期・実機比較結果。 |
| AC-03 守護者予兆と隙 | VS-06, VS-09, VS-10 | action IDつき時間試験と実機録画。 |
| AC-04 成功だけが進行 | VS-02, VS-04, VS-05, VS-09 | 採取・合成・装着の成功/失敗/重複ケース。 |
| AC-05 前提と報告 | VS-02, VS-04, VS-08, VS-09 | `CanAccept`理由、サーバー拒否、同一依頼人Nodeの試験。 |
| AC-06 一括保存と再送 | VS-03, VS-04, VS-09 | 障害注入、CAS競合、commit後応答のE2E結果。 |
| AC-07 地点のサーバー確認 | VS-00, VS-04, VS-09 | client/server地点照合、遠方・別ゾーン・死亡中拒否。 |
| AC-08 死亡・満杯・破棄・切断復旧 | VS-00, VS-05, VS-07, VS-10 | 安全地点全快、持ち物/進行保持、復旧シナリオ。 |
| AC-09 個人完了と共有世界 | VS-06, VS-08, VS-10 | 二人接続での個人会話/標識、共有守護者再出現の確認。 |
| AC-10 旧データと既存機能回帰 | VS-01, VS-03, VS-07, VS-09 | 新旧DTO、既存クエスト、既存戦闘、プロトコル不一致拒否。 |
| AC-11 Client/Serverシーン整合 | VS-00, VS-08, VS-09 | Terrain/Collider/NodeIdと変換後シーンの検査。 |
| AC-12 体験の伝達 | VS-08, VS-10 | 小規模プレイテストの観察・聞き取り。 |

## 6. 保存・通信の詳細

### 状態の所有者

| 状態 | 権威 | 保存先 | クライアントの扱い |
| --- | --- | --- | --- |
| Node座標・近接・死亡判定、守護者の生死/攻撃/撃破 | 現在のZone server | シーン/実行中エンティティ。守護者は共有常時出現。 | 要求・予兆・結果を表示するだけ。 |
| 所持品、装備、クエスト、経験値、個人CD、復旧版、permit watermark、操作台帳 | Gateway | `PlayerProgressSnapshot`の比較更新 | 完全スナップショットで再構築する。 |
| HP、Barrier、Counter、Guardの一時戦闘状態 | Zone server | 既存vitals/transferスナップショットに必要な範囲だけ接続 | 推測値を権威値として保存しない。 |

### パケット境界

地点に結び付く新規または拡張要求・成功通知には少なくとも`NodeId`、`AdventureOperationPermit`、`OperationSequence`、`InteractionExecutionId`、`SessionId`、`ZoneInstanceId`、`TransferGeneration`を持たせる。通常の装備着脱にはNodeIdを付けず、Gatewayが認証済みの装備操作として処理して、成功した変化だけをクエストへ通知する。材料ID、レシピID、クエストID、報告種別はクライアントの申告値をそのまま信用せず、Node定義とサーバー状態から決める。Zone→Gatewayの成功イベントには、検証済み種別、対象ID、killer entity ID（撃破時）、spawn generationを加える。守護者の予兆にはenemy entity ID、spawn generation、action ID、固定方向、開始時刻/持続時間を含める。Gateway→Clientの結果には実行IDと確定状態リビジョンを含め、タイムアウト再送でUIが二重表示しないようにする。

LiteNetLibの制御パケット定義はGatewayとUnityサーバーの両方で同じフィールド順・既定値・往復テストを持つ。Gatewayが接続先Zoneへ送れない、Zone成功通知が転送後に届く、Gateway保存が競合/失敗する場合は成功を推測表示せず、再同期または明確な再試行可能エラーを返す。

### 後方互換性

旧保存・旧カタログの読み込み互換と、旧ビルドの通信互換は別である。LiteNetLibのフィールド追加は既定値だけでは旧バイナリ互換にならない。専用検証環境ではClient/Gateway/Zoneを同じプロトコル版で一括起動し、版の違う接続をゲームパケットの処理前に拒否する。VS-04で版識別・不一致拒否を実装し、VS-09で旧版混在を試験する。一般公開・既存環境への切替操作は今回の文書作成に含めない。

`PlayerProgressSnapshot`には必須でないフィールドを既定値付きで追加し、既存のschema versionを無条件に上げない。意味の変更や削除が必要になった場合だけ、既存の`ProgressSerializer`/移行規約に従ってバージョンを上げる。カタログから削除されたIDを`QuestService.ImportState`が捨てる現行仕様を踏まえ、リリース前にtrailのIDを固定する。操作結果台帳は上限を持てるが、permit epochごとの確定watermarkは台帳削除後も保持する。失効したpermitの古いsequenceは台帳に結果が無くても必ず拒否し、再接続後は完全状態同期から再開する。

## 7. 検証観点と完了条件

以下を満たしたとき、この計画に基づく実装を完了と判断する。

- 新規Lv1キャラクターが、通常攻撃・Guard・Heal・通常Dodgeでソロ完走できる。Counterは任意であり、Lv3を要求しない。
- preparationの鉄鉱石3、繊維2、スライム2、合成、body装着は順不同で進む。村NPCでの明示受注後の有効なサーバー成功イベントだけが加算され、受注前/再開時の証拠は§3.1の上限つき補正だけが反映される。Claim後にguardianを受注できる。
- 固定NPC、採取地点、合成台はZoneでNodeIdと近接を検証し、守護者撃破はentity ID・spawn世代・killerを検証する。クライアントの座標、材料ID、レシピID、クエスト状態だけでは付与できない。
- `armor_trail`のFlatDefense=3は指定順でプレイヤー被ダメージにだけ反映される。Barrier後に正の残余があるときは`max(1, RoundToInt(max(0, residual-defense) × (1-guard)))`、完全無効・全吸収は0を確認する。
- ログアウト、ゾーン転送、Gateway切替、保存失敗、同じexecution IDの再送でも、アイテム、exp、クエスト状態、解放、装備効果が失われず、二重付与されない。
- 世界の共有Terrain、共有通行判定、ワールド全体の恒久的な守護者討伐済み状態、協力撃破共有報酬、攻撃装備、職差、固有効果はMVPに含まれない。共有の守護者エネミー自体は通常の出現・再出現を持つ。個人会話と標識以外で他人の世界を変えない。
- 最終差分は既存の未関連変更を含まず、backend単体/E2E、Unity EditMode、関連シーン検査、手動受入が成功する。実装担当と独立したレビュー工程で要件・差分・検証結果を確認する。

## 8. 主なリスクと先行判断

1. **Gateway直採取・legacy入口・ショップ全列挙の迂回**: 現在の`GatherRequestPacket`は材料IDだけで成立し、`InventoryService.ShopCatalog`はカタログ全件を返す。AdventureModeではlegacy Gather/Craft/Claimを調停経路へ移すか拒否し、固定NodeId・permit・位置検証済みイベントを迂回して素材や報酬を得られないようにする。VS-01では購入可否をカタログに持たせ、ショップ一覧と購入ハンドラの双方で`armor_trail`を拒否する。
2. **保存成功前の外部副作用**: 個人CDや採取結果を保存前に可視化すると、保存失敗で状態が分岐する。既存のcommit後副作用経路に接続し、確定後だけ結果を配信、失敗時は再同期する。
3. **マルチGateway競合と古い再送**: UserId単位のsnapshot CASだけで操作を再実行すると報酬を重複しうる。保存済み結果台帳に加え、所有Gateway/SessionEpoch/transfer世代へ束縛するpermit、単調sequence、永続watermarkで退去済み接続の要求を拒否する。
4. **既存シーンの重量とTerrain衝突**: HauntedVillageは大きな既存アセットであり、検証用平面の座標体系とも別である。VS-00で安全な専用導線を確定し、原本編集や暫定primitiveの常設化を避ける。
5. **守護者の可読性**: 既存の`EnemyBase.TickAttack`は標的方向へ向く。固定方向の予兆は「windup開始時に向きをロックし、1.2秒後に同じ方向を判定する」拡張が必要である。通常の敵全体を変えないよう専用定義/挙動へ限定する。
