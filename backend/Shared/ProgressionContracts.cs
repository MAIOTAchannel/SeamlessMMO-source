namespace Seamless.Progression;

public sealed class ProgressInvalidationRequest
{
    public int ProtocolVersion { get; set; } = 1;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public long AckThroughRevision { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
}

public sealed class ProgressInvalidationResponse
{
    public string Outcome { get; set; } = string.Empty;
    public ProgressInvalidation[] Events { get; set; } = [];
    public bool Remaining { get; set; }
}

public sealed class ProgressInvalidation
{
    public string OutboxId { get; set; } = string.Empty;
    public long ProgressRevision { get; set; }
    public string EventKind { get; set; } = string.Empty;
    public string EventId { get; set; } = string.Empty;
}

public sealed class NormalSessionRequest
{
    public int ProtocolVersion { get; set; } = 1;
    public string UserId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty;
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
}

/// <summary>Strict discovery-only proof that one retained Active placement may require Gateway recovery.</summary>
public sealed class RecoveryPlacementHint
{
    public string State { get; set; } = string.Empty;
    public string PlacementId { get; set; } = string.Empty;
    public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
}

public sealed class NormalSessionResponse
{
    public int CatalogVersion { get; set; }
    public string Outcome { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public long CommandEpoch { get; set; }
    public long NextSequence { get; set; }
    public long ConsumerEpoch { get; set; }
    public string CatalogFingerprint { get; set; } = string.Empty;
    public PlayerSnapshot? Player { get; set; }
    public RecoveryPlacementHint? RecoveryPlacementHint { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class PlayerQueryRequest
{
    public int ProtocolVersion { get; set; } = 1;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public string QueryKind { get; set; } = "Player";
}

public sealed class PlayerQueryResponse
{
    public int CatalogVersion { get; set; }
    public string CatalogFingerprint { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public PlayerSnapshot? Player { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class NormalProgressCommandEnvelope
{
    public int ProtocolVersion { get; set; } = 1;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public NormalProgressCommand Command { get; set; } = new();
}

/// <summary>
/// Current-owner proof plus the frozen authority that originally owned one normal command.
/// This is a read-only replay probe; it must never be sent to the mutating command endpoint.
/// </summary>
public sealed class NormalProgressRecordedQueryRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public long CurrentSessionEpoch { get; set; }
    public string CurrentAuthSessionId { get; set; } = string.Empty;
    public long CurrentConsumerEpoch { get; set; }
    public string CurrentConsumerClaimId { get; set; } = string.Empty;
    public string CurrentGatewayInstanceId { get; set; } = string.Empty;
    public long CurrentRoutingOwnerFencingToken { get; set; }
    public long OriginalSessionEpoch { get; set; }
    public string OriginalAuthSessionId { get; set; } = string.Empty;
    public long OriginalConsumerEpoch { get; set; }
    public string OriginalConsumerClaimId { get; set; } = string.Empty;
    public string OriginalGatewayInstanceId { get; set; } = string.Empty;
    public long OriginalRoutingOwnerFencingToken { get; set; }
    public NormalProgressCommand Command { get; set; } = new();
}

public sealed class NormalProgressRecordedQueryResponse
{
    public string Outcome { get; set; } = string.Empty;
    public NormalProgressResponse? RecordedResponse { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// Read-only proof for a retained Gather permit after its Gateway process was lost.  The original
/// command body is intentionally absent: the stored command hash is the only database identity.
/// </summary>
public sealed class NormalProgressRecoveredGatherQueryRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public long CurrentSessionEpoch { get; set; }
    public string CurrentAuthSessionId { get; set; } = string.Empty;
    public long CurrentConsumerEpoch { get; set; }
    public string CurrentConsumerClaimId { get; set; } = string.Empty;
    public string CurrentGatewayInstanceId { get; set; } = string.Empty;
    public long CurrentRoutingOwnerFencingToken { get; set; }
    public long OriginalSessionEpoch { get; set; }
    public string OriginalAuthSessionId { get; set; } = string.Empty;
    public long OriginalConsumerEpoch { get; set; }
    public string OriginalConsumerClaimId { get; set; } = string.Empty;
    public string OriginalGatewayInstanceId { get; set; } = string.Empty;
    public long OriginalRoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty;
    public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public long PlacementSessionEpoch { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public string Operation { get; set; } = string.Empty;
    public string CommandInputHash { get; set; } = string.Empty;
}

public sealed class NormalProgressCommand
{
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
    public string Operation { get; set; } = string.Empty;
    public int SlotIndex { get; set; } = -1;
    public long Count { get; set; }
    public string ItemId { get; set; } = string.Empty;
    public string RecipeId { get; set; } = string.Empty;
    public int EquipmentSlot { get; set; } = -1;
    public string QuestId { get; set; } = string.Empty;
    public string SkillId { get; set; } = string.Empty;
    public int LoadoutSlot { get; set; } = -1;
    public int CharacterClass { get; set; } = -1;
    public string GatherNodeId { get; set; } = string.Empty;
}

public sealed class NormalProgressResponse
{
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public long CommandEpoch { get; set; }
    public long NextSequence { get; set; }
    public long ProgressRevision { get; set; }
    public string[] ChangedDomains { get; set; } = [];
    public PlayerSnapshot? Player { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class PlayerSnapshot
{
    public int CatalogVersion { get; set; }
    public string UserId { get; set; } = string.Empty;
    public long ProgressRevision { get; set; }
    public long Gold { get; set; }
    public ProgressInventoryStack[] Inventory { get; set; } = [];
    public ProgressEquipmentStack[] Equipment { get; set; } = [];
    public ProgressDiscoveredItem[] DiscoveredItems { get; set; } = [];
    public ProgressStatusSnapshot? Status { get; set; }
    public long ClaimedExperience { get; set; }
    public ProgressQuestSnapshot[] Quests { get; set; } = [];
    public string[] LearnedSkillIds { get; set; } = [];
    public string[] SkillLoadout { get; set; } = [];
    public ProgressEnemyKillCount[] EnemyKills { get; set; } = [];
    public string CatalogFingerprint { get; set; } = string.Empty;
}

public sealed class ProgressDiscoveredItem
{
    public string ItemId { get; set; } = string.Empty;
    public int DefinitionVersion { get; set; }
}

public sealed class ProgressEquipmentStack
{
    public int EquipmentSlot { get; set; }
    public string StackId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public int DefinitionVersion { get; set; }
}

public sealed class KillRewardRequest
{
    public int ProtocolVersion { get; set; } = 1;
    public string EventId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string EnemyId { get; set; } = string.Empty;
}

/// <summary>Recorded results were committed before this response was returned.</summary>
public sealed class KillRewardResponse
{
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public string EventId { get; set; } = string.Empty;
    public long ProgressRevision { get; set; }
    public long ExperienceGranted { get; set; }
    public long EnemyKillCount { get; set; }
    public string DropItemId { get; set; } = string.Empty;
    public bool DropGranted { get; set; }
    public ProgressStatusSnapshot? Status { get; set; }
    public ProgressInventoryStack[] Inventory { get; set; } = [];
    public string Message { get; set; } = string.Empty;
}

public sealed class ProgressStatusSnapshot
{
    public int Level { get; set; }
    public long Experience { get; set; }
    public int UnspentSkillPoints { get; set; }
    public int CharacterClass { get; set; }
}

/// <summary>Authenticated Zone-originated durable event. ZoneId is verified by the server credential boundary.</summary>
public sealed class ProgressServerEventEnvelope
{
    public int ProtocolVersion { get; set; } = 2;
    public string EventId { get; set; } = string.Empty;
    public string EventKind { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string PlacementId { get; set; } = string.Empty;
    public long EventSequence { get; set; }
    public string ZoneId { get; set; } = string.Empty;
    public string TransferId { get; set; } = string.Empty;
    public string EnemyId { get; set; } = string.Empty;
}

public sealed class ProgressServerEventResponse
{
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public string EventId { get; set; } = string.Empty;
    public long ProgressRevision { get; set; }
    public string[] ChangedDomains { get; set; } = [];
    public PlayerSnapshot? Player { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class ZonePlacementRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty;
    public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
}

public sealed class ZonePlacementCloseRequest
{
    public ZonePlacementRequest Placement { get; set; } = new();
    public long FinalSequence { get; set; }
}

public sealed class ZonePlacementSwitchRequest
{
    public ZonePlacementRequest Source { get; set; } = new();
    public ZonePlacementRequest Destination { get; set; } = new();
    public long SourceFinalSequence { get; set; }
    public string TransferId { get; set; } = string.Empty;
    public string HandoffId { get; set; } = string.Empty;
    public string HandoffPayloadHash { get; set; } = string.Empty;
}

public sealed class ZonePlacementResponse
{
    public string Outcome { get; set; } = string.Empty;
    public string PlacementId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class PreparedPlacementCancelRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty;
    public string ZoneId { get; set; } = string.Empty;
}

/// <summary>
/// ゾーン死により proof が届かない残留 placement を閉じる要求。
/// 呼び出し側(Gateway)は ZoneManager 由来のハートビート期限切れ秒数を証跡として添える。
/// 0イベント・回収claimなし・現consumer一致の全てを満たす行だけが閉じられる。
/// </summary>
public sealed class OrphanPlacementCloseRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty;
    public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public long ZoneHeartbeatExpiredForSec { get; set; }
}

public sealed class ProgressQuestSnapshot
{
    public string QuestId { get; set; } = string.Empty;
    public int Status { get; set; }
    public long[] ObjectiveCounts { get; set; } = [];
}

public sealed class ProgressEnemyKillCount
{
    public string EnemyId { get; set; } = string.Empty;
    public long Count { get; set; }
}

public sealed class ProgressInventoryStack
{
    public string StackId { get; set; } = string.Empty;
    public int Slot { get; set; }
    public string ItemId { get; set; } = string.Empty;
    public int DefinitionVersion { get; set; }
    public long Quantity { get; set; }
}

public sealed class GuildCommandRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public string OperationId { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string GuildId { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public long InviteRevision { get; set; }
    public string TargetUserId { get; set; } = string.Empty;
}

public sealed class GuildReadRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public string ReadKind { get; set; } = string.Empty;
    public string TargetUserId { get; set; } = string.Empty;
}

public sealed class GuildResponse
{
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public string OperationId { get; set; } = string.Empty;
    public string GuildId { get; set; } = string.Empty;
    public string GuildName { get; set; } = string.Empty;
    public string MasterUserId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public GuildMemberSnapshot[] Members { get; set; } = [];
    public string Message { get; set; } = string.Empty;
}

public sealed class GuildMemberSnapshot
{
    public string UserId { get; set; } = string.Empty;
    public long JoinOrder { get; set; }
}
