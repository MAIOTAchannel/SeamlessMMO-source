# Adventure Slice VS-09 検証報告

作成日: 2026-09-12（Asia/Tokyo）
対象: `codex/adventure-vs09-validation` の検証差分

## 結論

Gateway の保存・CAS・再送、固定 Node の Zone 検証、プロトコル framing、守護者時間、
scene/route、および既存の Adventure E2E は既存テストで直接検証済みであることを、テスト名と
assert 内容まで確認した。VS-08 から残っていた UI の「名前だけの」検証3件を実経路テストへ
補強し、共有 PostgreSQL/Redis を使う二 Gateway の同一 user 競合境界も実プロセス E2E で追加した。

ただし、この時点では実 Unity client による M-01〜M-08 と初見プレイテストは VS-10 の作業であり、
本報告で合格扱いにはしない。FakeZone E2E は実 Unity client の代用ではない。

## 今回追加した自動試験

| 試験 | 実行経路と直接 assert |
| --- | --- |
| `CraftingModalRow_Click_SendsFixedStationAdventureRequestToPeer` | `WorldInteractionPresenter.RenderCrafting` が生成した `HudRow.Clicked` を押し、loopback Gateway peer が `AdventureInteractionRequestPacket` を受信すること、固定 crafting NodeId/kind/permit/zone/transfer世代、legacy `CraftRequestPacket` 0件を確認する。 |
| `BagArmorRow_Click_SendsAdventureEquipRequestForNonShopDisplayCatalogArmor` | shop catalog に入れない `armor_trail` を display catalog と inventory slot だけで投入し、`BagMenuPage` の実行 row click が permit 付き `EquipmentEquipRequestPacket`（slot 6、sequence 1）を peer へ送ることを確認する。 |
| `RebuildWorldInteractions_VillageToGrasslandToNormal_ReplacesActiveRuntimeHierarchy` | marker と layout を実際に構成して `RebuildWorldInteractions` を village → grassland → normal の順に呼び、各 zone の active runtime marker と target、および通常モードの legacy runtime primitives だけが active であることを確認する。 |
| `ConcurrentSameUserAdventureRequestAcrossGateways_RejectsSecondOwnerAndResyncsOneCommittedReward` | Gateway 0 の grassland gather と並行して Gateway 1 へ同一 user の session admission を送る。shared ownership/presence fence が第2 sessionを拒否すること、同一 packet の G0 再送で `Gathered` 終端結果が2件返る一方 iron ore は1件のままであること、切断後の Gateway 1 再接続が共有 PostgreSQL snapshot の iron ore 1件を復元することを確認する。 |

いずれも product の test-only public API は追加せず、既存 private 実行経路は Reflection で到達し、
LiteNetLib のローカル capture peer で送信結果を読んでいる。

## AC 対応

| AC | 自動化済みの直接証跡 | 実クライアント/手動が必要な残り |
| --- | --- | --- |
| AC-01 | `QuestServiceTests.AdventurePreparation_TracksAllFiveObjectivesInAnyOrderAfterAcceptance`、`AdventureTrailUiPresentationTests.QuestSign_UsesAuthoritativeTwoQuestAdventureSnapshotsInCatalogOrder` | 新規ユーザーの NPC 受注から最終報告までの実画面通しは M-01。 |
| AC-02 | `CombatStatsPublicationTests.DelayedFailedSave_TransferReadyPublishesCommittedDefenseThenRollbackConverges`、combat/packet roundtrip tests | 同一敵への実被ダメージ表示、再ログイン後表示は M-02。 |
| AC-03 | `TrailGuardianAttackStateMachineTests.ControlledClock_WindupReleaseRecoveryCooldownAndWhiffFollowGuardianContract`、`GuardianTelegraphTimelineTests.Timeline_IgnoresDuplicateAndOutOfOrderPacketsAcrossSpawnGenerations` | 実視認性、音、Guard/Dodge 操作と録画は M-01/M-07。 |
| AC-04 | `QuestServiceTests.AdventureEvents_IgnorePreAcceptanceFailuresAndWrongTargets`、`AdventureOperationStateMachineTests.TerminalSuccess_ReplaysExactlyOnceForTheSameSequenceAndFingerprint`、`AuthToGatewayE2ETests.AdventureTrailNearGather_IsVerifiedByCurrentZone_AndCommitsOnce` | 実 UI での失敗理由表示は M-05。 |
| AC-05 | `QuestServiceTests.AdventureRequesterAndPrerequisite_RequireTheSameRequesterAndClaimedPreparation`、`QuestServiceTests.AdventureQuests_CannotBeAbandonedWhileLegacyQuestStillCan` | NPC UI での拒否理由/報告操作は M-01。 |
| AC-06 | `AdventureOperationCoordinationTests.SaveFailure_RollsBackServicesAndAdventureStateSoTheSameSequenceCanRetry`、`TwoCoordinators_ConcurrentSameOperationPersistsTheRewardOnceAndSecondReplays`、`CasConflict_ReevaluatesPureBusinessOnceFromLatestSnapshotThenCommits`、`MultiGatewayE2ETests.ConcurrentSameUserAdventureRequestAcrossGateways_RejectsSecondOwnerAndResyncsOneCommittedReward` | 同一 user の二つの有効 session/permit を作ることは ownership/presence admission fence により仕様上不可能。実プロセス E2E は同一 packet 再送の終端2件/報酬1件と Gateway 跨ぎ復元を、coordinator 試験は二つの有効 coordinator の CAS 競合を直接再現する。 |
| AC-07 | `AdventureWorldLayoutTests.ZoneInteractionValidator_RejectsUntrustedOrInvalidState`（far/wrong-zone/dead/stale-transfer/other-session/fake node）、`AuthToGatewayE2ETests.AdventureTrailZoneRejection_ConsumesTheClientOperationAndAllowsTheNextSequence` | Unity Zone の実 Collider/地形に対する実移動は M-08。 |
| AC-08 | `AdventureOperationCoordinationTests.LoginAndUnload_RestoreAdventureStateAndReplayWithoutReexecutingBusiness`、`AdventureOperationStateMachineTests.DeterministicBusinessFailure_IsTerminalAndReplaysButSaveFailureLeavesSequenceRetryable` | 死亡、満杯、破棄、切断を実 client で回復する M-04/M-05。 |
| AC-09 | `AdventureTrailUiPresentationTests.QuestSign_ChangesFromProgressToReportAndNextPreview`、`AdventureTrailWorldSceneTests.ClientAndServers_HaveMatchingNodesAndDedicatedAuthoritativeTopology` | 二人の実 client で個人会話/標識と shared guardian respawn を確認する M-06。 |
| AC-10 | `AdventureOperationStateMachineTests.LegacyJson_UsesDefaultAdventureStateWithoutChangingSchemaVersion`、`ProtocolHandshakeTests.LegacyOrTruncatedFrame_IsRejectedBeforePacketParsing`、`ProtocolHandshakeTests.BadMagicAndVersionMismatch_AreRejected`、`GatewayPortBoundaryTests.MatchingProtocolFrame_IsAcceptedBeforeSessionPackets`、`GatewayPortBoundaryTests.PreviousV4ClientFrame_IsDisconnectedBeforeTypedSessionHelloCanBeRead`、`GatewayPortBoundaryTests.VersionMismatchAndBadMagicAndTruncatedFrames_AreDisconnected`、`AuthToGatewayE2ETests.OldV1ZoneFrame_IsDisconnectedBeforeGatewayHelloCanBeDeserialized` | parser と実 Gateway port の双方で、同版接続受理・旧版/不正 frame の typed packet 前拒否を確認する。 |
| AC-11 | `AdventureTrailWorldSceneTests.ClientAndServers_HaveMatchingNodesAndDedicatedAuthoritativeTopology`、`AdventureTrailRouteSurveyTests.Survey_FindsAtLeastOneContinuousRouteAndEveryReportedEdgePasses`、今回の `RebuildWorldInteractions_VillageToGrasslandToNormal_ReplacesActiveRuntimeHierarchy` | 実 client の境界移動は M-08。 |
| AC-12 | なし（自動化対象外） | 初見3〜5人の観察・聞き取り。 |

## 必須障害・互換ケースの棚卸し

| ケース | 直接再現する試験 | assert の要点 |
| --- | --- | --- |
| 同じ要求の再送 | `AdventureOperationStateMachineTests.TerminalSuccess_ReplaysExactlyOnceForTheSameSequenceAndFingerprint`、`AuthToGatewayE2ETests.AdventureTrailNearGather_IsVerifiedByCurrentZone_AndCommitsOnce`、`MultiGatewayE2ETests.ConcurrentSameUserAdventureRequestAcrossGateways_RejectsSecondOwnerAndResyncsOneCommittedReward` | callback/報酬を再実行せず、同じ終端結果を返す。multi-Gateway E2E は G0 に同一 packet を再送し、`Gathered` 結果2件と iron ore 1件を直接 assert する。 |
| 保存失敗 | `AdventureOperationCoordinationTests.SaveFailure_RollsBackServicesAndAdventureStateSoTheSameSequenceCanRetry` | EXP、watermark、cooldown が部分確定せず、同じ sequence が再試行可能。 |
| CAS競合 | `AdventureOperationCoordinationTests.CasConflict_ReevaluatesPureBusinessOnceFromLatestSnapshotThenCommits`、`RepeatedCasConflict_StopsAfterOneBusinessReevaluationAndRollsBackToLatest` | 最新 baseline から一度だけ再評価し、反復競合では rollback。 |
| 転送途中/古い Zone | `CombatStatsPublicationTests.DelayedFailedSave_TransferReadyPublishesCommittedDefenseThenRollbackConverges`、`AuthToGatewayE2ETests.NormalAdventureNormalTransfer_EnablesAndThenExplicitlyClearsAdventurePermit`、`TrailGuardianSpawnKill_UsesCurrentZoneOwnershipAndSpawnGeneration` | 未確定 defense を公開せず、transfer 後の旧 Zone guardian 通知を拒否。 |
| 二 Gateway 同時要求 | `MultiGatewayE2ETests.ConcurrentSameUserAdventureRequestAcrossGateways_RejectsSecondOwnerAndResyncsOneCommittedReward`、`AdventureOperationCoordinationTests.TwoCoordinators_ConcurrentSameOperationPersistsTheRewardOnceAndSecondReplays` | 実 Gateway は同一 user の第2 session を admission fence で拒否し、G0だけが `Gathered`/iron ore 1件を commit、切断後G1が同じPostgreSQL snapshotを復元する。二つの有効 coordinator の同一 operation CAS競合は unit で30 EXPが一度だけ保存され、後者が replayすることを直接確認。 |
| protocol mismatch / 旧形式拒否 / 同版成功 | `ProtocolHandshakeTests.CurrentFrame_UsesFixedMagicAndVersion`、`LegacyOrTruncatedFrame_IsRejectedBeforePacketParsing`、`BadMagicAndVersionMismatch_AreRejected`、`PreviousBindingAckVersion4_IsRejectedBeforeAnyTypedPacketCanBeParsed`、`GatewayPortBoundaryTests.MatchingProtocolFrame_IsAcceptedBeforeSessionPackets`、`GatewayPortBoundaryTests.OldSessionPacketWithoutProtocolFrame_IsDisconnected`、`GatewayPortBoundaryTests.PreviousV4ClientFrame_IsDisconnectedBeforeTypedSessionHelloCanBeRead`、`GatewayPortBoundaryTests.VersionMismatchAndBadMagicAndTruncatedFrames_AreDisconnected`、`AuthToGatewayE2ETests.OldV1ZoneFrame_IsDisconnectedBeforeGatewayHelloCanBeDeserialized` | parser に加え実 Gateway client port で同版 frame は session packet 前に接続維持、無frame/旧V4/異版/bad magic/短縮 frame は typed SessionHello 前に切断される。旧V1 Zone も GatewayHello 前に切断される。 |
| packet roundtrip | `AdventureOperationProtocolTests.ZoneRequestAndResult_RoundTrip_AllFencingFields`、`EquipmentRequests_RoundTrip_AdventureFencingFields`、Unity `AdventureOperationProtocolTests.ZoneRequestAndResult_RoundTrip_VerifiedFields` | NodeId、permit、execution、sequence、session、zone instance、transfer generation を保持。 |

## 実行記録

2026-09-12 に次を実行した。

```powershell
dotnet restore backend/gateway/E2ETests/E2ETests.csproj --verbosity minimal
dotnet build backend/gateway/E2ETests/E2ETests.csproj -c Release --no-restore --verbosity minimal
dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~AdventureOperation" --logger "console;verbosity=normal"
dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --no-build --no-restore --filter "FullyQualifiedName~ProtocolHandshake" --logger "console;verbosity=normal"
dotnet test backend/gateway/E2ETests/E2ETests.csproj -c Release --no-build --no-restore --filter "FullyQualifiedName~ConcurrentSameUserAdventureRequestAcrossGateways" --logger "console;verbosity=normal"
```

restore/build は `0 warning / 0 error` で成功した。追加 multi-Gateway E2E は Docker の PostgreSQL/Redis と
実 Gateway 2台・ZoneManager 2台で実行し、同一 packet 再送 assert を含め **1件成功**（7.90秒）だった。今回実行した
`AdventureOperation` filter の Gateway test は **55件成功**（0.63秒）、`ProtocolHandshake` filter は **4件成功**（0.50秒）
だった（Gateway test の restore 時には既存共有 `LaunchArgs.cs` に CS8625 warning が1件出る）。

最終確認として root が Unity を直接実行し、追加 UI target は **12/12成功**、Unity EditMode 全体は
**542/542成功**を確認した。Gateway test 全体は **689/689成功**（既存共有 `LaunchArgs.cs` の CS8625 warning 1件）、
E2E 全体は従来53件と今回追加1件を含む **54/54成功**（3分51秒）だった。一時 route asset の残存は **0件**で、
最終 `git diff --check` と status は clean である。Unity.exe / Unity helper CLI は本担当では実行せず、上記 Unity
最終結果は root の direct 実行による。

## 未自動化と残るリスク

- 同一 user の二 Gateway が**ともに有効な** Adventure request を同時受付するケースは、production の
  ownership/presence admission fence が第2 sessionを業務 handler 前に拒否するため、意図的に生成不能である。
  追加 E2E はその拒否・単独 commit・G1復元を検証し、二つの有効 coordinator が同一 snapshot をCAS競合する
  場合は unit が直接検証する。模擬 E2E を実クライアントの代用にはしない。
- FakeZone は Unity client/Zone を代替しない。M-01〜M-08、特に二人接続、ネットワーク遅延、UI の視認性、
  respawn/切断復旧は VS-10 の実受入で記録する。
- AC-12 のプレイテストは自動化できない。
