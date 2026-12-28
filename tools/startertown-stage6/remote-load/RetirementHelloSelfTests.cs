using System.Text.Json;

namespace StarterTown.RemoteLoad;

internal static class RetirementHelloSelfTests
{
    internal static void Run(Action<bool> check)
    {
        void Refuses(Action action, string code)
        {
            try { action(); } catch (ToolFailure error) { check(error.Code == code); return; }
            check(false);
        }
        check(RetirementHello.Classify("SessionRetiring") == SafeRejectionReason.SessionRetiring);
        foreach (string? value in new[] { null, "", "sessionretiring", "SessionRetiring ", "\nSessionRetiring", "synthetic-private-message", new string('x', 100000) })
            check(RetirementHello.Classify(value) == SafeRejectionReason.OtherRejected);
        var target = new ZoneTarget(21, "StarterTown", "http://127.0.0.1:1/metrics", 1, DateTimeOffset.UtcNow,
            new string('A', 64), "fixture-boot", Guid.NewGuid().ToString("D"), 1);
        var fence = new RetirementHelloFence("synthetic-user", "synthetic-token", 2, new object(), "127.0.0.1", 1, target);
        RetirementHello Waiting()
        {
            var h = new RetirementHello(true); h.Arm([1, 2, 3], fence, 100, true);
            check(h.Reject("SessionRetiring", "Relogin", 200, fence)); return h;
        }
        var ordinary = new RetirementHello(); ordinary.Arm([1], fence, 100, true);
        check(!ordinary.Reject("SessionRetiring", "Relogin", 200, fence));
        check(!ordinary.TryGet(fence, false, false, 2000, out _));
        var initial = new RetirementHello(true); initial.Arm([1], fence, 100, false);
        check(!initial.Reject("SessionRetiring", "InitialAdmission", 200, fence));
        var h = Waiting();
        check(!h.TryGet(fence, false, false, 1199, out _));
        check(h.TryGet(fence, false, false, 1200, out var bytes) && bytes!.SequenceEqual(new byte[] { 1, 2, 3 }));
        bytes![0] = 9;
        check(!h.TryGet(fence, false, false, 2199, out _));
        check(h.TryGet(fence, false, false, 2200, out bytes) && bytes![0] == 1);
        h.BeforeAccepted(fence, 2300); h.Accepted();
        check(!h.TryGet(fence, true, true, 3400, out _));
        check(h.Result() is { HelloReplays: 2, WaitState: "AcceptedAfterWait", FirstReason: "SessionRetiring", FirstPhase: "Relogin" });
        h = Waiting(); check(!h.Reject("synthetic-private-message", "Relogin", 400, fence));
        string json = JsonSerializer.Serialize(h.Result());
        check(!json.Contains("synthetic", StringComparison.Ordinal) && !json.Contains(target.ZoneManagerId, StringComparison.Ordinal) && h.Result().OtherRejected == 1);
        h = Waiting(); Refuses(() => h.TryGet(fence, false, false, 60100, out _), "RetirementHelloTimeout");
        h = Waiting(); Refuses(() => h.TryGet(fence, false, false, 99, out _), "RetirementHelloTimeout");
        foreach (var changed in new[] { fence with { User = "changed" }, fence with { Token = "changed" }, fence with { Attempt = 3 },
            fence with { Peer = new object() }, fence with { Host = "changed.invalid" }, fence with { Port = 2 },
            fence with { Target = target with { BootLifecycleId = "changed" } }, fence with { Target = target with { RuntimeGeneration = 2 } },
            fence with { Target = target with { ZoneManagerId = Guid.NewGuid().ToString("D") } }, fence with { Target = target with { BuildSha256 = new string('B', 64) } } })
        {
            h = Waiting(); Refuses(() => h.TryGet(changed, false, false, 1200, out _), "RetirementHelloIdentityChanged");
            check(h.Result().HelloReplays == 0);
        }
        h = Waiting(); Refuses(() => h.BeforeAccepted(fence with { Token = "changed" }, 300), "RetirementHelloIdentityChanged");
        h = Waiting(); Refuses(() => h.TryGet(fence, true, false, 1200, out _), "RetirementHelloIdentityChanged");
        h = Waiting(); Refuses(() => h.TryGet(fence, false, true, 1200, out _), "RetirementHelloIdentityChanged");
        h = Waiting(); Refuses(() => h.TryGet(null, false, false, 1200, out _), "RetirementHelloIdentityChanged");
        Configuration.ValidateComparison(true, 30, 0, 10); check(true);
        Configuration.ValidateComparison(false, 1800, 2, 30); check(true);
        Refuses(() => Configuration.ValidateComparison(true, 1800, 0, 10), "InvalidClosureFocusedConfiguration");
        Refuses(() => Configuration.ValidateComparison(true, 30, 2, 10), "InvalidClosureFocusedConfiguration");
        Refuses(() => Configuration.ValidateComparison(true, 30, 0, 20), "InvalidClosureFocusedConfiguration");
        var processor = new DiagnosticPacketProcessor(); int received = 0;
        processor.RegisterObserved<SessionRejectedPacket>(packet => { check(packet.Reason == "SessionRetiring"); received++; });
        var writer = new LiteNetLib.Utils.NetDataWriter(); processor.Write(writer, new SessionRejectedPacket { Reason = "SessionRetiring" });
        processor.ReadObserved(new LiteNetLib.Utils.NetDataReader(writer.CopyData()), false, 1); check(received == 1);
        try { processor.ReadObserved(new LiteNetLib.Utils.NetDataReader(writer.CopyData()[..8]), false, 1); check(false); }
        catch (LiteNetLib.Utils.ParseException) { check(received == 1); }
        check(processor.FirstFailure is { KnownPacketName: "SessionRejectedPacket", ExceptionType: "ParseException" });
    }
}
