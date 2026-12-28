# Enemy Behavior authoring

最終確認: 2026-12-04（develop 6876b29f）

Enemy の参照 Graph は Unity Behavior の Graph asset で編集します。現行 C++ Zone は `server-cpp/zone/include/seamless/zone/enemy_brain.hpp` の `EnemyGraphRunner` / `EnemyBrain` で対応する枝を実行します。C++ が Graph asset を直接解釈して任意の新規ノードを実行する契約ではありません。

Unity Graph だけを変えて本番挙動が更新されたと判断しないでください。新しいノード・優先順・攻撃種は C++ 実行子も対応させ、`server-cpp/zone/tests/enemy_graph_test.cpp` と `enemy_combat_test.cpp` を検証対象にします。定義・配置の輸出入は `server-cpp/zone/WORLD_PACK.md` と `unity/Assets/Editor` 内の `ZoneWorldExporter` を参照します。本更新でpack再生成・デプロイは行っていません。

以下は Unity 参照実装での編集・デバッグ手順です。live debugger は C++ プロセスの実行状態を表示しません。パッケージ版1.0.16に固有とされていたInspectorの差分化現象は未確認（理由: 現行Editorで再現していない）。

## Graph を開いて編集する

`Assets/_Shared/Enemy/Definitions/BehaviorGraphs/` の asset をダブルクリックすると、Unity Behavior 標準 GUI で開けます。空白部分で Space または右クリックし、`Enemy` カテゴリから Action / Flow node を追加します。port をドラッグして接続してください。

`Enemy Reactive Priority` の直下は左から右の横座標が優先順です。現在の順番は次のとおりで、変更すると死亡・復帰・戦闘の優先度が変わります。

1. Enemy Dead Stop
2. Enemy Fall Recovery
3. Enemy Return
4. Enemy Melee Attack または Enemy Ranged Attack
5. Enemy Chase
6. Enemy Acquire Target
7. Enemy Wander

各 Action の `Self` は Blackboard の `Self`（Graph owner）へリンクしたままにします。独立した Self 変数を作らないでください。

## Blackboard

各 Graph には次の個体別変数があります。Graph asset 自体の値を Play 中に編集せず、`BehaviorGraphAgent` が作成する instance Blackboard を正本として扱います。

- `Self` (`GameObject`): Graph owner
- `State` (`int`)、`Anchor` (`Vector3`)、`WanderTarget` (`Vector3`)
- `TargetEntityId` (`int`)
- `NextRetargetTime`、`NextTargetSearchTime`、`NextAttackReadyTime`、`AttackReleaseTime` (`float`)
- `WindupStarted` (`bool`)、`AppliedMoveSpeed` (`float`)

Play 中は Unity Behavior の標準 live debugger で Agent と Blackboard を選択し、現在実行中の node と個体別変数を確認できます。

## 敵種・固有挙動の追加

敵種ごとに Graph を複製して名前を付け、対応する `EnemyDefinition` の `Behavior Graph` にその Graph 内の runtime subasset を割り当てます。複数の敵種で同じ runtime graph を共有しません。

近接敵は `Enemy Melee Attack`、遠距離敵は `Enemy Ranged Attack` を4番目の枝に使います。新しい攻撃種を追加する場合は、`IEnemyAttackStrategy` の実装と、対応 enemy subclass を限定する独立した `Action` node（`NodeDescription` を付与）を作成し、その node を専用 Graph に差し替えます。

攻撃以外の敵固有挙動も同じ単位で追加します。たとえば patrol、guard、flee、summon 用の `Action` / `Condition` をそれぞれ独立した `NodeDescription` 付き型として実装し、必要な敵の専用 Graph だけへ配線します。共通の `EnemyBase` に入れることが適切でない処理は、`Self` から取得する専用 component または interface に委譲してください。これにより別種の敵へ影響させず、固有の状態・戦術を拡張できます。

## 運用上の注意

- Unity参照実装の AI tick は `Server.Instance` が存在するサーバーだけで行います。Graph 未割当時は EnemyBase がエラーを出して AI を停止します。
- Unity Behavior 1.0.16 では prefab override と Graph/Blackboard の参照が Inspector 上で意図せず差分化することがあります。shared prefab の Agent を初期 enabled にせず、Graph assignment は Definition 側で確認してください。Graph を複製した後は runtime subasset が Definition に割り当たっていることを必ず確認します。
