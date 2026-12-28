using System;
using System.Text;

namespace Seamless.Admin
{
    public enum AdminOperation
    {
        ListZones,
        GetCapabilities,
        GetCatalog,
        GetSnapshot,
        Observe,
        TransferPlayer,
        SpawnNpc,
        UpdateWorldObject,
        DeleteWorldObject,
        UpdateEnemyTuning,
        SaveWorld,
        LoadWorld,
        BuildWorld,
        BuildStatus,
        ListWorlds,
        GetWorldMetadata,
    }

    public enum AdminWorldPlacementKind
    {
        Object,
        Npc,
        Spawner,
    }

    public enum AdminBuildTarget
    {
        Windows,
        Linux,
    }

    /// <summary>Unity と Gateway が共有する、保存対象ワールドの論理ゾーン定義です。</summary>
    [Serializable]
    public sealed class AdminWorldZoneSpecificationDto
    {
        public string ZoneName = string.Empty;
        public string ClientScene = string.Empty;
        public string ServerScene = string.Empty;
    }

    /// <summary>保存対象の object/NPC/spawner を、Unity 型へ依存せず表現します。</summary>
    [Serializable]
    public sealed class AdminWorldPlacementDto
    {
        public string ObjectId = string.Empty;
        public string ZoneName = string.Empty;
        public AdminWorldPlacementKind Kind;
        public bool Persistent = true;
        public string PrefabId = string.Empty;
        public string EnemyDefinitionId = string.Empty;
        public int SpawnMaxAlive;
        public float SpawnRadius;
        public float PositionX;
        public float PositionY;
        public float PositionZ;
        public float RotationX;
        public float RotationY;
        public float RotationZ;
        public float RotationW = 1f;
        public float ScaleX = 1f;
        public float ScaleY = 1f;
        public float ScaleZ = 1f;
        public string MetadataJson = string.Empty;
    }

    /// <summary>EnemyDefinition の値を相対補正ではなく明示的な絶対値で上書きします。</summary>
    [Serializable]
    public sealed class AdminEnemyTuningOverrideDto
    {
        public string ZoneName = string.Empty;
        public string Scope = string.Empty;
        public string TargetId = string.Empty;
        public string EnemyDefinitionId = string.Empty;
        public float MaxHealth;
        public float AttackDamage;
        public float MoveSpeed;
        public float DetectionRadius;
        public float AttackCooldownSec;
        public int ExperienceReward;
        public float RespawnDelaySec;
    }

    /// <summary>Gateway が CAS で保存し、ビルドジョブへ不変値として渡すワールド文書です。</summary>
    [Serializable]
    public sealed class AdminWorldDocumentDto
    {
        public int SchemaVersion = 1;
        public string WorldId = string.Empty;
        /// <summary>保存操作ごとに Gateway が割り当てる不変の識別子です。</summary>
        public string SaveId = string.Empty;
        public long Revision;
        /// <summary>Zone が snapshot を採取した時点の live revision。保存 revision と混同しません。</summary>
        public long SourceRevision;
        public long SavedAtUnixMilliseconds;
        public AdminWorldZoneSpecificationDto[] ZoneSpecifications = Array.Empty<AdminWorldZoneSpecificationDto>();
        public AdminWorldPlacementDto[] Placements = Array.Empty<AdminWorldPlacementDto>();
        public AdminEnemyTuningOverrideDto[] EnemyTuningOverrides = Array.Empty<AdminEnemyTuningOverrideDto>();
    }

    [Serializable]
    public sealed class AdminTransferPlayerRequest
    {
        public string PlayerUserId = string.Empty;
        public float SpawnX;
        public float SpawnY;
        public float SpawnZ;
        public float VelocityX;
        public float VelocityY;
        public float VelocityZ;
    }

    [Serializable]
    public sealed class AdminWorldSaveRequest { public string WorldId = string.Empty; }
    [Serializable]
    public sealed class AdminWorldLoadRequest { public string WorldId = string.Empty; public string SaveId = string.Empty; }
    [Serializable]
    public sealed class AdminBuildWorldRequest { public string WorldId = string.Empty; public string SaveId = string.Empty; public AdminBuildTarget Target; }
    [Serializable]
    public sealed class AdminBuildStatusRequest { public string JobId = string.Empty; }
    [Serializable]
    public sealed class AdminWorldMetadataRequest { public string WorldId = string.Empty; }

    [Serializable]
    public sealed class AdminZoneDto
    {
        public string ZoneName = string.Empty;
        public string ZoneInstanceId = string.Empty;
        public string BootLifecycleId = string.Empty;
        public long ZoneGeneration;
        public int ZoneId;
    }

    [Serializable]
    public sealed class AdminZoneListDto { public AdminZoneDto[] Zones = Array.Empty<AdminZoneDto>(); }

    [Serializable]
    public sealed class AdminCapabilitiesDto
    {
        public string[] Operations = Array.Empty<string>();
        public string[] RequiresExpectedRevision = Array.Empty<string>();
    }

    [Serializable]
    public sealed class AdminObserveRequest
    {
        public string ObservationId = string.Empty;
        public float CenterX;
        public float CenterY;
        public float CenterZ;
        public float Radius;
    }

    [Serializable]
    public sealed class AdminWorldMetadataDto
    {
        public string WorldId = string.Empty;
        public string SaveId = string.Empty;
        public long Revision;
        public long SourceRevision;
        public long SavedAtUnixMilliseconds;
    }

    /// <summary>Gateway が build worker の request file に書き込む不変の入力です。</summary>
    [Serializable]
    public sealed class AdminBuildJobDescriptorDto
    {
        public string JobId = string.Empty;
        public string WorldId = string.Empty;
        public long Revision;
        public string WorldJson = string.Empty;
        public string Target = string.Empty;
        public long CreatedAtUnixMilliseconds;
    }

    [Serializable]
    public sealed class AdminBuildJobStatusDto
    {
        public string JobId = string.Empty;
        public string State = string.Empty;
        public string Message = string.Empty;
        public string ArtifactPath = string.Empty;
        public string WorldId = string.Empty;
        public long Revision;
    }

    [Serializable]
    public sealed class AdminBuildJobSummaryDto
    {
        public string JobId = string.Empty;
        public string WorldId = string.Empty;
        public long Revision;
        public string Target = string.Empty;
        public long CreatedAtUnixMilliseconds;
    }

    /// <summary>共通 wire payload のサイズ・ID・JSON 検査。実行側は操作別 DTO も検査します。</summary>
    public static class AdminContractValidation
    {
        public const int MaximumRequestIdLength = 96;
        public const int MaximumIdentifierLength = 128;
        // NetDataWriter.Put(string) has a ushort length prefix. Packet headers and JSON escaping need headroom.
        public const int MaximumPayloadJsonLength = 56000;
        // Zone control is one bounded LiteNetLib packet in this slice; larger worlds need a hashed chunk protocol.
        public const int MaximumWorldJsonLength = MaximumPayloadJsonLength;

        /// <summary>ファイル名に使う world/job/zone ID。ASCII 英数字、_、- のみを許可します。</summary>
        public static bool IsIdentifier(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 80 || !((value[0] is >= 'a' and <= 'z') || (value[0] is >= 'A' and <= 'Z') || (value[0] is >= '0' and <= '9'))) return false;
            foreach (char character in value)
                if (!(character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-')) return false;
            return true;
        }

        /// <summary>Prefab/Enemy catalog key は階層的な既存キーを許すが、path traversal は許しません。</summary>
        public static bool IsCatalogKey(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumIdentifierLength &&
            value.IndexOf('\0') < 0 && value.IndexOf('\\') < 0 && value.IndexOf("..", StringComparison.Ordinal) < 0 &&
            value.IndexOf('\r') < 0 && value.IndexOf('\n') < 0;

        public static bool IsRequestId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumRequestIdLength &&
            value.IndexOfAny(new[] { '\0', '\r', '\n' }) < 0;

        /// <summary>共有アセンブリは Unity の追加 JSON package に依存しないため、構文検査は境界側で行います。</summary>
        public static bool IsPayloadJson(string? value) => value is not null && Encoding.UTF8.GetByteCount(value) <= MaximumPayloadJsonLength;

        public static bool IsWorldDocument(AdminWorldDocumentDto? document, out string errorCode)
        {
            errorCode = string.Empty;
            if (document is null || document.SchemaVersion != 1 || !IsIdentifier(document.WorldId))
            {
                errorCode = "InvalidWorld";
                return false;
            }

            if (document.ZoneSpecifications is null || document.Placements is null || document.EnemyTuningOverrides is null ||
                document.ZoneSpecifications.Length is < 1 or > 256 || document.Placements.Length > 100000 || document.EnemyTuningOverrides.Length > 100000)
            {
                errorCode = "WorldLimit";
                return false;
            }

            var zoneNames = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            var placementIds = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach (AdminWorldZoneSpecificationDto zone in document.ZoneSpecifications)
            {
                if (zone is null || !IsIdentifier(zone.ZoneName) || !zoneNames.Add(zone.ZoneName) || string.IsNullOrWhiteSpace(zone.ClientScene) || string.IsNullOrWhiteSpace(zone.ServerScene))
                {
                    errorCode = "InvalidZoneSpecification";
                    return false;
                }
            }

            foreach (AdminWorldPlacementDto placement in document.Placements)
            {
                if (placement is null || !placement.Persistent || !placementIds.Add(placement.ObjectId) || !IsIdentifier(placement.ObjectId) || !zoneNames.Contains(placement.ZoneName) ||
                    !Enum.IsDefined(typeof(AdminWorldPlacementKind), placement.Kind) ||
                    placement.SpawnMaxAlive < 0 || placement.SpawnMaxAlive > 10000 || placement.SpawnRadius < 0f || !Finite(placement.SpawnRadius) ||
                    !Finite(placement.PositionX) || !Finite(placement.PositionY) || !Finite(placement.PositionZ) ||
                    !Finite(placement.RotationX) || !Finite(placement.RotationY) || !Finite(placement.RotationZ) || !Finite(placement.RotationW) ||
                    !UnitQuaternion(placement.RotationX, placement.RotationY, placement.RotationZ, placement.RotationW) ||
                    !Finite(placement.ScaleX) || !Finite(placement.ScaleY) || !Finite(placement.ScaleZ) || placement.ScaleX <= 0f || placement.ScaleY <= 0f || placement.ScaleZ <= 0f || !IsMetadata(placement.MetadataJson))
                {
                    errorCode = "InvalidPlacement";
                    return false;
                }
                // Npc はその時点の生存個体であり、save には再生成可能な Spawner だけを残す。
                if ((placement.Kind == AdminWorldPlacementKind.Npc && placement.Persistent) ||
                    (placement.Kind == AdminWorldPlacementKind.Object && !IsCatalogKey(placement.PrefabId)) ||
                    (placement.Kind is AdminWorldPlacementKind.Npc or AdminWorldPlacementKind.Spawner && !IsCatalogKey(placement.EnemyDefinitionId)))
                {
                    errorCode = "InvalidPlacement";
                    return false;
                }
            }

            foreach (AdminEnemyTuningOverrideDto tuning in document.EnemyTuningOverrides)
            {
                if (tuning is null || !zoneNames.Contains(tuning.ZoneName) || !IsCatalogKey(tuning.EnemyDefinitionId) || tuning.ExperienceReward is < 0 or > 1_000_000 || tuning.MaxHealth is < 1f or > 1_000_000f || tuning.AttackDamage is < 0f or > 1_000_000f || tuning.MoveSpeed is < 0f or > 1_000f || tuning.DetectionRadius is < 0f or > 10_000f || tuning.AttackCooldownSec is < 0f or > 300f || tuning.RespawnDelaySec is < 0f or > 86_400f ||
                    !Finite(tuning.MaxHealth) || !Finite(tuning.AttackDamage) || !Finite(tuning.MoveSpeed) || !Finite(tuning.DetectionRadius) ||
                    !Finite(tuning.AttackCooldownSec) || !Finite(tuning.RespawnDelaySec) ||
                    (tuning.Scope != "Type" && tuning.Scope != "Spawner") ||
                    (tuning.Scope == "Spawner" && !IsIdentifier(tuning.TargetId)))
                {
                    errorCode = "InvalidEnemyTuning";
                    return false;
                }
            }
            return true;
        }

        private static bool IsMetadata(string? value) => value is not null && value.Length <= MaximumPayloadJsonLength;
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool UnitQuaternion(float x, float y, float z, float w)
        {
            float squaredLength = x * x + y * y + z * z + w * w;
            return squaredLength > 0.999f && squaredLength < 1.001f;
        }
    }
}
