using System.Diagnostics;
using System.Text.Json;
using Auth.V1;
using Seamless.Admin;

namespace Seamless.E2ETests;

// Explicitly opt in by selecting this target in the native integration build.
public sealed class NativeAdminWorldTests
{
    [Fact]
    public void GatewayAndZoneApplyEditFenceStaleRevisionAndDelete()
    {
        Assert.False(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SEAMLESS_E2E_GATEWAY_EXE")));
        using var cluster = TestCluster.Start();
        var (authChannel, auth) = cluster.CreateAuthClient();
        using var channel = authChannel;
        var account = auth.Register(new RegisterRequest { Username = "aw" + Guid.NewGuid().ToString("N")[..12],
                                                          Password = "artifact-test-password" });
        Assert.True(account.Success, account.Error);
        cluster.ConfigureAdminUsers(account.UserId);
        var root = Directory.CreateTempSubdirectory("native-admin-");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable(
            "SEAMLESS_ADMIN_SERVER_ARTIFACT")!) { UseShellExecute = false, WorkingDirectory = root.FullName };
        var zonePort = TestPaths.FreeUdpPort();
        foreach (var arg in new[] { "-worldPack", "/world",
                                    "-zoneName", "Zone_Default", "-zonePort", zonePort.ToString(), "-zoneIntId",
                                    "1" })
            start.ArgumentList.Add(arg);
        start.Environment["ZONE_ADVERTISE_HOST"] = "127.0.0.1";
        start.Environment["ZONEMANAGER_ADDRESS"] = cluster.ZoneManagerAddress;
        start.Environment["GATEWAY_CONNECTION_KEY"] = cluster.ConnectionKey;
        start.Environment["GATEWAY_SERVER_SECRET"] = cluster.ServerSecret;
        start.Environment["ZONE_TRANSFER_HANDOFF_SECRET"] = Convert.ToBase64String(cluster.ZoneTransferKey);
        start.Environment["ZONE_OUTBOX_STORAGE_ROOT"] = root.FullName;
        start.Environment["ZONE_OUTBOX_LEASE_ADDRESS"] = cluster.ZoneManagerAddress;
        start.Environment["ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL"] = cluster.ZoneOutboxLeaseActiveSecret;
        start.Environment["ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL"] = cluster.ZoneOutboxLeaseRecoverySecret;
        start.Environment["ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS"] = "8";
        start.Environment["ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS"] = "2";
        start.Environment["ZONE_OUTBOX_MAX_PENDING_EVENTS"] = "8";
        start.Environment["ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES"] = "32768";
        start.Environment["ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS"] = "3600";
        start.Environment["ZONE_OUTBOX_MAX_JOURNAL_BYTES"] = "65536";
        start.Environment["SKILL_CATALOG_PATH"] = Path.Combine(
            Path.GetDirectoryName(TestPaths.ResolveServerDll("GatewayRemoteServerDll"))!, "skills.json");
        var port = TestPaths.FreeTcpPort();
        start.ArgumentList.Add("-metricsPort");
        start.ArgumentList.Add(port.ToString());
        using var zone = Process.Start(start)!;
        try
        {
            using var http = new HttpClient();
            Assert.True(TestGameClient.WaitFor(
                () =>
                {
                    try
                    {
                        return http.GetStringAsync($"http://127.0.0.1:{port}/metrics")
                            .GetAwaiter()
                            .GetResult()
                            .Contains("zoneserver_connected_gateways 1\n");
                    }
                    catch (HttpRequestException)
                    {
                        return false;
                    }
                },
                TimeSpan.FromSeconds(30)));
            using var client = TestGameClient.Create();
            Assert.True(client.StartSession(cluster, account.UserId, account.AuthToken) == SessionOutcome.Accepted,
                        client.RejectionReason);
            var opts = new JsonSerializerOptions { IncludeFields = true };
            AdminResultPacket Request(AdminOperation op, object data, long rev = -1)
            {
                var req = new AdminRequestPacket { RequestId = Guid.NewGuid().ToString("N"), Operation = op,
                                                   ExpectedRevision = rev,
                                                   PayloadJson = JsonSerializer.Serialize(data, opts) };
                client.Send(req);
                return Assert.IsType<AdminResultPacket>(
                    client.WaitForAdminResult(req.RequestId, TimeSpan.FromSeconds(15)));
            }
            var before = Request(AdminOperation.GetSnapshot, new {});
            Assert.True(before.Succeeded, before.ErrorCode);
            Assert.Contains("example-cube",before.PayloadJson);
            var placed =
                Request(AdminOperation.UpdateWorldObject,
                        new AdminWorldPlacementDto { ObjectId = "transport-test", ZoneName = "Zone_Default",
                                                     Persistent = true, PrefabId = "Admin/Builtin/Sphere",
                                                     ScaleX = 2, ScaleY = 3, ScaleZ = 4 },
                        before.WorldRevision);
            Assert.True(placed.Succeeded, placed.ErrorCode);
            Assert.Equal(before.WorldRevision + 1, placed.WorldRevision);
            var doc = Request(AdminOperation.GetSnapshot, new {});
            Assert.Contains("transport-test", doc.PayloadJson);
            Assert.Equal("RevisionConflict", Request(AdminOperation.DeleteWorldObject,
                                                     new { ObjectId = "transport-test" }, before.WorldRevision)
                                                 .ErrorCode);
            var saved = Request(AdminOperation.SaveWorld,
                                new AdminWorldSaveRequest { WorldId = "transport-world" }, placed.WorldRevision);
            Assert.True(saved.Succeeded, saved.ErrorCode);
            var document = JsonSerializer.Deserialize<AdminWorldDocumentDto>(saved.PayloadJson, opts)!;
            Assert.Equal("transport-world", document.WorldId);
            Assert.False(string.IsNullOrEmpty(document.SaveId));
            var removed = Request(AdminOperation.DeleteWorldObject, new { ObjectId = "transport-test" },
                                  placed.WorldRevision);
            Assert.True(removed.Succeeded, removed.ErrorCode);
            Assert.DoesNotContain("transport-test", Request(AdminOperation.GetSnapshot, new {}).PayloadJson);
            var restored =
                Request(AdminOperation.LoadWorld,
                        new AdminWorldLoadRequest { WorldId = document.WorldId, SaveId = document.SaveId },
                        removed.WorldRevision);
            Assert.True(restored.Succeeded, restored.ErrorCode);
            var stored = JsonSerializer.Deserialize<AdminWorldDocumentDto>(
                Request(AdminOperation.GetSnapshot, new {}).PayloadJson, opts)!;
            var sphere = Assert.Single(stored.Placements, value => value.ObjectId == "transport-test");
            Assert.Equal((2f, 3f, 4f), (sphere.ScaleX, sphere.ScaleY, sphere.ScaleZ));
            Assert.True(sphere.Persistent);
        }
        finally
        {
            if (!zone.HasExited)
            {
                zone.Kill();
                zone.WaitForExit();
            }
            root.Delete(true);
        }
    }
}
