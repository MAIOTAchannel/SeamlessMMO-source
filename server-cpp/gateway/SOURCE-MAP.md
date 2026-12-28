# 移植範囲と受信台帳

基点は backend/gateway/GatewayServer。出力先とテストは [設計書](DESIGN.md) の同名作業単位を参照。物理行数は空行を含み、obj・bin を除く。

## 作業量

|単位|専有ファイル数|GatewayServer.cs の割当区間を含む物理行数|
|---|---:|---:|
|admin|3|773|
|gameshared|21|6,711|
|host|6|1,840|
|placement|2|1,894|
|progress|9|4,542|
|recovery|17|8,550|
|session|3|1,515|
|social|16|5,519|
|stores|9|2,715|
|topology|5|2,432|
|transfer|3|1,080|
|transport|10|3,611|

## ソース割り当て

105 ファイル、合計 41,182 行。GatewayServer.cs の部分所有は次表。

|C# 相対パス|行数|作業単位|
|---|---:|---|
|AdminAuthorization.cs|22|admin|
|AdminWorldStore.cs|315|admin|
|AdventureOperationPermitAuthority.cs|301|gameshared|
|AdventureRecoveryCoordinator.cs|42|gameshared|
|AdventureRemoteCommandMapper.cs|102|gameshared|
|ChatService.cs|164|social|
|CompendiumService.cs|68|gameshared|
|DeferredEffectBuffer.cs|220|transport|
|DevelopmentProgressProbe.cs|96|progress|
|DevelopmentScenarioCommandGate.cs|13|progress|
|FriendProgressClient.cs|115|social|
|GameplaySenderValidator.cs|89|transport|
|GatewayAdmin.cs|436|admin|
|GatewayAdventureOperations.cs|806|gameshared|
|GatewayAdventureRemoteOperations.cs|185|gameshared|
|GatewayComposition.cs|268|host|
|GatewayControlPackets.cs|1908|transport|
|GatewayEntityIdGenerator.cs|152|session|
|GatewayExecutableRun.cs|536|host|
|GatewayFreshAuthPlacementDrainCoordinator.cs|284|recovery|
|GatewayGameplayBinding.cs|82|transport|
|GatewayGatherPermitCoordinator.cs|709|recovery|
|GatewayGatherPermitHostBinding.cs|15|recovery|
|GatewayGatherPermitRecoveryCoordinator.cs|442|recovery|
|GatewayGatherPermitWireDispatch.cs|22|recovery|
|GatewayGhostTopologyCoordinator.cs|937|topology|
|GatewayIdentity.cs|98|host|
|GatewayLifecycleRecoveryBootstrapCoordinator.cs|1794|recovery|
|GatewayLifecycleRecoveryHostAuthoritySource.cs|105|recovery|
|GatewayLifecycleRecoveryVerifiedAuthorityFactory.cs|453|recovery|
|GatewayMetrics.cs|416|host|
|GatewayNetManagerFactory.cs|34|transport|
|GatewayNormalReplacementCoordinator.cs|929|recovery|
|GatewayNormalReplacementLocalRuntime.cs|196|recovery|
|GatewayNormalReplacementWireAdapter.cs|26|recovery|
|GatewayRemoteArtifactHooks.cs|84|progress|
|GatewayRunCore.cs|32|host|
|GatewaySecurityOptions.cs|351|session|
|GatewayServer.cs|9817|次表|
|GatewayServer.StarterTownServiceEntry.cs|172|gameshared|
|GatewaySessionLease.cs|35|session|
|GatewayState.cs|283|transport|
|GatewayTransferOrchestrationHostBinding.cs|735|transfer|
|GatewayTransferPlacementCoordinator.cs|237|transfer|
|GatewayTransferSkillHandoffCoordinator.cs|108|transfer|
|GatewayZoneEventRuntime.cs|559|recovery|
|GatherService.cs|48|gameshared|
|GhostRelayRouter.cs|130|topology|
|GuildCandidatePresenceCache.cs|71|social|
|GuildDefaultName.cs|25|social|
|GuildProgressClient.cs|219|social|
|GuildProgressGate.cs|73|social|
|GuildRealtime.cs|274|social|
|GuildRealtimeCoordination.cs|127|social|
|GuildService.cs|599|social|
|IChatRateLimitStore.cs|48|stores|
|IGuildInviteStore.cs|260|stores|
|IGuildStore.cs|458|stores|
|InitialZoneSelection.cs|42|placement|
|InventoryService.cs|508|gameshared|
|InviteSweepMaintenance.cs|26|social|
|IPartyStore.cs|437|stores|
|ISessionDirectory.cs|81|stores|
|ISessionOwnershipStore.cs|344|stores|
|ItemCatalog.cs|376|gameshared|
|LifecycleRecoveryProgressClient.cs|731|recovery|
|NetChannels.cs|11|transport|
|NormalProgressClient.cs|544|progress|
|PartyRealtime.cs|329|social|
|PartyService.cs|584|social|
|PeerManager.cs|117|transport|
|PeerReferenceComparer.cs|34|transport|
|Persistence/AdventureOperationBusinessContext.cs|86|gameshared|
|Persistence/AdventureOperationContracts.cs|19|gameshared|
|Persistence/AdventureOperationStateMachine.cs|270|gameshared|
|Persistence/PlayerProgressSnapshot.cs|228|gameshared|
|PlayerVitalsService.cs|120|gameshared|
|ProgressEventClient.cs|163|recovery|
|Properties/AssemblyInfo.cs|3|host|
|QuestCatalog.cs|343|gameshared|
|QuestService.cs|917|gameshared|
|RecoveryPolicy.cs|23|placement|
|RedisGhostTopology.cs|261|topology|
|RedisGuildInviteStore.cs|190|stores|
|RedisRealtime.cs|854|stores|
|RemoteFriendRuntime.cs|77|social|
|RemoteGatewayAdmissionBridge.cs|1404|progress|
|RemoteGuildCoordinator.cs|275|social|
|RemoteGuildGatewayBridge.cs|741|social|
|RemoteGuildRuntime.cs|49|social|
|RemotePlayerIntentGate.cs|53|progress|
|RemoteProgressCommandBridge.cs|125|progress|
|RemoteProgressCoordinator.cs|1121|progress|
|RemoteZonePlacementAdmissionBridge.cs|534|progress|
|SkillCatalog.cs|416|gameshared|
|SkillExecutionCoordinator.cs|243|gameshared|
|SkillService.cs|195|gameshared|
|StatusService.cs|201|gameshared|
|StoreConcurrency.cs|43|stores|
|TargetedForwarding.cs|566|topology|
|TradeProofPackets.cs|20|transport|
|ZoneAdjacency.cs|93|topology|
|ZoneEventTransportBridge.cs|183|recovery|
|ZoneOutboxLeaseValidationClient.cs|64|recovery|
|ZoneProgressEventDecoder.cs|13|recovery|

## GatewayServer.cs の連続区間

宣言・配線の移植責任者を示す。受信登録の実装呼び先は次節。ファイル内の共有表宣言は host の共通ヘッダに集約する。

|行（両端含む）|単位|主なシンボル|
|---|---|---|
|1–129|host|RequiredPositiveEnvironment, ReadRemoteProgressCoordinatorOptions|
|130–158|gameshared|new, new, new, new … new|
|159–188|social|QueuePendingGuildInvite|
|189–217|transport|new, new, new, new … new|
|218–222|host|composition と静的ホスト参照|
|223–399|recovery|new, new, new, new … new|
|400–413|social|new|
|414–428|session|new|
|429–488|placement|new, new, new, new … new|
|489–518|transport|new, new|
|519–522|progress|new|
|523–543|social|new, new, new, new … new|
|544–580|transport|new, new|
|581–833|host|Main, TickGatewayCore, FlushPendingNetworkUpdates, TickGatewayCoreAndFlushNetworkUpdates|
|834–843|transport|CreateNetManager|
|844–899|gameshared|LoadQuestCatalog, LoadItemCatalog, LoadSkillCatalog|
|900–1102|transport|RegisterControlHandlers, SubscribeControl, TryDeferGuildControl, SerializeControlPacket … TryQueuePendingControlPacket|
|1103–2404|social|OnChatSendRequest, QueueRealtimeChatPublish, PublishRealtimeChat, DrainRealtimeMessages … TryFindSessionByUserId|
|2405–3384|gameshared|OnQuestKillEvent, OnPlayerVitalsReport, OnCharacterClassChangeRequest, ResolveVitals … SendSkillSnapshot|
|3385–3652|session|OnSessionHello, OnSessionHello2, OnRemoteSessionHello, TryStartNormalReplacementAdmission|
|3653–3715|progress|ProcessRemoteProgressCompletions, new|
|3716–3844|recovery|DrainGatherPermitRecoveryProjections, DrainGatherProjectionCandidates, TryBeginGatherProjection|
|3845–4209|social|IsCurrentRemoteGuildCompletion, IsCurrentRemoteGuildRead, ProcessRemoteGuildCompletions, DrainRemoteGuildRealtimeMessages … FailClosedRemoteGuild|
|4210–4710|progress|TraceStarterTownGatherFlow, TryQueueRemoteCommand, IsRecordedGatherReplayCandidate, ApplyRemoteCommandCompletion … DrainDeferredRemoteExhaustedDisconnects|
|4711–4783|placement|StartRemoteInitialZoneJoin|
|4784–4907|recovery|PumpNormalReplacementSuccessors, PumpNormalReplacementDiagnostics, ShouldEmitNormalReplacementStallWarning, PumpFreshAuthPlacementDrains … TryStartRetiredGatherProjection|
|4908–5085|placement|EnsureZoneConnection, EnsureZoneConnectionForNpc, HasPendingZoneConnectionWork, GetOrAddPendingHandoffList … FinalizeRemoteJoin|
|5086–5883|recovery|DispatchRemoteInitialPlacement, DrainRemoteZonePlacementAdmissions, OnZoneInitialAdmissionCleanupProof, OnZoneInitialAdmissionCleanupAckReceipt2 … DetachNormalReplacementSourceSession|
|5884–6307|recovery|TrySendGatherPermitControl, OnZoneGatherPermitGrant2, OnZoneGatherPermitReleaseReceipt2, OnLifecycleRecoveryRequest … FailClosedZoneEventPeer|
|6308–6401|session|RejectSession, TerminateSession, TryDetachRetainedNormalReplacementSourceClient|
|6402–6611|recovery|TryRetainNormalReplacementSource, TryResolveNormalReplacementSourceSession, PumpNormalDisconnects, GetNormalDisconnectCountsForTests … MatchesNormalReplacementSourceSession|
|6612–7027|session|AcquireSessionOwnership, ReleaseSessionOwnership, RenewSessionLeases, RenewSessionOwnershipNow … QueuePresenceRefreshAfterCommit|
|7028–7527|placement|OnLegacyZoneRegister, OnZoneRegister, OnZoneRegister3, OnZoneRegister4 … ProcessCompletedNpcZoneQueries|
|7528–7717|topology|OnEntityGhostUpdate, OnEntityGhostRemove, RelayGhostToAdjacentZones, RelayGhostUpdateToAdjacentZones … TryTranslateGhost|
|7718–8312|placement|CompleteResolvedZone, ContinueWithZoneInfo, TryRetryInitialJoinOnAnotherZone, StartZoneQuery … TryResolveJoinCombatStats|
|8313–8567|topology|OnTargetedPacket, NoteUnroutableSession, OnTargetedMovementSnapshotPacket, TryPublishTargetedForward … PreflightTargetedForward|
|8568–8606|social|SweepPartyInvites, TrySweepExpiredInvites|
|8607–8937|placement|SweepTransferTimeouts, SweepRecoveryAttempts, SweepRecoveryDisconnects, BeginRecovery … ClearPendingTransfer|
|8938–9441|transport|RelayGameplay, LogNoGameplayRouteThrottled, CreatePacketTypeHeader, SendControlImmediately … OnDeferredRealtimeEffectException|
|9442–9541|host|UpdateNetStatistics, UpdateZoneEventNetworkMetrics, TimeBeginPeriod, TimeEndPeriod … ElapsedSeconds|
|9542–9725|session|RemovePeer, NotifyClientLeave|
|9726–9817|placement|CapturePendingJoinFence, IsPendingJoinCurrent, TryTranslateJoin, TryTranslateNpc … CopyNpcTransfer|

## 受信登録

Control は SubscribeControl<T> (992–1046) 経由。914 は zone-event の別 processor、9252 は progress を介さない ack 専用 processor。997 は共通ラッパー内の汎用登録。

|行|型|ハンドラ・処理|単位|C# 実装入口|
|---:|---|---|---|---|
|902|SessionHelloPacket|OnSessionHello|session|GatewayServer.cs:3385|
|903|SessionHello2Packet|OnSessionHello2|session|GatewayServer.cs:3491|
|904|SessionHelloTradePacket|SendControl|session|GatewayServer.cs:904|
|906|ZoneRegister4Packet|OnZoneRegister4|placement|GatewayServer.cs:7073|
|907|ZoneRegister3Packet|OnZoneRegister3|placement|GatewayServer.cs:7068|
|908|ZoneRegister2Packet|OnZoneRegister|placement|GatewayServer.cs:7063, GatewayServer.cs:7081|
|909|ZoneRegisterPacket|OnLegacyZoneRegister|placement|GatewayServer.cs:7045|
|910|ZoneInitialAdmissionResult2Packet|OnZoneOutboxReady|recovery|GatewayServer.cs:5531|
|911|ZoneInitialAdmissionCleanupProof2Packet|OnZoneInitialAdmissionCleanupProof|recovery|GatewayServer.cs:5199|
|912|ZoneInitialAdmissionCleanupAckReceipt2Packet|OnZoneInitialAdmissionCleanupAckReceipt2|recovery|GatewayServer.cs:5220|
|913|ZoneAdmissionCommittedReceipt2Packet|OnZoneAdmissionCommittedReceipt2|recovery|GatewayServer.cs:5729|
|914|ZoneProgressEventRequest2Packet|OnZoneProgressEventRequest2|recovery|GatewayServer.cs:6115|
|915|ZoneGatherPermitGrant2Packet|OnZoneGatherPermitGrant2|recovery|GatewayServer.cs:5917|
|916|ZoneGatherPermitReleaseReceipt2Packet|OnZoneGatherPermitReleaseReceipt2|recovery|GatewayServer.cs:5924|
|917|ZoneGatherPermitRecoveryOffer2|OnZoneGatherPermitRecoveryOffer2|recovery|GatewayServer.cs:6021|
|918|ZoneLifecycleRecoveryBootstrapHello2Packet|OnLifecycleRecoveryRequest → AcceptBootstrapHello|recovery|GatewayServer.cs:5939|
|919|ZoneLifecycleRecoveryOffer2Packet|OnLifecycleRecoveryRequest → AcceptRecoveryOffer|recovery|GatewayServer.cs:5939|
|920|ZoneLifecycleClaimRecoveryOffer2Packet|OnLifecycleRecoveryRequest → AcceptClaimRecoveryOffer|recovery|GatewayServer.cs:5939|
|921|ZoneLifecycleRecoveryCheckpointRequest2Packet|OnLifecycleRecoveryRequest → AcceptCheckpointRequest|recovery|GatewayServer.cs:5939|
|922|ZoneLifecycleRecoveredEventOffer2Packet|OnLifecycleRecoveryRequest → AcceptRecoveredEventOffer|recovery|GatewayServer.cs:5939|
|923|ZoneNormalCloseReady2Packet|OnZoneNormalCloseReady2|recovery|GatewayServer.cs:5812|
|924|ZoneSourceRetireReceipt2Packet|OnZoneSourceRetireReceipt2|recovery|GatewayServer.cs:5821|
|925|ZoneNormalRetirementApplied2Packet|OnZoneNormalRetirementApplied2|recovery|GatewayServer.cs:5830|
|926|ZoneTransferSkillHandoffAck2Packet|OnZoneTransferSkillHandoffAck2|transfer|GatewayTransferOrchestrationHostBinding.cs:366|
|927|ZoneTransferDrainReady2Packet|OnZoneTransferDrainReady2|transfer|GatewayTransferOrchestrationHostBinding.cs:378|
|928|ZoneTransferActivated2Packet|OnZoneTransferActivated2|transfer|GatewayTransferOrchestrationHostBinding.cs:444|
|929|ZoneTransferRetirementApplied2Packet|OnZoneTransferRetirementApplied2|transfer|GatewayTransferOrchestrationHostBinding.cs:689|
|930|ZoneTransferRequestPacket|OnZoneTransferRequest|placement|GatewayServer.cs:7305|
|931|NpcTransferPacket|OnNpcTransfer|placement|GatewayServer.cs:7405|
|932|EntityGhostUpdatePacket|OnEntityGhostUpdate|topology|GatewayServer.cs:7528|
|933|EntityGhostRemovePacket|OnEntityGhostRemove|topology|GatewayServer.cs:7544|
|934|ZonePrewarmCancelPacket|OnZonePrewarmCancel|placement|GatewayServer.cs:8005|
|935|TransferReadyPacket|OnTransferReady|placement|GatewayServer.cs:8100|
|936|NetworkPackets.Zone.ZoneBindingAcknowledgedPacket|OnZoneBindingAcknowledged|transport|GatewayServer.cs:9118|
|937|TargetedPacket|OnTargetedPacket|topology|GatewayServer.cs:8313|
|938|TargetedMovementSnapshotPacket|OnTargetedMovementSnapshotPacket|topology|GatewayServer.cs:8402|
|939|QuestKillEventPacket|OnQuestKillEvent|gameshared|GatewayServer.cs:2405|
|940|PlayerVitalsReportPacket|OnPlayerVitalsReport|gameshared|GatewayServer.cs:2455|
|941|CharacterClassChangeRequestPacket|OnCharacterClassChangeRequest|gameshared|GatewayServer.cs:2491|
|942|QuestAcceptRequestPacket|OnQuestAcceptRequest|gameshared|GatewayServer.cs:2534|
|943|QuestAbandonRequestPacket|OnQuestAbandonRequest|gameshared|GatewayServer.cs:2555|
|944|QuestClaimRequestPacket|OnQuestClaimRequest|gameshared|GatewayServer.cs:2573|
|945|PartyInviteRequestPacket|OnPartyInviteRequest|social|GatewayServer.cs:1578|
|946|PartyInviteResponsePacket|OnPartyInviteResponse|social|GatewayServer.cs:1624|
|947|PartyLeaveRequestPacket|OnPartyLeaveRequest|social|GatewayServer.cs:1665|
|948|PartyKickRequestPacket|OnPartyKickRequest|social|GatewayServer.cs:1691|
|949|PartyCandidateRequestPacket|OnPartyCandidateRequest|social|GatewayServer.cs:1728|
|950|ChatSendRequestPacket|OnChatSendRequest|social|GatewayServer.cs:1103|
|951|InventoryUseRequestPacket|OnInventoryUseRequest|gameshared|GatewayServer.cs:2706|
|952|InventoryDiscardRequestPacket|OnInventoryDiscardRequest|gameshared|GatewayServer.cs:2719|
|953|CraftRequestPacket|OnCraftRequest|gameshared|GatewayServer.cs:2735|
|954|GatherRequestPacket|OnGatherRequest|gameshared|GatewayServer.cs:2760|
|955|NetworkPackets.StarterTown.StarterTownServiceEnterRequestPacket|OnStarterTownServiceEnterRequest|gameshared|GatewayServer.StarterTownServiceEntry.cs:24|
|956|NetworkPackets.StarterTown.StarterTownServiceValidateResultPacket|OnStarterTownServiceValidateResult|gameshared|GatewayServer.StarterTownServiceEntry.cs:76|
|957|EquipmentEquipRequestPacket|OnEquipmentEquipRequest|gameshared|GatewayServer.cs:2811|
|958|EquipmentUnequipRequestPacket|OnEquipmentUnequipRequest|gameshared|GatewayServer.cs:2840|
|959|AdventureInteractionRequestPacket|OnAdventureInteractionRequest|gameshared|GatewayAdventureOperations.cs:274|
|960|AdventureZoneInteractionResultPacket|OnAdventureZoneInteractionResult|gameshared|GatewayAdventureOperations.cs:330|
|961|AdventureOperationPermitRefreshRequestPacket|OnAdventureOperationPermitRefreshRequest|gameshared|GatewayAdventureOperations.cs:496|
|962|PlayerEntityBindingPacket|OnPlayerEntityBinding|gameshared|GatewayAdventureOperations.cs:38|
|963|PlayerEntityBinding2Packet|OnPlayerEntityBinding2|gameshared|GatewayGameplayBinding.cs:16|
|964|DevelopmentScenarioCommandRequestPacket|OnDevelopmentScenarioCommand|gameshared|GatewayAdventureOperations.cs:228|
|965|DevelopmentProgressProbeRequestPacket|OnDevelopmentProgressProbe|gameshared|GatewayAdventureOperations.cs:250|
|966|AdminRequestPacket|OnAdminRequest|admin|GatewayAdmin.cs:66|
|967|ZoneAdminResultPacket|OnZoneAdminResult|admin|GatewayAdmin.cs:251|
|968|AdminObjectStatePacket|OnAdminObjectState|admin|GatewayAdmin.cs:376|
|969|ShopBuyRequestPacket|OnShopBuyRequest|gameshared|GatewayServer.cs:2868|
|970|ShopSellRequestPacket|OnShopSellRequest|gameshared|GatewayServer.cs:2889|
|971|SkillUseRequestPacket|OnSkillUseRequest|gameshared|GatewayServer.cs:3163|
|972|ExecuteSkillResultPacket|OnExecuteSkillResult|gameshared|GatewayServer.cs:3212|
|973|SkillLoadoutAssignRequestPacket|OnSkillLoadoutAssignRequest|gameshared|GatewayServer.cs:3257|
|974|SkillUnlockRequestPacket|OnSkillUnlockRequest|gameshared|GatewayServer.cs:3277|
|975|GuildCreateRequestPacket|OnGuildCreateRequest|social|GatewayServer.cs:1977|
|976|GuildInviteRequestPacket|OnGuildInviteRequest|social|GatewayServer.cs:1998|
|977|GuildInviteResponsePacket|OnGuildInviteResponse|social|GatewayServer.cs:2024|
|978|GuildLeaveRequestPacket|OnGuildLeaveRequest|social|GatewayServer.cs:2051|
|979|GuildKickRequestPacket|OnGuildKickRequest|social|GatewayServer.cs:2074|
|980|GuildCandidateRequestPacket|OnGuildCandidateRequest|social|GatewayServer.cs:2102|
|981|GuildCreateRequest2Packet|OnGuildCreateRequest2|social|GatewayServer.cs:2148|
|982|GuildAcceptInviteRequest2Packet|OnGuildAcceptInviteRequest2|social|GatewayServer.cs:2154|
|983|GuildLeaveRequest2Packet|OnGuildLeaveRequest2|social|GatewayServer.cs:2163|
|984|GuildKickRequest2Packet|OnGuildKickRequest2|social|GatewayServer.cs:2169|
|985|GuildInviteRequest2Packet|OnGuildInviteRequest2|social|GatewayServer.cs:2175|
|986|GuildDeclineInviteRequest2Packet|OnGuildDeclineInviteRequest2|social|GatewayServer.cs:2181|
|987|FriendRequestPacket|OnFriendRequest|social|GatewayServer.cs:2199|
|988|FriendSnapshotRequestPacket|OnFriendSnapshotRequest|social|GatewayServer.cs:2223|
|989|FriendCandidateRequestPacket|OnFriendCandidateRequest|social|GatewayServer.cs:2228|
|9252|NetworkPackets.Zone.ZoneBindingAcknowledgedPacket|ack 検査・適用|transport|GatewayServer.cs:9252|
