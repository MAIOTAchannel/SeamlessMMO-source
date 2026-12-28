# 互換性の照合台帳

## 既存 E2E 全ケースの責任範囲

フィルタは各行を `FullyQualifiedName~クラス名.メソッド名` として指定する。件数は InlineData を展開。ステージは検査目的を表し、共有クラスタが起動する依存プロセスも用意する。

|検査段階|クラス|メソッド|件数|
|---|---|---|---:|
|1 起動・境界|GatewayPortBoundaryTests|InboundConnectionsToTheZonePortAreRefused|1|
|1 起動・境界|GatewayPortBoundaryTests|TheGatewayListensOnSeparatePortsForClientsAndZones|1|
|1 起動・境界|GatewayPortBoundaryTests|ZoneRegistrationOnTheClientPortIsRefused|1|
|1 起動・境界|GatewayProgressStartupE2ETests|InvalidProgressTimeout_ExitsBeforeListening|10|
|1 起動・境界|GatewayRemoteArtifactStartupE2ETests|LegacyDatabaseEnvironment_IsRejectedBeforeListen_WithoutLoggingItsValue|3|
|1 起動・境界|GatewayRemoteArtifactStartupE2ETests|NonRemoteMode_IsRejectedBeforeListen|3|
|2 認証・入場|AuthToGatewayE2ETests|ClaimingAnotherUsersIdIsRejected|1|
|2 認証・入場|AuthToGatewayE2ETests|TamperedAndExpiredTokensAreRejected|1|
|2 認証・入場|AuthToGatewayE2ETests|ValidTokenAndRegisteredZoneEstablishASession|1|
|3 配置|AuthToGatewayE2ETests|SessionIsRejectedWhenNoZoneIsRegistered|1|
|3 配置|AuthToGatewayE2ETests|TwoClientsCanJoinTheSameZone|1|
|3 配置|AuthToGatewayE2ETests|ZoneThatPresentsAWrongSecretIsDisconnectedByTheGateway|1|
|3 配置|AuthToGatewayE2ETests|ZoneWithAWrongServerSecretIsRejectedAndDisconnected|1|
|3 配置|UnityAuthSessionE2ETests|UnityAuthClient_V2SessionJoinsRemoteZone|1|
|4 転送・中継|AuthToGatewayE2ETests|ActiveZoneMovementSnapshotReachesTheClient|1|
|4 転送・中継|AuthToGatewayE2ETests|LegacyTransferReady_IsIgnoredInRemoteProgressMode|1|
|4 転送・中継|AuthToGatewayE2ETests|NormalAdventureNormalTransfer_EnablesAndThenExplicitlyClearsAdventurePermit|1|
|4 転送・中継|AuthToGatewayE2ETests|SeamlessTransferMovesTheSessionToTheOtherZone|1|
|4 転送・中継|AuthToGatewayE2ETests|SnapshotBeforeTransferReadyIsDroppedWhileControlPayloadOrderIsPreserved|1|
|4 転送・中継|AuthToGatewayE2ETests|StaleMovementSnapshotTransferSequenceIsDropped|1|
|4 転送・中継|AuthToGatewayE2ETests|StaleZoneBindingAcknowledgementCannotReleaseNewZonePayload|1|
|4 転送・中継|AuthToGatewayE2ETests|UnacknowledgedZoneBindingFailsClosedAtAcknowledgementDeadline|1|
|4 転送・中継|AuthToGatewayE2ETests|UnacknowledgedZoneBindingPayloadBufferFailsClosedAtCap|1|
|4 転送・中継|AuthToGatewayE2ETests|ZoneCoordinateFrames_TranslatePrewarmTransferNpcAndGhostAtNonzeroOrigins|1|
|4 転送・中継|AuthToGatewayE2ETests|ZoneTargetedPayloadCannotForgeGatewayOnlyZoneBinding|1|
|4 転送・中継|AuthToGatewayE2ETests|ZoneTransfer_RoundTripsWithPositionAndVelocity|1|
|5 Remote・ゲーム|AdventureTrailRemoteE2ETests|FullAdventureJourney_Permit_Gather_Craft_Equip_QuestReport_GuardianKill_30EXP|1|
|5 Remote・ゲーム|AuthToGatewayE2ETests|AdventureTrailLegacyGatherCraftAcceptAndClaim_CannotBypassZoneVerification|1|
|5 Remote・ゲーム|AuthToGatewayE2ETests|AdventureTrailNearGather_IsVerifiedByCurrentZone_AndCommitsOnce|1|
|5 Remote・ゲーム|AuthToGatewayE2ETests|AdventureTrailZoneRejection_DoesNotConsumeTheSequenceAndAllowsTheNextOperation|1|
|5 Remote・ゲーム|AuthToGatewayE2ETests|DisconnectingNotifiesTheZoneAndReconnectingRestoresProgress|1|
|5 Remote・ゲーム|AuthToGatewayE2ETests|ReadyAndFullySyncedNormalSession_GetsAnExplicitDisabledAdventurePermit|1|
|5 Remote・ゲーム|AuthToGatewayE2ETests|SkillUse_ZoneSuccess_ConfirmsCooldownBackToClient|1|
|5 Remote・ゲーム|AuthToGatewayE2ETests|ZoneQuestKillEvent_ReachesTheProductionProgressTransaction|1|
|5 Remote・ゲーム|GatewayProgressTimeoutE2ETests|RemoteGateway_LogsTheDefaultProgressTimeoutsWhenUnset|1|
|5 Remote・ゲーム|GatewayProgressTimeoutE2ETests|RemoteGateway_UsesTheClientQueueTimeoutWithoutChangingTheOtherTwo|1|
|5 Remote・ゲーム|GatewayProgressTimeoutE2ETests|RemoteGateway_UsesTheRequestAndCoordinatorQueueTimeoutsWithoutChangingTheClientQueue|1|
|6 管理|AdminBuildConfigurationE2ETests|GatewayStartsWithoutBuildQueueAndReturnsBuildUnavailable|1|
|6 管理|AdminClientE2ETests|AdminCapabilitiesRequireServerAllowlistEvenWhenClientClaimsAdminIdentity|1|
|6 管理|AdminClientE2ETests|AuthorizedAdminCanListPhysicalInstancesAndMoveThroughExistingTransfer|1|
|6 管理|AdminPersistenceE2ETests|AuthorizedAdminRejectsForgedZoneNonceAndPersistsImmutableBuildInput|1|
|6 管理|AdminTopologyTransferE2ETests|AuthorizedAdminDiscoversAndTransfersToUnconnectedRuntimeTopologyZone|1|
|6 管理|AdminZoneRegister3E2ETests|ZoneRegister3PublishesExactBootFenceAndReceivesAdminCommand|1|
|6 管理|AdminZoneRegister3E2ETests|ZoneRegister3RejectsInvalidProtocolOrBootIdentity|2|
|8 分散・障害|MultiGatewayE2ETests|ConcurrentSameUserAdventureRequestAcrossGateways_RejectsSecondOwnerAndResyncsOneCommittedReward|1|
|8 分散・障害|MultiGatewayE2ETests|GhostUpdateAndRemoveCrossGatewaysWhenEachZoneIsLocalToOnlyOneGateway|1|
|8 分散・障害|MultiGatewayE2ETests|IndividuallyRestartedGatewayAndZoneManagerReceiveNewProcesses|1|
|8 分散・障害|MultiGatewayE2ETests|StickyUdpFlowsAreDistributedAndEachSessionReachesItsSelectedGateway|1|
|8 分散・障害|MultiGatewayE2ETests|TwoGatewaysAndTwoZoneManagers_StartWithSharedExternalStores|1|
|8 分散・障害|Phase6FailureE2ETests|RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart|1|
|8 分散・障害|Phase6FailureE2ETests|RestartedZoneManagerRetainsSharedRegistryAndGhostTopologyContinuity|1|
|8 分散・障害|Phase6RealtimeE2ETests|ClientsOnTwoGateways_ReceiveScopedRealtimeStateAndTargetedPackets|1|
|公開 DLL のみ|GatewayRemoteArtifactClosureE2ETests|ReleaseRemoteGateway_HasNoLegacyDatabaseAssemblyOrTypeReference|1|
|周辺サービス|AuthMetricsE2ETests|LoginHistogram_CoversTheSloThreshold_AndRateLimitingHasItsOwnOutcome|1|
|周辺サービス|AuthToGatewayE2ETests|LoginWithAWrongPasswordFailsWithoutRevealingTheAccount|1|
|周辺サービス|AuthToGatewayE2ETests|RegisterAndEachNewLoginIssueDistinctStableAuthSessionIds|1|
|周辺サービス|AuthToGatewayE2ETests|RegisterThenLoginIssuesAUsableToken|1|
|周辺サービス|AuthToGatewayE2ETests|RepeatedFailuresAreRateLimited|1|
|周辺サービス|ProgressCatalogPathE2ETests|DefaultRewardCatalogLoadsBesideExecutableFromUnrelatedWorkingDirectory|1|
|周辺サービス|UnityAuthClientE2ETests|AuthClient_AutoRegisterThenLoginSucceedsAgainstAuthServer|1|
|周辺サービス|UnityAuthClientE2ETests|AuthClient_RegisterAndLoginSucceedAgainstAuthServer|1|
|周辺サービス|UnityAuthClientE2ETests|AuthClient_ReportsCallerCancellationSeparately|1|
|周辺サービス|UnityAuthClientE2ETests|AuthClient_TimeoutIsFiniteAndTheNextLoginCanRetry|1|
|周辺サービス|ZoneReservationE2ETests|EmptyGetZone_LeavesAReservationBehind|1|
|周辺サービス|ZoneReservationE2ETests|ExpiredZones_AreSweptWithoutAnyoneCallingTheApi|1|
|周辺サービス|ZoneReservationE2ETests|ReleaseZone_RemovesTheReservationInsteadOfMovingIt|1|
|周辺サービス|ZoneReservationE2ETests|ReleaseZone_WithoutSessionId_IsANoOp|1|
|条件付き実機・OS|AdminUnityArtifactTests|BuiltUnityServerAppliesEditsReplicatesToLateJoinerAndRestoresSavedVersion|1|
|条件付き実機・OS|PortOwnershipE2ETests|Cluster_StartsOnAnotherPortWhenTheZoneManagerPortIsTaken|1|
|条件付き実機・OS|PortOwnershipE2ETests|WaitForTcpPort_RefusesAPortThatAnotherProcessAnswers|1|

合計 84 件。内訳 1 起動・境界 19 件、2 認証・入場 3 件、3 配置 5 件、4 転送・中継 12 件、5 Remote・ゲーム 11 件、6 管理 8 件、8 分散・障害 8 件、公開 DLL のみ 1 件、周辺サービス 14 件、条件付き実機・OS 3 件。

## 非同期と共有箇所

各欄は物理行。await/async は処理境界、その他は同期プリミティブの移植箇所（コメントを除く字句検索）。入れ子の非同期処理は外側の要求と同じキャンセル・世代を引き継ぐ。

|ソース|Task.Run|async 宣言|ConcurrentQueue|lock|SemaphoreSlim|Interlocked|
|---|---|---|---|---|---|---|
|AdminWorldStore.cs||||57, 97, 114, 132|||
|FriendProgressClient.cs||47|||20, 30|53, 79|
|GatewayAdventureRemoteOperations.cs||||||33|
|GatewayEntityIdGenerator.cs||||81, 118|||
|GatewayExecutableRun.cs||||||108, 133, 134, 322|
|GatewayFreshAuthPlacementDrainCoordinator.cs||||78, 79, 86, 97, 108, 117, 118, 148, 163, 183, 206, 216, 228, 242, 252, 283||25, 32, 34, 283|
|GatewayGatherPermitCoordinator.cs||||154, 182, 198, 213, 226, 238, 304, 322, 334, 358, 379, 388, 408, 442, 455, 468, 551, 566, 588, 600, 621, 698||107, 142, 696|
|GatewayGatherPermitRecoveryCoordinator.cs||||||101, 122, 123, 132, 441|
|GatewayLifecycleRecoveryBootstrapCoordinator.cs||||||200, 1789|
|GatewayNormalReplacementCoordinator.cs||||213, 214, 215, 219, 223, 229, 255, 289, 322, 334, 338, 359, 393, 405, 431, 444, 496, 520, 585, 617, 625, 638, 643, 657, 680, 765, 919||190, 193, 916|
|GatewayNormalReplacementLocalRuntime.cs||||77, 122, 130, 138, 159, 193||55, 191|
|GatewayServer.cs|5340|7451, 7841, 7974|460, 486|||3740, 3798, 4382, 6180, 6192, 6193, 7192|
|GatewayTransferPlacementCoordinator.cs||211, 212, 213|43|55, 74, 87, 97, 111, 120, 130, 144, 154, 166, 176, 188, 198, 201, 204, 205, 206, 207, 209, 211, 212, 213, 221||221, 234, 235|
|GatewayZoneEventRuntime.cs||||42, 43, 44, 164, 185, 194, 214, 248, 261, 291, 320, 326, 349, 366, 379, 400, 426, 446, 458, 473, 491, 508, 515||76, 113, 516|
|GuildProgressClient.cs||80|||26, 43|87, 115|
|GuildRealtime.cs|||60|196, 217||64, 65, 71, 74, 76, 77, 90, 94, 97, 108|
|IGuildInviteStore.cs||||87, 107, 132, 155, 162, 171, 200, 209, 222|||
|IGuildStore.cs||||212, 217, 222, 248, 277, 317, 322, 327, 333, 338, 359, 411, 421|||
|IPartyStore.cs||||222, 227, 232, 254, 287, 331, 354, 370, 375, 393, 398, 416, 421|||
|ISessionDirectory.cs||||39, 47, 55, 63, 75|||
|ISessionOwnershipStore.cs||||186, 218, 256, 298, 314, 329|||
|LifecycleRecoveryProgressClient.cs||93, 648||634, 675, 691, 704||76, 90, 122|
|NormalProgressClient.cs||374|||38, 51|377, 379, 426|
|PartyRealtime.cs|||110|||124, 140, 142|
|ProgressEventClient.cs||36, 71|||14, 28|67, 159|
|RedisRealtime.cs|||213|732, 744, 755, 766||231, 249, 259, 270|
|RemoteFriendRuntime.cs||47|22|37, 62, 71, 75||11, 75|
|RemoteGatewayAdmissionBridge.cs||602, 632, 678, 693|254, 255, 256|308, 334, 353, 389, 415, 432, 447, 532, 567, 579, 590, 608, 715, 720, 730, 748, 757, 763, 791, 804, 818, 836, 849, 862||138, 149, 156, 159, 160, 270, 273, 779, 787, 832|
|RemoteGuildCoordinator.cs||69, 137, 177, 205, 247||87, 112, 192, 234, 249, 252, 257|40|54|
|RemoteGuildGatewayBridge.cs||254, 632|63, 553|178, 195, 219, 225, 243, 283, 296, 308, 602, 623, 645, 654, 669||19, 24, 306, 361, 366, 369, 667, 740|
|RemoteProgressCommandBridge.cs||53|14|33, 60, 73, 85||77, 83, 104|
|RemoteProgressCoordinator.cs||315, 400, 492, 515, 521, 524, 1069||335, 357, 370, 381, 388, 424, 437, 470, 479, 484, 547, 598, 608, 643, 671, 689, 701, 720, 747, 752, 773, 821, 828, 833, 843, 861, 868, 884, 902, 920, 936, 950, 964, 987, 997, 1008, 1013, 1028, 1047, 1061, 1071, 1075, 1080, 1087|76|121, 139, 155, 166, 192, 199, 221, 228, 249, 254, 275, 276|
|RemoteZonePlacementAdmissionBridge.cs||378|100|136, 143, 187, 208, 242, 265, 280, 289, 305, 320, 325, 333, 351, 365, 373, 404, 520||124, 338, 359, 412, 517, 532|
|SkillExecutionCoordinator.cs||||55, 71, 97, 139, 177, 193, 211, 216, 221, 229, 237||94|
|ZoneEventTransportBridge.cs||68|40|55, 102, 114, 148|36|146, 169, 175, 179|
|ZoneOutboxLeaseValidationClient.cs||28, 56|||15, 20|45, 62|

## HTTP の呼び先

各クライアントは別の容量枠を持つ。上限、JSON の型、認証ヘッダ、レスポンスサイズ、ステータスの対応を該当メソッドごとに移す。

|ファイル|ルート（定数を含む使用行）|
|---|---|
|FriendProgressClient.cs|38 `/api/friends/command`<br>44 `/api/friends/read`|
|GuildProgressClient.cs|48 `/api/guild/create`<br>49 `/api/guild/accept-invite`<br>50 `/api/guild/leave`<br>51 `/api/guild/kick`<br>57 `/api/guild/recorded-command`<br>61 `/api/guild/own-snapshot`<br>62 `/api/guild/invite-eligibility`|
|LifecycleRecoveryProgressClient.cs|38 `/api/progress/lifecycle-recovery/claims/create`<br>41 `/api/progress/lifecycle-recovery/claims/current-consumer`<br>44 `/api/progress/lifecycle-recovery/claims/checkpoint`<br>46 `/api/progress/lifecycle-recovery/claims/takeover`<br>48 `/api/progress/lifecycle-recovery/claims/terminal-cleanup-takeover`<br>50 `/api/progress/lifecycle-recovery/claims/complete`<br>52 `/api/progress/lifecycle-recovery/completions/query`<br>55 `/api/progress/lifecycle-recovery/lifecycle/inspect`<br>57 `/api/progress/lifecycle-recovery/lifecycle/advance-close`<br>59 `/api/progress/lifecycle-recovery/lifecycle/advance-switch`<br>61 `/api/progress/lifecycle-recovery/lifecycle/prepared-cancel`<br>64 `/api/progress/lifecycle-recovery/recovered-events/lease`<br>66 `/api/progress/lifecycle-recovery/recovered-events/submit`<br>68 `/api/progress/lifecycle-recovery/recovered-gather/lease`<br>70 `/api/progress/lifecycle-recovery/recovered-gather/query`|
|NormalProgressClient.cs|66 `/api/progress/normal/session`<br>74 `/api/progress/normal/query`<br>83 `/api/progress/normal/command`<br>109 `/api/progress/normal/command`<br>124 `/api/progress/normal/recorded-command`<br>139 `/api/progress/normal/recovered-gather`<br>152 `/api/progress/placements/prepared/cancel`<br>161 `/api/progress/placements/orphan/close`<br>165 `/api/progress/placements/prepare`<br>168 `/api/progress/placements/activate`<br>175 `/api/progress/placements/close`<br>185 `/api/progress/placements/switch`<br>201 `/api/progress/invalidations/ack`<br>201 `/api/progress/invalidations/read`|
|ProgressEventClient.cs|53 `/api/progress/events`|
|ZoneOutboxLeaseValidationClient.cs|37 `/internal/zone-outbox-leases/validate`|

## Redis のキー生成・スクリプト台帳

Lua の入力順・返信の要素順・ミリ秒丸めは同じファイルの呼び出し側も参照。Lua は名前の重複をファイルと行で区別する。

|ソース|スクリプトまたはキー構築箇所|
|---|---|
|GuildRealtime.cs|189 `_channel = RedisChannel.Literal(prefix + ":realtime:guild");`|
|PartyRealtime.cs|116 `_channel = RedisChannel.Literal((prefix ?? throw new ArgumentNullException(nameof(prefix))) + ":realtime:party");`|
|RedisGhostTopology.cs|50 `private const string AcquireScript`<br>59 `private const string RenewScript`<br>64 `private const string ReleaseScript`<br>68 `private const string GetLeaseScript`<br>75 `private const string PublishScript`<br>81 `private const string RequestScript`<br>96 `_root = requiredPrefix + ":{zone-registry}:ghost-topology";`<br>106 `[_registryKey, EpochKey(role, zone.ZoneId), LeaseKey(role, zone.ZoneId), _root + ":fence"],`<br>246 `private RedisKey EpochKey(GhostLeaseRole role, int zoneId) => $"{_root}:epoch:{role}:{zoneId}";`<br>247 `private RedisKey LeaseKey(GhostLeaseRole role, int zoneId) => $"{_root}:lease:{role}:{zoneId}";`<br>248 `private RedisKey BusKey(int zoneId) => $"{_root}:bus:{zoneId}";`<br>249 `private RedisKey ControlKey(int zoneId) => $"{_root}:control:{zoneId}";`<br>250 `private RedisKey RouteTargetsKey(int zoneId) => $"{_root}:route-targets:{zoneId}";`<br>252 `$"{_root}:request:{request.SourceZoneId}:{request.SourceZoneGeneration}:{request.SourceRelayFence}:{request.TargetZoneId}:{request.TargetZoneGeneration}:{request.TargetDeliveryFence}:{request.StreamGeneration}";`|
|RedisGuildInviteStore.cs|11 `private const string IssueScript`<br>20 `private const string ConsumeScript`<br>28 `private const string RemoveExactScript`<br>31 `private const string RemoveDeliveryExactScript`<br>34 `private const string ClaimAcceptanceScript`<br>42 `private const string CompleteAcceptanceScript`<br>46 `private const string ReadPendingAcceptanceScript`<br>181 `private string KeyRoot => _prefix + ":{gateway-realtime}:guild:invite";`<br>182 `private RedisKey InviteKey(string userId) => KeyRoot + ":user:" + userId;`<br>183 `private RedisKey CounterKey() => KeyRoot + ":revision";`|
|RedisRealtime.cs|222 `_channel = RedisChannel.Literal(prefix + ":" + ChatChannelSuffix);`<br>410 `private const string AcquireScript`<br>411 `private const string RenewScript`<br>412 `private const string RenewPreservingZoneScript`<br>413 `private const string ReleaseScript`<br>414 `private const string ListLiveSessionIdsScript`<br>516 `private string KeyRoot => _prefix + ":{gateway-realtime}";`<br>517 `private RedisKey OwnershipKey(string sessionId) => KeyRoot + ":ownership:" + sessionId;`<br>518 `private RedisKey CounterKey() => KeyRoot + ":ownership:fencing";`<br>519 `private RedisKey IndexKey() => KeyRoot + ":ownership:index";`<br>545 `private const string ConsumeScript`<br>554 `RedisResult result = _database.ScriptEvaluate(ConsumeScript, [_prefix + ":chat-rate:" + userId], [(now - windowMs).ToString(CultureInfo.InvariantCulture), maxMessages.ToString(CultureInfo.InvariantCulture), now.ToString(CultureInfo.InvariantCulture), now.ToString(CultureInfo.InvariantCulture) + ":" + Guid.NewGuid().ToString("N"), windowMs.ToString(CultureInfo.InvariantCulture)]);`<br>566 `private const string CreateScript`<br>567 `private const string AddScript`<br>568 `private const string RemoveScript`<br>569 `private const string LeaderScript`<br>570 `private const string DisbandScript`<br>571 `private const string SaveInviteScript`<br>572 `private const string ConsumeInviteScript`<br>573 `private const string RemoveInviteScript`<br>574 `private const string RemoveMissingInviteIndexScript`<br>575 `private const string DisbandAbandonedScript`<br>667 `=> (long)_database.ScriptEvaluate(DisbandAbandonedScript, [PartyKey(partyId), UserIndexKey(), InviteIndexKey()], [partyId, expectedRevision.ToString(CultureInfo.InvariantCulture), UnixMilliseconds(nowUtc).ToString(CultureInfo.InvariantCulture), KeyRoot + ":party:invite:"]) != 0;`<br>681 `private string KeyRoot => _prefix + ":{gateway-realtime}";`<br>682 `private RedisKey PartyKey(string partyId) => KeyRoot + ":party:" + partyId;`<br>683 `private RedisKey UserIndexKey() => KeyRoot + ":party:users";`<br>684 `private RedisKey InviteKey(string userId) => KeyRoot + ":party:invite:" + userId;`<br>685 `private RedisKey InviteIndexKey() => KeyRoot + ":party:invites";`<br>686 `private RedisKey InviteCounterKey() => KeyRoot + ":party:invite-revision";`<br>781 `private const string UpsertScript`<br>782 `private const string RemoveScript`<br>783 `private const string RemoveExpiredScript`<br>849 `private string KeyRoot => _prefix + ":{gateway-realtime}";`<br>850 `private RedisKey PresenceKey(string userId) => KeyRoot + ":presence:" + userId;`<br>851 `private RedisKey OwnershipKey(string sessionId) => KeyRoot + ":ownership:" + sessionId;`<br>852 `private RedisKey PresenceIndexKey() => KeyRoot + ":presence:index";`|
|TargetedForwarding.cs|104 `=> _prefix + ":{gateway-forward}:target:" + targetGatewayId + ":" +`<br>123 `private const string StoreMaximumScript`<br>455 `=> _prefix + ":{gateway-forward}:target:" + targetGatewayId + ":" +`<br>458 `=> _prefix + ":{gateway-forward}:dedupe:" + _targetGatewayId + ":" + messageId;`<br>460 `=> _prefix + ":{gateway-forward}:movement:" + _targetGatewayId + ":" + sessionId + ":" +`|
