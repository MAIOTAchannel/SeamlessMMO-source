# 担当 05・06 移植と検証の記録

## 実装範囲

7 個の公開ヘッダを seamless_enemy_combat ターゲットから使う。ホスト・通信・永続化を呼ばず、時刻、候補、物理、乱数を入力に、攻撃・被弾・死亡・予約・報酬の値を返す。単体比較用の behavior_replay と PlayMode 記録形式は BEHAVIOR_RECORD.md を参照。

|移植元（unity/Assets 以下）|SOURCE_MAP 行範囲|C++ と対応範囲|
|---|---|---|
|_Server/Scripts/Admin/EnemyRuntimeTuning.cs|1–39|enemy_brain.hpp の EnemyRuntimeTuning, apply_admin|
|_Server/Scripts/Combat/CombatAuditProjection.cs|1–110|combat_system.hpp の AttackOrigin, project_combat_audit、HealthEvent。認証済み player と operation ID の供給はホスト|
|_Server/Scripts/Combat/PlayerCombatState.cs|1–425|skill_combat.hpp の PlayerCombatState, execute_skill, SkillCombat。Unity bootstrap はホスト担当|
|_Server/Scripts/Combat/PlayerMeleeWindup.cs|1–53|combat_system.hpp の CombatSystem.attack_request, update, cancel|
|_Server/Scripts/Combat/ServerSkillCombatSystem.cs|1–410|skill_combat.hpp の PlayerCombatState, execute_skill, SkillCombat。Unity bootstrap はホスト担当|
|_Server/Scripts/Npc/Behavior/AssemblyInfo.cs|1–3|Unity のテスト可視性属性。C++ では公開ヘッダから直接試験|
|_Server/Scripts/Npc/Behavior/EnemyAcquiresTargetCondition.cs|1–10|4 資産の実行子に未接続。対応する述語・状態遷移は enemy_brain.hpp の eligible/update|
|_Server/Scripts/Npc/Behavior/EnemyAcquireTargetAction.cs|1–20|enemy_brain.hpp の EnemyBrain.eligible/update、EnemyGraphRunner の開始・中断処理|
|_Server/Scripts/Npc/Behavior/EnemyAttackAction.cs|1–17|enemy_brain.hpp の EnemyBrain.eligible/update、EnemyGraphRunner の開始・中断処理|
|_Server/Scripts/Npc/Behavior/EnemyBehaviorActionBase.cs|1–25|enemy_brain.hpp の EnemyGraphRunner.tick と EnemyBrain.eligible|
|_Server/Scripts/Npc/Behavior/EnemyBehaviorConditionBase.cs|1–13|enemy_brain.hpp の EnemyBrain.eligible/update、EnemyGraphRunner の開始・中断処理|
|_Server/Scripts/Npc/Behavior/EnemyBlackboard.cs|1–183|enemy_brain.hpp の EnemyBrain 個体フィールド|
|_Server/Scripts/Npc/Behavior/EnemyChaseAction.cs|1–12|enemy_brain.hpp の EnemyBrain.eligible/update、EnemyGraphRunner の開始・中断処理|
|_Server/Scripts/Npc/Behavior/EnemyDeadStopAction.cs|1–12|enemy_brain.hpp の EnemyBrain.eligible/update、EnemyGraphRunner の開始・中断処理|
|_Server/Scripts/Npc/Behavior/EnemyEnterChaseAction.cs|1–18|4 資産の実行子に未接続。対応する述語・状態遷移は enemy_brain.hpp の eligible/update|
|_Server/Scripts/Npc/Behavior/EnemyFallRecoveryAction.cs|1–12|enemy_brain.hpp の EnemyBrain.eligible/update、EnemyGraphRunner の開始・中断処理|
|_Server/Scripts/Npc/Behavior/EnemyHasFallenCondition.cs|1–10|4 資産の実行子に未接続。対応する述語・状態遷移は enemy_brain.hpp の eligible/update|
|_Server/Scripts/Npc/Behavior/EnemyIsAttackingCondition.cs|1–10|4 資産の実行子に未接続。対応する述語・状態遷移は enemy_brain.hpp の eligible/update|
|_Server/Scripts/Npc/Behavior/EnemyIsChasingCondition.cs|1–10|4 資産の実行子に未接続。対応する述語・状態遷移は enemy_brain.hpp の eligible/update|
|_Server/Scripts/Npc/Behavior/EnemyIsDeadCondition.cs|1–10|4 資産の実行子に未接続。対応する述語・状態遷移は enemy_brain.hpp の eligible/update|
|_Server/Scripts/Npc/Behavior/EnemyIsReturningCondition.cs|1–10|4 資産の実行子に未接続。対応する述語・状態遷移は enemy_brain.hpp の eligible/update|
|_Server/Scripts/Npc/Behavior/EnemyIsWanderingCondition.cs|1–10|4 資産の実行子に未接続。対応する述語・状態遷移は enemy_brain.hpp の eligible/update|
|_Server/Scripts/Npc/Behavior/EnemyMeleeAttackAction.cs|1–10|enemy_brain.hpp の EnemyBrain.eligible/update、EnemyGraphRunner の開始・中断処理|
|_Server/Scripts/Npc/Behavior/EnemyRangedAttackAction.cs|1–10|enemy_brain.hpp の EnemyBrain.eligible/update、EnemyGraphRunner の開始・中断処理|
|_Server/Scripts/Npc/Behavior/EnemyReactivePriorityComposite.cs|1–80|enemy_brain.hpp の EnemyGraphRunner.tick と EnemyBrain.eligible|
|_Server/Scripts/Npc/Behavior/EnemyReturnAction.cs|1–12|enemy_brain.hpp の EnemyBrain.eligible/update、EnemyGraphRunner の開始・中断処理|
|_Server/Scripts/Npc/Behavior/EnemyWanderAction.cs|1–12|enemy_brain.hpp の EnemyBrain.eligible/update、EnemyGraphRunner の開始・中断処理|
|_Server/Scripts/Npc/Behavior/IEnemyReactiveBranch.cs|1–5|enemy_brain.hpp の EnemyGraphRunner.tick と EnemyBrain.eligible|
|_Server/Scripts/Npc/EnemyBase.cs|1–894|enemy_brain.hpp の configure, tick, update, finish_death, start_pending_death。動的コンポーネント取得と画面ログは移植対象外|
|_Server/Scripts/Npc/EnemyFieldDirector.cs|1–123|enemy_field.hpp の EnemyField.build, load_enemy_placements|
|_Server/Scripts/Npc/EnemySpawner.cs|1–378|enemy_spawner.hpp の update, complete, died, left, destroy。prefab 選択・検査は enemy_field.hpp。実体生成・地面スナップ・登録はホスト|
|_Server/Scripts/Npc/IEnemyAttackStrategy.cs|1–8|enemy_brain.hpp の controller と攻撃枝、近接角度と ranged direction、projectile.hpp の発射|
|_Server/Scripts/Npc/MeleeEnemy.cs|1–58|enemy_brain.hpp の controller と攻撃枝、近接角度と ranged direction、projectile.hpp の発射|
|_Server/Scripts/Npc/ProjectileMovement.cs|1–233|projectile.hpp の launch, initialize_transferred, update。毎フレーム球 sweep 8 件、owner と health 検査|
|_Server/Scripts/Npc/RangedEnemy.cs|1–47|enemy_brain.hpp の controller と攻撃枝、近接角度と ranged direction、projectile.hpp の発射|
|_Server/Scripts/Npc/TrailGuardianEnemy.cs|1–251|guardian_ai.hpp と EnemyBrain の固定扇形・予告・硬直・世代。Timeline の受信側 watermark は既存 C# クライアントの責任|
|_Server/Scripts/System/ServerCombatSystem.cs|1–707|combat_system.hpp の CombatSystem, EntityHealth, project_combat_audit、skill_combat.hpp、projectile.hpp。peer/session の受付と開発用操作の結合は別担当|
|_Shared/Scripts/Combat/CombatAnimationTiming.cs|1–6|combat_system.hpp の CombatSystem.attack_request, update, cancel|
|_Shared/Scripts/Combat/CombatFaction.cs|1–14|combat_system.hpp の CombatFaction, EntityHealth, HealthTicket。予約前提・filter・commit/cancel の順序、世代・owner の照合。Unity Component.Ensure はホストの構築処理|
|_Shared/Scripts/Combat/CombatIdentity.cs|1–79|combat_system.hpp の CombatFaction, EntityHealth, HealthTicket。予約前提・filter・commit/cancel の順序、世代・owner の照合。Unity Component.Ensure はホストの構築処理|
|_Shared/Scripts/Combat/EntityHealth.cs|1–313|combat_system.hpp の CombatFaction, EntityHealth, HealthTicket。予約前提・filter・commit/cancel の順序、世代・owner の照合。Unity Component.Ensure はホストの構築処理|
|_Shared/Scripts/Combat/GuardianTelegraphTimeline.cs|1–127|guardian_ai.hpp と EnemyBrain の固定扇形・予告・硬直・世代。Timeline の受信側 watermark は既存 C# クライアントの責任|
|EnemyCombatTests.ResolveSpawnAreaFromGround_UsesLargestNonTriggerGroundBounds|NpcDirector.cs の旧散布範囲|担当 08 へ引き継ぎ。最大の非 trigger 床を選ぶケース。|
|EnemyCombatTests.ResolveSpawnAreaFromGround_PreservesSerializedFallbackWithoutGround|NpcDirector.cs の旧散布範囲|担当 08 へ引き継ぎ。床がない場合に既存範囲を保持するケース。|

## 実装・試験の境界

- BEHAVIOR.md の 4 資産の順は YAML の RefIds と一致。Enemy03 と TrailGuardian の同じグラフ・異なるコントローラーを確認した。Unity.Behavior のパッケージの EndBranch、StartNode、Tick、AwakeNode と親の defer が重なるフレームを BEHAVIOR.md に追記した。
- 05 が使う探索は 3D の距離²と後勝ち。プレイヤー近接の扇形は水平、PowerStrike の最近接比較は 3D の距離²と先勝ち。MeleeEnemy の攻撃戦略は到達距離に 0.5m を加え、微小距離には厳密な < を使う。Guardian の攻撃中は固定した予告の姿勢を使う。
- グラフ未設定でも HP・配置・初期抽選は個体とともに保ち、グラフの tick は副作用ゼロ。担当02 の world_pack.cpp は null を許容する修正を確認した。破損参照と null は区別する。実資産 pack の Unity 書き出しは未実測。
- 順序の供給契約は zone/README.md、enemy_brain.hpp の nearest_attackable、combat_system.hpp の apply_melee。07 の GatewayEntities が生成するプレイヤーと NPC の順序を 11 がそのまま渡す。07 所有の gateway_session_test.cpp に active / player ghost のテストあり。担当 08 所有の NpcDirector の旧来散布は 05 の EnemySpawner と別の入口。
- 08 の送信、09 の保存と placement lifecycle 検査、11 のブート・更新順・非同期 prefab 完了は、この担当の試験では実行しない。他担当の公開ヘッダへの追加宣言はゼロ。
- Unit test と実記録は別の証拠。PlayMode 採取・全5ファイルの照合は記録待ち。記録テストは一時定義・固定平面で、実シーンの移動軌跡、client 描画、実際の UDP やストレージを試験しない。

## 実行した検証

~~~powershell
$modules='-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;zone'
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-0506 -G Ninja $modules
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-0506/asan -G Ninja $modules -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug
foreach ($d in '/build/zone-0506','/build/zone-0506/asan') {
    ./server-cpp/tools/dev.ps1 cmake --build $d --parallel 3 --target enemy_graph_test combat_order_test enemy_combat_test behavior_replay
    ./server-cpp/tools/dev.ps1 ctest --test-dir $d -R ZoneEnemyCombat --output-on-failure
}
./server-cpp/tools/dev.ps1 /build/zone-0506/zone/behavior_replay server-cpp/zone/tests/behavior_analytic.json
~~~

通常は 100% tests passed, 0 tests failed out of 21（0.17秒）、ASan/UBSan は同 21/21（1.22秒）。
両方の 0506-build.log の warning: は 0 件。解析入力の再生は 4 frames matched。
Unity 記録ツールはコンテナの Roslyn でプロジェクトの Unity 6000.3.21f1 参照 DLL に対してコンパイルし、終了コード 0。
Newtonsoft.Json の netstandard 2.0 と Unity の参照 2.1 に関する CS1701 が 1 件。PlayMode 実行証拠は含まない。
記録ツールと asmdef の .meta はこの worker の書き込み対象外。共有ツリーに自動生成されたものが見えるため、他者の作業として保持した。


## Unity 実測と照合

BEHAVIOR_RECORD.md の PowerShell 手順で ZONE_BEHAVIOR_OUTPUT を空の出力先に設定し、PlayMode の EnemyBehaviorRecordingTests.Record を実行する。結果 XML の成功と JSON 5 本（各 80 フレーム）を確認し、同手順の foreach で各 JSON を behavior_replay に渡す。期待結果は 5 回とも 80 frames matched、終了コード 0。実記録との照合は記録待ち。

### 実 host の消費と配送

EntityHealth の damaged / died は host が消費して viewer への EntityDamaged / EntityDied と Combat.Damage / Combat.Death の監査へ渡す。PlayerCombatState の受傷フィルタを通し、Counter の再入による反射も消費する（PlayerCombatState.cs:199–240、ServerCombatSystem.cs:310–375）。回復と再生の HP の配送先は本人。Dodge は入力方向を優先し、可視者に通知する（ServerSkillCombatSystem.cs:330–343,400）。Guardian の予告・解放・取消と可視追加時の進行中 snapshot は TrailGuardianEnemy.cs:92,109,157,184 と GatewayConnector.cs:5169 に対応する。実 UDP で観測した項目と、20 本の behavior-v2 再生の結果は HOST_RECORD.md に記録した。
