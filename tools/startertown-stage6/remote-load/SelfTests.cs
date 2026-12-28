using LiteNetLib.Utils;
using NetworkPackets.Entity;
using NetworkPackets.Zone;

namespace StarterTown.RemoteLoad;

internal static class SelfTests
{
    internal static int Run()
    {
        int checkedCount = 0;
        try
        {
            void Check(bool condition) { if (!condition) throw new ToolFailure("SelfTestAssertion"); checkedCount++; }
            void Refuses(Action action) { try { action(); } catch (ToolFailure) { checkedCount++; return; } throw new ToolFailure("ExpectedRefusal"); }
            PendingReplaySelfTests.Run(Check);
            CompletedTerminalSelfTests.Run(Check);
            CommandTerminalRuleSelfTests.Run(Check);
            RetirementHelloSelfTests.Run(Check);
            var noLoginReport = RemoteBot.ReportIdentity("", false, 7);
            Check(noLoginReport.UserIdSha256 == null && noLoginReport.FinalReloginClass == null);
            var loggedInReport = RemoteBot.ReportIdentity("abc", false, 7);
            Check(loggedInReport.UserIdSha256 == "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD");
            Check(loggedInReport.FinalReloginClass == null);
            var verifiedReport = RemoteBot.ReportIdentity("abc", true, 7);
            Check(verifiedReport.UserIdSha256 == loggedInReport.UserIdSha256 && verifiedReport.FinalReloginClass == 7);
            Check(RemoteBot.ReportIdentity("fixture-利用者", true, 0) ==
                ("7A46D05CCB93BCEC1FCB4211CC018CF21C3F7F1E2AE3C15790B2FD020A7B5BD1", (int?)0));
            // Exercise the final Result-after-Dispose order without starting a socket or authenticating.
            var reportBot = (RemoteBot)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RemoteBot));
            void ReportField(string name, object value) => typeof(RemoteBot).GetField(name,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(reportBot, value);
            ReportField("_target", new ZoneTarget(21, "StarterTown", "http://127.0.0.1:21121/metrics", 1, DateTimeOffset.UtcNow, new string('A', 64), "fixture", Guid.NewGuid().ToString("D"), 1));
            ReportField("_commands", new ClientProgressCommandState());
            ReportField("_replay", new PendingReplay());
            ReportField("_completedTerminals", new CompletedTerminalLedger());
            ReportField("_retirementHello", new RetirementHello());
            ReportField("_processor", new DiagnosticPacketProcessor());
            ReportField("_net", new LiteNetLib.NetManager(new LiteNetLib.EventBasedNetListener()));
            ReportField("_boot", ""); ReportField("_userId", "abc"); ReportField("_token", "synthetic-secret");
            ReportField("_reportUserIdSha256", loggedInReport.UserIdSha256!);
            ReportField("_expectedClass", 7); ReportField("<ReloginVerified>k__BackingField", true);
            var beforeDispose = reportBot.Result(); reportBot.Dispose(); var afterDispose = reportBot.Result();
            Check(afterDispose == beforeDispose && afterDispose.UserIdSha256 == loggedInReport.UserIdSha256 && afterDispose.FinalReloginClass == 7);
            string reportJson = System.Text.Json.JsonSerializer.Serialize(afterDispose, Configuration.JsonOptions);
            Check(!reportJson.Contains("abc", StringComparison.Ordinal) && !reportJson.Contains("synthetic-secret", StringComparison.Ordinal));
            var identity = new ClientProgressIdentity("fixture-user", "11111111-1111-1111-1111-111111111111");
            var state = new ClientProgressCommandState();
            Check(!state.ApplyAccepted(identity, 1, 1, 1, 0));
            Check(state.ApplyAccepted(identity, 2, 4, 2, 3));
            Check(state.TryGetNextMetadata(identity, out var metadata));
            byte[] bytes = [1, 2, 3];
            Check(state.TryFreezePending(identity, "SetCharacterClass", metadata, bytes, out var pending));
            bytes[0] = 99; Check(pending.SerializedBytes[0] == 1);
            Check(!state.TryCompleteTerminal(identity, new ProgressTerminalPacket { ProtocolVersion = 2, Operation = "SetCharacterClass", Outcome = "Unavailable", CommandEpoch = 4, RequestedSequence = 2, NextSequence = 2, ProgressRevision = 3 }, out _));
            Check(state.HasPendingCommand);
            Check(!state.TryCompleteTerminal(identity, new ProgressTerminalPacket { ProtocolVersion = 2, Operation = "SetCharacterClass", Outcome = "Ok", Recorded = true, CommandEpoch = 4, RequestedSequence = 3, NextSequence = 4, ProgressRevision = 4 }, out _));
            Check(state.TryCompleteTerminal(identity, new ProgressTerminalPacket { ProtocolVersion = 2, Operation = "SetCharacterClass", Outcome = "Ok", Recorded = true, CommandEpoch = 4, RequestedSequence = 2, NextSequence = 3, ProgressRevision = 4 }, out _));
            var batch = new BatchState();
            batch.Begin(new() { ProtocolVersion = 2, BatchSequence = 1, Kind = 2, Operation = "SetCharacterClass", CommandEpoch = 4, RequestedSequence = 2, ChangedDomainMask = 8, ProgressRevision = 4, StatusCount = 1 });
            batch.Observe(new StatusStatePacket { Class = 1, Level = 1, CurrentHealth = 10, MaxHealth = 10 });
            batch.End(new() { ProtocolVersion = 2, BatchSequence = 1, Kind = 2, Operation = "SetCharacterClass", CommandEpoch = 4, RequestedSequence = 2, ChangedDomainMask = 8, ProgressRevision = 4, StatusCount = 1 });
            Check(batch.Class == 1 && batch.Completed?.ProgressRevision == 4);
            Refuses(() => new BatchState().End(new()));
            var missing = new BatchState(); missing.Begin(new() { ProtocolVersion = 2, BatchSequence = 1, Kind = 2, Operation = "SetCharacterClass", CommandEpoch = 1, RequestedSequence = 1, ChangedDomainMask = 8, StatusCount = 1 });
            Refuses(() => missing.End(new() { ProtocolVersion = 2, BatchSequence = 1, Kind = 2, Operation = "SetCharacterClass", CommandEpoch = 1, RequestedSequence = 1, ChangedDomainMask = 8, StatusCount = 1 }));
            Refuses(() => Metrics.Parse(""));
            Refuses(() => Metrics.Parse("zoneserver_ticks_total NaN"));
            Refuses(() => Configuration.ValidateZones([]));
            var processor = new NetPacketProcessor(); int owner = 0;
            processor.SubscribeReusable<SpawnEntityPacket>(p => owner = p.IsOwner ? p.EntityId : 0);
            var writer = new NetDataWriter(); processor.Write(writer, new SpawnEntityPacket { EntityId = 5, EntityType = "Player", IsOwner = true });
            processor.ReadAllPackets(new NetDataReader(writer.CopyData())); Check(owner == 5);
            string nonce = ""; processor.SubscribeReusable<ZoneFramePayloadPacket>(p => nonce = p.BindingNonce);
            writer.Reset(); processor.Write(writer, new ZoneFramePayloadPacket { BindingNonce = "fixture", Payload = [1] });
            processor.ReadAllPackets(new NetDataReader(writer.CopyData())); Check(nonce == "fixture");
            string text = WireFixture.MetricsText(50, 2);
            var metrics = new ObservationState();
            foreach (int zone in new[] { 21, 22, 23, 24 }) metrics.Add(new(DateTimeOffset.UtcNow, zone, true, null, text, Metrics.Parse(text), 1), false);
            Check(metrics.PreflightReady(DateTimeOffset.UtcNow));
            var zeroWindow = new ObservationState(); zeroWindow.ValidateWindow(); Check(zeroWindow.Failure == "InsufficientWindowSamples");
            var restart = new ObservationState();
            restart.Add(new(DateTimeOffset.UtcNow, 21, true, null, text, Metrics.Parse(text), 1), false);
            string resetText = WireFixture.MetricsText(1, 2); restart.Add(new(DateTimeOffset.UtcNow, 21, true, null, resetText, Metrics.Parse(resetText), 1), true);
            Check(restart.Failure == "MetricsCounterReset");
            var gap = new ObservationState(); gap.CheckFresh(DateTimeOffset.UtcNow); Check(gap.Failure == "MetricsObservationGap");
            Refuses(() => Configuration.Read(["--run", "--unknown", "value"]));
            Refuses(() => Configuration.Read(["--run", "--manifest", "a", "--manifest", "b"]));
            var missingMetric = new ObservationState(); missingMetric.Add(new(DateTimeOffset.UtcNow, 21, false, "MetricsRequestFailed", null, null, 1), true); Check(missingMetric.Failure == "MetricsRequestFailed");
            Check(DiscoveryConfiguration.CanonicalBoot("1234567890abcdef1234567890abcdef"));
            Check(!DiscoveryConfiguration.CanonicalBoot("1234567890ABCDEF1234567890ABCDEF"));
            Check(!DiscoveryConfiguration.CanonicalBoot(new string('0', 32)));
            Check(!DiscoveryConfiguration.CanonicalBoot("invented-placeholder"));
            var now = DateTimeOffset.UtcNow;
            var discoveryIdentity = new DiscoveryIdentityDocument(1, now.AddSeconds(-5), new string('A', 64), Enumerable.Range(21, 4).Select(z => new DiscoveryZoneIdentity(z,
                new[] { "StarterTown", "StarterTownWest", "StarterTownEast", "StarterTownSouth" }[z - 21], $"http://127.0.0.1:{5000 + z}/metrics", z, now.AddMinutes(-1), Path.GetFullPath("fixture.exe"), new string('A', 64), new string('A', 64), Guid.NewGuid().ToString("D"), 1)).ToArray());
            DiscoveryConfiguration.ValidateIdentity(discoveryIdentity, now); Check(true);
            Refuses(() => DiscoveryConfiguration.ValidateIdentity(discoveryIdentity with { ParentEvidenceCapturedUtc = now.AddSeconds(-121) }, now));
            Refuses(() => DiscoveryConfiguration.ValidateIdentity(discoveryIdentity with { SchemaVersion = 2 }, now));
            Refuses(() => DiscoveryConfiguration.ValidateIdentity(discoveryIdentity with { Zones = discoveryIdentity.Zones.Take(3).ToArray() }, now));
            var postIdentity = discoveryIdentity with { ParentEvidenceCapturedUtc = now, ParentEvidenceSha256 = new string('B', 64) };
            DiscoveryConfiguration.ValidatePost(discoveryIdentity, postIdentity, now.AddSeconds(-1), now); Check(true);
            Refuses(() => DiscoveryConfiguration.ValidatePost(discoveryIdentity, discoveryIdentity, now.AddSeconds(-1), now));
            Refuses(() => DiscoveryConfiguration.ValidatePost(discoveryIdentity, postIdentity with { Zones = postIdentity.Zones.Select((z, i) => i == 0 ? z with { ProcessId = 999 } : z).ToArray() }, now.AddSeconds(-1), now));
            Refuses(() => DiscoveryConfiguration.Read(["--discover-only", "--skip-boot", "true"]));
            string parserFixture = Path.GetFullPath("outputs/startertown-zone-stage6-20261001/remote-load-validation/discovery-parser-" + Guid.NewGuid().ToString("N") + ".json");
            string validIdentityJson = System.Text.Json.JsonSerializer.Serialize(discoveryIdentity, Configuration.JsonOptions);
            Directory.CreateDirectory(Path.GetDirectoryName(parserFixture)!);
            File.WriteAllText(parserFixture, validIdentityJson); Check(DiscoveryConfiguration.ReadIdentity(parserFixture).Identity.Zones.Length == 4);
            File.WriteAllText(parserFixture, validIdentityJson.Insert(1, "\"BootLifecycleId\":\"untrusted\",")); Refuses(() => DiscoveryConfiguration.ReadIdentity(parserFixture));
            File.WriteAllText(parserFixture, validIdentityJson.Insert(1, "\"schemaversion\":1,")); Refuses(() => DiscoveryConfiguration.ReadIdentity(parserFixture));
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { status = "passed", checks = checkedCount, live = false }));
            return 0;
        }
        catch (ToolFailure failure) { Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { status = "failed", checks = checkedCount, live = false, failure = failure.Code })); return 1; }
        catch { Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { status = "failed", checks = checkedCount, live = false })); return 1; }
    }
}
