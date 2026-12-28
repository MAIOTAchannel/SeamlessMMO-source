using System.Diagnostics;
using System.Reflection;
using GatewayServer.Tests;

internal static class EventDeadline
{
    internal static async Task Run()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fixture = typeof(ZoneEventTransportBridgeTests);
        object Create(string name) => Activator.CreateInstance(fixture.GetNestedType(name, BindingFlags.NonPublic)!, true)!;
        object? Call(object target, string name, params object?[] args) =>
            (target as Type ?? target.GetType()).GetMethod(name, flags)!.Invoke(target is Type ? null : target, args);
        async Task<object> Completion(object bridge)
        {
            var until = Stopwatch.StartNew();
            while (until.Elapsed < TimeSpan.FromSeconds(6))
            {
                object?[] args = [null];
                if ((bool)Call(bridge, "TryDequeue", args)!) return args[0]!;
                await Task.Delay(5);
            }
            throw new TimeoutException();
        }
        foreach (bool expireInLease in new[] { false, true })
        {
            var authority = Create("Authority");
            var lease = Create("Lease");
            var progress = Create("Progress");
            lease.GetType().GetField("Block", flags)!.SetValue(lease, true);
            progress.GetType().GetField("Block", flags)!.SetValue(progress, true);
            var bytes = Call(fixture, "Bytes", null, null);
            var request = Call(fixture, "Request", authority, bytes);
            var type = fixture.Assembly.GetType("GatewayServer.ZoneEventTransportBridge", true)!;
            using var bridge = (IDisposable)Activator.CreateInstance(type, flags, null, [authority, lease, progress], null)!;
            var clock = Stopwatch.StartNew();
            if (Call(bridge, "TryBegin", request)!.ToString() != "Started") throw new Exception("start");
            long entered = 0;
            if (!expireInLease)
            {
                await Task.Delay(2000);
                Call(lease, "Release");
                await (Task)Call(progress, "WaitAsync")!;
                entered = clock.ElapsedMilliseconds;
            }
            using var expired = (IDisposable)await Completion(bridge);
            long elapsed = clock.ElapsedMilliseconds;
            if (expired.GetType().GetProperty("Ack", flags)!.GetValue(expired) != null) throw new Exception("late ACK");
            if (Call(bridge, "TryBegin", request)!.ToString() != "Duplicate") throw new Exception("duplicate");
            int posts = (int)progress.GetType().GetField("Calls", flags)!.GetValue(progress)!;
            if (posts != (expireInLease ? 0 : 1)) throw new Exception("posts");
            expired.Dispose();
            Call(lease, "Release");
            Call(progress, "Release");
            if (Call(bridge, "TryBegin", request)!.ToString() != "Started") throw new Exception("retry");
            using var retry = (IDisposable)await Completion(bridge);
            if (retry.GetType().GetProperty("Ack", flags)!.GetValue(retry) == null) throw new Exception("retry ACK");
            Console.WriteLine($"phase={(expireInLease ? "lease" : "progress")} progressStartMs={entered} expiryMs={elapsed} posts={posts} expiredAck=false duplicateBeforeRelease=true retryAck=true");
        }
    }
}
