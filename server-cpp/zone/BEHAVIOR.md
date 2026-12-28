# 敵の評価と遷移（担当05）

資産の場所は _Shared/Enemy/Definitions/BehaviorGraphs。各資産の実行用サブアセットで m_Children の rid を RefIds の型へ解決した。並びは左から優先順位順。Start → EnemyReactivePriorityComposite が入口。

|資産|子の評価順（Enemy 接頭辞と Action 接尾辞を省略）|
|---|---|
|Enemy01_Slime_Behavior.asset|DeadStop → FallRecovery → Return → MeleeAttack → Chase → AcquireTarget → Wander|
|Enemy02_Archer_Behavior.asset|DeadStop → FallRecovery → Return → RangedAttack → Chase → AcquireTarget → Wander|
|Enemy03_Guardian_Behavior.asset|DeadStop → FallRecovery → Return → MeleeAttack → Chase → AcquireTarget → Wander|
|EnemyDefault_Behavior.asset|DeadStop → FallRecovery → Return → RangedAttack → Chase → AcquireTarget → Wander|

## 状態遷移表

4グラフは次の遷移表を共有し、攻撃型の判定だけ上表で差し替える。条件ノードを追加で呼ぶと探索に副作用が二度生じる。

|枝|条件と1回の処理|次状態・結果|
|---|---|---|
|DeadStop|Dead なら入力をゼロ、死亡確定待ちは専用停止処理|Running|
|FallRecovery|HasFallen なら anchor へ teleport|Wander、Success|
|Return|水平距離が arrivalDistance 未満なら帰還終了。それ以外は anchor を向き chase 速度で移動|到着時 Wander/Success、途中 Running|
|Attack|該当サブクラスで Attack。対象消失・leash 外なら Return、射程外なら windup を解除して Chase。停止して向きを合わせ、unscaled 時刻で cooldown → 予備動作通知 → release → 戦略実行|遷移は Success、攻撃中 Running。中断は AbortAttack|
|Chase|対象消失・deaggro 半径超過・leash 外で Return、射程内で Attack。それ以外は対象を向き水平移動|遷移は Success、追跡中 Running|
|AcquireTarget|Wander 中の TryAcquireTarget は探索期限と対象 ID を更新し得る。取得できたら EnterChase|Chase、Success|
|Wander|目的地に到達または scaled 時刻で期限を迎えたら目的地を再抽選し、水平入力を更新|Running|

EnemyBase.Tick* の死亡保留ガードを先に通す。Guardian の Melee 枝は TrailGuardianEnemy.TickAttack に入る。release 後の硬直を対象解決より先に処理して移動・旋回を止め、開始時の origin/direction/range/halfAngle を lock する。release 時はその固定扇形と現在の標的位置で命中を決める。開始・release・途中参加 snapshot は bootLifecycleId/spawnGeneration/actionId を引き継ぐ。中断・帰還・ゾーン離脱・死亡で active 予告を cancel。NavMesh 経路探索は呼ばない。

## フレーム境界

個体ごとに activeChildIndex と deferSelectionFrame を保持。開始時は両方 −1、Running を返す。各 tick の先頭で defer が同フレームなら戻る。active が既に終了していれば解除し当該フレームを defer。上位から active 未満（未選択時は全枝）を走査し CanRun の枝だけ Start。Success は defer して即戻り、Failure は defer を記録して今回の走査だけ続行。Running/Waiting が選ばれたら旧 active を End して新 active に置き換える。成功時に下位枝まで同フレームで再開しない。Unity の registry 配布 com.unity.behavior **1.0.16**（packages-lock.json）で BehaviorGraphAgent.Update と BehaviorGraphModule.Tick/StartNode/AwakeNode/EndBranch を照合した。Agent は初期化・初回 Graph.Start の後、同じ Update で Tick。Start デコレータの Repeat=1、AllowMultipleRepeatsPerTick=0。Tick は active の Running を登録順に重複なく末尾へ補い、observer を先に評価し、キューの先頭から空になるまで処理する。StartNode は同期的に OnStart を呼び、Running なら末尾に積む。したがって OnStart が即 OnUpdate を呼ぶ攻撃枝などは、**同フレームに開始処理とキュー上の Update の両方が起き得る**。一律に一個体一回へ制限しない。Waiting は自動再登録せず、AwakeNode は生存中の親を重複なく先頭へ挿入して Running に戻す。成功・失敗・中断終了時は EndNode と親 wake。EndBranch は子から終了し、旧枝を active と待ちキューから外す。新枝開始と旧攻撃の AbortAttack の順も保存する。実機でフレームごとの枝名・状態・キューからの再開回数を比較する。[Unity registry 配布ソース](https://packages.unity.com/com.unity.behavior/-/com.unity.behavior-1.0.16.tgz)

Blackboard は個体単位の Self、State、Anchor、WanderTarget、TargetEntityId、NextRetargetTime、NextTargetSearchTime、NextAttackReadyTime、AttackReleaseTime、WindupStarted、AppliedMoveSpeed。型付き初期値、未束縛時のフォールバックは EnemyBlackboard の getter/setter に合わせる。共有インスタンス化しない。徘徊の Random.insideUnitCircle と Random.Range の順序・消費回数も fixture に記録する。同じ整数 seed を別方式の C++ RNG に渡して軌跡が一致するとは仮定しない。

## Behavior ディレクトリの内訳

|ファイル|役割|
|---|---|
|AssemblyInfo.cs|テスト用可視性|
|EnemyAcquiresTargetCondition.cs|Enemy != null && Enemy.IsWandering && Enemy.TryAcquireTarget()（4資産の子には直接未接続）|
|EnemyAcquireTargetAction.cs|Enemy != null && Enemy.IsWandering && Enemy.TryAcquireTarget()|
|EnemyAttackAction.cs|TickAttack と終了時 AbortAttack、特殊化枝の基底|
|EnemyBehaviorActionBase.cs|Self から EnemyBase を解決・キャッシュし CanRun を公開|
|EnemyBehaviorConditionBase.cs|条件評価用 Self 解決|
|EnemyBlackboard.cs|型付き変数の照合、初期化、読み書き|
|EnemyChaseAction.cs|Enemy != null && Enemy.IsChasing|
|EnemyDeadStopAction.cs|Enemy != null && Enemy.IsDead|
|EnemyEnterChaseAction.cs|取得済みの有効 ID で Chase 開始。4資産には直接未接続|
|EnemyFallRecoveryAction.cs|Enemy != null && Enemy.HasFallen|
|EnemyHasFallenCondition.cs|Enemy != null && Enemy.HasFallen（4資産の子には直接未接続）|
|EnemyIsAttackingCondition.cs|Enemy != null && Enemy.IsAttacking（4資産の子には直接未接続）|
|EnemyIsChasingCondition.cs|Enemy != null && Enemy.IsChasing（4資産の子には直接未接続）|
|EnemyIsDeadCondition.cs|Enemy != null && Enemy.IsDead（4資産の子には直接未接続）|
|EnemyIsReturningCondition.cs|Enemy != null && Enemy.IsReturning（4資産の子には直接未接続）|
|EnemyIsWanderingCondition.cs|Enemy != null && Enemy.IsWandering（4資産の子には直接未接続）|
|EnemyMeleeAttackAction.cs|base.CanRun && Enemy is MeleeEnemy|
|EnemyRangedAttackAction.cs|base.CanRun && Enemy is RangedEnemy|
|EnemyReactivePriorityComposite.cs|上位再評価、終了延期、中断|
|EnemyReturnAction.cs|Enemy != null && Enemy.IsReturning|
|EnemyWanderAction.cs|Enemy != null && Enemy.IsWandering|
|IEnemyReactiveBranch.cs|候補判定 CanRun の契約|

Guardian グラフの攻撃枝は Melee。実際の TickAttack の呼び先は個体に付くコンポーネントで決まる。Enemy03_Guardian.asset と EnemyTrailGuardian.asset は同じ graph GUID を参照する。Enemy03.prefab の MeleeEnemy は通常の近接、TrailGuardian.prefab の TrailGuardianEnemy は固定扇形の予告と硬直を使う。

上位の即時成功と、既存の下位枝の終了が同一 tick に重なる場合がある。例として Wander 実行中に AcquireTarget が成功すると、同じ tick の Wander.Update は Failure で終わる。親を起こしても defer guard が先に戻るため、このフレーム末尾の _activeChildIndex はまだ Wander を指す。次フレームの親が終了済みの枝を外してそのフレームを延期し、その次のフレームで Chase を開始する。

## Unity 6000.3.21f1 PlayMode の観測範囲

5 個体 × 80 フレームで、初回の tick 末尾に Wander が Running、以後も同じ枝が Running のまま、scaled 時刻に従って徘徊期限が更新されることを確認した。C++ の各 tick 末尾の全 7 枝・BB・通知は 400/400 一致した。Wander 以外の枝は全 tick で Uninitialized。記録は tick 末尾のスナップショットなので、開始 tick 内で OnUpdate が何回走ったか、異なる枝への同フレーム中断、親の wake/defer の時点までは判別できない。前節のキューと割込みの説明はパッケージとカスタムノードのソースに基づく。攻撃・帰還・死亡を含む実行時の裏付けは次回記録で行う。記録別結果と追加場面は BEHAVIOR_RECORD.md の「Unity 6000.3.21f1 実記録の初回照合」に記載した。
