using GatewayServer;
using LiteNetLib.Utils;
using Seamless.Admin;

namespace GatewayServer.Tests;

public sealed class AdminWorldStoreTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Constructor_RejectsBlankPathWithSettingName(string path)
    {
        var error = Assert.Throws<AdminWorldStoreConfigurationException>(() => new AdminWorldStore(path));
        Assert.Contains("SEAMLESS_ADMIN_WORLD_STORE", error.Message);
    }

    [Fact]
    public void Constructor_ReportsUnusablePathWithoutMovingExistingData()
    {
        string directory = CreateDirectory();
        try
        {
            string occupied = Path.Combine(directory, "existing-file");
            File.WriteAllText(occupied, "keep");
            var error = Assert.Throws<AdminWorldStoreConfigurationException>(() => new AdminWorldStore(occupied));
            Assert.Contains("SEAMLESS_ADMIN_WORLD_STORE", error.Message);
            Assert.Contains(occupied, error.Message);
            Assert.Contains("no data was relocated", error.Message);
            Assert.Equal("keep", File.ReadAllText(occupied));
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void Constructor_WritabilityProbeLeavesExistingDataAndNoProbeFiles()
    {
        string directory = CreateDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "existing.txt"), "keep");
            _ = new AdminWorldStore(directory);
            Assert.Equal("keep", File.ReadAllText(Path.Combine(directory, "existing.txt")));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally { DeleteDirectory(directory); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Save_RejectsOversizedMergedWorldWithoutChangingDurableState(bool escapedMetadata)
    {
        string directory = CreateDirectory();
        try
        {
            var store = new AdminWorldStore(directory);
            var first = Document("world-a", 1);
            var second = Document("world-a", 2, "zone-b", "object-b");
            string metadata = escapedMetadata ? new string('\u3042', 6000) : new string('a', 36000);
            first.Placements[0].MetadataJson = metadata;
            second.Placements[0].MetadataJson = metadata;
            Assert.True(store.TrySave("save-a", "zone-a", first, out var saved, out _));
            string path = Path.Combine(directory, "world-a.world.json");
            byte[] before = File.ReadAllBytes(path);

            Assert.False(store.TrySave("save-b", "zone-b", second, out _, out string error));
            Assert.Equal("WorldLimit", error);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.True(new AdminWorldStore(directory).TryLoad("world-a", "", out var latest, out _));
            Assert.Equal(saved.SaveId, latest.SaveId);
            Assert.Single(store.ListMetadata());
            Assert.True(new AdminBuildJobStore(Path.Combine(directory, "queue")).TryEnqueue(latest, AdminBuildTarget.Linux, out _, out _));

            // A rejected request must remain retryable after the snapshot is reduced.
            second.Placements[0].MetadataJson = "";
            Assert.True(store.TrySave("save-b", "zone-b", second, out var retried, out _));
            Assert.Equal(2, retried.Revision);
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void Save_IsIdempotentAndPreservesImmutableVersions()
    {
        string directory = CreateDirectory();
        try
        {
            var store = new AdminWorldStore(directory);
            Assert.True(store.TrySave("save-request-a", "zone-a", Document("world-a", 4), out AdminWorldDocumentDto first, out string error));
            Assert.Equal(string.Empty, error);
            Assert.Equal(1, first.Revision);
            Assert.True(AdminContractValidation.IsIdentifier(first.SaveId));

            Assert.True(store.TrySave("save-request-a", "zone-a", Document("world-a", 4), out AdminWorldDocumentDto replay, out error));
            Assert.Equal(first.SaveId, replay.SaveId);
            Assert.Equal(first.Revision, replay.Revision);

            Assert.True(store.TrySave("save-request-b", "zone-a", Document("world-a", 5), out AdminWorldDocumentDto second, out error));
            Assert.Equal(2, second.Revision);
            Assert.NotEqual(first.SaveId, second.SaveId);

            Assert.True(store.TryLoad("world-a", first.SaveId, out AdminWorldDocumentDto historical, out error));
            Assert.Equal(1, historical.Revision);
            Assert.Equal(4, historical.SourceRevision);
            Assert.True(store.TryLoad("world-a", second.SaveId, out AdminWorldDocumentDto current, out error));
            Assert.Equal(2, current.Revision);
            Assert.Equal(5, current.SourceRevision);
            Assert.True(store.TryLoad("world-a", string.Empty, out AdminWorldDocumentDto latest, out error));
            Assert.Equal(second.SaveId, latest.SaveId);
            Assert.Equal(2, latest.Revision);
            Assert.True(store.TryLoad("world-a", "   ", out latest, out error));
            Assert.Equal(second.SaveId, latest.SaveId);

            AdminWorldMetadataDto[] history = store.ListMetadata().ToArray();
            Assert.Equal(2, history.Length);
            Assert.Equal(second.SaveId, history[0].SaveId);
            Assert.Equal(first.SaveId, history[1].SaveId);
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void Save_RejectsTransientSnapshotsAndPreservesOtherZoneSnapshots()
    {
        string directory = CreateDirectory();
        try
        {
            var store = new AdminWorldStore(directory);
            Assert.True(store.TrySave("save-request-a", "zone-a", Document("world-a", 9), out AdminWorldDocumentDto first, out _));
            Assert.True(store.TrySave("save-request-b", "zone-b", Document("world-a", 1, "zone-b", "object-b"), out AdminWorldDocumentDto second, out _));
            AdminWorldDocumentDto editedA = Document("world-a", 10);
            editedA.Placements[0].PositionX = 99f;
            Assert.True(store.TrySave("save-request-c", "zone-a", editedA, out AdminWorldDocumentDto third, out _));
            Assert.Contains(third.Placements, item => item.ObjectId == "object-b" && item.ZoneName == "zone-b");
            Assert.Contains(third.Placements, item => item.ObjectId == "object-a" && item.PositionX == 99f);
            Assert.Contains(third.ZoneSpecifications, item => item.ZoneName == "zone-b");
            Assert.True(store.TryLoad("world-a", second.SaveId, out AdminWorldDocumentDto secondVersion, out _));
            Assert.DoesNotContain(secondVersion.Placements, item => item.ObjectId == "object-a" && item.PositionX == 99f);

            AdminWorldDocumentDto transient = Document("world-b", 1);
            transient.Placements[0].Persistent = false;
            Assert.False(store.TrySave("save-request-d", "zone-a", transient, out _, out string error));
            Assert.Equal("InvalidPlacement", error);
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void BuildQueue_UsesImmutableEmbeddedWorldAndRejectsInvalidTarget()
    {
        string directory = CreateDirectory();
        try
        {
            var queue = new AdminBuildJobStore(directory);
            AdminWorldDocumentDto document = Document("world-a", 1);
            document.SaveId = "save-a";
            document.Revision = 3;
            Assert.True(queue.TryEnqueue(document, AdminBuildTarget.Windows, out AdminBuildJobDescriptorDto job, out string error));
            Assert.Equal("windows", job.Target);
            Assert.Contains("world-a", job.WorldJson, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(directory, job.JobId + ".request.json")));
            Assert.False(queue.TryEnqueue(document, (AdminBuildTarget)99, out _, out error));
            Assert.Equal("InvalidTarget", error);
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void WirePayloadLimit_FitsNetPacketProcessorStringEncoding()
    {
        string payload = new string('a', AdminContractValidation.MaximumPayloadJsonLength);
        Assert.True(AdminContractValidation.IsPayloadJson(payload));
        var writer = new NetDataWriter();
        var processor = new NetPacketProcessor();
        processor.Write(writer, new AdminResultPacket { RequestId = "request-a", Succeeded = true, PayloadJson = payload });
        Assert.True(writer.Length < ushort.MaxValue);
        Assert.False(AdminContractValidation.IsPayloadJson(payload + "a"));
    }

    [Fact]
    public void WorldValidation_RejectsPersistentNpcAndUnknownOrUnsafeSavedTuningScope()
    {
        AdminWorldDocumentDto npc = Document("world-a", 1);
        npc.Placements[0].Kind = AdminWorldPlacementKind.Npc;
        npc.Placements[0].EnemyDefinitionId = "enemy/slime";
        npc.Placements[0].PrefabId = string.Empty;
        Assert.False(AdminContractValidation.IsWorldDocument(npc, out string error));
        Assert.Equal("InvalidPlacement", error);

        AdminWorldDocumentDto unknownScope = Document("world-a", 1);
        unknownScope.EnemyTuningOverrides = [new AdminEnemyTuningOverrideDto
        {
            ZoneName = "zone-a", Scope = "Anything", EnemyDefinitionId = "enemy/slime", MaxHealth = 1f,
        }];
        Assert.False(AdminContractValidation.IsWorldDocument(unknownScope, out error));
        Assert.Equal("InvalidEnemyTuning", error);

        AdminWorldDocumentDto spawnerScope = Document("world-a", 1);
        spawnerScope.EnemyTuningOverrides = [new AdminEnemyTuningOverrideDto
        {
            ZoneName = "zone-a", Scope = "Spawner", TargetId = "", EnemyDefinitionId = "enemy/slime", MaxHealth = 1f,
        }];
        Assert.False(AdminContractValidation.IsWorldDocument(spawnerScope, out error));
        Assert.Equal("InvalidEnemyTuning", error);
    }

    [Fact]
    public void WorldValidation_RequiresPositiveHealthButAcceptsZeroNonHealthTuning()
    {
        AdminWorldDocumentDto document = Document("world-a", 1);
        document.EnemyTuningOverrides = [new AdminEnemyTuningOverrideDto
        {
            ZoneName = "zone-a", Scope = "Type", EnemyDefinitionId = "enemy/slime",
            MaxHealth = 0f, AttackDamage = 0f, MoveSpeed = 0f, DetectionRadius = 0f, AttackCooldownSec = 0f,
        }];
        Assert.False(AdminContractValidation.IsWorldDocument(document, out string error));
        Assert.Equal("InvalidEnemyTuning", error);

        document.EnemyTuningOverrides[0].MaxHealth = 1f;
        Assert.True(AdminContractValidation.IsWorldDocument(document, out error));
        Assert.Equal(string.Empty, error);
    }

    private static AdminWorldDocumentDto Document(string worldId, long sourceRevision, string zoneName = "zone-a", string objectId = "object-a") => new()
    {
        WorldId = worldId,
        SourceRevision = sourceRevision,
        ZoneSpecifications = [new AdminWorldZoneSpecificationDto { ZoneName = zoneName, ClientScene = "Assets/Scenes/ZoneA.unity", ServerScene = "Assets/Scenes/ZoneA_Server.unity" }],
        Placements = [new AdminWorldPlacementDto { ObjectId = objectId, ZoneName = zoneName, PrefabId = "builtin/Cube", Kind = AdminWorldPlacementKind.Object, Persistent = true }],
    };

    private static string CreateDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "seamless-admin-world-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteDirectory(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); } catch { }
    }
}
