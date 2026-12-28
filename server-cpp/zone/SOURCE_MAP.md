# 移植元と担当

Assets 相対パス。行数は空行・コメントを含む物理行。契約と担当番号は DESIGN.md に対応する。

|担当|ファイル|行数|
|---|---|---:|
|10|_Server/Scripts/Admin/AdminWorldRuntime.cs|1002|
|05|_Server/Scripts/Admin/EnemyRuntimeTuning.cs|39|
|11|_Server/Scripts/AgonesBridge.cs|133|
|01|_Server/Scripts/AssemblyInfo.cs|5|
|06|_Server/Scripts/Combat/CombatAuditProjection.cs|110|
|06|_Server/Scripts/Combat/PlayerCombatState.cs|425|
|06|_Server/Scripts/Combat/PlayerMeleeWindup.cs|53|
|06|_Server/Scripts/Combat/ServerSkillCombatSystem.cs|410|
|07/08|_Server/Scripts/GatewayConnector.cs|5660|
|09|_Server/Scripts/GuardianKillOutbox.cs|472|
|11|_Server/Scripts/Metrics/ZoneServerMetricsHttpServer.cs|130|
|08|_Server/Scripts/NetworkSendQueue.cs|113|
|05|_Server/Scripts/Npc/Behavior/AssemblyInfo.cs|3|
|05|_Server/Scripts/Npc/Behavior/EnemyAcquiresTargetCondition.cs|10|
|05|_Server/Scripts/Npc/Behavior/EnemyAcquireTargetAction.cs|20|
|05|_Server/Scripts/Npc/Behavior/EnemyAttackAction.cs|17|
|05|_Server/Scripts/Npc/Behavior/EnemyBehaviorActionBase.cs|25|
|05|_Server/Scripts/Npc/Behavior/EnemyBehaviorConditionBase.cs|13|
|05|_Server/Scripts/Npc/Behavior/EnemyBlackboard.cs|183|
|05|_Server/Scripts/Npc/Behavior/EnemyChaseAction.cs|12|
|05|_Server/Scripts/Npc/Behavior/EnemyDeadStopAction.cs|12|
|05|_Server/Scripts/Npc/Behavior/EnemyEnterChaseAction.cs|18|
|05|_Server/Scripts/Npc/Behavior/EnemyFallRecoveryAction.cs|12|
|05|_Server/Scripts/Npc/Behavior/EnemyHasFallenCondition.cs|10|
|05|_Server/Scripts/Npc/Behavior/EnemyIsAttackingCondition.cs|10|
|05|_Server/Scripts/Npc/Behavior/EnemyIsChasingCondition.cs|10|
|05|_Server/Scripts/Npc/Behavior/EnemyIsDeadCondition.cs|10|
|05|_Server/Scripts/Npc/Behavior/EnemyIsReturningCondition.cs|10|
|05|_Server/Scripts/Npc/Behavior/EnemyIsWanderingCondition.cs|10|
|05|_Server/Scripts/Npc/Behavior/EnemyMeleeAttackAction.cs|10|
|05|_Server/Scripts/Npc/Behavior/EnemyRangedAttackAction.cs|10|
|05|_Server/Scripts/Npc/Behavior/EnemyReactivePriorityComposite.cs|80|
|05|_Server/Scripts/Npc/Behavior/EnemyReturnAction.cs|12|
|05|_Server/Scripts/Npc/Behavior/EnemyWanderAction.cs|12|
|05|_Server/Scripts/Npc/Behavior/IEnemyReactiveBranch.cs|5|
|05|_Server/Scripts/Npc/EnemyBase.cs|894|
|05|_Server/Scripts/Npc/EnemyFieldDirector.cs|123|
|05|_Server/Scripts/Npc/EnemySpawner.cs|378|
|05|_Server/Scripts/Npc/IEnemyAttackStrategy.cs|8|
|05|_Server/Scripts/Npc/MeleeEnemy.cs|58|
|08|_Server/Scripts/Npc/NpcDirector.cs|308|
|06|_Server/Scripts/Npc/ProjectileMovement.cs|233|
|05|_Server/Scripts/Npc/RangedEnemy.cs|47|
|05|_Server/Scripts/Npc/TrailGuardianEnemy.cs|251|
|07|_Server/Scripts/Packets/GatewayControlPackets.cs|934|
|08|_Server/Scripts/Packets/QueuePackets.cs|35|
|09|_Server/Scripts/Progress/GatewayZoneEventTransportAdapter.cs|43|
|09|_Server/Scripts/Progress/ZoneDurableOutbox.cs|813|
|09|_Server/Scripts/Progress/ZoneGatherPermitRegistry.cs|795|
|09|_Server/Scripts/Progress/ZoneLifecycleAuthorityAdapters.cs|69|
|09|_Server/Scripts/Progress/ZoneLifecycleAuthorityRecord.cs|564|
|09|_Server/Scripts/Progress/ZoneLifecycleAuthorityRuntime.cs|1675|
|09|_Server/Scripts/Progress/ZoneLifecycleAuthoritySidecar.cs|456|
|09|_Server/Scripts/Progress/ZoneLifecycleRecoveryDiscovery.cs|309|
|09|_Server/Scripts/Progress/ZoneLifecycleRecoveryTransportCoordinator.cs|1162|
|09|_Server/Scripts/Progress/ZoneNormalCloseCoordinator.cs|311|
|09|_Server/Scripts/Progress/ZoneOutboxAdmissionCoordinator.cs|485|
|09|_Server/Scripts/Progress/ZoneOutboxEventSender.cs|275|
|09|_Server/Scripts/Progress/ZoneOutboxLeaseClient.cs|117|
|09|_Server/Scripts/Progress/ZoneOutboxLifecycleRegistry.cs|141|
|09|_Server/Scripts/Progress/ZoneOutboxRuntimeHost.cs|149|
|09|_Server/Scripts/Progress/ZoneOutboxStorageLocator.cs|120|
|09|_Server/Scripts/Progress/ZonePlacementOutboxRuntime.cs|2506|
|09|_Server/Scripts/Progress/ZoneProgressEvent.cs|193|
|09|_Server/Scripts/Progress/ZoneProgressPersistenceWorker.cs|143|
|09|_Server/Scripts/Progress/ZoneSourceRetirementCoordinator.cs|631|
|09|_Server/Scripts/Progress/ZoneTransferDrainCoordinator.cs|213|
|09|_Server/Scripts/Progress/ZoneTransferSkillCatalogFile.cs|33|
|09|_Server/Scripts/Progress/ZoneTransferSkillHandoffImportCoordinator.cs|49|
|11|_Server/Scripts/Protos/Zone.cs|1191|
|11|_Server/Scripts/Protos/ZoneGrpc.cs|197|
|11|_Server/Scripts/Server.cs|213|
|02|_Server/Scripts/ServerEntityStripPolicy.cs|47|
|01|_Server/Scripts/ServerZoneCoordinateOrigin.cs|133|
|08|_Server/Scripts/StarterTownEnemyOwnershipGuard.cs|69|
|08|_Server/Scripts/StarterTownZoneRouter.cs|319|
|08|_Server/Scripts/System/GhostEntitySystem.cs|756|
|06|_Server/Scripts/System/ServerCombatSystem.cs|707|
|04|_Server/Scripts/System/ServerMovementSystem.cs|586|
|08|_Server/Scripts/System/SpatialGrid.cs|83|
|08|_Server/Scripts/System/SpatiallyDistributedSelector.cs|147|
|11|_Server/Scripts/System/ZoneFrameSpanProbe.cs|88|
|08|_Server/Scripts/ZoneBoundaryTrigger.cs|522|
|11|_Server/Scripts/ZoneDrainController.cs|336|
|11|_Server/Scripts/ZoneManagerRegistrar.cs|237|
|10|_Shared/Scripts/Admin/AdminContracts.cs|306|
|10|_Shared/Scripts/Admin/AdminPackets.cs|69|
|02|_Shared/Scripts/AdminWorldSceneCatalog.cs|44|
|02|_Shared/Scripts/Adventure/AdventureTrailBuildSceneManifest.cs|36|
|02|_Shared/Scripts/Adventure/AdventureTrailNodeMarker.cs|29|
|02|_Shared/Scripts/Adventure/AdventureWorldLayout.cs|375|
|01|_Shared/Scripts/AssemblyInfo.cs|4|
|06|_Shared/Scripts/Combat/CombatAnimationTiming.cs|6|
|06|_Shared/Scripts/Combat/CombatFaction.cs|14|
|06|_Shared/Scripts/Combat/CombatIdentity.cs|79|
|06|_Shared/Scripts/Combat/EntityHealth.cs|313|
|06|_Shared/Scripts/Combat/GuardianTelegraphTimeline.cs|127|
|02|_Shared/Scripts/Enemy/AdminEnemyCatalog.cs|31|
|02|_Shared/Scripts/Enemy/EnemyAttackKind.cs|11|
|02|_Shared/Scripts/Enemy/EnemyDefinition.cs|180|
|02|_Shared/Scripts/Enemy/EnemyFieldLayout.cs|55|
|02|_Shared/Scripts/Enemy/VerificationAreaLayout.cs|61|
|11|_Shared/Scripts/LaunchArgs.cs|75|
|11|_Shared/Scripts/Logging/SeamlessEventLog.cs|490|
|11|_Shared/Scripts/Metrics/ZoneFramePhase.cs|67|
|11|_Shared/Scripts/Metrics/ZoneFrameSpan.cs|55|
|11|_Shared/Scripts/Metrics/ZoneServerMetrics.cs|469|
|11|_Shared/Scripts/Metrics/ZoneSourceRetirementDiagnostics.cs|112|
|11|_Shared/Scripts/NetworkEndpointConfig.cs|255|
|01|_Shared/Scripts/NetworkEntityManager.cs|142|
|02|_Shared/Scripts/NetworkEntitySpawner.cs|147|
|07|_Shared/Scripts/Networking/BoundedEventChannelPolicy.cs|255|
|01|_Shared/Scripts/Networking/LifecycleRecoveryWireProtocol.cs|933|
|01|_Shared/Scripts/Networking/ZoneCoordinateFrame.cs|69|
|01|_Shared/Scripts/Networking/ZoneTransferOrchestrationProtocol.cs|258|
|01|_Shared/Scripts/Networking/ZoneTransferSkillHandoffProtocol.cs|328|
|07|_Shared/Scripts/NetworkManagerBase.cs|307|
|07|_Shared/Scripts/Packets/AdminWorldSceneBindingPacket.cs|14|
|07|_Shared/Scripts/Packets/CombatPackets.cs|200|
|07|_Shared/Scripts/Packets/EntityPackets.cs|31|
|07|_Shared/Scripts/Packets/MovementPackets.cs|37|
|07|_Shared/Scripts/Packets/StarterTownServicePackets.cs|58|
|07|_Shared/Scripts/Packets/TradePackets.cs|101|
|07|_Shared/Scripts/Packets/ZoneTransferPackets.cs|34|
|04|_Shared/Scripts/Player/PlayerFallRecovery.cs|30|
|04|_Shared/Scripts/Player/PlayerMovement.cs|799|
|02|_Shared/Scripts/Player/PlayerSpawnConfigurationValidator.cs|24|
|02|_Shared/Scripts/Player/PlayerSpawnPoint.cs|13|
|02|_Shared/Scripts/Player/PlayerSpawnRuntimeConfiguration.cs|27|
|02|_Shared/Scripts/ServerTerrainStripper.cs|32|
|01|_Shared/Scripts/StarterTownGameplayCatalog.cs|146|
|11|_Shared/Scripts/ThrottledLog.cs|62|
|10|_Shared/Scripts/World/AdminBuiltinObjectFactory.cs|27|

## GatewayConnector.cs 内の所有境界

|担当|行|開始付近の責務|
|---|---:|---|
|07|1–565|型・セッション表・送信再試行状態、停止入口|
|08|566–727|drain と退避|
|07|728–1819|起動、固定周期、購読、入場受付・制御|
|07|1820–3406|制御再送、引継ぎ、非同期入場・設定|
|08|3407–3825|インタラクション、参加・NPC 管理|
|08|3826–4501|プレイヤー登録、退出、境界・開発コマンド|
|08|4502–5274|戦闘初期化、可視集合、配信|
|07|5275–5660|管理通知、照合・設定型|

## 担当別の移植元行数

01 = 2,018、02 = 1,112、04 = 1,415、05 = 2,312、06 = 2,477、07 = 5,601、08 = 4,382、09 = 11,724、10 = 1,404、11 = 4,110。03（物理アダプター）は04のクエリを参照する新規境界、12（結合）は各担当の成果物を使う。

## 集計

_Server 85 ファイル 29,218 行、_Shared/Scripts 48 ファイル 7,337 行。_Shared/ThirdParty/UnityChanSpringBone の 35 ファイルは外見・セットアップ用。ストリップ対象の型名は02が照合する。AssemblyInfo はテスト可視性契約として扱う。
