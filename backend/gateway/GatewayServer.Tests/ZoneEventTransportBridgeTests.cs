using System.Text;
using GatewayServer;
using Seamless.Progression;

namespace GatewayServer.Tests;

public sealed class ZoneEventTransportBridgeTests
{
    private const string EnemyHex = "5A5045560100000002010000002431313131313131312D313131312D313131312D313131312D31313131313131313131313100000005616C69636500000000000000050000002432323232323232322D323232322D323232322D323232322D3232323232323232323232320000000000000007000000067A6F6E652D610000000000000004776F6C66";

    [Fact]
    public async Task ActiveFreezesBytesAuthorityAndEmitsOnlyExactTerminalAck()
    {
        var authority = new Authority(); var lease = new Lease { Result = true }; var progress = new Progress(); using var bridge = new ZoneEventTransportBridge(authority, lease, progress);
        byte[] bytes = Bytes(); ZoneEventTransportRequest request = Request(authority, bytes);
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(request)); bytes[0] = 0; // caller mutation cannot affect worker bytes
        ZoneEventTransportCompletion completion = await Completion(bridge); Assert.NotNull(completion.Ack); Assert.NotNull(completion.Response); Assert.Equal("wolf", progress.DecodedEnemy); Assert.Equal(Hash(Bytes()), completion.Ack!.SavedBytesSha256);
        byte[] sourceBytes = completion.Source.SavedBytes; sourceBytes[0] = 0; Assert.NotEqual(0, completion.Source.SavedBytes[0]);
        authority.Current = false; ZoneOutboxTerminalAck? applied = completion.Ack; completion.Invoke(ack => applied = ack); Assert.Null(applied); Assert.Equal(0, bridge.OutstandingCompletionPermits);
    }

    [Fact]
    public async Task EarlyStaleAndInvalidLeaseMakeZeroProgressCallsAndLateStalePreservesUnknown()
    {
        var authority = new Authority { Current = false }; var lease = new Lease(); var progress = new Progress(); using var bridge = new ZoneEventTransportBridge(authority, lease, progress);
        Assert.Equal(ZoneEventTransportAdmission.Rejected, bridge.TryBegin(Request(authority, Bytes()))); Assert.Equal(0, lease.Calls); Assert.Equal(0, progress.Calls);
        authority.Current = true;
        Assert.Equal(ZoneEventTransportAdmission.Rejected, bridge.TryBegin(Request(authority, Bytes()) with { Lease = Proof("Active", 77) with { ExpiresUnixMilliseconds = 123 } }));

        lease.Result = false;
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes()))); ZoneEventTransportCompletion invalid = await Completion(bridge); Assert.Null(invalid.Ack); invalid.Dispose(); Assert.Equal(0, progress.Calls);

        lease.Result = true; progress.WrongEvent = true;
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes()))); ZoneEventTransportCompletion mismatch = await Completion(bridge); Assert.Null(mismatch.Ack); mismatch.Dispose();
        progress.WrongEvent = false; progress.Recorded = false;
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes()))); ZoneEventTransportCompletion unknown = await Completion(bridge); Assert.Null(unknown.Ack); unknown.Dispose(); progress.Recorded = true;
        progress.MalformedPlayer = true;
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes()))); ZoneEventTransportCompletion malformed = await Completion(bridge); Assert.Null(malformed.Ack); malformed.Dispose(); progress.MalformedPlayer = false;
        lease.Result = true; progress.Block = true;
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes()))); await progress.WaitAsync(); authority.Current = false; progress.Release();
        ZoneEventTransportCompletion late = await Completion(bridge); Assert.Null(late.Ack); late.Dispose();
    }

    [Fact]
    public async Task ExactDuplicateCoalescesOtherPayloadIsBusyAndThrowingCallbackReleases()
    {
        var authority = new Authority(); var lease = new Lease(); var progress = new Progress { Block = true }; using var bridge = new ZoneEventTransportBridge(authority, lease, progress);
        ZoneEventTransportRequest request = Request(authority, Bytes()); Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(request)); await progress.WaitAsync();
        Assert.Equal(ZoneEventTransportAdmission.Duplicate, bridge.TryBegin(request));
        Assert.Equal(ZoneEventTransportAdmission.Busy, bridge.TryBegin(Request(authority, Bytes(eventId: "33333333-3333-3333-3333-333333333333"))));
        progress.Release(); ZoneEventTransportCompletion completion = await Completion(bridge); Assert.Equal(1, progress.Calls);
        Assert.Throws<InvalidOperationException>(() => completion.Invoke(_ => throw new InvalidOperationException())); completion.Invoke(_ => throw new InvalidOperationException()); Assert.Equal(0, bridge.OutstandingCompletionPermits);
    }

    [Fact]
    public async Task RecoveryRequiresExplicitCapabilityAndExactOldGeneration()
    {
        var authority = new Authority(); var lease = new Lease(); var progress = new Progress(); using var bridge = new ZoneEventTransportBridge(authority, lease, progress);
        ZoneEventTransportRequest recovery = Request(authority, Bytes()) with { Lease = Proof("Recovery", 76) };
        Assert.Equal(ZoneEventTransportAdmission.Rejected, bridge.TryBegin(recovery));
        authority.Recovery = true;
        recovery = Request(authority, Bytes()) with { Lease = Proof("Recovery", 76) };
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(recovery)); (await Completion(bridge)).Dispose();
        Assert.Equal(ZoneEventTransportAdmission.Rejected, bridge.TryBegin(recovery with { Lease = Proof("Recovery", 77) }));
        Assert.Equal(ZoneEventTransportAdmission.Rejected, bridge.TryBegin(recovery with { Lease = Proof("Recovery", 78) }));
        Assert.Equal(ZoneEventTransportAdmission.Rejected, bridge.TryBegin(Request(authority, Bytes()) with { Lease = Proof("Active", 76) }));
    }

    [Fact]
    public async Task HoldsSixteenRunningThirtyTwoWaitingAndShutdownReleasesAll()
    {
        var authority = new Authority(); var lease = new Lease { Block = true }; var progress = new Progress(); using var bridge = new ZoneEventTransportBridge(authority, lease, progress);
        for (int i = 0; i < 48; i++) Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes(placement: Guid.NewGuid().ToString("D")))));
        await lease.WaitAsync(16);
        Assert.Equal(ZoneEventTransportAdmission.Busy, bridge.TryBegin(Request(authority, Bytes(placement: Guid.NewGuid().ToString("D"))))); Assert.Equal(48, bridge.OutstandingCompletionPermits);
        bridge.Dispose(); lease.Release(); await Task.Delay(50); Assert.Equal(0, bridge.OutstandingCompletionPermits);
    }

    [Fact]
    public async Task FortyEightCompletedCallbacksRemainReservedUntilEachIsDisposed()
    {
        var authority = new Authority(); var lease = new Lease(); var progress = new Progress(); using var bridge = new ZoneEventTransportBridge(authority, lease, progress);
        for (int i = 0; i < 48; i++) Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes(placement: Guid.NewGuid().ToString("D")))));
        var completions = new List<ZoneEventTransportCompletion>(); for (int i = 0; i < 48; i++) completions.Add(await Completion(bridge));
        Assert.Equal(48, bridge.OutstandingCompletionPermits); Assert.Equal(ZoneEventTransportAdmission.Busy, bridge.TryBegin(Request(authority, Bytes(placement: Guid.NewGuid().ToString("D")))));
        foreach (ZoneEventTransportCompletion completion in completions) completion.Dispose(); Assert.Equal(0, bridge.OutstandingCompletionPermits);
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes(placement: Guid.NewGuid().ToString("D")))));
    }

    [Fact]
    public async Task QueuedReservationExpiresAfterOneSecondAndReleasesItsPlacement()
    {
        var authority = new Authority(); var lease = new Lease { Block = true }; var progress = new Progress(); using var bridge = new ZoneEventTransportBridge(authority, lease, progress);
        for (int i = 0; i < 16; i++) Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes(placement: Guid.NewGuid().ToString("D")))));
        await lease.WaitAsync(16);
        ZoneEventTransportRequest queued = Request(authority, Bytes(placement: Guid.NewGuid().ToString("D")));
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(queued)); ZoneEventTransportCompletion expired = await Completion(bridge); Assert.Null(expired.Ack); Assert.Equal(17, bridge.OutstandingCompletionPermits); expired.Dispose(); Assert.Equal(16, bridge.OutstandingCompletionPermits);
        lease.Release(); await Task.Delay(20); Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(queued)); bridge.Dispose();
    }

    [Fact]
    public async Task AuthorityChangingDuringLeaseValidationPreventsProgressHttp()
    {
        var authority = new Authority(); var lease = new Lease { Block = true }; var progress = new Progress(); using var bridge = new ZoneEventTransportBridge(authority, lease, progress);
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes()))); await lease.WaitAsync(); authority.Current = false; lease.Release();
        ZoneEventTransportCompletion completion = await Completion(bridge); Assert.Null(completion.Ack); completion.Dispose(); Assert.Equal(0, progress.Calls);
    }

    [Fact]
    public async Task DisposeAndWorkerEnqueueInterleavingReleasesExactlyOnce()
    {
        var authority = new Authority(); var lease = new Lease(); var progress = new Progress { Block = true }; var bridge = new ZoneEventTransportBridge(authority, lease, progress);
        Assert.Equal(ZoneEventTransportAdmission.Started, bridge.TryBegin(Request(authority, Bytes()))); await progress.WaitAsync();
        await Task.WhenAll(Task.Run(bridge.Dispose), Task.Run(progress.Release)); await Task.Delay(30); Assert.Equal(0, bridge.OutstandingCompletionPermits); bridge.Dispose();
    }

    private static ZoneEventTransportRequest Request(Authority authority, byte[] bytes) { Assert.True(ZoneProgressEventDecoder.TryDecode(bytes, out ProgressServerEventEnvelope envelope)); return new(Guid.NewGuid().ToString("D"), authority.Snapshot, Proof("Active", 77, envelope.PlacementId), bytes); }
    private static ZoneOutboxLeaseProof Proof(string mode, long generation, string placement = "22222222-2222-2222-2222-222222222222") => new(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "zone-a", generation, "alice", 5, placement, mode, 9_007_199_254_740_993L, DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds());
    private static async Task<ZoneEventTransportCompletion> Completion(ZoneEventTransportBridge bridge) { for (int i = 0; i < 200; i++) { if (bridge.TryDequeue(out ZoneEventTransportCompletion? result)) return result!; await Task.Delay(5); } throw new TimeoutException(); }
    private static byte[] Bytes(string? placement = null, string? eventId = null)
    {
        byte[] bytes = Convert.FromHexString(EnemyHex); Replace(bytes, "11111111-1111-1111-1111-111111111111", eventId); Replace(bytes, "22222222-2222-2222-2222-222222222222", placement); return bytes;
    }
    private static void Replace(byte[] bytes, string find, string? replace) { if (replace is null) return; byte[] old = Encoding.UTF8.GetBytes(find), next = Encoding.UTF8.GetBytes(replace); Assert.Equal(old.Length, next.Length); int index = bytes.AsSpan().IndexOf(old); Assert.True(index >= 0); next.CopyTo(bytes, index); }
    private static string Hash(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class Authority : IZoneEventTransportAuthority
    {
        internal bool Current = true, Recovery; internal ZoneEventTransportAuthority Snapshot => new(this, this, "registered-zone", 1, "zone-a", 77, Recovery, 1);
        public bool IsCurrent(ZoneEventTransportAuthority authority) => Current && ReferenceEquals(authority.RegisteredPeer, this) && authority.ConnectionAttempt == 1 && authority.RegistryGeneration == 77 && authority.RecoveryCapability == Recovery;
    }
    private sealed class Lease : IZoneEventLeaseValidator
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously); private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls; internal bool Result = true, Block;
        public async Task<bool> ValidateAsync(ZoneOutboxLeaseProof proof, CancellationToken ct) { Interlocked.Increment(ref Calls); _entered.TrySetResult(); if (Block) await _release.Task.WaitAsync(ct); return Result; }
        internal async Task WaitAsync(int count = 1) { while (Volatile.Read(ref Calls) < count) await _entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        internal void Release() => _release.TrySetResult();
    }
    private sealed class Progress : IZoneEventProgressTransport
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously); private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls; internal bool Block; internal bool Recorded = true; internal string DecodedEnemy = "";
        internal bool WrongEvent, MalformedPlayer;
        public async Task<ProgressServerEventResponse> ExecuteAsync(byte[] bytes, string zone, CancellationToken ct) { Interlocked.Increment(ref Calls); Assert.True(ZoneProgressEventDecoder.TryDecode(bytes, out ProgressServerEventEnvelope e)); DecodedEnemy = e.EnemyId; _entered.TrySetResult(); if (Block) await _release.Task.WaitAsync(ct); PlayerSnapshot player = Snapshot(e.UserId); if (MalformedPlayer) player.UserId = "mallory"; return new ProgressServerEventResponse { Recorded = Recorded, EventId = WrongEvent ? "33333333-3333-3333-3333-333333333333" : e.EventId, Outcome = "Ok", ProgressRevision = 1, ChangedDomains = ["Compendium"], Player = player }; }
        private static PlayerSnapshot Snapshot(string userId) => new() { UserId = userId, CatalogVersion = 1, CatalogFingerprint = "catalog", ProgressRevision = 1,
            Status = new ProgressStatusSnapshot { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] };
        internal Task WaitAsync() => _entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); internal void Release() => _release.TrySetResult();
    }
}
