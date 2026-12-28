using System.Net;
using LiteNetLib;
using Seamless.Admin;
using Seamless.Networking;
using Seamless.Progression;
using Seamless.Trading;

static class ContractVectors
{
    internal static object ChannelFragments()
    {
        ulong hash = BoundedEventChannelPolicy.PacketHash<ZoneProgressEventRequest2Packet>();
        var policy = new BoundedEventChannelPolicy(new BoundedEventChannelCapacity(2, 1), hash);
        var manager = new NetManager(new EventBasedNetListener());
        var peer = new NetPeer(manager, new IPEndPoint(IPAddress.Loopback, 1), 0);
        if (!policy.Prepare(peer) || policy.TryReserveReorderWindow(peer) is null || !policy.PublishPreparedCurrent(peer))
            throw new InvalidOperationException("Could not create prepared peer fixture.");
        byte[] payload = BitConverter.GetBytes(hash);
        var begin = new List<object>();
        foreach (int total in new[] { 0, 1, 35, 36 })
        foreach (byte[] data in new[] { payload, payload[..7], new byte[8] }) {
            var reservation = policy.TryBegin(peer, 0, (ushort)total, data, 0, data.Length);
            begin.Add(new { Total = total, Hex = Convert.ToHexString(data), Valid = reservation != null });
            if (reservation != null) policy.Release(reservation, ChannelThreeFragmentReleaseReason.Completed);
        }
        var retain = new List<object>();
        foreach (var (part, retained, length) in new[] { (0, 0, -1), (0, 0, 34816), (0, 0, 34817), (34, 0, 8),
            (35, 0, 8), (1, 34815, 1), (1, 34816, 0), (1, 34816, 1) }) {
            var reservation = policy.TryBegin(peer, 0, 35, payload, 0, payload.Length);
            if (retained != 0 && !policy.TryRetain(reservation, 0, retained)) throw new InvalidOperationException();
            retain.Add(new { Part = part, Retained = retained, Length = length, Valid = policy.TryRetain(reservation, (ushort)part, length) });
            policy.Release(reservation, ChannelThreeFragmentReleaseReason.Completed);
        }
        var completion = new List<object>();
        foreach (int length in new[] { -1, 0, 1, 34816, 34817 }) {
            var reservation = policy.TryBegin(peer, 0, 35, payload, 0, payload.Length);
            completion.Add(new { Length = length, Valid = policy.TryAllocateCompleted(reservation, length) });
            policy.Release(reservation, ChannelThreeFragmentReleaseReason.Completed);
        }
        return new { Hash = hash, Begin = begin, Retain = retain, Completion = completion };
    }

    internal static object Defaults() => new {
        Combat = Enum.GetValues<CombatFaction>().Select(f => (int)f),
        AdminOperations = Enum.GetValues<AdminOperation>().Select(f => (int)f),
        NormalProtocol = new NormalProgressCommandEnvelope().ProtocolVersion,
        PlacementProtocol = new ZonePlacementRequest().ProtocolVersion,
        FriendCommandProtocol = new FriendCommandRequest().ProtocolVersion,
        FriendReadProtocol = new FriendReadRequest().ProtocolVersion,
        TradeProtocol = new TradeRequest().ProtocolVersion,
        RecoveryProtocol = new LifecycleRecoveryCheckpointRequest().ProtocolVersion
    };

    internal static object AdminWorld()
    {
        var results = new List<object>();
        foreach (string variant in new[] { "valid", "world", "zones", "zoneScene", "duplicateZone", "npc",
            "objectKey", "rotation", "scale", "zoneMismatch", "tuningTarget", "tuningBoundary" }) {
            var zone = new AdminWorldZoneSpecificationDto { ZoneName = "zone", ClientScene = "光🌿", ServerScene = "server" };
            var placement = new AdminWorldPlacementDto { ZoneName = "zone", ObjectId = "o1", PrefabId = "path/prefab" };
            var tuning = new AdminEnemyTuningOverrideDto { ZoneName = "zone", EnemyDefinitionId = "enemy",
                Scope = "Spawner", TargetId = "spawner", MaxHealth = 1 };
            var world = new AdminWorldDocumentDto { WorldId = "world", ZoneSpecifications = new[] { zone },
                Placements = new[] { placement }, EnemyTuningOverrides = new[] { tuning } };
            switch (variant) {
                case "world": world.WorldId = "🌿"; break;
                case "zones": world.ZoneSpecifications = []; break;
                case "zoneScene": zone.ClientScene = "\u3000"; break;
                case "duplicateZone": world.ZoneSpecifications = new[] { zone, zone }; break;
                case "npc": placement.Kind = AdminWorldPlacementKind.Npc; break;
                case "objectKey": placement.PrefabId = "../prefab"; break;
                case "rotation": placement.RotationW = 0.99f; break;
                case "scale": placement.ScaleY = 0; break;
                case "zoneMismatch": placement.ZoneName = "other"; break;
                case "tuningTarget": tuning.TargetId = ""; break;
                case "tuningBoundary": tuning.RespawnDelaySec = 86400; tuning.ExperienceReward = 1000000; break;
            }
            bool valid = AdminContractValidation.IsWorldDocument(world, out string error);
            results.Add(new { Variant = variant, Valid = valid, Error = error });
        }
        return results;
    }
}
