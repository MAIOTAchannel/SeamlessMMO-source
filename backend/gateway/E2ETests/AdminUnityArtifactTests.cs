using System.Diagnostics;
using System.Text.Json;
using Auth.V1;
using Seamless.Admin;

namespace Seamless.E2ETests;

public sealed class UnityAdminArtifactFactAttribute : FactAttribute
{
    public UnityAdminArtifactFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SEAMLESS_ADMIN_SERVER_ARTIFACT")))
            Skip = "Set SEAMLESS_ADMIN_SERVER_ARTIFACT to a built admin world server executable.";
    }
}

public sealed class AdminUnityArtifactTests
{
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    [UnityAdminArtifactFact]
    public void BuiltUnityServerAppliesEditsReplicatesToLateJoinerAndRestoresSavedVersion()
    {
        using var cluster = TestCluster.Start();
        var (adminId, adminToken) = Register(cluster);
        cluster.ConfigureAdminUsers(adminId);
        string executable = Path.GetFullPath(Environment.GetEnvironmentVariable("SEAMLESS_ADMIN_SERVER_ARTIFACT")!);
        Assert.True(File.Exists(executable));
        string output = Environment.GetEnvironmentVariable("SEAMLESS_ADMIN_ARTIFACT_RESULTS") ?? Path.Combine(Path.GetTempPath(), "admin-artifact-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        string log = Path.Combine(output, "unity-server.log");
        // A previous run's registration line must not satisfy this run's readiness check.
        if (File.Exists(log)) File.Move(log, Path.Combine(output, "unity-server-previous-" + Guid.NewGuid().ToString("N") + ".log"));
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (string argument in new[] { "-batchmode", "-nographics", "-zonePort", TestPaths.FreeUdpPort().ToString(), "-zoneName", "Zone_Default", "-zoneIntId", "1", "-logFile", log }) start.ArgumentList.Add(argument);
        start.Environment["ZONEMANAGER_ADDRESS"] = cluster.ZoneManagerAddress;
        start.Environment["ZONE_ADVERTISE_HOST"] = "127.0.0.1";
        start.Environment["ZONE_INT_ID"] = "1";
        start.Environment["GATEWAY_CONNECTION_KEY"] = cluster.ConnectionKey;
        start.Environment["GATEWAY_SERVER_SECRET"] = cluster.ServerSecret;
        start.Environment["ZONESERVER_METRICS_DISABLED"] = "true";
        start.Environment["ZONE_TRANSFER_HANDOFF_SECRET"] = Convert.ToBase64String(cluster.ZoneTransferKey);
        start.Environment["ZONE_OUTBOX_STORAGE_ROOT"] = Directory.CreateDirectory(Path.Combine(output, "outbox-" + Guid.NewGuid().ToString("N"))).FullName;
        start.Environment["ZONE_OUTBOX_LEASE_ADDRESS"] = cluster.ZoneManagerAddress;
        start.Environment["ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL"] = cluster.ZoneOutboxLeaseActiveSecret;
        start.Environment["ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL"] = cluster.ZoneOutboxLeaseRecoverySecret;
        start.Environment["ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS"] = "8";
        start.Environment["ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS"] = "2";
        start.Environment["ZONE_OUTBOX_MAX_PENDING_EVENTS"] = "8";
        start.Environment["ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES"] = "32768";
        start.Environment["ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS"] = "3600";
        start.Environment["ZONE_OUTBOX_MAX_JOURNAL_BYTES"] = "65536";
        start.Environment["SKILL_CATALOG_PATH"] = Path.Combine(Path.GetDirectoryName(TestPaths.ResolveServerDll("GatewayRemoteServerDll"))!, "skills.json");
        using Process process = Process.Start(start)!;
        try
        {
            Assert.True(TestGameClient.WaitFor(() => !process.HasExited && ReadShared(log).Contains("[ZoneManagerRegistrar] Registered:"), Timeout), "Built Unity server did not register. Inspect unity-server.log.");
            using var admin = TestGameClient.Create();
            admin.EnableWorldInterest = true;
            Assert.True(admin.StartSession(cluster, adminId, adminToken, timeout: Timeout) == SessionOutcome.Accepted, admin.RejectionReason);
            var snapshot = Request(admin, AdminOperation.GetSnapshot, new { });
            DateTime snapshotDeadline = DateTime.UtcNow + Timeout;
            while (!snapshot.Succeeded && snapshot.ErrorCode is "NotFound" or "NoAuthoritativeSource" && DateTime.UtcNow < snapshotDeadline)
            {
                Thread.Sleep(100);
                snapshot = Request(admin, AdminOperation.GetSnapshot, new { });
            }
            Assert.True(snapshot.Succeeded, snapshot.ErrorCode);
            long revision = snapshot.WorldRevision;
            var initial = JsonSerializer.Deserialize<AdminWorldDocumentDto>(snapshot.PayloadJson, Json)!;
            Assert.Contains(initial.Placements, placement => placement.ObjectId == "example-cube");
            var placement = new AdminWorldPlacementDto
            {
                ObjectId = "artifact-cube", ZoneName = "Zone_Default", Kind = AdminWorldPlacementKind.Object, Persistent = true,
                // Placement coordinates are Zone-local. DebugScene_PP has world origin (50,0,50), so local
                // (5,2,5) observes the same area as the former world-space (55,2,55) fixture.
                PrefabId = "Admin/Builtin/Cube", PositionX = 5, PositionY = 2, PositionZ = 5, ScaleX = 2, ScaleY = 3, ScaleZ = 4,
            };
            var placed = Request(admin, AdminOperation.UpdateWorldObject, placement, revision);
            Assert.True(placed.Succeeded, placed.ErrorCode);
            revision = placed.WorldRevision;
            var (observerId, observerToken) = Register(cluster);
            using var observer = TestGameClient.Create();
            observer.EnableWorldInterest = true;
            Assert.True(observer.StartSession(cluster, observerId, observerToken, timeout: Timeout) == SessionOutcome.Accepted, observer.RejectionReason);
            Assert.True(TestGameClient.WaitFor(() => observer.AdminObjectStates.Any(state => state.ObjectId == placement.ObjectId && state.ScaleY == 3), Timeout), "Late join did not receive authoritative placement transform.");
            var stale = Request(admin, AdminOperation.UpdateWorldObject, placement, snapshot.WorldRevision);
            Assert.False(stale.Succeeded);
            Assert.Equal("RevisionConflict", stale.ErrorCode);
            placement.PrefabId = "Unregistered/Prefab";
            var invalid = Request(admin, AdminOperation.UpdateWorldObject, placement, revision);
            Assert.False(invalid.Succeeded);
            placement.PrefabId = "Admin/Builtin/Cube";
            var npc = new AdminWorldPlacementDto
            {
                ObjectId = "artifact-npc", ZoneName = "Zone_Default", Kind = AdminWorldPlacementKind.Npc, Persistent = false,
                PrefabId = "Entity/Enemy01", EnemyDefinitionId = "enemy01", PositionX = 8, PositionY = 2, PositionZ = 8,
            };
            var spawned = Request(admin, AdminOperation.SpawnNpc, npc, revision);
            Assert.True(spawned.Succeeded, spawned.ErrorCode);
            revision = spawned.WorldRevision;
            var tuned = Request(admin, AdminOperation.UpdateEnemyTuning, new AdminEnemyTuningOverrideDto
            {
                Scope = "Entity", TargetId = npc.ObjectId, EnemyDefinitionId = "enemy01", ZoneName = "Zone_Default",
                MaxHealth = 150, AttackDamage = 7, MoveSpeed = 2, DetectionRadius = 12, AttackCooldownSec = 2, ExperienceReward = 5, RespawnDelaySec = 10,
            }, revision);
            Assert.True(tuned.Succeeded, tuned.ErrorCode);
            revision = tuned.WorldRevision;
            npc.ObjectId = "artifact-spawner"; npc.Kind = AdminWorldPlacementKind.Spawner; npc.Persistent = true; npc.SpawnMaxAlive = 1; npc.SpawnRadius = 3;
            var spawner = Request(admin, AdminOperation.UpdateWorldObject, npc, revision);
            Assert.True(spawner.Succeeded, spawner.ErrorCode);
            revision = spawner.WorldRevision;
            var live = JsonSerializer.Deserialize<AdminWorldDocumentDto>(Request(admin, AdminOperation.GetSnapshot, new { }).PayloadJson, Json)!;
            Assert.Contains(live.Placements, item => item.ObjectId == "artifact-npc" && !item.Persistent);
            Assert.Contains(live.Placements, item => item.ObjectId == placement.ObjectId && item.PrefabId == "Admin/Builtin/Cube");
            var saved = Request(admin, AdminOperation.SaveWorld, new AdminWorldSaveRequest { WorldId = "artifact-world" }, revision);
            Assert.True(saved.Succeeded, saved.ErrorCode);
            var savedWorld = JsonSerializer.Deserialize<AdminWorldDocumentDto>(saved.PayloadJson, Json)!;
            Assert.False(string.IsNullOrEmpty(savedWorld.SaveId));
            Assert.DoesNotContain(savedWorld.Placements, item => item.ObjectId == "artifact-npc");
            Assert.Contains(savedWorld.Placements, item => item.ObjectId == "artifact-spawner" && item.Persistent);
            File.WriteAllText(Path.Combine(output, "saved-world.json"), saved.PayloadJson);
            var queued = Request(admin, AdminOperation.BuildWorld, new AdminBuildWorldRequest
            {
                WorldId = savedWorld.WorldId, SaveId = savedWorld.SaveId, Target = AdminBuildTarget.Windows,
            });
            Assert.True(queued.Succeeded, queued.ErrorCode);
            var buildJob = JsonSerializer.Deserialize<AdminBuildJobSummaryDto>(queued.PayloadJson, Json)!;
            Assert.Equal(savedWorld.Revision, buildJob.Revision);
            File.Copy(Path.Combine(cluster.AdminBuildQueuePath, buildJob.JobId + ".request.json"),
                Path.Combine(output, buildJob.JobId + ".request.json"), overwrite: true);
            var deleted = Request(admin, AdminOperation.DeleteWorldObject, new { placement.ObjectId }, revision);
            Assert.True(deleted.Succeeded, deleted.ErrorCode);
            var restored = Request(admin, AdminOperation.LoadWorld, new AdminWorldLoadRequest { WorldId = savedWorld.WorldId, SaveId = savedWorld.SaveId }, deleted.WorldRevision);
            Assert.True(restored.Succeeded, restored.ErrorCode);
            var final = Request(admin, AdminOperation.GetSnapshot, new { });
            Assert.True(final.Succeeded, final.ErrorCode);
            var finalWorld = JsonSerializer.Deserialize<AdminWorldDocumentDto>(final.PayloadJson, Json)!;
            Assert.Contains(finalWorld.Placements, item => item.ObjectId == placement.ObjectId && item.ScaleY == 3);
            var distant = new AdminWorldPlacementDto { ObjectId = "artifact-distant", ZoneName = "Zone_Default", Kind = AdminWorldPlacementKind.Object, Persistent = false, PrefabId = "Admin/Builtin/Sphere", PositionX = 500, PositionY = 2, PositionZ = 500 };
            var farPlaced = Request(admin, AdminOperation.UpdateWorldObject, distant, final.WorldRevision);
            Assert.True(farPlaced.Succeeded, farPlaced.ErrorCode);
            var observed = Request(admin, AdminOperation.Observe, new AdminObserveRequest { ObservationId = "artifact-camera", CenterX = 500, CenterY = 2, CenterZ = 500, Radius = 80 });
            Assert.True(observed.Succeeded, observed.ErrorCode);
            Assert.True(TestGameClient.WaitFor(() => admin.AdminObjectStates.Any(state => state.ObjectId == distant.ObjectId), Timeout), "Free-camera observation did not receive a distant object.");
            File.WriteAllText(Path.Combine(output, "verified-world.json"), final.PayloadJson);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(15000); }
        }
    }

    private static AdminResultPacket Request(TestGameClient client, AdminOperation operation, object payload, long revision = -1)
    {
        var packet = new AdminRequestPacket { RequestId = Guid.NewGuid().ToString("N"), Operation = operation, PayloadJson = JsonSerializer.Serialize(payload, Json), ExpectedRevision = revision };
        client.Send(packet);
        var result = client.WaitForAdminResult(packet.RequestId, Timeout);
        Assert.NotNull(result);
        return result;
    }

    private static (string, string) Register(TestCluster cluster)
    {
        var (channel, auth) = cluster.CreateAuthClient();
        using (channel)
        {
            var reply = auth.Register(new RegisterRequest { Username = "unity_admin_" + Guid.NewGuid().ToString("N")[..12], Password = "artifact-test-password" });
            Assert.True(reply.Success, reply.Error);
            return (reply.UserId, reply.AuthToken);
        }
    }

    private static string ReadShared(string path)
    {
        if (!File.Exists(path)) return string.Empty;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
